using CommunityToolkit.HighPerformance.Helpers;
using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.API;

/// <summary>
///     One work item of a <see cref="AtmosParallel.Run{TAction}" /> phase.
/// </summary>
/// <remarks>
///     Implement this as a <see langword="struct" /> so the phase invokes it without boxing.
/// </remarks>
public interface IAtmosParallelAction
{
    /// <summary>
    ///     Runs one work item.
    /// </summary>
    /// <param name="index">The item index, in [0, count) of the phase.</param>
    /// <remarks>
    ///     Items run in no fixed order and on any participating thread. An item must write only outputs that belong to
    ///     its own index and must not read what another item of the same phase writes.
    /// </remarks>
    void Invoke(int index);
}

/// <summary>
///     Runs the work items of a stage on the parallel scheduler that all Numos stages use.
/// </summary>
/// <remarks>
///     Use this in a custom stage instead of <see cref="Parallel.For(int, int, Action{int})" />. The scheduler pools its
///     state per action type, so a steady-state phase allocates nothing. The worker limit also follows the limit
///     that a test sets with <c>AtmosWorkerCountScope</c> from <c>Numos.Testing</c>. A phase that runs in a replayed
///     callback must give the same result for each worker count and each item order.
/// </remarks>
public static class AtmosParallel
{
    /// <summary>
    ///     The most threads, the caller included, that a phase uses. It is at least one.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The value is <see cref="Environment.ProcessorCount" /> unless a test sets a limit with
    ///         <c>AtmosWorkerCountScope</c> from <c>Numos.Testing</c>. The limit is process-wide, so it applies to all
    ///         worlds in the process.
    ///     </para>
    ///     <para>
    ///         Calculate the tile schedule of a stage from this value. Then a limit that a test sets on the workers
    ///         also applies to that schedule.
    ///     </para>
    /// </remarks>
    public static int WorkerCount => ParallelPhase.WorkerCount;

    /// <summary>
    ///     Runs <paramref name="count" /> work items and returns after every one has finished.
    /// </summary>
    /// <typeparam name="TAction">The struct that runs one item.</typeparam>
    /// <param name="count">The number of items. Zero or less runs nothing.</param>
    /// <param name="action">The action, copied once per participating thread.</param>
    /// <remarks>
    ///     <para>
    ///         The calling thread works on the phase too. Items are handed out in small groups from a shared counter,
    ///         so item costs may differ. When an item throws, the phase stops handing out items, waits for the running
    ///         ones, and rethrows the first exception.
    ///     </para>
    ///     <para>
    ///         Do not call this from inside another phase's item to wait on that phase's results. Do not touch
    ///         simulation state that an item of the same phase also writes.
    ///     </para>
    ///     <para>
    ///         When a callback thread of a stage calls this method, the outermost phase runs the wakes that workers put
    ///         in the queue with <see cref="AtmosChunkWriter.Complete" /> or
    ///         <see cref="AtmosSolverChunk.RequestWake" /> before it returns. The wakes run in chunk grid order, so the
    ///         code after the phase gets the same awake chunks for each worker count. A phase in an item of a different
    ///         phase lets the outer phase run them.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     <code>
    ///     readonly struct Decay(AtmosSolverChunks chunks) : IAtmosParallelAction
    ///     {
    ///         public void Invoke(int index) => chunks[index].Get(FireData.Exposure).AsSpan().Clear();
    ///     }
    ///
    ///     AtmosParallel.Run(chunks.Count, new Decay(chunks));
    ///     </code>
    /// </example>
    public static void Run<TAction>(int count, TAction action)
        where TAction : struct, IAtmosParallelAction
    {
        if (count <= 0)
            return;

        WorkerWakes.ParallelDepth++;
        try
        {
            ParallelPhase.Run(count, new Adapter<TAction>(action));
        }
        finally
        {
            WorkerWakes.ParallelDepth--;
        }

        if (WorkerWakes.ParallelDepth == 0 && WorkerWakes.Any)
            WorkerWakes.RunOnThisThread();
    }

    private struct Adapter<TAction>(TAction action) : IAction
        where TAction : struct, IAtmosParallelAction
    {
        private TAction _action = action;

        public void Invoke(int i)
        {
            _action.Invoke(i);
        }
    }
}
