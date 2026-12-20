using System.Buffers;
using System.Diagnostics;
using Numos.API;
using Numos.Collections;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Opens the storage that one <see cref="ReactionSolver" /> pass reacts in.
/// </summary>
internal interface IReactionCells
{
    /// <summary>
    ///     Gets whether the cells are a mixture page. The flame front in a page cell crosses the cell's own volume.
    ///     In a grid chunk it crosses the whole configured voxel, even when the voxel has occupied volume.
    /// </summary>
    bool IsMixturePage { get; }

    /// <summary>
    ///     Opens the live view of the chunk or page.
    /// </summary>
    /// <param name="cellVolumes">
    ///     The gas volume of each cell, indexed by voxel, for a mixture page or a grid chunk with occupied volume.
    ///     Empty for any other grid chunk, whose voxels have the configured voxel volume.
    /// </param>
    CellStorage Open(out ReadOnlySpan<float> cellVolumes);

    /// <summary>
    ///     Opens the writer that commits the pass, and makes the channels of the listed gases in list order.
    /// </summary>
    AtmosChunkWriter BeginWrite(ReadOnlySpan<int> gasIdsNeedingChannels);

    /// <summary>
    ///     Gets the storage of a field, and makes it at the first call.
    /// </summary>
    FlatArray<T> Get<T>(ChunkField<T> field);

    /// <summary>
    ///     Sets the transport sleep timer of a grid chunk to zero. A mixture page has no timer.
    /// </summary>
    void ResetSleepTimer();

    /// <summary>
    ///     Marks a grid chunk changed after a write to its ignition fields. Parallel workers can call this method.
    /// </summary>
    /// <remarks>
    ///     A mixture page does nothing, because no snapshot or cache reads a page's revision.
    /// </remarks>
    void MarkChanged();
}

/// <summary>
///     Opens a grid chunk for <see cref="ReactionSolver" />.
/// </summary>
internal readonly struct GridReactionCells : IReactionCells
{
    // A value exists for one call of the stage's Solve, so the view does not stay after the tick.
    private readonly AtmosSolverChunk _chunk;

    internal GridReactionCells(AtmosSolverChunk chunk)
    {
        _chunk = chunk;
    }

    public CellStorage Open(out ReadOnlySpan<float> cellVolumes)
    {
        cellVolumes = _chunk.HasOccupiedVolume ? _chunk.GasVolume : default;
        return new CellStorage(_chunk);
    }

    public bool IsMixturePage => false;

    public AtmosChunkWriter BeginWrite(ReadOnlySpan<int> gasIdsNeedingChannels)
    {
        return _chunk.BeginWrite(gasIdsNeedingChannels);
    }

    public FlatArray<T> Get<T>(ChunkField<T> field)
    {
        return _chunk.Get(field);
    }

    public void ResetSleepTimer()
    {
        SleepPolicy.ResetTimer(_chunk);
    }

    public void MarkChanged()
    {
        _chunk.MarkChanged();
    }
}

/// <summary>
///     Opens a gas mixture page for <see cref="ReactionSolver" />, so each cell reacts at its own volume.
/// </summary>
internal readonly struct PageReactionCells : IReactionCells
{
    private readonly AtmosSolverGasMixturePage _page;

    internal PageReactionCells(AtmosSolverGasMixturePage page)
    {
        _page = page;
    }

    public CellStorage Open(out ReadOnlySpan<float> cellVolumes)
    {
        cellVolumes = _page.CellVolumes;
        return new CellStorage(_page);
    }

    public bool IsMixturePage => true;

    public AtmosChunkWriter BeginWrite(ReadOnlySpan<int> gasIdsNeedingChannels)
    {
        return _page.BeginWrite(gasIdsNeedingChannels);
    }

    public FlatArray<T> Get<T>(ChunkField<T> field)
    {
        return _page.Get(field);
    }

    public void ResetSleepTimer()
    {
    }

    public void MarkChanged()
    {
    }
}

/// <summary>
///     Runs the <c>gas-reactions</c> stage: the configured <see cref="GasReactionConfig" /> reactions in each
///     active-air voxel, flame growth, and the spread of ignition to face neighbors. Then it reacts each standalone gas
///     mixture.
/// </summary>
/// <remarks>
///     <para>
///         Each simulation runs one parallel phase over its chunks, in the order of
///         <see cref="AtmosWorldSolverContext.Simulations" />, and then its ignition transfer. The mixture pages come
///         last. Mixture cells have no neighbors, so ignition does not spread between them. A host that replaces this
///         stage must react the standalone mixtures.
///     </para>
///     <para>
///         A chunk reacts when it has active-air voxels, asleep or not. Each chunk and page commits through one
///         <see cref="AtmosChunkWriter.React" /> writer, so a voxel that the reactions do not change keeps its state
///         bit for bit. A sleeping chunk whose gas changes wakes before the ignition transfer, which ignores sleeping
///         chunks.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.GasReactions,
    RunsPerSecond = NumosStages.GasRunsPerSecond,
    Configurations = [GasReactionConfig.ConfigurationKey],
    Description = "Per-voxel gas reactions from the reaction configuration.")]
internal sealed partial class ReactionSolver : IAtmosWorldSolver
{
    // A flame smaller than this is treated as burnt out.
    private const Scalar MinimumIgnitionPercent = 1e-9f;

    // A new flame cannot be a donor in the same pass, because a donor must have a fraction of 1.
    private const Scalar MaximumSeedFraction = 0.5f;

    // Rates that overflow (trace gases with negative exponents) saturate here instead of being dropped.
    // The material limiter then scales them back to what is available.
    // The value must stay below float.MaxValue so the stored speed is finite.
    // Only reactions with a consumed input saturate, because nothing else would limit them.
    private const double MaxReactionSpeed = 1e30;

    // The channel count up to which the voxel pass keeps its per-channel tables on the stack.
    private const int StackGasLimit = 64;
    // Radius factor of a sphere measured against the fraction of the gas that it holds. The model takes the
    // obstruction in a voxel as evenly spread, so that fraction is also the sphere's volume fraction of the whole
    // voxel: fraction = (4/3 * pi) * (r / edge)^3, so cbrt(fraction) = (4/3 * pi)^(1/3) * r / edge.
    private static readonly Scalar SphereRadiusFactor = MathF.Cbrt(4f * MathF.PI / 3f);

    // ProcessVoxel runs one time for each voxel, so it keeps buffers for each thread that become larger until the
    // high-water mark. A call to ArrayPool<T>.Shared.Rent for each voxel adds pool work to the loop that runs most
    // frequently.
    [ThreadStatic]
    private static Mole[]? _reactionSpeedsScratch;
    // This buffer contains the unscaled rate of each ignition reaction.
    [ThreadStatic]
    private static ConcentrationPerSecond64[]? _intrinsicRatesScratch;

    // The voxel pass of one simulation sets this flag if a voxel is fully ignited. If no voxel is, the transfer pass
    // does not run.
    [NumosIgnore]
    private volatile bool _anyFullyIgnited;

    // ReactionTables.Get makes new tables when the configuration snapshot changes. A restore that keeps the snapshot
    // also keeps the tables, so a host that restores a checkpoint each tick does not make new tables each tick.
    [NumosIgnore]
    private ReactionTables? _tables;
    [NumosIgnore]
    private int[] _awakeIndices = [];

