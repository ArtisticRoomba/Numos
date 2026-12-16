using System.Buffers;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Legacy;

/// <summary>
///     Runs the <c>boundary-flow</c> stage: deterministic gas flow across the faces between chunks of one simulation.
/// </summary>
/// <remarks>
///     <para>
///         The stage reads the chunk-face voxels that <c>advection</c> wrote into <see cref="ChunkBoundaryEvents" />
///         in the same tick, and does nothing in a tick without them. Each face voxel sends bulk flow and diffusion to
///         its neighbor in the adjacent chunk. The stage computes only outflows, so each directed transfer counts one
///         time.
///     </para>
///     <para>
///         Each simulation's transfers go through one <see cref="AtmosTransferBatch" /> with
///         <see cref="AtmosOverdraw.Share" />. Each source chunk adds its outgoing transfers to its own lane. The
///         chunks do this in parallel when more than one chunk has face voxels and the number of these chunks is equal
///         to or more than the worker count. After the stage applies the batch, it resets the sleep timer of each chunk
///         that a transfer changed.
///     </para>
///     <para>
///         Each face of a voxel computes its request from the same moles, so a voxel with two or three outward faces
///         can ask for more of a gas than it holds. The batch then scales that voxel's requests of the gas to what it
///         holds.
///     </para>
///     <para>
///         A blocked face moves nothing. Across a partly open face, each gas's bulk flow and diffusion scale by
///         <see cref="TransportPhysics.EffectiveFaceFactor" />, as <c>advection</c> scales them inside a chunk.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.BoundaryFlow,
    RunsPerSecond = NumosStages.GasRunsPerSecond,
    Configurations = [GasTransportConfig.ConfigurationKey],
    SharesIntervalWith = NumosStages.Advection,
    Description = "Legacy gas transport across chunk faces. Pairs with advection.")]
internal sealed partial class BoundaryFlowSolver : IAtmosWorldSolver
{
    // The channel count up to which the per-channel tables of the compute pass live on the stack.
    private const int StackGasLimit = 64;

    // This dictionary stays across restores, which discard only the chunk views (see OnRestored).
    [NumosIgnore]
    private readonly Dictionary<AtmosSimulation, LegacyChunks> _chunks = new();

    // These lists hold chunk references from the latest run only. OnRestored clears them, because a restore replaces
    // all chunks.
    [NumosIgnore]
    private readonly List<ChunkBoundaryEvents.Batch> _orderedBatches = [];
    [NumosIgnore]
    private readonly List<PendingTransferBuffer> _pendingBuffers = [];

