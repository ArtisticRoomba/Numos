using System.Runtime.CompilerServices;
using System.Buffers;
using Magnitudo;
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the pooled per-chunk scratch that <see cref="SpeciesDiffusionKernel" /> reads and writes for one tick.
/// </summary>
/// <remarks>
///     <para>
///         The solver that owns the workspace fills <see cref="NeighborIndices" />, <see cref="NeighborKinds" />,
///         and <see cref="NeighborCounts" /> before the kernel runs. When it sets <see cref="RestrictedFaces" />,
///         it also fills <see cref="FaceFactors" />. <see cref="SpeciesDiffusionKernel.PrepareDiffusion" /> fills
///         <see cref="OpenFractions" />. The delta buffers are only accumulators for the destination voxels.
///     </para>
///     <para>
///         A buffer that a voxel reads only for its own values is active-indexed. Each buffer that a gather reads
///         for a neighbor voxel is voxel-indexed, because the gather knows a neighbor only by its voxel index.
///         These buffers are <see cref="NeighborCounts" />, <see cref="DiffusionTransfers" />, and
///         <see cref="VoxelMoles" />.
///     </para>
/// </remarks>
internal struct DiffusionWorkspace
{
    public TransportChunk Chunk;

    /// <summary>
    ///     The chunk's writer, which <see cref="SpeciesDiffusionKernel.ApplyDeltas" /> commits through. The solver
    ///     that owns the workspace opens it after <see cref="Initialize" /> or <see cref="InitializeRetained" />, and
    ///     then completes it.
    /// </summary>
    public AtmosChunkWriter Writer;
    public Mole[] DiffusionTransfers;

    /// <summary>
    ///     The stored moles of each active-air voxel and column, at <c>column · voxelCount + voxel</c>.
    ///     <see cref="SpeciesDiffusionKernel.PrepareDiffusion" /> copies them, so the gather does not read a column
    ///     through the chunk view for each voxel.
    /// </summary>
    public Mole[] VoxelMoles;
    public Joule64[] EnergyDeltas;
    public Mole[] MoleDeltas;
    public int[] NeighborCounts;
    public ushort[] NeighborIndices;
    public AtmosVoxelNeighborKind[] NeighborKinds;

    /// <summary>
    ///     The face factor <c>k</c> of each slot, in the layout of <see cref="NeighborKinds" />, from
    ///     <see cref="AtmosSolverChunk.GetFaceFactor(int, int)" />.
    /// </summary>
    /// <remarks>
    ///     <see cref="SpeciesDiffusionKernel.GatherDiffusionDeltas" /> reads it only when
    ///     <see cref="RestrictedFaces" /> is true, and then only at the slots of kind air or void. The solver that
    ///     owns the workspace must fill those slots for each voxel of the tile before the gather, or else the gather
    ///     reads incorrect factors.
    /// </remarks>
    public Scalar[] FaceFactors;

    /// <summary>
    ///     <see langword="true" /> if the gather scales each gas's diffusion across a face by
    ///     <see cref="TransportPhysics.EffectiveFaceFactor" /> of <see cref="FaceFactors" />.
    /// </summary>
    public bool RestrictedFaces;

    /// <summary>
    ///     The open fraction <c>o</c> of each slot, in the layout of <see cref="NeighborKinds" />, with
    ///     <c>s = min(1, V_i / V)</c> of each voxel. An air slot holds <c>min(s_i, s_j)</c>, and a void slot holds
    ///     <c>s_i</c>.
    /// </summary>
    /// <remarks>
    ///     <see cref="SpeciesDiffusionKernel.PrepareDiffusion" /> fills the air and void slots of its tile when
    ///     <see cref="OccupiedVolume" /> is true, and the gather reads it only then.
    /// </remarks>
    public Scalar[] OpenFractions;

    /// <summary>
    ///     <see langword="true" /> if the chunk has <see cref="AtmosSolverChunk.HasOccupiedVolume" />. Then each
    ///     transfer is capped before its scale to the gas volume, and each face scales by its
    ///     <see cref="OpenFractions" /> entry.
    /// </summary>
    public bool OccupiedVolume;

    /// <summary>
    ///     Rents the scratch storage that is necessary to diffuse one chunk.
    /// </summary>
    /// <param name="chunk">The chunk that will own this workspace for the tick.</param>
    /// <param name="restrictedFaces">
    ///     <see langword="true" /> to rent <see cref="FaceFactors" /> and set <see cref="RestrictedFaces" />. Give
    ///     <see cref="AtmosSolverChunk.HasRestrictedFaces" /> when the solver fills the factors.
    /// </param>
    /// <remarks>
    ///     The method sets <see cref="OccupiedVolume" /> from the chunk, and rents <see cref="OpenFractions" /> when
    ///     it is true.
    /// </remarks>
    public void Initialize(TransportChunk chunk, bool restrictedFaces = false)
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
            if (restrictedFaces)
            {
                FaceFactors = ArrayPool<Scalar>.Shared.Rent(Math.Max(1, slotCount));
                RestrictedFaces = true;
            }

