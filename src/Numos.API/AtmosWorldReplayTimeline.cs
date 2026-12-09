using System.Collections.ObjectModel;
using Numos.CoreSim.Replay;

namespace Numos.API;

/// <summary>
///     Records complete world history for deterministic seeking, verification, and branching.
/// </summary>
/// <remarks>
///     The timeline takes exclusive control of world recording. It starts recording when needed and adopts it when
///     already active. Do not start, stop, or resume recording directly on the world while a timeline is attached.
///     Seeking stops live recording and preserves the previous head until the caller returns to it or branches from
///     the cursor. The caller keeps ownership of the world and must keep it alive for the timeline's lifetime.
/// </remarks>
/// <example>
///     Observe live ticks before seeking, then either return to the saved head or branch from the selected position:
///     <code>
///     var timeline = new AtmosWorldReplayTimeline(world, checkpointSpacingSeconds: 2.5);
///     world.Tick();
///     timeline.ObserveLiveState();
/// 
///     timeline.SeekTick(timeline.Start.Tick);
///     timeline.ReturnToHead();
///     </code>
/// </example>
public sealed class AtmosWorldReplayTimeline
{
    private readonly ReadOnlyCollection<AtmosWorldReplayVerificationPoint> _checkpointView;
    private readonly List<AtmosWorldReplayVerificationPoint> _checkpoints = [];
    private readonly AtmosRecordingOptions? _recordingOptions;
    private readonly AtmosWorld _world;
    private AtmosWorldStateHash[] _committedHashes = [];
    private AtmosWorldRecordedOperation[] _committedPrefix = [];
    private AtmosWorldCheckpoint? _headCheckpoint;
    private AtmosWorldRecording? _history;

    // Live history for Operations. Recording only appends, and each append advances the operation sequence, so the
    // copy stays valid until the sequence moves or a branch replaces the prefix.
    private (ulong Sequence, IReadOnlyList<AtmosWorldRecordedOperation> Operations)? _liveOperations;

    /// <summary>
    ///     Starts inspection history at a world's current state.
    /// </summary>
    /// <param name="world">The world to observe; its lifetime remains owned by the caller.</param>
    /// <param name="checkpointSpacingSeconds">
    ///     Simulated seconds between automatic checkpoint samples, or <see langword="null" /> for
    ///     <see cref="DefaultCheckpointSpacingSeconds" />.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="world" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="checkpointSpacingSeconds" /> is not a positive finite number.
    /// </exception>
    /// <exception cref="ObjectDisposedException"><paramref name="world" /> has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world cannot start recording at its current execution state.
    /// </exception>
    public AtmosWorldReplayTimeline(AtmosWorld world, double? checkpointSpacingSeconds = null)
        : this(world, checkpointSpacingSeconds, null, true)
    {
    }

    /// <summary>
    ///     Starts inspection history at a world's current state and records with <paramref name="recordingOptions" />.
    /// </summary>
    /// <param name="world">The world to observe; its lifetime remains owned by the caller.</param>
    /// <param name="checkpointSpacingSeconds">
    ///     Simulated seconds between automatic checkpoint samples, or <see langword="null" /> for
    ///     <see cref="DefaultCheckpointSpacingSeconds" />.
    /// </param>
    /// <param name="recordingOptions">
    ///     Options for every recording the timeline starts. A nonzero <see cref="AtmosRecordingOptions.HashInterval" />
    ///     puts state hashes into the archives that <see cref="CaptureReplay" /> returns.
    /// </param>
    /// <remarks>
    ///     If the world already records, the timeline adopts that recording with its own options.
    ///     <paramref name="recordingOptions" /> then applies to the recordings the timeline starts later, such as the
    ///     branch that <see cref="SimulateFromHere" /> starts. A branch counts hash ticks from the branch position.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="world" /> or <paramref name="recordingOptions" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="checkpointSpacingSeconds" /> is not a positive finite number.
    /// </exception>
    /// <exception cref="ObjectDisposedException"><paramref name="world" /> has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The world cannot start recording at its current execution state.
    /// </exception>
    public AtmosWorldReplayTimeline(
        AtmosWorld world,
        double? checkpointSpacingSeconds,
        AtmosRecordingOptions recordingOptions)
        : this(
            world,
            checkpointSpacingSeconds,
            recordingOptions ?? throw new ArgumentNullException(nameof(recordingOptions)),
            true)
    {
    }

