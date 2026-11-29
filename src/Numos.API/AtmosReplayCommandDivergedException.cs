using Numos.CoreSim.Replay;

namespace Numos.API;

/// <summary>
///     The exception that replay throws when a replayed solver command has a different result from the recorded call.
///     The replayed call returns where the recorded call threw, or throws where the recorded call returned.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="AtmosWorld.ReplayTo(AtmosWorldCheckpoint, AtmosWorldRecording)" /> throws this exception after it
///         restores the state that the world had before the ReplayTo call. The <c>Apply{Name}</c> of the command read
///         something that the recording does not contain. Examples are a static field, an unmarked solver field, and
///         host state that is not in Numos.
///     </para>
///     <para>
///         <see cref="Exception.InnerException" /> contains the exception that the replayed <c>Apply{Name}</c> threw.
///         It is <see langword="null" /> when the recorded call threw and the replayed call returned. When the hashes
///         do not agree, replay throws <see cref="AtmosReplayDivergedException" /> and not this exception.
///     </para>
/// </remarks>
public sealed class AtmosReplayCommandDivergedException : InvalidOperationException
{
    /// <summary>
    ///     Makes the exception for one recorded command.
    /// </summary>
    /// <param name="stage">The name of the stage that the operation is for.</param>
    /// <param name="command">The wire name of the command.</param>
    /// <param name="recordedThrow"><see langword="true" /> if the recorded call threw.</param>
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
    ///     Gets the name of the stage that the recorded operation is for.
    /// </summary>
    public string Stage { get; }

    /// <summary>
    ///     Gets the wire name of the command, or <c>#</c> and the command id when no loaded assembly registered the
    ///     name.
    /// </summary>
    public string Command { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the recorded call threw. The replayed call had the other result.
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
