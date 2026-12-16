using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosWorldTests
{
    private const string GasName = "TestGas0";

    [Test]
    public void WorldTick_UsesSharedConfigAndTicksSimulationsInStableOrder()
    {
        using var world = new AtmosWorld(CreateConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(first.TickCount, Is.EqualTo(1));
            Assert.That(second.TickCount, Is.EqualTo(1));
            Assert.That(world.TickCount, Is.EqualTo(1));
            Assert.That(world.Simulations, Is.EqualTo(new[] { first, second }));
            Assert.That(ReferenceEquals(first.Config, second.Config), Is.True);
            Assert.That(ReferenceEquals(first.Config, world.Config), Is.True);
        });
    }

    [Test]
    public void DefaultWorld_SharesTheExactCanonicalConfigInstance()
    {
        using var world = new AtmosWorld();
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);

        Assert.Multiple(() =>
        {
            Assert.That(ReferenceEquals(first.Config, world.Config), Is.True);
            Assert.That(ReferenceEquals(second.Config, world.Config), Is.True);
        });
    }

    [Test]
    public void SimulationCreatedAfterTicks_JoinsTheCurrentWorldTimeline()
    {
        using var world = new AtmosWorld(CreateConfig());
        world.Tick();
        world.Tick();

        var simulation = world.CreateSimulation(1, 1, 1);

        Assert.That(simulation.TickCount, Is.EqualTo(world.TickCount));
        world.Tick();
        Assert.That(simulation.TickCount, Is.EqualTo(world.TickCount));
    }

    [Test]
    public void InterSimulationPortal_ActivatesAtTickBoundaryAndConservesGas()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);

        var portal = world.CreatePortal(
            first.GetCellRef(source, 0),
            second.GetCellRef(target, 0),
            ExplicitLinkFlags.GasTransport);

        Assert.That(world.ActiveLinkCount, Is.Zero);
        world.Tick();

        float sourceMoles = SimMetrics.TotalMoles(first, source);
        float targetMoles = SimMetrics.TotalMoles(second, target);
        Assert.Multiple(() =>
        {
            Assert.That(portal.Links.IsValid, Is.True);
            Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
            Assert.That(world.TopologyVersion, Is.EqualTo(1));
            Assert.That(sourceMoles, Is.LessThan(1f));
            Assert.That(targetMoles, Is.GreaterThan(0f));
            Assert.That(sourceMoles + targetMoles, Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void LinkRegistration_CanonicalizesEndpointsAndRejectsDuplicates()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var firstChunk = CreateOpenChunk(simulation);
        var secondChunk = CreateOpenChunk(simulation, new Int3(3, 0, 0));
        var first = simulation.GetCellRef(firstChunk, 0);
        var second = simulation.GetCellRef(secondChunk, 0);

        var handle = world.CreateLinks([new ExplicitLinkDefinition(second, first, ExplicitLinkFlags.GasTransport)]);

        var link = world.GetLinks(handle).Single();
        Assert.Multiple(() =>
        {
            Assert.That(link.First, Is.EqualTo(first));
            Assert.That(link.Second, Is.EqualTo(second));
            Assert.That(
                () => world.CreateLinks([new ExplicitLinkDefinition(first, second)]),
                Throws.ArgumentException);
        });
    }

    [Test]
    public void DestroyedLinkSet_BecomesStaleAndStopsFutureTransfer()
    {
        using var world = new AtmosWorld(CreateConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var handle = world.CreateLinks([new ExplicitLinkDefinition(first.GetCellRef(source, 0), second.GetCellRef(target, 0))]);

        world.Tick();
        world.DestroyLinks(handle);
        world.Tick();
        float afterRemoval = SimMetrics.TotalMoles(second, target);
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(SimMetrics.TotalMoles(second, target), Is.EqualTo(afterRemoval));
            Assert.That(() => world.GetLinks(handle), Throws.ArgumentException);
            Assert.That(() => world.DestroyLinks(handle), Throws.ArgumentException);
        });
    }

    [Test]
    public void MultiplePortalsFromOneCell_CannotOverdrawAnySpecies()
    {
        var config = CreateConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0.5f });
        using var world = new AtmosWorld(config);
        var simulation = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(simulation);
        var firstTarget = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        var secondTarget = CreateOpenChunk(simulation, new Int3(4, 0, 0));
        simulation.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var sourceCell = simulation.GetCellRef(source, 0);
        world.CreateLinks(
        [
            new ExplicitLinkDefinition(sourceCell, simulation.GetCellRef(firstTarget, 0)),
            new ExplicitLinkDefinition(sourceCell, simulation.GetCellRef(secondTarget, 0))
        ]);

        world.Tick();

        float sourceMoles = SimMetrics.TotalMoles(simulation, source);
        float firstMoles = SimMetrics.TotalMoles(simulation, firstTarget);
        float secondMoles = SimMetrics.TotalMoles(simulation, secondTarget);
        Assert.Multiple(() =>
        {
            Assert.That(sourceMoles, Is.GreaterThanOrEqualTo(0f));
            Assert.That(firstMoles, Is.EqualTo(secondMoles).Within(1e-6f));
            Assert.That(sourceMoles + firstMoles + secondMoles, Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void HalfAreaPortal_MovesHalfTheGasOfAFullAreaPortal()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var simulation = world.CreateSimulation(1, 1, 1);
        var fullSource = CreateOpenChunk(simulation);
        var fullTarget = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        var halfSource = CreateOpenChunk(simulation, new Int3(4, 0, 0));
        var halfTarget = CreateOpenChunk(simulation, new Int3(6, 0, 0));
        simulation.AddGasToVoxel(fullSource, 0, GasName, 1f, 300f);
        simulation.AddGasToVoxel(halfSource, 0, GasName, 1f, 300f);
        world.CreatePortal(simulation.GetCellRef(fullSource, 0), simulation.GetCellRef(fullTarget, 0));
        world.CreatePortal(
            simulation.GetCellRef(halfSource, 0),
            simulation.GetCellRef(halfTarget, 0),
            ExplicitLinkFlags.All,
            0.5f);

        world.Tick();

        float fullMoved = SimMetrics.TotalMoles(simulation, fullTarget);
        float halfMoved = SimMetrics.TotalMoles(simulation, halfTarget);
        Assert.Multiple(() =>
        {
            Assert.That(fullMoved, Is.GreaterThan(0f));
            Assert.That(halfMoved, Is.EqualTo(fullMoved * 0.5f));
            Assert.That(SimMetrics.TotalMoles(simulation, fullSource) + fullMoved, Is.EqualTo(1f).Within(1e-5f));
            Assert.That(SimMetrics.TotalMoles(simulation, halfSource) + halfMoved, Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void ClosedPortal_MovesNoGas()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(simulation);
        var target = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        simulation.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        world.CreatePortal(simulation.GetCellRef(source, 0), simulation.GetCellRef(target, 0), ExplicitLinkFlags.All, 0f);

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
            Assert.That(SimMetrics.TotalMoles(simulation, source), Is.EqualTo(1f));
            Assert.That(SimMetrics.TotalMoles(simulation, target), Is.Zero);
        });
    }

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void UnsizedPortal_FollowsTheConfiguredDefaultAreaFraction(AtmosTransportModel model)
    {
        var config = CreateConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { DefaultLinkAreaFraction = 0.5f });
        using var world = new AtmosWorld(config, NumosLayouts.Get(model), 20);
        var simulation = world.CreateSimulation(1, 1, 1);
        var defaultSource = CreateOpenChunk(simulation);
        var defaultTarget = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        var sizedSource = CreateOpenChunk(simulation, new Int3(4, 0, 0));
        var sizedTarget = CreateOpenChunk(simulation, new Int3(6, 0, 0));
        simulation.AddGasToVoxel(defaultSource, 0, GasName, 1f, 300f);
        simulation.AddGasToVoxel(sizedSource, 0, GasName, 1f, 300f);
        world.CreatePortal(simulation.GetCellRef(defaultSource, 0), simulation.GetCellRef(defaultTarget, 0));
        world.CreatePortal(
            simulation.GetCellRef(sizedSource, 0),
            simulation.GetCellRef(sizedTarget, 0),
            ExplicitLinkFlags.All,
            0.5f);

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(SimMetrics.TotalMoles(simulation, defaultTarget), Is.GreaterThan(0f));
            Assert.That(SimMetrics.TotalMoles(simulation, defaultTarget), Is.EqualTo(SimMetrics.TotalMoles(simulation, sizedTarget)));
        });
    }

    [Test]
    public void UnsizedPortal_OnTheLegacyModel_ScalesWithTheGasTransportDefault()
    {
        float Delivered(float fraction)
        {
            var config = CreateConfig();
            config.WithGasTransport(t => new GasTransportConfig(t) { DefaultLinkAreaFraction = fraction });
            using var world = new AtmosWorld(config, NumosLayouts.Legacy, 20);
            var simulation = world.CreateSimulation(1, 1, 1);
            var source = CreateOpenChunk(simulation);
            var target = CreateOpenChunk(simulation, new Int3(2, 0, 0));
            simulation.AddGasToVoxel(source, 0, GasName, 1f, 300f);
            world.CreatePortal(simulation.GetCellRef(source, 0), simulation.GetCellRef(target, 0));
            world.Tick();
            return SimMetrics.TotalMoles(simulation, target);
        }

        float full = Delivered(1f);
        float half = Delivered(0.5f);
        float closed = Delivered(0f);

        Assert.Multiple(() =>
        {
            Assert.That(full, Is.GreaterThan(0f));
            Assert.That(half, Is.GreaterThan(0f).And.LessThan(full));
            Assert.That(closed, Is.Zero);
        });
    }

    [Test]
    public void SeveralHalfAreaPortalsFromOneCell_StillCannotOverdraw()
    {
        var config = CreateConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0.5f });
        using var world = new AtmosWorld(config);
        var simulation = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(simulation);
        simulation.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var sourceCell = simulation.GetCellRef(source, 0);
        // Each half-area portal asks for a quarter of the source, so five of them request more than it holds.
        var targets = new AtmosChunkHandle[5];
        var links = new ExplicitLinkDefinition[targets.Length];
        for (int index = 0; index < targets.Length; index++)
        {
            targets[index] = CreateOpenChunk(simulation, new Int3(2 * (index + 1), 0, 0));
            links[index] = new ExplicitLinkDefinition(
                sourceCell,
                simulation.GetCellRef(targets[index], 0),
                ExplicitLinkFlags.GasTransport,
                0.5f);
        }

        world.CreateLinks(links);

        world.Tick();

        float sourceMoles = SimMetrics.TotalMoles(simulation, source);
        float[] targetMoles = targets.Select(target => SimMetrics.TotalMoles(simulation, target)).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(sourceMoles, Is.GreaterThanOrEqualTo(0f));
            Assert.That(targetMoles, Has.All.EqualTo(targetMoles[0]).Within(1e-6f));
            Assert.That(targetMoles[0], Is.LessThan(0.25f));
            Assert.That(sourceMoles + targetMoles.Sum(), Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void AreaFraction_SurvivesCheckpointRestoreAndReplay()
    {
        using var world = new AtmosWorld(CreateConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        var portal = world.CreatePortal(
            first.GetCellRef(source, 0),
            second.GetCellRef(target, 0),
            ExplicitLinkFlags.All,
            0.5f);

        world.Tick();
        var checkpoint = world.CaptureCheckpoint();
        world.Tick();
        var expected = world.ComputeStateHash();
        var recording = world.StopRecording();

        world.RestoreCheckpoint(checkpoint);
        var restoredLink = world.GetLinks(portal.Links).Single();
        world.ReplayTo(start, recording.Operations, recording.Head);

        Assert.Multiple(() =>
        {
            Assert.That(restoredLink.AreaFraction, Is.EqualTo(0.5f));
            Assert.That(checkpoint.LinkSets.Single().Links.Single().AreaFraction, Is.EqualTo(0.5f));
            Assert.That(world.GetLinks(portal.Links).Single().AreaFraction, Is.EqualTo(0.5f));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
        });
    }

    [Test]
    public void AreaFraction_ContributesToTheStateHash()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(simulation);
        var target = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        var sourceCell = simulation.GetCellRef(source, 0);
        var targetCell = simulation.GetCellRef(target, 0);

        var unsized = world.CreatePortal(sourceCell, targetCell);
        var unsizedHash = world.CaptureCheckpoint().ComputeStateHash();
        world.DestroyPortal(unsized);
        world.CreatePortal(sourceCell, targetCell, ExplicitLinkFlags.All, 1f);
        var sizedHash = world.CaptureCheckpoint().ComputeStateHash();

        Assert.That(sizedHash, Is.Not.EqualTo(unsizedHash));
    }

    [TestCase(float.NaN)]
    [TestCase(-0.01f)]
    [TestCase(1.01f)]
    [TestCase(float.PositiveInfinity)]
    public void InvalidAreaFraction_IsRejected(float areaFraction)
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(simulation);
        var target = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        var sourceCell = simulation.GetCellRef(source, 0);
        var targetCell = simulation.GetCellRef(target, 0);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => world.CreatePortal(sourceCell, targetCell, ExplicitLinkFlags.All, areaFraction),
                Throws.TypeOf<ArgumentOutOfRangeException>());

            Assert.That(
                () => world.CreateLinks([new ExplicitLinkDefinition(sourceCell, targetCell, ExplicitLinkFlags.All, areaFraction)]),
                Throws.TypeOf<ArgumentOutOfRangeException>());

            Assert.That(world.GetLinkSets(), Is.Empty);
        });
    }

    [Test]
    public void RemovingChunk_InvalidatesOnlyIncidentSparseTopology()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var first = CreateOpenChunk(simulation);
        var second = CreateOpenChunk(simulation, new Int3(2, 0, 0));
        var handle = world.CreateLinks([new ExplicitLinkDefinition(simulation.GetCellRef(first, 0), simulation.GetCellRef(second, 0))]);

        world.Tick();

        Assert.That(simulation.UnregisterChunk(first), Is.True);
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(() => world.GetLinks(handle), Throws.ArgumentException);
        });
    }

    [Test]
    public void WorldCheckpoint_RestoresTopologyHandlesAndSimulationState()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var handle = world.CreateLinks([new ExplicitLinkDefinition(first.GetCellRef(source, 0), second.GetCellRef(target, 0))]);

        world.Tick();
        var checkpoint = world.CaptureCheckpoint();
        float checkpointSource = SimMetrics.TotalMoles(first, source);
        float checkpointTarget = SimMetrics.TotalMoles(second, target);

        world.Tick();
        world.DestroyLinks(handle);
        world.Tick();
        Assert.That(world.ActiveLinkCount, Is.Zero);

        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
            Assert.That(world.TopologyVersion, Is.EqualTo(checkpoint.TopologyVersion));
            Assert.That(world.GetLinks(handle), Has.Count.EqualTo(1));
            Assert.That(SimMetrics.TotalMoles(first, source), Is.EqualTo(checkpointSource).Within(1e-6f));
            Assert.That(SimMetrics.TotalMoles(second, target), Is.EqualTo(checkpointTarget).Within(1e-6f));
        });

        world.Tick();
        Assert.That(SimMetrics.TotalMoles(second, target), Is.GreaterThan(checkpointTarget));
    }

    [Test]
    public void WorldCheckpoint_RestoresPendingLinkActivation()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var handle = world.CreateLinks([new ExplicitLinkDefinition(first.GetCellRef(source, 0), second.GetCellRef(target, 0))]);

        var checkpoint = world.CaptureCheckpoint();

        world.Tick();
        world.DestroyLinks(handle);
        world.Tick();
        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(checkpoint.LinkSets.Single().State, Is.EqualTo(AtmosWorldLinkSetState.PendingActivation));
        });

        world.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
            Assert.That(SimMetrics.TotalMoles(second, target), Is.GreaterThan(0f));
        });
    }

    [Test]
    public void WorldCheckpoint_RestoresPendingLinkRemoval()
    {
        using var world = new AtmosWorld(CreateConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        var handle = world.CreateLinks([new ExplicitLinkDefinition(first.GetCellRef(source, 0), second.GetCellRef(target, 0))]);

        world.Tick();
        world.DestroyLinks(handle);
        var checkpoint = world.CaptureCheckpoint();

        world.Tick();
        world.RestoreCheckpoint(checkpoint);
        float beforeRemovalBoundary = SimMetrics.TotalMoles(second, target);

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
            Assert.That(checkpoint.LinkSets.Single().State, Is.EqualTo(AtmosWorldLinkSetState.PendingRemoval));
        });

        world.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(SimMetrics.TotalMoles(second, target), Is.EqualTo(beforeRemovalBoundary).Within(1e-6f));
            Assert.That(() => world.GetLinks(handle), Throws.ArgumentException);
        });
    }

    [Test]
    public void EquivalentRegistrationSequences_CompileToTheSameEdgeOrder()
    {
        using var firstWorld = new AtmosWorld(CreateConfig());
        using var secondWorld = new AtmosWorld(CreateConfig());
        var firstSimulation = firstWorld.CreateSimulation(1, 1, 1);
        var secondSimulation = secondWorld.CreateSimulation(1, 1, 1);
        AtmosChunkHandle[] firstChunks =
        [
            CreateOpenChunk(firstSimulation),
            CreateOpenChunk(firstSimulation, new Int3(2, 0, 0)),
            CreateOpenChunk(firstSimulation, new Int3(4, 0, 0))
        ];

        AtmosChunkHandle[] secondChunks =
        [
            CreateOpenChunk(secondSimulation),
            CreateOpenChunk(secondSimulation, new Int3(2, 0, 0)),
            CreateOpenChunk(secondSimulation, new Int3(4, 0, 0))
        ];

        firstWorld.CreateLinks(
        [
            new ExplicitLinkDefinition(firstSimulation.GetCellRef(firstChunks[1], 0), firstSimulation.GetCellRef(firstChunks[2], 0)),
            new ExplicitLinkDefinition(firstSimulation.GetCellRef(firstChunks[0], 0), firstSimulation.GetCellRef(firstChunks[1], 0))
        ]);

        secondWorld.CreateLinks(
        [
            new ExplicitLinkDefinition(secondSimulation.GetCellRef(secondChunks[0], 0), secondSimulation.GetCellRef(secondChunks[1], 0))
        ]);

        secondWorld.CreateLinks(
        [
            new ExplicitLinkDefinition(secondSimulation.GetCellRef(secondChunks[2], 0), secondSimulation.GetCellRef(secondChunks[1], 0))
        ]);

        firstWorld.Tick();
        secondWorld.Tick();

        Assert.That(firstWorld.GetActiveLinks(), Is.EqualTo(secondWorld.GetActiveLinks()));
    }

    [Test]
    public void PortalAndOrdinaryNeighbor_DoNotOverdrawTheirSharedSource()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var local = world.CreateSimulation(2, 1, 1);
        var remote = world.CreateSimulation(1, 1, 1);
        var localChunk = local.CreateAndRegisterChunk(default);
        local.SetChunkClassification(localChunk, new VoxelClassification(1));
        local.SetVoxelTemperature(localChunk, 0, 300f);
        local.SetVoxelTemperature(localChunk, 1, 300f);
        var remoteChunk = CreateOpenChunk(remote);
        local.AddGasToVoxel(localChunk, 0, GasName, 1f, 300f);
        world.CreatePortal(
            local.GetCellRef(localChunk, 0),
            remote.GetCellRef(remoteChunk, 0),
            ExplicitLinkFlags.GasTransport);

        world.Tick();

        float source = local.GetVoxelSnapshot(localChunk, 0).Gases.Sum(static gas => gas.Moles);
        float ordinaryTarget = local.GetVoxelSnapshot(localChunk, 1).Gases.Sum(static gas => gas.Moles);
        float portalTarget = SimMetrics.TotalMoles(remote, remoteChunk);
        Assert.Multiple(() =>
        {
            Assert.That(source, Is.GreaterThanOrEqualTo(0f));
            Assert.That(ordinaryTarget, Is.GreaterThan(0f));
            Assert.That(portalTarget, Is.GreaterThan(0f));
            Assert.That(source + ordinaryTarget + portalTarget, Is.EqualTo(1f).Within(1e-5f));
        });
    }

    [Test]
    public void DockBatch_TransfersAcrossEveryPairAndUndocksAsOneUnit()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(2, 1, 1);
        var second = world.CreateSimulation(2, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(1));
        second.SetChunkClassification(secondChunk, new VoxelClassification(1));
        for (ushort index = 0; index < 2; index++)
        {
            first.SetVoxelTemperature(firstChunk, index, 300f);
            second.SetVoxelTemperature(secondChunk, index, 300f);
            first.AddGasToVoxel(firstChunk, index, GasName, 1f, 300f);
        }

        var dock = world.CreateDock(
        [
            new ExplicitLinkDefinition(first.GetCellRef(firstChunk, 0), second.GetCellRef(secondChunk, 0)),
            new ExplicitLinkDefinition(first.GetCellRef(firstChunk, 1), second.GetCellRef(secondChunk, 1))
        ]);

        world.Tick();
        float transferred = SimMetrics.TotalMoles(second, secondChunk);
        world.DestroyDock(dock);
        world.Tick();
        float afterUndock = SimMetrics.TotalMoles(second, secondChunk);
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(transferred, Is.GreaterThan(0f));
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(SimMetrics.TotalMoles(second, secondChunk), Is.EqualTo(afterUndock).Within(1e-6f));
        });
    }

    [Test]
    public void DestroyedSimulation_InvalidatesIncidentLinksAndReusedIdGeneration()
    {
        using var world = new AtmosWorld(CreateConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = CreateOpenChunk(first);
        var secondChunk = CreateOpenChunk(second);
        var links = world.CreateLinks([new ExplicitLinkDefinition(first.GetCellRef(firstChunk, 0), second.GetCellRef(secondChunk, 0))]);

        world.Tick();
        var removedId = second.Id;

        Assert.That(world.DestroySimulation(second), Is.True);
        var replacement = world.CreateSimulation(1, 1, 1);
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(replacement.Id.Index, Is.EqualTo(removedId.Index));
            Assert.That(replacement.Id.Generation, Is.Not.EqualTo(removedId.Generation));
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(() => world.GetLinks(links), Throws.ArgumentException);
        });
    }

    [Test]
    public void ExplicitTransport_RunsAtTheSharedAdvectionBarrierBeforeLaterStages()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var source = CreateOpenChunk(first);
        var target = CreateOpenChunk(second);
        first.AddGasToVoxel(source, 0, GasName, 1f, 300f);
        world.CreatePortal(
            first.GetCellRef(source, 0),
            second.GetCellRef(target, 0),
            ExplicitLinkFlags.GasTransport);

        float observedMoles = 0f;
        world.Solvers.Register(
            "observe-explicit-flow",
            _ => observedMoles = SimMetrics.TotalMoles(second, target),
            after: NumosStages.ExplicitGasTransport);

        world.Tick();

        Assert.That(observedMoles, Is.GreaterThan(0f));
    }

    [Test]
    public void ThermalOnlyPortal_UsesThermodynamicsCadenceAndConservesEnergy()
    {
        var config = CreateConfig();
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = 1f });
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = CreateOpenChunk(first);
        var secondChunk = CreateOpenChunk(second);
        first.AddGasToVoxel(firstChunk, 0, GasName, 1f, 400f);
        second.AddGasToVoxel(secondChunk, 0, GasName, 1f, 200f);
        first.SetVoxelTemperature(firstChunk, 0, 400f);
        second.SetVoxelTemperature(secondChunk, 0, 200f);
        world.CreatePortal(
            first.GetCellRef(firstChunk, 0),
            second.GetCellRef(secondChunk, 0),
            ExplicitLinkFlags.ThermalTransport);

        float heatCapacity = world.Config.GetMolarHeatCapacityAtConstantVolume(0);
        float initialEnergy = heatCapacity * 600f;

        world.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(first.GetVoxelSnapshot(firstChunk, 0).Temperature, Is.EqualTo(400f));
            Assert.That(second.GetVoxelSnapshot(secondChunk, 0).Temperature, Is.EqualTo(200f));
        });

        world.Tick();
        float firstTemperature = first.GetVoxelSnapshot(firstChunk, 0).Temperature;
        float secondTemperature = second.GetVoxelSnapshot(secondChunk, 0).Temperature;
        Assert.Multiple(() =>
        {
            Assert.That(firstTemperature, Is.LessThan(400f));
            Assert.That(secondTemperature, Is.GreaterThan(200f));
            Assert.That(
                heatCapacity * (firstTemperature + secondTemperature),
                Is.EqualTo(initialEnergy).Within(1e-3f));
        });
    }

    [Test]
    public void DisabledExplicitThermalTransport_StopsThermalPortalTransport()
    {
        var config = CreateConfig();
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = 1f });
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var world = new AtmosWorld(config);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = CreateOpenChunk(first);
        var secondChunk = CreateOpenChunk(second);
        first.AddGasToVoxel(firstChunk, 0, GasName, 1f, 400f);
        second.AddGasToVoxel(secondChunk, 0, GasName, 1f, 200f);
        first.SetVoxelTemperature(firstChunk, 0, 400f);
        second.SetVoxelTemperature(secondChunk, 0, 200f);
        world.CreatePortal(
            first.GetCellRef(firstChunk, 0),
            second.GetCellRef(secondChunk, 0),
            ExplicitLinkFlags.ThermalTransport);

        world.Solvers.SetEnabled(NumosStages.ExplicitThermalTransport, false);

        world.Tick();
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(first.GetVoxelSnapshot(firstChunk, 0).Temperature, Is.EqualTo(400f));
            Assert.That(second.GetVoxelSnapshot(secondChunk, 0).Temperature, Is.EqualTo(200f));
        });
    }

    [Test]
    public void DisabledThermodynamics_DoesNotStopThermalPortalTransport()
    {
        var config = CreateConfig();
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = 1f });
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = CreateOpenChunk(first);
        var secondChunk = CreateOpenChunk(second);
        first.AddGasToVoxel(firstChunk, 0, GasName, 1f, 400f);
        second.AddGasToVoxel(secondChunk, 0, GasName, 1f, 200f);
        first.SetVoxelTemperature(firstChunk, 0, 400f);
        second.SetVoxelTemperature(secondChunk, 0, 200f);
        world.CreatePortal(
            first.GetCellRef(firstChunk, 0),
            second.GetCellRef(secondChunk, 0),
            ExplicitLinkFlags.ThermalTransport);

        // Portal thermal transport is its own stage, so disabling intra-chunk thermodynamics must leave it running.
        world.Solvers.SetEnabled(NumosStages.Thermodynamics, false);

        world.Tick();
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(first.GetVoxelSnapshot(firstChunk, 0).Temperature, Is.LessThan(400f));
            Assert.That(second.GetVoxelSnapshot(secondChunk, 0).Temperature, Is.GreaterThan(200f));
        });
    }

    private static AtmosConfig CreateConfig()
    {
        var config = new TestAtmosConfig
        {
            SolverConfigurations =
            {
                new GasTransportConfig { DefaultDiffusionCoefficient = 0f, BulkFlowCoefficient = 0.25f },
                new ThermalConfig { ThermalConductance = 0f }
            }
        };

        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
        {
            config.GasRegistry.SetTransport(gasId, 0f);
        }

        return config;
    }

    private static AtmosChunkHandle CreateOpenChunk(
        AtmosSimulation simulation,
        Int3 position = default)
    {
        var chunk = SimSetup.CreateOpenChunk(simulation, position);
        simulation.SetVoxelTemperature(chunk, 0, 300f);
        return chunk;
    }
}