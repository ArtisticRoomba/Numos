using Numos.CoreSim.Replay;

namespace Numos.API;

/// <summary>
///     Thrown when a replayed solver command has another outcome than the recorded call: it returns where the recorded
///     call threw, or it throws where the recorded call returned.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="AtmosWorld.ReplayTo(AtmosWorldCheckpoint, AtmosWorldRecording)" /> throws this after it restores
///         the state the world had before the call. The command's <c>Apply{Name}</c> read something that the recording
///         does not hold, such as a static field, an unmarked solver field, or host state outside Numos.
///     </para>
///     <para>
///         <see cref="Exception.InnerException" /> holds the exception that the replayed <c>Apply{Name}</c> threw. It is
///         <see langword="null" /> when the recorded call threw and the replayed one returned. A hash mismatch throws
///         <see cref="AtmosReplayDivergedException" /> instead.
///     </para>
/// </remarks>
public sealed class AtmosReplayCommandDivergedException : InvalidOperationException
{
    /// <summary>
    ///     Creates the exception for one recorded command.
    /// </summary>
    /// <param name="stage">The stage name the operation targets.</param>
    /// <param name="command">The command's wire name.</param>
    /// <param name="recordedThrow">Whether the recorded call threw.</param>
    /// <param name="position">The timeline position of the recorded operation.</param>
    /// <param name="innerException">
    ///     The exception the replayed <c>Apply{Name}</c> threw, or <see langword="null" /> when it returned.
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="stage" /> or <paramref name="command" /> is <see langword="null" />.
    /// </exception>
    public AtmosReplayCommandDivergedException(
        string stage,
        string command,
        bool recordedThrow,
        AtmosTimelinePosition position,
        Exception? innerException)
        : base(Describe(stage, command, recordedThrow, position, innerException), innerException)
    {
        Stage = stage;
        Command = command;
        RecordedThrow = recordedThrow;
        Position = position;
    }

    /// <summary>
    ///     Gets the stage name the recorded operation targets.
    /// </summary>
    public string Stage { get; }

    /// <summary>
    ///     Gets the command's wire name, or <c>#</c> and its id when no loaded assembly registered the name.
    /// </summary>
    public string Command { get; }

    /// <summary>
    ///     Gets whether the recorded call threw. The replayed call had the other outcome.
    /// </summary>
    public bool RecordedThrow { get; }

    /// <summary>
    ///     Gets the timeline position of the recorded operation.
    /// </summary>
    public AtmosTimelinePosition Position { get; }

    private static string Describe(
        string stage,
        string command,
        bool recordedThrow,
        AtmosTimelinePosition position,
        Exception? replayed)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(command);
        string prefix = $"Replay diverged at tick {position.Tick}, operation {position.OperationSequence}. " +
                        $"Solver command '{command}' on stage '{stage}' ";

        if (recordedThrow)
            return prefix + "threw when it was recorded, but returned in replay.";

        return replayed is null
            ? prefix + "returned when it was recorded, but threw in replay."
            : prefix + $"returned when it was recorded, but threw {replayed.GetType().FullName} in replay: {replayed.Message}";
    }
}
