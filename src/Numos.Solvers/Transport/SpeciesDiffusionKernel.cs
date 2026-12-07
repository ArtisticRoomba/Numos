using System.Runtime.CompilerServices;
using System.Buffers;
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the pooled per-chunk scratch that <see cref="SpeciesDiffusionKernel" /> reads and writes for one tick.
/// </summary>
/// <remarks>
///     <para>
///         The owning solver fills <see cref="NeighborIndices" />, <see cref="NeighborKinds" />, and
///         <see cref="NeighborCounts" /> before the kernel runs. The delta buffers are plain destination
///         accumulators.
///     </para>
///     <para>
///         Buffers that a voxel reads only for itself stay active-indexed.
///         Anything a gather reads about a <em>neighboring</em> voxel is voxel-indexed, because a neighbor is known
///         only by voxel index.
///         These buffers are <see cref="NeighborCounts" /> and <see cref="DiffusionTransfers" />.
///     </para>
/// </remarks>
internal struct DiffusionWorkspace
{
    public TransportChunk Chunk;

    /// <summary>
    ///     The chunk's writer, which <see cref="SpeciesDiffusionKernel.ApplyDeltas" /> commits through. The owning
    ///     solver opens it after <see cref="Initialize" /> or <see cref="InitializeRetained" /> and completes it.
    /// </summary>
    public AtmosChunkWriter Writer;
    public Mole[] DiffusionTransfers;

    /// <summary>
    ///     The stored moles of every active-air voxel and column at <c>column · voxelCount + voxel</c>, which
    ///     <see cref="SpeciesDiffusionKernel.PrepareDiffusion" /> copies so the gather reads no column through the chunk
    ///     view per voxel.
    /// </summary>
    public Mole[] VoxelMoles;
    public Joule64[] EnergyDeltas;
    public Mole[] MoleDeltas;
    public int[] NeighborCounts;
    public ushort[] NeighborIndices;
    public AtmosVoxelNeighborKind[] NeighborKinds;

