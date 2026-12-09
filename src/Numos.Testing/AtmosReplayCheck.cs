using Numos.API;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.Serialization;

namespace Numos.Testing;

/// <summary>
///     Checks in one call that a world and its custom solvers replay deterministically.
/// </summary>
/// <remarks>
///     Numos replays a world from a checkpoint and the recorded host operations. Replay matches the original run only
///     when every piece of state that affects a tick is in the checkpoint. A solver that keeps state in an unmarked
///     field, reads a static, or forgets to reset scratch in <see cref="IAtmosWorldSolver.OnRestored" /> breaks that.
///     <see cref="Run" /> drives the world the way a host would and catches those mistakes. It uses no test framework,
///     so any test runner can call it.
/// </remarks>
public static class AtmosReplayCheck
{
    private static readonly NumosReplayMetadata Metadata = new(
        "AtmosReplayCheck",
        DateTimeOffset.UnixEpoch,
        "Numos.Testing",
        "0",
        "0");

    /// <summary>
    ///     Runs a world through the record and replay, sync, save and load, second world, and worker count checks.
    /// </summary>
    /// <param name="createWorld">
    ///     Builds a new world with its simulations, chunks, gas, solvers, and configuration. It must build the same
    ///     world on each call. <see cref="Run" /> calls it one time for the recorded run, which the record and replay
    ///     check also uses. It calls it again for each other check and each worker count. It disposes each world that
    ///     it gets.
    /// </param>
    /// <param name="script">
    ///     Does the external operations of the host between ticks. <see cref="Run" /> calls it before each tick with
    ///     the world and the one-based number of that tick in the run. It must use only its arguments, because the
    ///     checks call it again for the same tick.
    /// </param>
    /// <param name="ticks">The number of ticks to run.</param>
    /// <param name="options">The check options, or <see langword="null" /> for the defaults.</param>
    /// <returns>The failures, a maximum of one for each check, and the checks that did not run.</returns>
    /// <remarks>
    ///     <para>The checks run in this order:</para>
    ///     <list type="number">
    ///         <item>
    ///             <description>
    ///                 <see cref="AtmosReplayCheckKind.RecordReplay" /> records the run with a state hash trail. It
    ///                 keeps a checkpoint at each hashed tick. It then replays the recording from the start checkpoint
    ///                 and compares each hash.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 <see cref="AtmosReplayCheckKind.SyncTest" /> runs a new world and does not record it. At the
    ///                 start of each interval of <see cref="AtmosReplayCheckOptions.SyncInterval" /> ticks, it makes a
    ///                 checkpoint and runs <see cref="AtmosReplayCheckOptions.SyncDistance" /> ticks. It then restores
    ///                 the checkpoint, runs the same ticks again, and compares the two passes tick by tick.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 <see cref="AtmosReplayCheckKind.SaveLoad" /> writes the recording to an in-memory replay file and
    ///                 then reads that file. It restores the file into a new world through
    ///                 <see cref="AtmosWorldReplayTimeline.Restore" />, which replays it and compares the head hash.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 <see cref="AtmosReplayCheckKind.SecondWorld" /> runs a new world the same as the recorded run
    ///                 and compares it with the kept checkpoints.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 <see cref="AtmosReplayCheckKind.WorkerCount" /> runs a new world the same as the recorded run at
    ///                 each count of <see cref="AtmosReplayCheckOptions.WorkerCounts" />. It compares each world with
    ///                 the kept checkpoints and stops at the first count with a different state. It runs only when the
    ///                 list is not empty.
    ///             </description>
    ///         </item>
    ///     </list>
    ///     <para>
    ///         Each check stops at its first divergence and gives that position. The other checks continue. A
    ///         replayed solver command that returns where the recorded call threw, or throws where it returned, is also
    ///         a divergence. <see cref="AtmosReplayCheckKind.RecordReplay" /> and
    ///         <see cref="AtmosReplayCheckKind.SaveLoad" /> give it at the position of the command. The message
    ///         contains the stage, the command, and the two results.
    ///     </para>
    ///     <para>
    ///         <see cref="AtmosReplayCheck" /> does not do the save and load check when the replay file cannot contain
    ///         the state of the world. An example is a solver configuration without
    ///         <see cref="NumosSerializeAttribute" /> members. Custom solvers do not prevent this check, because the
    ///         new world from <paramref name="createWorld" /> registers them.
    ///     </para>
    ///     <para>
    ///         The second world and the worker count worlds also record, but without a hash trail. The recording
    ///         gives each host operation a number, and that number is part of the state hash. As a result, a world
    ///         that does not record cannot agree with the recorded run.
    ///     </para>
    ///     <para>
    ///         An exception from <paramref name="createWorld" />, <paramref name="script" />, or a solver goes to the
    ///         caller.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     <code>
    ///     AtmosReplayCheckResult result = AtmosReplayCheck.Run(
    ///         () =&gt; BuildStation(),
    ///         (world, tick) =&gt;
    ///         {
    ///             if (tick == 30)
    ///                 Station(world).AddGasToVoxel(Room(world), 0, "Plasma", 5f, 600f);
    ///         },
    ///         ticks: 300);
    ///     result.ThrowIfFailed();
    ///     </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="createWorld" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ticks" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    ///     <paramref name="createWorld" /> returned <see langword="null" /> or a world with a recording in progress.
    /// </exception>
    public static AtmosReplayCheckResult Run(
        Func<AtmosWorld> createWorld,
        Action<AtmosWorld, long>? script = null,
        int ticks = 600,
        AtmosReplayCheckOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(createWorld);
        ArgumentOutOfRangeException.ThrowIfNegative(ticks);
        options ??= new AtmosReplayCheckOptions();

        var run = new CheckRun(createWorld, script, ticks, options);
        var failures = new List<AtmosReplayCheckFailure>();
        var skipped = new List<string>();
        AtmosWorldReplayArchive archive;

        using (var world = run.CreateWorld())
        {
            var recorded = run.Record(world);
            archive = recorded.ToArchive();
            Add(failures, run.CheckRecordReplay(world, recorded));
            Add(failures, run.CheckSync());

            if (options.CheckSaveLoad)
                Add(failures, run.CheckSaveLoad(recorded, archive, skipped));
            else
                skipped.Add($"{AtmosReplayCheckKind.SaveLoad}: {nameof(AtmosReplayCheckOptions.CheckSaveLoad)} is false.");

            if (options.CheckSecondWorld)
                Add(failures, run.CheckSecondWorld(recorded));
            else
                skipped.Add($"{AtmosReplayCheckKind.SecondWorld}: {nameof(AtmosReplayCheckOptions.CheckSecondWorld)} is false.");

            Add(failures, run.CheckWorkerCounts(recorded));
        }

        return new AtmosReplayCheckResult(failures, skipped, archive);
    }

