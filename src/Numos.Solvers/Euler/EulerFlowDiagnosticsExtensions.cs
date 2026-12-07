using Numos.API;

namespace Numos.Solvers.Euler;

/// <summary>
///     Reads what the <c>euler-flow</c> stage did to a simulation.
/// </summary>
public static class EulerFlowDiagnosticsExtensions
{
    internal static readonly SolverDataKey<Holder> Key = new("numos/euler-flow/diagnostics", static _ => new Holder());

    /// <summary>
    ///     Gets what the <c>euler-flow</c> stage did to this simulation during its latest run.
    /// </summary>
    /// <param name="simulation">The simulation.</param>
    /// <returns>
    ///     The diagnostics of the latest run, or all zeros before the first run, after a run with no active chunk, and
    ///     after a configuration change or a checkpoint restore.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         A measurement for profiling and tuning, not simulation state, so checkpoints and replay ignore it. It
    ///         stays all zeros while the pipeline runs the legacy transport model or the stage is disabled. The
    ///         substep count is the number to watch: it scales with the fastest signal in the simulation, and
    ///         <see cref="AtmosFlowDiagnostics.SubstepCapEngaged" /> says when
    ///         <see cref="EulerFlowConfig.MaxSubstepsPerSecond" /> cut a run short. The stage runs every 16 ticks at
    ///         960 Hz by default, and the value stays the same on the ticks between runs.
    ///     </para>
    ///     <para>
    ///         The threading rules of <see cref="AtmosSimulation.GetSolverData{T}" /> apply: call it between ticks, or
    ///         from the tick's own thread.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">A tick is running on another thread.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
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
    ///     Holds the diagnostics of the latest run for one simulation.
    /// </summary>
    internal sealed class Holder
    {
        public AtmosFlowDiagnostics Value;
    }
}