    [NumosIgnore]
    private TransportConfig? _config;

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig config = TransportConfig.Get(ref _config, context.Config);
        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        LegacyChunks.DropRemoved(_chunks, simulations);
        for (int index = 0; index < simulations.Count; index++)
            SolveSimulation(context, simulations[index], config);
    }

    public void OnRestored()
    {
        LegacyChunks.ForgetAll(_chunks);
        _orderedBatches.Clear();
        foreach (PendingTransferBuffer buffer in _pendingBuffers)
            buffer.Reset();
    }

    private void SolveSimulation(AtmosWorldSolverContext context, AtmosSimulation simulation, TransportConfig config)
    {
        ChunkBoundaryEvents events = simulation.GetSolverData(ChunkBoundaryEvents.FlowKey);
        _orderedBatches.Clear();
        if (!events.TryConsume(context.TickCount))
            return;

        for (int batchIndex = 0; batchIndex < events.Count; batchIndex++)
        {
            ChunkBoundaryEvents.Batch batch = events[batchIndex];
            if (batch.Count > 0)
                _orderedBatches.Add(batch);
        }

        int batchCount = _orderedBatches.Count;
        if (batchCount == 0)
            return;

        // Workers keep the active-air order in each batch. Thus, a sort of only the batch headers gives the same
        // chunk-position and voxel-index order, and the stage does not copy and sort all events.
        _orderedBatches.Sort(CompareBatches);

        LegacyChunks chunks = LegacyChunks.For(_chunks, simulation);
        chunks.Bind(context.Chunks(simulation));
        AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
        PreparePendingBuffers(chunks, batchCount, transfers);

        var inputs = new FlowInputs(config, context.DeltaTime, SpeciesDiffusionKernel.GetVoxelEdge(config.VoxelVolume));

        int workerCount = AtmosParallel.WorkerCount;
        if (batchCount > 1 && batchCount >= workerCount)
        {
            AtmosParallel.Run(batchCount, new ProcessBoundaryChunkAction(_orderedBatches, _pendingBuffers, inputs));
        }
        else
        {
            for (int index = 0; index < batchCount; index++)
                ProcessBoundaryChunk(_orderedBatches[index], _pendingBuffers[index], inputs);
        }

        transfers.Apply();

        // Intra-chunk sleep detection cannot see cross-chunk gradients, so each chunk that gave or received gas stays
        // eligible for the next tick. Apply queues a wake for each sleeping chunk whose stored values changed.
        for (int index = 0; index < batchCount; index++)
        {
            PendingTransferBuffer pending = _pendingBuffers[index];
            if (!pending.MovedGas)
                continue;

            pending.Source!.ResetSleepTimer();
            int credited = pending.CreditedDirections;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                if ((credited & (1 << direction)) != 0)
                    pending.Neighbors[direction]!.ResetSleepTimer();
            }
        }
    }

    /// <summary>
    ///     Gives each source batch of this tick a worker-exclusive buffer and opens the lane of the source. It also
    ///     resolves the source chunk and its six face neighbors.
    /// </summary>
    private void PreparePendingBuffers(LegacyChunks chunks, int batchCount, AtmosTransferBatch transfers)
    {
        while (_pendingBuffers.Count < batchCount)
            _pendingBuffers.Add(new PendingTransferBuffer());

        ReadOnlySpan<Int3> offsets = FaceDirections.Offsets;
        for (int index = 0; index < batchCount; index++)
        {
            PendingTransferBuffer pending = _pendingBuffers[index];
            pending.Clear();
            Int3 position = _orderedBatches[index].Chunk;
            TransportChunk? source = chunks.TryGetChunk(position, out TransportChunk found) ? found : null;
            pending.Source = source;
            pending.Lane = source != null ? transfers.Lane(source.Solver) : default;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                pending.Neighbors[direction] =
                    chunks.TryGetChunk(position + offsets[direction], out TransportChunk neighbor) ? neighbor : null;
            }
        }
    }

    /// <summary>
    ///     Computes each boundary-flow transfer of the batch of one source chunk and appends it to the lane of the
    ///     source.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The pass only reads chunk state. A write here causes a race, because a chunk can be the neighbor of two
    ///         or more sources at the same time. An example is a chunk between two sources on its opposite faces.
    ///     </para>
    ///     <para>
    ///         A source voxel's moles, temperature, and environment factor are the same for all directions, so the pass
    ///         reads them one time for each voxel. It reads the gas IDs, diffusivities, and Graham factors one time for
    ///         each batch. Each transfer uses the same inputs in the same order as a transfer computed edge by edge.
    ///     </para>
    /// </remarks>
    private static void ProcessBoundaryChunk(
        ChunkBoundaryEvents.Batch batch, PendingTransferBuffer pending, FlowInputs inputs)
    {
        TransportChunk? source = pending.Source;
        if (source is null)
            return;

        TransportConfig config = inputs.Config;
        AtmosSolverChunk sourceView = source.Solver;
        ReadOnlySpan<int> sourceRooms = sourceView.Classification;
        ReadOnlySpan<Pascal> sourcePressures = sourceView.Pressure;
        ReadOnlySpan<Kelvin> sourceTemperatures = sourceView.Temperature;
        bool sourceOccupied = sourceView.HasOccupiedVolume;
        ReadOnlySpan<CubicMetre> sourceGasVolumes = sourceOccupied ? sourceView.GasVolume : default;
        ReadOnlySpan<PascalPerMoleKelvin> sourcePressurePerMoleKelvin =
            sourceOccupied ? sourceView.PressurePerMoleKelvin : default;

        ReadOnlySpan<Int3> offsets = FaceDirections.Offsets;
        Int3 dimensions = source.Dimensions;
        int gasCount = sourceView.ColumnCount;

        // The per-channel tables hold the gas IDs, diffusivities, Graham factors, the moles of the current voxel, and
        // the moles that one face requests.
        const int valuesPerGas = 4;
        int[]? rentedIds = null;
        float[]? rentedValues = null;
        Span<int> gasIds = gasCount <= StackGasLimit
            ? stackalloc int[StackGasLimit]
            : rentedIds = ArrayPool<int>.Shared.Rent(gasCount);

        Span<float> values = gasCount <= StackGasLimit
            ? stackalloc float[StackGasLimit * valuesPerGas]
            : rentedValues = ArrayPool<float>.Shared.Rent(gasCount * valuesPerGas);

        gasIds = gasIds[..gasCount];
        Span<SquareMetrePerSecond> diffusivities = values[..gasCount];
        Span<Mole> sourceMoles = values.Slice(gasCount, gasCount);
        Span<Mole> requests = values.Slice(gasCount * 2, gasCount);
        Span<Scalar> grahamFactors = values.Slice(gasCount * 3, gasCount);
        for (int gas = 0; gas < gasCount; gas++)
        {
            int gasId = sourceView.GetColumnGasId(gas);
            gasIds[gas] = gasId;
            diffusivities[gas] = config.GetDiffusionCoefficient(gasId);
            grahamFactors[gas] = config.GetGrahamFactor(gasId);
        }

        ushort[] voxels = batch.Voxels;
        for (int eventIndex = 0; eventIndex < batch.Count; eventIndex++)
        {
            ushort sourceIndex = voxels[eventIndex];
            Int3 localPosition = source.GetXyzInt3(sourceIndex);

            // The source voxel checks come after the neighbor checks, so a voxel with no outward face reads no gas.
            bool sourceChecked = false;
            Mole totalMoles = 0f;
            Kelvin sourceTemperature = 0f;
            Pascal sourcePressure = 0f;
            PerSquareMetre environmentFactor = 0f;
            Scalar sourceShare = 1f;
            Scalar volumeRatio = 1f;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                Int3 targetPosition = localPosition + offsets[direction];
                if (targetPosition.IsWithin(default, dimensions))
                    continue;

                TransportChunk? neighbor = pending.Neighbors[direction];
                if (neighbor is null)
                    continue;

                AtmosSolverChunk neighborView = neighbor.Solver;
                Int3 neighborDimensions = neighbor.Dimensions;
                Int3 neighborPosition = (targetPosition + neighborDimensions) % neighborDimensions;
                ushort neighborIndex = (ushort)neighbor.GetIndexUnsafe(neighborPosition);
                int neighborRoom = neighborView.Classification[neighborIndex];
                if (neighborRoom == VoxelClassification.RoomSolid)
                    continue;

                Scalar faceFactor = 1f;
                if (sourceView.HasRestrictedFaces || neighborView.HasRestrictedFaces)
                {
                    faceFactor = sourceView.GetFaceFactor(sourceIndex, direction, neighborView, neighborIndex);
                    if (faceFactor == 0f)
                        continue;
                }

                if (!sourceChecked)
                {
                    sourceChecked = true;
                    int sourceRoom = sourceRooms[sourceIndex];
                    if (TransportChunk.IsAirRoom(sourceRoom))
                    {
                        for (int gas = 0; gas < gasCount; gas++)
                        {
                            Mole moles = sourceView.ColumnMoles(gas)[sourceIndex];
                            sourceMoles[gas] = moles;
                            totalMoles += moles;
                        }
                    }

                    // The code writes this test as the negation of the test below, so a NaN total receives inputs and
                    // flows.
                    if (!(totalMoles <= 0f))
                    {
                        sourceTemperature = config.GetValidatedTemp(sourceTemperatures[sourceIndex]);
                        sourcePressure = sourcePressures[sourceIndex];
                        environmentFactor = SpeciesDiffusionKernel.EnvironmentFactor(
                            config,
                            sourcePressure,
                            sourceTemperature,
                            inputs.VoxelEdge);

                        if (sourceOccupied)
                        {
                            CubicMetre gasVolume = sourceGasVolumes[sourceIndex];
                            sourceShare = MathF.Min(1f, gasVolume / config.VoxelVolume);
                            volumeRatio = config.VoxelVolume / gasVolume;
                        }
                    }
                }

                // Only outflows are important, so the loop stops for a voxel that cannot have one.
                if (totalMoles <= 0f)
                    break;

                bool isVoid = neighborRoom == VoxelClassification.RoomVoid;
                Pascal neighborPressure = isVoid ? 0f : neighborView.Pressure[neighborIndex];
                PascalPerMoleKelvin pressurePerMoleKelvin = config.PressurePerMoleKelvin;
                bool occupiedFace = sourceOccupied || neighborView.HasOccupiedVolume;
                Scalar openFraction = 1f;
                if (occupiedFace)
                {
                    pressurePerMoleKelvin = FacePressurePerMoleKelvin(
                        config,
                        sourcePressurePerMoleKelvin,
                        sourceIndex,
                        neighborView,
                        neighborIndex,
                        isVoid);

                    openFraction = isVoid || !neighborView.HasOccupiedVolume
                        ? sourceShare
                        : MathF.Min(
                            sourceShare,
                            MathF.Min(1f, neighborView.GasVolume[neighborIndex] / config.VoxelVolume));
                }

                Mole advectedMoles = TransportPhysics.BulkFlowMoles(
                    config.BulkFlowCoefficient,
                    sourcePressure - neighborPressure,
                    sourceTemperature,
                    pressurePerMoleKelvin);

                var edge = new BoundaryEdge(
                    sourceIndex,
                    neighbor,
                    neighborIndex,
                    direction,
                    isVoid,
                    totalMoles,
                    advectedMoles,
                    environmentFactor,
                    faceFactor,
                    occupiedFace,
                    volumeRatio,
                    openFraction);

                RequestSpecies(in edge, sourceMoles, gasIds, diffusivities, grahamFactors, inputs.DeltaTime, requests);
                QueueTransfers(in edge, gasIds, requests, pending);
            }
        }

        // A rented table goes back to the pool only on the usual path. The garbage collector collects a table that an
        // exception discards.
        if (rentedIds != null)
            ArrayPool<int>.Shared.Return(rentedIds);

        if (rentedValues != null)
            ArrayPool<float>.Shared.Return(rentedValues);
    }

    /// <summary>
    ///     Returns the <c>R/V</c> of a face across the chunk boundary when either side has occupied volume.
    /// </summary>
    /// <param name="config">The configuration table of the run.</param>
    /// <param name="sourcePressurePerMoleKelvin">
    ///     The source chunk's <c>R/V</c> per voxel, or empty for the configured one.
    /// </param>
    /// <param name="sourceIndex">The source voxel index.</param>
    /// <param name="neighborView">The neighbor chunk.</param>
    /// <param name="neighborIndex">The neighbor voxel index.</param>
    /// <param name="isVoid"><see langword="true" /> if the neighbor voxel is void.</param>
    /// <remarks>
    ///     An air face takes <c>R/V_f</c> with the face volume <c>V_f = min(V_a, V_b, V)</c>, as inside a chunk: the
    ///     largest of the two voxels' <c>R/V</c> and the configured one. Void has no gas volume, so a face into void
    ///     takes the source's own <c>R/V</c>.
    /// </remarks>
    private static PascalPerMoleKelvin FacePressurePerMoleKelvin(
        TransportConfig config,
        ReadOnlySpan<PascalPerMoleKelvin> sourcePressurePerMoleKelvin,
        ushort sourceIndex,
        scoped in AtmosSolverChunk neighborView,
        ushort neighborIndex,
        bool isVoid)
    {
        PascalPerMoleKelvin own = sourcePressurePerMoleKelvin.IsEmpty
            ? config.PressurePerMoleKelvin
            : sourcePressurePerMoleKelvin[sourceIndex];

        if (isVoid)
            return own;

        PascalPerMoleKelvin neighbor = neighborView.HasOccupiedVolume
            ? neighborView.PressurePerMoleKelvin[neighborIndex]
            : config.PressurePerMoleKelvin;

        return MathF.Max(MathF.Max(own, neighbor), config.PressurePerMoleKelvin);
    }

    /// <summary>
    ///     Computes the moles of each gas that bulk flow and diffusion request to move across one boundary edge.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The math is the math that <c>advection</c> applies in a chunk, for one edge. This method only reads the
    ///         neighbor. Its writes wait for <see cref="AtmosTransferBatch.Apply" />.
    ///     </para>
    ///     <para>
    ///         A partly open face scales the bulk amount by the gas's <c>k_eff</c>. On a face with occupied volume on
    ///         either side, the diffused amount is capped first, then multiplied by <c>V / V_i</c> of the source and by
    ///         <see cref="SpeciesDiffusionKernel.FaceScale" />, the order of the in-chunk kernel. On any other face it
    ///         takes the same <c>k_eff</c> as the bulk amount. The suppression test reads the scaled quantity, the one
    ///         that goes across the face.
    ///     </para>
    /// </remarks>
    private static void RequestSpecies(
        scoped in BoundaryEdge edge, ReadOnlySpan<Mole> sourceMoles, ReadOnlySpan<int> gasIds,
        ReadOnlySpan<SquareMetrePerSecond> diffusivities, ReadOnlySpan<Scalar> grahamFactors, Second deltaTime,
        Span<Mole> requests)
    {
        for (int gas = 0; gas < sourceMoles.Length; gas++)
        {
            Mole moles = sourceMoles[gas];
            Mole molesAdvected = edge.AdvectedMoles * (moles / edge.TotalMoles);
            Mole molesDiffused =
                TransportPhysics.DiffusedMoles(diffusivities[gas], edge.EnvironmentFactor, moles, deltaTime);

            if (edge.OccupiedVolume)
            {
                if (edge.FaceFactor < 1f)
                    molesAdvected *= TransportPhysics.EffectiveFaceFactor(edge.FaceFactor, grahamFactors[gas]);

                Scalar faceScale =
                    SpeciesDiffusionKernel.FaceScale(edge.FaceFactor, grahamFactors[gas], edge.OpenFraction);

                molesDiffused = molesDiffused * edge.VolumeRatio * faceScale;
            }
            else if (edge.FaceFactor < 1f)
            {
                Scalar gasFactor = TransportPhysics.EffectiveFaceFactor(edge.FaceFactor, grahamFactors[gas]);
                molesAdvected *= gasFactor;
                molesDiffused *= gasFactor;
            }

            // The channel search on the neighbor runs only for a deposit that the suppression test can discard.
            if (molesDiffused < TransportSchedule.MinimumTrackedMoles &&
                SpeciesDiffusionKernel.IsSuppressed(molesDiffused, GetGasMoles(edge.Neighbor.Solver, edge.NeighborIndex, gasIds[gas])))
                molesDiffused = 0;

            requests[gas] = MathF.Min(moles, molesAdvected + molesDiffused);
        }
    }

    /// <summary>
    ///     Appends the requests of one edge to the lane of the source: a <c>Move</c> record into the neighbor voxel, or
    ///     a <c>Vent</c> record into void.
    /// </summary>
    /// <remarks>
    ///     The records keep the order of direction, then channel, because that order sets how the batch adds them.
    /// </remarks>
    private static void QueueTransfers(
        scoped in BoundaryEdge edge, ReadOnlySpan<int> gasIds, ReadOnlySpan<Mole> requests,
        PendingTransferBuffer pending)
    {
        AtmosTransferLane lane = pending.Lane;
        bool movedGas = false;
        if (edge.IsVoid)
        {
            for (int gas = 0; gas < requests.Length; gas++)
            {
                Mole request = requests[gas];
                if (request <= 0f)
                    continue;

                lane.Vent(edge.SourceIndex, gasIds[gas], request);
                movedGas = true;
            }
        }
        else
        {
            var target = new AtmosTransferCell(edge.Neighbor.Solver, edge.NeighborIndex);
            for (int gas = 0; gas < requests.Length; gas++)
            {
                Mole request = requests[gas];
                if (request <= 0f)
                    continue;

                lane.Move(edge.SourceIndex, target, gasIds[gas], request);
                movedGas = true;
            }

            if (movedGas)
                pending.CreditedDirections |= 1 << edge.Direction;
        }

        if (movedGas)
            pending.MovedGas = true;
    }

    /// <summary>
    ///     Reads one gas at a voxel by gas ID. A missing channel gives zero moles.
    /// </summary>
    /// <remarks>
    ///     The compute pass uses this method on the neighbor chunk, whose channel order can be different from the order
    ///     of the source. It runs during the parallel compute pass. This is correct only because no code makes channels
    ///     before <see cref="AtmosTransferBatch.Apply" /> runs.
    /// </remarks>
    private static Mole GetGasMoles(AtmosSolverChunk view, ushort voxelIndex, int gasId)
    {
        int channel = view.ColumnOf(gasId);
        return channel >= 0 ? view.ColumnMoles(channel)[voxelIndex] : 0f;
    }

    private static int CompareBatches(ChunkBoundaryEvents.Batch left, ChunkBoundaryEvents.Batch right)
    {
        return Int3.CompareXYZ(left.Chunk, right.Chunk);
    }

    /// <summary>
    ///     One source voxel and the neighbor voxel it flows into, with the inputs that each gas of the edge shares.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>FaceFactor</c> is the factor from
    ///         <see cref="AtmosSolverChunk.GetFaceFactor(int, int, AtmosSolverChunk, int)" />, and 1 when neither
    ///         chunk has restricted faces.
    ///     </para>
    ///     <para>
    ///         <c>OccupiedVolume</c> is <see langword="true" /> when either chunk has
    ///         <see cref="AtmosSolverChunk.HasOccupiedVolume" />. <c>VolumeRatio</c> is then <c>V / V_i</c> of the
    ///         source, or 1 when only the neighbor's chunk has occupied volume. <c>OpenFraction</c> is
    ///         <c>o = min(s_source, s_neighbor)</c> with <c>s = min(1, V_i / V)</c>, or <c>s_source</c> into void. Both
    ///         are 1 when <c>OccupiedVolume</c> is <see langword="false" />.
    ///     </para>
    /// </remarks>
    private readonly record struct BoundaryEdge(
        ushort SourceIndex,
        TransportChunk Neighbor,
        ushort NeighborIndex,
        int Direction,
        bool IsVoid,
        Mole TotalMoles,
        Mole AdvectedMoles,
        PerSquareMetre EnvironmentFactor,
        Scalar FaceFactor,
        bool OccupiedVolume,
        Scalar VolumeRatio,
        Scalar OpenFraction);

    /// <summary>
    ///     The inputs of one run that the compute pass reads.
    /// </summary>
    /// <param name="Config">The configuration table of the run.</param>
    /// <param name="DeltaTime">The gas time the diffusion transfers cover.</param>
    /// <param name="VoxelEdge">The voxel edge from <see cref="SpeciesDiffusionKernel.GetVoxelEdge" />.</param>
    private readonly record struct FlowInputs(TransportConfig Config, Second DeltaTime, Metre VoxelEdge);

    /// <summary>
    ///     One source chunk's state for one run: its chunk, its face neighbors, its lane, and what its transfers
    ///     touched.
    /// </summary>
    /// <remarks>
    ///     Only the worker that computes the source writes the buffer during the compute pass, so synchronization is
    ///     not necessary.
    /// </remarks>
    private sealed class PendingTransferBuffer
    {
        /// <summary>
        ///     The face neighbors of the source in the slot order of <see cref="FaceDirections" />, or
        ///     <see langword="null" /> where the simulation has no chunk.
        /// </summary>
        internal readonly TransportChunk?[] Neighbors = new TransportChunk?[FaceDirections.Count];

        /// <summary>
        ///     One bit per face direction whose neighbor gets gas from the source in this run.
        /// </summary>
        internal int CreditedDirections;

        /// <summary>
        ///     The lane of <see cref="Source" />, or <see langword="default" /> when it is <see langword="null" />.
        /// </summary>
        internal AtmosTransferLane Lane;

        /// <summary>
        ///     <see langword="true" /> if the run appended a transfer from the source.
        /// </summary>
        internal bool MovedGas;

        /// <summary>
        ///     The chunk whose batch this buffer computes, or <see langword="null" /> when no chunk is registered at
        ///     the batch's position.
        /// </summary>
        internal TransportChunk? Source;

        internal void Clear()
        {
            MovedGas = false;
            CreditedDirections = 0;
            Lane = default;
        }

        /// <summary>
        ///     Clears the buffer and removes all chunk references.
        /// </summary>
        internal void Reset()
        {
            Clear();
            Source = null;
            Array.Clear(Neighbors);
        }
    }

    private readonly struct ProcessBoundaryChunkAction(
        List<ChunkBoundaryEvents.Batch> orderedBatches,
        List<PendingTransferBuffer> pendingBuffers,
        FlowInputs inputs) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            ProcessBoundaryChunk(orderedBatches[index], pendingBuffers[index], inputs);
        }
    }
}