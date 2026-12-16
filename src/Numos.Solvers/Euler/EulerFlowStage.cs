using Numos.API;
using Numos.CoreSim.State;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Runs the <c>euler-flow</c> stage on each simulation of the world, in the order of
///     <see cref="AtmosWorldSolverContext.Simulations" />.
/// </summary>
[AtmosSolver(
    NumosStages.EulerFlow,
    RunsPerSecond = NumosStages.EulerFlowRunsPerSecond,
    Configurations = [EulerFlowConfig.ConfigurationKey, GasTransportConfig.ConfigurationKey],
    Description = "Compressible Euler gas transport inside and between chunks, with CFL substeps.")]
internal sealed partial class EulerFlowStage : IAtmosWorldSolver
{
    // The dictionary stays across restores and configuration changes. A restore clears the caches of each solver and a
    // configuration change clears its static passes, but the pools stay.
    [NumosIgnore]
    private readonly Dictionary<AtmosSimulation, EulerFlowSolver> _solvers = new();

    // The solver at each position of the last run's simulation list. A run with the same list does not use the
    // dictionary.
    [NumosIgnore]
    private (AtmosSimulation? Simulation, EulerFlowSolver? Solver)[] _byPosition = [];
    [NumosIgnore]
    private TransportConfig? _config;
    [NumosIgnore]
    private int[] _heatedIndices = [];

    // The sleep revision when the stage last examined the sleeping chunks for heat. A restore increases the revision,
    // so the stage examines them again after a restore.
    [NumosIgnore]
    private long _sleepRevisionChecked;

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig? previous = _config;
        TransportConfig config = TransportConfig.Get(ref _config, context.Config);
        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        if (!ReferenceEquals(previous, config))
        {
            // A stored static pass holds a signal speed from the molar masses and the voxel volume of the old
            // configuration, so the stage discards them all. The cost is one more scan of each awake chunk.
            foreach (EulerFlowSolver solver in _solvers.Values)
                solver.ForgetStaticPasses();
        }

        int simulationCount = simulations.Count;
        if (_solvers.Count > simulationCount)
            DropRemovedSimulations(simulations);

        if (_byPosition.Length != simulationCount)
            _byPosition = new (AtmosSimulation?, EulerFlowSolver?)[simulationCount];

        long sleepRevision = context.SleepRevision;
        if (sleepRevision != _sleepRevisionChecked)
        {
            WakeHeatedChunks(context, simulations, config.EulerFlow.WakePressureDelta);
            _sleepRevisionChecked = sleepRevision;
        }

        for (int index = 0; index < simulationCount; index++)
        {
            AtmosSimulation simulation = simulations[index];
            (AtmosSimulation? cachedSimulation, EulerFlowSolver? solver) = _byPosition[index];
            if (!ReferenceEquals(cachedSimulation, simulation))
            {
                solver = GetSolver(simulation);
                _byPosition[index] = (simulation, solver);
            }

            EulerFlowCounters counters = context.Get<EulerFlowCounters>(simulation);
            counters.Validate();
            solver!.Solve(context, simulation, config, counters);
            solver.PublishDiagnostics(simulation);
        }
    }

    public void OnRestored()
    {
        foreach (EulerFlowSolver solver in _solvers.Values)
            solver.ClearTransientState();
    }

    /// <summary>
    ///     Runs <see cref="HeatWake.WakeHeatedChunks{TTest}" /> on each simulation, before the first simulation binds
    ///     its chunks.
    /// </summary>
    private void WakeHeatedChunks(
        AtmosWorldSolverContext context, IReadOnlyList<AtmosSimulation> simulations, Pascal wakeDelta)
    {
        for (int index = 0; index < simulations.Count; index++)
            HeatWake.WakeHeatedChunks(context.Chunks(simulations[index]), new EulerHeatWakeTest(wakeDelta), ref _heatedIndices);
    }

    private EulerFlowSolver GetSolver(AtmosSimulation simulation)
    {
        if (!_solvers.TryGetValue(simulation, out EulerFlowSolver? solver))
        {
            solver = new EulerFlowSolver(simulation.ChunkDimensions);
            _solvers.Add(simulation, solver);
        }

        return solver;
    }

    private void DropRemovedSimulations(IReadOnlyList<AtmosSimulation> simulations)
    {
        Array.Clear(_byPosition);
        var current = new HashSet<AtmosSimulation>(simulations);
        foreach (AtmosSimulation simulation in _solvers.Keys.ToArray())
        {
            if (!current.Contains(simulation))
                _solvers.Remove(simulation);
        }
    }
}