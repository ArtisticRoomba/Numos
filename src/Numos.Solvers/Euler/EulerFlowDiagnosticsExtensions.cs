using Numos.API;

namespace Numos.Solvers.Euler;

/// <summary>
///     Reads what the <c>euler-flow</c> stage did to a simulation.
/// </summary>
public static class EulerFlowDiagnosticsExtensions
{
    internal static readonly SolverDataKey<Holder> Key = new("numos/euler-flow/diagnostics", static _ => new Holder());

    /// <summary>
    ///     Gets what the <c>euler-flow</c> stage did to this simulation during its last run.
    /// </summary>
    /// <param name="simulation">The simulation.</param>
    /// <returns>
    ///     The diagnostics of the last run. The value is all zeros before the first run, after a run with no active
    ///     chunk, and after a configuration change or a checkpoint restore.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The value is a measurement for profiling and tuning, not simulation state, so checkpoints and replay
    ///         ignore it. It is all zeros when the stage did not run since the last configuration change or restore. If
    ///         a host disables the stage after a run, the value of that run stays. The substep count is the most
    ///         important value. It increases with the fastest signal in the simulation, and
    ///         <see cref="AtmosFlowDiagnostics.SubstepCapEngaged" /> shows when
    ///         <see cref="EulerFlowConfig.MaxSubstepsPerSecond" /> stopped a run before its end. By default, the stage
    ///         runs one time in 16 ticks at 960 Hz, and the value stays the same on the ticks between runs.
    ///     </para>
    ///     <para>
    ///         The threading rules of <see cref="AtmosSimulation.GetSolverData{T}" /> apply: you must call it between
    ///         ticks or from the tick's own thread.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">A tick runs on a different thread.</exception>
    /// <exception cref="ObjectDisposedException">The simulation is disposed.</exception>
    /// <example>
    ///     <code>
    ///     world.Tick();
    ///     AtmosFlowDiagnostics flow = simulation.GetLastFlowDiagnostics();
    ///     if (flow.SubstepCapEngaged)
    ///         Console.WriteLine($"capped after {flow.Substeps} substeps");
    ///     </code>
    /// </example>
    public static AtmosFlowDiagnostics GetLastFlowDiagnostics(this AtmosSimulation simulation)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        return simulation.GetSolverData(Key).Value;
    }

    /// <summary>
    ///     Holds the diagnostics of the last run for one simulation.
    /// </summary>
    internal sealed class Holder
    {
        public AtmosFlowDiagnostics Value;
    }
}
