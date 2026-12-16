using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Serialization;
using Numos.Solvers;

namespace Numos.API.Tests;

[TestFixture]
public sealed class SolverStateTests
{
    private const string Name = "tests/counter";
    private const string RejectingName = "tests/rejecting";
    private const string CollectionsName = "tests/collections";

    [Test]
    public void HostEditBetweenTicks_IsRecordedOnceAtTheNextTick()
    {
        using var world = CreateWorld(out var solver);
        world.StartRecording();
        world.Tick();

        solver.Rate = 2f;
        solver.Rate = 3f;
        // Copying the recording is a boundary too, and both edits collapse into the state it sees.
        Assert.That(world.CaptureRecording().Operations, Has.Count.EqualTo(1));

        world.Tick();
        world.Tick();

        var operations = world.StopRecording().Operations;
        Assert.That(operations, Has.Count.EqualTo(1));
        var recorded = operations[0];
        var state = (SetAtmosWorldSolverStateOperation)recorded.Operation;
        Assert.Multiple(() =>
        {
            Assert.That(recorded.Code, Is.EqualTo(AtmosWorldOperationCode.SetSolverState));
            Assert.That(recorded.AfterTick, Is.EqualTo(1UL));
            Assert.That(state.Name, Is.EqualTo(Name));
            Assert.That(state.State.Length, Is.GreaterThan(0));
        });
    }

    [Test]
    public void UnchangedState_RecordsNothingAtAnyBoundary()
    {
        using var world = CreateWorld(out _);
        world.StartRecording();
        world.Tick();
        _ = world.CaptureCheckpoint();
        _ = world.ComputeStateHash();
        _ = world.CaptureRecording();
        world.Update(1f);

        Assert.That(world.StopRecording().Operations, Is.Empty);
    }

    [Test]
    public void EditBeforeRecordingStarts_BelongsToTheStartingState()
    {
        using var world = CreateWorld(out var solver);
        world.Tick();
        solver.Rate = 5f;
        world.StartRecording();
        world.Tick();

        Assert.That(world.StopRecording().Operations, Is.Empty);
    }

    [Test]
    public void EditAfterStop_BlocksResumingTheRecording()
    {
        using var world = CreateWorld(out var solver);
        world.StartRecording();
        world.Tick();
        solver.Rate = 4f;
        var recording = world.StopRecording();

        Assert.That(recording.Operations.Select(static op => op.Code), Is.EqualTo(new[] { AtmosWorldOperationCode.SetSolverState }));

        solver.Rate = 6f;
        Assert.That(world.ResumeRecording, Throws.InvalidOperationException);

        solver.Rate = 4f;
        Assert.That(world.ResumeRecording, Throws.Nothing);
    }

    [Test]
    public void EditsInsideSolve_AreNotRecordedButSurviveCheckpoints()
    {
        using var world = CreateWorld(out var solver);
        world.StartRecording();
        world.Tick();
        world.Tick();
        var checkpoint = world.CaptureCheckpoint();
        world.Tick();

        Assert.That(world.StopRecording().Operations, Is.Empty);
        Assert.That(solver.Total, Is.EqualTo(3f));

        world.RestoreCheckpoint(checkpoint);
        Assert.Multiple(() =>
        {
            Assert.That(solver.Total, Is.EqualTo(2f));
            Assert.That(solver.Ticks, Is.EqualTo(2));
        });
    }

