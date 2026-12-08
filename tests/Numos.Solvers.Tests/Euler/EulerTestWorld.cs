using Numos.API;
using Numos.API.Dangerous;
using Numos.Collections;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     A world with every built-in stage disabled, for tests that drive the <c>euler-flow</c> internals by hand.
/// </summary>
/// <remarks>
///     The internals take <see cref="TransportChunk" /> instances, whose solver views exist only inside a tick. A test
///     sets the chunks up from host code through <see cref="Host" /> and <see cref="HostField" />, then runs the
///     internals and reads their results in one <see cref="Run" /> callback.
/// </remarks>
internal sealed class EulerTestWorld : IDisposable
{
    private readonly EulerStageContext _context = new();
    private Action<EulerStageContext>? _body;
    private TransportConfig? _config;

    internal EulerTestWorld(AtmosConfig config, Int3 dimensions)
    {
        World = new AtmosWorld(config);
        foreach (var step in World.Solvers.Steps)
            World.Solvers.SetEnabled(step.Name, false);

        Simulation = World.CreateSimulation(dimensions.X, dimensions.Y, dimensions.Z);
        World.Solvers.Register(
            "tests/euler-test-world",
            context =>
            {
                _context.Bind(
                    context, Simulation, TransportConfig.Get(ref _config, context.Config), new EulerFlowCounters());
                _body?.Invoke(_context);
            });
    }

    internal AtmosWorld World { get; }

    internal AtmosSimulation Simulation { get; }

    public void Dispose()
    {
        World.Dispose();
    }

    /// <summary>
    ///     Registers an awake chunk with every voxel in <paramref name="room" />.
    /// </summary>
    internal AtmosChunkHandle AddChunk(Int3 position, int room = 1)
    {
        var chunk = Simulation.CreateAndRegisterChunk(position);
        Simulation.SetChunkClassification(chunk, new VoxelClassification(room));
        Simulation.WakeChunk(chunk);
        return chunk;
    }

    /// <summary>
    ///     Opens a chunk for setup through recorded host writes.
    /// </summary>
    internal HostChunk Host(AtmosChunkHandle chunk)
    {
        return new HostChunk(Simulation, chunk);
    }

    /// <summary>
    ///     Creates empty channels for gases, in list order, through a writer in one tick. A gas can be missing from the
    ///     registry, because a restored checkpoint can carry such a channel.
    /// </summary>
    internal void AddChannels(AtmosChunkHandle chunk, params int[] gasIds)
    {
        Run(context => Chunk(context, chunk.Position).Solver.BeginWrite(gasIds).Complete());
    }

    /// <summary>
    ///     Gets a chunk's storage for a field from host code, creating it on first use.
    /// </summary>
    internal FlatArray<float> HostField(AtmosChunkHandle chunk, ChunkField<float> field)
    {
        return Simulation.Dangerous().GetChunkField(chunk, field);
    }

    /// <summary>
    ///     Ticks the world once and runs <paramref name="body" /> as its only stage, with the stage context bound to
    ///     the simulation.
    /// </summary>
    internal void Run(Action<EulerStageContext> body)
    {
        _body = body;
        try
        {
            World.Tick();
        }
        finally
        {
            _body = null;
        }
    }

    /// <summary>
    ///     Gets the bound chunk at a grid position. Call it inside <see cref="Run" />.
    /// </summary>
    internal static TransportChunk Chunk(EulerStageContext context, Int3 position)
    {
        return context.TryGetChunk(position, out TransportChunk chunk)
            ? chunk
            : throw new ArgumentException($"No chunk is registered at {position}.", nameof(position));
    }
}

/// <summary>
///     Sets up one chunk from host code: a room map that <see cref="RebuildActiveAirIndices" /> writes through
///     <see cref="AtmosSimulation.SetVoxelClassification(AtmosChunkHandle, ushort, VoxelClassification)" />, and gas
///     added through <see cref="AtmosSimulation.AddGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" />.
/// </summary>
internal sealed class HostChunk
{
    private readonly AtmosSimulation _simulation;
    private readonly AtmosChunkHandle _handle;
    private readonly int[] _written;

    internal HostChunk(AtmosSimulation simulation, AtmosChunkHandle handle)
    {
        _simulation = simulation;
        _handle = handle;
        var snapshot = simulation.GetChunkSnapshot(handle);
        Dimensions = snapshot.Dimensions;
        VoxelRoomMap = snapshot.VoxelRoomMap.ToArray();
        _written = snapshot.VoxelRoomMap.ToArray();
    }

    internal Int3 Dimensions { get; }

    internal int VoxelCount => VoxelRoomMap.Length;

    /// <summary>
    ///     Gets the room map to edit. <see cref="RebuildActiveAirIndices" /> writes the changed voxels.
    /// </summary>
    internal int[] VoxelRoomMap { get; }

    /// <summary>
    ///     Gets the voxels that are neither solid nor void in <see cref="VoxelRoomMap" />, ascending.
    /// </summary>
    internal ushort[] ActiveAirIndices
    {
        get
        {
            var activeAir = new List<ushort>();
            for (int voxel = 0; voxel < VoxelRoomMap.Length; voxel++)
            {
                int room = VoxelRoomMap[voxel];
                if (room != VoxelClassification.RoomSolid && room != VoxelClassification.RoomVoid)
                    activeAir.Add((ushort)voxel);
            }

            return activeAir.ToArray();
        }
    }

    internal void RebuildActiveAirIndices()
    {
        for (ushort voxel = 0; voxel < VoxelRoomMap.Length; voxel++)
        {
            if (VoxelRoomMap[voxel] == _written[voxel])
                continue;

            _simulation.SetVoxelClassification(_handle, voxel, new VoxelClassification(VoxelRoomMap[voxel]));
            _written[voxel] = VoxelRoomMap[voxel];
        }
    }

    internal void InjectGas(ushort voxel, int gasId, float moles, float temperature)
    {
        _simulation.AddGasToVoxel(_handle, voxel, gasId, moles, temperature);
    }
}
