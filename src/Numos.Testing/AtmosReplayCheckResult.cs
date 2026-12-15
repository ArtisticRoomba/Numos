using System.Collections.ObjectModel;
using System.Text;
using Numos.API;
using Numos.CoreSim.Replay;

namespace Numos.Testing;

/// <summary>
///     Names one of the checks that <see cref="AtmosReplayCheck.Run" /> performs.
/// </summary>
public enum AtmosReplayCheckKind
{
    /// <summary>
    ///     Records a run with a state hash trail and replays the recording from its start checkpoint.
    /// </summary>
    RecordReplay,

    /// <summary>
    ///     Simulates the same short span twice, the second time from a restored checkpoint.
    /// </summary>
    SyncTest,

    /// <summary>
    ///     Writes the recording to a replay file, reads it back, and replays it in a fresh world.
    /// </summary>
    SaveLoad,

    /// <summary>
    ///     Builds a second world and drives it like the recorded run.
    /// </summary>
    SecondWorld,

    /// <summary>
    ///     Runs a new world like the recorded run at each count of <see cref="AtmosReplayCheckOptions.WorkerCounts" />.
    /// </summary>
    WorkerCount
}

/// <summary>
///     The first divergence that one check found.
/// </summary>
/// <param name="Check">The check that found the divergence.</param>
/// <param name="Position">
///     The first compared position with a different state. The divergence occurred at this position or after the
///     previous compared position. For a solver command with a different replayed result, it is the position of the
///     recorded command.
/// </param>
/// <param name="Differences">
///     The fields that are different at <paramref name="Position" />, from <see cref="AtmosWorldCheckpoint.Diff" />.
///     The left side is the expected state. It is empty when the check could not get the two states. This includes a
///     solver command with a different result.
/// </param>
/// <param name="Message">
///     A sentence that tells what the check compared. For a solver command with a different result, it also contains
///     the <see cref="AtmosReplayCommandDivergedException" /> message. That message gives the stage, the command, and
///     the two results.
/// </param>
public sealed record AtmosReplayCheckFailure(
    AtmosReplayCheckKind Check,
    AtmosTimelinePosition Position,
    IReadOnlyList<AtmosStateDifference> Differences,
    string Message);

/// <summary>
///     Holds the outcome of <see cref="AtmosReplayCheck.Run" />.
/// </summary>
public sealed class AtmosReplayCheckResult
{
    internal AtmosReplayCheckResult(
        List<AtmosReplayCheckFailure> failures,
        List<string> skipped,
        AtmosWorldReplayArchive? archive)
    {
        Failures = new ReadOnlyCollection<AtmosReplayCheckFailure>(failures);
        Skipped = new ReadOnlyCollection<string>(skipped);
        Archive = archive;
    }

    /// <summary>
    ///     Gets whether every check that ran found no divergence.
    /// </summary>
    /// <remarks>A skipped check does not make this <see langword="false" />. Look at <see cref="Skipped" /> too.</remarks>
    public bool Passed => Failures.Count == 0;

    /// <summary>
    ///     Gets one entry per failed check, in the order the checks ran.
    /// </summary>
    public IReadOnlyList<AtmosReplayCheckFailure> Failures { get; }

    /// <summary>
    ///     Gives the check name and cause if an option disables the save and load check or the second world check.
    ///     If the format cannot encode the state, it gives the reason the save and load check skips the replay.
    /// </summary>
    public IReadOnlyList<string> Skipped { get; }

    /// <summary>
    ///     Gets the archive that <see cref="AtmosReplayCheck.Run" /> records, even if a check finds a difference.
    /// </summary>
    /// <remarks>
    ///     The archive holds the start checkpoint, the recording with its hash trail, and both state hashes. Save it with
    ///     <see cref="Numos.Serialization.NumosWorldReplaySerializer" /> to open a failed run in the viewer or to attach
    ///     it to a bug report.
    /// </remarks>
    public AtmosWorldReplayArchive? Archive { get; }

    /// <summary>
    ///     Throws when a check failed.
    /// </summary>
    /// <remarks>
    ///     The message lists each failure with its check, its tick and operation sequence, and the differing paths with
    ///     their details. It ends with the skipped checks.
    /// </remarks>
    /// <exception cref="InvalidOperationException">At least one check failed.</exception>
    public void ThrowIfFailed()
    {
        if (!Passed)
            throw new InvalidOperationException(FormatReport());
    }

    private string FormatReport()
    {
        var report = new StringBuilder();
        report.Append("The replay check found ").Append(Failures.Count).Append(Failures.Count == 1 ? " failure." : " failures.");
        foreach (var failure in Failures)
        {
            report.AppendLine()
                .Append(failure.Check)
                .Append(" at tick ")
                .Append(failure.Position.Tick)
                .Append(", operation ")
                .Append(failure.Position.OperationSequence)
                .Append(": ")
                .Append(failure.Message);

            foreach (var difference in failure.Differences)
                report.AppendLine().Append("    ").Append(difference.Path).Append(": ").Append(difference.Detail);
        }

        foreach (string skipped in Skipped)
            report.AppendLine().Append("Skipped ").Append(skipped);

        return report.ToString();
    }
}