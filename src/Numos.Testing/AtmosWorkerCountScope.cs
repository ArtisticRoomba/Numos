using Numos.API;
using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.Testing;

/// <summary>
///     Limits the threads of each parallel phase in the process until you dispose the scope.
/// </summary>
/// <remarks>
///     <para>
///         The limit replaces <see cref="Environment.ProcessorCount" /> as <see cref="AtmosParallel.WorkerCount" />. A
///         limit of 1 runs each phase on the tick thread. Stages that divide their work into tiles calculate the tile
///         schedule from the limit, so a different limit also changes the schedule. Use the scope to make sure that a
///         stage gives the same state for all worker counts.
///     </para>
///     <para>
///         The limit is process-wide. Each world in the process uses it, on all threads. A test that makes a scope must
///         not run at the same time as a different test that runs the ticks of a world. If it does, the other test runs
///         with an incorrect limit. With NUnit, mark the fixture <c>[NonParallelizable]</c>.
///     </para>
///     <para>
///         <see cref="Dispose" /> sets the limit to the value that was in effect when the constructor ran. Dispose
///         nested scopes in the opposite order to the order in which you made them.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     using (new AtmosWorkerCountScope(1))
///         RunScenario();
///     </code>
/// </example>
public sealed class AtmosWorkerCountScope : IDisposable
{
    private readonly int? _previous;
    private bool _disposed;

    /// <summary>
    ///     Sets the worker limit of the process to <paramref name="workerCount" />.
    /// </summary>
    /// <param name="workerCount">
    ///     The most threads, the caller included, that a phase uses. It must be at least 1. <see langword="null" />
    ///     removes the limit for the life of the scope, so phases use <see cref="Environment.ProcessorCount" />.
    /// </param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="workerCount" /> is less than 1.</exception>
    public AtmosWorkerCountScope(int? workerCount)
    {
        if (workerCount is { } count)
            ArgumentOutOfRangeException.ThrowIfLessThan(count, 1, nameof(workerCount));

        _previous = ParallelPhase.WorkerCountOverride;
        ParallelPhase.WorkerCountOverride = workerCount;
    }

    /// <summary>
    ///     Sets the worker limit to the value that was in effect when the constructor ran. A second call does nothing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ParallelPhase.WorkerCountOverride = _previous;
    }
}
