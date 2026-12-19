using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Numos.Maths;

namespace Numos.API;

/// <summary>
///     Identifies how a solver-facing neighboring cell was discovered.
/// </summary>
public enum AtmosNeighborKind : byte
{
    /// <summary>
    ///     The cells are ordinary Cartesian neighbors.
    /// </summary>
    Cartesian,

    /// <summary>
    ///     The cells are joined by an explicit portal, dock, or arbitrary link.
    /// </summary>
    Explicit
}

/// <summary>
///     Describes one neighboring cell.
/// </summary>
/// <param name="Cell">The neighboring cell.</param>
/// <param name="Kind">How the adjacency was discovered.</param>
/// <param name="Flags">The explicit-link capabilities, or <see cref="ExplicitLinkFlags.None" /> for Cartesian adjacency.</param>
public readonly record struct AtmosNeighbor(
    AtmosCellRef Cell,
    AtmosNeighborKind Kind,
    ExplicitLinkFlags Flags);

/// <summary>
///     Describes one canonically owned solver edge.
/// </summary>
/// <param name="First">The canonical first endpoint.</param>
/// <param name="Second">The canonical second endpoint.</param>
/// <param name="Kind">How the adjacency was discovered.</param>
/// <param name="Flags">The explicit-link capabilities, or <see cref="ExplicitLinkFlags.None" /> for Cartesian adjacency.</param>
/// <param name="AreaFraction">
///     The <see cref="ExplicitLinkDefinition.AreaFraction" /> of the link, in [0, 1]. It is <see langword="null" /> for
///     a link that uses the configured default and for Cartesian adjacency.
/// </param>
public readonly record struct AtmosNeighborEdge(
    AtmosCellRef First,
    AtmosCellRef Second,
    AtmosNeighborKind Kind,
    ExplicitLinkFlags Flags,
    float? AreaFraction = null);

/// <summary>
///     Provides a solver-specific, immutable view of Cartesian and compiled explicit topology.
/// </summary>
/// <remarks>
///     Use this view only during the solver callback. It omits edges that touch suspended grids.
///     Solid and void voxels retain their neighbors.
///     An explicit link identifies a standalone mixture by <see cref="GasMixture.CellRef" />. It has no chunk,
///     so <see cref="AtmosWorldSolverContext.TryGetChunk" /> returns <see langword="false" /> for it.
/// </remarks>
public sealed class AtmosWorldNeighborTopology
{
    private readonly Dictionary<CompiledChunkKey, CompiledChunkAdjacency> _explicitByChunk;
    private readonly ExplicitLinkDefinition[] _explicitEdges;
    private readonly bool _includeCartesian;
    private readonly AtmosWorld? _world;

    private AtmosWorldNeighborTopology(
        AtmosWorld? world,
        bool includeCartesian,
        Dictionary<CompiledChunkKey, CompiledChunkAdjacency> explicitByChunk,
        ExplicitLinkDefinition[] explicitEdges)
    {
        _world = world;
        _includeCartesian = includeCartesian;
        _explicitByChunk = explicitByChunk;
        _explicitEdges = explicitEdges;
    }

    // All topologies without explicit links share this table. Nothing writes to the table after the constructor.
    private static readonly Dictionary<CompiledChunkKey, CompiledChunkAdjacency> NoChunks = [];

    internal static AtmosWorldNeighborTopology Empty { get; } =
        new(null, false, NoChunks, []);

    internal static AtmosWorldNeighborTopology EmptyFor(AtmosWorld world)
    {
        return new AtmosWorldNeighborTopology(world, false, NoChunks, []);
    }