            if (view.HasOccupiedVolume)
            {
                OpenFractions = ArrayPool<Scalar>.Shared.Rent(Math.Max(1, slotCount));
                OccupiedVolume = true;
            }
        }
        catch
        {
            Release();
            throw;
        }
    }

    /// <summary>
    ///     Puts each buffer that <see cref="Initialize" /> rented back in the shared pool, and clears the references
    ///     of the workspace.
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
        PooledBuffer.Return(FaceFactors);
        PooledBuffer.Return(OpenFractions);
        this = default;
    }

    /// <summary>
    ///     Prepares the workspace for one chunk and keeps its buffers across ticks.
    /// </summary>
    /// <param name="chunk">The chunk that will own this workspace for the tick.</param>
    /// <param name="restrictedFaces">
    ///     <see langword="true" /> to make <see cref="FaceFactors" /> large enough and set
    ///     <see cref="RestrictedFaces" />, as for <see cref="Initialize" />. The method sets
    ///     <see cref="OccupiedVolume" /> from the chunk, as <see cref="Initialize" /> does.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The method replaces a buffer only when it is too small. Thus, when the owner of a workspace keeps it
    ///         after the tick, the workspace does not allocate after it gets its largest chunk. The kernel reads only
    ///         slots that it wrote in this tick, and it does not read the length of a buffer, so contents from earlier
    ///         ticks and unused capacity do not change the result.
    ///     </para>
    ///     <para>
    ///         Do not call <see cref="Release" /> on a workspace that <see cref="InitializeRetained" /> prepared,
    ///         because its buffers are not from the shared pool.
    ///     </para>
    /// </remarks>
    public void InitializeRetained(TransportChunk chunk, bool restrictedFaces = false)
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
        RestrictedFaces = restrictedFaces;
        if (restrictedFaces)
            Grow(ref FaceFactors, Math.Max(1, slotCount));

        OccupiedVolume = view.HasOccupiedVolume;
        if (OccupiedVolume)
            Grow(ref OpenFractions, Math.Max(1, slotCount));
    }

    /// <summary>
    ///     Replaces a kept buffer with a larger buffer when it cannot contain <paramref name="length" /> elements.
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
///     Per-species diffusion between the resolved neighbors of a chunk, and the delta step that diffusion and bulk
///     flow use at their end.
/// </summary>
/// <remarks>
///     Each method does one tile of active-air indices and writes only the state that the destination voxels of
///     the tile own. Thus, a solver can run tiles in parallel behind barriers, or run a full chunk on one worker.
///     The two schedules give the same results.
///     The gather reads neighbors' post-bulk moles and temperature.
///     <see cref="PrepareDiffusion" /> must complete for each tile before a tile starts its gather.
/// </remarks>
internal static class SpeciesDiffusionKernel
{
    /// <summary>
    ///     The number of active-air entries that <see cref="PrepareDiffusion" /> does in each gas loop. The per-block
    ///     scratch is on the stack.
    /// </summary>
    private const int VoxelBlock = 64;

    /// <summary>
    ///     The maximum channel count for a per-channel table on the stack. For a larger table, the kernel rents
    ///     an array.
    /// </summary>
    private const int StackGasLimit = 64;

    /// <summary>
    ///     Sets how many moles of each gas each voxel in a tile diffuses in this tick.
    /// </summary>
    /// <param name="workspace">The workspace that receives the per-voxel, per-gas transfer amounts.</param>
    /// <param name="start">The first active-air index that this invocation owns.</param>
    /// <param name="length">The number of active-air indices that this invocation owns.</param>
    /// <param name="config">The immutable configuration snapshot for the tick.</param>
    /// <param name="deltaTime">The gas time of the transfers, in seconds (s).</param>
    /// <remarks>
    ///     <para>
    ///         The transfer of a voxel uses its post-bulk moles, pressure, and temperature, its neighbor count, and the
    ///         environment factor that this method calculates.
    ///         All of these are local to that voxel.
    ///         They do not change after this method starts, because the bulk flow committed its moles before it.
    ///         Thus, the method calculates the amount one time, not one time for each reader.
    ///         Without this step, the diffusion gather calculates it again at each of the seven destinations that read
    ///         a source.
    ///     </para>
    ///     <para>
    ///         For a source that is not eligible, the method stores zero, which the gather reads as "did not diffuse".
    ///         The environment factor scales with temperature, inverse pressure, and the inverse square of the voxel
    ///         edge length.
    ///     </para>
    ///     <para>
    ///         With <see cref="DiffusionWorkspace.OccupiedVolume" />, the method also fills
    ///         <see cref="DiffusionWorkspace.OpenFractions" /> for the tile. It then stores
    ///         <c>min(D·f·n·Δt, n/7)·(V/V_i)</c>, so the cap of <see cref="TransportPhysics.DiffusedMoles" /> applies
    ///         before the scale to the gas volume. The gather multiplies each face by its open fraction
    ///         <c>o ≤ s_i</c>, and <c>(V/V_i)·o ≤ 1</c>, so the six faces take at most <c>6n/7</c>. Fick's flux
    ///         through the open area <c>o·A</c> at the concentration <c>n/V_i</c> has the same product.
    ///     </para>
    /// </remarks>
    internal static void PrepareDiffusion(
        ref DiffusionWorkspace workspace,
        int start,
        int length,
        TransportConfig config,
        Second deltaTime)
    {
        if (workspace.OccupiedVolume)
            PrepareDiffusion<OccupiedFaces>(ref workspace, start, length, config, deltaTime);
        else
            PrepareDiffusion<OpenFaces>(ref workspace, start, length, config, deltaTime);
    }

