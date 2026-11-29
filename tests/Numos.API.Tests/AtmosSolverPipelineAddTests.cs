using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Serialization;
using Numos.Tests;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosSolverPipelineAddTests
{
    [Test]
    public void AddT_PlacesTheStagePerItsDescriptor()
    {
        using var world = CreateWorld();
        PipelineFireSolver fire = world.Solvers.Add<PipelineFireSolver>();

        var steps = world.Solvers.Steps;
        int thermodynamics = IndexOf(steps, AtmosBuiltInSolvers.Thermodynamics);
        var step = steps[thermodynamics + 1];
        Assert.Multiple(() =>
        {
            Assert.That(step.Name, Is.EqualTo(PipelineFireSolver.Name));
            Assert.That(step.Kind, Is.EqualTo(AtmosWorldSolverKind.Custom));
            Assert.That(step.IsEnabled, Is.True);
            Assert.That(step.Interval, Is.EqualTo(AtmosWorld.DefaultTickRate / 20));
            Assert.That(step.NeighborSelectionKey, Is.EqualTo(PipelineFireSolver.Name + "#all"));
            Assert.That(world.Solvers.Get<PipelineFireSolver>(), Is.SameAs(fire));
        });
    }

    [Test]
    public void AddT_ArgumentsOverrideThePlacementAndRate()
    {
        using var world = CreateWorld();
        world.Solvers.Add<PipelineFireSolver>(before: AtmosBuiltInSolvers.EulerFlow, interval: 5);
        world.Solvers.Add<CatalogPortalSolver>(after: AtmosBuiltInSolvers.EulerFlow);

        var steps = world.Solvers.Steps;
        Assert.Multiple(() =>
        {
            Assert.That(steps[0].Name, Is.EqualTo(PipelineFireSolver.Name));
            Assert.That(steps[0].Interval, Is.EqualTo(5));
            Assert.That(steps[1].Name, Is.EqualTo(AtmosBuiltInSolvers.EulerFlow));
            Assert.That(steps[2].Name, Is.EqualTo(CatalogPortalSolver.Name));
            Assert.That(steps[2].Interval, Is.EqualTo(7), "a declared interval does not depend on the tick rate");
        });
    }

    [Test]
    public void AddT_RateFollowsTheTickRate()
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), AtmosTransportModel.Euler, 480);
        world.Solvers.Add<PipelineFireSolver>();
        AtmosSolverCatalog.Register(PipelineQuietSolver.Descriptor);
        world.Solvers.Add(PipelineQuietSolver.Name);

        Assert.Multiple(() =>
        {
            Assert.That(StepOf(world, PipelineFireSolver.Name).Interval, Is.EqualTo(24));
            Assert.That(StepOf(world, PipelineQuietSolver.Name).Interval, Is.EqualTo(1), "no declared rate runs every tick");
            Assert.That(IndexOf(world.Solvers.Steps, PipelineQuietSolver.Name), Is.EqualTo(world.Solvers.Steps.Count - 1));
        });
    }

    [Test]
    public void AddByName_UsesTheCatalog()
    {
        using var world = CreateWorld();
        IAtmosWorldSolver solver = world.Solvers.Add(CatalogPortalSolver.Name);

        var steps = world.Solvers.Steps;
        int reactions = IndexOf(steps, AtmosBuiltInSolvers.GasReactions);
        Assert.Multiple(() =>
        {
            Assert.That(solver, Is.TypeOf<CatalogPortalSolver>());
            Assert.That(steps[reactions - 1].Name, Is.EqualTo(CatalogPortalSolver.Name));
            Assert.That(steps[reactions - 1].Interval, Is.EqualTo(7));
            Assert.That(steps[reactions - 1].NeighborSelectionKey, Is.EqualTo("numos-tests/catalog/portal#gas-links"));
        });
    }

    [Test]
    public void AddByName_UnknownNameThrowsAndSaysHowToRegister()
    {
        using var world = CreateWorld();
        var before = world.Solvers.Steps;

        Assert.That(
            () => world.Solvers.Add("numos-tests/pipeline/missing"),
            Throws.TypeOf<KeyNotFoundException>()
                .With.Message.Contain("numos-tests/pipeline/missing")
                .And.Message.Contain("[AtmosSolver"));
        Assert.That(world.Solvers.Steps, Is.EqualTo(before));
    }

    [Test]
    public void Add_RejectsDuplicatesAndBadArgumentsWithoutChanges()
    {
        using var world = CreateWorld();
        world.Solvers.Add<PipelineFireSolver>();
        var before = world.Solvers.Steps;

        Assert.Multiple(() =>
        {
            Assert.That(() => world.Solvers.Add<PipelineFireSolver>(), Throws.ArgumentException.With.Message.Contain("already"));
            Assert.That(
                () => world.Solvers.Add<CatalogPortalSolver>(before: "a", after: "b"),
                Throws.ArgumentException);
            Assert.That(() => world.Solvers.Add<CatalogPortalSolver>(interval: -1), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => world.Solvers.Add<CatalogPortalSolver>(after: "missing"), Throws.TypeOf<KeyNotFoundException>());
            Assert.That(world.Solvers.Steps, Is.EqualTo(before));
        });
    }

    [Test]
    public void GetTryGetRemove_FindTheInstanceOfExactlyThatType()
    {
        using var world = CreateWorld();
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.TryGet(out PipelineFireSolver? missing), Is.False);
            Assert.That(missing, Is.Null);
            Assert.That(() => world.Solvers.Get<PipelineFireSolver>(), Throws.TypeOf<KeyNotFoundException>());
            Assert.That(world.Solvers.Remove<PipelineFireSolver>(), Is.False);
        });

        PipelineFireSolver fire = world.Solvers.Add<PipelineFireSolver>();
        Assert.That(world.Solvers.TryGet(out PipelineFireSolver? found), Is.True);
        Assert.That(found, Is.SameAs(fire));

        Assert.That(world.Solvers.Remove<PipelineFireSolver>(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Steps.Select(static step => step.Name), Does.Not.Contain(PipelineFireSolver.Name));
            Assert.That(world.Solvers.TryGet(out PipelineFireSolver? _), Is.False);
            Assert.That(world.Solvers.Remove<PipelineFireSolver>(), Is.False);
        });
    }

    [Test]
    public void Get_CountsOneInstanceOnceAndRejectsTwoInstances()
    {
        using var world = CreateWorld();
        var shared = new PlainSolver();
        world.Solvers.Register("tests/plain-a", shared);
        world.Solvers.Register("tests/plain-b", shared);
        Assert.That(world.Solvers.Get<PlainSolver>(), Is.SameAs(shared));

        world.Solvers.Register("tests/plain-c", new PlainSolver());
        Assert.Multiple(() =>
        {
            Assert.That(() => world.Solvers.Get<PlainSolver>(), Throws.InvalidOperationException.With.Message.Contain("tests/plain-c"));
            Assert.That(() => world.Solvers.TryGet(out PlainSolver? _), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.Remove<PlainSolver>(), Throws.InvalidOperationException);
        });

        world.Solvers.Unregister("tests/plain-c");
        Assert.That(world.Solvers.Remove<PlainSolver>(), Is.True, "every stage that holds the instance goes");
        Assert.That(world.Solvers.Steps.Select(static step => step.Name), Has.None.StartWith("tests/plain"));
    }

    [Test]
    public void CatalogInstance_IsKeptWhenItsStageIsRemoved()
    {
        var world = CreateWorld();
        var fire = world.Solvers.Add<PipelineFireSolver>();
        var removals = new (string Name, Action Remove)[]
        {
            ("Remove<T>", () => world.Solvers.Remove<PipelineFireSolver>()),
            ("Unregister", () => world.Solvers.Unregister(PipelineFireSolver.Name)),
            ("SetLayout", () => world.Solvers.SetLayout(
                world.Solvers.Steps
                    .Where(static step => step.Name != PipelineFireSolver.Name)
                    .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
                    .ToArray())),
            ("ResetToDefaults", () => world.Solvers.ResetToDefaults())
        };

        foreach (var (name, remove) in removals)
        {
            remove();
            Assert.Multiple(() =>
            {
                Assert.That(world.Solvers.TryGet(out PipelineFireSolver? _), Is.False, name);
                Assert.That(fire.DisposeCount, Is.Zero, name);
                Assert.That(world.Solvers.Add<PipelineFireSolver>(), Is.SameAs(fire), name);
            });
        }

        world.Solvers.SetEnabled(PipelineFireSolver.Name, false);
        world.Solvers.Remove<PipelineFireSolver>();
        world.Dispose();
        world.Dispose();
        Assert.That(fire.DisposeCount, Is.EqualTo(1), "the world disposes a kept instance once");
    }

    [Test]
    public void WorldDispose_DisposesCatalogInstancesOnly()
    {
        var world = CreateWorld();
        var owned = world.Solvers.Add<PipelineFireSolver>();
        var hosted = new HostDisposableSolver();
        world.Solvers.Register("tests/hosted", hosted);

        world.Dispose();
        world.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(owned.DisposeCount, Is.EqualTo(1));
            Assert.That(hosted.DisposeCount, Is.Zero, "a host instance stays caller-owned");
        });
    }

    [Test]
    public void SetLayout_CreatesACatalogStageByName()
    {
        using var world = CreateWorld();
        var layout = world.Solvers.Steps
            .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
            .Prepend(new AtmosWorldSolverLayoutEntry(PipelineFireSolver.Name, false))
            .ToArray();

        Assert.That(world.Solvers.SetLayout(layout), Is.True);
        var first = world.Solvers.Steps[0];
        Assert.Multiple(() =>
        {
            Assert.That(first.Name, Is.EqualTo(PipelineFireSolver.Name));
            Assert.That(first.IsEnabled, Is.False);
            Assert.That(first.Interval, Is.EqualTo(AtmosWorld.DefaultTickRate / 20), "zero means the declared rate");
            Assert.That(world.Solvers.TryGet(out PipelineFireSolver? _), Is.True);
        });
    }

    [Test]
    public void AddWhileRecording_RecordsOneLayoutOperationAndReplays()
    {
        using var source = CreateWorld(out var simulation, out var chunk);
        var start = source.CaptureCheckpoint();
        source.StartRecording();
        source.Tick();
        var counter = source.Solvers.Add<PipelineCounterSolver>(before: AtmosBuiltInSolvers.EulerFlow);
        source.Tick();
        simulation.AddGasToVoxel(chunk, 0, 0, 1f, 300f);
        source.Tick();
        source.Tick();

        var expected = source.ComputeStateHash();
        var recording = source.StopRecording();
        var layoutOperations = recording.Operations
            .Where(static op => op.Code == AtmosWorldOperationCode.SetSolverLayout)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(layoutOperations, Has.Length.EqualTo(1));
            Assert.That(
                recording.Operations.Select(static op => op.Code),
                Has.None.EqualTo(AtmosWorldOperationCode.SetSolverState),
                "the constructor state is the baseline, not a host edit");
            Assert.That(layoutOperations[0].AfterTick, Is.EqualTo(1UL));
            Assert.That(counter.Ticks, Is.EqualTo(3));
        });

        using var replay = CreateWorld();
        replay.ReplayTo(start, recording);

        Assert.Multiple(() =>
        {
            Assert.That(replay.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(replay.Solvers.Get<PipelineCounterSolver>().Ticks, Is.EqualTo(3));
            Assert.That(replay.Solvers.Steps[0].Name, Is.EqualTo(PipelineCounterSolver.Name));
        });
    }

    [Test]
    public void StatefulCatalogSolverAddedMidRecording_ReplaysHostEdits()
    {
        using var source = CreateWorld();
        var start = source.CaptureCheckpoint();
        source.StartRecording();
        source.Tick();
        var counter = source.Solvers.Add<PipelineCounterSolver>();
        counter.Rate = 3f;
        source.Tick();
        source.Tick();

        var expected = source.ComputeStateHash();
        var recording = source.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(
                recording.Operations.Select(static op => op.Code),
                Is.EqualTo(new[] { AtmosWorldOperationCode.SetSolverLayout, AtmosWorldOperationCode.SetSolverState }));
            Assert.That(counter.Total, Is.EqualTo(6f));
        });

        using var replay = CreateWorld();
        replay.ReplayTo(start, recording);

        var replayed = replay.Solvers.Get<PipelineCounterSolver>();
        Assert.Multiple(() =>
        {
            Assert.That(replay.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(replayed, Is.Not.SameAs(counter));
            Assert.That(replayed.Rate, Is.EqualTo(3f));
            Assert.That(replayed.Total, Is.EqualTo(6f));
        });
    }

    [Test]
    public void RemoveWhileRecording_RecordsOneLayoutOperationAndReplays()
    {
        using var source = CreateWorld();
        var counter = source.Solvers.Add<PipelineCounterSolver>();
        var fire = source.Solvers.Add<PipelineFireSolver>();
        source.Tick();
        var start = source.CaptureCheckpoint();
        source.StartRecording();
        source.Tick();
        counter.Rate = 2f;
        Assert.That(source.Solvers.Remove<PipelineCounterSolver>(), Is.True);
        Assert.That(source.Solvers.Unregister(PipelineFireSolver.Name), Is.True);
        source.Tick();

        var expected = source.ComputeStateHash();
        var recording = source.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(
                recording.Operations.Select(static op => op.Code),
                Is.EqualTo(new[] { AtmosWorldOperationCode.SetSolverLayout, AtmosWorldOperationCode.SetSolverLayout }),
                "an edit to a stage removed before the boundary is not recorded");
            Assert.That(fire.DisposeCount, Is.Zero, "the world keeps the instance");
        });

        using var replay = CreateWorld();
        replay.Solvers.Add<PipelineCounterSolver>();
        var replayFire = replay.Solvers.Add<PipelineFireSolver>();
        replay.ReplayTo(start, recording);

        Assert.Multiple(() =>
        {
            Assert.That(replay.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(replay.Solvers.TryGet(out PipelineCounterSolver? _), Is.False);
            Assert.That(replay.Solvers.TryGet(out PipelineFireSolver? _), Is.False);
            Assert.That(replayFire.DisposeCount, Is.Zero, "the world keeps the instance");
        });
    }

    [Test]
    public void RemoveThenAdd_ReturnsTheSameInstanceStartedOver()
    {
        using var world = CreateWorld();
        var solver = world.Solvers.Add<PipelineReuseSolver>();
        solver.Rate = 5f;
        world.Tick();
        solver.Note = "kept";
        Assert.That(solver.Scratch, Is.Not.Empty);

        Assert.That(world.Solvers.Remove<PipelineReuseSolver>(), Is.True);
        Assert.That(world.Solvers.TryGet(out PipelineReuseSolver? _), Is.False);
        int restored = solver.RestoredCount;
        var again = world.Solvers.Add<PipelineReuseSolver>();

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.SameAs(solver));
            Assert.That(world.Solvers.Get<PipelineReuseSolver>(), Is.SameAs(solver));
            Assert.That(solver.Rate, Is.EqualTo(2f), "the constructor state");
            Assert.That(solver.Ticks, Is.Zero, "the constructor state");
            Assert.That(solver.Scratch, Is.Empty, "the scratch reset");
            Assert.That(solver.Note, Is.EqualTo("kept"), "a [NumosIgnore] member keeps its value");
            Assert.That(solver.RestoredCount, Is.EqualTo(restored + 1));
            Assert.That(solver.SeenByOnRestored, Is.EqualTo((0, 0)), "the hook runs after the state and scratch resets");
            Assert.That(solver.DisposeCount, Is.Zero);
        });
    }

    [Test]
    public void RemoveThenAddWhileRecording_ReplaysWithTheSameInstance()
    {
        using var world = CreateWorld();
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        var solver = world.Solvers.Add<PipelineReuseSolver>();
        solver.Rate = 3f;
        world.Tick();
        world.Solvers.Remove<PipelineReuseSolver>();
        world.Tick();
        world.Solvers.Add<PipelineReuseSolver>();
        world.Tick();
        var expected = world.ComputeStateHash();
        var recording = world.StopRecording();
        int restored = solver.RestoredCount;

        world.ReplayTo(start, recording);

        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Get<PipelineReuseSolver>(), Is.SameAs(solver));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(solver.Rate, Is.EqualTo(2f));
            Assert.That(solver.Ticks, Is.EqualTo(1));
            Assert.That(solver.RestoredCount, Is.EqualTo(restored + 2), "each replayed Add puts the kept instance back");
        });
    }

    [Test]
    public void RestoreToBeforeTheAdd_ThenReplay_KeepsTheInstance()
    {
        using var world = CreateWorld();
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        world.Tick();
        var counter = world.Solvers.Add<PipelineCounterSolver>();
        counter.Rate = 3f;
        world.Tick();
        world.Tick();
        var expected = world.ComputeStateHash();
        var recording = world.StopRecording();

        world.RestoreCheckpoint(start);
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.TryGet(out PipelineCounterSolver? _), Is.False);
            Assert.That(world.ComputeStateHash(), Is.EqualTo(start.ComputeStateHash()));
        });

        world.ReplayTo(start, recording);
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Get<PipelineCounterSolver>(), Is.SameAs(counter));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(counter.Rate, Is.EqualTo(3f));
            Assert.That(counter.Total, Is.EqualTo(6f));
        });
    }

    [Test]
    public void Restore_PutsTheKeptInstanceBackWithTheCheckpointState()
    {
        using var world = CreateWorld();
        var solver = world.Solvers.Add<PipelineReuseSolver>();
        solver.Rate = 4f;
        world.Tick();
        var checkpoint = world.CaptureCheckpoint();
        world.Solvers.Remove<PipelineReuseSolver>();
        solver.Note = "kept";
        int restored = solver.RestoredCount;

        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Get<PipelineReuseSolver>(), Is.SameAs(solver));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
            Assert.That(solver.Rate, Is.EqualTo(4f));
            Assert.That(solver.Ticks, Is.EqualTo(1));
            Assert.That(solver.Note, Is.EqualTo("kept"));
            Assert.That(solver.RestoredCount, Is.EqualTo(restored + 1), "the restore notifies the instance once");
            Assert.That(solver.SeenByOnRestored, Is.EqualTo((1, 0)), "the hook sees the checkpoint state");
        });
    }

    [Test]
    public void TimelineSeek_BeforeAndAfterTheAdd_KeepsTheInstance()
    {
        using var world = CreateWorld(out var simulation, out var chunk);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        var counter = world.Solvers.Add<PipelineCounterSolver>();
        simulation.AddGasToVoxel(chunk, 0, 0, 1f, 300f);
        for (int tick = 0; tick < 4; tick++)
            world.Tick();

        var head = world.ComputeStateHash();
        ulong headTick = world.TimelinePosition.Tick;

        timeline.SeekTick(1);
        Assert.That(world.Solvers.TryGet(out PipelineCounterSolver? _), Is.False);

        timeline.SeekTick(headTick);
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Get<PipelineCounterSolver>(), Is.SameAs(counter));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
        });

        timeline.SeekTick(1);
        timeline.ReturnToHead();
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Get<PipelineCounterSolver>(), Is.SameAs(counter));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
            Assert.That(counter.Ticks, Is.EqualTo(4));
        });
    }

    [Test]
    public void KeptInstance_StillBelongsToItsWorld()
    {
        using var first = CreateWorld();
        using var second = CreateWorld();
        var solver = first.Solvers.Add<PipelineReuseSolver>();
        first.Solvers.Remove<PipelineReuseSolver>();

        Assert.Multiple(() =>
        {
            Assert.That(
                () => second.Solvers.Register(PipelineReuseSolver.Name, solver),
                Throws.InvalidOperationException.With.Message.Contain("another world"));
            Assert.That(() => solver.Bump(1), Throws.InvalidOperationException.With.Message.Contain("not a stage"));
        });

        first.Solvers.Add<PipelineReuseSolver>();
        solver.Bump(1);
        Assert.That(solver.Ticks, Is.EqualTo(1));
    }

    [Test]
    public void StatefulCatalogInstance_CannotJoinASecondLiveWorld()
    {
        using var first = CreateWorld();
        using var second = CreateWorld();
        var counter = first.Solvers.Add<PipelineCounterSolver>();

        Assert.That(
            () => second.Solvers.Register(PipelineCounterSolver.Name, counter),
            Throws.InvalidOperationException.With.Message.Contain("another world"),
            "while a stage holds it");

        first.Solvers.Remove<PipelineCounterSolver>();
        Assert.That(
            () => second.Solvers.Register(PipelineCounterSolver.Name, counter),
            Throws.InvalidOperationException.With.Message.Contain("another world"),
            "while the world keeps it");
    }

    [Test]
    public void Recording_StillRejectsHostRegistrationAndRemoval()
    {
        using var world = CreateWorld();
        world.Solvers.Register("tests/hosted", new PlainSolver());
        world.StartRecording();

        Assert.Multiple(() =>
        {
            Assert.That(() => world.Solvers.Register("tests/other", new PlainSolver()), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.Register("tests/delegate", static _ => { }), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.Unregister("tests/hosted"), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.Remove<PlainSolver>(), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.Unregister(AtmosBuiltInSolvers.GasReactions), Throws.InvalidOperationException);
        });

        Assert.That(world.StopRecording().Operations, Is.Empty);
    }

    [Test]
    public void Unregister_OfAMissingName_ReturnsFalseWhetherOrNotTheWorldRecords()
    {
        using var world = CreateWorld();
        Assert.That(world.Solvers.Unregister("tests/missing"), Is.False);

        world.StartRecording();
        Assert.That(world.Solvers.Unregister("tests/missing"), Is.False);
        Assert.That(world.StopRecording().Operations, Is.Empty);
    }

    [Test]
    public void Replay_OfALayoutNamingAnUnknownSolver_FailsAndNamesIt()
    {
        using var world = CreateWorld();
        var start = world.CaptureCheckpoint();
        var stages = world.Solvers.Steps
            .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled, step.Interval))
            .Append(new AtmosWorldSolverLayoutEntry("numos-tests/pipeline/unknown", true, 1));
        var position = new AtmosTimelinePosition(start.Position.Tick, start.Position.OperationSequence + 1);
        var operations = new[]
        {
            new AtmosWorldRecordedOperation(position, new SetAtmosWorldSolverLayoutOperation(stages))
        };

        Assert.That(
            () => world.ReplayTo(start, operations, position),
            Throws.ArgumentException.With.Message.Contain("numos-tests/pipeline/unknown"));
    }

    [Test]
    public void StatefulHostInstance_CanBeInOneLiveWorldOnly()
    {
        var solver = new CounterSolver();
        var first = CreateWorld();
        using var second = CreateWorld();
        first.Solvers.Register("tests/counter", solver);

        Assert.That(
            () => second.Solvers.Register("tests/counter", solver),
            Throws.InvalidOperationException.With.Message.Contain(nameof(CounterSolver)));

        first.Solvers.Unregister("tests/counter");
        Assert.That(() => second.Solvers.Register("tests/counter", solver), Throws.Nothing);
        Assert.That(() => first.Solvers.Register("tests/counter", solver), Throws.InvalidOperationException);

        first.Dispose();
        using var third = CreateWorld();
        second.Dispose();
        Assert.That(() => third.Solvers.Register("tests/counter", solver), Throws.Nothing, "a disposed world releases it");
    }

    [Test]
    public void StatelessHostInstance_CanBeSharedBetweenWorlds()
    {
        var solver = new PlainSolver();
        using var first = CreateWorld();
        using var second = CreateWorld();
        first.Solvers.Register("tests/plain", solver);

        Assert.That(() => second.Solvers.Register("tests/plain", solver), Throws.Nothing);
    }

    [Test]
    public void KeptInstanceMadeByARestore_ResetsAgainstTheCurrentGasRegistry()
    {
        // The restore makes the instance while the target world still lacks the fuel gas. The reset on the next Add
        // reads the constructor state with the registry the world has then, which has the gas.
        using var source = CreateWorld(CreateFuelConfig());
        source.Solvers.Add<PipelineFuelSolver>();
        var checkpoint = source.CaptureCheckpoint();
        using var target = CreateWorld();
        target.RestoreCheckpoint(checkpoint);
        var solver = target.Solvers.Get<PipelineFuelSolver>();
        target.Solvers.Remove<PipelineFuelSolver>();

        Assert.That(() => target.Solvers.Add<PipelineFuelSolver>(), Throws.Nothing);
        Assert.Multiple(() =>
        {
            Assert.That(target.Solvers.Get<PipelineFuelSolver>(), Is.SameAs(solver));
            Assert.That(solver.Fuel.Name, Is.EqualTo(PipelineFuelSolver.FuelName));
        });
    }

    [Test]
    public void RestoreOfAKeptInstanceMadeByARestore_ResetsAgainstTheCheckpointGasRegistry()
    {
        using var source = CreateWorld(CreateFuelConfig());
        source.Solvers.Add<PipelineFuelSolver>();
        var checkpoint = source.CaptureCheckpoint();
        using var target = CreateWorld();
        target.RestoreCheckpoint(checkpoint);
        target.Solvers.Remove<PipelineFuelSolver>();

        Assert.That(() => target.RestoreCheckpoint(checkpoint), Throws.Nothing);
        Assert.That(target.ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
    }

    [Test]
    public void FirstAdd_OfASolverWhoseConstructorNamesAMissingGas_Throws()
    {
        using var world = CreateWorld();

        Assert.That(
            () => world.Solvers.Add<PipelineFuelSolver>(),
            Throws.TypeOf<InvalidDataException>()
                .With.Message.Contain(PipelineFuelSolver.Name)
                .And.Message.Contain(PipelineFuelSolver.FuelName));
        Assert.That(world.Solvers.TryGet(out PipelineFuelSolver? _), Is.False);

        world.SetAtmosConfig(CreateFuelConfig());
        Assert.That(() => world.Solvers.Add<PipelineFuelSolver>(), Throws.Nothing, "a failed Add keeps no instance");
    }

    [Test]
    public void OnRestoredCount_IsTheSameLiveInASameWorldReplayAndInAFreshWorld()
    {
        // The live run and a fresh world make the instance at the first Add, and a same-world replay puts the kept
        // instance back. Each inserted stage gets the hook, so all three count the same.
        using var world = CreateWorld();
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        var solver = world.Solvers.Add<PipelineReuseSolver>();
        world.Tick();
        world.Solvers.Remove<PipelineReuseSolver>();
        world.Tick();
        world.Solvers.Add<PipelineReuseSolver>();
        world.Tick();
        var recording = world.StopRecording();
        int live = solver.RestoredCount;

        world.ReplayTo(start, recording);
        int sameWorld = solver.RestoredCount - live;

        var archive = new AtmosWorldReplayArchive(start, recording, start.ComputeStateHash(), world.ComputeStateHash());
        using var file = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(
            file,
            new NumosWorldReplayDocument(
                new NumosReplayMetadata("Hooks", DateTimeOffset.UnixEpoch, "tests", "1.0.0", "1.0.0"),
                archive));
        file.Position = 0;
        var loaded = NumosWorldReplaySerializer.Deserialize(file).Replay;
        using var fresh = CreateWorld();
        fresh.ReplayTo(loaded.InitialCheckpoint, loaded.Recording);

        Assert.Multiple(() =>
        {
            Assert.That(live, Is.EqualTo(2), "each Add calls the hook once");
            Assert.That(sameWorld, Is.EqualTo(live));
            Assert.That(fresh.Solvers.Get<PipelineReuseSolver>().RestoredCount, Is.EqualTo(live));
            Assert.That(fresh.ComputeStateHash(), Is.EqualTo(world.ComputeStateHash()));
        });
    }

    [Test]
    public void OnRestored_CannotChangeTheLayout()
    {
        // A hook that changed the layout recorded live, and the same change then failed in replay.
        using var world = CreateWorld();
        world.StartRecording();
        world.Solvers.Add<PipelineHookSolver>();
        world.Solvers.Remove<PipelineHookSolver>();
        PipelineHookSolver.Hook = () => world.Solvers.Remove<PipelineHookSolver>();
        try
        {
            Assert.That(
                () => world.Solvers.Add<PipelineHookSolver>(),
                Throws.InvalidOperationException.With.Message.EqualTo(
                    "The solver layout cannot change inside OnRestored."));
        }
        finally
        {
            PipelineHookSolver.Hook = null;
        }

        world.StopRecording();
        Assert.That(world.Solvers.TryGet(out PipelineHookSolver? _), Is.True, "the stage stays in the pipeline");
    }

    [Test]
    public void Register_RejectsTheWorldsCatalogInstance()
    {
        using var world = CreateWorld();
        var fire = world.Solvers.Add<PipelineFireSolver>();
        var reuse = world.Solvers.Add<PipelineReuseSolver>();
        world.Solvers.Remove<PipelineFireSolver>();

        Assert.Multiple(() =>
        {
            Assert.That(
                () => world.Solvers.Register("my-x", fire),
                Throws.InvalidOperationException.With.Message.EqualTo(
                    $"This instance is this world's catalog instance of '{PipelineFireSolver.Name}'. Use " +
                    $"Add<{nameof(PipelineFireSolver)}>() to put it back."),
                "a kept instance");
            Assert.That(
                () => world.Solvers.Register("my-y", world.Solvers.Get<PipelineReuseSolver>()),
                Throws.InvalidOperationException.With.Message.Contain(PipelineReuseSolver.Name),
                "an active instance");
            Assert.That(IndexOf(world.Solvers.Steps, "my-x"), Is.EqualTo(-1));
            Assert.That(IndexOf(world.Solvers.Steps, "my-y"), Is.EqualTo(-1));
        });

        Assert.That(world.Solvers.Add<PipelineFireSolver>(), Is.SameAs(fire));
        Assert.That(reuse, Is.SameAs(world.Solvers.Get<PipelineReuseSolver>()));
    }

    [Test]
    public void Register_RejectsAStatefulInstanceUnderASecondName()
    {
        using var world = CreateWorld();
        var solver = new CounterSolver();
        world.Solvers.Register("tests/counter", solver);

        Assert.That(
            () => world.Solvers.Register("tests/counter-again", solver),
            Throws.InvalidOperationException.With.Message.Contain("tests/counter"));
        Assert.That(IndexOf(world.Solvers.Steps, "tests/counter-again"), Is.EqualTo(-1));
    }

    private static AtmosWorld CreateWorld()
    {
        return CreateWorld(out _, out _);
    }

    private static AtmosWorld CreateWorld(AtmosConfig config)
    {
        var world = new AtmosWorld(config);
        var simulation = world.CreateSimulation(1, 1, 1);
        simulation.SetChunkClassification(simulation.CreateAndRegisterChunk(Int3.Zero), new VoxelClassification(1));
        return world;
    }

    private static TestAtmosConfig CreateFuelConfig()
    {
        var config = new TestAtmosConfig();
        config.GasRegistry.Add(TestGases.Create(PipelineFuelSolver.FuelName));
        return config;
    }

    private static AtmosWorld CreateWorld(out AtmosSimulation simulation, out AtmosChunkHandle chunk)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        simulation = world.CreateSimulation(1, 1, 1);
        chunk = simulation.CreateAndRegisterChunk(Int3.Zero);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        return world;
    }

    private static int IndexOf(IReadOnlyList<AtmosWorldSolverStep> steps, string name)
    {
        for (int index = 0; index < steps.Count; index++)
        {
            if (steps[index].Name == name)
                return index;
        }

        return -1;
    }

    private static AtmosWorldSolverStep StepOf(AtmosWorld world, string name)
    {
        return world.Solvers.Steps.Single(step => step.Name == name);
    }

    private sealed class PlainSolver : IAtmosWorldSolver
    {
        public void Solve(AtmosWorldSolverContext context)
        {
        }
    }

    private sealed class HostDisposableSolver : IAtmosWorldSolver, IDisposable
    {
        [NumosIgnore] public int DisposeCount { get; private set; }

        public void Dispose() => DisposeCount++;

        public void Solve(AtmosWorldSolverContext context)
        {
        }
    }
}