    private AtmosWorldReplayTimeline(
        AtmosWorld world,
        double? checkpointSpacingSeconds,
        AtmosRecordingOptions? recordingOptions,
        bool initializeLive)
    {
        ArgumentNullException.ThrowIfNull(world);
        double spacing = checkpointSpacingSeconds ?? DefaultCheckpointSpacingSeconds;
        if (!double.IsFinite(spacing) || spacing <= 0d)
            throw new ArgumentOutOfRangeException(nameof(checkpointSpacingSeconds));

        _world = world;
        _recordingOptions = recordingOptions;
        CheckpointSpacingSeconds = spacing;
        _checkpointView = _checkpoints.AsReadOnly();
        if (!initializeLive)
            return;

        if (!world.IsRecording)
            StartRecording();

        AddCheckpoint();
    }

    /// <summary>
    ///     The checkpoint spacing, in simulated seconds, used when the caller passes no spacing.
    /// </summary>
    public const double DefaultCheckpointSpacingSeconds = 2.5;

    /// <summary>
    ///     Gets the simulated seconds between automatic checkpoint samples.
    /// </summary>
    /// <remarks>
    ///     A sample is due when <see cref="AtmosWorld.SimulatedTime" /> reaches the next multiple of this spacing after
    ///     the newest checkpoint.
    /// </remarks>
    public double CheckpointSpacingSeconds { get; }

    /// <summary>
    ///     Gets the first inspectable position.
    /// </summary>
    public AtmosTimelinePosition Start => _checkpoints[0].Checkpoint.Position;

    /// <summary>
    ///     Gets the newest retained position.
    /// </summary>
    public AtmosTimelinePosition Head => IsInspecting ? _history!.Head : _world.TimelinePosition;

    /// <summary>
    ///     Gets the current inspection cursor or live position.
    /// </summary>
    public AtmosTimelinePosition Position => _world.TimelinePosition;

    /// <summary>
    ///     Gets whether the world is currently inspecting retained history.
    /// </summary>
    public bool IsInspecting { get; private set; }

    /// <summary>
    ///     Gets whether the current inspection session came from a portable archive.
    /// </summary>
    public bool IsImported { get; private set; }

    /// <summary>
    ///     Gets diagnostics from the last successful seek.
    /// </summary>
    public AtmosWorldReplayResult? LastReplay { get; private set; }

    /// <summary>
    ///     Gets <see langword="true" /> if the world hash after the last seek agrees with the digest of the kept
    ///     checkpoint at the target. It is <see langword="null" /> when the target is between kept checkpoints.
    /// </summary>
    /// <remarks>
    ///     A seek onto a kept checkpoint restores that checkpoint. Then the seek compares the world hash with
    ///     <see cref="AtmosWorldReplayVerificationPoint.Hash" />, which is the digest of that checkpoint. As a result,
    ///     the value is <see langword="true" /> unless the restore is defective. No seek replays onto a stored hash, so
    ///     this value does not find a replay that does not agree with the recording. To do a check of a replay, record
    ///     with a nonzero <see cref="AtmosRecordingOptions.HashInterval" />. Then give that recording to
    ///     <see cref="AtmosWorld.ReplayTo(AtmosWorldCheckpoint, AtmosWorldRecording)" />.
    /// </remarks>
    public bool? IsVerified { get; private set; }

    /// <summary>
    ///     Gets retained runtime verification checkpoints.
    /// </summary>
    public IReadOnlyList<AtmosWorldReplayVerificationPoint> Checkpoints => _checkpointView;

    /// <summary>
    ///     Gets complete globally ordered history, including an imported or retained prefix.
    /// </summary>
    public IReadOnlyList<AtmosWorldRecordedOperation> Operations => IsInspecting ? _history!.Operations : LiveOperations();

    /// <summary>
    ///     Converts a completed tick to atmospheric time, in seconds.
    /// </summary>
    /// <param name="tick">The completed tick to convert.</param>
    /// <returns>The simulated time at <paramref name="tick" />.</returns>
    /// <remarks>
    ///     The tick rate is fixed for the whole timeline, so the result is <paramref name="tick" /> divided by the
    ///     tick rate of the start checkpoint. It equals <see cref="AtmosWorld.SimulatedTime" /> when the world stood at
    ///     that tick.
    /// </remarks>
    public double TimeAt(ulong tick)
    {
        return (double)tick / _checkpoints[0].Checkpoint.TickRate;
    }

