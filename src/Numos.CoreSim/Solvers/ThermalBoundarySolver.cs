using Numos.CoreSim.Datatypes.Events;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Solves simultaneous, conservative thermal diffusion across chunk boundaries.
/// </summary>
internal sealed class ThermalBoundarySolver : IAtmosSolverStage
{
    private readonly List<ThermalBoundaryConductance> _activeEdges = [];
    private readonly HashSet<ThermalBoundaryEdge> _edges = [];
    private readonly Dictionary<ThermalVoxelAddress, Joule64> _energyDeltas = [];
    private readonly Dictionary<ThermalVoxelAddress, JoulePerKelvin64> _incidentConductances = [];
    private readonly List<ThermalBoundaryEdge> _orderedEdges = [];
    private readonly Dictionary<ThermalVoxelAddress, ThermalBoundaryState> _states = [];

    public void Solve(AtmosSolverExecutionContext context)
    {
        ResetWorkspace();
        JoulePerKelvin thermalConductance =
            AtmosSolverMath.ScaleThermalConductance(context.TickConfig.ThermalConductance, context.ThermalStepScale);
        if (thermalConductance <= 0f)
            return;

        CollectEdges(context);
        if (_edges.Count == 0)
            return;

        _orderedEdges.AddRange(_edges);
        _orderedEdges.Sort(CompareEdges);
        AccumulateConductances(context, thermalConductance);
        AccumulateEnergyDeltas();
        ApplyEnergyDeltas(context);
    }

    internal void ClearTransientState()
    {
        ResetWorkspace();
    }

    private void ResetWorkspace()
    {
        _edges.Clear();
        _orderedEdges.Clear();
        _states.Clear();
        _incidentConductances.Clear();
        _activeEdges.Clear();
        _energyDeltas.Clear();
    }

    private void CollectEdges(AtmosSolverExecutionContext context)
    {
        BoundaryEventBatchStorage<ThermalBoundaryEvent> boundaryBatches =
            BoundaryEventBatches<ThermalBoundaryEvent>.Get(context);

        if (!boundaryBatches.TryConsume(context.TickCount))
            return;

        // Batch order does not matter here. Events only feed the _edges set, which deduplicates them.
        // Solve sorts _orderedEdges from that set before anything downstream reads edge order.
        for (int batchIndex = 0; batchIndex < boundaryBatches.Count; batchIndex++)
        {
            BoundaryEventBatch<ThermalBoundaryEvent> batch = boundaryBatches[batchIndex];
            if (!context.TryGetChunk(batch.Key, out var sourceChunk))
                continue;

            // A flat grid emits an event for nearly every voxel, so the six face neighbours are looked up once per
            // batch instead of once per voxel and direction. A missing neighbour stays null and skips that face.
            var neighbors = new FaceNeighbors(context, batch.Key);
            for (int eventIndex = 0; eventIndex < batch.Count; eventIndex++)
                CollectEdges(sourceChunk, batch.Key, in neighbors, batch[eventIndex]);
        }
    }

    private void CollectEdges(
        AtmosChunk sourceChunk, Int3 sourcePosition, in FaceNeighbors neighbors,
        ThermalBoundaryEvent boundaryEvent)
    {
        var localPosition = sourceChunk.GetXyzInt3(boundaryEvent.LocalVoxelIndex);
        var dimensions = sourceChunk.Dimensions;
        if (localPosition.X == 0)
            TryAddEdge(sourceChunk, sourcePosition, localPosition + Int3.NegX, Int3.NegX, neighbors.NegX);
        if (localPosition.X == dimensions.X - 1)
            TryAddEdge(sourceChunk, sourcePosition, localPosition + Int3.PosX, Int3.PosX, neighbors.PosX);
        if (localPosition.Y == 0)
            TryAddEdge(sourceChunk, sourcePosition, localPosition + Int3.NegY, Int3.NegY, neighbors.NegY);
        if (localPosition.Y == dimensions.Y - 1)
            TryAddEdge(sourceChunk, sourcePosition, localPosition + Int3.PosY, Int3.PosY, neighbors.PosY);
        if (localPosition.Z == 0)
            TryAddEdge(sourceChunk, sourcePosition, localPosition + Int3.NegZ, Int3.NegZ, neighbors.NegZ);
        if (localPosition.Z == dimensions.Z - 1)
            TryAddEdge(sourceChunk, sourcePosition, localPosition + Int3.PosZ, Int3.PosZ, neighbors.PosZ);
    }