    [Test]
    public void Restore_AdoptsTheCheckpointLayoutAndKeepsStatefulSolverOrder()
    {
        using var world = CreateWorld(out var solver);
        var builtIns = NumosLayouts.Get(AtmosTransportModel.Euler).Stages
            .Select(static name => new AtmosWorldSolverLayoutEntry(name, true));

        var counterFirst = new[] { new AtmosWorldSolverLayoutEntry(Name, true) }.Concat(builtIns).ToArray();
        var counterLast = builtIns.Append(new AtmosWorldSolverLayoutEntry(Name, true)).ToArray();

        world.Solvers.SetLayout(counterFirst);
        solver.Rate = 4f;
        var checkpoint = world.CaptureCheckpoint();
        world.Solvers.SetLayout(counterLast);
        solver.Rate = 1f;

        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(world.CaptureCheckpoint().Solvers.Select(static value => value.Name).First(), Is.EqualTo(Name));
            Assert.That(solver.RateSeenByOnRestored, Is.EqualTo(4f));
        });
    }

    [Test]
    public void Restore_SetsMarkedMembersBeforeOnRestored()
    {
        using var world = CreateWorld(out var solver);
        solver.Rate = 7f;
        solver.Label = "checkpointed";
        var checkpoint = world.CaptureCheckpoint();

        solver.Rate = 1f;
        solver.Label = "live";
        solver.Scratch = 99;
        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(solver.RateSeenByOnRestored, Is.EqualTo(7f));
            Assert.That(solver.LabelSeenByOnRestored, Is.EqualTo("checkpointed"));
            Assert.That(solver.Scratch, Is.Zero, "unmarked members are left to OnRestored");
        });
    }

    [Test]
    public void Restore_ThatASolverSetterRejects_LeavesTheWorldUnchanged()
    {
        // The checkpoint differs from the target in tick rate, layout, schedules, and both solver members.
        using var source = CreateRejectingWorld(480, out var sourceSolver);
        var sourceLayout = source.Solvers.Steps
            .Select(static step => new AtmosWorldSolverLayoutEntry(
                step.Name,
                step.Name != NumosStages.GasReactions,
                step.Interval))
            .ToArray();

        source.Solvers.SetLayout(sourceLayout);
        sourceSolver.Limit = -1f;
        for (int tick = 0; tick < 3; tick++)
            source.Tick();

        var checkpoint = source.CaptureCheckpoint();

        using var target = CreateRejectingWorld(AtmosWorld.DefaultTickRate, out var targetSolver);
        targetSolver.Limit = 7f;
        targetSolver.Reject = true;
        for (int tick = 0; tick < 5; tick++)
            target.Tick();

        int tickRate = target.TickRate;
        long tickCount = target.TickCount;
        var steps = target.Solvers.Steps.ToArray();
        int passes = targetSolver.Passes;
        float limit = targetSolver.Limit;
        var hash = target.ComputeStateHash();
        Assert.Multiple(() =>
        {
            Assert.That(tickRate, Is.Not.EqualTo(checkpoint.TickRate));
            Assert.That(steps.Single(static step => step.Name == NumosStages.GasReactions).IsEnabled, Is.True);
            Assert.That(passes, Is.Not.EqualTo(sourceSolver.Passes));
        });

        Assert.That(
            () => target.RestoreCheckpoint(checkpoint),
            Throws.TypeOf<ArgumentOutOfRangeException>().With.Message.Contains("can't be negative"));

        Assert.Multiple(() =>
        {
            Assert.That(target.TickRate, Is.EqualTo(tickRate), "tick rate");
            Assert.That(target.TickCount, Is.EqualTo(tickCount), "tick count");
            Assert.That(target.Solvers.Steps, Is.EqualTo(steps), "solver layout and schedules");
            Assert.That(targetSolver.Passes, Is.EqualTo(passes), "solver member written before the rejected one");
            Assert.That(targetSolver.Limit, Is.EqualTo(limit), "rejected solver member");
            Assert.That(target.ComputeStateHash(), Is.EqualTo(hash), "state hash");
        });

        Assert.That(() => target.Tick(), Throws.Nothing);
        Assert.That(() => target.CaptureCheckpoint(), Throws.Nothing);
        Assert.That(target.TickCount, Is.EqualTo(tickCount + 1));
    }

    [Test]
    public void ReplayTo_ReproducesHostEditsAndHashes()
    {
        using var world = CreateWorld(out var solver, out var simulation, out var chunk);
        var start = world.CaptureCheckpoint();
        world.StartRecording();

        world.Tick();
        solver.Rate = 2f;
        simulation.AddGasToVoxel(chunk, 0, 0, 1f, 300f);
        world.Tick();
        solver.Rate = 0.5f;
        solver.Label = "late";
        world.Tick();
        world.Tick();

        var expected = world.ComputeStateHash();
        var recording = world.StopRecording();
        float total = solver.Total;
        Assert.That(
            recording.Operations.Select(static op => op.Code),
            Is.EqualTo(
                new[]
                {
                    AtmosWorldOperationCode.SimulationOperation,
                    AtmosWorldOperationCode.SetSolverState,
                    AtmosWorldOperationCode.SetSolverState,
                }));

        solver.Rate = 100f;
        world.ReplayTo(start, recording.Operations, recording.Head);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(solver.Total, Is.EqualTo(total));
            Assert.That(solver.Rate, Is.EqualTo(0.5f));
            Assert.That(solver.Label, Is.EqualTo("late"));
        });

        // Halfway: after the first edit, before the second.
        world.ReplayTo(start, recording.Operations, new AtmosTimelinePosition(2, recording.Operations[1].Sequence));
        Assert.Multiple(() =>
        {
            Assert.That(solver.Rate, Is.EqualTo(2f));
            Assert.That(solver.Total, Is.EqualTo(3f));
        });
    }

    [Test]
    public void WorldHash_FollowsSolverState()
    {
        using var world = CreateWorld(out var solver);
        var before = world.ComputeStateHash();
        solver.Rate = 2f;
        var edited = world.ComputeStateHash();
        solver.Rate = 1f;

        Assert.Multiple(() =>
        {
            Assert.That(edited.Position, Is.EqualTo(before.Position));
            Assert.That(edited.Digest, Is.Not.EqualTo(before.Digest));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void SolversWithoutMarkedMembers_ContributeNoState()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        world.CreateSimulation(1, 1, 1);
        world.Solvers.Register("tests/delegate", static _ => { });
        world.Solvers.Register("tests/plain", new PlainSolver());

        Assert.That(
            world.CaptureCheckpoint().SolverStates.Select(static entry => entry.Name),
            Has.No.Member("tests/delegate").And.No.Member("tests/plain"));
    }

    [Test]
    public void Restore_RejectsStateThatDoesNotMatchTheRegisteredSolvers()
    {
        using var source = CreateWorld(out _);
        var checkpoint = source.CaptureCheckpoint();

        using var missing = new AtmosWorld(new TestAtmosConfig());
        missing.CreateSimulation(1, 1, 1);

        using var asDelegate = new AtmosWorld(new TestAtmosConfig());
        asDelegate.CreateSimulation(1, 1, 1);
        asDelegate.Solvers.Register(Name, static _ => { });

        using var stateless = new AtmosWorld(new TestAtmosConfig());
        stateless.CreateSimulation(1, 1, 1);
        stateless.Solvers.Register(Name, static _ => { });
        var noState = stateless.CaptureCheckpoint();
        using var stateful = CreateWorld(out _);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => missing.RestoreCheckpoint(checkpoint),
                Throws.ArgumentException.With.Message.Contains("aren't registered"));

            Assert.That(
                () => asDelegate.RestoreCheckpoint(checkpoint),
                Throws.ArgumentException.With.Message.Contains("no [NumosSerialize] members"));

            Assert.That(
                () => stateful.RestoreCheckpoint(noState),
                Throws.ArgumentException.With.Message.Contains("holds no state"));
        });
    }

    [Test]
    public void SavedReplay_RoundTripsSolverStateThroughTheSerializer()
    {
        using var source = CreateWorld(out var solver);
        solver.Label = "initial";
        var timeline = new AtmosWorldReplayTimeline(source, 0.1);
        source.Tick();
        solver.Rate = 3f;
        source.Tick();
        source.Tick();
        solver.Label = "edited";
        source.Tick();
        timeline.ObserveLiveState();

        var archive = timeline.CaptureReplay();
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(Metadata(), archive));
        stream.Position = 0;
        var loaded = NumosWorldReplaySerializer.Deserialize(stream).Replay;

        Assert.Multiple(() =>
        {
            Assert.That(loaded.InitialCheckpoint.ComputeStateHash(), Is.EqualTo(archive.InitialStateHash));
            Assert.That(loaded.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
            Assert.That(loaded.InitialCheckpoint.SolverStates.Count(static entry => entry.Name == Name), Is.EqualTo(1));
            Assert.That(
                loaded.Recording.Operations.Count(static op => op.Code == AtmosWorldOperationCode.SetSolverState),
                Is.EqualTo(2));
        });

        using var target = CreateWorld(out var restoredSolver);
        var restored = AtmosWorldReplayTimeline.Restore(target, loaded, 0.1);
        Assert.That(restoredSolver.Label, Is.EqualTo("initial"));

        restored.ReturnToHead();
        Assert.Multiple(() =>
        {
            Assert.That(target.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
            Assert.That(restoredSolver.Rate, Is.EqualTo(3f));
            Assert.That(restoredSolver.Label, Is.EqualTo("edited"));
            Assert.That(restoredSolver.Total, Is.EqualTo(solver.Total));
        });

        // The file is loadable anywhere, but replaying it needs the solver.
        using var bare = new AtmosWorld(new TestAtmosConfig());
        bare.CreateSimulation(1, 1, 1);
        Assert.Multiple(() =>
        {
            Assert.That(() => AtmosWorldReplayTimeline.Import(bare, loaded, 0.1), Throws.TypeOf<NotSupportedException>());
            Assert.That(() => AtmosWorldReplayTimeline.Restore(bare, loaded, 0.1), Throws.ArgumentException);
        });
    }

    [Test]
    public void Timeline_SeekAndBranchRestoreSolverState()
    {
        using var world = CreateWorld(out var solver);
        var timeline = new AtmosWorldReplayTimeline(world, 0.1);
        world.Tick();
        world.Tick();
        timeline.ObserveLiveState();
        solver.Rate = 10f;
        world.Tick();
        world.Tick();
        timeline.ObserveLiveState();
        float headTotal = solver.Total;

        timeline.SeekTick(2);
        Assert.Multiple(() =>
        {
            Assert.That(solver.Rate, Is.EqualTo(1f));
            Assert.That(solver.Total, Is.EqualTo(2f));
        });

        timeline.SeekTick(3);
        Assert.Multiple(() =>
        {
            Assert.That(solver.Rate, Is.EqualTo(10f));
            Assert.That(solver.Total, Is.EqualTo(12f));
        });

        timeline.ReturnToHead();
        Assert.That(solver.Total, Is.EqualTo(headTotal));
        Assert.That(world.IsRecording, Is.True);

        // Branch before the edit and make a different one.
        timeline.SeekTick(2);
        timeline.SimulateFromHere();
        solver.Rate = 4f;
        world.Tick();
        Assert.That(solver.Total, Is.EqualTo(6f));

        var branch = timeline.CaptureReplay();
        using var replay = CreateWorld(out var replayed);
        var restored = AtmosWorldReplayTimeline.Restore(replay, branch, 0.05);
        restored.ReturnToHead();
        Assert.Multiple(() =>
        {
            Assert.That(replay.ComputeStateHash(), Is.EqualTo(branch.HeadStateHash));
            Assert.That(replayed.Rate, Is.EqualTo(4f));
            Assert.That(replayed.Total, Is.EqualTo(6f));
        });
    }

    [Test]
    public void Restore_RefillsTheCollectionsTheSolverAlreadyHolds()
    {
        using var world = CreateCollectionWorld(out var solver);
        world.Tick();
        world.Tick();
        solver.Seen.Add(7);
        solver.Heat["east"] = 2f;
        var checkpoint = world.CaptureCheckpoint();

        // NUMOSSTATE042 rejects a local copy of Seen or Heat. The two are get-only, so the restore can only fill them
        // again.
        List<int> log = solver.Log;
        float[] weights = solver.Weights;
        List<IgnitionEvent> events = solver.Events;
        world.Tick();
        solver.Seen.Clear();
        solver.Heat["west"] = 5f;
        solver.Weights[0] = 9f;
        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(solver.Log, Is.SameAs(log));
            Assert.That(solver.Weights, Is.SameAs(weights));
            Assert.That(solver.Events, Is.SameAs(events));

            Assert.That(solver.Log, Is.EqualTo(new[] { 0, 1 }));
            Assert.That(solver.Seen.Order(), Is.EqualTo(new[] { 0, 1, 7 }));
            Assert.That(
                solver.Heat.OrderBy(static entry => entry.Key, StringComparer.Ordinal),
                Is.EqualTo(new[] { KeyValuePair.Create("east", 2f) }));

            Assert.That(solver.Weights, Is.EqualTo(new[] { 2f, 0f, 0f }));
            Assert.That(solver.Events, Is.EqualTo(new[] { new IgnitionEvent(0, 300f), new IgnitionEvent(1, 301f) }));
        });
    }

    [Test]
    public void Restore_AssignsAnArrayOfAnotherLength()
    {
        using var world = CreateCollectionWorld(out var solver);
        solver.Weights = [1f, 2f];
        var checkpoint = world.CaptureCheckpoint();
        float[] shorter = [3f];
        solver.Weights = shorter;

        world.RestoreCheckpoint(checkpoint);

        Assert.That(solver.Weights, Is.Not.SameAs(shorter));
        Assert.That(solver.Weights, Is.EqualTo(new[] { 1f, 2f }));
    }

    [Test]
    public void WorldHash_IsIndependentOfHashSetInsertionOrder()
    {
        using var forward = CreateCollectionWorld(out var first);
        using var backward = CreateCollectionWorld(out var second);
        foreach (int value in new[] { 3, 17, 5, 42, 11 })
            first.Seen.Add(value);

        foreach (int value in new[] { 11, 42, 5, 17, 3 })
            second.Seen.Add(value);

        // Removing and re-adding moves an element in the set's own order without changing what it holds.
        second.Seen.Remove(3);
        second.Seen.Add(3);

        Assert.That(forward.ComputeStateHash(), Is.EqualTo(backward.ComputeStateHash()));
    }

    [Test]
    public void Restore_KeepsTheOrderOfSortedCollections()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        world.CreateSimulation(1, 1, 1);
        var solver = new SortedCollectionSolver();
        world.Solvers.Register(CollectionsName, solver);
        foreach (int value in new[] { 5, 1, 9 })
            solver.Queue.Add(value);

        solver.Rates["b"] = 2f;
        solver.Rates["C"] = 3f;
        solver.Rates["a"] = 1f;
        var checkpoint = world.CaptureCheckpoint();

        solver.Queue.Clear();
        solver.Queue.Add(4);
        solver.Rates.Remove("C");
        world.RestoreCheckpoint(checkpoint);

        // The data is in canonical order. The comparers of the solver put it back in the order of the live run.
        Assert.Multiple(() =>
        {
            Assert.That(solver.Queue, Is.EqualTo(new[] { 9, 5, 1 }));
            Assert.That(solver.Queue.Comparer, Is.SameAs(SortedCollectionSolver.Descending));
            Assert.That(solver.Rates.Keys, Is.EqualTo(new[] { "C", "a", "b" }));
            Assert.That(solver.Rates.Comparer, Is.SameAs(StringComparer.Ordinal));
        });
    }

    [Test]
    public void SortedCollections_WriteTheBytesOfHashCollections()
    {
        using var sorted = new AtmosWorld(new TestAtmosConfig());
        sorted.CreateSimulation(1, 1, 1);
        var sortedSolver = new SortedCollectionSolver();
        sorted.Solvers.Register(CollectionsName, sortedSolver);

        using var hashed = new AtmosWorld(new TestAtmosConfig());
        hashed.CreateSimulation(1, 1, 1);
        var hashedSolver = new HashCollectionSolver();
        hashed.Solvers.Register(CollectionsName, hashedSolver);

        foreach (int value in new[] { 5, 1, 9 })
        {
            sortedSolver.Queue.Add(value);
            hashedSolver.Queue.Add(value);
        }

        sortedSolver.Rates["b"] = 2f;
        sortedSolver.Rates["a"] = 1f;
        hashedSolver.Rates["a"] = 1f;
        hashedSolver.Rates["b"] = 2f;

        Assert.That(
            sorted.CaptureCheckpoint().SolverStates.Single(static entry => entry.Name == CollectionsName).State.ToArray(),
            Is.EqualTo(hashed.CaptureCheckpoint().SolverStates.Single(static entry => entry.Name == CollectionsName).State.ToArray()));
    }

    [Test]
    public void MutableList_WritesTheBytesOfAReadOnlyList()
    {
        using var mutable = new AtmosWorld(new TestAtmosConfig());
        mutable.CreateSimulation(1, 1, 1);
        mutable.Solvers.Register(
            CollectionsName,
            new MutableListSolver { Cells = { 4, 8, 15 }, Events = { new IgnitionEvent(1, 2f) } });

        using var readOnly = new AtmosWorld(new TestAtmosConfig());
        readOnly.CreateSimulation(1, 1, 1);
        readOnly.Solvers.Register(CollectionsName, new ReadOnlyListSolver { Cells = [4, 8, 15], Events = [new IgnitionEvent(1, 2f)] });

        Assert.That(
            mutable.CaptureCheckpoint().SolverStates.Single(static entry => entry.Name == CollectionsName).State.ToArray(),
            Is.EqualTo(
                readOnly.CaptureCheckpoint().SolverStates.Single(static entry => entry.Name == CollectionsName).State.ToArray()));
    }

    [Test]
    public void SavedReplay_RoundTripsAListOfRecordsAsSolverState()
    {
        using var source = CreateCollectionWorld(out var solver);
        var timeline = new AtmosWorldReplayTimeline(source, 0.1);
        source.Tick();
        source.Tick();
        source.Tick();
        timeline.ObserveLiveState();

        var archive = timeline.CaptureReplay();
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(Metadata(), archive));
        stream.Position = 0;
        var loaded = NumosWorldReplaySerializer.Deserialize(stream).Replay;

        using var target = CreateCollectionWorld(out var restoredSolver);
        List<IgnitionEvent> events = restoredSolver.Events;
        var restored = AtmosWorldReplayTimeline.Restore(target, loaded, 0.1);
        restored.ReturnToHead();

        Assert.Multiple(() =>
        {
            Assert.That(target.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
            Assert.That(restoredSolver.Events, Is.SameAs(events));
            Assert.That(restoredSolver.Events, Is.EqualTo(solver.Events));
            Assert.That(restoredSolver.Events, Has.Count.EqualTo(3));
        });
    }

    private static AtmosWorld CreateCollectionWorld(out CollectionSolver solver)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        world.CreateSimulation(1, 1, 1);
        solver = new CollectionSolver();
        world.Solvers.Register(CollectionsName, solver);
        return world;
    }

    private static AtmosWorld CreateWorld(out CounterSolver solver)
    {
        return CreateWorld(out solver, out _, out _);
    }

    private static AtmosWorld CreateWorld(out CounterSolver solver, out AtmosSimulation simulation, out AtmosChunkHandle chunk)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        simulation = world.CreateSimulation(1, 1, 1);
        chunk = simulation.CreateAndRegisterChunk(Int3.Zero);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        solver = new CounterSolver();
        world.Solvers.Register(Name, solver);
        return world;
    }

    private static AtmosWorld CreateRejectingWorld(int tickRate, out RejectingSolver solver)
    {
        var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Euler, tickRate);
        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(Int3.Zero);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        solver = new RejectingSolver();
        world.Solvers.Register(RejectingName, solver);
        return world;
    }

    private static NumosReplayMetadata Metadata()
    {
        return new NumosReplayMetadata("Solver state", DateTimeOffset.UnixEpoch, "tests", "1.0.0", "1.0.0");
    }

    private sealed class PlainSolver : IAtmosWorldSolver
    {
        public void Solve(AtmosWorldSolverContext context)
        {
        }
    }
}