    private static double CheckpointTime(AtmosWorldCheckpoint checkpoint)
    {
        return (double)checkpoint.Position.Tick / checkpoint.TickRate;
    }

    private static ulong FirstTickAtOrAfter(double time, int tickRate, ulong minimumTick)
    {
        double ticks = Math.Ceiling(time * tickRate - BoundaryTolerance);
        return Math.Max((ulong)Math.Max(0d, ticks), minimumTick);
    }

    private static double NextBoundary(double time, double spacing)
    {
        return (Math.Floor(time / spacing + BoundaryTolerance) + 1d) * spacing;
    }

    private const double BoundaryTolerance = 1e-9;

    /// <summary>
    ///     Restores, verifies, and indexes a portable archive in an existing idle world.
    /// </summary>
    /// <param name="world">The world that receives reconstructed state.</param>
    /// <param name="archive">The portable world archive to import.</param>
    /// <param name="checkpointSpacingSeconds">
    ///     Simulated seconds between runtime scrub checkpoints, or <see langword="null" /> for
    ///     <see cref="DefaultCheckpointSpacingSeconds" />.
    /// </param>
    /// <param name="progress">Optional progress receiver invoked between reconstruction intervals.</param>
    /// <param name="cancellationToken">Cancellation observed between reconstruction intervals.</param>
    /// <returns>A read-only imported timeline positioned at its initial state.</returns>
    /// <remarks>
    ///     <para>
    ///         Import reconstructs the archive through its head to verify the final digest. It then restores the
    ///         initial checkpoint. Import reports progress and checks for cancellation between checkpoint intervals. If
    ///         the caller cancels reconstruction, the supplied world stays at its most recently reconstructed position.
    ///     </para>
    ///     <para>
    ///         A portable archive can use custom solvers that <see cref="AtmosSolverCatalog" /> holds. The restore
    ///         creates them in <paramref name="world" />, which needs no registration of its own.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="checkpointSpacingSeconds" /> is not a positive finite number.
    /// </exception>
    /// <exception cref="InvalidOperationException"><paramref name="world" /> is recording.</exception>
    /// <exception cref="InvalidDataException">A reference digest does not match reconstructed state.</exception>
    /// <exception cref="NotSupportedException">
    ///     <paramref name="archive" /> contains host-defined solver state (see
    ///     <see cref="AtmosWorldReplayArchive.UnsupportedFeatures" />).
    /// </exception>
    /// <exception cref="ObjectDisposedException"><paramref name="world" /> has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> requests cancellation.</exception>
    /// <exception cref="AggregateException">
    ///     A replay step failed, and the restore of the state before that step threw too. The replay failure comes
    ///     first, then the restore failure. An <see cref="IAtmosWorldSolver.OnRestored" /> hook that throws on every
    ///     restore causes this.
    /// </exception>
    public static AtmosWorldReplayTimeline Import(
        AtmosWorld world,
        AtmosWorldReplayArchive archive,
        double? checkpointSpacingSeconds = null,
        IProgress<AtmosWorldReplayIndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RestoreCore(world, archive, checkpointSpacingSeconds, progress, cancellationToken, true);
    }