    /// <summary>
    ///     Rents the scratch storage required to diffuse one chunk.
    /// </summary>
    /// <param name="chunk">The chunk that will own this workspace for the tick.</param>
    public void Initialize(TransportChunk chunk)
    {
        this = default;
        Chunk = chunk;
        AtmosSolverChunk view = chunk.Solver;
        int voxelCount = chunk.VoxelCount;
        int activeAirCount = view.ActiveAirIndices.Length;
        int slotCount = checked(activeAirCount * FaceDirections.Count);
        int columnCount = view.ColumnCount;
        int gasDeltaCount = checked(activeAirCount * columnCount);
        int transferCount = checked(voxelCount * columnCount);

        try
        {
            DiffusionTransfers = ArrayPool<Mole>.Shared.Rent(Math.Max(1, transferCount));
            VoxelMoles = ArrayPool<Mole>.Shared.Rent(Math.Max(1, transferCount));
            EnergyDeltas = ArrayPool<Joule64>.Shared.Rent(Math.Max(1, activeAirCount));
            MoleDeltas = ArrayPool<Mole>.Shared.Rent(Math.Max(1, gasDeltaCount));
            NeighborCounts = ArrayPool<int>.Shared.Rent(voxelCount);
            NeighborIndices = ArrayPool<ushort>.Shared.Rent(Math.Max(1, slotCount));
            NeighborKinds = ArrayPool<AtmosVoxelNeighborKind>.Shared.Rent(Math.Max(1, slotCount));
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>
    ///     Returns every buffer that <see cref="Initialize" /> rented and clears references held by the workspace.
    /// </summary>
    public void Release()
    {
        PooledBuffer.Return(DiffusionTransfers);
        PooledBuffer.Return(VoxelMoles);
        PooledBuffer.Return(EnergyDeltas);
        PooledBuffer.Return(MoleDeltas);
        PooledBuffer.Return(NeighborCounts);
        PooledBuffer.Return(NeighborIndices);
        PooledBuffer.Return(NeighborKinds);
        this = default;
    }

    /// <summary>
    ///     Prepares the workspace for one chunk and keeps its buffers across ticks.
    /// </summary>
    /// <param name="chunk">The chunk that will own this workspace for the tick.</param>
    /// <remarks>
    ///     <para>
    ///         A buffer is replaced only when it is too small, so a workspace whose owner outlives the tick stops
    ///         allocating once it has seen its largest chunk. The kernel never reads a slot it has not written
    ///         this tick and never reads a buffer's length, so reused contents and extra capacity do not change
    ///         the result.
    ///     </para>
    ///     <para>
    ///         Do not call <see cref="Release" /> on a workspace prepared this way, because the buffers did not
    ///         come from the shared pool.
    ///     </para>
    /// </remarks>
    public void InitializeRetained(TransportChunk chunk)
    {
        Chunk = chunk;
        AtmosSolverChunk view = chunk.Solver;
        int voxelCount = chunk.VoxelCount;
        int activeAirCount = view.ActiveAirIndices.Length;
        int slotCount = checked(activeAirCount * FaceDirections.Count);
        int columnCount = view.ColumnCount;
        int gasDeltaCount = checked(activeAirCount * columnCount);
        int transferCount = checked(voxelCount * columnCount);

        Grow(ref DiffusionTransfers, Math.Max(1, transferCount));
        Grow(ref VoxelMoles, Math.Max(1, transferCount));
        Grow(ref EnergyDeltas, Math.Max(1, activeAirCount));
        Grow(ref MoleDeltas, Math.Max(1, gasDeltaCount));
        Grow(ref NeighborCounts, voxelCount);
        Grow(ref NeighborIndices, Math.Max(1, slotCount));
        Grow(ref NeighborKinds, Math.Max(1, slotCount));
    }

    /// <summary>
    ///     Replaces a retained buffer with a larger one when it cannot hold <paramref name="length" /> elements.
    /// </summary>
    /// <typeparam name="T">The buffer element type.</typeparam>
    /// <param name="buffer">The buffer to check.</param>
    /// <param name="length">The element count the buffer must hold.</param>
    private static void Grow<T>(ref T[] buffer, int length)
    {
        if (buffer == null || buffer.Length < length)
            buffer = GC.AllocateUninitializedArray<T>(length);
    }
}

/// <summary>
///     Per-species diffusion between a chunk's resolved neighbors, plus the delta application both it and
///     bulk flow finish with.
/// </summary>
/// <remarks>
///     Every method covers one tile of active-air indices and writes only state that the tile's destination voxels own.
///     A solver can therefore run tiles in parallel behind barriers or run a whole chunk on one worker.
///     Both schedules give identical results.
///     The gather reads neighbors' post-bulk moles and temperature.
///     <see cref="PrepareDiffusion" /> must finish for every tile before any tile gathers.
/// </remarks>
internal static class SpeciesDiffusionKernel
{
    /// <summary>
    ///     The active-air entries that <see cref="PrepareDiffusion" /> handles per gas loop. The per-block scratch
    ///     lives on the stack.
    /// </summary>
    private const int VoxelBlock = 64;

    /// <summary>
    ///     The channel count up to which a per-channel table lives on the stack. A larger table is rented.
    /// </summary>
    private const int StackGasLimit = 64;

    /// <summary>
    ///     Fixes how many moles of each gas every voxel in a tile will diffuse this tick.
    /// </summary>
    /// <param name="workspace">The workspace receiving the per-voxel, per-gas transfer amounts.</param>
    /// <param name="start">The first active-air index owned by this invocation.</param>
    /// <param name="length">The number of active-air indices owned by this invocation.</param>
    /// <param name="config">The immutable configuration snapshot for the tick.</param>
    /// <param name="deltaTime">The gas time the transfers cover.</param>
    /// <remarks>
    ///     <para>
    ///         A voxel's transfer depends on its post-bulk moles, pressure, and temperature, its neighbor count,
    ///         and the environment factor computed here.
    ///         All of these are local to that voxel.
    ///         They are final when this runs, because the same invocation just applied the bulk deltas.
    ///         The amount can therefore be computed once instead of once per reader.
    ///         The diffusion gather would otherwise redo it at each of the seven destinations that read a source.
    ///     </para>
    ///     <para>
    ///         An ineligible source stores zero, which the gather treats as "did not diffuse".
    ///         The environment factor scales with temperature, inverse pressure, and the inverse square of the voxel
    ///         edge length.
    ///     </para>
    /// </remarks>
    internal static void PrepareDiffusion(
        ref DiffusionWorkspace workspace,
        int start,
        int length,
        TransportConfig config,
        Second deltaTime)
    {
        AtmosSolverChunk chunk = workspace.Chunk.Solver;
        int gasCount = chunk.ColumnCount;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = chunk.Pressure;
        ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
        Mole[] transfers = workspace.DiffusionTransfers;
        Mole[] voxelMoles = workspace.VoxelMoles;
        int voxelCount = workspace.Chunk.VoxelCount;
        int[] neighborCounts = workspace.NeighborCounts;
        Metre dx = GetVoxelEdge(config.VoxelVolume);
        SquareMetrePerSecond[]? rentedCoefficients = null;
        Span<SquareMetrePerSecond> diffusionCoefficients = gasCount <= StackGasLimit
            ? stackalloc SquareMetrePerSecond[StackGasLimit]
            : rentedCoefficients = ArrayPool<SquareMetrePerSecond>.Shared.Rent(gasCount);

        for (int gas = 0; gas < gasCount; gas++)
            diffusionCoefficients[gas] = config.GetDiffusionCoefficient(chunk.GetColumnGasId(gas));

        Span<ushort> eligible = stackalloc ushort[VoxelBlock];
        Span<PerSquareMetre> environmentFactors = stackalloc PerSquareMetre[VoxelBlock];
        int end = start + length;
        for (int blockStart = start; blockStart < end; blockStart += VoxelBlock)
        {
            int blockEnd = Math.Min(end, blockStart + VoxelBlock);
            int count = 0;
            for (int activeIndex = blockStart; activeIndex < blockEnd; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];

                // Voxel-indexed for the same reason as NeighborCounts.
                // The gather reads a neighboring source's transfers and knows that neighbor only by voxel index.
                Pascal pressure = pressures[voxelIndex];
                if (pressure <= 0f || neighborCounts[voxelIndex] == 0)
                {
                    Array.Clear(transfers, voxelIndex * gasCount, gasCount);
                    continue;
                }

                Kelvin temperature = config.GetValidatedTemp(temperatures[voxelIndex]);
                environmentFactors[count] = EnvironmentFactor(config, pressure, temperature, dx);
                eligible[count++] = voxelIndex;
            }

            // Gas-major over the block, so each gas resolves its channel once per block instead of once per voxel.
            ReadOnlySpan<ushort> blockAir = activeAir[blockStart..blockEnd];
            for (int gas = 0; gas < gasCount; gas++)
            {
                ReadOnlySpan<Mole> moles = ColumnReads.Moles(workspace.Chunk, gas);
                ColumnReads.Gather(moles, blockAir, voxelMoles.AsSpan(gas * voxelCount, voxelCount));
                StoreTransfers(
                    moles, eligible[..count], environmentFactors[..count], transfers, gasCount, gas,
                    diffusionCoefficients[gas], deltaTime);
            }
        }

        if (rentedCoefficients != null)
            ArrayPool<SquareMetrePerSecond>.Shared.Return(rentedCoefficients);
    }

    /// <summary>
    ///     Stores one gas's transfer amount for each eligible voxel of a block.
    /// </summary>
    /// <remarks>
    ///     The loop stays out of line so the registers it needs are not taken by the block's column reads.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreTransfers(
        ReadOnlySpan<Mole> moles, ReadOnlySpan<ushort> eligible, ReadOnlySpan<PerSquareMetre> environmentFactors,
        Mole[] transfers, int gasCount, int gas, SquareMetrePerSecond diffusionCoefficient, Second deltaTime)
    {
        for (int index = 0; index < eligible.Length; index++)
        {
            ushort voxelIndex = eligible[index];
            Mole sourceMoles = moles[voxelIndex];
            transfers[voxelIndex * gasCount + gas] = sourceMoles <= 0f
                ? 0f
                : TransportPhysics.DiffusedMoles(diffusionCoefficient, environmentFactors[index], sourceMoles, deltaTime);
        }
    }