/// <summary>
///     Adds <see cref="Rate" /> to <see cref="Total" /> every tick, so a host edit to the rate changes everything after it.
/// </summary>
public sealed partial class CounterSolver : IAtmosWorldSolver
{
    [NumosIgnore]
    public string? LabelSeenByOnRestored;
    [NumosSerialize]
    public float Rate = 1f;
    [NumosIgnore]
    public float RateSeenByOnRestored = float.NaN;

    [NumosIgnore]
    public int Scratch;
    [NumosSerialize]
    public float Total;
    [NumosSerialize]
    public int Ticks { get; private set; }
    [NumosSerialize]
    public string Label { get; set; } = "";

    public void Solve(AtmosWorldSolverContext context)
    {
        Total += Rate;
        Ticks++;
        Scratch++;
    }

    public void OnRestored()
    {
        RateSeenByOnRestored = Rate;
        LabelSeenByOnRestored = Label;
        Scratch = 0;
    }
}

/// <summary>
///     Grows its collections every tick. Restore must refill the instances it holds.
/// </summary>
public sealed partial class CollectionSolver : IAtmosWorldSolver
{
    [NumosSerialize]
    private readonly List<int> _log = [];
    [NumosSerialize]
    public List<IgnitionEvent> Events = [];
    [NumosSerialize]
    public float[] Weights = new float[3];
    [NumosSerialize]
    public Dictionary<string, float> Heat { get; } = new();
    [NumosSerialize]
    public HashSet<int> Seen { get; } = [];