    /// <summary>
    ///     Restores, verifies, and indexes detached in-memory history in a compatible idle world.
    /// </summary>
    /// <param name="world">The compatible world that receives reconstructed state.</param>
    /// <param name="archive">Detached history captured from this world or another compatible host.</param>
    /// <param name="checkpointSpacingSeconds">
    ///     Simulated seconds between runtime scrub checkpoints, or <see langword="null" /> for
    ///     <see cref="DefaultCheckpointSpacingSeconds" />.
    /// </param>
    /// <param name="progress">Optional progress receiver invoked between reconstruction intervals.</param>
    /// <param name="cancellationToken">Cancellation observed between reconstruction intervals.</param>
    /// <returns>A read-only restored timeline positioned at its initial state.</returns>
    /// <remarks>
    ///     Unlike <see cref="Import" />, this method does not require a portable archive. Host-registered custom
    ///     solvers and their delegates must already be attached to the supplied world. Catalog solvers need no
    ///     registration, because the restore creates them. Use this method for histories retained inside one host
    ///     process. Use <see cref="Import" /> for standalone replay files.
    /// </remarks>
    /// <example>
    ///     Restore a branch captured earlier in the same host, then inspect its fork:
    ///     <code>
    ///     AtmosWorldReplayArchive branch = timeline.CaptureReplay();
    ///     if (world.IsRecording)
    ///         world.StopRecording();
    /// 
    ///     timeline = AtmosWorldReplayTimeline.Restore(world, branch);
    ///     timeline.SeekTick(forkTick);
    ///     </code>
    /// </example>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="checkpointSpacingSeconds" /> is not a positive finite number.
    /// </exception>
    /// <exception cref="ArgumentException">The archive is incompatible with the supplied world.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="world" /> is recording.</exception>
    /// <exception cref="InvalidDataException">A reference digest does not match reconstructed state.</exception>
    /// <exception cref="ObjectDisposedException"><paramref name="world" /> has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken" /> requests cancellation.</exception>
    /// <exception cref="AggregateException">
    ///     A replay step failed, and the restore of the state before that step threw too. The replay failure comes
    ///     first, then the restore failure. An <see cref="IAtmosWorldSolver.OnRestored" /> hook that throws on every
    ///     restore causes this.
    /// </exception>
    public static AtmosWorldReplayTimeline Restore(
        AtmosWorld world,
        AtmosWorldReplayArchive archive,
        double? checkpointSpacingSeconds = null,
        IProgress<AtmosWorldReplayIndexProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return RestoreCore(world, archive, checkpointSpacingSeconds, progress, cancellationToken, false);
    }

    private static AtmosWorldReplayTimeline RestoreCore(
        AtmosWorld world,
        AtmosWorldReplayArchive archive,
        double? checkpointSpacingSeconds,
        IProgress<AtmosWorldReplayIndexProgress>? progress,
        CancellationToken cancellationToken,
        bool requirePortable)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(archive);
        if (requirePortable)
            archive.EnsurePortable();

        if (world.IsRecording)
            throw new InvalidOperationException("Stop recording before restoring a world replay archive.");

        var timeline = new AtmosWorldReplayTimeline(world, checkpointSpacingSeconds, null, false);
        var initial = archive.InitialCheckpoint;
        if (initial.ComputeStateHash() != archive.InitialStateHash)
            throw new InvalidDataException("The replay's initial world checkpoint does not match its reference digest.");

        world.RestoreCheckpoint(initial);
        timeline._checkpoints.Add(new AtmosWorldReplayVerificationPoint(initial, archive.InitialStateHash));
        ulong totalTicks = archive.Recording.Head.Tick - archive.Recording.Start.Tick;
        var source = initial;
        int tickRate = initial.TickRate;
        double spacing = timeline.CheckpointSpacingSeconds;
        ulong tick = initial.Position.Tick;
        while (true)
        {
            double boundary = NextBoundary((double)tick / tickRate, spacing);
            tick = FirstTickAtOrAfter(boundary, tickRate, tick + 1);
            if (tick >= archive.Recording.Head.Tick)
                break;

            cancellationToken.ThrowIfCancellationRequested();
            var target = PositionBeforeOperationsAtTick(initial.Position, archive.Recording.Operations, tick);
            world.ReplayRecordingTo(source, archive.Recording, target);
            source = world.CaptureCheckpoint();
            timeline._checkpoints.Add(new AtmosWorldReplayVerificationPoint(source, source.ComputeStateHash()));
            progress?.Report(new AtmosWorldReplayIndexProgress(tick - initial.Position.Tick, totalTicks));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var finalReplay = world.ReplayRecordingTo(source, archive.Recording, archive.Recording.Head);
        timeline._headCheckpoint = world.CaptureCheckpoint();
        var finalHash = timeline._headCheckpoint.ComputeStateHash();
        if (finalHash != archive.HeadStateHash)
            throw new InvalidDataException("The world replay diverged from its final reference digest.");

        if (timeline._checkpoints[^1].Checkpoint.Position != timeline._headCheckpoint.Position)
            timeline._checkpoints.Add(new AtmosWorldReplayVerificationPoint(timeline._headCheckpoint, finalHash));

        world.RestoreCheckpoint(initial);
        timeline._history = archive.Recording;
        timeline._committedPrefix = archive.Recording.Operations.ToArray();
        timeline._committedHashes = archive.Recording.Hashes.ToArray();
        timeline.IsImported = true;
        timeline.IsInspecting = true;
        timeline.IsVerified = true;
        timeline.LastReplay = finalReplay;
        progress?.Report(new AtmosWorldReplayIndexProgress(totalTicks, totalTicks));
        return timeline;
    }

