using Numos.CoreSim;
using Numos.Maths;
using Numos.Serialization;
using Numos.Solvers.Euler;
using Numos.Solvers.GasReactions;
using Numos.Solvers;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosWorldReplayTests
{
    [Test]
    public void Restore_AcceptsCompatibleInMemoryHistoryThatPortableImportRejects()
    {
        var config = CreateConfig();
        config.SolverConfigurations = [new HandWrittenSettings(3)];
        using var source = new AtmosWorld(config);
        source.CreateSimulation(1, 1, 1);
        var sourceTimeline = new AtmosWorldReplayTimeline(source, 0.05);
        source.Tick();
        var archive = sourceTimeline.CaptureReplay();

        Assert.That(archive.EnsurePortable, Throws.TypeOf<NotSupportedException>());

        using var restoredWorld = new AtmosWorld(config);
        var restored = AtmosWorldReplayTimeline.Restore(restoredWorld, archive, 0.05);
        restored.ReturnToHead();

        Assert.That(restoredWorld.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));

        using var importedWorld = new AtmosWorld(config);
        Assert.That(
            () => AtmosWorldReplayTimeline.Import(importedWorld, archive, 0.05),
            Throws.TypeOf<NotSupportedException>());
    }

    [Test]
    public void Import_AcceptsTheBuiltInEulerFlowConfiguration()
    {
        var config = CreateConfig();
        var euler = new EulerFlowConfig { CourantNumber = 0.4f, AllMachCorrection = true };
        config.SolverConfigurations = [euler];
        using var source = new AtmosWorld(config);
        source.CreateSimulation(1, 1, 1);
        var sourceTimeline = new AtmosWorldReplayTimeline(source, 0.05);
        source.Tick();
        config.SolverConfigurations = [new EulerFlowConfig(euler) { MaxVelocity = 250f }];
        source.SetAtmosConfig(config);
        source.Tick();
        var archive = sourceTimeline.CaptureReplay();

        Assert.That(archive.UnsupportedFeatures, Is.Empty);
        Assert.That(archive.EnsurePortable, Throws.Nothing);

        using var importedWorld = new AtmosWorld(CreateConfig());
        var imported = AtmosWorldReplayTimeline.Import(importedWorld, archive, 0.05);
        imported.ReturnToHead();

        Assert.Multiple(() =>
        {
            Assert.That(importedWorld.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
            Assert.That(importedWorld.Config.TryGetSolverConfiguration(out EulerFlowConfig? restored), Is.True);
            Assert.That(restored!.MaxVelocity, Is.EqualTo(250f));
            Assert.That(restored.CourantNumber, Is.EqualTo(0.4f));
            Assert.That(restored.AllMachCorrection, Is.True);
        });
    }

    [Test]
    public void WorldTimeline_ReplaysSimulationLifecycleAndTopologyToExactHead()
    {
        using var source = new AtmosWorld(CreateConfig());
        var first = source.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(source, 0.05);
        var firstChunk = SimSetup.CreateOpenChunk(first, default);
        var second = source.CreateSimulation(1, 1, 1);
        var secondChunk = SimSetup.CreateOpenChunk(second, default);
        first.AddGasToVoxel(firstChunk, 0, 0, 1f, 300f);
        var portal = source.CreatePortal(
            first.GetCellRef(firstChunk, 0),
            second.GetCellRef(secondChunk, 0));

        source.Tick();
        source.DestroyPortal(portal);
        source.Tick();
        source.DestroySimulation(second);

        var archive = timeline.CaptureReplay();
        using var replay = new AtmosWorld(CreateConfig());
        var imported = AtmosWorldReplayTimeline.Import(replay, archive, 0.05);
        imported.ReturnToHead();

        Assert.Multiple(() =>
        {
            Assert.That(replay.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
            Assert.That(replay.Simulations, Has.Count.EqualTo(1));
            Assert.That(replay.GetLinkSets(), Is.Empty);
            Assert.That(
                archive.Recording.Operations.Select(static operation => operation.Code),
                Does.Contain(AtmosWorldOperationCode.CreateSimulation));

            Assert.That(
                archive.Recording.Operations.Select(static operation => operation.Code),
                Does.Contain(AtmosWorldOperationCode.CreateLinkSet));

            Assert.That(
                archive.Recording.Operations.Select(static operation => operation.Code),
                Does.Contain(AtmosWorldOperationCode.DestroySimulation));
        });
    }

    [Test]
    public void Suspension_RecordsOnlyChangesAndReplaysEachPositionWithinATick()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var start = world.CaptureCheckpoint();
        world.StartRecording();

        Assert.That(simulation.SetSuspended(false), Is.False);
        Assert.That(simulation.SetSuspended(true), Is.True);
        var suspended = world.ComputeStateHash();
        Assert.That(simulation.SetSuspended(true), Is.False);
        Assert.That(simulation.SetSuspended(false), Is.True);
        var resumed = world.ComputeStateHash();
        var recording = world.StopRecording();

        Assert.That(recording.Operations.Select(static op => op.Operation), Is.EqualTo(new[]
        {
            new SetAtmosSimulationSuspendedOperation(simulation.Id, true),
            new SetAtmosSimulationSuspendedOperation(simulation.Id, false)
        }));
        world.ReplayTo(start, recording.Operations, suspended.Position);
        Assert.That(simulation.IsSuspended, Is.True);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(suspended));
        world.ReplayTo(start, recording);
        Assert.That(simulation.IsSuspended, Is.False);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(resumed));
    }

    [Test]
    public void Suspension_ReplayRejectsAReusedSimulationSlotAndRestoresThePreviousState()
    {
        using var world = new AtmosWorld(CreateConfig());
        var original = world.CreateSimulation(1, 1, 1);
        var stale = original.Id;
        world.DestroySimulation(original);
        var replacement = world.CreateSimulation(1, 1, 1);
        Assert.That(replacement.Id.Index, Is.EqualTo(stale.Index));
        Assert.That(replacement.Id.Generation, Is.Not.EqualTo(stale.Generation));

        var start = world.CaptureCheckpoint();
        world.StartRecording();
        replacement.SetSuspended(true);
        var recorded = world.StopRecording().Operations.Single();
        var invalid = recorded with { Operation = new SetAtmosSimulationSuspendedOperation(stale, true) };
        var before = world.ComputeStateHash();

        Assert.That(() => world.ReplayTo(start, [invalid], invalid.Position), Throws.ArgumentException);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
        Assert.That(replacement.IsSuspended, Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Suspension_RestoreUpdatesSolverParticipationOnTheSameGrid(bool gridOnly)
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var counts = new List<int>();
        world.Solvers.Register("participants", context => counts.Add(context.Simulations.Count));
        var running = world.CaptureCheckpoint();
        simulation.SetSuspended(true);
        var suspended = world.CaptureCheckpoint();

        Assert.That(suspended.ComputeStateHash(), Is.Not.EqualTo(running.ComputeStateHash()));
        Assert.That(suspended.Simulations[0].Checkpoint.ComputeStateHash(),
            Is.Not.EqualTo(running.Simulations[0].Checkpoint.ComputeStateHash()));

        Restore(running);
        Assert.That(simulation.IsSuspended, Is.False);
        world.Tick();
        Restore(suspended);
        Assert.That(simulation.IsSuspended, Is.True);
        world.Tick();
        Assert.That(counts, Is.EqualTo(new[] { 1, 0 }));

        void Restore(AtmosWorldCheckpoint checkpoint)
        {
            if (gridOnly)
                simulation.RestoreCheckpoint(checkpoint.Simulations[0].Checkpoint);
            else
                world.RestoreCheckpoint(checkpoint);
        }
    }

    [Test]
    public void Suspension_ArchiveRestoresSleepingPortalAndReplaysResumeInAFreshWorld()
    {
        using var source = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var first = source.CreateSimulation(1, 1, 1);
        var second = source.CreateSimulation(1, 1, 1);
        var a = SimSetup.CreateOpenChunk(first, default);
        var b = SimSetup.CreateOpenChunk(second, default);
        source.CreatePortal(first.GetCellRef(a, 0), second.GetCellRef(b, 0));
        source.Tick();
        first.AddGasToVoxel(a, 0, 0, 2f, 300f);
        first.SleepChunk(a);
        second.SleepChunk(b);
        var sleeping = source.CaptureCheckpoint();
        second.SetSuspended(true);
        var timeline = new AtmosWorldReplayTimeline(source, 1, new AtmosRecordingOptions { HashInterval = 1 });
        source.Tick();
        second.SetSuspended(false);
        var resumed = source.ComputeStateHash();
        source.Tick();
        Assert.That(second.GetVoxelGasMixture(b, 0).GetMoles(0), Is.Positive);

        var metadata = new NumosReplayMetadata("Suspension", DateTimeOffset.UnixEpoch, "tests", "1", "1");
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(metadata, timeline.CaptureReplay()));
        stream.Position = 0;
        var archive = NumosWorldReplaySerializer.Deserialize(stream).Replay;
        using var target = new AtmosWorld(CreateConfig());
        var imported = AtmosWorldReplayTimeline.Import(target, archive);
        var restored = target.Simulations[1];
        Assert.That(restored.IsSuspended, Is.True);
        Assert.That(restored.GetChunkSnapshot(b).IsAwake, Is.False);
        imported.SeekPosition(resumed.Position);
        Assert.That(restored.IsSuspended, Is.False);
        Assert.That(restored.GetChunkSnapshot(b).IsAwake, Is.True);
        Assert.That(target.ComputeStateHash(), Is.EqualTo(resumed));
        imported.ReturnToHead();
        Assert.That(target.ComputeStateHash(), Is.EqualTo(source.ComputeStateHash()));

        // Restoring a running grid must preserve its sleep flags even when a portal becomes usable again.
        restored.SetSuspended(true);
        target.RestoreCheckpoint(sleeping);
        Assert.That(target.ComputeStateHash(), Is.EqualTo(sleeping.ComputeStateHash()));
    }

    [Test]
    public void WorldCheckpoint_ReconcilesMembershipAndPreservesMatchingInstances()
    {
        using var world = new AtmosWorld(CreateConfig());
        var retained = world.CreateSimulation(1, 1, 1);
        var restored = world.CreateSimulation(2, 1, 1);
        SimSetup.CreateOpenChunk(retained, default);
        SimSetup.CreateOpenChunk(restored, default);
        var checkpoint = world.CaptureCheckpoint();
        var restoredId = restored.Id;

        Assert.That(world.DestroySimulation(restored), Is.True);
        var replacement = world.CreateSimulation(1, 1, 1);
        Assert.That(replacement.Id, Is.Not.EqualTo(restoredId));

        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(world.Simulations[0], Is.SameAs(retained));
            Assert.That(() => _ = replacement.ChunkCount, Throws.TypeOf<ObjectDisposedException>());
            Assert.That(world.TryGetSimulation(restoredId, out var recreated), Is.True);
            Assert.That(recreated, Is.Not.SameAs(restored));
            Assert.That(recreated!.ChunkDimensions, Is.EqualTo(new Int3(2, 1, 1)));
        });
    }

    [Test]
    public void Restore_AdoptsTheCheckpointsTransportModel()
    {
        using var legacy = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy);
        var recorded = legacy.CreateSimulation(2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(recorded, default);
        recorded.AddGasToVoxel(chunk, 0, 0, 2f, 300f);
        legacy.Tick();
        var checkpoint = legacy.CaptureCheckpoint();

        using var euler = new AtmosWorld(CreateConfig());
        euler.CreateSimulation(2, 1, 1);
        euler.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(
                euler.Solvers.Steps.Select(static step => step.Name),
                Is.EqualTo(NumosLayouts.Get(AtmosTransportModel.Legacy).Stages));

            Assert.That(euler.ComputeStateHash(), Is.EqualTo(legacy.ComputeStateHash()));
        });
    }

    [Test]
    public void WorldRecording_ReplaysSolverEnablementThroughTheWorldPipeline()
    {
        using var world = new AtmosWorld(CreateConfig());
        world.CreateSimulation(1, 1, 1);
        var checkpoint = world.CaptureCheckpoint();
        world.StartRecording();

        world.Solvers.SetEnabled(NumosStages.EulerFlow, false);
        world.Tick();
        var recording = world.StopRecording();

        Assert.That(
            recording.Operations.Single().Operation,
            Is.EqualTo(new SetAtmosWorldSolverEnabledOperation(NumosStages.EulerFlow, false)));

        world.ReplayTo(checkpoint, recording.Operations, recording.Head);

        Assert.That(
            world.Solvers.Steps.Single(step => step.Name == NumosStages.EulerFlow).IsEnabled,
            Is.False);
    }

    [Test]
    public void WorldReplaySerializer_RoundTripsDeterministicBytes()
    {
        using var world = new AtmosWorld(CreateConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        var firstChunk = SimSetup.CreateOpenChunk(first, default);
        var secondChunk = SimSetup.CreateOpenChunk(second, default);
        world.CreatePortal(first.GetCellRef(firstChunk, 0), second.GetCellRef(secondChunk, 0));
        world.Tick();
        var archive = timeline.CaptureReplay();
        var metadata = new NumosReplayMetadata(
            "World round trip",
            DateTimeOffset.UnixEpoch,
            "tests",
            "1",
            CoreSimBuildInfo.PackageVersion);

        var document = new NumosWorldReplayDocument(metadata, archive);

        using var firstBytes = new MemoryStream();
        using var secondBytes = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(firstBytes, document);
        NumosWorldReplaySerializer.Serialize(secondBytes, document);
        Assert.That(firstBytes.ToArray(), Is.EqualTo(secondBytes.ToArray()));

        firstBytes.Position = 0;
        var restored = NumosWorldReplaySerializer.Deserialize(firstBytes);
        Assert.Multiple(() =>
        {
            Assert.That(restored.Metadata, Is.EqualTo(metadata));
            Assert.That(restored.Replay.InitialStateHash, Is.EqualTo(archive.InitialStateHash));
            Assert.That(restored.Replay.HeadStateHash, Is.EqualTo(archive.HeadStateHash));
            Assert.That(
                restored.Replay.Recording.Operations
                    .Select(static operation => operation.Operation)
                    .OfType<CreateAtmosLinkSetOperation>()
                    .Single().Kind,
                Is.EqualTo(ExplicitLinkSetKind.Portal));
        });

        using var replayWorld = new AtmosWorld(CreateConfig());
        var imported = AtmosWorldReplayTimeline.Import(replayWorld, restored.Replay, 0.05);
        imported.ReturnToHead();
        Assert.That(replayWorld.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
    }

    [Test]
    public void ExplicitLink_CannotDuplicateImplicitCartesianNeighbor()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);

        Assert.That(
            () => world.CreatePortal(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 1)),
            Throws.ArgumentException);
    }

    // No [NumosSerialize] members, so it has no wire format: in-memory restore works, portable files don't.
    private sealed record HandWrittenSettings(int Value) : IAtmosSolverConfiguration
    {
        public string Key => "tests/hand-written";

        public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry) => this;

        public bool SemanticallyEquals(IAtmosSolverConfiguration other) => Equals(other);

        public ulong ComputeStateHash() => unchecked((ulong)Value);
    }

    private static AtmosConfig CreateConfig()
    {
        return new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "Air" }]
        }.WithTransport(0, 0.02f);
    }
}