    private void TryAddEdge(
        AtmosChunk sourceChunk, Int3 sourcePosition, Int3 targetPosition, Int3 direction,
        AtmosChunk? neighborChunk)
    {
        if (neighborChunk is null || targetPosition.IsWithin(default, sourceChunk.Dimensions))
            return;

        var neighborPosition = sourcePosition + direction;

        var neighborLocalPosition = (targetPosition + neighborChunk.Dimensions) % neighborChunk.Dimensions;
        ushort neighborIndex = neighborChunk.GetIndex(neighborLocalPosition);
        int neighborRoom = neighborChunk.VoxelRoomMap[neighborIndex];
        if (neighborRoom == VoxelClassification.RoomSolid ||
            neighborRoom == VoxelClassification.RoomVoid)
            return;

        ushort sourceIndex = sourceChunk.GetIndex(targetPosition - direction);
        int sourceRoom = sourceChunk.VoxelRoomMap[sourceIndex];
        if (sourceRoom == VoxelClassification.RoomSolid || sourceRoom == VoxelClassification.RoomVoid)
            return;

        var source = new ThermalVoxelAddress(sourcePosition, sourceIndex);
        var neighbor = new ThermalVoxelAddress(neighborPosition, neighborIndex);
        _edges.Add(
            CompareVoxels(source, neighbor) <= 0
                ? new ThermalBoundaryEdge(source, neighbor)
                : new ThermalBoundaryEdge(neighbor, source));
    }

    private void AccumulateConductances(AtmosSolverExecutionContext context, JoulePerKelvin thermalConductance)
    {
        foreach (var edge in _orderedEdges)
        {
            if (!TryGetState(context, edge.First, out var firstState) ||
                !TryGetState(context, edge.Second, out var secondState))
                continue;

            JoulePerKelvin conductance = AtmosSolverMath.CalculateThermalConductance(
                firstState.HeatCapacity,
                secondState.HeatCapacity,
                thermalConductance);

            AddConductance(_incidentConductances, edge.First, conductance);
            AddConductance(_incidentConductances, edge.Second, conductance);
            _activeEdges.Add(new ThermalBoundaryConductance(edge, conductance));
        }
    }

    private void AccumulateEnergyDeltas()
    {
        foreach ((var edge, JoulePerKelvin conductance) in _activeEdges)
        {
            var firstState = _states[edge.First];
            var secondState = _states[edge.Second];
            Scalar64 scale = Math.Min(
                1d,
                Math.Min(
                    firstState.HeatCapacity / _incidentConductances[edge.First],
                    secondState.HeatCapacity / _incidentConductances[edge.Second]));

            Joule64 heatTransfer = scale *
                                   conductance *
                                   ((double)firstState.Temperature - secondState.Temperature);

            if (heatTransfer == 0d)
                continue;

            AddEnergy(_energyDeltas, edge.First, -heatTransfer);
            AddEnergy(_energyDeltas, edge.Second, heatTransfer);
        }
    }

    private void ApplyEnergyDeltas(AtmosSolverExecutionContext context)
    {
        foreach ((var address, Joule64 energyDelta) in _energyDeltas)
        {
            var state = _states[address];
            Kelvin newTemperature = MathF.Max(
                0f,
                state.Temperature + (float)(energyDelta / state.HeatCapacity));

            state.Chunk.Temperature[address.LocalVoxelIndex] = newTemperature;
            state.Chunk.TotalPressure[address.LocalVoxelIndex] = AtmosSolverMath.CalculatePressureAtVoxel(
                context.TickConfig,
                state.Chunk,
                address.LocalVoxelIndex);

            state.Chunk.MarkChanged();
        }
    }