    public List<int> Log => _log;

    public void Solve(AtmosWorldSolverContext context)
    {
        int tick = Log.Count;
        Log.Add(tick);
        Seen.Add(tick);
        Weights[0]++;
        Events.Add(new IgnitionEvent(tick, 300f + tick));
    }
}

/// <summary>
///     Keeps a set with a descending comparer and an ordinal dictionary. A restore must keep the two comparers.
/// </summary>
public sealed partial class SortedCollectionSolver : IAtmosWorldSolver
{
    public static readonly IComparer<int> Descending =
        Comparer<int>.Create(static (left, right) => right.CompareTo(left));

    [NumosSerialize]
    public SortedSet<int> Queue { get; } = new(Descending);
    [NumosSerialize]
    public SortedDictionary<string, float> Rates { get; } = new(StringComparer.Ordinal);

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

/// <summary>
///     Has the members of <see cref="SortedCollectionSolver" /> as a hash set and a dictionary.
/// </summary>
public sealed partial class HashCollectionSolver : IAtmosWorldSolver
{
    [NumosSerialize]
    public HashSet<int> Queue { get; } = [];
    [NumosSerialize]
    public Dictionary<string, float> Rates { get; } = new(StringComparer.Ordinal);

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

public readonly partial record struct IgnitionEvent([property: NumosSerialize] int Cell, [property: NumosSerialize] float Temperature);

public sealed partial class MutableListSolver : IAtmosWorldSolver
{
    [NumosSerialize]
    public List<int> Cells { get; } = [];
    [NumosSerialize]
    public List<IgnitionEvent> Events { get; } = [];

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

public sealed partial class ReadOnlyListSolver : IAtmosWorldSolver
{
    [NumosSerialize]
    public IReadOnlyList<int> Cells { get; set; } = [];
    [NumosSerialize]
    public IReadOnlyList<IgnitionEvent> Events { get; set; } = [];

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

/// <summary>
///     Counts passes and has a validating setter. While <see cref="Reject" /> is set, <see cref="Limit" /> throws for a
///     negative value. The state walker writes members in field-id order, and <see cref="Passes" /> comes first. A
///     rejected restore has already written <see cref="Passes" /> when the setter throws.
/// </summary>
public sealed partial class RejectingSolver : IAtmosWorldSolver
{
    [NumosIgnore]
    public bool Reject;
    [NumosIgnore]
    private float _limit;

    [NumosSerialize]
    public int Passes { get; private set; }

    [NumosSerialize]
    public float Limit
    {
        get => _limit;
        set
        {
            if (Reject && value < 0f)
                throw new ArgumentOutOfRangeException(nameof(value), value, "The limit can't be negative.");

            _limit = value;
        }
    }

    public void Solve(AtmosWorldSolverContext context)
    {
        Passes++;
    }
}