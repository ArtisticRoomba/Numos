using Numos.API;
using Numos.Maths;
using Numos.Solvers.GasReactions;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Runs the <c>gas-reactions</c> stage of a world built from <see cref="ScalingWorkloadOptions" />, with every
///     other stage disabled.
/// </summary>
/// <remarks>
///     The reaction stage runs in the solver catalog, so a benchmark can reach it only through a world tick. The world
///     runs at 20 Hz, where the reaction interval is one tick, so <see cref="Run" /> makes exactly one reaction run.
///     The chunks hold the same gas and temperatures as <see cref="WorldThermalWorkload" /> gives them, and the
///     configuration adds the reactions of <see cref="SimulationWorkload" />.
/// </remarks>
internal sealed class WorldReactionWorkload : IDisposable
{
    private const int TickRate = 20;

    private readonly AtmosWorldCheckpoint _initial;

    /// <param name="options">The chunk, gas, and reaction layout.</param>
    internal WorldReactionWorkload(ScalingWorkloadOptions options)
    {
        AtmosConfig config = WorldThermalWorkload.CreateConfig(options);
        if (options.ReactionCount > 0)
            config.SolverConfigurations.Add(new GasReactionConfig(SimulationWorkload.CreateReactions(config, options)));

        World = new AtmosWorld(config, NumosLayouts.Get(options.TransportModel), TickRate);
        foreach (var step in World.Solvers.Steps)
            World.Solvers.SetEnabled(step.Name, step.Name == NumosStages.GasReactions);

        var simulation = World.CreateSimulation(options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);
        Int3[] positions = WorldThermalWorkload.CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology);
        for (int index = 0; index < positions.Length; index++)
        {
            WorldThermalWorkload.CreateChunk(
                simulation, options, positions[index], index, index < options.AwakeChunkCount);
        }

        _initial = World.CaptureCheckpoint();
    }

    internal AtmosWorld World { get; }

    public void Dispose()
    {
        World.Dispose();
    }

    /// <summary>
    ///     Makes one run of the reaction stage.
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
}