    private bool TryGetState(
        AtmosSolverExecutionContext context, ThermalVoxelAddress address,
        out ThermalBoundaryState state)
    {
        if (_states.TryGetValue(address, out state))
            return true;

        if (!context.TryGetChunk(address.ChunkPosition, out var chunk))
            return false;

        // TODO: consider AtmosChunk.TryGetThermalState. It is unclear whether this recalculation is required.
        ushort voxelIndex = address.LocalVoxelIndex;
        JoulePerKelvin heatCapacity = AtmosSolverMath.CalculateHeatCapacityAtVoxel(context.TickConfig, chunk, voxelIndex);
        chunk.TotalHeatCapacity[voxelIndex] = heatCapacity;
        if (!AtmosSolverMath.IsFinitePositive(heatCapacity) || chunk.IsVacuum[voxelIndex])
            return false;

        state = new ThermalBoundaryState(
            chunk,
            context.TickConfig.GetValidatedTemp(chunk.Temperature[voxelIndex]),
            heatCapacity);

        _states.Add(address, state);
        return true;
    }

    private static int CompareVoxels(ThermalVoxelAddress left, ThermalVoxelAddress right)
    {
        int comparison = AtmosSolverMath.CompareChunkPositions(left.ChunkPosition, right.ChunkPosition);
        return comparison != 0 ? comparison : left.LocalVoxelIndex.CompareTo(right.LocalVoxelIndex);
    }

    private static int CompareEdges(ThermalBoundaryEdge left, ThermalBoundaryEdge right)
    {
        int comparison = CompareVoxels(left.First, right.First);
        return comparison != 0 ? comparison : CompareVoxels(left.Second, right.Second);
    }

    private static void AddConductance(
        Dictionary<ThermalVoxelAddress, JoulePerKelvin64> values,
        ThermalVoxelAddress address, JoulePerKelvin64 value)
    {
        values[address] = values.GetValueOrDefault(address) + value;
    }

    private static void AddEnergy(
        Dictionary<ThermalVoxelAddress, Joule64> values,
        ThermalVoxelAddress address, Joule64 value)
    {
        values[address] = values.GetValueOrDefault(address) + value;
    }

    private readonly struct FaceNeighbors
    {
        public readonly AtmosChunk? NegX;
        public readonly AtmosChunk? PosX;
        public readonly AtmosChunk? NegY;
        public readonly AtmosChunk? PosY;
        public readonly AtmosChunk? NegZ;
        public readonly AtmosChunk? PosZ;

        public FaceNeighbors(AtmosSolverExecutionContext context, Int3 position)
        {
            NegX = Find(context, position + Int3.NegX);
            PosX = Find(context, position + Int3.PosX);
            NegY = Find(context, position + Int3.NegY);
            PosY = Find(context, position + Int3.PosY);
            NegZ = Find(context, position + Int3.NegZ);
            PosZ = Find(context, position + Int3.PosZ);
        }

        private static AtmosChunk? Find(AtmosSolverExecutionContext context, Int3 position) =>
            context.TryGetChunk(position, out var chunk) ? chunk : null;
    }

    private readonly record struct ThermalVoxelAddress(Int3 ChunkPosition, ushort LocalVoxelIndex);

    private readonly record struct ThermalBoundaryEdge(ThermalVoxelAddress First, ThermalVoxelAddress Second);

    private readonly record struct ThermalBoundaryConductance(
        ThermalBoundaryEdge Edge,
        JoulePerKelvin Conductance);

    private readonly record struct ThermalBoundaryState(
        AtmosChunk Chunk,
        Kelvin Temperature,
        JoulePerKelvin HeatCapacity);
}