[AtmosSolver(Name, After = AtmosBuiltInSolvers.Thermodynamics, RunsPerSecond = 20, Neighbors = AtmosSolverNeighbors.All)]
public sealed partial class PipelineFireSolver : IAtmosWorldSolver, IDisposable
{
    public const string Name = "numos-tests/pipeline/fire";

    [NumosIgnore] public int DisposeCount { get; private set; }

    public void Dispose() => DisposeCount++;

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

/// <summary>
///     A solver with a hand-built descriptor that sets no rate, which an [AtmosSolver] class can only do with a warning.
/// </summary>
public sealed class PipelineQuietSolver : IAtmosWorldSolver
{
    public const string Name = "numos-tests/pipeline/quiet";

    public static readonly AtmosSolverDescriptor Descriptor =
        new(Name, typeof(PipelineQuietSolver), static () => new PipelineQuietSolver());

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

/// <summary>
///     Has a member with each state attribute, so a test can find which members a kept instance resets when a layout
///     puts it back.
/// </summary>
[AtmosSolver(Name, Interval = 1)]
public sealed partial class PipelineReuseSolver : IAtmosWorldSolver, IDisposable
{
    public const string Name = "numos-tests/pipeline/reuse";

    [NumosSerialize] public float Rate = 2f;
    [NumosSerialize] public int Ticks;
    [NumosScratch] public readonly List<int> Scratch = [];
    [NumosIgnore] public string? Note;
    [NumosIgnore] public int RestoredCount { get; private set; }
    [NumosIgnore] public (int Ticks, int Scratch) SeenByOnRestored { get; private set; }
    [NumosIgnore] public int DisposeCount { get; private set; }

