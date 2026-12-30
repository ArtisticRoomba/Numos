using System.Collections.Immutable;
using System.Diagnostics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.Workbench;

public sealed partial class WorkbenchHost
{
    private const double RealtimeWindowSeconds = 0.5;
    private const double GasTotalIntervalSeconds = 0.5;

    private string? _busyLabel;
    private double? _busyProgress;
    private FrameCache _cache = new();
    private long _frameSequence;
    private double _realtimeFactor;
    private long _windowTick;
    private long _windowTimestamp;

    private void PublishSolverPosition(AtmosWorldStageBoundary? last, bool inFlight)
    {
        _solverPipeline = last is { } boundary
            ? new WorkbenchSolverPipelinePosition(
                boundary.Tick, boundary.StageNames, boundary.CompletedStageIndex, inFlight)
            {
                StageScheduled = boundary.CaptureScheduledStages(inFlight)
            }
            : null;

        // Several stages can change mixtures or the next tick's schedule at the same completed tick count.
        _cache.MixtureKey = null;
        _cache.GasTotalTimestamp = null;
        _cache.DefinitionRevision = long.MinValue;
        Interlocked.Exchange(ref _frameRequested, 1);
        PublishIfRequested();
    }

    private void PublishIfRequested()
    {
        if (Interlocked.Exchange(ref _frameRequested, 0) == 0)
            return;

        var fields = (AtmosChunkSnapshotFields)Volatile.Read(ref _requestedFields);
        bool gasTotals = Volatile.Read(ref _requestedGasTotals);
        Interlocked.Exchange(ref _frame, BuildFrame(fields, gasTotals));
    }

    private void BeginBusy(string label)
    {
        _busyLabel = label;
        _busyProgress = null;
        PublishBusyIfRequested();
    }

    private void EndBusy()
    {
        _busyLabel = null;
        _busyProgress = null;
    }

    private void ReportProgress(double fraction)
    {
        // Only the host thread owns the busy state. A job that reports from a worker thread just loses the update.
        if (Thread.CurrentThread != _thread || _busyLabel == null)
            return;

        _busyProgress = double.IsFinite(fraction) ? Math.Clamp(fraction, 0d, 1d) : null;
        PublishBusyIfRequested();
    }

    /// <summary>
    ///     Republishes the last frame with the busy state, because a full frame cannot be built while a job holds the
    ///     session.
    /// </summary>
    private void PublishBusyIfRequested()
    {
        if (Interlocked.Exchange(ref _frameRequested, 0) == 0)
            return;

        var busy = Frame with
        {
            Sequence = ++_frameSequence,
            RunState = WorkbenchRunState.Busy,
            BusyLabel = _busyLabel,
            BusyProgress = _busyProgress
        };

        Interlocked.Exchange(ref _frame, busy);
    }

    private void ResetRealtimeWindow()
    {
        _realtimeFactor = 0d;
        _windowTimestamp = Stopwatch.GetTimestamp();
        _windowTick = _session.World?.TickCount ?? 0;
    }

    private void MeasureRealtime(AtmosWorld world, long now)
    {
        double wall = Stopwatch.GetElapsedTime(_windowTimestamp, now).TotalSeconds;
        if (wall < RealtimeWindowSeconds)
            return;

        // A playback seek can move backwards, which reads as no progress.
        double simulated = Math.Max(0L, world.TickCount - _windowTick) / (double)world.TickRate;
        _realtimeFactor = simulated / wall;
        _windowTimestamp = now;
        _windowTick = world.TickCount;
    }