    /// <summary>
    ///     Gets a chunk-local view that can be reused while iterating its cells.
    /// </summary>
    /// <param name="simulation">The simulation that owns the chunk.</param>
    /// <param name="chunk">The chunk to inspect.</param>
    /// <returns>An allocation-free chunk-local neighborhood view.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="simulation" /> is suspended or belongs to another world, or no chunk is registered at
    ///     <paramref name="chunk" />.
    /// </exception>
    public AtmosChunkNeighborView GetChunk(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        var world = GetWorld();
        if (!ReferenceEquals(simulation.World, world) ||
            !world.TryResolveCell(new AtmosCellRef(simulation.Id, chunk, 0), out _))
        {
            throw new ArgumentException("The chunk is not registered in this world.", nameof(chunk));
        }

        if (simulation.IsSuspended)
            throw new ArgumentException("The simulation is suspended.", nameof(simulation));

        _explicitByChunk.TryGetValue(new CompiledChunkKey(simulation.Id, chunk), out var explicitAdjacency);
        byte adjacentChunkMask = 0;
        for (int direction = 0; direction < 6; direction++)
        {
            if (direction >= 4 && simulation.ChunkDimensions.Z <= 1)
                break;

            var adjacentPosition = chunk.Position + GetDirection(direction);
            if (world.TryResolveCell(
                    new AtmosCellRef(simulation.Id, new AtmosChunkHandle(adjacentPosition), 0),
                    out _))
            {
                adjacentChunkMask |= checked((byte)(1 << direction));
            }
        }

        return new AtmosChunkNeighborView(
            simulation.Id,
            chunk,
            simulation.ChunkDimensions,
            _includeCartesian,
            explicitAdjacency,
            adjacentChunkMask);
    }

    /// <summary>
    ///     Returns the number of structural neighbors for one cell.
    /// </summary>
    /// <param name="cell">A live cell in the callback's world.</param>
    /// <returns>The number of selected Cartesian and explicit neighbors.</returns>
    /// <remarks>Solid and void classifications do not remove structural adjacency.</remarks>
    /// <exception cref="ArgumentException">
    ///     The cell refers to a standalone mixture, a suspended grid, or an unregistered grid or chunk.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The cell's local voxel index is outside its chunk.</exception>
    public int GetNeighborCount(AtmosCellRef cell)
    {
        var world = GetWorld();
        if (!world.TryGetSimulation(cell.Simulation, out var simulation))
            throw new ArgumentException("The cell does not identify a live simulation in this world.", nameof(cell));

        return GetChunk(simulation, cell.Chunk).GetNeighborCount(cell.LocalVoxelIndex);
    }

    /// <summary>
    ///     Enumerates the structural neighbors of one cell in Cartesian-direction then explicit-edge order.
    /// </summary>
    /// <param name="cell">A live cell in the callback's world.</param>
    /// <returns>An allocation-free incident-neighbor enumerable.</returns>
    /// <remarks>
    ///     Each call builds a chunk view first. When visiting many cells in one chunk, get the view once with
    ///     <see cref="GetChunk" /> and use <see cref="AtmosChunkNeighborView.GetNeighbors" />.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The cell refers to a standalone mixture, a suspended grid, or an unregistered grid or chunk.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">The cell's local voxel index is outside its chunk.</exception>
    public AtmosNeighborEnumerable GetNeighbors(AtmosCellRef cell)
    {
        var world = GetWorld();
        if (!world.TryGetSimulation(cell.Simulation, out var simulation))
            throw new ArgumentException("The cell does not identify a live simulation in this world.", nameof(cell));

        return GetChunk(simulation, cell.Chunk).GetNeighbors(cell.LocalVoxelIndex);
    }

    /// <summary>
    ///     Enumerates every applicable physical edge once in stable cell-address order.
    /// </summary>
    /// <returns>Canonical Cartesian edges followed by selected explicit edges.</returns>
    /// <remarks>
    ///     <para>
    ///         Use this for a conservative transfer, where you must add the quantity that you remove from one endpoint
    ///         to the other endpoint only one time, from the side where you start. Each enumeration finds the current
    ///         chunk membership again.
    ///     </para>
    ///     <para>
    ///         A <c>foreach</c> on a selection with <c>includeCartesian: false</c> reads only the explicit edges and
    ///         allocates nothing. With Cartesian neighbors, it reads each participating chunk and allocates. For a
    ///         performance-sensitive solver, get an <see cref="AtmosChunkNeighborView" /> for each chunk with
    ///         <see cref="GetChunk" />, and call <see cref="AtmosChunkNeighborView.GetNeighbors" /> for each voxel.
    ///     </para>
    ///     <para>
    ///         LINQ and other <see cref="IEnumerable{T}" /> consumers box the enumerator, so they allocate.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is not part of a world.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public AtmosOwnedEdgeEnumerable GetOwnedEdges()
    {
        GetWorld();
        return new AtmosOwnedEdgeEnumerable(this);
    }

    internal bool HasNoOwnedEdges => !_includeCartesian && _explicitEdges.Length == 0;