    [SolverCommand]
    public partial void Bump(int amount);

    public void Dispose() => DisposeCount++;

    public void OnRestored()
    {
        RestoredCount++;
        SeenByOnRestored = (Ticks, Scratch.Count);
    }

    public void Solve(AtmosWorldSolverContext context)
    {
        Ticks++;
        Scratch.Add(Ticks);
    }

    private void ApplyBump(int amount)
    {
        Ticks += amount;
    }
}

/// <summary>
///     Adds <see cref="Rate" /> to <see cref="Total" /> every tick.
/// </summary>
[AtmosSolver(Name, Interval = 1)]
public sealed partial class PipelineCounterSolver : IAtmosWorldSolver
{
    public const string Name = "numos-tests/pipeline/counter";

    [NumosSerialize] public float Rate = 1f;
    [NumosSerialize] public float Total;
    [NumosSerialize] public int Ticks { get; private set; }

    public void Solve(AtmosWorldSolverContext context)
    {
        Total += Rate;
        Ticks++;
    }
}

/// <summary>
///     Names a gas in its constructor that <see cref="TestAtmosConfig" /> lacks.
/// </summary>
[AtmosSolver(Name, Interval = 1)]
public sealed partial class PipelineFuelSolver : IAtmosWorldSolver
{
    public const string Name = "numos-tests/pipeline/fuel";
    public const string FuelName = "numos-tests/late-gas";

    [NumosSerialize] public GasProperties Fuel = TestGases.Create(FuelName);

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}

/// <summary>
///     Runs <see cref="Hook" /> from <see cref="OnRestored" />. A test sets the hook only after the world makes the
///     instance, so it is static.
/// </summary>
[AtmosSolver(Name, Interval = 1)]
public sealed partial class PipelineHookSolver : IAtmosWorldSolver
{
    public const string Name = "numos-tests/pipeline/hook";

    public static Action? Hook;

    public void OnRestored() => Hook?.Invoke();

    public void Solve(AtmosWorldSolverContext context)
    {
    }
}