    /// <summary>
    ///     Captures the retained timeline through its live or preserved head.
    /// </summary>
    /// <returns>A detached complete world replay archive.</returns>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The observed world's recording state was changed outside this timeline, or a world tick is executing.
    /// </exception>
    public AtmosWorldReplayArchive CaptureReplay()
    {
        var head = IsInspecting ? _headCheckpoint! : _world.CaptureCheckpoint();
        return CreateArchive(head);
    }

    /// <summary>
    ///     Captures retained history through the current inspection position.
    /// </summary>
    /// <returns>A detached archive whose head is the current world position.</returns>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">A world tick is executing.</exception>
    public AtmosWorldReplayArchive CaptureReplayThroughCurrentPosition()
    {
        return CreateArchive(_world.CaptureCheckpoint());
    }

    /// <summary>
    ///     Samples a checkpoint when simulated time has crossed the next multiple of the checkpoint spacing.
    /// </summary>
    /// <remarks>This method has no effect while the timeline is inspecting retained history.</remarks>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">A world tick is executing.</exception>
    public void ObserveLiveState()
    {
        if (IsInspecting)
            return;

        double next = NextBoundary(CheckpointTime(_checkpoints[^1].Checkpoint), CheckpointSpacingSeconds);
        if (_world.SimulatedTime >= next - BoundaryTolerance)
            AddCheckpoint();
    }

    /// <summary>
    ///     Reconstructs the state right after <paramref name="tick" /> completed, before any operation recorded at that
    ///     boundary.
    /// </summary>
    /// <param name="tick">Completed tick to reconstruct.</param>
    /// <returns>Diagnostics for the reconstruction.</returns>
    /// <remarks>
    ///     A seek that lands at or after the current inspection position, and no earlier than the nearest retained
    ///     checkpoint, continues from the current state instead of restoring that checkpoint. Stepping forward one tick
    ///     at a time therefore simulates one tick per step. This assumes the host has not mutated the world outside
    ///     recorded history while inspecting.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="tick" /> is outside retained history.</exception>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The observed world's recording state was changed outside this timeline, or replay cannot begin.
    /// </exception>
    /// <exception cref="AggregateException">
    ///     The replay failed, and the restore of the state before the seek threw too. The replay failure comes first,
    ///     then the restore failure. An <see cref="IAtmosWorldSolver.OnRestored" /> hook that throws on every restore
    ///     causes this.
    /// </exception>
    public AtmosWorldReplayResult SeekTick(ulong tick)
    {
        if (tick < Start.Tick || tick > Head.Tick)
            throw new ArgumentOutOfRangeException(nameof(tick));

        bool wasInspecting = IsInspecting;
        BeginInspection();
        return SeekCore(PositionBeforeOperationsAtTick(Start, _history!.Operations, tick), wasInspecting);
    }

    /// <summary>
    ///     Selects an exact operation or checkpoint position while preserving the recorded future.
    /// </summary>
    /// <param name="target">Exact tick and operation sequence to reconstruct.</param>
    /// <returns>Diagnostics for the reconstruction.</returns>
    /// <remarks>
    ///     Like <see cref="SeekTick" />, a seek that lands at or after the current inspection position, and no earlier
    ///     than the nearest retained checkpoint, continues from the current state instead of restoring that checkpoint.
    ///     This assumes the host has not mutated the world outside recorded history while inspecting.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="target" /> is outside retained history.</exception>
    /// <exception cref="ArgumentException">
    ///     The tick and operation sequence do not form a position contained in the retained history.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The observed world's recording state was changed outside this timeline, or replay cannot begin.
    /// </exception>
    /// <exception cref="AggregateException">
    ///     The replay failed, and the restore of the state before the seek threw too. The replay failure comes first,
    ///     then the restore failure. An <see cref="IAtmosWorldSolver.OnRestored" /> hook that throws on every restore
    ///     causes this.
    /// </exception>
    public AtmosWorldReplayResult SeekPosition(AtmosTimelinePosition target)
    {
        if (target.Tick < Start.Tick ||
            target.Tick > Head.Tick ||
            target.OperationSequence < Start.OperationSequence ||
            target.OperationSequence > Head.OperationSequence)
            throw new ArgumentOutOfRangeException(nameof(target));

        bool wasInspecting = IsInspecting;
        BeginInspection();
        return SeekCore(target, wasInspecting);
    }