    public void Solve(AtmosWorldSolverContext context)
    {
        ReactionTables tables = ReactionTables.Get(ref _tables, context.Config);
        Second deltaTime = context.DeltaTime;
        bool react = !tables.IsEmpty;
        if (react)
        {
            IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
            for (int index = 0; index < simulations.Count; index++)
                SolveSimulation(context, context.Chunks(simulations[index]), tables, deltaTime);
        }

        if (!react)
            return;

        AtmosSolverGasMixtures mixtures = context.GasMixtures;
        int pageCount = mixtures.PageCount;
        int awakePageCount = 0;
        for (int index = 0; index < pageCount; index++)
        {
            // A page does not sleep.
            if (mixtures.GetPage(index).ActiveAirIndices.Length > 0)
                awakePageCount++;
        }

        AtmosParallel.Run(pageCount, new SolvePageAction(this, mixtures, tables, awakePageCount, deltaTime));
    }

    private void SolveSimulation(
        AtmosWorldSolverContext context, AtmosSolverChunks chunks, ReactionTables tables, Second deltaTime)
    {
        int awakeChunkCount = CountAwakeWork(chunks);
        _anyFullyIgnited = false;
        AtmosParallel.Run(chunks.Count, new ProcessChunkAction(this, chunks, tables, awakeChunkCount, deltaTime));

        // The transfer ignores sleeping chunks, so apply reaction wakes first.
        if (tables.IgnitionTransferEnabled && _anyFullyIgnited)
        {
            context.RunQueuedWakes();
            int count = CopyAwakeIndices(chunks, chunks.AwakeCount);
            AtmosParallel.Run(count, new TransferIgnitionAction(chunks, _awakeIndices, tables));
        }
    }

    private int CountAwakeWork(AtmosSolverChunks chunks)
    {
        int workers = AtmosParallel.WorkerCount;
        int awakeCount = chunks.AwakeCount;
        // The commit only compares the count to the worker count. One worker cannot run a parallel commit.
        if (awakeCount < workers || workers == 1)
            return awakeCount;

        int count = CopyAwakeIndices(chunks, awakeCount);
        int withAir = 0;
        for (int index = 0; index < count && withAir < workers; index++)
        {
            if (chunks[_awakeIndices[index]].ActiveAirIndices.Length > 0)
                withAir++;
        }

        return withAir;
    }

    private int CopyAwakeIndices(AtmosSolverChunks chunks, int awakeCount)
    {
        if (awakeCount == 0)
            return 0;

        if (awakeCount > _awakeIndices.Length)
            Array.Resize(ref _awakeIndices, Math.Max(awakeCount, Math.Max(4, _awakeIndices.Length * 2)));

        return chunks.CopyAwakeIndices(_awakeIndices);
    }

    private static Mole[] RentReactionSpeeds(int reactionCount)
    {
        Mole[]? scratch = _reactionSpeedsScratch;
        if (scratch == null || scratch.Length < reactionCount)
        {
            scratch = new Mole[Math.Max(reactionCount, 16)];
            _reactionSpeedsScratch = scratch;
        }

        return scratch;
    }

    private static ConcentrationPerSecond64[] RentIntrinsicRates(int reactionCount)
    {
        ConcentrationPerSecond64[]? scratch = _intrinsicRatesScratch;
        if (scratch == null || scratch.Length < reactionCount)
        {
            scratch = new ConcentrationPerSecond64[Math.Max(reactionCount, 16)];
            _intrinsicRatesScratch = scratch;
        }

        return scratch;
    }

    /// <summary>
    ///     Folds an ignition source into one voxel's burning sub-volume. Idempotent: a source never shrinks
    ///     an existing flame, and one that is no bigger than the flame already burning there does nothing,
    ///     so a source that is re-asserted every tick doesn't keep inflating the fire.
    /// </summary>
    /// <param name="ignitionPercent">Burning fraction of the voxel (0..1), updated in place.</param>
    /// <param name="ignitedVolumeTemp">Temperature of the burning fraction, updated in place.</param>
    /// <param name="sourceTemperature">Temperature of the source.</param>
    /// <param name="sourceVolume">Volume the source ignites.</param>
    /// <param name="voxelVolume">The gas volume of the cell, in cubic metres.</param>
    internal static void ApplyIgnitionSource(
        ref Scalar ignitionPercent, ref Kelvin ignitedVolumeTemp,
        Kelvin sourceTemperature, CubicMetre sourceVolume, CubicMetre voxelVolume)
    {
        if (!(sourceTemperature > 0f) || !(sourceVolume > 0f) || !(voxelVolume > 0f))
            return;

        Scalar sourceFraction = MathF.Min(1f, sourceVolume / voxelVolume);
        Scalar currentFraction = ignitionPercent > 0f ? ignitionPercent : 0f;
        if (sourceFraction <= currentFraction)
            return;

        // Volume-weighted temperature of what was already burning plus the newly ignited part.
        Kelvin existingHeat = currentFraction > 0f ? currentFraction * MathF.Max(0f, ignitedVolumeTemp) : 0f;
        ignitedVolumeTemp = (existingHeat + (sourceFraction - currentFraction) * sourceTemperature) / sourceFraction;
        ignitionPercent = sourceFraction;
    }

    /// <summary>
    ///     Moves a burning fraction by one tick of flame-front travel. A positive advance grows the flame,
    ///     a negative one makes it recede.
    /// </summary>
    /// <param name="ignitionPercent">Burning fraction of the voxel before the step, in (0..1].</param>
    /// <param name="frontAdvance">
    ///     Signed distance the front travels this tick, in edge lengths of the whole voxel (of the cell for a mixture
    ///     page), not of the voxel's gas volume.
    /// </param>
    /// <returns>The burning fraction after the step, between 0 and 1.</returns>
    /// <remarks>
    ///     A small flame kernel is a sphere, whose surface (and so growth rate) is tiny at first. Once the
    ///     front is wider than the voxel cross-section it behaves like a planar sheet that sweeps volume at
    ///     a constant rate. Growth takes whichever of the two is slower. A receding flame shrinks as a sphere.
    /// </remarks>
    internal static Scalar GrowIgnition(Scalar ignitionPercent, Scalar frontAdvance)
    {
        Scalar radius = MathF.Cbrt(ignitionPercent) + SphereRadiusFactor * frontAdvance;
        if (frontAdvance < 0f)
        {
            radius = MathF.Max(0f, radius);
            return radius * radius * radius;
        }

        Scalar planar = ignitionPercent + frontAdvance;
        Scalar sphere = radius * radius * radius;
        return MathF.Min(1f, MathF.Min(planar, sphere));
    }

    /// <summary>
    ///     Calculates an estimate of the flame speed from the thermal flame theory
    ///     <c>speed = scale * sqrt(diffusivity * rate)</c>, where the rate is the speed at which the ignition reactions
    ///     consume the limiting reactant.
    /// </summary>
    /// <param name="tables">Supplies the flame speed scale.</param>
    /// <param name="depletionRate">
    ///     The fractional depletion rate of the limiting reactant (see <see cref="ComputeDepletionRate" />).
    /// </param>
    /// <param name="thermalDiffusivity">
    ///     The thermal diffusivity of the gas (see <see cref="ComputeThermalDiffusivity" />).
    /// </param>
    internal static MetrePerSecond ComputeFlameSpeed(
        ReactionTables tables, PerSecond depletionRate, SquareMetrePerSecond thermalDiffusivity)
    {
        if (!(depletionRate > 0f))
            return 0f;

        return tables.FlameSpeedScale * MathF.Sqrt(thermalDiffusivity * depletionRate);
    }