    internal bool IncludesCartesian => _includeCartesian;

    internal ExplicitLinkDefinition[] ExplicitEdges => _explicitEdges;

    internal AtmosOwnedEdgeEnumerable.CartesianWalk CreateCartesianWalk()
    {
        return new AtmosOwnedEdgeEnumerable.CartesianWalk(this, GetWorld().ParticipatingSimulations);
    }

    /// <summary>
    ///     Builds the compiled topology of one stage.
    /// </summary>
    /// <param name="world">The world the topology belongs to. The result keeps it for later lookups.</param>
    /// <param name="selection">The stage's neighbor selection.</param>
    /// <param name="links">The explicit links to filter with <paramref name="selection" />.</param>
    /// <param name="chunkDimensions">
    ///     The chunk dimensions of every simulation a link can name. A simulation missing from it has no adjacency
    ///     table, like a standalone mixture. A restore passes the dimensions of the simulations it is about to install.
    /// </param>
    internal static AtmosWorldNeighborTopology Compile(
        AtmosWorld world,
        AtmosNeighborSelection selection,
        IReadOnlyList<ExplicitLinkDefinition> links,
        IReadOnlyDictionary<AtmosSimulationId, Int3> chunkDimensions)
    {
        if (links.Count == 0)
            return new AtmosWorldNeighborTopology(world, selection.IncludeCartesian, NoChunks, []);

        var selected = new List<ExplicitLinkDefinition>(links.Count);
        foreach (var link in links)
        {
            if (selection.ExplicitLinks(new AtmosExplicitLinkInfo(link.First, link.Second, link.Flags)))
                selected.Add(link);
        }

        return CompileSelected(world, selection.IncludeCartesian, selected.ToArray(), chunkDimensions);
    }

    internal AtmosWorldNeighborTopology FilterToParticipants(AtmosWorld world)
    {
        ExplicitLinkDefinition[] selected = Array.FindAll(
            _explicitEdges, link => world.Participates(link.First) && world.Participates(link.Second));
        if (selected.Length == _explicitEdges.Length)
            return this;
        if (selected.Length == 0)
            return new AtmosWorldNeighborTopology(world, _includeCartesian, NoChunks, selected);

        return CompileSelected(world, _includeCartesian, selected, world.GetChunkDimensionsCore());
    }

    private static AtmosWorldNeighborTopology CompileSelected(
        AtmosWorld world,
        bool includeCartesian,
        ExplicitLinkDefinition[] selected,
        IReadOnlyDictionary<AtmosSimulationId, Int3> chunkDimensions)
    {
        if (selected.Length == 0)
            return new AtmosWorldNeighborTopology(world, includeCartesian, NoChunks, selected);

        var entries = new Dictionary<CompiledChunkKey, List<CompiledNeighborEntry>>();
        foreach (var link in selected)
        {
            Add(entries, link.First, link.Second, link.Flags);
            Add(entries, link.Second, link.First, link.Flags);
        }

        var chunks = new Dictionary<CompiledChunkKey, CompiledChunkAdjacency>(entries.Count);
        foreach ((var key, List<CompiledNeighborEntry> neighbors) in entries)
        {
            // A mixture has no simulation and so no chunk adjacency table. The voxel at the other end of the link
            // still lists it.
            if (!chunkDimensions.TryGetValue(key.Simulation, out var dimensions))
                continue;

            int voxelCount = checked(dimensions.X * dimensions.Y * dimensions.Z);

            neighbors.Sort(static (left, right) =>
            {
                int comparison = left.SourceIndex.CompareTo(right.SourceIndex);
                return comparison != 0 ? comparison : left.Neighbor.Cell.CompareTo(right.Neighbor.Cell);
            });

            int[] starts = new int[voxelCount + 1];
            var values = new AtmosNeighbor[neighbors.Count];
            int neighborIndex = 0;
            for (int voxelIndex = 0; voxelIndex < voxelCount; voxelIndex++)
            {
                starts[voxelIndex] = neighborIndex;
                while (neighborIndex < neighbors.Count && neighbors[neighborIndex].SourceIndex == voxelIndex)
                {
                    values[neighborIndex] = neighbors[neighborIndex].Neighbor;
                    neighborIndex++;
                }
            }

            starts[voxelCount] = neighborIndex;
            chunks.Add(key, new CompiledChunkAdjacency(starts, values));
        }

        return new AtmosWorldNeighborTopology(world, includeCartesian, chunks, selected);
    }

