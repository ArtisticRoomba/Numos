using Numos.API;
using Numos.Maths;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Runs a set of legacy-layout gas stages of a world built from <see cref="ScalingWorkloadOptions" />, with every
///     other stage disabled.
/// </summary>
/// <remarks>
///     <para>
///         The stages run in the solver catalog, so a benchmark can reach them only through a world tick. The world
///         runs at 20 Hz, where every gas stage runs on every tick over a 50 ms step. The chunks hold the same gas and
///         temperatures as <see cref="WorldThermalWorkload" /> gives them. A tick adds a few microseconds of pipeline
///         overhead.
///     </para>
///     <para>
///         <c>boundary-flow</c> reads only the events that <c>advection</c> wrote in the same tick, so a fixture that
///         measures it also runs its producer. Subtract a <see cref="FlowStages" /> case with the same options to
///         isolate it.
///     </para>
/// </remarks>
internal sealed class WorldLegacyWorkload : IDisposable
{
    /// <summary>
    ///     <c>advection</c>, the stage that moves gas inside chunks.
    /// </summary>
    internal static readonly string[] FlowStages = [NumosStages.Advection];

    /// <summary>
    ///     <see cref="FlowStages" /> followed by <c>boundary-flow</c>.
    /// </summary>
    internal static readonly string[] BoundaryStages =
        [NumosStages.Advection, NumosStages.BoundaryFlow];

    /// <summary>
    ///     Every Cartesian gas stage of the legacy layout: <see cref="BoundaryStages" /> and <c>vacuum-cleanup</c>.
    /// </summary>
    internal static readonly string[] GasStages =
    [
        NumosStages.Advection, NumosStages.VacuumCleanup, NumosStages.BoundaryFlow
    ];

    private const int TickRate = 20;

    private readonly AtmosWorldCheckpoint _initial;

    /// <param name="options">The chunk and gas layout.</param>
    /// <param name="stages">The stages that stay enabled, in their default layout order.</param>
    internal WorldLegacyWorkload(ScalingWorkloadOptions options, string[] stages)
    {
        World = new AtmosWorld(WorldThermalWorkload.CreateConfig(options), NumosLayouts.Legacy, TickRate);
        foreach (var step in World.Solvers.Steps)
            World.Solvers.SetEnabled(step.Name, stages.Contains(step.Name));

        Simulation = World.CreateSimulation(options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);
        Int3[] positions = WorldThermalWorkload.CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology);
        for (int index = 0; index < positions.Length; index++)
        {
            WorldThermalWorkload.CreateChunk(
                Simulation, options, positions[index], index, index < options.AwakeChunkCount);
        }

        _initial = World.CaptureCheckpoint();
    }

    internal AtmosWorld World { get; }

    internal AtmosSimulation Simulation { get; }

    public void Dispose()
    {
        World.Dispose();
    }

    /// <summary>
    ///     Makes one run of the enabled stages.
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
