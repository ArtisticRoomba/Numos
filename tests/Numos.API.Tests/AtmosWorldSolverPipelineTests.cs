using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosWorldSolverPipelineTests
{
    [Test]
    public void ConfigReads_FromWorkerThreads_DoNotDeadlock()
    {
        using var simulation = new AtmosSimulation(2, 2, 2);
        var world = simulation.World;
        var taskReads = new AtmosConfigSnapshot[3];
        var parallelReads = new AtmosConfigSnapshot[64];
        bool taskCompleted = false;
        bool parallelCompleted = false;

        world.Solvers.Register(
            "tests/config-read",
            context =>
            {
                var task = Task.Run(() =>
                {
                    taskReads[0] = context.Config;
                    taskReads[1] = context.World.Config;
                    taskReads[2] = simulation.Config;
                });

                taskCompleted = task.Wait(TimeSpan.FromSeconds(5));

                Task<ParallelLoopResult> parallel = Task.Run(() => Parallel.For(
                    0,
                    parallelReads.Length,
                    i => parallelReads[i] = context.Config));

                parallelCompleted = parallel.Wait(TimeSpan.FromSeconds(5));
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(taskCompleted, Is.True, "Task.Run read timed out");
            Assert.That(parallelCompleted, Is.True, "Parallel.For read timed out");
            foreach (var read in taskReads)
                Assert.That(read, Is.SameAs(world.Config));

            foreach (var read in parallelReads)
                Assert.That(read, Is.SameAs(world.Config));
        });
    }

    [Test]
    public void NeighborSolver_SeesCartesianAndPortalNeighborsThroughOneView()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var first = world.CreateSimulation(2, 2, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(1));
        second.SetChunkClassification(secondChunk, new VoxelClassification(1));
        var source = first.GetCellRef(firstChunk, 0);
        var target = second.GetCellRef(secondChunk, 0);
        world.CreatePortal(source, target, ExplicitLinkFlags.GasTransport);

        int neighborCount = -1;
        AtmosNeighbor[] neighbors = [];
        world.Solvers.Register(
            "inspect-neighbors",
            context =>
            {
                neighborCount = context.Topology.GetNeighborCount(source);
                neighbors = context.Topology.GetNeighbors(source).ToArray();
            },
            new AtmosNeighborSelection(
                "tests/gas-neighbors-v1",
                true,
                static link => (link.Flags & ExplicitLinkFlags.GasTransport) != 0));

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(neighborCount, Is.EqualTo(3));
            Assert.That(neighbors.Count(static neighbor => neighbor.Kind == AtmosNeighborKind.Cartesian), Is.EqualTo(2));
            Assert.That(neighbors.Count(static neighbor => neighbor.Kind == AtmosNeighborKind.Explicit), Is.EqualTo(1));
            Assert.That(neighbors.Single(static neighbor => neighbor.Kind == AtmosNeighborKind.Explicit).Cell, Is.EqualTo(target));
        });
    }

    [Test]
    public void NeighborSolver_SeesCartesianNeighborAcrossChunkBoundary()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var first = simulation.CreateAndRegisterChunk(default);
        var second = simulation.CreateAndRegisterChunk(Int3.PosX);
        simulation.SetChunkClassification(first, new VoxelClassification(1));
        simulation.SetChunkClassification(second, new VoxelClassification(1));
        var source = simulation.GetCellRef(first, 0);
        var target = simulation.GetCellRef(second, 0);
        AtmosNeighbor[] neighbors = [];

        world.Solvers.Register(
            "inspect-chunk-boundary",
            context => neighbors = context.Topology.GetNeighbors(source).ToArray(),
            AtmosNeighborSelection.All("tests/chunk-boundary-v1"));

        world.Tick();

        Assert.That(
            neighbors,
            Is.EqualTo(
                new[]
                {
                    new AtmosNeighbor(target, AtmosNeighborKind.Cartesian, ExplicitLinkFlags.None)
                }));
    }

    [Test]
    public void Selector_IsReevaluatedOnlyWhenCompiledTopologyChanges()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var first = simulation.CreateAndRegisterChunk(default);
        var second = simulation.CreateAndRegisterChunk(new Int3(2, 0, 0));
        simulation.SetChunkClassification(first, new VoxelClassification(1));
        simulation.SetChunkClassification(second, new VoxelClassification(1));
        int selectorCalls = 0;

        world.Solvers.Register(
            "compiled-selector",
            _ => { },
            new AtmosNeighborSelection(
                "tests/compiled-selector-v1",
                false,
                _ =>
                {
                    selectorCalls++;
                    return true;
                }));

        Assert.That(selectorCalls, Is.Zero);
        world.CreatePortal(simulation.GetCellRef(first, 0), simulation.GetCellRef(second, 0));
        world.Tick();
        Assert.That(selectorCalls, Is.EqualTo(1));

        world.Tick();
        world.Tick();
        Assert.That(selectorCalls, Is.EqualTo(1));
    }

    [Test]
    public void SelectorFailure_LeavesTopologyBoundaryPendingForRetry()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var first = simulation.CreateAndRegisterChunk(default);
        var second = simulation.CreateAndRegisterChunk(new Int3(2, 0, 0));
        simulation.SetChunkClassification(first, new VoxelClassification(1));
        simulation.SetChunkClassification(second, new VoxelClassification(1));
        bool failCompilation = true;

        world.Solvers.Register(
            "fallible-selector",
            _ => { },
            new AtmosNeighborSelection(
                "tests/fallible-selector-v1",
                false,
                _ => failCompilation
                    ? throw new InvalidOperationException("Expected selector failure.")
                    : true));

        var links = world.CreateLinks(
        [
            new ExplicitLinkDefinition(
                simulation.GetCellRef(first, 0),
                simulation.GetCellRef(second, 0))
        ]);

        Assert.That(() => world.Tick(), Throws.InvalidOperationException);
        Assert.Multiple(() =>
        {
            Assert.That(world.TickCount, Is.Zero);
            Assert.That(world.TopologyVersion, Is.Zero);
            Assert.That(world.ActiveLinkCount, Is.Zero);
            Assert.That(
                world.GetLinkSets().Single(link => link.Handle == links).State,
                Is.EqualTo(AtmosWorldLinkSetState.PendingActivation));
        });

        failCompilation = false;
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(world.TickCount, Is.EqualTo(1));
            Assert.That(world.TopologyVersion, Is.EqualTo(1));
            Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
            Assert.That(
                world.GetLinkSets().Single(link => link.Handle == links).State,
                Is.EqualTo(AtmosWorldLinkSetState.Active));
        });
    }

    [Test]
    public void WorldSolver_RunsOnceAtItsBarrierForAllSimulations()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        world.CreateSimulation(1, 1, 1);
        world.CreateSimulation(1, 1, 1);
        int calls = 0;
        int simulationCount = 0;

        world.Solvers.Register(
            "once-per-world",
            context =>
            {
                calls++;
                simulationCount = context.Simulations.Count;
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(simulationCount, Is.EqualTo(2));
        });
    }

    [Test]
    public void AfterEulerFlow_RunsAfterOrdinaryChunkBoundaryTransport()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var source = simulation.CreateAndRegisterChunk(default);
        var target = simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.SetChunkClassification(source, new VoxelClassification(1));
        simulation.SetChunkClassification(target, new VoxelClassification(1));
        simulation.AddGasToVoxel(source, 0, "TestGas", 1f, 300f);
        world.Solvers.SetInterval(NumosStages.EulerFlow, 1);
        float observedTargetMoles = 0f;

        world.Solvers.Register(
            "observe-boundary-flow",
            _ => observedTargetMoles = simulation.GetVoxelSnapshot(target, 0).Gases.Sum(static gas => gas.Moles),
            after: NumosStages.EulerFlow);

        world.Tick();

        Assert.That(observedTargetMoles, Is.GreaterThan(0f));
    }

    [Test]
    public void OwnedEdges_VisitsCartesianAndExplicitEdgesOnce()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var first = world.CreateSimulation(2, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(1));
        second.SetChunkClassification(secondChunk, new VoxelClassification(1));
        world.CreatePortal(first.GetCellRef(firstChunk, 0), second.GetCellRef(secondChunk, 0));
        AtmosNeighborEdge[] edges = [];

        world.Solvers.Register(
            "owned-edges",
            context => edges = context.Topology.GetOwnedEdges().ToArray(),
            AtmosNeighborSelection.All("tests/owned-edges-v1"));

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(edges.Count(static edge => edge.Kind == AtmosNeighborKind.Cartesian), Is.EqualTo(1));
            Assert.That(edges.Count(static edge => edge.Kind == AtmosNeighborKind.Explicit), Is.EqualTo(1));
        });
    }

    [Test]
    public void OwnedEdges_CarryTheAreaFractionOfEachLink()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(4, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        world.CreatePortal(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 2), areaFraction: 0.25f);
        world.CreatePortal(simulation.GetCellRef(chunk, 1), simulation.GetCellRef(chunk, 3));
        AtmosNeighborEdge[] edges = [];

        world.Solvers.Register(
            "owned-edge-areas",
            context => edges = context.Topology.GetOwnedEdges().ToArray(),
            new AtmosNeighborSelection("tests/owned-edge-areas-v1", false, static _ => true));

        world.Tick();

        Assert.That(edges.Select(static edge => edge.AreaFraction), Is.EqualTo(new float?[] { 0.25f, null }));
    }

    [Test]
    public void OwnedEdges_VisitChunksVoxelsAndDirectionsInCanonicalOrder()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var grid = world.CreateSimulation(2, 2, 1);
        var single = world.CreateSimulation(1, 1, 1);
        var east = grid.CreateAndRegisterChunk(new Int3(1, 0, 0));
        var west = grid.CreateAndRegisterChunk(default);
        var lone = single.CreateAndRegisterChunk(default);
        world.CreatePortal(grid.GetCellRef(east, 3), single.GetCellRef(lone, 0));
        var edges = new List<(AtmosCellRef First, AtmosCellRef Second, AtmosNeighborKind Kind)>();

        world.Solvers.Register(
            "owned-edge-order",
            context =>
            {
                foreach (var edge in context.Topology.GetOwnedEdges())
                    edges.Add((edge.First, edge.Second, edge.Kind));
            },
            AtmosNeighborSelection.All("tests/owned-edge-order-v1"));

        world.Tick();

        // The west chunk comes first in grid order even though it was registered second. Its +X faces of voxels 1
        // and 3 cross into the east chunk. The single-voxel simulation has no Cartesian edge, and the portal comes
        // last.
        (AtmosCellRef, AtmosCellRef, AtmosNeighborKind)[] expected =
        [
            (grid.GetCellRef(west, 0), grid.GetCellRef(west, 1), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(west, 0), grid.GetCellRef(west, 2), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(west, 1), grid.GetCellRef(east, 0), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(west, 1), grid.GetCellRef(west, 3), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(west, 2), grid.GetCellRef(west, 3), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(west, 3), grid.GetCellRef(east, 2), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(east, 0), grid.GetCellRef(east, 1), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(east, 0), grid.GetCellRef(east, 2), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(east, 1), grid.GetCellRef(east, 3), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(east, 2), grid.GetCellRef(east, 3), AtmosNeighborKind.Cartesian),
            (grid.GetCellRef(east, 3), single.GetCellRef(lone, 0), AtmosNeighborKind.Explicit)
        ];

        Assert.That(edges, Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OwnedEdges_ForeachOverExplicitLinksAllocatesNothing(bool suspendPeer)
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(4, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        world.CreatePortal(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 2));
        world.CreatePortal(simulation.GetCellRef(chunk, 1), simulation.GetCellRef(chunk, 3));
        var peer = world.CreateSimulation(1, 1, 1);
        var endpoint = peer.CreateAndRegisterChunk(default);
        world.CreatePortal(simulation.GetCellRef(chunk, 0), peer.GetCellRef(endpoint, 0));
        peer.SetSuspended(suspendPeer);
        long allocated = -1;
        int count = 0;

        world.Solvers.Register(
            "owned-edge-allocations",
            context =>
            {
                // The first walk warms up the JIT, which allocates on this thread.
                foreach (var _ in context.Topology.GetOwnedEdges())
                {
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int pass = 0; pass < 100; pass++)
                {
                    foreach (var _ in context.Topology.GetOwnedEdges())
                        count++;
                }

                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            },
            new AtmosNeighborSelection("tests/owned-edge-allocations-v1", false, static _ => true));

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(suspendPeer ? 200 : 300));
            Assert.That(allocated, Is.Zero);
        });
    }

    [Test]
    public void WorldSolverMetadata_ParticipatesInCheckpointHashAndCompatibility()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        world.Solvers.Register(
            "authoritative-custom",
            _ => { },
            AtmosNeighborSelection.All("tests/authoritative-custom-v1"));

        var checkpoint = world.CaptureCheckpoint();
        var hash = checkpoint.ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint.Solvers, Has.Count.EqualTo(8));
            Assert.That(checkpoint.Solvers[7].Name, Is.EqualTo("authoritative-custom"));
            Assert.That(checkpoint.Solvers[7].NeighborSelectionKey, Is.EqualTo("tests/authoritative-custom-v1"));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
        });

        world.Solvers.SetEnabled("authoritative-custom", false);
        Assert.That(world.ComputeStateHash(), Is.Not.EqualTo(hash));
        Assert.That(() => world.RestoreCheckpoint(checkpoint), Throws.Nothing);
        Assert.That(world.Solvers.Steps.Single(step => step.Name == "authoritative-custom").IsEnabled, Is.True);
    }

    [Test]
    public void WorldSolverDefinition_CannotChangeDuringRecording()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        world.StartRecording();

        Assert.That(
            () => world.Solvers.Register("late", _ => { }),
            Throws.InvalidOperationException);

        world.StopRecording();
    }

    [Test]
    public void WorldTopology_RepeatedRunsProduceIdenticalStateHashes()
    {
        AtmosWorldStateHash? expected = null;
        for (int run = 0; run < 4; run++)
        {
            using var world = CreateDeterministicPortalWorld(run % 2 != 0);
            for (int tick = 0; tick < 8; tick++)
                world.Tick();

            var actual = world.ComputeStateHash();
            expected ??= actual;
            Assert.That(actual, Is.EqualTo(expected.Value), $"Run {run}");
        }
    }

    [Test]
    public void HostDefinedFlagBit_IsInvisibleToBuiltInTransportButVisibleToCustomSelector()
    {
        var config = SimConfigs.CreateNoTransportConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0.25f });
        using var world = new AtmosWorld(config);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(1));
        second.SetChunkClassification(secondChunk, new VoxelClassification(1));
        first.AddGasToVoxel(firstChunk, 0, "TestGas", 1f, 300f);

        // A capability bit outside GasTransport/ThermalTransport: Numos' built-in transport stages must ignore it,
        // while a host-registered selector can still pick the link out by it.
        const ExplicitLinkFlags customCapability = (ExplicitLinkFlags)(1 << 2);
        world.CreatePortal(
            first.GetCellRef(firstChunk, 0),
            second.GetCellRef(secondChunk, 0),
            customCapability);

        bool customSolverSawLink = false;
        world.Solvers.Register(
            "custom-capability-observer",
            context => customSolverSawLink = context.Topology.GetOwnedEdges().Any(),
            new AtmosNeighborSelection(
                "tests/custom-capability-v1",
                false,
                link => (link.Flags & customCapability) != 0));

        world.Tick();

        Assert.Multiple(() =>
        {
            // The built-in gas-transport stage does not recognize the custom bit, so no gas should have moved.
            Assert.That(
                second.GetVoxelSnapshot(secondChunk, 0).Gases.Sum(static gas => gas.Moles),
                Is.Zero);

            Assert.That(customSolverSawLink, Is.True);
        });
    }

    [Test]
    public void CreateLinksPortalAndDock_AcceptHostDefinedFlagBits()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var simulation = world.CreateSimulation(2, 2, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        const ExplicitLinkFlags customCapability = (ExplicitLinkFlags)(1 << 3);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => world.CreateLinks(
                [
                    new ExplicitLinkDefinition(
                        simulation.GetCellRef(chunk, 0),
                        simulation.GetCellRef(chunk, 3),
                        customCapability)
                ]),
                Throws.Nothing);

            Assert.That(
                () => world.CreatePortal(
                    simulation.GetCellRef(chunk, 1),
                    simulation.GetCellRef(chunk, 2),
                    customCapability),
                Throws.Nothing);

            Assert.That(
                () => world.CreatePortal(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 1), ExplicitLinkFlags.None),
                Throws.ArgumentException);
        });
    }

    private static AtmosWorld CreateDeterministicPortalWorld(bool reversePortal)
    {
        var config = SimConfigs.CreateNoTransportConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0.25f });
        var world = new AtmosWorld(config);
        var first = world.CreateSimulation(2, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(1));
        second.SetChunkClassification(secondChunk, new VoxelClassification(1));
        first.AddGasToVoxel(firstChunk, 0, "TestGas", 2f, 320f);
        var source = first.GetCellRef(firstChunk, 0);
        var target = second.GetCellRef(secondChunk, 0);
        world.CreatePortal(
            reversePortal ? target : source,
            reversePortal ? source : target,
            ExplicitLinkFlags.GasTransport);

        world.Solvers.Register(
            "deterministic-observer",
            context =>
            {
                // Traverse the complete view so ordering bugs are observable to this fixture without mutating state.
                foreach (var _ in context.Topology.GetOwnedEdges())
                {
                }
            },
            new AtmosNeighborSelection(
                "tests/deterministic-observer-v1",
                true,
                static link => (link.Flags & ExplicitLinkFlags.GasTransport) != 0));

        return world;
    }
}

internal static class AtmosNeighborTestExtensions
{
    internal static AtmosNeighbor[] ToArray(this AtmosNeighborEnumerable neighbors)
    {
        var result = new List<AtmosNeighbor>();
        foreach (var neighbor in neighbors)
            result.Add(neighbor);

        return result.ToArray();
    }
}