    private static void Add(
        Dictionary<CompiledChunkKey, List<CompiledNeighborEntry>> entries,
        AtmosCellRef source,
        AtmosCellRef neighbor,
        ExplicitLinkFlags flags)
    {
        var key = new CompiledChunkKey(source.Simulation, source.Chunk);
        if (!entries.TryGetValue(key, out List<CompiledNeighborEntry>? values))
        {
            values = [];
            entries.Add(key, values);
        }

        values.Add(
            new CompiledNeighborEntry(
                source.LocalVoxelIndex,
                new AtmosNeighbor(neighbor, AtmosNeighborKind.Explicit, flags)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private AtmosWorld GetWorld()
    {
        AtmosWorld? world = _world;
        if (world is null)
            ThrowNoWorld();

        return world;
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNoWorld()
    {
        throw new InvalidOperationException("This solver was not registered with a neighbor selection.");
    }

    private static Int3 GetDirection(int direction)
    {
        return direction switch
        {
            0 => Int3.NegX,
            1 => Int3.PosX,
            2 => Int3.NegY,
            3 => Int3.PosY,
            4 => Int3.NegZ,
            5 => Int3.PosZ,
            _ => throw new ArgumentOutOfRangeException(nameof(direction))
        };
    }
}

/// <summary>
///     Enumerates the owned edges of one <see cref="AtmosWorldNeighborTopology" />.
/// </summary>
/// <remarks>
///     A <c>foreach</c> uses the struct <see cref="Enumerator" /> and does not box it. Each enumeration starts a new
///     traversal of the world.
/// </remarks>
public readonly struct AtmosOwnedEdgeEnumerable : IEnumerable<AtmosNeighborEdge>
{
    private readonly AtmosWorldNeighborTopology? _topology;

    internal AtmosOwnedEdgeEnumerable(AtmosWorldNeighborTopology topology)
    {
        _topology = topology;
    }

    /// <summary>
    ///     Makes an enumerator.
    /// </summary>
    /// <returns>An enumerator at the position before the first edge. A default enumerable gives no edges.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator()
    {
        // A stage with no edges runs each tick, and an enumerator without a topology gives nothing without a call.
        return new Enumerator(_topology is null || _topology.HasNoOwnedEdges ? null : _topology);
    }

    IEnumerator<AtmosNeighborEdge> IEnumerable<AtmosNeighborEdge>.GetEnumerator()
    {
        return GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    /// <summary>
    ///     Enumerates the owned edges: the Cartesian edges first, then the explicit edges.
    /// </summary>
    /// <remarks>
    ///     A selection with Cartesian neighbors keeps its traversal position in an object that the first <see
    ///     cref="MoveNext" /> makes, so the copies of such an enumerator after that call use the same position. Each
    ///     copy of an enumerator for explicit links only has its own position.
    /// </remarks>
    public struct Enumerator : IEnumerator<AtmosNeighborEdge>
    {
        // This field is null for a topology with no owned edges and in a default enumerator. Such an enumerator gives
        // nothing.
        private readonly AtmosWorldNeighborTopology? _topology;
        private CartesianWalk? _cartesian;

        // This field counts the explicit edges that the enumerator returned. When it is positive, Current is the last
        // of them.
        private int _explicitIndex;

        internal Enumerator(AtmosWorldNeighborTopology? topology)
        {
            _topology = topology;
        }

        /// <summary>
        ///     Gets the edge at the enumerator's position.
        /// </summary>
        public readonly AtmosNeighborEdge Current
        {
            get
            {
                if (_explicitIndex == 0)
                    return _cartesian?.Current ?? default;

                ExplicitLinkDefinition edge = _topology!.ExplicitEdges[_explicitIndex - 1];
                return new AtmosNeighborEdge(
                    edge.First,
                    edge.Second,
                    AtmosNeighborKind.Explicit,
                    edge.Flags,
                    edge.AreaFraction);
            }
        }

        readonly object IEnumerator.Current => Current;

        /// <summary>
        ///     Moves to the next edge.
        /// </summary>
        /// <returns><see langword="false" /> after the last edge.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            // An enumerator without a topology stops here without a call, so an empty stage stays fast.
            return _topology is not null && MoveNextCore();
        }

        private bool MoveNextCore()
        {
            if (_explicitIndex == 0 && _topology!.IncludesCartesian)
            {
                _cartesian ??= _topology.CreateCartesianWalk();
                if (_cartesian.MoveNext())
                    return true;
            }

            if (_explicitIndex >= _topology!.ExplicitEdges.Length)
                return false;

            _explicitIndex++;
            return true;
        }

        /// <summary>
        ///     Moves back to before the first edge.
        /// </summary>
        /// <remarks>
        ///     The traversal keeps the simulation list that it started with, and reads the chunk handles of each
        ///     simulation again.
        /// </remarks>
        public void Reset()
        {
            _explicitIndex = 0;
            _cartesian?.Reset();
        }

        /// <summary>
        ///     Releases nothing. The enumerator holds no resources.
        /// </summary>
        public readonly void Dispose()
        {
        }
    }

    /// <summary>
    ///     The position of one enumeration in the Cartesian edges of a topology.
    /// </summary>
    internal sealed class CartesianWalk
    {
        private readonly AtmosWorldNeighborTopology _topology;
        private readonly IReadOnlyList<AtmosSimulation> _simulations;
        private AtmosSimulation? _simulation;
        private AtmosChunkHandle[] _chunks = [];
        private AtmosChunkNeighborView _view;
        private int _simulationIndex;
        private int _chunkIndex;
        private int _voxelCount;
        private int _voxelIndex;
        private int _direction;

        // The traversal sets this field when it stops, so each later step returns immediately.
        private bool _done;

        internal CartesianWalk(AtmosWorldNeighborTopology topology, IReadOnlyList<AtmosSimulation> simulations)
        {
            _topology = topology;
            _simulations = simulations;
            Reset();
        }

        internal AtmosNeighborEdge Current { get; private set; }

        internal void Reset()
        {
            _simulation = null;
            _chunks = [];
            _view = default;
            _simulationIndex = -1;
            _chunkIndex = -1;
            _voxelCount = 0;
            _voxelIndex = 0;
            _direction = 1;
            _done = false;
            Current = default;
        }

        // Visits simulations in simulation-ID order, chunks in grid order, voxels in index order, and the +X, +Y, +Z
        // direction of each voxel, so each Cartesian edge occurs one time, from its lower endpoint.
        internal bool MoveNext()
        {
            if (_done)
                return false;

            while (true)
            {
                if (_voxelIndex < _voxelCount)
                {
                    if (_direction >= 6)
                    {
                        _voxelIndex++;
                        _direction = 1;
                        continue;
                    }

                    int direction = _direction;
                    _direction += 2;
                    var voxelIndex = (ushort)_voxelIndex;
                    if (!_view.TryGetCartesianNeighbor(voxelIndex, direction, out var second))
                        continue;

                    Current = new AtmosNeighborEdge(
                        new AtmosCellRef(_simulation!.Id, _chunks[_chunkIndex], voxelIndex),
                        second,
                        AtmosNeighborKind.Cartesian,
                        ExplicitLinkFlags.None);

                    return true;
                }

                if (_chunkIndex + 1 < _chunks.Length)
                {
                    _chunkIndex++;
                    _view = _topology.GetChunk(_simulation!, _chunks[_chunkIndex]);
                    _voxelIndex = 0;
                    _direction = 1;
                    continue;
                }

                if (_simulationIndex + 1 >= _simulations.Count)
                {
                    _done = true;
                    return false;
                }

                _simulationIndex++;
                _simulation = _simulations[_simulationIndex];
                _chunks = _simulation.GetChunkHandles();
                _chunkIndex = -1;
                Int3 dimensions = _simulation.ChunkDimensions;
                _voxelCount = checked(dimensions.X * dimensions.Y * dimensions.Z);
                _voxelIndex = _voxelCount;
            }
        }
    }
}

/// <summary>
///     Reusable topology view for one chunk.
/// </summary>
/// <remarks>
///     The view records which face-adjacent chunks were registered when it was created. Use it within the current
///     solver callback and get a new one on the next tick.
/// </remarks>
public readonly struct AtmosChunkNeighborView
{
    private readonly CompiledChunkAdjacency? _explicitAdjacency;
    private readonly byte _adjacentChunkMask;
    private readonly bool _includeCartesian;
    private readonly AtmosChunkHandle _chunk;
    private readonly Int3 _dimensions;
    private readonly AtmosSimulationId _simulation;

    internal AtmosChunkNeighborView(
        AtmosSimulationId simulation,
        AtmosChunkHandle chunk,
        Int3 dimensions,
        bool includeCartesian,
        CompiledChunkAdjacency? explicitAdjacency,
        byte adjacentChunkMask)
    {
        _simulation = simulation;
        _chunk = chunk;
        _dimensions = dimensions;
        _includeCartesian = includeCartesian;
        _explicitAdjacency = explicitAdjacency;
        _adjacentChunkMask = adjacentChunkMask;
    }

    /// <summary>
    ///     Gets whether this chunk has selected explicit adjacency.
    /// </summary>
    public bool HasExplicitNeighbors => _explicitAdjacency != null;

    /// <summary>
    ///     Returns the structural neighbor count for one local voxel.
    /// </summary>
    /// <param name="localVoxelIndex">The source voxel's chunk-local index.</param>
    /// <returns>The number of selected Cartesian and explicit neighbors.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is outside the chunk.</exception>
    public int GetNeighborCount(ushort localVoxelIndex)
    {
        ValidateIndex(localVoxelIndex);
        int count = _explicitAdjacency?.GetCount(localVoxelIndex) ?? 0;
        if (!_includeCartesian)
            return count;

        for (int direction = 0; direction < 6; direction++)
        {
            if (TryGetCartesianNeighbor(localVoxelIndex, direction, out _))
                count++;
        }

        return count;
    }

    /// <summary>
    ///     Enumerates structural neighbors in fixed Cartesian-direction then explicit-edge order.
    /// </summary>
    /// <param name="localVoxelIndex">The source voxel's chunk-local index.</param>
    /// <returns>An allocation-free incident-neighbor enumerable.</returns>
    /// <remarks>
    ///     Cartesian neighbors come first in -X, +X, -Y, +Y, -Z, +Z order, skipping faces with no registered chunk
    ///     beyond them and the Z faces of single-layer chunks. Explicit neighbors follow, sorted by cell address.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is outside the chunk.</exception>
    public AtmosNeighborEnumerable GetNeighbors(ushort localVoxelIndex)
    {
        ValidateIndex(localVoxelIndex);
        int explicitStart = _explicitAdjacency?.Starts[localVoxelIndex] ?? 0;
        int explicitEnd = _explicitAdjacency?.Starts[localVoxelIndex + 1] ?? 0;
        return new AtmosNeighborEnumerable(this, localVoxelIndex, explicitStart, explicitEnd);
    }

    internal bool TryGetCartesianNeighbor(
        ushort localVoxelIndex,
        int direction,
        out AtmosCellRef neighbor)
    {
        if (!_includeCartesian)
        {
            neighbor = default;
            return false;
        }

        int plane = _dimensions.X * _dimensions.Y;
        int z = localVoxelIndex / plane;
        int remainder = localVoxelIndex - z * plane;
        int y = remainder / _dimensions.X;
        int x = remainder - y * _dimensions.X;
        var chunkPosition = _chunk.Position;
        bool crossedChunk = false;

        switch (direction)
        {
            case 0:
                x--;
                if (x < 0)
                {
                    x = _dimensions.X - 1;
                    chunkPosition += Int3.NegX;
                    crossedChunk = true;
                }

                break;
            case 1:
                x++;
                if (x == _dimensions.X)
                {
                    x = 0;
                    chunkPosition += Int3.PosX;
                    crossedChunk = true;
                }

                break;
            case 2:
                y--;
                if (y < 0)
                {
                    y = _dimensions.Y - 1;
                    chunkPosition += Int3.NegY;
                    crossedChunk = true;
                }

                break;
            case 3:
                y++;
                if (y == _dimensions.Y)
                {
                    y = 0;
                    chunkPosition += Int3.PosY;
                    crossedChunk = true;
                }

                break;
            case 4:
                if (_dimensions.Z <= 1)
                {
                    neighbor = default;
                    return false;
                }

                z--;
                if (z < 0)
                {
                    z = _dimensions.Z - 1;
                    chunkPosition += Int3.NegZ;
                    crossedChunk = true;
                }

                break;
            case 5:
                if (_dimensions.Z <= 1)
                {
                    neighbor = default;
                    return false;
                }

                z++;
                if (z == _dimensions.Z)
                {
                    z = 0;
                    chunkPosition += Int3.PosZ;
                    crossedChunk = true;
                }

                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(direction));
        }

        if (crossedChunk && (_adjacentChunkMask & 1 << direction) == 0)
        {
            neighbor = default;
            return false;
        }

        ushort targetIndex = checked((ushort)(x + y * _dimensions.X + z * plane));
        neighbor = new AtmosCellRef(_simulation, new AtmosChunkHandle(chunkPosition), targetIndex);
        return true;
    }

    internal AtmosNeighbor GetExplicitNeighbor(int index)
    {
        return _explicitAdjacency!.Neighbors[index];
    }

    private void ValidateIndex(ushort localVoxelIndex)
    {
        int voxelCount = checked(_dimensions.X * _dimensions.Y * _dimensions.Z);
        if (localVoxelIndex >= voxelCount)
            throw new ArgumentOutOfRangeException(nameof(localVoxelIndex));
    }
}

/// <summary>
///     Allocation-free enumerable over one cell's structural neighbors.
/// </summary>
public readonly struct AtmosNeighborEnumerable
{
    private readonly int _explicitEnd;
    private readonly int _explicitStart;
    private readonly ushort _localVoxelIndex;
    private readonly AtmosChunkNeighborView _view;

    internal AtmosNeighborEnumerable(
        AtmosChunkNeighborView view,
        ushort localVoxelIndex,
        int explicitStart,
        int explicitEnd)
    {
        _view = view;
        _localVoxelIndex = localVoxelIndex;
        _explicitStart = explicitStart;
        _explicitEnd = explicitEnd;
    }

    /// <summary>
    ///     Creates an enumerator.
    /// </summary>
    /// <returns>An allocation-free enumerator over this cell's neighbors.</returns>
    public AtmosNeighborEnumerator GetEnumerator()
    {
        return new AtmosNeighborEnumerator(_view, _localVoxelIndex, _explicitStart, _explicitEnd);
    }
}

/// <summary>
///     Allocation-free enumerator over one cell's structural neighbors.
/// </summary>
public struct AtmosNeighborEnumerator
{
    private readonly int _explicitEnd;
    private readonly ushort _localVoxelIndex;
    private readonly AtmosChunkNeighborView _view;
    private int _direction;
    private int _explicitIndex;

    internal AtmosNeighborEnumerator(
        AtmosChunkNeighborView view,
        ushort localVoxelIndex,
        int explicitStart,
        int explicitEnd)
    {
        _view = view;
        _localVoxelIndex = localVoxelIndex;
        _direction = 0;
        _explicitIndex = explicitStart;
        _explicitEnd = explicitEnd;
        Current = default;
    }

    /// <summary>
    ///     Gets the current neighbor.
    /// </summary>
    public AtmosNeighbor Current { get; private set; }

    /// <summary>
    ///     Advances to the next neighbor.
    /// </summary>
    /// <returns><see langword="true" /> when another neighbor is available.</returns>
    public bool MoveNext()
    {
        while (_direction < 6)
        {
            int direction = _direction++;
            if (!_view.TryGetCartesianNeighbor(_localVoxelIndex, direction, out var cell))
                continue;

            Current = new AtmosNeighbor(cell, AtmosNeighborKind.Cartesian, ExplicitLinkFlags.None);
            return true;
        }

        if (_explicitIndex >= _explicitEnd)
            return false;

        Current = _view.GetExplicitNeighbor(_explicitIndex++);
        return true;
    }
}

internal readonly record struct CompiledChunkKey(
    AtmosSimulationId Simulation,
    AtmosChunkHandle Chunk);

internal readonly record struct CompiledNeighborEntry(
    ushort SourceIndex,
    AtmosNeighbor Neighbor);

internal sealed class CompiledChunkAdjacency(
    int[] starts,
    AtmosNeighbor[] neighbors)
{
    internal int[] Starts { get; } = starts;
    internal AtmosNeighbor[] Neighbors { get; } = neighbors;

    internal int GetCount(ushort localVoxelIndex)
    {
        return Starts[localVoxelIndex + 1] - Starts[localVoxelIndex];
    }
}