    /// <summary>
    ///     Returns the edge length of a cubic voxel.
    /// </summary>
    /// <param name="voxelVolume">The configured voxel volume.</param>
    /// <remarks>
    ///     Every diffusion path must take its edge from this method.
    ///     Both sides of an exchange then scale by the same bits.
    ///     <see cref="MathF.Cbrt" /> rounds differently, so it cannot replace the power here.
    /// </remarks>
    internal static Metre GetVoxelEdge(CubicMetre voxelVolume)
    {
        return MathF.Pow(voxelVolume, 1f / 3f);
    }

    /// <summary>
    ///     Returns the environment factor of a source voxel.
    ///     It is the kinetic-theory <c>T^(3/2) / P</c> dependence of the diffusivity over the square of the voxel edge.
    ///     That is Fick's law on a cubic grid: face area over neighbor distance is one edge, and the source
    ///     concentration is its moles over an edge cubed.
    /// </summary>
    /// <param name="config">The immutable configuration snapshot for the tick.</param>
    /// <param name="pressure">The source voxel's positive total pressure.</param>
    /// <param name="temperature">The source voxel's validated temperature.</param>
    /// <param name="voxelEdge">The voxel edge from <see cref="GetVoxelEdge" />, computed once by the caller.</param>
    internal static PerSquareMetre EnvironmentFactor(
        TransportConfig config, Pascal pressure, Kelvin temperature, Metre voxelEdge)
    {
        Scalar temperatureRatio = temperature / config.GlobalTemperature;
        Scalar pressureRatio = config.SaturationReferencePressure / pressure;
        return MathF.Pow(temperatureRatio, 1.5f) * pressureRatio / (voxelEdge * voxelEdge);
    }