    /// <summary>
    ///     Fractional rate at which the limiting reactant is used up by the ignition reactions, in 1/s.
    ///     It comes from the intrinsic rates (rate constant at the flame temperature times the concentration
    ///     factors), not from how much a tick managed to burn: that is capped at 1 / deltaTime and would cap
    ///     the flame speed with it. It still follows the fuel running out, because the concentration factors
    ///     fall with the concentrations.
    /// </summary>
    /// <param name="mixtureVector">Moles of every gas before the reactions are applied.</param>
    /// <param name="mixtureLength">The number of registered gases.</param>
    /// <param name="volume">Volume of the voxel, to turn moles into concentrations.</param>
    /// <param name="reactions">The reaction definitions.</param>
    /// <param name="gasData">The per-gas reaction data, for the reactions that consume each gas.</param>
    /// <param name="intrinsicRates">
    ///     Rate of every ignition reaction inside the burning region, indexed by reaction ID.
    /// </param>
    private static PerSecond ComputeDepletionRate(
        ReadOnlySpan<Mole> mixtureVector, int mixtureLength, CubicMetre volume, GasReactionConfig reactions,
        GasReactionData[] gasData, ConcentrationPerSecond64[] intrinsicRates)
    {
        PerSecond result = 0f;
        for (int gasId = 0; gasId < mixtureLength; gasId++)
        {
            if (!(mixtureVector[gasId] > 0f))
                continue;

            ConcentrationPerSecond consumption = 0f;
            foreach (var (reactionId, consumed) in gasData[gasId].ConsumingReactions)
            {
                if (reactions.GetReactionIsIgnition(reactionId))
                    consumption -= consumed * (ConcentrationPerSecond)intrinsicRates[reactionId];
            }

            if (consumption <= 0f)
                continue;

            MolePerCubicMetre concentration = mixtureVector[gasId] / volume;
            result = MathF.Max(result, consumption / concentration);
        }

        return result;
    }

    /// <summary>
    ///     Brings the burning sub-volume's state into a valid shape before it is used: no flame without a
    ///     positive fraction, a fully burning voxel sits at the mean temperature, and a partly burning
    ///     one is never colder than the voxel average (other solvers only ever touch the mean).
    /// </summary>
    private static void SanitizeIgnition(Kelvin meanTemperature, ref Scalar ignitionPercent, ref Kelvin ignitedVolumeTemp)
    {
        if (!(ignitionPercent > 0f))
        {
            ignitionPercent = 0f;
            ignitedVolumeTemp = 0f;
            return;
        }

        if (ignitionPercent >= 1f)
        {
            ignitionPercent = 1f;
            ignitedVolumeTemp = meanTemperature;
            return;
        }

        if (!(ignitedVolumeTemp > meanTemperature))
            ignitedVolumeTemp = meanTemperature;
    }

    /// <summary>
    ///     Runs the reaction solver over each active-air voxel of one grid chunk and writes the results back.
    /// </summary>
    /// <param name="chunk">The chunk whose voxels react.</param>
    /// <param name="tables">The reaction tables of the run's configuration.</param>
    /// <param name="deltaTime">The time span of the reactions.</param>
    /// <param name="reactionCount">See <see cref="ProcessChunk{TCells}" />.</param>
    /// <param name="awakeChunkCount">See <see cref="ProcessChunk{TCells}" />.</param>
    internal void ProcessChunk(
        AtmosSolverChunk chunk, ReactionTables tables, Second deltaTime, Mole[]? reactionCount = null,
        int awakeChunkCount = 1)
    {
        ProcessChunk(new GridReactionCells(chunk), tables, deltaTime, reactionCount, awakeChunkCount);
    }

    /// <summary>
    ///     Runs the reaction solver over each active-air voxel in one chunk or page and writes the results back.
    /// </summary>
    /// <param name="cells">The chunk or page whose voxels react.</param>
    /// <param name="tables">The reaction tables of the run's configuration.</param>
    /// <param name="deltaTime">The time span of the reactions.</param>
    /// <param name="reactionCount">
    ///     Optional accumulator, indexed by reaction ID, that the method increases by the number of times that each
    ///     reaction fired across the whole chunk. Give null to collect no counts.
    /// </param>
    /// <param name="awakeChunkCount">
    ///     The scheduling count for awake chunks or mixture pages. The commit can run in parallel if this count is
    ///     below the worker count and the storage is awake.
    /// </param>
    /// <remarks>
    ///     A sleeping chunk that changed queues its wake (see <see cref="AtmosSolverChunk.QueueWake" />). The method
    ///     resets the sleep timer of an awake chunk that changed.
    /// </remarks>
    internal void ProcessChunk<TCells>(
        TCells cells, ReactionTables tables, Second deltaTime, Mole[]? reactionCount = null, int awakeChunkCount = 1)
        where TCells : struct, IReactionCells
    {
        CellStorage chunk = cells.Open(out ReadOnlySpan<CubicMetre> _);

        int activeAirCount = chunk.ActiveAirIndices.Length;
        if (activeAirCount == 0)
            return;

        int mixtureLength = tables.GasCount;

        bool[]? skipped = FindCellsWithUnregisteredGas(chunk, mixtureLength, out int registeredColumns);

        // Resolved once for the whole chunk; the voxel workers index straight into them.
        FlatArray<Scalar> ignitionPercents = cells.Get(ReactionIgnition.Fields.Percent);
        FlatArray<Kelvin> ignitedVolumeTemps = cells.Get(ReactionIgnition.Fields.IgnitedVolumeTemperature);
        FlatArray<CubicMetre> sourceVolumes = cells.Get(ReactionIgnition.Fields.SourceVolume);
        FlatArray<Kelvin> sourceTemps = cells.Get(ReactionIgnition.Fields.SourceTemperature);

        // One chunk-wide voxel-by-gas matrix replaces a separately pooled array per voxel.
        // Like the reaction matrix, it slices a shared buffer instead of renting per item.
        // This collapses activeAirCount pool round trips into one.
        Mole[] deltas = ArrayPool<Mole>.Shared.Rent(checked(activeAirCount * mixtureLength));
        Mole[][]? reactionFeedbacks = reactionCount == null ? null : ArrayPool<Mole[]>.Shared.Rent(activeAirCount);
        Joule64[] heats = ArrayPool<Joule64>.Shared.Rent(activeAirCount);
        ParallelRanges.Run(
            activeAirCount,
            new ProcessVoxelAction<TCells>(
                this,
                cells,
                deltaTime,
                tables,
                reactionCount,
                reactionFeedbacks,
                skipped,
                deltas,
                heats,
                ignitionPercents,
                ignitedVolumeTemps,
                sourceVolumes,
                sourceTemps));

        int[] newGases = ArrayPool<int>.Shared.Rent(mixtureLength);
        int newGasCount = FindNewGases(chunk, deltas, activeAirCount, mixtureLength, registeredColumns, newGases);
        bool awake = chunk.IsAwake;
        AtmosChunkWriter writer = cells.BeginWrite(newGases.AsSpan(0, newGasCount));
        ArrayPool<int>.Shared.Return(newGases);

        // Split the commit when chunk dispatch leaves workers idle. Voxels write disjoint slots, but sleeping chunks
        // use a serial commit because the scheduling count covers awake work.
        int stride = mixtureLength;
        GasKey key = GasKey.GasId;
        if (skipped != null)
        {
            ArrayPool<bool>.Shared.Return(skipped);
            // The writer uses a delta for each channel, even if the registry has no entry for its gas ID.
            int columns = chunk.ColumnCount;
            Mole[] byColumn = ArrayPool<Mole>.Shared.Rent(checked(activeAirCount * columns));
            for (int column = 0; column < columns; column++)
            {
                int gasId = chunk.GetColumnGasId(column);
                for (int i = 0; i < activeAirCount; i++)
                    byColumn[i * columns + column] = (uint)gasId < (uint)mixtureLength ? deltas[i * mixtureLength + gasId] : 0f;
            }

            ArrayPool<Mole>.Shared.Return(deltas);
            deltas = byColumn;
            stride = columns;
            key = GasKey.Column;
        }

        var react = new ReactRangeAction(writer, deltas, heats, stride, key);
        if (awakeChunkCount < AtmosParallel.WorkerCount && awake)
            ParallelRanges.Run(activeAirCount, react);
        else
            react.Invoke(0, activeAirCount);

        AtmosCommitDiagnostics done = writer.Complete();
        ArrayPool<Joule64>.Shared.Return(heats);
        ArrayPool<Mole>.Shared.Return(deltas);

        if (reactionCount != null && reactionFeedbacks != null)
        {
            for (int activeIndex = 0; activeIndex < activeAirCount; activeIndex++)
            {
                Mole[] feedback = reactionFeedbacks[activeIndex];
                for (int i = 0; i < reactionCount.Length; i++)
                {
                    reactionCount[i] += feedback[i];
                }

                ArrayPool<float>.Shared.Return(feedback);
            }

            ArrayPool<float[]>.Shared.Return(reactionFeedbacks, true);
        }

        if (done.VoxelsWritten != 0 && awake)
            cells.ResetSleepTimer();
    }

