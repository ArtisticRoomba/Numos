using Numos.API;


namespace Numos.Solvers;

/// <summary>
///     Runs one item of a <see cref="ParallelRanges.Run{TAction}" /> phase over a contiguous run of indices.
/// </summary>
/// <remarks>
///     An item opens its chunk view and takes its spans once, then loops over the run. A per-index item could not keep
///     the spans, because a ref struct cannot be a field of an <see cref="IAtmosParallelAction" />.
/// </remarks>
internal interface IParallelRangeAction
{
    /// <summary>
    ///     Runs the indices in [<paramref name="start" />, <paramref name="end" />), in ascending order.
    /// </summary>
    void Invoke(int start, int end);
}

/// <summary>
///     Splits a per-index phase into the runs that the scheduler would hand out one at a time.
/// </summary>
internal static class ParallelRanges
{
    /// <summary>
    ///     The scheduler's target number of runs per worker. The test table <c>HelperCopyTables</c> pins it and the
    ///     default of <c>ParallelPhase.GrainsPerWorker</c> to the same value.
    /// </summary>
    internal const int RunsPerWorker = 4;

    /// <summary>
    ///     Runs <paramref name="count" /> indices and returns after every one has finished.
    /// </summary>
    /// <remarks>
    ///     A run holds <c>max(1, count / (WorkerCount · 4))</c> indices, the grain that <see cref="AtmosParallel" />
    ///     gives a phase of <paramref name="count" /> items. Each index is still visited exactly once, so an action
    ///     whose indices write only their own outputs gives the same result for any worker count. With one worker, or
    ///     one index, the caller runs every index in one run.
    /// </remarks>
    internal static void Run<TAction>(int count, TAction action)
        where TAction : struct, IParallelRangeAction
    {
        if (count <= 0)
            return;

        int workers = AtmosParallel.WorkerCount;
        if (workers == 1 || count == 1)
        {
            action.Invoke(0, count);
            return;
        }

        int grain = Math.Max(1, count / (workers * RunsPerWorker));
        int runs = (count - 1) / grain + 1;
        AtmosParallel.Run(runs, new RangeAdapter<TAction>(action, grain, count));
    }

    private struct RangeAdapter<TAction>(TAction action, int grain, int count) : IAtmosParallelAction
        where TAction : struct, IParallelRangeAction
    {
        private TAction _action = action;

        public void Invoke(int index)
        {
            int start = index * grain;
            _action.Invoke(start, Math.Min(count, start + grain));
        }
    }
}