    private WorkbenchFrame BuildFrame(AtmosChunkSnapshotFields fields, bool gasTotals)
    {
        var session = _session;
        var world = session.World;
        (var state, string? label, double? progress) = GetRunState();
        if (world == null)
        {
            return new WorkbenchFrame
            {
                Sequence = ++_frameSequence,
                ProjectEpoch = ProjectEpoch,
                HasProject = false,
                ProjectName = null,
                RunState = state,
                BusyLabel = label,
                BusyProgress = progress,
                TickCount = 0,
                SimulatedTime = 0d,
                TickRate = 0,
                RealtimeFactor = 0d,
                ActiveSimulationId = null,
                SimulationCollectionRevision = -1,
                LinkSetRevision = -1,
                TopologyVersion = 0,
                ActiveLinkCount = 0,
                TimelineRevision = session.TimelineRevision,
                DefinitionRevision = session.DefinitionRevision,
                SnapshotFields = fields,
                Simulations = [],
                LinkSets = [],
                SolverSteps = [],
                Gases = [],
                Reactions = [],
                Mixtures = [],
                ConfigSnapshot = null,
                Config = null,
                Timeline = null
            };
        }

        var cache = _cache;
        if (cache.TimelineRevision != session.TimelineRevision)
        {
            // A timeline move restores chunks, so a version the cache holds no longer proves the data matches.
            cache.TimelineRevision = session.TimelineRevision;
            cache.ResetWorldState();
        }

        if (cache.DefinitionRevision != session.DefinitionRevision)
        {
            cache.DefinitionRevision = session.DefinitionRevision;
            cache.SolverSteps = world.Solvers.Steps;
        }

        var configSnapshot = world.Config;
        if (!ReferenceEquals(configSnapshot, cache.ConfigSnapshot))
        {
            cache.ConfigSnapshot = configSnapshot;
            cache.MixtureKey = null;
            cache.Config = new AtmosConfig(configSnapshot);
            cache.Gases = configSnapshot.GasRegistry.ToArray();
            cache.Reactions = ReactionDefinitions.FromConfig(cache.Config);
        }

        if (world.TryGetLinkSets(cache.LinkSetRevision, out long linkRevision, out AtmosWorldLinkSetSnapshot[] links))
        {
            cache.LinkSetRevision = linkRevision;
            cache.LinkSets = links;
        }

        var mixtureKey = (world.TickCount, session.TimelineRevision, session.MixtureRevision);
        if (cache.MixtureKey != mixtureKey)
        {
            cache.MixtureKey = mixtureKey;
            cache.Mixtures = session.GetMixtures();
        }

        return new WorkbenchFrame
        {
            Sequence = ++_frameSequence,
            ProjectEpoch = ProjectEpoch,
            HasProject = true,
            ProjectName = session.ProjectName,
            RunState = state,
            BusyLabel = label,
            BusyProgress = progress,
            TickCount = world.TickCount,
            SimulatedTime = world.SimulatedTime,
            TickRate = world.TickRate,
            RealtimeFactor = _running ? _realtimeFactor : 0d,
            ActiveSimulationId = session.ActiveSimulationId,
            SimulationCollectionRevision = BuildSimulations(world, fields, gasTotals),
            LinkSetRevision = cache.LinkSetRevision,
            TopologyVersion = world.TopologyVersion,
            ActiveLinkCount = world.ActiveLinkCount,
            TimelineRevision = session.TimelineRevision,
            DefinitionRevision = session.DefinitionRevision,
            SnapshotFields = fields,
            Simulations = cache.SimulationFrames,
            LinkSets = cache.LinkSets,
            SolverSteps = cache.SolverSteps,
            SolverPipeline = _solverPipeline,
            Gases = cache.Gases,
            Reactions = cache.Reactions,
            Mixtures = cache.Mixtures,
            MixturePageCount = world.GasMixturePageCount,
            ConfigSnapshot = configSnapshot,
            Config = cache.Config,
            Timeline = BuildTimeline()
        };
    }

    private (WorkbenchRunState State, string? Label, double? Progress) GetRunState()
    {
        if (_busyLabel != null)
            return (WorkbenchRunState.Busy, _busyLabel, _busyProgress);

        if (_advance is { } job)
            return (WorkbenchRunState.Busy, AdvanceJobLabel, (double)job.Done / job.Total);

        return (_running ? WorkbenchRunState.Running : WorkbenchRunState.Paused, null, null);
    }

