using System.Buffers;
using Numos.API;
using Numos.CoreSim;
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
///         its neighbor in the adjacent chunk. Only outflows are computed, so each directed transfer counts once.
///     </para>
///     <para>
///         Each simulation's transfers go through one <see cref="AtmosTransferBatch" /> with
///         <see cref="AtmosOverdraw.Share" />:
///     </para>
///     <list type="number">
///         <item>Each source chunk computes its outgoing transfers in parallel and appends them to its own lane. The
///         pass only reads chunk state, so it is safe for any chunk-grid topology.</item>
///         <item><see cref="AtmosTransferBatch.Apply" /> orders the lanes by chunk position and nets each voxel's
///         transfers in that order, so the result does not depend on the worker count.</item>
///         <item>The stage resets the sleep timer of every chunk that a transfer touched.</item>
///     </list>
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

    [NumosIgnore] private TransportConfig? _config;

    // Kept across restores, which drop only the chunk views (see OnRestored).
    [NumosIgnore] private readonly Dictionary<AtmosSimulation, LegacyChunks> _chunks = new();

    // Hold chunk references from the latest run only. OnRestored drops them, because a restore replaces every chunk.
    [NumosIgnore] private readonly List<ChunkBoundaryEvents.Batch> _orderedBatches = [];
    [NumosIgnore] private readonly List<PendingTransferBuffer> _pendingBuffers = [];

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

        // Workers keep active-air order inside each batch, so sorting only the batch headers gives the same
        // chunk-position and voxel-index order without copying and sorting every event.
        _orderedBatches.Sort(CompareBatches);

        LegacyChunks chunks = LegacyChunks.For(_chunks, simulation);
        chunks.Bind(context.Chunks(simulation));
        AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
        PreparePendingBuffers(chunks, batchCount, transfers);

        var inputs = new FlowInputs(
            config, context.DeltaTime, SpeciesDiffusionKernel.GetVoxelEdge(config.VoxelVolume));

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

        // Intra-chunk sleep detection cannot see cross-chunk gradients, so every chunk that gave or got gas stays
        // eligible for the next tick. Apply has already woken each sleeping chunk whose stored values changed.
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
    ///     Gives each of this tick's source batches a worker-exclusive buffer, resolves its source chunk and the six
    ///     face neighbors of the source, and opens the source's lane.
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
    ///     Computes every boundary-flow transfer of one source chunk's batch and appends it to the source's lane.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The pass only reads chunk state. Writing it here would race, because a chunk can be the neighbor of more
    ///         than one source at once, for example of two chunks on its opposite faces.
    ///     </para>
    ///     <para>
    ///         A source voxel's moles, temperature, and environment factor do not depend on the direction, so the pass
    ///         reads them once per voxel, and the gas ids and diffusivities once per batch. Every transfer still uses
    ///         the same inputs in the same order as one computed edge by edge.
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
        ReadOnlySpan<Int3> offsets = FaceDirections.Offsets;
        Int3 dimensions = source.Dimensions;
        int gasCount = sourceView.ColumnCount;

        // Per-channel tables: gas ids, diffusivities, Graham factors, the current voxel's moles, and the moles one
        // face asks for.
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

                    // Written as the negation of the test below, so a NaN total gets real inputs and flows.
                    if (!(totalMoles <= 0f))
                    {
                        sourceTemperature = config.GetValidatedTemp(sourceTemperatures[sourceIndex]);
                        sourcePressure = sourcePressures[sourceIndex];
                        environmentFactor = SpeciesDiffusionKernel.EnvironmentFactor(
                            config, sourcePressure, sourceTemperature, inputs.VoxelEdge);
                    }
                }

                // Only outflows matter. Skip this voxel if it cannot have any.
                if (totalMoles <= 0f)
                    break;

                bool isVoid = neighborRoom == VoxelClassification.RoomVoid;
                Pascal neighborPressure = isVoid ? 0f : neighborView.Pressure[neighborIndex];
                Mole advectedMoles = TransportPhysics.BulkFlowMoles(
                    config.BulkFlowCoefficient,
                    sourcePressure - neighborPressure,
                    sourceTemperature,
                    config.PressurePerMoleKelvin);

                var edge = new BoundaryEdge(
                    sourceIndex, neighbor, neighborIndex, direction, isVoid, totalMoles, advectedMoles,
                    environmentFactor, faceFactor);

                RequestSpecies(
                    in edge, sourceMoles, gasIds, diffusivities, grahamFactors, inputs.DeltaTime, requests);
                QueueTransfers(in edge, gasIds, requests, pending);
            }
        }

        // A rented table goes back only on the normal path. One lost to an exception is just collected.
        if (rentedIds != null)
            ArrayPool<int>.Shared.Return(rentedIds);

        if (rentedValues != null)
            ArrayPool<float>.Shared.Return(rentedValues);
    }

    /// <summary>
    ///     Computes the moles of every gas that bulk flow and diffusion ask to move across one boundary edge.
    /// </summary>
    /// <remarks>
    ///     The math is the one <c>advection</c> applies inside a chunk, for one edge. The neighbor is only read here.
    ///     Its writes wait for <see cref="AtmosTransferBatch.Apply" />. A partly open face scales both amounts before
    ///     the suppression test, so the test judges what crosses the face.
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

            if (edge.FaceFactor < 1f)
            {
                Scalar gasFactor = TransportPhysics.EffectiveFaceFactor(edge.FaceFactor, grahamFactors[gas]);
                molesAdvected *= gasFactor;
                molesDiffused *= gasFactor;
            }

            // The channel search on the neighbor only runs for a deposit that could be dropped.
            if (molesDiffused < TransportSchedule.MinimumTrackedMoles &&
                SpeciesDiffusionKernel.IsSuppressed(
                    molesDiffused, GetGasMoles(edge.Neighbor.Solver, edge.NeighborIndex, gasIds[gas])))
                molesDiffused = 0;

            requests[gas] = MathF.Min(moles, molesAdvected + molesDiffused);
        }
    }

    /// <summary>
    ///     Appends one edge's requests to the source's lane: a move into the neighbor voxel, or a vent into void.
    /// </summary>
    /// <remarks>
    ///     The records keep the order of direction, then channel, because that order fixes how the batch sums them.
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
    ///     Reads one gas at a voxel by id, treating a missing channel as zero moles.
    /// </summary>
    /// <remarks>
    ///     Used on the neighbor chunk, whose channel order need not match the source's. It runs during the parallel
    ///     compute pass, which is safe only because nothing creates channels until the batch is applied.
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
    ///     One source voxel and the neighbor voxel it flows into, with the inputs every gas of the edge shares.
    /// </summary>
    /// <remarks>
    ///     <c>FaceFactor</c> is the factor from
    ///     <see cref="AtmosSolverChunk.GetFaceFactor(int, int, AtmosSolverChunk, int)" />, and 1 when neither chunk
    ///     has restricted faces.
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
        Scalar FaceFactor);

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
    ///     Only the worker that computes the source writes the buffer during the compute pass, so it needs no
    ///     synchronization.
    /// </remarks>
    private sealed class PendingTransferBuffer
    {
        /// <summary>
        ///     The face neighbors of the source in the slot order of <see cref="FaceDirections" />, or
        ///     <see langword="null" /> where the simulation has no chunk.
        /// </summary>
        internal readonly TransportChunk?[] Neighbors = new TransportChunk?[FaceDirections.Count];

        /// <summary>
        ///     The chunk whose batch this buffer computes, or <see langword="null" /> when no chunk is registered at
        ///     the batch's position.
        /// </summary>
        internal TransportChunk? Source;

        /// <summary>
        ///     The lane of <see cref="Source" />, or <see langword="default" /> when it is <see langword="null" />.
        /// </summary>
        internal AtmosTransferLane Lane;

        /// <summary>
        ///     Whether the run appended any transfer from the source.
        /// </summary>
        internal bool MovedGas;

        /// <summary>
        ///     One bit per face direction whose neighbor gets gas from the source in this run.
        /// </summary>
        internal int CreditedDirections;

        internal void Clear()
        {
            MovedGas = false;
            CreditedDirections = 0;
            Lane = default;
        }

        /// <summary>
        ///     Clears the buffer and drops every chunk reference.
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
