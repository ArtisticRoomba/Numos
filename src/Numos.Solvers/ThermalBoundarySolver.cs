using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Runs the <c>thermal-boundary</c> stage: conservative heat conduction across chunk faces in each simulation, for
///     all faces at the same time.
/// </summary>
/// <remarks>
///     <para>
///         The stage reads the chunk-face voxels that <c>thermodynamics</c> wrote into
///         <see cref="ChunkBoundaryEvents" /> in the same tick, and does nothing in a tick without them. A face edge
///         connects two air voxels in face-adjacent chunks when the face between them is not blocked. The stage solves
///         each edge one time, in canonical voxel order, so the order of the batches does not change the result.
///     </para>
///     <para>
///         The stage runs on the callback thread. It reads the cached heat capacity of each voxel. It commits the heat
///         of each edge as one <see cref="AtmosTransferBatch.Conduct" /> record, in edge order, through one batch for
///         each simulation. The batch adds the heat of each voxel to one value and keeps the pressure up to date. It
///         does not wake a sleeping chunk that it adds heat to.
///     </para>
///     <para>
///         The transport stage selects if a heated sleeping chunk wakes. Each transport stage examines the faces inside
///         the chunk: <c>euler-flow</c> wakes it when a pressure difference is more than <c>WakePressureDelta</c>, and
///         <c>advection</c> when a relative pressure difference is equal to or more than <c>SleepEpsilon</c>. A chunk
///         heated evenly stays asleep.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.ThermalBoundary,
    RunsPerSecond = NumosStages.ThermalRunsPerSecond,
    Configurations = [ThermalConfig.ConfigurationKey],
    SharesIntervalWith = NumosStages.Thermodynamics,
    Description = "Heat transport across chunk faces.")]
internal sealed partial class ThermalBoundarySolver : IAtmosWorldSolver
{
    [NumosScratch] private readonly List<ThermalBoundaryConductance> _activeEdges = [];
    [NumosScratch] private readonly HashSet<ThermalBoundaryEdge> _edges = [];
    [NumosScratch] private readonly Dictionary<ThermalVoxelAddress, JoulePerKelvin64> _incidentConductances = [];
    [NumosScratch] private readonly List<ThermalBoundaryEdge> _orderedEdges = [];

    [NumosScratch] private readonly Dictionary<ThermalVoxelAddress, ThermalBoundaryState> _states = [];

