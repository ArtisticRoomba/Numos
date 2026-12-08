using System.Buffers;
using System.Diagnostics;
using System.Numerics.Tensors;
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
    ///     Opens the live view of the chunk or page.
    /// </summary>
    /// <param name="cellVolumes">
    ///     The volume of every cell, indexed by voxel, for a mixture page. Empty for a grid chunk, whose voxels have the
    ///     configured voxel volume.
    /// </param>
    CellStorage Open(out ReadOnlySpan<float> cellVolumes);

    /// <summary>
    ///     Opens the writer that commits the pass, and creates the listed gases' channels in list order.
    /// </summary>
    AtmosChunkWriter BeginWrite(ReadOnlySpan<int> gasIdsNeedingChannels);

    /// <summary>
    ///     Gets the storage of a field, and creates it on first use.
    /// </summary>
    FlatArray<T> Get<T>(ChunkField<T> field);

    /// <summary>
    ///     Sets the transport sleep timer of a grid chunk to zero. A mixture page has no timer.
    /// </summary>
    void ResetSleepTimer();

    /// <summary>
    ///     Marks a grid chunk changed after a write to its ignition fields. Safe from parallel workers.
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
    // A value lives for one call of the stage's Solve, so the view never outlives the tick.
    private readonly AtmosSolverChunk _chunk;

    internal GridReactionCells(AtmosSolverChunk chunk)
    {
        _chunk = chunk;
    }

    public CellStorage Open(out ReadOnlySpan<float> cellVolumes)
    {
        cellVolumes = default;
        return new CellStorage(_chunk);
    }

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
///     Runs the <c>gas-reactions</c> stage: the configured <see cref="GasReactionConfig" /> reactions in every
///     active-air voxel, flame growth, and the spread of ignition to face neighbors. Then it reacts every standalone
///     gas mixture.
/// </summary>
/// <remarks>
///     <para>
///         Each simulation runs one parallel phase over its chunks, in the order of
///         <see cref="AtmosWorldSolverContext.Simulations" />, and then its ignition transfer. The mixture pages come
///         last. Mixture cells have no neighbors, so ignition never spreads between them. A host that replaces this
///         stage handles the standalone mixtures itself.
///     </para>
///     <para>
///         A chunk reacts whenever it has active-air voxels, asleep or not. Each chunk and page commits through one
///         <see cref="AtmosChunkWriter.React" /> writer, so a voxel that the reactions do not change keeps its state
///         bit for bit. A sleeping chunk whose gas changes wakes before the ignition transfer, which skips sleeping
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
    // Radius factor of a sphere measured against its volume fraction of the voxel:
    // fraction = (4/3 * pi) * (r / edge)^3, so cbrt(fraction) = (4/3 * pi)^(1/3) * r / edge.
    private static readonly Scalar SphereRadiusFactor = MathF.Cbrt(4f * MathF.PI / 3f);

    // A flame smaller than this is treated as burnt out.
    private const Scalar MinimumIgnitionPercent = 1e-9f;

    // If the seed is set above this it will break as it could then spread many voxels in one tick.
    private const Scalar MaximumSeedFraction = 0.5f;

    // Rates that overflow (trace gases with negative exponents) saturate here instead of being dropped.
    // The material limiter then scales them back to what is available.
    // The value must stay below float.MaxValue so the stored speed is finite.
    // Only reactions with a consumed input saturate, because nothing else would limit them.
    private const double MaxReactionSpeed = 1e30;

    // The channel count up to which the voxel pass keeps its per-channel tables on the stack.
    private const int StackGasLimit = 64;

    // ProcessVoxel runs once per voxel from an already-parallel worker (thousands of calls per chunk per tick).
    // reactionCount is typically a handful of entries.
    // Renting that tiny array from ArrayPool<T>.Shared on every call adds pool bookkeeping to the hottest loop.
    // No other thread ever sees the buffer, so the pool gives no benefit.
    // A per-thread scratch buffer that grows to the high-water mark removes the round trip.
    [ThreadStatic]
    private static Mole[]? _reactionSpeedsScratch;
    // Per-thread scratch for the intrinsic (unscaled) rate of every ignition reaction, same reasoning as
    // _reactionSpeedsScratch above.
    // Maybe super mem inefficient.
    [ThreadStatic]
    private static ConcentrationPerSecond64[]? _intrinsicRatesScratch;

    // ReactionTables.Get rebuilds the tables when the configuration snapshot changes. A restore that keeps the snapshot
    // keeps them, so a host that rewinds every tick does not rebuild them every tick.
    [NumosIgnore]
    private ReactionTables? _tables;

    // Set by the voxel pass of one simulation if any voxel is completely ignited, so the transfer pass costs nothing
    // otherwise.
    [NumosIgnore]
    private volatile bool _anyFullyIgnited;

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
            // A page never sleeps.
            if (mixtures.GetPage(index).ActiveAirIndices.Length > 0)
                awakePageCount++;
        }

        AtmosParallel.Run(pageCount, new SolvePageAction(this, mixtures, tables, awakePageCount, deltaTime));
    }

    private void SolveSimulation(
        AtmosWorldSolverContext context, AtmosSolverChunks chunks, ReactionTables tables, Second deltaTime)
    {
        // Tells ProcessChunk whether this per-chunk dispatch already saturates the worker pool.
        // A single dense chunk only has per-voxel work to offer, so its write-back pass needs its own parallelism.
        // Once enough awake chunks occupy every worker, a second layer of parallelism inside each chunk is overhead.
        int chunkCount = chunks.Count;
        int awakeChunkCount = 0;
        for (int index = 0; index < chunkCount; index++)
        {
            AtmosSolverChunk chunk = chunks[index];
            if (chunk.IsAwake && chunk.ActiveAirIndices.Length > 0)
                awakeChunkCount++;
        }

        _anyFullyIgnited = false;
        AtmosParallel.Run(chunkCount, new ProcessChunkAction(this, chunks, tables, awakeChunkCount, deltaTime));

        // The transfer skips sleeping chunks. The run above has woken the chunks that the reactions changed.
        if (tables.IgnitionTransferEnabled && _anyFullyIgnited)
            AtmosParallel.Run(chunkCount, new TransferIgnitionAction(chunks, tables));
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
    /// <param name="voxelVolume">Volume of the whole voxel.</param>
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
    /// <param name="frontAdvance">Signed distance the front travels this tick, in voxel edge lengths.</param>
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
    ///     Estimates the flame speed from the thermal flame theory <c>speed = scale * sqrt(diffusivity * rate)</c>,
    ///     where the rate is how fast the limiting reactant is being used up.
    /// </summary>
    /// <param name="tables">Supplies the flame speed scale.</param>
    /// <param name="depletionRate">Fractional depletion rate of the limiting reactant, see <see cref="ComputeDepletionRate" />.</param>
    /// <param name="thermalDiffusivity">Thermal diffusivity of the gas, see <see cref="ComputeThermalDiffusivity" />.</param>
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
    ///     Runs the reaction solver over every active-air voxel of one grid chunk and writes the results back.
    /// </summary>
    /// <param name="chunk">The chunk whose voxels should react.</param>
    /// <param name="tables">The reaction tables of the run's configuration.</param>
    /// <param name="deltaTime">Over which timespan reactions should occur.</param>
    /// <param name="reactionCount">
    ///     Optional accumulator, index = reaction ID, incremented by how many times each reaction fired
    ///     across the whole chunk. Pass null to skip collecting this.
    /// </param>
    /// <param name="awakeChunkCount">See <see cref="ProcessChunk{TCells}" />.</param>
    internal void ProcessChunk(
        AtmosSolverChunk chunk, ReactionTables tables, Second deltaTime, Mole[]? reactionCount = null,
        int awakeChunkCount = 1)
    {
        ProcessChunk(new GridReactionCells(chunk), tables, deltaTime, reactionCount, awakeChunkCount);
    }

    /// <summary>
    ///     Runs the reaction solver over every active-air voxel in one chunk or page and writes the results back.
    /// </summary>
    /// <param name="cells">The chunk or page whose voxels should react.</param>
    /// <param name="tables">The reaction tables of the run's configuration.</param>
    /// <param name="deltaTime">Over which timespan reactions should occur.</param>
    /// <param name="reactionCount">
    ///     Optional accumulator, index = reaction ID, incremented by how many times each reaction fired
    ///     across the whole chunk. Pass null to skip collecting this.
    /// </param>
    /// <param name="awakeChunkCount">
    ///     How many awake, gas-bearing chunks <see cref="Solve" /> is dispatching in this phase.
    ///     Below worker count, this chunk's write-back pass parallelizes across voxels to help fill idle workers.
    ///     At or above it, the outer per-chunk dispatch already saturates the pool, so the pass runs sequentially.
    ///     Defaults to 1 (parallelize) for callers processing a single chunk directly.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The voxel pass stores each voxel's mole change <c>Δn = mix − n</c> and its reaction heat. One
    ///         <see cref="AtmosChunkWriter.React" /> writer then commits them, and its
    ///         <see cref="AtmosChunkWriter.Complete" /> advances the revision of a chunk that changed. A sleeping chunk
    ///         that changed wakes at once on the tick thread, or else when the outermost
    ///         <see cref="AtmosParallel.Run{TAction}" /> returns. An awake chunk that changed gets its sleep timer
    ///         reset here.
    ///     </para>
    /// </remarks>
    internal void ProcessChunk<TCells>(
        TCells cells, ReactionTables tables, Second deltaTime, Mole[]? reactionCount = null, int awakeChunkCount = 1)
        where TCells : struct, IReactionCells
    {
        CellStorage chunk = cells.Open(out ReadOnlySpan<CubicMetre> _);

        // Restricted to ActiveAirIndices, like ThermalDiffusionSolver and PhaseChangeSolver.
        int activeAirCount = chunk.ActiveAirIndices.Length;
        if (activeAirCount == 0)
            return;

        int mixtureLength = tables.GasCount;

        // Registry compatibility is uniform across the chunk. Reject before any worker writes flame state.
        int gasCount = chunk.ColumnCount;
        for (int gas = 0; gas < gasCount; gas++)
        {
            if ((uint)chunk.GetColumnGasId(gas) >= (uint)mixtureLength)
                return;
        }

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
                deltas,
                heats,
                ignitionPercents,
                ignitedVolumeTemps,
                sourceVolumes,
                sourceTemps));

        int[] newGases = ArrayPool<int>.Shared.Rent(mixtureLength);
        int newGasCount = FindNewGases(chunk, deltas, activeAirCount, mixtureLength, newGases);
        bool awake = chunk.IsAwake;
        AtmosChunkWriter writer = cells.BeginWrite(newGases.AsSpan(0, newGasCount));
        ArrayPool<int>.Shared.Return(newGases);

        // The commit is O(activeAirCount * channels) and does not shrink with worker count. Run serially, it caps
        // scaling for a dense chunk that is the only source of parallel work
        // (see DenseChunkReactionParallelScalingBenchmarks). Each voxel touches only its own slots, so the commit
        // splits across workers when the per-chunk dispatch leaves some of them idle. awakeChunkCount does not count sleeping
        // chunks, so it cannot tell whether workers are idle when this chunk is asleep, and the commit runs serially.
        var react = new ReactRangeAction(writer, deltas, heats, mixtureLength);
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

    /// <summary>
    ///     Lists the gases with a positive delta that the chunk has no channel for, voxel-major and then by ascending
    ///     gas ID. The list fixes the order of the new channels, which is replay state.
    /// </summary>
    /// <returns>The number of gases written to <paramref name="newGases" />.</returns>
    private static int FindNewGases(
        scoped in CellStorage chunk, Mole[] deltas, int activeAirCount, int mixtureLength, int[] newGases)
    {
        int gasCount = chunk.ColumnCount;
        int missing = mixtureLength - gasCount;
        if (missing <= 0)
            return 0;

        bool[] listed = ArrayPool<bool>.Shared.Rent(mixtureLength);
        Array.Clear(listed, 0, mixtureLength);
        for (int gas = 0; gas < gasCount; gas++)
            listed[chunk.GetColumnGasId(gas)] = true;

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
    ///     Lets a completely ignited voxel start a flame kernel in its face neighbors. Only voxels that are ignited across their
    ///     whole volume (which implies a sustained flame) donate, and a receiver only gets a small kernel
    ///     that then grows, recedes or dies by its own gas's flame speed.
    ///     This is a single pass with no double buffering. Donors are never written here, and a receiver
    ///     is only ever written with a kernel below 1, so no voxel can change from receiver to donor
    ///     while the pass runs.
    /// </summary>
    /// <param name="chunks">The chunks of the simulation, for the neighbor lookup.</param>
    /// <param name="index">The chunk whose voxels receive ignition from their neighbors.</param>
    /// <param name="tables">Supplies the seed fraction.</param>
    /// <remarks>
    ///     A donor behind a blocked face does not count. A face with a permeability below 1 lets the flame through.
    /// </remarks>
    internal static void TransferIgnition(AtmosSolverChunks chunks, int index, ReactionTables tables)
    {
        // TODO: This currently finds donors from neighbours, it should really find neighbours from donors
        // This is not trivial with parralisation in mind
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

        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            Scalar ownFraction = ignitionPercents[voxelIndex];
            if (ownFraction >= seedFraction)
                continue;

            Int3 position = ignitionPercents.GetPosition(voxelIndex);
            int donorCount = 0;
            Kelvin donorTemperatureSum = 0f;
            for (int face = 0; face < 6; face++)
            {
                // TODO: This is a bad way to do this, it should do something similar to advection
                Int3 direction = Int3.CardinalOffsets[face];

                // CardinalOffsets lists +X, -X, +Y, -Y, +Z, -Z, so flipping the low bit gives the direction slot.
                int slot = face ^ 1;
                Int3 neighborPosition = position + direction;
                if (neighborPosition.IsWithin(dimensions))
                {
                    // Interior faces skip the per-chunk array lookups.
                    int neighborIndex = ignitionPercents.GetIndexUnsafe(neighborPosition);
                    if (!(ignitionPercents[neighborIndex] >= 1f))
                        continue;

                    if (restricted &&
                        VoxelFaceDirections.IsFaceBlocked(blockedFaces[voxelIndex], blockedFaces[neighborIndex], slot))
                        continue;

                    donorCount++;
                    donorTemperatureSum += ignitedVolumeTemps[neighborIndex];
                    continue;
                }

                // This is kinda bad
                // Finds the chunk each time
                // Should use something similar to advection solver
                if (!chunks.TryGet(new AtmosChunkHandle(chunk.Position + direction), out AtmosSolverChunk neighbor))
                    continue;

                // Solve created the ignition arrays of every chunk that it reacted. A chunk that it skipped gets its
                // percent array here.
                FlatArray<Scalar> neighborPercents = neighbor.Get(ReactionIgnition.Fields.Percent);
                Int3 neighborDimensions = neighborPercents.Dimensions;
                int wrappedIndex = neighborPercents.GetIndexUnsafe((neighborPosition + neighborDimensions) % neighborDimensions);
                if (!(neighborPercents[wrappedIndex] >= 1f))
                    continue;

                if ((restricted || neighbor.HasRestrictedFaces) &&
                    VoxelFaceDirections.IsFaceBlocked(
                        blockedFaces[voxelIndex], neighbor.BlockedFaces[wrappedIndex], slot))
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

        // The chunk's writer closed before this pass and may have written no voxel, so the pass marks the chunk.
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
        // TODO: Magic numbers
        // These are the reference temp of thermal conductivity. Most online values will be listed at this temp
        // The exponent is the relationship with temp, it is 0.5 for mono atomic gasses but higher up to 1 for more complex gasses.
        // 0.7 used as a middle ground, this should probably have a better reason for 0.7.
        float ReferenceConductivityTemperature = 300f;
        float ThermalConductivityExponent = 0.7f;
        // Conductivity rises roughly as a power of temperature. The stored value is the one at the reference temperature.
        Scalar temperatureRatio = temperature / ReferenceConductivityTemperature;
        return referenceThermalConductivity * MathF.Pow(temperatureRatio, ThermalConductivityExponent);
    }

    /// <summary>
    ///     Reacts one voxel's gas mixture over <paramref name="deltaTime" />, in place, at the configured voxel volume.
    /// </summary>
    /// <param name="deltaTime">Over which timespan reactions should occur.</param>
    /// <param name="mixtureVector">
    ///     The voxel's mole amount for every registered gas, indexed by gas ID.
    ///     The method updates it in place to reflect the reactions that occurred.
    /// </param>
    /// <param name="currentTemperature">Temperature, updated in place to reflect the post-reaction mixture.</param>
    /// <param name="ignitionPercent">
    ///     Fraction of the voxel that is burning (0..1), updated in place. While it is above 0, all
    ///     reactions take place inside that sub-volume at <paramref name="ignitedVolumeTemp" />.
    ///     Use <see cref="ApplyIgnitionSource" /> beforehand to add an ignition source.
    /// </param>
    /// <param name="ignitedVolumeTemp">Temperature of the burning fraction, updated in place.</param>
    /// <param name="reactionFeedback">
    ///     Optional accumulator, indexed by reaction ID, incremented by how many times each reaction fired.
    /// </param>
    /// <param name="tables">The reaction tables of the configuration to react against.</param>
    /// <param name="mixtureLength">The number of registered gases, i.e. the valid length of <paramref name="mixtureVector" />.</param>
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
    ///     flame state uses. The write-back computes the stored temperature from the heat instead.
    /// </remarks>
    private static void ProcessMixtureCore(
        Second deltaTime, Span<Mole> mixtureVector, ref Kelvin currentTemperature, ref Scalar ignitionPercent,
        ref Kelvin ignitedVolumeTemp, CubicMetre volume,
        Mole[]? reactionFeedback, int mixtureLength, ReactionTables tables, out Joule heat)
    {
        heat = 0f;
        var reactions = tables.Reactions;
        GasReactionData[] gasData = tables.GasData;

        // GetVoxelVolume always returns a finite positive volume, so only the timestep needs checking.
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
        // reactionCount is typically a handful of items, too few to justify a parallel dispatch.
        // That holds especially for one issued once per voxel from inside an already-parallel voxel worker.
        Kelvin temperature = currentTemperature; //to stop warning about the later change of currentTemperature.
        bool flameActive = ignitionPercent > 0f;
        // Stays true unless an ignition reaction burns faster inside the flame than across the whole voxel.
        bool bulkDominates = flameActive;

        // How fast a flame can move through this gas, from the intrinsic rate at which its limiting
        // reactant is used up at the flame temperature. Needs the mixture from before the reactions are
        // applied. A voxel with a flame calculates it here. A voxel without a flame calculates it lower in this
        // method, and only when its ignition reactions release energy.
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

                foreach (var gas in tables.RateOrder)
                    intrinsicRate = gas.ApplyRateFactors(reactionId, (Mole64)mixtureVector[gas.GasId] / volume, intrinsicRate);

                intrinsicRates[reactionId] = intrinsicRate;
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

            // Signed front advance in voxel edge lengths: the flame grows at the flame speed while it is
            // sustained, and recedes by how far the speed falls short of the minimum otherwise.
            MetrePerSecond frontSpeed = sustained ? flameSpeed : flameSpeed - tables.MinimumFlameSpeed;
            Scalar frontAdvance = frontSpeed * deltaTime / MathF.Cbrt(volume);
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

            // Preserve canonical gas-name and factor order independently of registry indices.
            ConcentrationPerSecond64 rate64 = rate;
            foreach (var gas in tables.RateOrder)
                rate64 = gas.ApplyRateFactors(reactionId, (Mole64)mixtureVector[gas.GasId] / volume, rate64);

            // Without a flame the whole voxel is reacting, so this is the rate a flame would have to beat.
            // It has to be the rate with the concentration factors applied, like the flame's intrinsic rates.
            if (!flameActive && reactions.GetReactionIsIgnition(reactionId))
                intrinsicRates[reactionId] = rate64;

            Mole64 speed = rate64 * deltaTime * volume;
            if (double.IsNaN(speed) || speed <= 0.0)
                continue;

            if (speed > MaxReactionSpeed)
            {
                if (!ConsumesAnything(gasData, reactionId))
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

        // Adjust reaction speeds so they do not consume more material than is available in a single step.
        // The loop is bounded. Each pass either zeroes out a reaction's speed or converges.
        // This many iterations is far more than any real mixture needs.
        // It still guarantees termination in a pathological state, for example moles already negative from upstream
        // float drift, which would otherwise never find scale > 0 and loop forever.
        int maxIterations = mixtureLength + reactionCount + 8;
        bool converged = false;
        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            int criticalIndex = -1;
            Mole criticalValue = 0;
            Mole criticalConsumption = 0;
            // Check which consumption might go over available material.
            for (int i = 0; i < mixtureLength; i++)
            {
                // Total gross consumption ignores any production of the same gas by the same reaction.
                // Changes is the produced-minus-consumed net, which would hide a real overdraw.
                // Only reactions that consume this gas can contribute.
                // ConsumingReactions already excludes every zero term a dense reactionCount scan would add.
                // Match Enumerable.Sum's double accumulator while preserving reaction order and float products.
                Mole64 accumulatedConsumption = 0d;
                foreach (var (reactionId, consumed) in gasData[i].ConsumingReactions)
                {
                    Mole speed = reactionSpeeds[reactionId];
                    // A flame can only burn the reactant inside it: weigh its speed against the burning
                    // share of the gas, so a small flame can't use up the whole voxel's fuel in one tick.
                    if (flameActive && !bulkDominates && reactions.GetReactionIsIgnition(reactionId))
                        speed /= burningFraction;

                    accumulatedConsumption += consumed * speed;
                }

                Mole consumption = (Mole)accumulatedConsumption;

                Mole postReactionMoles = mixtureVector[i] + consumption;
                if (postReactionMoles < criticalValue)
                {
                    criticalValue = postReactionMoles;
                    criticalConsumption = consumption;
                    criticalIndex = i;
                }
            }

            if (criticalIndex != -1)
            {
                // Scale every reaction consuming the critical gas down by the same factor.
                // The factor puts its post-reaction moles at exactly 0: scale = available / |consumption|.
                // It is clamped to [0, 1], so a gas with moles to spare never speeds up.
                Scalar scale = MathF.Min(
                    1f,
                    MathF.Max(0f, mixtureVector[criticalIndex] / Math.Abs(criticalConsumption)));

                foreach (var (reactionId, _) in gasData[criticalIndex].ConsumingReactions)
                {
                    reactionSpeeds[reactionId] = MathF.Min(reactionSpeeds[reactionId], reactionSpeeds[reactionId] * scale);
                    if (reactionSpeeds[reactionId] < 1e-10f)
                        reactionSpeeds[reactionId] = 0;
                }

                continue;
            }

            // Material is no longer overdrawn. Heat gets the same treatment.
            // Endothermic reactions (negative energy balance) cannot draw more energy than the mixture has.
            Joule energyConsumption = 0f;
            for (int i = 0; i < reactionCount; i++)
            {
                energyConsumption += MathF.Min(0, reactions.GetEnergyBalance(i)) * reactionSpeeds[i];
            }

            if (initialEnergy + energyConsumption >= 0)
            {
                converged = true;
                break;
            }

            // Scale down only the endothermic reactions, with the same "clamp to exactly enough" shape as the
            // material-limiter scale above.
            Scalar energyScale = MathF.Min(1f, MathF.Max(0f, initialEnergy / Math.Abs(energyConsumption)));
            for (int i = 0; i < reactionCount; i++)
            {
                if (reactions.GetEnergyBalance(i) >= 0)
                    continue;

                reactionSpeeds[i] = MathF.Min(reactionSpeeds[i], reactionSpeeds[i] * energyScale);
                if (reactionSpeeds[i] < 1e-10f)
                    reactionSpeeds[i] = 0;
            }
        }

        if (!converged)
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

        // Apply the mixture change. This includes heat, since all change equations contain the energy balance.
        // dN/dt = S * reactionSpeeds. Walk one reaction (matrix row) at a time.
        // Fold its whole gas column into the mixture with one lane-independent vector add.
        // This visits the same (gas, reaction) terms in the same order as a per-gas accumulation.
        // The result is bit-exact regardless of hardware SIMD width.
        Span<Mole> mixture = mixtureVector[..mixtureLength];
        for (int j = 0; j < reactionCount; j++)
            TensorPrimitives.MultiplyAdd(tables.Matrix.GetReactionRow(j), reactionSpeeds[j], mixture, mixture);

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

    // Only reached for an overflowing rate, so the per-gas scan stays off the normal path.
    private static bool ConsumesAnything(GasReactionData[] gasData, int reactionId)
    {
        foreach (var gas in gasData)
        {
            foreach (var (consumingId, consumed) in gas.ConsumingReactions)
            {
                if (consumingId == reactionId && consumed < 0f)
                    return true;
            }
        }

        return false;
    }

    private readonly struct ProcessChunkAction : IAtmosParallelAction
    {
        private readonly ReactionSolver _solver;
        // The action lives for one phase inside Solve, so the views never outlive the tick.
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
            _solver.ProcessChunk(
                new GridReactionCells(_chunks[index]), _tables, _deltaTime, awakeChunkCount: _awakeChunkCount);
        }
    }

    private readonly struct TransferIgnitionAction : IAtmosParallelAction
    {
        private readonly AtmosSolverChunks _chunks;
        private readonly ReactionTables _tables;

        internal TransferIgnitionAction(AtmosSolverChunks chunks, ReactionTables tables)
        {
            _chunks = chunks;
            _tables = tables;
        }

        public void Invoke(int index)
        {
            TransferIgnition(_chunks, index, _tables);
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
                new PageReactionCells(_mixtures.GetPage(index)), _tables, _deltaTime, awakeChunkCount: _awakePageCount);
        }
    }

    /// <summary>
    ///     Commits a run of voxels' mole changes and reaction heat through the chunk's writer.
    /// </summary>
    private readonly struct ReactRangeAction(
        AtmosChunkWriter writer, Mole[] deltas, Joule64[] heats, int mixtureLength) : IParallelRangeAction
    {
        public void Invoke(int start, int end)
        {
            writer.React(start, end, GasRows.Interleaved(deltas, mixtureLength, GasKey.GasId), heats);
        }
    }

    /// <summary>
    ///     Reacts a run of voxels into the chunk-wide delta matrix and heat row, and writes their flame state.
    /// </summary>
    /// <remarks>
    ///     It writes no gas state, so every voxel's moles and temperature stay as they were until
    ///     <see cref="ReactRangeAction" />. Each voxel's row of the matrix ends as <c>mix − n</c> per gas ID, the float
    ///     difference between the reacted and the stored amount. A gas without a channel keeps its reacted amount.
    /// </remarks>
    private readonly struct ProcessVoxelAction<TCells>(
        ReactionSolver solver,
        TCells cells,
        Second deltaTime,
        ReactionTables tables,
        Mole[]? reactionCount,
        Mole[][]? reactionFeedbacks,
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
            for (int i = 0; i < gasCount; i++)
                channelGasIds[i] = chunk.GetColumnGasId(i);

            // Each voxel's mixture vector gets its stored moles column by column, so each column is read through the
            // view once per range.
            deltas.AsSpan(start * mixtureLength, (end - start) * mixtureLength).Clear();
            for (int i = 0; i < gasCount; i++)
            {
                ReadOnlySpan<Mole> column = chunk.ColumnMoles(i);
                int gasId = channelGasIds[i];
                for (int activeIndex = start; activeIndex < end; activeIndex++)
                    deltas[activeIndex * mixtureLength + gasId] = column[activeAir[activeIndex]];
            }

            // Flame state can change in a voxel whose gas does not, and then the writer does not mark the chunk.
            bool ignitionChanged = false;
            for (int activeIndex = start; activeIndex < end; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                CubicMetre volume = ownVolumes ? cellVolumes[voxelIndex] : chunkVolume;
                Kelvin temp = temperatures[voxelIndex];
                Mole[]? reactionFeedback =
                    reactionCount == null ? null : ArrayPool<Mole>.Shared.Rent(tables.Reactions.Count);

                Scalar ignitionPercent = ignitionPercents[voxelIndex];
                Kelvin ignitedVolumeTemp = ignitedVolumeTemps[voxelIndex];
                int storedPercentBits = BitConverter.SingleToInt32Bits(ignitionPercent);
                int storedTemperatureBits = BitConverter.SingleToInt32Bits(ignitedVolumeTemp);

                // A source request lasts one tick: take it and clear the slot.
                CubicMetre sourceVolume = sourceVolumes[voxelIndex];
                Kelvin sourceTemp = sourceTemps[voxelIndex];
                if (sourceVolume > 0f || sourceTemp > 0f)
                {
                    sourceVolumes[voxelIndex] = 0f;
                    sourceTemps[voxelIndex] = 0f;
                    ignitionChanged = true;
                }

                if (reactionFeedback != null)
                    Array.Clear(reactionFeedback, 0, reactionFeedback.Length);

                if (reactionFeedbacks != null && reactionFeedback != null)
                    reactionFeedbacks[activeIndex] = reactionFeedback;

                Span<Mole> mixtureVector = deltas.AsSpan(activeIndex * mixtureLength, mixtureLength);
                Mole content = 0f;
                for (int i = 0; i < gasCount; i++)
                {
                    Mole moles = mixtureVector[channelGasIds[i]];
                    storedMoles[i] = moles;
                    content += moles;
                }

                heats[activeIndex] = 0d;
                if (content <= 0.0001)
                {
                    // No gas left to burn, so nothing can stay ignited here.
                    ignitionPercents[voxelIndex] = 0f;
                    ignitedVolumeTemps[voxelIndex] = 0f;
                    ignitionChanged |= (storedPercentBits | storedTemperatureBits) != 0;
                    ToDeltas(channelGasIds[..gasCount], storedMoles, mixtureVector);
                    continue;
                }

                // Applied before reacting, so the source's own tiny, very hot volume is what the reaction
                // rate sees this tick, even if the gas around it is far below its usual ignition temperature.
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
                    reactionFeedback,
                    mixtureLength,
                    tables,
                    out Joule heat);

                heats[activeIndex] = heat;
                ToDeltas(channelGasIds[..gasCount], storedMoles, mixtureVector);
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