    /// <summary>
    ///     Refreshes <see cref="FrameCache.SimulationFrames" /> and returns the simulation collection revision.
    /// </summary>
    private long BuildSimulations(AtmosWorld world, AtmosChunkSnapshotFields fields, bool gasTotals)
    {
        var cache = _cache;
        if (world.TryGetSimulations(cache.SimulationRevision, out long revision, out AtmosSimulation[] simulations))
        {
            cache.SimulationRevision = revision;
            cache.SimulationObjects = simulations;
            HashSet<AtmosSimulationId> live = simulations.Select(static simulation => simulation.Id).ToHashSet();
            foreach (var stale in cache.Simulations.Keys.Where(id => !live.Contains(id)).ToArray())
                cache.Simulations.Remove(stale);

            foreach (var stale in cache.GasTotals.Keys.Where(id => !live.Contains(id)).ToArray())
                cache.GasTotals.Remove(stale);
        }

        bool gasTotalsDue = false;
        if (!gasTotals)
        {
            cache.GasTotals.Clear();
            cache.GasTotalTimestamp = null;
        }
        else
        {
            long now = _clock();
            gasTotalsDue = cache.GasTotalTimestamp is not { } last ||
                           now - last >= (long)(GasTotalIntervalSeconds * Stopwatch.Frequency);

            if (gasTotalsDue)
                cache.GasTotalTimestamp = now;
        }

        IReadOnlyList<WorkbenchSimulationFrame> previous = cache.SimulationFrames;
        var frames = new WorkbenchSimulationFrame[cache.SimulationObjects.Length];
        bool reused = previous.Count == frames.Length;
        for (int index = 0; index < frames.Length; index++)
        {
            var simulation = cache.SimulationObjects[index];
            // A simulation with no total yet sums at once, so a new one does not wait for the interval.
            bool sumGas = gasTotals && (gasTotalsDue || !cache.GasTotals.ContainsKey(simulation.Id));
            frames[index] = BuildSimulation(simulation, fields, gasTotals, sumGas);
            reused = reused && ReferenceEquals(frames[index], previous[index]);
        }

        if (!reused)
            cache.SimulationFrames = frames;

        return revision;
    }

    private WorkbenchSimulationFrame BuildSimulation(
        AtmosSimulation simulation,
        AtmosChunkSnapshotFields fields,
        bool gasTotals,
        bool sumGas)
    {
        if (!_cache.Simulations.TryGetValue(simulation.Id, out var cache) ||
            !ReferenceEquals(cache.Simulation, simulation))
        {
            cache = new SimulationCache(simulation);
            _cache.Simulations[simulation.Id] = cache;
        }

        bool handlesChanged = simulation.TryGetChunkHandles(
            cache.ChunkRevision,
            out long chunkRevision,
            out AtmosChunkHandle[] handles);

        if (handlesChanged)
        {
            cache.ChunkRevision = chunkRevision;
            cache.Handles = handles;
        }

        if (sumGas)
            fields |= AtmosChunkSnapshotFields.Gases;

        ImmutableDictionary<Int3, AtmosChunkSnapshot> map = cache.Snapshots;
        var requests = new AtmosChunkSnapshotRequest[cache.Handles.Length];
        for (int index = 0; index < requests.Length; index++)
        {
            var position = cache.Handles[index].Position;
            bool usable = map.TryGetValue(position, out var cached) && cached.HasFields(fields);
            requests[index] = new AtmosChunkSnapshotRequest(position, usable ? cached.Version : default, fields);
        }

        var batch = simulation.GetChangedChunkSnapshots(requests);
        if (batch.ChangedChunks.Length > 0)
        {
            var builder = map.ToBuilder();
            foreach (var snapshot in batch.ChangedChunks)
                builder[snapshot.GridPosition] = snapshot;

            map = builder.ToImmutable();
        }

        if (handlesChanged)
        {
            HashSet<Int3> live = cache.Handles.Select(static handle => handle.Position).ToHashSet();
            Int3[] stale = map.Keys.Where(position => !live.Contains(position)).ToArray();
            if (stale.Length > 0)
                map = map.RemoveRange(stale);
        }

        cache.Snapshots = map;
        // A suspended grid skips all stages. Its solver data is inaccessible until the tick returns.
        IReadOnlyList<WorkbenchStageDiagnostic> diagnostics = simulation.IsSuspended && _solverPipeline is { IsInFlight: true }
            ? cache.Frame?.StageDiagnostics ?? []
            : NumosToolDefaults.GetStageDiagnostics(simulation);
        if (cache.Frame?.StageDiagnostics is { } previous && previous.SequenceEqual(diagnostics))
            diagnostics = previous;

        WorkbenchGasTotal? gasTotal = null;
        if (gasTotals)
        {
            if (!_cache.GasTotals.TryGetValue(simulation.Id, out var totals))
            {
                totals = new GasTotalCache();
                _cache.GasTotals[simulation.Id] = totals;
            }

            if (sumGas)
                totals.Total = SumGas(totals, map, batch.TickCount);

            gasTotal = totals.Total;
        }

        var frame = new WorkbenchSimulationFrame
        {
            Id = simulation.Id,
            Name = _session.GetSimulationName(simulation.Id),
            ChunkDimensions = simulation.ChunkDimensions,
            ChunkRevision = cache.ChunkRevision,
            ChunkHandles = cache.Handles,
            Snapshots = map,
            SnapshotTickCount = batch.TickCount,
            StageDiagnostics = diagnostics,
            GasTotal = gasTotal
        };

        if (cache.Frame != null && cache.Frame.Equals(frame))
            return cache.Frame;

        cache.Frame = frame;
        return frame;
    }