    [NumosIgnore] private TransportConfig? _gases;

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig gases = TransportConfig.Get(ref _gases, context.Config);
        Scalar stepScale = ThermalConduction.GetStepScale(context.ElapsedTicks, context.World.TickRate);
        JoulePerKelvin thermalConductance =
            ThermalConduction.ScaleThermalConductance(gases.ThermalConductance, stepScale);
        if (thermalConductance <= 0f)
            return;

        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        int count = simulations.Count;
        for (int index = 0; index < count; index++)
            SolveSimulation(context, simulations[index], gases, thermalConductance);
    }

    private void SolveSimulation(
        AtmosWorldSolverContext context,
        AtmosSimulation simulation,
        TransportConfig gases,
        JoulePerKelvin thermalConductance)
    {
        ChunkBoundaryEvents events = simulation.GetSolverData(ChunkBoundaryEvents.ThermalKey);
        if (!events.TryConsume(context.TickCount))
            return;

        // The workspace is empty on entry, so the reset is necessary only for a run that read events.
        try
        {
            AtmosSolverChunks chunks = context.Chunks(simulation);
            CollectEdges(events, chunks);
            if (_edges.Count == 0)
                return;

            _orderedEdges.AddRange(_edges);
            _orderedEdges.Sort(CompareEdges);
            AccumulateConductances(chunks, gases, thermalConductance);
            if (_activeEdges.Count != 0)
                Conduct(context);
        }
        finally
        {
            ResetWorkspace();
        }
    }

    private void ResetWorkspace()
    {
        _edges.Clear();
        _orderedEdges.Clear();
        _states.Clear();
        _incidentConductances.Clear();
        _activeEdges.Clear();
    }

    private void CollectEdges(ChunkBoundaryEvents events, AtmosSolverChunks chunks)
    {
        // The batch order has no effect here. The events only go into the _edges set, which removes duplicates.
        // SolveSimulation sorts _orderedEdges from that set before a later step reads the edge order.
        for (int batchIndex = 0; batchIndex < events.Count; batchIndex++)
        {
            ChunkBoundaryEvents.Batch batch = events[batchIndex];
            if (!chunks.TryGet(new AtmosChunkHandle(batch.Chunk), out AtmosSolverChunk source))
                continue;

            // A flat grid writes an event for almost each voxel. Thus, the method finds the six face neighbors one time
            // for each batch, not one time for each voxel and direction. The method ignores the face to a missing
            // neighbor.
            var faces = new ChunkFaces(chunks, batch.Chunk, source);
            ReadOnlySpan<ushort> voxels = batch.Voxels.AsSpan(0, batch.Count);
            foreach (ushort voxel in voxels)
                CollectEdges(in faces, voxel);
        }
    }

    private void CollectEdges(scoped in ChunkFaces faces, ushort sourceIndex)
    {
        Int3 dimensions = faces.Source.Dimensions;
        var localPosition = new Int3(
            sourceIndex % dimensions.X,
            sourceIndex / dimensions.X % dimensions.Y,
            sourceIndex / (dimensions.X * dimensions.Y));

        // The last argument is the direction slot of AtmosSolverChunk.NeighborDirections.
        if (localPosition.X == 0)
            TryAddEdge(in faces, localPosition + Int3.NegX, Int3.NegX, faces.NegX, 0);
        if (localPosition.X == dimensions.X - 1)
            TryAddEdge(in faces, localPosition + Int3.PosX, Int3.PosX, faces.PosX, 1);
        if (localPosition.Y == 0)
            TryAddEdge(in faces, localPosition + Int3.NegY, Int3.NegY, faces.NegY, 2);
        if (localPosition.Y == dimensions.Y - 1)
            TryAddEdge(in faces, localPosition + Int3.PosY, Int3.PosY, faces.PosY, 3);
        if (localPosition.Z == 0)
            TryAddEdge(in faces, localPosition + Int3.NegZ, Int3.NegZ, faces.NegZ, 4);
        if (localPosition.Z == dimensions.Z - 1)
            TryAddEdge(in faces, localPosition + Int3.PosZ, Int3.PosZ, faces.PosZ, 5);
    }

    /// <summary>
    ///     Adds the edge between a source voxel and its neighbor across the chunk face, when the two voxels are air
    ///     and the face is not blocked.
    /// </summary>
    /// <remarks>
    ///     A blocked face conducts no heat, as a face against a solid voxel does not. A face with a permeability
    ///     less than 1 conducts the full quantity.
    /// </remarks>
    private void TryAddEdge(
        scoped in ChunkFaces faces, Int3 targetPosition, Int3 direction, ChunkRooms neighbor, int slot)
    {
        ChunkRooms source = faces.Source;
        if (!neighbor.Exists || targetPosition.IsWithin(default, source.Dimensions))
            return;

        Int3 neighborPosition = faces.Position + direction;
        var neighborLocalPosition = (targetPosition + neighbor.Dimensions) % neighbor.Dimensions;
        ushort neighborIndex = neighbor.GetIndex(neighborLocalPosition);
        int neighborRoom = neighbor.Rooms[neighborIndex];
        if (neighborRoom == VoxelClassification.RoomSolid ||
            neighborRoom == VoxelClassification.RoomVoid)
            return;

        ushort sourceIndex = source.GetIndex(targetPosition - direction);
        int sourceRoom = source.Rooms[sourceIndex];
        if (sourceRoom == VoxelClassification.RoomSolid || sourceRoom == VoxelClassification.RoomVoid)
            return;

        if ((source.HasRestrictedFaces || neighbor.HasRestrictedFaces) &&
            VoxelFaceDirections.IsFaceBlocked(
                source.BlockedFaces[sourceIndex], neighbor.BlockedFaces[neighborIndex], slot))
            return;

        var sourceAddress = new ThermalVoxelAddress(faces.Position, sourceIndex);
        var neighborAddress = new ThermalVoxelAddress(neighborPosition, neighborIndex);
        _edges.Add(
            CompareVoxels(sourceAddress, neighborAddress) <= 0
                ? new ThermalBoundaryEdge(sourceAddress, neighborAddress)
                : new ThermalBoundaryEdge(neighborAddress, sourceAddress));
    }

    private void AccumulateConductances(
        AtmosSolverChunks chunks, TransportConfig gases, JoulePerKelvin thermalConductance)
    {
        // SolveSimulation sorts the edges by their first voxel, so the reads of one chunk are usable for a run of
        // edges.
        var firstReads = new ChunkReads();
        var secondReads = new ChunkReads();
        foreach (var edge in _orderedEdges)
        {
            if (!TryGetState(chunks, gases, edge.First, ref firstReads, out var firstState) ||
                !TryGetState(chunks, gases, edge.Second, ref secondReads, out var secondState))
                continue;

            JoulePerKelvin conductance = TransportPhysics.LimitThermalConductance(
                firstState.HeatCapacity,
                secondState.HeatCapacity,
                thermalConductance);

            AddConductance(_incidentConductances, edge.First, conductance);
            AddConductance(_incidentConductances, edge.Second, conductance);
            _activeEdges.Add(new ThermalBoundaryConductance(edge, conductance));
        }
    }

    private void Conduct(AtmosWorldSolverContext context)
    {
        AtmosTransferBatch transfers = context.BeginTransfers();
        foreach ((var edge, JoulePerKelvin conductance) in _activeEdges)
        {
            var firstState = _states[edge.First];
            var secondState = _states[edge.Second];
            Scalar64 scale = TransportPhysics.ConductionStepScale(
                firstState.HeatCapacity,
                _incidentConductances[edge.First],
                secondState.HeatCapacity,
                _incidentConductances[edge.Second]);

            Joule64 heatTransfer = TransportPhysics.ConductedHeat(
                scale, conductance, firstState.Temperature, secondState.Temperature);

            transfers.Conduct(firstState.Cell, secondState.Cell, heatTransfer);
        }

        transfers.Apply();
    }

    private bool TryGetState(
        AtmosSolverChunks chunks, TransportConfig gases, ThermalVoxelAddress address, scoped ref ChunkReads reads,
        out ThermalBoundaryState state)
    {
        if (_states.TryGetValue(address, out state))
            return true;

        if (!reads.TryOpen(chunks, address.ChunkPosition))
            return false;

        // This is the same test that ApplyHeat uses to discard heat, so no edge sends heat to a voxel that cannot
        // hold it.
        ushort voxelIndex = address.LocalVoxelIndex;
        JoulePerKelvin heatCapacity = reads.HeatCapacity[voxelIndex];
        if (!FloatMath.IsFinitePositive(heatCapacity) || reads.IsVacuum[voxelIndex])
            return false;

        Kelvin storedTemperature = reads.Temperature[voxelIndex];
        state = new ThermalBoundaryState(
            new AtmosTransferCell(reads.Chunk, voxelIndex), gases.GetValidatedTemp(storedTemperature), heatCapacity);
        _states.Add(address, state);
        return true;
    }

    private static int CompareVoxels(ThermalVoxelAddress left, ThermalVoxelAddress right)
    {
        int comparison = Int3.CompareXYZ(left.ChunkPosition, right.ChunkPosition);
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

    /// <summary>
    ///     Holds the spans that <see cref="TryGetState" /> reads from the chunk it opened last, so a run of voxels in
    ///     one chunk examines the view one time.
    /// </summary>
    private ref struct ChunkReads
    {
        private Int3 _position;
        private bool _exists;
        private bool _opened;

        internal AtmosSolverChunk Chunk { get; private set; }

        internal ReadOnlySpan<JoulePerKelvin> HeatCapacity { get; private set; }

        internal ReadOnlySpan<bool> IsVacuum { get; private set; }

        internal ReadOnlySpan<Kelvin> Temperature { get; private set; }

        /// <summary>
        ///     Opens the chunk at a position, unless that chunk is open.
        /// </summary>
        /// <returns><see langword="false" /> if the position has no registered chunk.</returns>
        internal bool TryOpen(AtmosSolverChunks chunks, Int3 position)
        {
            if (_opened && _position == position)
                return _exists;

            _opened = true;
            _position = position;
            _exists = chunks.TryGet(new AtmosChunkHandle(position), out AtmosSolverChunk chunk);
            if (!_exists)
                return false;

            Chunk = chunk;
            HeatCapacity = chunk.HeatCapacity;
            IsVacuum = chunk.IsVacuum;
            Temperature = chunk.Temperature;
            return true;
        }
    }

    /// <summary>
    ///     Holds the room map, face masks and dimensions of one chunk, or of no chunk when <see cref="Exists" /> is
    ///     <see langword="false" />.
    /// </summary>
    private readonly ref struct ChunkRooms
    {
        internal ChunkRooms(AtmosSolverChunk chunk)
        {
            Exists = true;
            Dimensions = chunk.Dimensions;
            Rooms = chunk.Classification;
            HasRestrictedFaces = chunk.HasRestrictedFaces;
            BlockedFaces = chunk.BlockedFaces;
        }

        internal bool Exists { get; }

        internal Int3 Dimensions { get; }

        internal ReadOnlySpan<int> Rooms { get; }

        internal bool HasRestrictedFaces { get; }

        internal ReadOnlySpan<VoxelFaces> BlockedFaces { get; }

        /// <exception cref="IndexOutOfRangeException"><paramref name="position" /> is not in the chunk.</exception>
        internal ushort GetIndex(Int3 position)
        {
            if (!position.IsWithin(Dimensions))
                throw new IndexOutOfRangeException();

            return (ushort)(position.X + position.Y * Dimensions.X + position.Z * Dimensions.X * Dimensions.Y);
        }
    }

    /// <summary>
    ///     Holds the room maps of one source chunk and of its six face neighbors. The struct finds them one time for
    ///     each batch.
    /// </summary>
    private readonly ref struct ChunkFaces
    {
        internal ChunkFaces(AtmosSolverChunks chunks, Int3 position, AtmosSolverChunk source)
        {
            Position = position;
            Source = new ChunkRooms(source);
            NegX = Find(chunks, position + Int3.NegX);
            PosX = Find(chunks, position + Int3.PosX);
            NegY = Find(chunks, position + Int3.NegY);
            PosY = Find(chunks, position + Int3.PosY);
            NegZ = Find(chunks, position + Int3.NegZ);
            PosZ = Find(chunks, position + Int3.PosZ);
        }

        internal Int3 Position { get; }

        internal ChunkRooms Source { get; }

        internal ChunkRooms NegX { get; }

        internal ChunkRooms PosX { get; }

        internal ChunkRooms NegY { get; }

        internal ChunkRooms PosY { get; }

        internal ChunkRooms NegZ { get; }

        internal ChunkRooms PosZ { get; }

        private static ChunkRooms Find(AtmosSolverChunks chunks, Int3 position)
        {
            return chunks.TryGet(new AtmosChunkHandle(position), out AtmosSolverChunk chunk)
                ? new ChunkRooms(chunk)
                : default;
        }
    }

    private readonly record struct ThermalVoxelAddress(Int3 ChunkPosition, ushort LocalVoxelIndex);

    private readonly record struct ThermalBoundaryEdge(ThermalVoxelAddress First, ThermalVoxelAddress Second);

    private readonly record struct ThermalBoundaryConductance(
        ThermalBoundaryEdge Edge,
        JoulePerKelvin Conductance);

    private readonly record struct ThermalBoundaryState(
        AtmosTransferCell Cell,
        Kelvin Temperature,
        JoulePerKelvin HeatCapacity);
}
