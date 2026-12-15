using Numos.CoreSim.Replay;

namespace Numos.API;

/// <summary>
///     Shows that a replayed solver command and its recorded call gave different results. The results are different
///     if only one call throws. If the two calls throw, replay compares their exception types. If the types agree
///     and the recording contains a state digest, replay compares the state digests.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="AtmosWorld.ReplayTo(AtmosWorldCheckpoint, AtmosWorldRecording)" /> restores the state that the
///         world had before the ReplayTo call, then throws. The likely cause is state that the recording does not
///         contain, such as a static field, an unmarked solver field, or host state.
///     </para>
///     <para>
///         <see cref="Exception.InnerException" /> is the exception that the replayed call threw, or
///         <see langword="null" /> when it returned. When a tick state hash does not agree, replay throws
///         <see cref="AtmosReplayDivergedException" />.
///     </para>
/// </remarks>
public sealed class AtmosReplayCommandDivergedException : InvalidOperationException
{
    /// <summary>
    ///     Makes the exception for one recorded command.
    /// </summary>
    /// <param name="stage">The name of the stage that the operation is for.</param>
    /// <param name="command">The name of the command.</param>
    /// <param name="recordedExceptionType">
    ///     The <see cref="Type.FullName" /> of the exception that the recorded call threw, or <see langword="null" />
    ///     when the recorded call returned.
    /// </param>
    /// <param name="position">The timeline position of the recorded operation.</param>
    /// <param name="innerException">
    ///     The exception that the replayed <c>Apply{Name}</c> threw, or <see langword="null" /> when it returned.
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="stage" /> or <paramref name="command" /> is <see langword="null" />.
    /// </exception>
    public AtmosReplayCommandDivergedException(
        string stage,
        string command,
        string? recordedExceptionType,
        AtmosTimelinePosition position,
        Exception? innerException)
        : base(Describe(stage, command, recordedExceptionType, position, innerException), innerException)
    {
        Stage = stage;
        Command = command;
        RecordedExceptionType = recordedExceptionType;
        ReplayedExceptionType = innerException is null ? null : TypeNameOf(innerException);
        Position = position;
    }

    /// <summary>
    ///     Gets the name of the stage that the recorded operation is for.
    /// </summary>
    public string Stage { get; }

    /// <summary>
    ///     Gets the name of the command, or <c>#</c> and the command id when no loaded assembly registered the name.
    /// </summary>
    public string Command { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the recorded call threw.
    /// </summary>
    public bool RecordedThrow => RecordedExceptionType is not null;

    /// <summary>
    ///     Gets the <see cref="Type.FullName" /> of the exception that the recorded call threw, or
    ///     <see langword="null" /> when the recorded call returned.
    /// </summary>
    public string? RecordedExceptionType { get; }

    /// <summary>
    ///     Gets the <see cref="Type.FullName" /> of the exception that the replayed call threw, or
    ///     <see langword="null" /> when the replayed call returned.
    /// </summary>
    public string? ReplayedExceptionType { get; }

    /// <summary>
    ///     Gets the timeline position of the recorded operation.
    /// </summary>
    public AtmosTimelinePosition Position { get; }

    internal static string TypeNameOf(Exception exception)
    {
        Type type = exception.GetType();
        return type.FullName ?? type.Name;
    }

    private static string Describe(
        string stage,
        string command,
        string? recordedType,
        AtmosTimelinePosition position,
        Exception? replayed)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(command);
        string prefix = $"Replay diverged at tick {position.Tick}, operation {position.OperationSequence}. " +
                        $"Solver command '{command}' on stage '{stage}' ";

        if (replayed is null)
        {
            return recordedType is null
                ? prefix + "returned when it was recorded, but threw in replay."
                : prefix + $"threw {recordedType} when it was recorded, but returned in replay.";
        }

        string replayedType = TypeNameOf(replayed);
        if (recordedType is null)
            return prefix + $"returned when it was recorded, but threw {replayedType} in replay: {replayed.Message}";

        return recordedType == replayedType
            ? prefix +
              $"threw {recordedType} both times, but the world state after the throw is different in replay: " +
              replayed.Message
            : prefix + $"threw {recordedType} when it was recorded, but threw {replayedType} in replay: {replayed.Message}";
    }
}