    private static void Add(List<AtmosReplayCheckFailure> failures, AtmosReplayCheckFailure? failure)
    {
        if (failure != null)
            failures.Add(failure);
    }

    /// <summary>
    ///     The state of the recorded run that the later checks compare against.
    /// </summary>
    /// <param name="Start">The checkpoint before the first tick, where recording began.</param>
    /// <param name="Recording">The stopped recording, with its hash trail.</param>
    /// <param name="Trail">One checkpoint per entry of the hash trail, in the same order.</param>
    /// <param name="Head">The checkpoint after the last tick.</param>
    private sealed record RecordedRun(
        AtmosWorldCheckpoint Start,
        AtmosWorldRecording Recording,
        IReadOnlyList<AtmosWorldCheckpoint> Trail,
        AtmosWorldCheckpoint Head)
    {
        public AtmosWorldReplayArchive ToArchive()
        {
            return new AtmosWorldReplayArchive(Start, Recording, Start.ComputeStateHash(), Head.ComputeStateHash());
        }
    }

    /// <summary>
    ///     A divergence that <see cref="CheckRun.Locate" /> found.
    /// </summary>
    /// <param name="Position">
    ///     The first trail position that is different, the head, or the position of the command with a different
    ///     result.
    /// </param>
    /// <param name="Differences">The fields that are different, or empty for a command with a changed result.</param>
    /// <param name="Command">
    ///     The report of the replay when a solver command had a different result from the recorded call.
    ///     <see langword="null" /> for all other divergences.
    /// </param>
    private readonly record struct Divergence(
        AtmosTimelinePosition Position,
        IReadOnlyList<AtmosStateDifference> Differences,
        AtmosReplayCommandDivergedException? Command = null)
    {
        /// <summary>
        ///     Gives the failure message for the replay that <paramref name="replay" /> identifies.
        /// </summary>
        /// <remarks>
        ///     The message of the command exception contains the stage, the wire name, the two results, and the
        ///     position of the command.
        /// </remarks>
        public string Describe(string replay)
        {
            return Command is null
                ? replay + " gives a different state than the recorded run."
                : replay + " runs a solver command with another outcome than the recorded run. " + Command.Message;
        }

        public static Divergence Of(AtmosReplayCommandDivergedException command)
        {
            // No checkpoint of the recorded run is at an operation, so there is no state to compare.
            return new Divergence(command.Position, [], command);
        }
    }

