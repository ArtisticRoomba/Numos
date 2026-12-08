using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Serialization;
using Numos.Tests;
using Numos.Testing;

namespace Numos.Engine.Tests;

/// <summary>
///     The engine with no content package. This assembly references <c>Numos.API</c>, <c>Numos.Serialization</c> and
///     <c>Numos.Testing</c>, and defines its own stages.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EngineTests
{
    private const int Ticks = 120;

    [Test]
    public void NumosSolvers_IsNotInTheTestOutput_AndNotLoaded()
    {
        using var world = CreateWorld();
        Tick(world, 10);

        Assert.Multiple(() =>
        {
            Assert.That(
                AppDomain.CurrentDomain.GetAssemblies().Select(static assembly => assembly.GetName().Name),
                Does.Not.Contain("Numos.Solvers"));
            Assert.That(File.Exists(Path.Combine(AppContext.BaseDirectory, "Numos.Solvers.dll")), Is.False);
        });
    }

    [Test]
    public void ANewWorld_WithNoDefaultLayout_ThrowsTheDocumentedMessage()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AtmosSolverLayoutCatalog.Default, Is.Null);
            Assert.That(
                () => new AtmosWorld(new TestAtmosConfig()),
                Throws.InvalidOperationException.With.Message.Contains("No default solver layout is registered")
                    .And.Message.Contains("EnsureRegistered"));
            Assert.That(() => new AtmosSimulation(new TestAtmosConfig()), Throws.InvalidOperationException);
        });
    }

    [Test]
    public void TheTestLayout_IsInTheCatalog_WithoutBeingTheDefault()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AtmosSolverLayoutCatalog.Names, Does.Contain(EngineLayout.Layout.Name));
            Assert.That(AtmosSolverLayoutCatalog.Default, Is.Null);
        });
    }

    [Test]
    public void AWorldWithTheTestLayout_Ticks_AndRunsBothStages()
    {
        using var world = CreateWorld();
        var simulation = world.Simulations[0];
        float before = SimMetrics.TotalMoles(simulation, new AtmosChunkHandle(Int3.Zero));

        Tick(world, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(
                world.Solvers.Steps.Select(static step => step.Name),
                Is.EqualTo(EngineLayout.Layout.Stages));
            Assert.That(world.Solvers.Get<RunCounterSolver>().Runs, Is.EqualTo(Ticks));
            Assert.That(
                SimMetrics.TotalMoles(simulation, new AtmosChunkHandle(Int3.Zero)),
                Is.EqualTo(before).Within(1e-3f),
                "the shift moves gas within the chunk");
        });

        var snapshot = simulation.GetChunkSnapshot(new AtmosChunkHandle(Int3.Zero));
        Assert.Multiple(() =>
        {
            Assert.That(SimMetrics.Moles(snapshot, 0, 0), Is.EqualTo(0f).Within(1e-3f), "voxel 0 started with 1 mole");
            Assert.That(SimMetrics.Moles(snapshot, 0, 1), Is.EqualTo(3f).Within(1e-3f), "voxel 1 started with 2 moles");
        });
    }

    [Test]
    public void ACheckpointRoundTrip_RestoresTheStateHash_AndTheSolverState()
    {
        using var world = CreateWorld();
        Tick(world, 30);
        var checkpoint = world.CaptureCheckpoint();
        var hash = world.ComputeStateHash();
        int runs = world.Solvers.Get<RunCounterSolver>().Runs;

        Tick(world, 25);
        Assert.That(world.ComputeStateHash(), Is.Not.EqualTo(hash));

        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
            Assert.That(world.Solvers.Get<RunCounterSolver>().Runs, Is.EqualTo(runs));
        });

        using var other = CreateWorld();
        other.RestoreCheckpoint(checkpoint);
        Assert.That(other.ComputeStateHash(), Is.EqualTo(hash));
    }

    [Test]
    public void ANumosFile_RoundTrips_AndReplaysToTheRecordedHead()
    {
        var archive = AtmosReplayCheck.Run(CreateWorld, EditGas, Ticks).Archive;
        Assert.That(archive, Is.Not.Null);

        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(
            stream,
            new NumosWorldReplayDocument(
                new NumosReplayMetadata("Engine", DateTimeOffset.UnixEpoch, "tests", "1", "0", "fixture"),
                archive!));
        stream.Position = 0;
        var loaded = NumosWorldReplaySerializer.Deserialize(stream);

        using var world = CreateWorld();
        world.ReplayTo(loaded.Replay.InitialCheckpoint, loaded.Replay.Recording);

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Replay.HeadStateHash, Is.EqualTo(archive!.HeadStateHash));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(archive.HeadStateHash));
        });
    }

    [Test]
    public void AGasComponent_SurvivesACheckpointRoundTrip()
    {
        using var world = CreateWorldWithComponent();
        var checkpoint = world.CaptureCheckpoint();
        var hash = world.ComputeStateHash();

        using var other = CreateWorld();
        other.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(other.ComputeStateHash(), Is.EqualTo(hash));
            Assert.That(other.Config.GasRegistry.TryGetComponent(1, out TestRadiationGas component), Is.True);
            Assert.That(component.Absorption, Is.EqualTo(0.3f));
            Assert.That(other.Config.GetGasComponents<TestRadiationGas>().Has(0), Is.False);
        });
    }

    [Test]
    public void AGasComponent_SurvivesANumosFileRoundTrip()
    {
        var archive = AtmosReplayCheck.Run(CreateWorldWithComponent, EditGas, Ticks).Archive;
        Assert.That(archive, Is.Not.Null);

        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(
            stream,
            new NumosWorldReplayDocument(
                new NumosReplayMetadata("Engine", DateTimeOffset.UnixEpoch, "tests", "1", "0", "fixture"),
                archive!));
        stream.Position = 0;
        var loaded = NumosWorldReplaySerializer.Deserialize(stream);

        using var world = CreateWorld();
        world.ReplayTo(loaded.Replay.InitialCheckpoint, loaded.Replay.Recording);

        Assert.Multiple(() =>
        {
            Assert.That(world.Config.GasRegistry.TryGetComponent(1, out TestRadiationGas component), Is.True);
            Assert.That(component.Absorption, Is.EqualTo(0.3f));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(archive!.HeadStateHash));
        });
    }

    [Test]
    public void TheReplayCheck_PassesOnAShortRecordedScript()
    {
        var result = AtmosReplayCheck.Run(CreateWorld, EditGas, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => string.Join(Environment.NewLine, result.Failures));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    // The gas-shift stage moves gas only in awake chunks, so a replay that missed a classification wake would
    // reach a different state hash.
    [Test]
    public void TheReplayCheck_PassesWhenClassificationEditsWakeSleepingChunks()
    {
        var result = AtmosReplayCheck.Run(CreateWorld, EditClassification, Ticks);

        using var direct = CreateWorld();
        var simulation = direct.Simulations[0];
        simulation.SleepChunk(new AtmosChunkHandle(Int3.PosX));
        simulation.SetVoxelClassification(new AtmosChunkHandle(Int3.Zero), 3, 2, 0, VoxelClassification.RoomSolid);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => string.Join(Environment.NewLine, result.Failures));
            Assert.That(
                simulation.GetChunkSnapshot(new AtmosChunkHandle(Int3.PosX)).IsAwake,
                Is.True,
                "the edited voxel sits on the face toward +X");
        });
    }

    private static void EditClassification(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var origin = new AtmosChunkHandle(Int3.Zero);
        var east = new AtmosChunkHandle(Int3.PosX);
        switch (tick)
        {
            case 10:
                simulation.SleepChunk(origin);
                simulation.SleepChunk(east);
                break;
            case 20:
                simulation.SetVoxelClassification(origin, 3, 2, 0, VoxelClassification.RoomSolid);
                break;
            case 40:
                simulation.SleepChunk(origin);
                simulation.SleepChunk(east);
                break;
            case 50:
                simulation.EditVoxelBox(
                    new Int3(3, 0, 0),
                    new Int3(4, 1, 0),
                    new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid });
                break;
        }
    }

    private static void Tick(AtmosWorld world, int count)
    {
        for (int tick = 0; tick < count; tick++)
            world.Tick();
    }

    private static AtmosWorld CreateWorld()
    {
        var world = new AtmosWorld(new TestAtmosConfig(), EngineLayout.Layout);
        var simulation = world.CreateSimulation(4, 4, 1);
        foreach (var position in new[] { Int3.Zero, Int3.PosX })
        {
            var chunk = simulation.CreateAndRegisterChunk(position);
            simulation.SetChunkClassification(chunk, new VoxelClassification(1));
            for (ushort voxel = 0; voxel < 16; voxel++)
                simulation.AddGasToVoxel(chunk, voxel, 0, 1f + voxel, 300f);
        }

        return world;
    }

    private static AtmosWorld CreateWorldWithComponent()
    {
        var world = CreateWorld();
        var config = new AtmosConfig(world.Config);
        config.GasRegistry.SetComponent(1, new TestRadiationGas { Absorption = 0.3f });
        world.SetAtmosConfig(config);
        return world;
    }

    private static void EditGas(AtmosWorld world, long tick)
    {
        if (tick == 20)
            world.Simulations[0].AddGasToVoxel(new AtmosChunkHandle(Int3.PosX), 5, 1, 2f, 280f);
    }
}