    private AtmosWorldReplayResult SeekCore(AtmosTimelinePosition target, bool wasInspecting)
    {
        var source = _checkpoints[LastCheckpointNotAfter(target)];
        var current = Position;

        // While inspecting, the world sits on a position of the retained history. Moving forward from it is cheaper
        // than restoring whenever it is already past the nearest checkpoint. A live world was at head until
        // BeginInspection, and only the restore path can move backward from there.
        if (!wasInspecting || !IsNotAfter(current, target) || !IsNotAfter(source.Checkpoint.Position, current))
            LastReplay = _world.ReplayRecordingTo(source.Checkpoint, _history!, target);
        else if (current == target)
            LastReplay = new AtmosWorldReplayResult(current, current, 0, TimeSpan.Zero);
        else
            LastReplay = _world.ReplayRecordingForward(_history!, target);

        var reference = source.Checkpoint.Position == target ? source : null;
        IsVerified = reference == null ? null : _world.ComputeStateHash() == reference.Hash;
        return LastReplay.Value;
    }

    /// <summary>
    ///     Restores the preserved head.
    /// </summary>
    /// <remarks>
    ///     A live timeline resumes world recording and leaves inspection mode. An imported or restored timeline stays in
    ///     read-only inspection until <see cref="SimulateFromHere" /> branches from it. This method does nothing while
    ///     the timeline is already live.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    public void ReturnToHead()
    {
        if (!IsInspecting)
            return;

        _world.RestoreCheckpoint(_headCheckpoint!);
        if (IsImported)
        {
            IsVerified = true;
            return;
        }

        _world.ResumeRecordingAt(_headCheckpoint!);
        IsInspecting = false;
        IsVerified = true;
    }

    /// <summary>
    ///     Discards retained history after the selected position and resumes live world recording there.
    /// </summary>
    /// <remarks>This method has no effect while the timeline is already live.</remarks>
    /// <exception cref="ObjectDisposedException">The observed world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The world cannot start recording at the selected position.</exception>
    public void SimulateFromHere()
    {
        if (!IsInspecting)
            return;

        var position = Position;
        var prefix = ReplayHistory.TakeThrough(_history!.Operations, position.OperationSequence);
        var hashes = _history.Hashes.Where(hash => !IsAfter(hash.Position, position)).ToArray();

        // Before any field changes, so a world that refuses to record leaves the timeline inspecting as it was.
        StartRecording();
        _committedPrefix = prefix;
        _committedHashes = hashes;
        _checkpoints.RemoveAll(point => IsAfter(point.Checkpoint.Position, position));
        if (_checkpoints[^1].Checkpoint.Position != position)
            AddCheckpoint();

        _history = null;
        _liveOperations = null;
        _headCheckpoint = null;
        IsImported = false;
        LastReplay = null;
        IsInspecting = false;
        IsVerified = true;
    }

    private AtmosWorldReplayArchive CreateArchive(AtmosWorldCheckpoint head)
    {
        var initial = _checkpoints[0].Checkpoint;
        var operations = ReplayHistory.Slice(
            Operations,
            initial.Position.OperationSequence,
            head.Position.OperationSequence);

        var hashes = (IsInspecting ? _history!.Hashes : CombineHashes(_committedHashes, _world.CopyRecordedHashes()))
            .Where(hash => IsAfter(hash.Position, initial.Position) && !IsAfter(hash.Position, head.Position))
            .ToArray();

        var recording = AtmosWorldRecording.Adopt(initial.Position, head.Position, operations, hashes);
        return new AtmosWorldReplayArchive(initial, recording, initial.ComputeStateHash(), head.ComputeStateHash());
    }