    private sealed class CheckRun(
        Func<AtmosWorld> createWorld,
        Action<AtmosWorld, long>? script,
        int ticks,
        AtmosReplayCheckOptions options)
    {
        public AtmosWorld CreateWorld()
        {
            var world = createWorld() ??
                        throw new InvalidOperationException("The createWorld callback returned null.");

            if (world.IsRecording)
            {
                world.Dispose();
                throw new InvalidOperationException("The createWorld callback must return a world that is not recording.");
            }

            return world;
        }

        public RecordedRun Record(AtmosWorld world)
        {
            var start = world.CaptureCheckpoint();
            world.StartRecording(new AtmosRecordingOptions { HashInterval = options.HashInterval });
            var trail = new List<AtmosWorldCheckpoint>();
            for (long tick = 1; tick <= ticks; tick++)
            {
                RunTick(world, tick);

                // Recording takes its hash at the end of the same ticks, counted from where recording started. No host
                // edit is pending at the end of a tick, so this capture records nothing.
                if (IsTrailTick(tick))
                    trail.Add(world.CaptureCheckpoint());
            }

            var recording = world.StopRecording();
            return new RecordedRun(start, recording, trail, world.CaptureCheckpoint());
        }

        public AtmosReplayCheckFailure? CheckRecordReplay(AtmosWorld world, RecordedRun recorded)
        {
            if (Locate(world, recorded.Start, recorded.Recording, recorded) is not { } divergence)
                return null;

            return new AtmosReplayCheckFailure(
                AtmosReplayCheckKind.RecordReplay,
                divergence.Position,
                divergence.Differences,
                divergence.Describe("Replaying the recording from its start checkpoint"));
        }

        public AtmosReplayCheckFailure? CheckSync()
        {
            using var world = CreateWorld();
            long completed = 0;
            long nextSync = 0;
            while (completed < ticks)
            {
                if (completed < nextSync)
                {
                    RunTick(world, ++completed);
                    continue;
                }

                long first = completed + 1;
                int distance = (int)Math.Min(options.SyncDistance, ticks - completed);
                if (SyncTest(world, first, distance) is { } failure)
                    return failure;

                nextSync = completed + options.SyncInterval;
                completed += distance;
            }

            return null;
        }

        private AtmosReplayCheckFailure? SyncTest(AtmosWorld world, long first, int distance)
        {
            var origin = world.CaptureCheckpoint();
            var expected = new AtmosWorldCheckpoint[distance];
            for (int step = 0; step < distance; step++)
            {
                RunTick(world, first + step);
                expected[step] = world.CaptureCheckpoint();
            }

            world.RestoreCheckpoint(origin);
            for (int step = 0; step < distance; step++)
            {
                RunTick(world, first + step);
                var actual = world.CaptureCheckpoint();
                if (actual.ComputeStateHash() == expected[step].ComputeStateHash())
                    continue;

                return new AtmosReplayCheckFailure(
                    AtmosReplayCheckKind.SyncTest,
                    expected[step].Position,
                    expected[step].Diff(actual, options.MaxDifferences),
                    $"Running ticks {first} to {first + distance - 1} of the run again from a restored checkpoint " +
                    $"gives a different state at tick {first + step} of the run.");
            }

            return null;
        }

        public AtmosReplayCheckFailure? CheckSaveLoad(
            RecordedRun recorded,
            AtmosWorldReplayArchive archive,
            List<string> skipped)
        {
            using var file = new MemoryStream();
            try
            {
                NumosWorldReplaySerializer.Serialize(file, new NumosWorldReplayDocument(Metadata, archive));
            }
            catch (NotSupportedException exception)
            {
                skipped.Add($"{AtmosReplayCheckKind.SaveLoad}: {exception.Message}");
                return null;
            }

            file.Position = 0;
            AtmosWorldReplayArchive loaded;
            try
            {
                loaded = NumosWorldReplaySerializer.Deserialize(file).Replay;
            }
            catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
            {
                return SaveLoadFailure(
                    recorded.Start.Position,
                    [],
                    $"The replay file does not read back: {exception.Message}");
            }

            if (loaded.InitialCheckpoint.ComputeStateHash() != archive.InitialStateHash)
            {
                return SaveLoadFailure(
                    recorded.Start.Position,
                    recorded.Start.Diff(loaded.InitialCheckpoint, options.MaxDifferences),
                    "The start checkpoint reads back from the replay file with different state.");
            }

            if (loaded.HeadStateHash != archive.HeadStateHash)
            {
                return SaveLoadFailure(
                    recorded.Head.Position,
                    [],
                    "The head state hash reads back from the replay file with a different value.");
            }

            using var world = CreateWorld();
            try
            {
                // Restore replays the file through its head and compares the head hash. Unlike Import, it accepts the
                // custom solvers that createWorld registered.
                _ = AtmosWorldReplayTimeline.Restore(world, loaded);
                return null;
            }
            catch (Exception caught) when (ReplayFailure(caught) is InvalidDataException or
                                               AtmosReplayCommandDivergedException)
            {
                Exception exception = ReplayFailure(caught);
                // A replay with the hash trail finds the first divergence. When it finds no divergence, the error from
                // the restore is the only report.
                var divergence = Locate(world, loaded.InitialCheckpoint, loaded.Recording, recorded) ??
                                 (exception is AtmosReplayCommandDivergedException command
                                     ? Divergence.Of(command)
                                     : new Divergence(recorded.Head.Position, []));

                string message = divergence.Describe("Replaying the saved file in a fresh world");
                return SaveLoadFailure(
                    divergence.Position,
                    divergence.Differences,
                    divergence.Command is null ? message + " " + exception.Message : message);
            }
        }

        private static AtmosReplayCheckFailure SaveLoadFailure(
            AtmosTimelinePosition position,
            IReadOnlyList<AtmosStateDifference> differences,
            string message)
        {
            return new AtmosReplayCheckFailure(AtmosReplayCheckKind.SaveLoad, position, differences, message);
        }

        public AtmosReplayCheckFailure? CheckSecondWorld(RecordedRun recorded)
        {
            return RunAgain(recorded, AtmosReplayCheckKind.SecondWorld, "The second world");
        }

        public AtmosReplayCheckFailure? CheckWorkerCounts(RecordedRun recorded)
        {
            foreach (int workerCount in options.WorkerCounts)
            {
                using var scope = new AtmosWorkerCountScope(workerCount);
                string subject = workerCount == 1
                    ? "The world limited to 1 worker"
                    : $"The world limited to {workerCount} workers";

                if (RunAgain(recorded, AtmosReplayCheckKind.WorkerCount, subject) is { } failure)
                    return failure;
            }

            return null;
        }

        /// <summary>
        ///     Builds a new world, runs it like the recorded run, and compares it with the kept checkpoints. Each
        ///     failure message starts with <paramref name="subject" />, which identifies the world.
        /// </summary>
        private AtmosReplayCheckFailure? RunAgain(RecordedRun recorded, AtmosReplayCheckKind kind, string subject)
        {
            using var world = CreateWorld();
            var start = world.CaptureCheckpoint();
            if (start.ComputeStateHash() != recorded.Start.ComputeStateHash())
                return Failure(kind, recorded.Start, start, subject + " starts with a different state.");

            // Without recording, the operation sequence would not advance, and every position would differ.
            world.StartRecording();
            int trailIndex = 0;
            for (long tick = 1; tick <= ticks; tick++)
            {
                RunTick(world, tick);
                if (!IsTrailTick(tick))
                    continue;

                var expected = recorded.Trail[trailIndex++];
                var actual = world.CaptureCheckpoint();
                if (actual.ComputeStateHash() != expected.ComputeStateHash())
                    return Failure(kind, expected, actual, $"{subject} reaches a different state at tick {tick} of the run.");
            }

            world.StopRecording();
            var head = world.CaptureCheckpoint();
            return head.ComputeStateHash() == recorded.Head.ComputeStateHash()
                ? null
                : Failure(kind, recorded.Head, head, subject + " ends in a different state.");
        }

        private AtmosReplayCheckFailure Failure(
            AtmosReplayCheckKind kind,
            AtmosWorldCheckpoint expected,
            AtmosWorldCheckpoint actual,
            string message)
        {
            return new AtmosReplayCheckFailure(
                kind,
                expected.Position,
                expected.Diff(actual, options.MaxDifferences),
                message);
        }

        /// <summary>
        ///     Replays <paramref name="recording" /> in <paramref name="world" /> with its hash trail and finds the first
        ///     position that is different from the recorded run.
        /// </summary>
        /// <returns>
        ///     The first trail position that is different, a solver command with a changed result, or the head. It is
        ///     <see langword="null" /> when the replay agrees with the recorded run.
        /// </returns>
        private Divergence? Locate(
            AtmosWorld world,
            AtmosWorldCheckpoint start,
            AtmosWorldRecording recording,
            RecordedRun recorded)
        {
            try
            {
                world.ReplayTo(start, recording);
            }
            catch (Exception exception) when (ReplayFailure(exception) is AtmosReplayCommandDivergedException command)
            {
                return Divergence.Of(command);
            }
            catch (Exception exception) when (ReplayFailure(exception) is AtmosReplayDivergedException diverged)
            {
                // The replay restored the pre-call state when it stopped. The overload without a trail stops at the
                // position.
                // When a command reads unrecorded state, its result can change on this second run.
                try
                {
                    world.ReplayTo(start, recording.Operations, diverged.Position);
                }
                catch (Exception second) when (ReplayFailure(second) is AtmosReplayCommandDivergedException command)
                {
                    return Divergence.Of(command);
                }

                var replayed = world.CaptureCheckpoint();
                var expected = recorded.Trail.FirstOrDefault(checkpoint => checkpoint.Position == diverged.Position);
                return new Divergence(
                    diverged.Position,
                    expected?.Diff(replayed, options.MaxDifferences) ?? []);
            }

            var head = world.CaptureCheckpoint();
            if (head.ComputeStateHash() == recorded.Head.ComputeStateHash())
                return null;

            return new Divergence(recorded.Head.Position, recorded.Head.Diff(head, options.MaxDifferences));
        }

        /// <summary>
        ///     Gets the exception that failed a replay. When the restore of the pre-call state also throws,
        ///     <see cref="AtmosWorld.ReplayTo(AtmosWorldCheckpoint, AtmosWorldRecording)" /> throws an
        ///     <see cref="AggregateException" /> with the replay failure first.
        /// </summary>
        private static Exception ReplayFailure(Exception exception)
        {
            return exception is AggregateException { InnerExceptions.Count: > 0 } aggregate
                ? aggregate.InnerExceptions[0]
                : exception;
        }

        private bool IsTrailTick(long tick)
        {
            return options.HashInterval > 0 && tick % options.HashInterval == 0;
        }

        private void RunTick(AtmosWorld world, long tick)
        {
            script?.Invoke(world, tick);
            world.Tick();
        }
    }
}