    /// <summary>
    ///     Whether a deposit is dropped because it is a trace into a destination that stays a trace.
    /// </summary>
    /// <param name="molesDiffused">The moles the source sends to the destination.</param>
    /// <param name="destinationMoles">The destination's moles of the same gas before the deposit.</param>
    /// <remarks>
    ///     A caller that pays for reading <paramref name="destinationMoles" /> can test
    ///     <c>molesDiffused &lt; MinimumTrackedMoles</c> first, because a larger deposit is never dropped.
    /// </remarks>
    internal static bool IsSuppressed(Mole molesDiffused, Mole destinationMoles)
    {
        return molesDiffused < TransportSchedule.MinimumTrackedMoles &&
               destinationMoles + molesDiffused < TransportSchedule.MinimumTrackedMoles;
    }

    /// <summary>
    ///     Gathers every diffusion mole and thermal-energy delta owed to the destination voxels in one tile.
    /// </summary>
    /// <param name="workspace">The workspace containing resolved neighbors, diffusion transfers, and deltas.</param>
    /// <param name="start">The first destination active-air index owned by this invocation.</param>
    /// <param name="length">The number of destination active-air indices owned by this invocation.</param>
    /// <param name="config">The immutable configuration snapshot for the tick.</param>
    /// <remarks>
    ///     <para>
    ///         A destination receives one deposit from each air neighbor.
    ///         It pays its own transfer once per non-solid neighbor, void included.
    ///         Void takes gas out of the chunk but never receives any.
    ///         Deposits below <see cref="TransportSchedule.MinimumTrackedMoles" /> into a destination that would
    ///         stay below it are suppressed.
    ///         The self debit is therefore partly refunded here, not computed from a smaller neighbor count.
    ///     </para>
    ///     <para>
    ///         The amounts come from <see cref="PrepareDiffusion" />. This phase only sums them.
    ///         Up to seven destinations read a source.
    ///         Recomputing its transfer at each one measurably cost more than the buffer it saves.
    ///     </para>
    ///     <para>
    ///         Sources run in ascending voxel index (<see cref="FaceDirections.AscendingSourceSlots" />).
    ///         This fixes the floating-point accumulation order.
    ///         Changing it changes rounding and therefore deterministic replay state.
    ///     </para>
    /// </remarks>
    internal static void GatherDiffusionDeltas(
        ref DiffusionWorkspace workspace,
        int start,
        int length,
        TransportConfig config)
    {
        AtmosSolverChunk chunk = workspace.Chunk.Solver;
        int gasCount = chunk.ColumnCount;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
        ReadOnlySpan<int> ascendingSlots = FaceDirections.AscendingSourceSlots;
        int[] neighborCounts = workspace.NeighborCounts;
        ushort[] neighborIndices = workspace.NeighborIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.NeighborKinds;
        Mole[] transfers = workspace.DiffusionTransfers;
        Mole[] voxelMoles = workspace.VoxelMoles;
        int voxelCount = workspace.Chunk.VoxelCount;
        Mole[] moleDeltas = workspace.MoleDeltas;
        Joule64[] energyDeltas = workspace.EnergyDeltas;
        int end = start + length;
        Span<DiffusionSource> sources = stackalloc DiffusionSource[ascendingSlots.Length];
        Span<ushort> outgoingNeighbors = stackalloc ushort[FaceDirections.Count];
        JoulePerMoleKelvin[]? rented = null;
        Span<JoulePerMoleKelvin> heatCapacities = gasCount <= StackGasLimit
            ? stackalloc JoulePerMoleKelvin[StackGasLimit]
            : rented = ArrayPool<JoulePerMoleKelvin>.Shared.Rent(gasCount);

        FillHeatCapacities(in chunk, config, heatCapacities);

        for (int activeIndex = start; activeIndex < end; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int slotBase = activeIndex * FaceDirections.Count;
            int validCount = neighborCounts[voxelIndex];
            int sourceCount = 0;
            int outgoingCount = 0;
            Kelvin destinationTemperature = config.GetValidatedTemp(temperatures[voxelIndex]);

            for (int order = 0; order < ascendingSlots.Length; order++)
            {
                int direction = ascendingSlots[order];
                bool isSelf = direction == FaceDirections.SelfSourceSlot;
                ushort sourceIndex;
                if (isSelf)
                {
                    sourceIndex = voxelIndex;
                }
                else
                {
                    if (neighborKinds[slotBase + direction] != AtmosVoxelNeighborKind.Air)
                        continue;

                    sourceIndex = neighborIndices[slotBase + direction];
                }

                Kelvin64 temperatureDifference = isSelf
                    ? 0d
                    : (Kelvin64)config.GetValidatedTemp(temperatures[sourceIndex]) - destinationTemperature;

                sources[sourceCount++] = new DiffusionSource(sourceIndex, temperatureDifference, isSelf);
            }

            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                if (neighborKinds[slotBase + direction] == AtmosVoxelNeighborKind.Air)
                    outgoingNeighbors[outgoingCount++] = neighborIndices[slotBase + direction];
            }

            int deltaBase = activeIndex * gasCount;
            Joule64 energyTotal = 0d;
            for (int gas = 0; gas < gasCount; gas++)
            {
                JoulePerMoleKelvin molarHeatCapacity = heatCapacities[gas];

                int columnBase = gas * voxelCount;
                Mole destinationMoles = voxelMoles[columnBase + voxelIndex];
                Mole moleDelta = 0f;
                Joule64 energyDelta = 0d;
                for (int index = 0; index < sourceCount; index++)
                {
                    var source = sources[index];
                    Mole molesDiffused = transfers[source.Voxel * gasCount + gas];

                    // Zero stands in for the eligibility tests PrepareDiffusion already ran.
                    // Skipping it is exact even for a source that really did diffuse nothing.
                    // Each mole term is non-negative and the mole accumulator starts at +0, so it cannot hold -0.
                    // x - 0 and x + 0 are then bit-for-bit x.
                    // NaN is not zero and still propagates.
                    if (molesDiffused == 0f)
                        continue;

                    if (!source.IsSelf)
                    {
                        if (IsSuppressed(molesDiffused, destinationMoles))
                            continue;

                        moleDelta += molesDiffused;
                        energyDelta += (Mole64)molesDiffused * molarHeatCapacity * source.TemperatureDifference;
                        continue;
                    }

                    // The voxel's own debit and refunds move gas at its own temperature, so they carry no energy.
                    moleDelta -= molesDiffused * validCount;

                    // Refunds are rare.
                    // The loop-invariant half of the suppression test guards the loop instead of running inside it.
                    if (molesDiffused < TransportSchedule.MinimumTrackedMoles)
                    {
                        for (int outgoing = 0; outgoing < outgoingCount; outgoing++)
                        {
                            if (voxelMoles[columnBase + outgoingNeighbors[outgoing]] + molesDiffused <
                                TransportSchedule.MinimumTrackedMoles)
                            {
                                moleDelta += molesDiffused;
                            }
                        }
                    }
                }

                moleDeltas[deltaBase + gas] = moleDelta;
                energyTotal = gas == 0 ? energyDelta : energyTotal + energyDelta;
            }

            energyDeltas[activeIndex] = energyTotal;
        }

