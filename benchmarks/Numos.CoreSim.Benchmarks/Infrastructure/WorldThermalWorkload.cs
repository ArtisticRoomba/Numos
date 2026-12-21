using Numos.API;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Runs the thermal stages of a world built from <see cref="ScalingWorkloadOptions" />, with every other stage
///     disabled.
/// </summary>
/// <remarks>
///     <para>
///         The thermal stages run in the solver catalog, so a benchmark can reach them only through a world tick. The
///         world runs at 20 Hz, where the thermal interval is 2 ticks. <see cref="Run" /> ticks twice, so it makes
///         exactly one thermal run at a step scale of 1, as the default schedule gives it. The empty tick costs a few
///         microseconds of pipeline overhead.
///     </para>
///     <para>
///         The chunks hold the same gas and temperatures as <see cref="SimulationWorkload" /> gives them. When the
///         constructor gets a <c>mixtureCount</c> more than zero, standalone mixtures hold the condensing gases, 256 to
///         a page.
///     </para>
/// </remarks>
internal sealed class WorldThermalWorkload : IDisposable
{
    private const int TickRate = 20;

    private readonly AtmosWorldCheckpoint _initial;
    private readonly List<GasMixture> _mixtures = [];

    /// <param name="options">The chunk and gas layout.</param>
    /// <param name="withThermalBoundary">Whether <c>thermal-boundary</c> runs after <c>thermodynamics</c>.</param>
    /// <param name="mixtureCount">The number of standalone mixtures to create, 256 to a page.</param>
    internal WorldThermalWorkload(ScalingWorkloadOptions options, bool withThermalBoundary = false, int mixtureCount = 0)
    {
        World = new AtmosWorld(WorkloadSeed.CreateConfig(options), NumosLayouts.Get(options.TransportModel), TickRate);
        foreach (var step in World.Solvers.Steps)
        {
            bool enabled = step.Name == NumosStages.Thermodynamics ||
                           withThermalBoundary && step.Name == NumosStages.ThermalBoundary;

            World.Solvers.SetEnabled(step.Name, enabled);
        }

        var simulation = World.CreateSimulation(options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);
        WorkloadSeed.Populate(simulation, options);

        for (int index = 0; index < mixtureCount; index++)
            _mixtures.Add(CreateMixture(options, index));

        _initial = World.CaptureCheckpoint();
    }

    internal AtmosWorld World { get; }

    public void Dispose()
    {
        foreach (var mixture in _mixtures)
            mixture.Dispose();

        World.Dispose();
    }

    /// <summary>
    ///     Makes one run of the enabled thermal stages.
    /// </summary>
    internal void Run()
    {
        World.Tick();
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
    ///     Creates a voxel-sized mixture that holds every condensing gas. One mixture in four is supersaturated.
    /// </summary>
    private GasMixture CreateMixture(ScalingWorkloadOptions options, int index)
    {
        var mixture = World.CreateGasMixture(World.Config.VoxelVolume, 300f);
        for (int gas = 0; gas < options.CondensingGasCount; gas++)
            mixture.AddGas(gas, index % 4 == 0 ? 80f : 0.02f, 300f);

        return mixture;
    }
}