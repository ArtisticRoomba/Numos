using Numos.API;
using Numos.CoreSim.State;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Runs the <c>euler-flow</c> stage on every simulation of the world, in the order of
///     <see cref="AtmosWorldSolverContext.Simulations" />.
/// </summary>
/// <remarks>
///     <para>
///         Each simulation gets its own <see cref="EulerFlowSolver" />, which keeps its workspace pool and caches
///         across calls and restores. The checkpointed counters live in the simulation's
///         <see cref="EulerFlowCounters" /> component. The diagnostics of the latest call land in the simulation's
///         solver data, where <see cref="EulerFlowDiagnosticsExtensions.GetLastFlowDiagnostics" /> reads them.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.EulerFlow,
    RunsPerSecond = NumosStages.EulerFlowRunsPerSecond,
    Configurations = [EulerFlowConfig.ConfigurationKey, GasTransportConfig.ConfigurationKey],
    Description = "Compressible Euler gas transport inside and between chunks, with CFL substeps.")]
internal sealed partial class EulerFlowStage : IAtmosWorldSolver
{
    // Kept across restores and configuration changes, which reset the caches inside each solver but keep its pools.
    [NumosIgnore] private readonly Dictionary<AtmosSimulation, EulerFlowSolver> _solvers = new();

    // The solver at each position of the last run's simulation list, so a run over the same list skips the dictionary.
    [NumosIgnore] private (AtmosSimulation? Simulation, EulerFlowSolver? Solver)[] _byPosition = [];
    [NumosIgnore] private TransportConfig? _config;

    // The sleep revision when the stage last checked the sleeping chunks for heat. A restore advances the revision, so
    // the stage checks again after one.
    [NumosIgnore] private long _sleepRevisionChecked;
    [NumosIgnore] private int[] _heatedIndices = [];

    public void Solve(AtmosWorldSolverContext context)
    {
        TransportConfig? previous = _config;
        TransportConfig config = TransportConfig.Get(ref _config, context.Config);
        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        if (!ReferenceEquals(previous, config))
        {
            // The static passes read no configuration. Dropping them costs one rescan, and no cache then outlives a
            // configuration change.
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

    /// <summary>
    ///     Runs <see cref="HeatWake.WakeHeatedChunks{TTest}" /> on every simulation, before any of them binds its
    ///     chunks.
    /// </summary>
    private void WakeHeatedChunks(
        AtmosWorldSolverContext context, IReadOnlyList<AtmosSimulation> simulations, Pascal wakeDelta)
    {
        for (int index = 0; index < simulations.Count; index++)
            HeatWake.WakeHeatedChunks(
                context.Chunks(simulations[index]), new EulerHeatWakeTest(wakeDelta), ref _heatedIndices);
    }

    public void OnRestored()
    {
        foreach (EulerFlowSolver solver in _solvers.Values)
            solver.ClearTransientState();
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