    private static void PrepareDiffusion<TFaces>(
        ref DiffusionWorkspace workspace,
        int start,
        int length,
        TransportConfig config,
        Second deltaTime)
        where TFaces : struct, IFaceScaling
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
        ReadOnlySpan<CubicMetre> gasVolumes = TFaces.IsOccupied ? chunk.GasVolume : default;
        if (TFaces.IsOccupied)
            FillOpenFractions(ref workspace, start, length, gasVolumes, config.VoxelVolume);

        SquareMetrePerSecond[]? rentedCoefficients = null;
        Span<SquareMetrePerSecond> diffusionCoefficients = gasCount <= StackGasLimit
            ? stackalloc SquareMetrePerSecond[StackGasLimit]
            : rentedCoefficients = ArrayPool<SquareMetrePerSecond>.Shared.Rent(gasCount);

        for (int gas = 0; gas < gasCount; gas++)
            diffusionCoefficients[gas] = config.GetDiffusionCoefficient(chunk.GetColumnGasId(gas));

        Span<ushort> eligible = stackalloc ushort[VoxelBlock];
        Span<PerSquareMetre> environmentFactors = stackalloc PerSquareMetre[VoxelBlock];
        Span<Scalar> volumeRatios = TFaces.IsOccupied ? stackalloc Scalar[VoxelBlock] : default;
        int end = start + length;
        for (int blockStart = start; blockStart < end; blockStart += VoxelBlock)
        {
            int blockEnd = Math.Min(end, blockStart + VoxelBlock);
            int count = 0;
            for (int activeIndex = blockStart; activeIndex < blockEnd; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];

                // The transfers are voxel-indexed, as NeighborCounts is, because the gather reads the transfers of a
                // neighbor source and knows that neighbor only by its voxel index.
                Pascal pressure = pressures[voxelIndex];
                if (pressure <= 0f || neighborCounts[voxelIndex] == 0)
                {
                    Array.Clear(transfers, voxelIndex * gasCount, gasCount);
                    continue;
                }

                Kelvin temperature = config.GetValidatedTemp(temperatures[voxelIndex]);
                if (TFaces.IsOccupied)
                    volumeRatios[count] = config.VoxelVolume / gasVolumes[voxelIndex];

                environmentFactors[count] = EnvironmentFactor(config, pressure, temperature, dx);
                eligible[count++] = voxelIndex;
            }