    private static bool[]? FindCellsWithUnregisteredGas(scoped in CellStorage chunk, int gasCount, out int registeredColumns)
    {
        ReadOnlySpan<ushort> air = chunk.ActiveAirIndices;
        bool[]? skipped = null;
        registeredColumns = chunk.ColumnCount;
        for (int column = 0; column < chunk.ColumnCount; column++)
        {
            if ((uint)chunk.GetColumnGasId(column) < (uint)gasCount)
                continue;

            registeredColumns--;
            if (skipped == null)
            {
                skipped = ArrayPool<bool>.Shared.Rent(air.Length);
                skipped.AsSpan(0, air.Length).Clear();
            }

            ReadOnlySpan<Mole> moles = chunk.ColumnMoles(column);
            for (int i = 0; i < air.Length; i++)
                skipped[i] |= moles[air[i]] > 0f;
        }

        return skipped;
    }

    private static bool HoldsUnregisteredGas(AtmosSolverChunk chunk, int voxel, int gasCount)
    {
        int columns = chunk.ColumnCount;
        for (int column = 0; column < columns; column++)
        {
            if ((uint)chunk.GetColumnGasId(column) >= (uint)gasCount && chunk.ColumnMoles(column)[voxel] > 0f)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Lists the gases with a positive delta that the chunk has no channel for, voxel-major and then by ascending
    ///     gas ID. The list sets the order of the new channels, which is replay state.
    /// </summary>
    /// <returns>The number of gases written to <paramref name="newGases" />.</returns>
    private static int FindNewGases(
        scoped in CellStorage chunk, Mole[] deltas, int activeAirCount, int mixtureLength, int registeredColumns, int[] newGases)
    {
        int gasCount = chunk.ColumnCount;
        int missing = mixtureLength - registeredColumns;
        if (missing <= 0)
            return 0;

        bool[] listed = ArrayPool<bool>.Shared.Rent(mixtureLength);
        Array.Clear(listed, 0, mixtureLength);
        for (int gas = 0; gas < gasCount; gas++)
        {
            int gasId = chunk.GetColumnGasId(gas);
            if ((uint)gasId < (uint)mixtureLength)
                listed[gasId] = true;
        }

        int count = 0;
        for (int activeIndex = 0; activeIndex < activeAirCount && count < missing; activeIndex++)
        {
            int offset = activeIndex * mixtureLength;
            for (int gasId = 0; gasId < mixtureLength; gasId++)
            {
                if (!listed[gasId] && deltas[offset + gasId] > 0f)
                {
                    listed[gasId] = true;
                    newGases[count++] = gasId;
                }
            }
        }

        ArrayPool<bool>.Shared.Return(listed);
        return count;
    }

    /// <summary>
    ///     Lets a fully ignited voxel start a flame kernel in its face neighbors. Only voxels that burn in their full
    ///     volume donate. This shows a sustained flame. Each receiver starts with only a small kernel, which then
    ///     increases, recedes, or stops by the flame speed of its own gas. This is a single pass with no double
    ///     buffering. The pass does not write donors, and it writes a receiver only with a kernel below 1. Thus, no
    ///     voxel can change from receiver to donor while the pass runs.
    /// </summary>
    /// <param name="chunks">The chunks of the simulation, for the neighbor lookup.</param>
    /// <param name="index">The chunk whose voxels receive ignition from their neighbors.</param>
    /// <param name="tables">Supplies the seed fraction.</param>
    /// <remarks>
    ///     A donor behind a blocked face does not count. A face with a permeability below 1 lets the flame through.
    /// </remarks>
    internal static void TransferIgnition(AtmosSolverChunks chunks, int index, ReactionTables tables)
    {
        // TODO: Is a gather from donors better than a gather from receivers? That change must have a parallel-safe
        // scatter. The face loop also finds the neighbor chunk for each face, but a table such as the one in the
        // advection solver is sufficient.
        AtmosSolverChunk chunk = chunks[index];
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        if (!chunk.IsAwake || activeAir.Length == 0)
            return;

        Scalar seedFraction = MathF.Min(tables.TransferSeedFraction, MaximumSeedFraction);
        if (!(seedFraction > 0f))
            return;

        FlatArray<Scalar> ignitionPercents = chunk.Get(ReactionIgnition.Fields.Percent);
        FlatArray<Kelvin> ignitedVolumeTemps = chunk.Get(ReactionIgnition.Fields.IgnitedVolumeTemperature);
        ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
        Int3 dimensions = chunk.Dimensions;
        bool restricted = chunk.HasRestrictedFaces;
        ReadOnlySpan<VoxelFaces> blockedFaces = chunk.BlockedFaces;
        bool seeded = false;
        bool[]? skipped = FindCellsWithUnregisteredGas(new CellStorage(chunk), tables.GasCount, out _);

        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            Scalar ownFraction = ignitionPercents[voxelIndex];
            if (ownFraction >= seedFraction || (skipped != null && skipped[activeIndex]))
                continue;

            Int3 position = ignitionPercents.GetPosition(voxelIndex);
            int donorCount = 0;
            Kelvin donorTemperatureSum = 0f;
            for (int face = 0; face < 6; face++)
            {
                Int3 direction = Int3.CardinalOffsets[face];

                // CardinalOffsets lists +X, -X, +Y, -Y, +Z, -Z, so a change of the low bit gives the direction slot.
                int slot = face ^ 1;
                Int3 neighborPosition = position + direction;
                if (neighborPosition.IsWithin(dimensions))
                {
                    // For interior faces, the loop does not do the array lookups of each chunk.
                    int neighborIndex = ignitionPercents.GetIndexUnsafe(neighborPosition);
                    if (!(ignitionPercents[neighborIndex] >= 1f))
                        continue;

                    if (restricted &&
                        VoxelFaceDirections.IsFaceBlocked(blockedFaces[voxelIndex], blockedFaces[neighborIndex], slot))
                        continue;

                    if (skipped != null && HoldsUnregisteredGas(chunk, neighborIndex, tables.GasCount))
                        continue;

                    donorCount++;
                    donorTemperatureSum += ignitedVolumeTemps[neighborIndex];
                    continue;
                }

                if (!chunks.TryGet(new AtmosChunkHandle(chunk.Position + direction), out AtmosSolverChunk neighbor))
                    continue;

                // Solve made the ignition arrays of each chunk that it reacted. For a chunk that Solve did not react,
                // this call makes the percent array.
                FlatArray<Scalar> neighborPercents = neighbor.Get(ReactionIgnition.Fields.Percent);
                Int3 neighborDimensions = neighborPercents.Dimensions;
                int wrappedIndex = neighborPercents.GetIndexUnsafe((neighborPosition + neighborDimensions) % neighborDimensions);
                if (!(neighborPercents[wrappedIndex] >= 1f))
                    continue;

                if ((restricted || neighbor.HasRestrictedFaces) &&
                    VoxelFaceDirections.IsFaceBlocked(blockedFaces[voxelIndex], neighbor.BlockedFaces[wrappedIndex], slot))
                    continue;

                if (HoldsUnregisteredGas(neighbor, wrappedIndex, tables.GasCount))
                    continue;

                FlatArray<Kelvin> neighborTemps = neighbor.Get(ReactionIgnition.Fields.IgnitedVolumeTemperature);
                donorCount++;
                donorTemperatureSum += neighborTemps[wrappedIndex];
            }

            if (donorCount == 0)
                continue;

            // Volume-weighted flame temperature of what was already burning plus the new kernel.
            Kelvin ownTemperature = ownFraction > 0f
                ? (ignitedVolumeTemps[voxelIndex] > 0f ? ignitedVolumeTemps[voxelIndex] : temperatures[voxelIndex])
                : 0f;

            Kelvin donorTemperature = donorTemperatureSum / donorCount;
            ignitedVolumeTemps[voxelIndex] =
                (ownFraction * ownTemperature + (seedFraction - ownFraction) * donorTemperature) / seedFraction;

            ignitionPercents[voxelIndex] = seedFraction;
            seeded = true;
        }

        if (skipped != null)
            ArrayPool<bool>.Shared.Return(skipped);

        // The writer of the chunk closed before this pass and did not always write a voxel, so this pass marks the
        // chunk.
        if (seeded)
            chunk.MarkChanged();
    }

    // Energy of the mixture at its current temperature: sum of moles * Cv * T over gases.
    private static Joule ExtractHeat(
        ReadOnlySpan<Mole> mixtureVector, ref readonly Kelvin temperature, int mixtureLength, ReactionTables tables)
    {
        ReadOnlySpan<JoulePerMoleKelvin> heatCapacities = tables.HeatCapacities;
        Joule result = 0f;
        for (int i = 0; i < mixtureLength; i++)
        {
            if (mixtureVector[i] == 0)
                continue;

            result += mixtureVector[i] * temperature * heatCapacities[i];
        }

        return result;
    }

    // Same per-gas sum as ExtractHeat, without the temperature factor.
    // Used after the mixture's composition has changed, to convert the unchanged total energy back into a temperature.
    private static JoulePerKelvin ComputeHeatCapacity(ReadOnlySpan<Mole> mixtureVector, int mixtureLength, ReactionTables tables)
    {
        ReadOnlySpan<JoulePerMoleKelvin> heatCapacities = tables.HeatCapacities;
        JoulePerKelvin result = 0f;
        for (int i = 0; i < mixtureLength; i++)
        {
            if (mixtureVector[i] == 0)
                continue;

            result += mixtureVector[i] * heatCapacities[i];
        }

        return result;
    }

    private static SquareMetrePerSecond ComputeThermalDiffusivity(
        ReadOnlySpan<Mole> mixtureVector, int mixtureLength, CubicMetre volume, Kelvin temperature, ReactionTables tables)
    {
        SquareMetrePerSecond result = 0f;
        JoulePerKelvin oldHeatCapacity = ComputeHeatCapacity(mixtureVector, mixtureLength, tables);
        Mole totalMoles = 0f;
        MoleWattsPerMeterKelvin moleWeightedConductivity = 0f;
        for (int i = 0; i < mixtureLength; i++)
        {
            if (!(mixtureVector[i] > 0f))
                continue;

            totalMoles += mixtureVector[i];
            WattsPerMeterKelvin referenceThermalConductivity = tables.GetThermalConductivity(i);
            moleWeightedConductivity += mixtureVector[i] * GetThermalConductivity(referenceThermalConductivity, temperature);
        }

        if (!(totalMoles > 0f) || !(oldHeatCapacity > 0f) || !(volume > 0f))
            return result;

        // Mole-fraction weighted conductivity of the mixture, divided by the volumetric heat capacity
        // (oldHeatCapacity / volume).
        WattsPerMeterKelvin conductivity = moleWeightedConductivity / totalMoles;
        // C_V + nR for C_P
        result = conductivity * volume / (oldHeatCapacity + AtmosPhysicalConstants.MolarGasConstant * totalMoles);
        return result;
    }

    private static WattsPerMeterKelvin GetThermalConductivity(WattsPerMeterKelvin referenceThermalConductivity, Kelvin temperature)
    {
        // TODO: Is 0.7 the correct temperature exponent? It is approximately 0.5 for monatomic gases and a maximum of 1
        // for complex gases. Most published conductivities are at the reference temperature of 300 K.
        float ReferenceConductivityTemperature = 300f;
        float ThermalConductivityExponent = 0.7f;
        // Conductivity increases approximately as a power of temperature. The stored value is the value at the
        // reference temperature.
        Scalar temperatureRatio = temperature / ReferenceConductivityTemperature;
        return referenceThermalConductivity * MathF.Pow(temperatureRatio, ThermalConductivityExponent);
    }

    /// <summary>
    ///     Reacts the gas mixture of one voxel for <paramref name="deltaTime" />, in place, at the configured voxel
    ///     volume.
    /// </summary>
    /// <param name="deltaTime">The time span of the reactions.</param>
    /// <param name="mixtureVector">
    ///     The mole quantity of the voxel for each registered gas, indexed by gas ID. The method updates it in place
    ///     with the result of the reactions.
    /// </param>
    /// <param name="currentTemperature">The temperature, updated in place for the mixture after the reactions.</param>
    /// <param name="ignitionPercent">
    ///     Fraction of the voxel that burns (0..1), updated in place. While it is above 0, each ignition reaction runs
    ///     in that sub-volume at <paramref name="ignitedVolumeTemp" /> when that rate is faster than the rate across
    ///     the voxel. <see cref="ApplyIgnitionSource" /> adds an ignition source before this call.
    /// </param>
    /// <param name="ignitedVolumeTemp">Temperature of the burning fraction, updated in place.</param>
    /// <param name="reactionFeedback">
    ///     Optional accumulator, indexed by reaction ID, that the method increases by the number of times that each
    ///     reaction fired.
    /// </param>
    /// <param name="tables">The reaction tables of the configuration to react against.</param>
    /// <param name="mixtureLength">
    ///     The number of registered gases, that is, the length of <paramref name="mixtureVector" /> that the method
    ///     uses.
    /// </param>
    internal static void ProcessVoxel(
        Second deltaTime, Span<Mole> mixtureVector, ref Kelvin currentTemperature, ref Scalar ignitionPercent,
        ref Kelvin ignitedVolumeTemp,
        Mole[]? reactionFeedback, ReactionTables tables, int mixtureLength)
    {
        ProcessMixtureCore(
            deltaTime,
            mixtureVector,
            ref currentTemperature,
            ref ignitionPercent,
            ref ignitedVolumeTemp,
            tables.VoxelVolume,
            tables.VoxelVolume,
            reactionFeedback,
            mixtureLength,
            tables,
            out _);
    }

    /// <summary>
    ///     Does the actual per-voxel reaction work against prebuilt <paramref name="tables" />.
    /// </summary>
    /// <remarks>
    ///     <paramref name="heat" /> receives the heat that the reactions release, <c>Σ EnergyBalance · speed</c>, in
    ///     joules, or zero when nothing reacts. <paramref name="currentTemperature" /> is the temperature that the
    ///     flame state uses. The write-back calculates the stored temperature from the heat.
    ///     <paramref name="volume" /> is the gas volume, which sets the concentrations and the moles that react.
    ///     <paramref name="frontVolume" /> sets only the length that the flame front crosses.
    /// </remarks>
    private static void ProcessMixtureCore(
        Second deltaTime, Span<Mole> mixtureVector, ref Kelvin currentTemperature, ref Scalar ignitionPercent,
        ref Kelvin ignitedVolumeTemp, CubicMetre volume, CubicMetre frontVolume,
        Mole[]? reactionFeedback, int mixtureLength, ReactionTables tables, out Joule heat)
    {
        heat = 0f;
        var reactions = tables.Reactions;
        GasReactionData[] gasData = tables.GasData;

        // The voxel volume, a cell volume and a gas volume are always finite and positive, so only the timestep needs
        // checking.
        if (!float.IsFinite(deltaTime))
            return;

        // Other solvers only ever change the mean temperature, so make sure the burning sub-volume's
        // state is still valid against it before it feeds the rate calculation.
        SanitizeIgnition(currentTemperature, ref ignitionPercent, ref ignitedVolumeTemp);

        Joule initialEnergy = ExtractHeat(mixtureVector, ref currentTemperature, mixtureLength, tables);
        int reactionCount = reactions.Count;
        Mole[] reactionSpeeds = RentReactionSpeeds(reactionCount);
        ConcentrationPerSecond64[] intrinsicRates = RentIntrinsicRates(reactionCount);

        Array.Clear(reactionSpeeds, 0, reactionCount);
        Array.Clear(intrinsicRates, 0, reactionCount);
        // The code below calculates the reaction speeds in sequence.
        // reactionCount is usually a small number, too small for a parallel dispatch.
        // This is more important for a dispatch one time for each voxel, from a voxel worker that runs in parallel.
        Kelvin temperature = currentTemperature; //to stop warning about the later change of currentTemperature.
        bool flameActive = ignitionPercent > 0f;
        // This flag stays true unless an ignition reaction burns faster in the flame than across the full voxel.
        bool bulkDominates = flameActive;

        // The flame speed is how fast a flame can move through this gas. It comes from the intrinsic rate at which the
        // ignition reactions consume the limiting reactant at the flame temperature. The calculation uses the mixture
        // from before the reactions. A voxel with a flame calculates it here. A voxel without a flame calculates it
        // lower in this method, and only when its ignition reactions release energy.
        MetrePerSecond flameSpeed = 0f;
        bool sustained = false;
        // The flame moves while the reactions run, so they take place across the average of the burning
        // fraction at the start and at the end of the tick, not just the fraction the flame started with.
        Scalar burningFraction = ignitionPercent;
        Scalar grownIgnitionPercent = ignitionPercent;
        if (flameActive)
        {
            for (int reactionId = 0; reactionId < reactionCount; reactionId++)
            {
                if (!reactions.GetReactionIsIgnition(reactionId))
                    continue;

                ConcentrationPerSecond64 intrinsicRate = reactions.GetRateConstant(reactionId, ignitedVolumeTemp);
                if (!double.IsNormal(intrinsicRate) || intrinsicRate <= 0f)
                    continue;

                intrinsicRates[reactionId] = tables.RateFactors[reactionId].Apply(mixtureVector, volume, intrinsicRate);
            }

            PerSecond depletionRate = ComputeDepletionRate(mixtureVector, mixtureLength, volume, reactions, gasData, intrinsicRates);
            Kelvin conductivityTemperature = (currentTemperature + ignitedVolumeTemp) / 2f;
            SquareMetrePerSecond thermalDiffusivity = ComputeThermalDiffusivity(
                mixtureVector,
                mixtureLength,
                volume,
                conductivityTemperature,
                tables);

            flameSpeed = ComputeFlameSpeed(tables, depletionRate, thermalDiffusivity);
            sustained = flameSpeed >= tables.MinimumFlameSpeed;

            // Signed front advance in edge lengths: the flame grows at the flame speed while it is
            // sustained, and recedes by how far the speed falls short of the minimum otherwise.
            // The edge is cbrt(frontVolume), the whole voxel for a grid voxel. When the obstruction is evenly
            // spread, the gas has the cross-section (volume / frontVolume) * A over the full edge, so a front of
            // depth d burns d / edge of the gas. The edge of the gas volume alone, cbrt(volume), would move the front too fast in an
            // occupied voxel.
            MetrePerSecond frontSpeed = sustained ? flameSpeed : flameSpeed - tables.MinimumFlameSpeed;
            Scalar frontAdvance = frontSpeed * deltaTime / MathF.Cbrt(frontVolume);
            grownIgnitionPercent = GrowIgnition(ignitionPercent, frontAdvance);
            burningFraction = (ignitionPercent + grownIgnitionPercent) / 2f;
        }

        for (int reactionId = 0; reactionId < reactionCount; reactionId++)
        {
            ConcentrationPerSecond rate = reactions.GetRateConstant(reactionId, temperature);
            if (flameActive && reactions.GetReactionIsIgnition(reactionId))
            {
                ConcentrationPerSecond flameRate = reactions.GetRateConstant(reactionId, ignitedVolumeTemp) * burningFraction;
                // Only uses the flame rate is the reaction would be faster then the bulk rate
                if (flameRate > rate)
                    bulkDominates = false;

                rate = MathF.Max(flameRate, rate);
            }

            if (!float.IsNormal(rate) || rate <= 0f)
                continue;

            ref readonly var factors = ref tables.RateFactors[reactionId];
            ConcentrationPerSecond64 rate64 = factors.Apply(mixtureVector, volume, rate);

            // Without a flame the whole voxel is reacting, so this is the rate a flame would have to beat.
            // It has to be the rate with the concentration factors applied, like the flame's intrinsic rates.
            if (!flameActive && reactions.GetReactionIsIgnition(reactionId))
                intrinsicRates[reactionId] = rate64;

            Mole64 speed = rate64 * deltaTime * volume;
            if (double.IsNaN(speed) || speed <= 0.0)
                continue;

            if (speed > MaxReactionSpeed)
            {
                if (!factors.ConsumesAnything)
                    continue;

                speed = MaxReactionSpeed;
            }

            reactionSpeeds[reactionId] = (Mole)speed;
        }

        bool anyReaction = false;
        for (int i = 0; i < reactionCount; i++)
        {
            if (reactionSpeeds[i] <= 0f)
                continue;

            anyReaction = true;
            break;
        }

        if (!anyReaction)
        {
            // Nothing can burn here, so any ignition (its own or spread in from a neighbor) dies out.
            ignitionPercent = 0f;
            ignitedVolumeTemp = 0f;
            return;
        }

        var limiter = new ReactionLimiter(
            mixtureVector[..mixtureLength], reactionSpeeds.AsSpan(0, reactionCount), tables,
            flameActive && !bulkDominates, burningFraction);
        if (!limiter.TryLimit(initialEnergy))
        {
            // The loop did not reach a non-overdrawn state within budget.
            // Skip this voxel's reactions this tick rather than risk overdraw. The next tick retries.
            Debug.Assert(false, "Reaction material/energy limiter failed to converge within its iteration budget.");
            return;
        }

        Joule energyDelta = 0f;
        Joule ignitionEnergyDelta = 0f;
        for (int j = 0; j < reactionCount; j++)
        {
            energyDelta += reactions.GetEnergyBalance(j) * reactionSpeeds[j];
            ignitionEnergyDelta += reactions.GetReactionIsIgnition(j) ? reactions.GetEnergyBalance(j) * reactionSpeeds[j] : 0;
        }

        // Without a flame, check whether the reactions that are running could keep one going. This also
        // needs the mixture from before the reactions are applied.
        if (!flameActive && ignitionEnergyDelta > 0f)
        {
            PerSecond depletionRate = ComputeDepletionRate(mixtureVector, mixtureLength, volume, reactions, gasData, intrinsicRates);
            SquareMetrePerSecond thermalDiffusivity = ComputeThermalDiffusivity(
                mixtureVector,
                mixtureLength,
                volume,
                currentTemperature,
                tables);

            flameSpeed = ComputeFlameSpeed(tables, depletionRate, thermalDiffusivity);
            sustained = flameSpeed >= tables.MinimumFlameSpeed;
        }

        ReadOnlySpan<Mole> extents = reactionSpeeds.AsSpan(0, reactionCount);
        for (int i = 0; i < mixtureLength; i++)
            mixtureVector[i] = gasData[i].ApplyChanges(mixtureVector[i], extents);

        if (reactionFeedback != null)
        {
            for (int j = 0; j < reactionCount; j++)
            {
                reactionFeedback[j] += reactionSpeeds[j];
            }
        }

        heat = energyDelta;
        Joule energy = Math.Max(0, energyDelta + initialEnergy);
        // Adjust temperature from the heat value, using the post-reaction mixture's heat capacity.
        // The composition changed above, so the capacity used to extract heat no longer applies.
        JoulePerKelvin heatCapacity = ComputeHeatCapacity(mixtureVector, mixtureLength, tables);
        if (heatCapacity > 0f)
            currentTemperature = energy / heatCapacity;

        if (ignitionPercent > 0f)
        {
            if (ignitionEnergyDelta <= 0f || !(heatCapacity > 0f) || (bulkDominates && !sustained))
            {
                // The flame stopped releasing energy, or the gas can still react but not fast enough to
                // keep a flame going: it is out. The gas itself keeps reacting normally.
                ignitionPercent = 0f;
                ignitedVolumeTemp = 0f;
            }
            else if (bulkDominates)
            {
                // Burning the whole voxel is at least as fast as the flame kernel, so stop tracking a
                // sub-volume and treat the whole voxel as ignited.
                ignitionPercent = 1f;
                ignitedVolumeTemp = currentTemperature;
            }
            else if (grownIgnitionPercent <= MinimumIgnitionPercent)
            {
                ignitionPercent = 0f;
                ignitedVolumeTemp = 0f;
            }
            else
            {
                // The burning sub-volume gets its share of the voxel's energy plus all the energy the
                // ignition reactions released, which only ever happens inside the flame.
                Joule ignitionEnergy = initialEnergy * grownIgnitionPercent +
                                       (energyDelta - ignitionEnergyDelta) * grownIgnitionPercent +
                                       ignitionEnergyDelta;

                JoulePerKelvin ignitionHeatCapacity = heatCapacity * grownIgnitionPercent;
                ignitedVolumeTemp = ignitionEnergy / ignitionHeatCapacity;
                ignitionPercent = grownIgnitionPercent;
            }
        }
        else if (ignitionEnergyDelta > 0f && sustained)
        {
            // Usual ignition: the whole voxel was reacting at the gas temperature, fast enough to keep a flame going.
            ignitionPercent = 1f;
            ignitedVolumeTemp = currentTemperature;
        }
    }

    private readonly struct ProcessChunkAction : IAtmosParallelAction
    {
        private readonly ReactionSolver _solver;
        // The action exists for one phase in Solve, so the views do not stay after the tick.
        private readonly AtmosSolverChunks _chunks;
        private readonly ReactionTables _tables;
        private readonly int _awakeChunkCount;
        private readonly Second _deltaTime;

        internal ProcessChunkAction(
            ReactionSolver solver, AtmosSolverChunks chunks, ReactionTables tables, int awakeChunkCount,
            Second deltaTime)
        {
            _solver = solver;
            _chunks = chunks;
            _tables = tables;
            _awakeChunkCount = awakeChunkCount;
            _deltaTime = deltaTime;
        }

        public void Invoke(int index)
        {
            _solver.ProcessChunk(new GridReactionCells(_chunks[index]), _tables, _deltaTime, awakeChunkCount: _awakeChunkCount);
        }
    }

    private readonly struct TransferIgnitionAction : IAtmosParallelAction
    {
        private readonly AtmosSolverChunks _chunks;
        private readonly int[] _gridIndices;
        private readonly ReactionTables _tables;

        internal TransferIgnitionAction(AtmosSolverChunks chunks, int[] gridIndices, ReactionTables tables)
        {
            _chunks = chunks;
            _gridIndices = gridIndices;
            _tables = tables;
        }

        public void Invoke(int index)
        {
            TransferIgnition(_chunks, _gridIndices[index], _tables);
        }
    }

    /// <summary>
    ///     Reacts one mixture page.
    /// </summary>
    private readonly struct SolvePageAction : IAtmosParallelAction
    {
        private readonly ReactionSolver _solver;
        private readonly AtmosSolverGasMixtures _mixtures;
        private readonly ReactionTables _tables;
        private readonly int _awakePageCount;
        private readonly Second _deltaTime;

        internal SolvePageAction(
            ReactionSolver solver, AtmosSolverGasMixtures mixtures, ReactionTables tables, int awakePageCount,
            Second deltaTime)
        {
            _solver = solver;
            _mixtures = mixtures;
            _tables = tables;
            _awakePageCount = awakePageCount;
            _deltaTime = deltaTime;
        }

        public void Invoke(int index)
        {
            _solver.ProcessChunk(
                new PageReactionCells(_mixtures.GetPage(index)),
                _tables,
                _deltaTime,
                awakeChunkCount: _awakePageCount);
        }
    }

    /// <summary>
    ///     Commits a run of voxels' mole changes and reaction heat through the chunk's writer.
    /// </summary>
    private readonly struct ReactRangeAction(
        AtmosChunkWriter writer,
        Mole[] deltas,
        Joule64[] heats,
        int stride,
        GasKey key) : IParallelRangeAction
    {
        public void Invoke(int start, int end)
        {
            writer.React(start, end, GasRows.Interleaved(deltas, stride, key), heats);
        }
    }

    /// <summary>
    ///     Reacts a run of voxels into the chunk-wide delta matrix and heat row, and writes their flame state.
    /// </summary>
    /// <remarks>
    ///     It writes no gas state, so the moles and temperature of each voxel stay as they were until
    ///     <see cref="ReactRangeAction" />. The row of each voxel in the matrix is <c>mix − n</c> for each gas ID, the
    ///     float difference between the reacted and the stored quantity. A gas without a channel keeps its reacted
    ///     quantity.
    /// </remarks>
    private readonly struct ProcessVoxelAction<TCells>(
        ReactionSolver solver,
        TCells cells,
        Second deltaTime,
        ReactionTables tables,
        Mole[]? reactionCount,
        Mole[][]? reactionFeedbacks,
        bool[]? skipped,
        Mole[] deltas,
        Joule64[] heats,
        FlatArray<Scalar> ignitionPercents,
        FlatArray<Kelvin> ignitedVolumeTemps,
        FlatArray<CubicMetre> sourceVolumes,
        FlatArray<Kelvin> sourceTemps) : IParallelRangeAction
        where TCells : struct, IReactionCells
    {
        public void Invoke(int start, int end)
        {
            CellStorage chunk = cells.Open(out ReadOnlySpan<CubicMetre> cellVolumes);
            ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
            ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
            int gasCount = chunk.ColumnCount;
            int mixtureLength = tables.GasCount;
            CubicMetre chunkVolume = tables.VoxelVolume;
            bool ownVolumes = !cellVolumes.IsEmpty;
            Span<int> channelGasIds = gasCount <= StackGasLimit ? stackalloc int[StackGasLimit] : new int[gasCount];
            Span<Mole> storedMoles = gasCount <= StackGasLimit ? stackalloc Mole[StackGasLimit] : new Mole[gasCount];
            // The loop writes the stored moles of each voxel into its mixture vector column by column, so it reads each
            // column through the view one time for each range.
            deltas.AsSpan(start * mixtureLength, (end - start) * mixtureLength).Clear();
            int registered = 0;
            for (int i = 0; i < gasCount; i++)
            {
                ReadOnlySpan<Mole> column = chunk.ColumnMoles(i);
                int gasId = chunk.GetColumnGasId(i);
                if ((uint)gasId >= (uint)mixtureLength)
                    continue;

                channelGasIds[registered++] = gasId;
                for (int activeIndex = start; activeIndex < end; activeIndex++)
                    deltas[activeIndex * mixtureLength + gasId] = column[activeAir[activeIndex]];
            }

            // Flame state can change in a voxel whose gas does not, and then the writer does not mark the chunk.
            bool ignitionChanged = false;
            for (int activeIndex = start; activeIndex < end; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                CubicMetre volume = ownVolumes ? cellVolumes[voxelIndex] : chunkVolume;
                CubicMetre frontVolume = cells.IsMixturePage ? volume : chunkVolume;
                Kelvin temp = temperatures[voxelIndex];
                Mole[]? reactionFeedback =
                    reactionCount == null ? null : ArrayPool<Mole>.Shared.Rent(tables.Reactions.Count);
                if (reactionFeedbacks != null && reactionFeedback != null)
                {
                    Array.Clear(reactionFeedback, 0, reactionFeedback.Length);
                    reactionFeedbacks[activeIndex] = reactionFeedback;
                }

                Span<Mole> mixtureVector = deltas.AsSpan(activeIndex * mixtureLength, mixtureLength);
                heats[activeIndex] = 0d;
                if (skipped != null && skipped[activeIndex])
                {
                    mixtureVector.Clear();
                    continue;
                }

                Scalar ignitionPercent = ignitionPercents[voxelIndex];
                Kelvin ignitedVolumeTemp = ignitedVolumeTemps[voxelIndex];
                int storedPercentBits = BitConverter.SingleToInt32Bits(ignitionPercent);
                int storedTemperatureBits = BitConverter.SingleToInt32Bits(ignitedVolumeTemp);

                // A source request stays for one pass: the loop reads it and clears the slot.
                CubicMetre sourceVolume = sourceVolumes[voxelIndex];
                Kelvin sourceTemp = sourceTemps[voxelIndex];
                if (sourceVolume > 0f || sourceTemp > 0f)
                {
                    sourceVolumes[voxelIndex] = 0f;
                    sourceTemps[voxelIndex] = 0f;
                    ignitionChanged = true;
                }

                Mole content = 0f;
                for (int i = 0; i < registered; i++)
                {
                    Mole moles = mixtureVector[channelGasIds[i]];
                    storedMoles[i] = moles;
                    content += moles;
                }

                if (content <= 0.0001)
                {
                    // There is no gas to burn, so no part of this voxel stays ignited.
                    ignitionPercents[voxelIndex] = 0f;
                    ignitedVolumeTemps[voxelIndex] = 0f;
                    ignitionChanged |= (storedPercentBits | storedTemperatureBits) != 0;
                    ToDeltas(channelGasIds[..registered], storedMoles, mixtureVector);
                    continue;
                }

                // The loop applies the source before the reactions, so the reaction rate sees the small, very hot
                // volume of the source in this pass. This occurs also when the gas around it is much colder than its
                // usual ignition temperature.
                if (sourceVolume > 0f)
                {
                    ApplyIgnitionSource(
                        ref ignitionPercent,
                        ref ignitedVolumeTemp,
                        sourceTemp,
                        sourceVolume,
                        volume);
                }

                ProcessMixtureCore(
                    deltaTime,
                    mixtureVector,
                    ref temp,
                    ref ignitionPercent,
                    ref ignitedVolumeTemp,
                    volume,
                    frontVolume,
                    reactionFeedback,
                    mixtureLength,
                    tables,
                    out Joule heat);

                heats[activeIndex] = heat;
                ToDeltas(channelGasIds[..registered], storedMoles, mixtureVector);
                ignitionPercents[voxelIndex] = ignitionPercent;
                ignitedVolumeTemps[voxelIndex] = ignitedVolumeTemp;
                ignitionChanged |= BitConverter.SingleToInt32Bits(ignitionPercent) != storedPercentBits ||
                                   BitConverter.SingleToInt32Bits(ignitedVolumeTemp) != storedTemperatureBits;

                // Benign race: every writer stores true.
                if (ignitionPercent >= 1f)
                    solver._anyFullyIgnited = true;
            }

            if (ignitionChanged)
                cells.MarkChanged();
        }

        private static void ToDeltas(
            ReadOnlySpan<int> channelGasIds, ReadOnlySpan<Mole> storedMoles, Span<Mole> mixtureVector)
        {
            for (int i = 0; i < channelGasIds.Length; i++)
                mixtureVector[channelGasIds[i]] -= storedMoles[i];
        }
    }
}
