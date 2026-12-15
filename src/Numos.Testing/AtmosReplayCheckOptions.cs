using Numos.API;

namespace Numos.Testing;

/// <summary>
///     Tunes the checks that <see cref="AtmosReplayCheck.Run" /> performs.
/// </summary>
public sealed class AtmosReplayCheckOptions
{
    private readonly int _hashInterval = 1;
    private readonly int _maxDifferences = 16;
    private readonly int _syncDistance = 10;
    private readonly int _syncInterval = 50;
    private readonly IReadOnlyList<int> _workerCounts = [];

    /// <summary>
    ///     Gets the number of ticks between the starts of two sync tests. The default is 50.
    /// </summary>
    /// <remarks>
    ///     The first sync test starts before the first tick. A sync test that is longer than this interval delays the
    ///     next one until it ends.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int SyncInterval
    {
        get => _syncInterval;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _syncInterval = value;
        }
    }

    /// <summary>
    ///     Gets the number of ticks that each sync test simulates twice. The default is 10.
    /// </summary>
    /// <remarks>
    ///     The sync test keeps one checkpoint per tick of its first pass, so it can name the first tick that differs.
    ///     The last sync test is shorter when fewer ticks remain.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int SyncDistance
    {
        get => _syncDistance;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _syncDistance = value;
        }
    }

    /// <summary>
    ///     Gets the ticks between recorded state hashes in the record and replay run. The default is 1. Zero records
    ///     none.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The recorded run gives this value to <see cref="AtmosRecordingOptions.HashInterval" />. The check keeps
    ///         a world checkpoint for each hashed tick until <see cref="AtmosReplayCheck.Run" /> returns. The check
    ///         uses that checkpoint to identify the fields with different values. The default interval of 1 uses
    ///         memory for one world checkpoint at each tick. Increase the interval for a world with many chunks
    ///         or a long run.
    ///         The hash comparison can identify a divergence only if the states are different at a compared tick.
    ///     </para>
    ///     <para>
    ///         With 0, the checks that use this interval compare no state hashes between the first and last states.
    ///         They compare the last state. The second world and worker count checks also compare their initial
    ///         states. The save and load check compares the loaded initial checkpoint. The two replay checks also
    ///         compare the results of solver commands.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The value is negative.</exception>
    public int HashInterval
    {
        get => _hashInterval;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _hashInterval = value;
        }
    }

    /// <summary>
    ///     Gets whether <see cref="AtmosReplayCheck.Run" /> writes the recording to a replay file, reads it back, and
    ///     replays it in a fresh world. The default is <see langword="true" />.
    /// </summary>
    public bool CheckSaveLoad { get; init; } = true;

    /// <summary>
    ///     Gets whether <see cref="AtmosReplayCheck.Run" /> builds a second world and compares its run with the recorded
    ///     run. The default is <see langword="true" />.
    /// </summary>
    public bool CheckSecondWorld { get; init; } = true;

    /// <summary>
    ///     Gets the worker limits that <see cref="AtmosReplayCheckKind.WorkerCount" /> runs the world at. The default
    ///     is empty, and then that check does not run.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         For each count in order, the check builds a new world and runs it like the recorded run inside an
    ///         <see cref="AtmosWorkerCountScope" />. It compares the initial and last states and the state at each
    ///         hashed tick. The check stops at the first count with a difference. The recorded run uses the worker
    ///         limit that is in effect when <see cref="AtmosReplayCheck.Run" /> starts.
    ///     </para>
    ///     <para>
    ///         The worker limit is process-wide, so a check with worker counts must not run at the same time as a
    ///         different test that runs the ticks of a world.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The value is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A count is less than 1.</exception>
    public IReadOnlyList<int> WorkerCounts
    {
        get => _workerCounts;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            int[] counts = value.ToArray();
            foreach (int count in counts)
                ArgumentOutOfRangeException.ThrowIfLessThan(count, 1, nameof(WorkerCounts));

            _workerCounts = Array.AsReadOnly(counts);
        }
    }

    /// <summary>
    ///     Gets the most differences that one failure lists. The default is 16.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxDifferences
    {
        get => _maxDifferences;
        init
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxDifferences = value;
        }
    }
}