            // The loop goes through the block gas by gas, so each gas finds its channel one time for each block,
            // not one time for each voxel.
            ReadOnlySpan<ushort> blockAir = activeAir[blockStart..blockEnd];
            for (int gas = 0; gas < gasCount; gas++)
            {
                ReadOnlySpan<Mole> moles = ColumnReads.Moles(workspace.Chunk, gas);
                ColumnReads.Gather(moles, blockAir, voxelMoles.AsSpan(gas * voxelCount, voxelCount));
                if (TFaces.IsOccupied)
                {
                    StoreOccupiedTransfers(
                        moles, eligible[..count], environmentFactors[..count], volumeRatios[..count], transfers,
                        gasCount, gas, diffusionCoefficients[gas], deltaTime);
                }
                else
                {
                    StoreTransfers(
                        moles, eligible[..count], environmentFactors[..count], transfers, gasCount, gas,
                        diffusionCoefficients[gas], deltaTime);
                }
            }
        }

        if (rentedCoefficients != null)
            ArrayPool<SquareMetrePerSecond>.Shared.Return(rentedCoefficients);
    }

    /// <summary>
    ///     Stores one gas's transfer amount for each eligible voxel of a block.
    /// </summary>
    /// <remarks>
    ///     The loop stays out of line, so the column reads of the block do not use the registers that the loop needs.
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
    ///     Does <see cref="StoreTransfers" /> in a chunk with occupied volume.
    /// </summary>
    /// <remarks>
    ///     <c>volumeRatios</c> holds <c>V / V_i</c> of each eligible voxel, which multiplies the capped amount. The
    ///     loop stays out of line for the same reason as <see cref="StoreTransfers" />.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void StoreOccupiedTransfers(
        ReadOnlySpan<Mole> moles, ReadOnlySpan<ushort> eligible, ReadOnlySpan<PerSquareMetre> environmentFactors,
        ReadOnlySpan<Scalar> volumeRatios, Mole[] transfers, int gasCount, int gas,
        SquareMetrePerSecond diffusionCoefficient, Second deltaTime)
    {
        for (int index = 0; index < eligible.Length; index++)
        {
            ushort voxelIndex = eligible[index];
            Mole sourceMoles = moles[voxelIndex];
            transfers[voxelIndex * gasCount + gas] = sourceMoles <= 0f
                ? 0f
                : TransportPhysics.DiffusedMoles(
                    diffusionCoefficient, environmentFactors[index], sourceMoles, deltaTime) * volumeRatios[index];
        }
    }

    /// <summary>
    ///     Fills <see cref="DiffusionWorkspace.OpenFractions" /> for the air and void slots of one tile.
    /// </summary>
    /// <param name="workspace">The workspace with the resolved neighbors of the tile.</param>
    /// <param name="start">The first active-air index of the tile.</param>
    /// <param name="length">The number of active-air indices in the tile.</param>
    /// <param name="gasVolumes">The gas volume of each voxel of the chunk.</param>
    /// <param name="voxelVolume">The configured voxel volume <c>V</c>.</param>
    private static void FillOpenFractions(
        ref DiffusionWorkspace workspace, int start, int length, ReadOnlySpan<CubicMetre> gasVolumes,
        CubicMetre voxelVolume)
    {
        ReadOnlySpan<ushort> activeAir = workspace.Chunk.Solver.ActiveAirIndices;
        AtmosVoxelNeighborKind[] neighborKinds = workspace.NeighborKinds;
        ushort[] neighborIndices = workspace.NeighborIndices;
        Scalar[] openFractions = workspace.OpenFractions;
        int end = start + length;
        for (int activeIndex = start; activeIndex < end; activeIndex++)
        {
            int slotBase = activeIndex * FaceDirections.Count;
            Scalar own = MathF.Min(1f, gasVolumes[activeAir[activeIndex]] / voxelVolume);
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                int slot = slotBase + direction;
                AtmosVoxelNeighborKind kind = neighborKinds[slot];
                if (kind == AtmosVoxelNeighborKind.Air)
                {
                    Scalar neighbor = MathF.Min(1f, gasVolumes[neighborIndices[slot]] / voxelVolume);
                    openFractions[slot] = MathF.Min(own, neighbor);
                }
                else if (kind == AtmosVoxelNeighborKind.Void)
                {
                    openFractions[slot] = own;
                }
            }
        }
    }

    /// <summary>
    ///     Returns the edge length of a cubic voxel.
    /// </summary>
    /// <param name="voxelVolume">The configured voxel volume.</param>
    /// <remarks>
    ///     Each diffusion path must get its edge from this method.
    ///     The two sides of an exchange then scale by the same bits.
    ///     <see cref="MathF.Cbrt" /> rounds differently, so it cannot replace the power here.
    /// </remarks>
    internal static Metre GetVoxelEdge(CubicMetre voxelVolume)
    {
        return MathF.Pow(voxelVolume, 1f / 3f);
    }

    /// <summary>
    ///     Returns the environment factor of a source voxel.
    ///     It is the kinetic-theory <c>T^(3/2) / P</c> term of the diffusivity, divided by the square of the voxel
    ///     edge.
    ///     That is Fick's law on a cubic grid: the face area divided by the neighbor distance is one edge, and the
    ///     source concentration is its moles divided by the cube of an edge.
    /// </summary>
    /// <param name="config">The immutable configuration snapshot for the tick.</param>
    /// <param name="pressure">The source voxel's positive total pressure.</param>
    /// <param name="temperature">The source voxel's validated temperature.</param>
    /// <param name="voxelEdge">
    ///     The voxel edge from <see cref="GetVoxelEdge" />. The caller calculates it one time.
    /// </param>
    internal static PerSquareMetre EnvironmentFactor(
        TransportConfig config, Pascal pressure, Kelvin temperature, Metre voxelEdge)
    {
        Scalar temperatureRatio = temperature / config.GlobalTemperature;
        Scalar pressureRatio = config.SaturationReferencePressure / pressure;
        return MathF.Pow(temperatureRatio, 1.5f) * pressureRatio / (voxelEdge * voxelEdge);
    }

    /// <summary>
    ///     Returns <see langword="true" /> if the gather discards a deposit, because it is a trace amount into a
    ///     destination that stays a trace.
    /// </summary>
    /// <param name="molesDiffused">The moles the source sends to the destination.</param>
    /// <param name="destinationMoles">The destination's moles of the same gas before the deposit.</param>
    /// <remarks>
    ///     If a read of <paramref name="destinationMoles" /> costs time, the caller can first do the test
    ///     <c>molesDiffused &lt; MinimumTrackedMoles</c>, because the method does not discard a larger deposit.
    /// </remarks>
    internal static bool IsSuppressed(Mole molesDiffused, Mole destinationMoles)
    {
        return molesDiffused < TransportSchedule.MinimumTrackedMoles &&
               destinationMoles + molesDiffused < TransportSchedule.MinimumTrackedMoles;
    }

    /// <summary>
    ///     Collects each diffusion mole delta and thermal-energy delta for the destination voxels in one tile.
    /// </summary>
    /// <param name="workspace">
    ///     The workspace that contains the resolved neighbors, diffusion transfers, and deltas.
    /// </param>
    /// <param name="start">The first destination active-air index that this invocation owns.</param>
    /// <param name="length">The number of destination active-air indices that this invocation owns.</param>
    /// <param name="config">The immutable configuration snapshot for the tick.</param>
    /// <remarks>
    ///     <para>
    ///         A destination receives one deposit from each air neighbor.
    ///         The method subtracts the transfer of the destination one time for each air or void neighbor.
    ///         Void removes gas from the chunk, but it does not receive gas.
    ///         The method discards deposits below <see cref="TransportSchedule.MinimumTrackedMoles" /> into a
    ///         destination that stays below it.
    ///         Thus, the method gives back part of the self debit here, and does not calculate the debit from a smaller
    ///         neighbor count.
    ///     </para>
    ///     <para>
    ///         <see cref="PrepareDiffusion" /> calculates the amounts. This phase only adds them.
    ///         A maximum of seven destinations read a source.
    ///         Measurements showed that a calculation of its transfer at each destination takes more time than the
    ///         buffer that makes it unnecessary.
    ///     </para>
    ///     <para>
    ///         Sources run from the lowest voxel index to the highest
    ///         (<see cref="FaceDirections.AscendingSourceSlots" />).
    ///         This sets the order of the floating-point additions.
    ///         A change to this order changes the rounding, and thus the deterministic replay state.
    ///     </para>
    ///     <para>
    ///         With <see cref="DiffusionWorkspace.RestrictedFaces" /> or
    ///         <see cref="DiffusionWorkspace.OccupiedVolume" />, each deposit across a face is the source's transfer
    ///         times the face scale <c>k_eff·o</c>. <c>k_eff</c> is <see cref="TransportPhysics.EffectiveFaceFactor" />
    ///         of the face and the gas, with <c>k = 1</c> outside <see cref="DiffusionWorkspace.RestrictedFaces" />.
    ///         <c>o</c> is the slot's <see cref="DiffusionWorkspace.OpenFractions" /> entry, or 1 outside
    ///         <see cref="DiffusionWorkspace.OccupiedVolume" />. The self debit is the transfer times the sum of those
    ///         scales for the air and void faces of the voxel. The two sides of a face read the same <c>k</c> and
    ///         <c>o</c>, so the deposit and the related term of the debit agree. Where each scale is 1, the sum is
    ///         equal to the neighbor count, so the result is the same as in an open chunk, bit for bit.
    ///     </para>
    /// </remarks>
    internal static void GatherDiffusionDeltas(
        ref DiffusionWorkspace workspace,
        int start,
        int length,
        TransportConfig config)
    {
        if (workspace.OccupiedVolume && workspace.RestrictedFaces)
            GatherDiffusionDeltas<OccupiedRestrictedFaces>(ref workspace, start, length, config);
        else if (workspace.OccupiedVolume)
            GatherDiffusionDeltas<OccupiedFaces>(ref workspace, start, length, config);
        else if (workspace.RestrictedFaces)
            GatherDiffusionDeltas<RestrictedFaces>(ref workspace, start, length, config);
        else
            GatherDiffusionDeltas<OpenFaces>(ref workspace, start, length, config);
    }

    private static void GatherDiffusionDeltas<TFaces>(
        ref DiffusionWorkspace workspace,
        int start,
        int length,
        TransportConfig config)
        where TFaces : struct, IFaceScaling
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
        Scalar[] faceFactors = workspace.FaceFactors;
        int end = start + length;
        Span<DiffusionSource> sources = stackalloc DiffusionSource[ascendingSlots.Length];
        Span<ushort> outgoingNeighbors = stackalloc ushort[FaceDirections.Count];
        Span<Scalar> outgoingFactors = stackalloc Scalar[FaceDirections.Count];
        Span<Scalar> debitFactors = stackalloc Scalar[FaceDirections.Count];
        int debitCount = 0;

        // OccupiedFaces keeps the open fraction o of each face in the face factor spans, because its face scale is o
        // alone. OccupiedRestrictedFaces needs k and o, so it keeps o in these spans.
        // The tests spell out both policy members. The JIT did not fold a local bool of them, so the open copy kept
        // the tests and cost 2% more per tick on the flow-dense benchmark.
        Scalar[] openFractions = workspace.OpenFractions;
        Span<Scalar> sourceOpenFractions = TFaces.IsRestricted && TFaces.IsOccupied
            ? stackalloc Scalar[ascendingSlots.Length]
            : default;
        Span<Scalar> outgoingOpenFractions = TFaces.IsRestricted && TFaces.IsOccupied
            ? stackalloc Scalar[FaceDirections.Count]
            : default;
        Span<Scalar> debitOpenFractions = TFaces.IsRestricted && TFaces.IsOccupied
            ? stackalloc Scalar[FaceDirections.Count]
            : default;
        JoulePerMoleKelvin[]? rented = null;
        Span<JoulePerMoleKelvin> heatCapacities = gasCount <= StackGasLimit
            ? stackalloc JoulePerMoleKelvin[StackGasLimit]
            : rented = ArrayPool<JoulePerMoleKelvin>.Shared.Rent(gasCount);

        FillHeatCapacities(in chunk, config, heatCapacities);

        Scalar[]? rentedGraham = null;
        Span<Scalar> grahamFactors = TFaces.IsRestricted && gasCount > StackGasLimit
            ? rentedGraham = ArrayPool<Scalar>.Shared.Rent(gasCount)
            : stackalloc Scalar[TFaces.IsRestricted ? StackGasLimit : 0];

        if (TFaces.IsRestricted)
        {
            for (int gas = 0; gas < gasCount; gas++)
                grahamFactors[gas] = config.GetGrahamFactor(chunk.GetColumnGasId(gas));
        }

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

                Scalar faceFactor = TFaces.IsRestricted && !isSelf ? faceFactors[slotBase + direction] : 1f;
                if (TFaces.IsOccupied && !isSelf)
                {
                    if (TFaces.IsRestricted)
                        sourceOpenFractions[sourceCount] = openFractions[slotBase + direction];
                    else
                        faceFactor = openFractions[slotBase + direction];
                }

                sources[sourceCount++] = new DiffusionSource(sourceIndex, temperatureDifference, isSelf, faceFactor);
            }

            if (TFaces.IsRestricted)
                debitCount = 0;

            // OccupiedFaces sums the self debit's scales here, because they do not depend on the gas. The sum runs in
            // slot order, as DebitOccupiedRestricted does for each gas.
            Scalar debitScale = 0f;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                AtmosVoxelNeighborKind kind = neighborKinds[slotBase + direction];
                if (TFaces.IsRestricted && kind != AtmosVoxelNeighborKind.Blocked)
                {
                    if (TFaces.IsOccupied)
                        debitOpenFractions[debitCount] = openFractions[slotBase + direction];

                    debitFactors[debitCount++] = faceFactors[slotBase + direction];
                }
                else if (TFaces.IsOccupied && kind != AtmosVoxelNeighborKind.Blocked)
                {
                    debitScale += openFractions[slotBase + direction];
                }

                if (kind == AtmosVoxelNeighborKind.Air)
                {
                    if (TFaces.IsRestricted && TFaces.IsOccupied)
                        outgoingOpenFractions[outgoingCount] = openFractions[slotBase + direction];

                    if (TFaces.IsRestricted)
                        outgoingFactors[outgoingCount] = faceFactors[slotBase + direction];
                    else if (TFaces.IsOccupied)
                        outgoingFactors[outgoingCount] = openFractions[slotBase + direction];

                    outgoingNeighbors[outgoingCount++] = neighborIndices[slotBase + direction];
                }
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

                    // Zero replaces the eligibility tests that PrepareDiffusion ran.
                    // It is correct to ignore a zero transfer, also for a source that diffused no gas.
                    // Each mole term is zero or more, and the mole accumulator starts at +0, so it cannot contain -0.
                    // x - 0 and x + 0 are then bit-for-bit x.
                    // NaN is not zero, so it continues to go into the sums.
                    if (molesDiffused == 0f)
                        continue;

                    if (!source.IsSelf)
                    {
                        if (TFaces.IsRestricted && TFaces.IsOccupied)
                        {
                            molesDiffused *=
                                FaceScale(source.FaceFactor, grahamFactors[gas], sourceOpenFractions[index]);
                        }
                        else if (TFaces.IsRestricted)
                        {
                            molesDiffused *=
                                TransportPhysics.EffectiveFaceFactor(source.FaceFactor, grahamFactors[gas]);
                        }
                        else if (TFaces.IsOccupied)
                        {
                            molesDiffused *= source.FaceFactor;
                        }

                        if (IsSuppressed(molesDiffused, destinationMoles))
                            continue;

                        moleDelta += molesDiffused;
                        energyDelta += (Mole64)molesDiffused * molarHeatCapacity * source.TemperatureDifference;
                        continue;
                    }

                    if (TFaces.IsRestricted && TFaces.IsOccupied)
                    {
                        moleDelta = DebitOccupiedRestricted(
                            moleDelta, molesDiffused, grahamFactors[gas], debitFactors[..debitCount],
                            debitOpenFractions[..debitCount], outgoingNeighbors[..outgoingCount],
                            outgoingFactors[..outgoingCount], outgoingOpenFractions[..outgoingCount], voxelMoles,
                            columnBase);

                        continue;
                    }

                    if (TFaces.IsRestricted)
                    {
                        moleDelta = DebitRestricted(
                            moleDelta, molesDiffused, grahamFactors[gas], debitFactors[..debitCount],
                            outgoingNeighbors[..outgoingCount], outgoingFactors[..outgoingCount], voxelMoles,
                            columnBase);

                        continue;
                    }

                    if (TFaces.IsOccupied)
                    {
                        moleDelta = DebitOccupied(
                            moleDelta, molesDiffused, debitScale, outgoingNeighbors[..outgoingCount],
                            outgoingFactors[..outgoingCount], voxelMoles, columnBase);

                        continue;
                    }

                    // The voxel's own debit and refunds move gas at its own temperature, so they move no energy.
                    moleDelta -= molesDiffused * validCount;

                    // Refunds are not frequent.
                    // The loop-invariant half of the suppression test is a condition before the loop, and not a test
                    // in each iteration.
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

        // A rented table goes back to the pool only on the usual path. If an exception occurs, the garbage collector
        // releases the table.
        if (rented != null)
            ArrayPool<JoulePerMoleKelvin>.Shared.Return(rented);

        if (rentedGraham != null)
            ArrayPool<Scalar>.Shared.Return(rentedGraham);
    }

    /// <summary>
    ///     Applies a voxel's own debit and refunds for one gas across restricted faces.
    /// </summary>
    /// <param name="moleDelta">The voxel's mole delta for the gas so far.</param>
    /// <param name="molesDiffused">The voxel's transfer of the gas to one open face.</param>
    /// <param name="grahamFactor">The gas's <see cref="TransportPhysics.GrahamFactor" />.</param>
    /// <param name="debitFactors">The face factor of each air or void face, in slot order.</param>
    /// <param name="outgoingNeighbors">The air neighbors, in slot order.</param>
    /// <param name="outgoingFactors">
    ///     The face factor to each entry of <paramref name="outgoingNeighbors" />.
    /// </param>
    /// <param name="voxelMoles">The workspace's <see cref="DiffusionWorkspace.VoxelMoles" />.</param>
    /// <param name="columnBase">The gas's first entry in <paramref name="voxelMoles" />.</param>
    /// <returns>The updated mole delta.</returns>
    /// <remarks>
    ///     A refund does the suppression test of the neighbor again on the same scaled deposit, so the two voxels
    ///     agree on which deposits the gather discards. The test runs for each neighbor, because a transfer more than
    ///     <see cref="TransportSchedule.MinimumTrackedMoles" /> can become less than it after the scale.
    /// </remarks>
    private static Mole DebitRestricted(
        Mole moleDelta, Mole molesDiffused, [Quantity("dimensionless")] Scalar grahamFactor,
        ReadOnlySpan<Scalar> debitFactors,
        ReadOnlySpan<ushort> outgoingNeighbors, ReadOnlySpan<Scalar> outgoingFactors, Mole[] voxelMoles,
        int columnBase)
    {
        Scalar debitScale = 0f;
        for (int face = 0; face < debitFactors.Length; face++)
            debitScale += TransportPhysics.EffectiveFaceFactor(debitFactors[face], grahamFactor);

        moleDelta -= molesDiffused * debitScale;
        for (int outgoing = 0; outgoing < outgoingNeighbors.Length; outgoing++)
        {
            Scalar factor = TransportPhysics.EffectiveFaceFactor(outgoingFactors[outgoing], grahamFactor);
            Mole deposit = molesDiffused * factor;
            if (IsSuppressed(deposit, voxelMoles[columnBase + outgoingNeighbors[outgoing]]))
                moleDelta += deposit;
        }

        return moleDelta;
    }

    /// <summary>
    ///     Does <see cref="DebitRestricted" /> in a chunk with occupied volume and no restricted faces, where each face
    ///     scales by its open fraction alone.
    /// </summary>
    /// <param name="moleDelta">The voxel's mole delta for the gas so far.</param>
    /// <param name="molesDiffused">The voxel's transfer of the gas to one open face.</param>
    /// <param name="debitScale">The sum of the open fractions of the air and void faces, in slot order.</param>
    /// <param name="outgoingNeighbors">The air neighbors, in slot order.</param>
    /// <param name="outgoingFractions">
    ///     The open fraction to each entry of <paramref name="outgoingNeighbors" />.
    /// </param>
    /// <param name="voxelMoles">The workspace's <see cref="DiffusionWorkspace.VoxelMoles" />.</param>
    /// <param name="columnBase">The gas's first entry in <paramref name="voxelMoles" />.</param>
    /// <returns>The updated mole delta.</returns>
    /// <remarks>
    ///     <see cref="FaceScale" /> with <c>k = 1</c> is the open fraction, bit for bit. Thus, the method gives the
    ///     bits of <see cref="DebitOccupiedRestricted" /> with each face factor at 1.
    /// </remarks>
    private static Mole DebitOccupied(
        Mole moleDelta, Mole molesDiffused, Scalar debitScale, ReadOnlySpan<ushort> outgoingNeighbors,
        ReadOnlySpan<Scalar> outgoingFractions, Mole[] voxelMoles, int columnBase)
    {
        moleDelta -= molesDiffused * debitScale;
        for (int outgoing = 0; outgoing < outgoingNeighbors.Length; outgoing++)
        {
            Mole deposit = molesDiffused * outgoingFractions[outgoing];
            if (IsSuppressed(deposit, voxelMoles[columnBase + outgoingNeighbors[outgoing]]))
                moleDelta += deposit;
        }

        return moleDelta;
    }

    /// <summary>
    ///     Does <see cref="DebitRestricted" /> in a chunk with occupied volume and restricted faces, where each face
    ///     scales by <see cref="FaceScale" />.
    /// </summary>
    /// <param name="moleDelta">The voxel's mole delta for the gas so far.</param>
    /// <param name="molesDiffused">The voxel's transfer of the gas to one open face.</param>
    /// <param name="grahamFactor">The gas's <see cref="TransportPhysics.GrahamFactor" />.</param>
    /// <param name="debitFactors">The face factor of each air or void face, in slot order.</param>
    /// <param name="debitOpenFractions">The open fraction of each entry of <paramref name="debitFactors" />.</param>
    /// <param name="outgoingNeighbors">The air neighbors, in slot order.</param>
    /// <param name="outgoingFactors">
    ///     The face factor to each entry of <paramref name="outgoingNeighbors" />.
    /// </param>
    /// <param name="outgoingOpenFractions">
    ///     The open fraction to each entry of <paramref name="outgoingNeighbors" />.
    /// </param>
    /// <param name="voxelMoles">The workspace's <see cref="DiffusionWorkspace.VoxelMoles" />.</param>
    /// <param name="columnBase">The gas's first entry in <paramref name="voxelMoles" />.</param>
    /// <returns>The updated mole delta.</returns>
    private static Mole DebitOccupiedRestricted(
        Mole moleDelta, Mole molesDiffused, [Quantity("dimensionless")] Scalar grahamFactor,
        ReadOnlySpan<Scalar> debitFactors, ReadOnlySpan<Scalar> debitOpenFractions,
        ReadOnlySpan<ushort> outgoingNeighbors, ReadOnlySpan<Scalar> outgoingFactors,
        ReadOnlySpan<Scalar> outgoingOpenFractions, Mole[] voxelMoles, int columnBase)
    {
        Scalar debitScale = 0f;
        for (int face = 0; face < debitFactors.Length; face++)
            debitScale += FaceScale(debitFactors[face], grahamFactor, debitOpenFractions[face]);

        moleDelta -= molesDiffused * debitScale;
        for (int outgoing = 0; outgoing < outgoingNeighbors.Length; outgoing++)
        {
            Scalar scale = FaceScale(outgoingFactors[outgoing], grahamFactor, outgoingOpenFractions[outgoing]);
            Mole deposit = molesDiffused * scale;
            if (IsSuppressed(deposit, voxelMoles[columnBase + outgoingNeighbors[outgoing]]))
                moleDelta += deposit;
        }

        return moleDelta;
    }

    /// <summary>
    ///     Returns the scale <c>k_eff·o</c> of one gas's transfer across a face.
    /// </summary>
    /// <param name="faceFactor">The face factor <c>k</c>.</param>
    /// <param name="grahamFactor">The gas's <see cref="TransportPhysics.GrahamFactor" />.</param>
    /// <param name="openFraction">The face's open fraction <c>o</c>.</param>
    /// <remarks>
    ///     <c>k = 1</c> gives <c>k_eff = 1</c>, and <c>o = 1</c> gives <c>k_eff</c>, both with no rounding error.
    ///     Every deposit, refund, and debit term of a face takes this one float, so they agree bit for bit.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Scalar FaceScale(Scalar faceFactor, Scalar grahamFactor, Scalar openFraction)
    {
        return TransportPhysics.EffectiveFaceFactor(faceFactor, grahamFactor) * openFraction;
    }

    /// <summary>
    ///     Commits the mole and energy deltas that the gather collected for the destination voxels in one tile through
    ///     <see cref="DiffusionWorkspace.Writer" />.
    /// </summary>
    /// <param name="workspace">The workspace that contains the completed deltas for the voxels of this tile.</param>
    /// <param name="start">The first destination active-air index that this invocation owns.</param>
    /// <param name="length">The number of destination active-air indices that this invocation owns.</param>
    /// <remarks>
    ///     Only one invocation owns each destination voxel. The delta buffers contain one run of
    ///     <see cref="AtmosSolverChunk.ColumnCount" /> values for each active-air index, in column order,
    ///     and one energy for each active-air index.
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
    ///     The phases read the table one time for each voxel and gas. A configuration lookup adds a bounds test and
    ///     two loads each time. No code makes a channel during a phase, so the table stays correct for the full call.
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
    /// <param name="Voxel">The voxel that diffuses the gas.</param>
    /// <param name="TemperatureDifference">
    ///     The source's validated temperature minus the destination's. It is zero for the destination.
    /// </param>
    /// <param name="IsSelf">
    ///     <see langword="true" /> if the source is the destination, which gets a debit and not a deposit.
    /// </param>
    /// <param name="FaceFactor">
    ///     The factor of the face between the source and the destination. The <see cref="OccupiedFaces" /> gather
    ///     stores the open fraction of the face here. It is 1 for the destination and in an open chunk.
    /// </param>
    /// <remarks>
    ///     The <see cref="OccupiedRestrictedFaces" /> gather keeps the open fraction of each source in a parallel
    ///     span. Thus, the struct that the other copies read in the inner loop has no field that they do not use.
    /// </remarks>
    private readonly record struct DiffusionSource(
        ushort Voxel,
        Kelvin64 TemperatureDifference,
        bool IsSelf,
        Scalar FaceFactor);
}