    private void StartRecording()
    {
        if (_recordingOptions == null)
            _world.StartRecording();
        else
            _world.StartRecording(_recordingOptions);
    }

    private void BeginInspection()
    {
        if (IsInspecting)
            return;

        var tail = _world.StopRecording(out var head);
        _history = AtmosWorldRecording.Adopt(
            Start,
            tail.Head,
            CombineOperations(_committedPrefix, tail.Operations),
            CombineHashes(_committedHashes, tail.Hashes));
        _headCheckpoint = head;
        if (_checkpoints[^1].Checkpoint.Position != head.Position)
            _checkpoints.Add(new AtmosWorldReplayVerificationPoint(head, head.ComputeStateHash()));

        IsInspecting = true;
    }

    private void AddCheckpoint()
    {
        var checkpoint = _world.CaptureCheckpoint();
        _checkpoints.Add(new AtmosWorldReplayVerificationPoint(checkpoint, checkpoint.ComputeStateHash()));
    }

    private IReadOnlyList<AtmosWorldRecordedOperation> LiveOperations()
    {
        ulong sequence = _world.TimelinePosition.OperationSequence;
        if (_liveOperations is not { } live || live.Sequence != sequence)
        {
            var combined = CombineOperations(_committedPrefix, _world.CaptureRecording().Operations);
            live = (sequence, Array.AsReadOnly(combined));
            _liveOperations = live;
        }

        return live.Operations;
    }

    // Retained checkpoints only move forward in both tick and sequence, so the ones not after the target form a
    // prefix. The first checkpoint is the timeline start, which every valid target follows.
    private int LastCheckpointNotAfter(AtmosTimelinePosition target)
    {
        int low = 0;
        int high = _checkpoints.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (IsNotAfter(_checkpoints[middle].Checkpoint.Position, target))
                low = middle + 1;
            else
                high = middle;
        }

        return low - 1;
    }

    private static AtmosTimelinePosition PositionBeforeOperationsAtTick(
        AtmosTimelinePosition start,
        IReadOnlyList<AtmosWorldRecordedOperation> operations,
        ulong tick)
    {
        ulong sequence = start.OperationSequence;
        foreach (var operation in operations)
        {
            if (operation.AfterTick >= tick)
                break;

            sequence = operation.Sequence;
        }

        return new AtmosTimelinePosition(tick, sequence);
    }

    private static AtmosWorldRecordedOperation[] CombineOperations(
        IReadOnlyList<AtmosWorldRecordedOperation> prefix,
        IReadOnlyList<AtmosWorldRecordedOperation> tail)
    {
        var combined = new AtmosWorldRecordedOperation[prefix.Count + tail.Count];
        for (int index = 0; index < prefix.Count; index++)
            combined[index] = prefix[index];

        for (int index = 0; index < tail.Count; index++)
            combined[prefix.Count + index] = tail[index];

        return combined;
    }

    private static AtmosWorldStateHash[] CombineHashes(
        IReadOnlyList<AtmosWorldStateHash> prefix,
        IReadOnlyList<AtmosWorldStateHash> tail)
    {
        // The prefix ends at or before the branch position, and the timeline started the tail's recording there.
        return prefix.Concat(tail).ToArray();
    }

    private static bool IsNotAfter(AtmosTimelinePosition candidate, AtmosTimelinePosition position)
    {
        return candidate.Tick <= position.Tick && candidate.OperationSequence <= position.OperationSequence;
    }

    private static bool IsAfter(AtmosTimelinePosition candidate, AtmosTimelinePosition position)
    {
        return candidate.Tick > position.Tick ||
               candidate.Tick == position.Tick && candidate.OperationSequence > position.OperationSequence;
    }
}

/// <summary>
///     Holds a kept checkpoint of the full world and its digest.
/// </summary>
/// <param name="Checkpoint">The immutable continuation state of the full world.</param>
/// <param name="Hash">
///     The digest of <paramref name="Checkpoint" />. The timeline calculates it one time, when it keeps the checkpoint.
///     Thus, readers do not calculate the digest of the checkpoint again.
/// </param>
public sealed record AtmosWorldReplayVerificationPoint(
    AtmosWorldCheckpoint Checkpoint,
    AtmosWorldStateHash Hash);