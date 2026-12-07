using Numos.API;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Runs the <c>euler-flow</c> stage of a world built from <see cref="ScalingWorkloadOptions" />, with every other
///     stage disabled.
/// </summary>
/// <remarks>
///     The stage runs in the solver catalog, so a benchmark can reach it only through a world tick. The world runs at
///     20 Hz, where the stage runs on every tick over a 50 ms step. The chunks hold the same gas and temperatures as
///     <see cref="WorldThermalWorkload" /> gives them. A tick adds a few microseconds of pipeline overhead.
/// </remarks>
internal sealed class WorldEulerWorkload : IDisposable
{
    private const int TickRate = 20;

    private readonly AtmosChunkHandle[] _chunks;
    private readonly AtmosWorldCheckpoint _initial;

    internal WorldEulerWorkload(ScalingWorkloadOptions options)
    {
        World = new AtmosWorld(WorldThermalWorkload.CreateConfig(options), NumosLayouts.Euler, TickRate);
        foreach (var step in World.Solvers.Steps)
            World.Solvers.SetEnabled(step.Name, step.Name == NumosStages.EulerFlow);

        Simulation = World.CreateSimulation(options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);
        Int3[] positions = WorldThermalWorkload.CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology);
        _chunks = new AtmosChunkHandle[positions.Length];
        for (int index = 0; index < positions.Length; index++)
        {
            WorldThermalWorkload.CreateChunk(
                Simulation, options, positions[index], index, index < options.AwakeChunkCount);

            _chunks[index] = new AtmosChunkHandle(positions[index]);
        }

        _initial = World.CaptureCheckpoint();
    }

    internal AtmosWorld World { get; }

    internal AtmosSimulation Simulation { get; }

    /// <summary>
    ///     What the most recent run of the stage did.
    /// </summary>
    internal AtmosFlowDiagnostics LastFlowDiagnostics => Simulation.GetLastFlowDiagnostics();

    public void Dispose()
    {
        World.Dispose();
    }

    /// <summary>
    ///     Makes one run of the stage.
    /// </summary>
    internal void Run()
    {
        World.Tick();
    }

    /// <summary>
    ///     Puts the world back to the state it had after construction.
    /// </summary>
    internal void Reset()
    {
        World.RestoreCheckpoint(_initial);
    }

    /// <summary>
    ///     Captures the current world so a benchmark can return to a state it prepared itself.
    /// </summary>
    internal AtmosWorldCheckpoint Capture()
    {
        return World.CaptureCheckpoint();
    }

    /// <summary>
    ///     Restores a checkpoint that <see cref="Capture" /> took.
    /// </summary>
    internal void Restore(AtmosWorldCheckpoint checkpoint)
    {
        World.RestoreCheckpoint(checkpoint);
    }

    /// <summary>
    ///     Adds gas to one voxel of a chunk, in the chunk order of the options' topology.
    /// </summary>
    internal void Inject(int chunkIndex, Int3 voxel, int gas, float moles, float temperature)
    {
        AtmosChunkHandle chunk = _chunks[chunkIndex];
        Simulation.AddGasToVoxel(chunk, voxel.X, voxel.Y, voxel.Z, gas, moles, temperature);
    }
}