    /// <summary>
    ///     Sums the gas in every chunk of <paramref name="map" />, which must hold gas fields. Only a chunk whose
    ///     version moved since the last sum is summed again.
    /// </summary>
    private static WorkbenchGasTotal SumGas(
        GasTotalCache totals,
        ImmutableDictionary<Int3, AtmosChunkSnapshot> map,
        long tickCount)
    {
        Dictionary<Int3, (AtmosChunkVersion Version, double Moles)> chunks = totals.Chunks;
        if (chunks.Count > 0)
        {
            foreach (var stale in chunks.Keys.Where(position => !map.ContainsKey(position)).ToArray())
                chunks.Remove(stale);
        }

        double moles = 0d;
        foreach (var (position, snapshot) in map)
        {
            if (!chunks.TryGetValue(position, out var chunk) || chunk.Version != snapshot.Version)
            {
                chunk = (snapshot.Version, SumChunkMoles(snapshot));
                chunks[position] = chunk;
            }

            moles += chunk.Moles;
        }

        return new WorkbenchGasTotal(moles, tickCount);
    }

    internal static double SumChunkMoles(AtmosChunkSnapshot snapshot)
    {
        double total = 0d;
        foreach (var gas in snapshot.Gases)
        {
            foreach (float moles in gas.Moles)
            {
                if (GasAmounts.IsValidGasAmount(moles))
                    total += moles;
            }
        }

        return total;
    }

    private WorkbenchTimelineFrame BuildTimeline()
    {
        var cache = _cache;
        var timeline = _session.Timeline!;
        var branches = _session.Branches!;
        IReadOnlyList<AtmosWorldReplayVerificationPoint> checkpoints = timeline.Checkpoints;
        if (checkpoints.Count != cache.Checkpoints.Count)
            cache.Checkpoints = checkpoints.ToArray();

        var head = timeline.Head;
        if (cache.BranchKey is not { } key ||
            key.Count != branches.BranchCount ||
            key.Selected != branches.SelectedBranchId ||
            key.Head != head)
        {
            cache.BranchKey = (branches.BranchCount, branches.SelectedBranchId, head);
            cache.Branches = branches.Branches;
            cache.MaximumHeadTick = branches.MaximumHeadTick;
        }

        var frame = new WorkbenchTimelineFrame
        {
            IsInspecting = timeline.IsInspecting,
            IsImported = timeline.IsImported,
            Position = timeline.Position,
            Start = timeline.Start,
            Head = head,
            MaximumHeadTick = cache.MaximumHeadTick,
            CanContinueSelectedBranch = branches.CanContinueSelectedBranch,
            LastReplay = timeline.LastReplay,
            IsVerified = timeline.IsVerified,
            Checkpoints = cache.Checkpoints,
            // The timeline returns the same detached list until an operation is recorded or the branch changes.
            Operations = timeline.Operations,
            Branches = cache.Branches,
            SelectedBranchId = branches.SelectedBranchId
        };

        if (cache.Timeline != null && cache.Timeline.Equals(frame))
            return cache.Timeline;

        cache.Timeline = frame;
        return frame;
    }

