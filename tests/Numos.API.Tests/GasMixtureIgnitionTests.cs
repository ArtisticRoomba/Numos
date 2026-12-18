using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Serialization;
using Numos.Solvers;
using Numos.Solvers.GasReactions;

namespace Numos.API.Tests;

[TestFixture]
public sealed class GasMixtureIgnitionTests
{
    private static AtmosWorld CreateWorld()
    {
        var fuel = new GasProperties { Name = "Fuel" };
        var product = new GasProperties { Name = "Product" };
        var fire = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 1f },
            new Dictionary<GasProperties, float> { [product] = 1f },
            20_000f, 800f, 2000f, 1f, 4f, true, false, new HashSet<LinearGasReaction.LinearSpeedFactor>(),
            requiresIgnition: true);
        var config = new AtmosConfig
        {
            GasRegistry = [fuel, product],
            SolverConfigurations = [new GasReactionConfig([fire])]
        };
        return new AtmosWorld(config, NumosLayouts.Euler, 20);
    }

    [Test]
    public void IgniteMergesSourcesAndReplaysFromTheArchive()
    {
        using var world = CreateWorld();
        using var tank = world.CreateGasMixture(1f, 293f);
        tank.SetMoles("Fuel", 10f);
        using var reference = tank.Clone();
        using var unlit = tank.Clone();
        var timeline = new AtmosWorldReplayTimeline(world, 1);
        tank.Ignite(1500f, 0.01f);
        tank.Ignite(400f, 0.1f);
        reference.Ignite(1500f, 0.1f);
        var pending = world.CaptureCheckpoint();
        world.Tick();
        Assert.That(tank.GetMoles("Fuel"), Is.LessThan(unlit.GetMoles("Fuel")));
        Assert.That(tank.GetMoles("Fuel"), Is.EqualTo(reference.GetMoles("Fuel")));
        Assert.That(unlit.GetMoles("Fuel"), Is.EqualTo(10f));
        var expected = world.ComputeStateHash();

        var metadata = new NumosReplayMetadata("Ignition", DateTimeOffset.UnixEpoch, "tests", "1", "1");
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(metadata, timeline.CaptureReplay()));
        stream.Position = 0;
        var archive = NumosWorldReplaySerializer.Deserialize(stream).Replay;
        Assert.That(archive.Recording.Operations.Count(op => op.Operation is AtmosWorldSimulationOperation { Simulation.IsGasMixturePool: true }), Is.EqualTo(6));
        using var imported = CreateWorld();
        AtmosWorldReplayTimeline.Import(imported, archive, 1).ReturnToHead();
        Assert.That(imported.ComputeStateHash(), Is.EqualTo(expected));
        imported.RestoreCheckpoint(pending);
        imported.Tick();
        Assert.That(imported.ComputeStateHash(), Is.EqualTo(expected));
    }

    [Test]
    public void SourceClearsOnAnEmptyPassOrSlotReuse()
    {
        using var world = CreateWorld();
        using var empty = world.CreateGasMixture(1f, 293f);
        empty.Ignite(1500f, 0.1f);
        world.Tick();
        empty.SetMoles("Fuel", 10f);
        var released = world.CreateGasMixture(1f, 293f);
        released.Ignite(1500f, 0.1f);
        released.Dispose();
        using var replacement = world.CreateGasMixture(1f, 293f);
        Assert.That(replacement.Id.Slot, Is.EqualTo(released.Id.Slot));
        replacement.SetMoles("Fuel", 10f);
        world.Tick();
        Assert.That(empty.GetMoles("Fuel"), Is.EqualTo(10f));
        Assert.That(replacement.GetMoles("Fuel"), Is.EqualTo(10f));
    }

    [Test]
    public void ReplayRejectsTheWrongSlotGeneration()
    {
        using var world = CreateWorld();
        using var tank = world.CreateGasMixture(1f, 293f);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        tank.Ignite(1500f, 0.1f);
        var recording = world.StopRecording();
        var first = recording.Operations.First();
        var write = (AtmosWorldSimulationOperation)first.Operation;
        var incorrect = write with { Simulation = write.Simulation with { Generation = write.Simulation.Generation + 1 } };
        var before = world.ComputeStateHash();
        Assert.That(() => world.ReplayTo(start, [first with { Operation = incorrect }], first.Position),
            Throws.TypeOf<InvalidOperationException>());
        Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void InvalidSourcesAndHandlesLeaveNoRecordedWrites()
    {
        using var world = CreateWorld();
        using var live = world.CreateGasMixture(1f, 293f);
        var checkpoint = world.CaptureCheckpoint();
        var stale = world.CreateGasMixture(1f, 293f);
        world.RestoreCheckpoint(checkpoint);
        var disposed = world.CreateGasMixture(1f, 293f);
        disposed.Dispose();
        world.StartRecording();
        var before = world.ComputeStateHash();

        Assert.That(() => live.Ignite(-1f, 0.1f), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => live.Ignite(float.NaN, 0.1f), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => live.Ignite(1500f, 0f), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => live.Ignite(1500f, float.PositiveInfinity), Throws.TypeOf<ArgumentOutOfRangeException>());
        Assert.That(() => stale.Ignite(1500f, 0.1f), Throws.TypeOf<InvalidOperationException>());
        Assert.That(() => disposed.Ignite(1500f, 0.1f), Throws.TypeOf<ObjectDisposedException>());
        Assert.That(world.StopRecording().Operations, Is.Empty);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
    }
}