        // A rented table goes back only on the normal path. One lost to an exception is just collected.
        if (rented != null)
            ArrayPool<JoulePerMoleKelvin>.Shared.Return(rented);
    }

    /// <summary>
    ///     Commits the gathered mole and energy deltas of the destination voxels in one tile through
    ///     <see cref="DiffusionWorkspace.Writer" />.
    /// </summary>
    /// <param name="workspace">The workspace containing completed deltas for this tile's voxels.</param>
    /// <param name="start">The first destination active-air index owned by this invocation.</param>
    /// <param name="length">The number of destination active-air indices owned by this invocation.</param>
    /// <remarks>
    ///     Each invocation exclusively owns its destination voxels. The delta buffers hold one run of
    ///     <see cref="AtmosSolverChunk.ColumnCount" /> values per active-air index, in column order, and one energy
    ///     per active-air index.
    /// </remarks>
    internal static void ApplyDeltas(ref DiffusionWorkspace workspace, int start, int length)
    {
        AtmosChunkWriter writer = workspace.Writer;
        writer.Apply(
            start,
            start + length,
            GasRows.Interleaved(workspace.MoleDeltas, workspace.Chunk.ActiveGasCount, GasKey.Column),
            workspace.EnergyDeltas);
    }

    /// <summary>
    ///     Writes the molar heat capacity of each active channel, in channel order, into the first
    ///     <see cref="AtmosSolverChunk.ColumnCount" /> entries of <paramref name="table" />.
    /// </summary>
    /// <remarks>
    ///     The phases read the table once per voxel and gas, where a configuration lookup costs a bounds test and two
    ///     loads more. Nothing creates a channel during a phase, so the table stays valid for the whole call.
    /// </remarks>
    private static void FillHeatCapacities(
        scoped in AtmosSolverChunk chunk, TransportConfig config, Span<JoulePerMoleKelvin> table)
    {
        int columnCount = chunk.ColumnCount;
        for (int gas = 0; gas < columnCount; gas++)
            table[gas] = config.GetMolarHeatCapacityAtConstantVolume(chunk.GetColumnGasId(gas));
    }

    /// <summary>
    ///     One gas-independent diffusion source for a destination voxel.
    /// </summary>
    /// <param name="Voxel">The diffusing voxel.</param>
    /// <param name="TemperatureDifference">
    ///     The source's validated temperature minus the destination's. It is zero for the destination itself.
    /// </param>
    /// <param name="IsSelf">Whether the source is the destination, which pays a debit instead of a deposit.</param>
    private readonly record struct DiffusionSource(
        ushort Voxel,
        Kelvin64 TemperatureDifference,
        bool IsSelf);
}