    /// <summary>
    ///     What the previous frame was built from, so an unchanged section is reused by reference.
    /// </summary>
    /// <remarks>
    ///     The host replaces the whole cache when the project changes.
    /// </remarks>
    private sealed class FrameCache
    {
        public long TimelineRevision { get; set; } = long.MinValue;
        public long DefinitionRevision { get; set; } = long.MinValue;
        public IReadOnlyList<AtmosWorldSolverStep> SolverSteps { get; set; } = [];
        public AtmosConfigSnapshot? ConfigSnapshot { get; set; }
        public AtmosConfig? Config { get; set; }
        public IReadOnlyList<GasProperties> Gases { get; set; } = [];
        public IReadOnlyList<ReactionDefinition> Reactions { get; set; } = [];
        public (long Tick, long Timeline, long Mixture)? MixtureKey { get; set; }
        public IReadOnlyList<WorkbenchMixtureFrame> Mixtures { get; set; } = [];
        public long LinkSetRevision { get; set; } = long.MinValue;
        public IReadOnlyList<AtmosWorldLinkSetSnapshot> LinkSets { get; set; } = [];
        public long SimulationRevision { get; set; } = long.MinValue;
        public AtmosSimulation[] SimulationObjects { get; set; } = [];
        public Dictionary<AtmosSimulationId, SimulationCache> Simulations { get; } = [];
        public IReadOnlyList<WorkbenchSimulationFrame> SimulationFrames { get; set; } = [];
        public IReadOnlyList<AtmosWorldReplayVerificationPoint> Checkpoints { get; set; } = [];
        public (int Count, int Selected, AtmosTimelinePosition Head)? BranchKey { get; set; }
        public IReadOnlyList<ReplayBranchInfo> Branches { get; set; } = [];
        public ulong MaximumHeadTick { get; set; }
        public WorkbenchTimelineFrame? Timeline { get; set; }

        /// <summary>
        ///     The gas totals by simulation. Empty while no request asks for totals.
        /// </summary>
        /// <remarks>
        ///     <see cref="ResetWorldState" /> drops the totals, so the first frame after a timeline move sums the
        ///     restored state at once instead of publishing the total of the state it left.
        /// </remarks>
        public Dictionary<AtmosSimulationId, GasTotalCache> GasTotals { get; } = [];

        /// <summary>
        ///     The clock reading when the last interval started, or <see langword="null" /> before the first sum.
        /// </summary>
        public long? GasTotalTimestamp { get; set; }

        /// <summary>
        ///     Forgets the simulations, chunks, link sets, and checkpoints, which a timeline move can replace.
        /// </summary>
        public void ResetWorldState()
        {
            LinkSetRevision = long.MinValue;
            SimulationRevision = long.MinValue;
            SimulationObjects = [];
            Simulations.Clear();
            Checkpoints = [];
            BranchKey = null;
            // A restored chunk can reuse a version with different gas in it, so its cached sum cannot be trusted.
            GasTotals.Clear();
            GasTotalTimestamp = null;
        }
    }

    private sealed class SimulationCache(AtmosSimulation simulation)
    {
        public AtmosSimulation Simulation { get; } = simulation;
        public long ChunkRevision { get; set; } = long.MinValue;
        public AtmosChunkHandle[] Handles { get; set; } = [];
        public ImmutableDictionary<Int3, AtmosChunkSnapshot> Snapshots { get; set; } =
            ImmutableDictionary<Int3, AtmosChunkSnapshot>.Empty;
        public WorkbenchSimulationFrame? Frame { get; set; }
    }

    private sealed class GasTotalCache
    {
        public WorkbenchGasTotal? Total { get; set; }
        public Dictionary<Int3, (AtmosChunkVersion Version, double Moles)> Chunks { get; } = [];
    }
}
