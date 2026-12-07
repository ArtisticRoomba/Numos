using Numos.API;
using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.Testing;

/// <summary>
///     Limits the threads of every parallel phase in the process until you dispose the scope.
/// </summary>
/// <remarks>
///     <para>
///         The limit replaces <see cref="Environment.ProcessorCount" /> as <see cref="AtmosParallel.WorkerCount" />.
///         Stages that tile their work calculate the tile schedule from that value, so a limit of 1 runs
///         every phase on the tick thread and also changes the schedule. Use it to check that a stage gives the same
///         state for any worker count.
///     </para>
///     <para>
///         The limit is process-wide. Every world in the process uses it, on every thread. A test that creates a scope
///         must not run at the same time as another test that ticks a world, or else the other test runs with the
///         wrong limit. With NUnit, mark the fixture <c>[NonParallelizable]</c>.
///     </para>
///     <para>
///         <see cref="Dispose" /> sets back the limit that was in effect when the scope was created. Dispose nested
///         scopes in the reverse order of creation.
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
    ///     The most threads, the caller included, that a phase uses. At least 1. <see langword="null" /> removes the
    ///     limit for the life of the scope, so phases use <see cref="Environment.ProcessorCount" />.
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
    ///     Sets back the worker limit that was in effect when the scope was created. A second call does nothing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ParallelPhase.WorkerCountOverride = _previous;
    }
}
