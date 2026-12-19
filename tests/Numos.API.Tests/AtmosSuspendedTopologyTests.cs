using Numos.Solvers;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosSuspendedTopologyTests
{
    [Test]
    public void SuspensionFiltersEachEdgeAndReusesTheStageSelection()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var first = world.CreateSimulation(4, 1, 1);
        var second = world.CreateSimulation(4, 1, 1);
        var third = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        var thirdChunk = third.CreateAndRegisterChunk(default);
        var firstCell = first.GetCellRef(firstChunk, 0);
        var secondCell = second.GetCellRef(secondChunk, 0);
        var thirdCell = third.GetCellRef(thirdChunk, 0);
        using var mixture = world.CreateGasMixture(1f);

        const ExplicitLinkFlags custom = (ExplicitLinkFlags)(1 << 2);
        var dock = world.CreateDock(
        [
            new ExplicitLinkDefinition(firstCell, secondCell, custom),
            new ExplicitLinkDefinition(firstCell, thirdCell, custom, 0.25f)
        ]);
        world.CreatePortal(secondCell, second.GetCellRef(secondChunk, 3), custom);
        world.CreatePortal(secondCell, mixture.CellRef, custom);
        world.CreatePortal(thirdCell, first.GetCellRef(firstChunk, 3), ExplicitLinkFlags.GasTransport);

        int selectorCalls = 0;
        AtmosWorldNeighborTopology? topology = null;
        AtmosNeighborEdge[] edges = [];
        AtmosNeighbor[] firstNeighbors = [];
        int secondNeighborCount = -1;
        bool secondHasExplicitNeighbors = false;
        bool expectSecondUnavailable = false;
        world.Solvers.Register(
            "probe",
            context =>
            {
                topology = context.Topology;
                edges = topology.GetOwnedEdges().ToArray();
                firstNeighbors = topology.GetNeighbors(firstCell).ToArray();
                if (expectSecondUnavailable)
                {
                    Assert.That(() => topology.GetNeighbors(secondCell), Throws.ArgumentException);
                    Assert.That(() => topology.GetNeighborCount(secondCell), Throws.ArgumentException);
                    Assert.That(() => topology.GetChunk(second, secondChunk), Throws.ArgumentException);
                }
                else
                {
                    secondNeighborCount = topology.GetNeighborCount(secondCell);
                    secondHasExplicitNeighbors = topology.GetChunk(second, secondChunk).HasExplicitNeighbors;
                }
            },
            new AtmosNeighborSelection("probe", true, link =>
            {
                selectorCalls++;
                return (link.Flags & custom) != 0;
            }));

        world.Tick();
        var allEdges = edges;
        var version = world.TopologyVersion;
        int callsWithInstalledTopology = selectorCalls;
        Assert.That(allEdges.Count(edge => edge.Kind == AtmosNeighborKind.Explicit), Is.EqualTo(4));
        Assert.That(secondNeighborCount, Is.EqualTo(4));
        Assert.That(secondHasExplicitNeighbors, Is.True);

        expectSecondUnavailable = true;
        second.SetSuspended(true);
        world.Tick();
        var filteredTopology = topology;
        Assert.Multiple(() =>
        {
            Assert.That(selectorCalls, Is.EqualTo(callsWithInstalledTopology));
            Assert.That(world.TopologyVersion, Is.EqualTo(version));
            Assert.That(world.GetLinks(dock.Links), Has.Count.EqualTo(2));
            Assert.That(world.ActiveLinkCount, Is.EqualTo(5));
            Assert.That(edges, Is.EqualTo(allEdges.Where(edge =>
                edge.First.Simulation != second.Id && edge.Second.Simulation != second.Id)));
            Assert.That(firstNeighbors.Select(neighbor => neighbor.Cell),
                Is.EqualTo(new[] { first.GetCellRef(firstChunk, 1), thirdCell }));
        });

        world.Tick();
        Assert.That(topology, Is.SameAs(filteredTopology));

        expectSecondUnavailable = false;
        second.SetSuspended(false);
        world.Tick();
        Assert.That(selectorCalls, Is.EqualTo(callsWithInstalledTopology));
        Assert.That(edges, Is.EqualTo(allEdges));
    }

    [Test]
    public void SuspendedTopologyTracksLinkChangesLayoutChangesAndRestore()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstCell = first.GetCellRef(first.CreateAndRegisterChunk(default), 0);
        var secondCell = second.GetCellRef(second.CreateAndRegisterChunk(default), 0);
        using var mixture = world.CreateGasMixture(1f);
        world.CreatePortal(firstCell, secondCell);

        AtmosNeighborEdge[] edges = [];
        world.Solvers.Register("probe", context => edges = context.Topology.GetOwnedEdges().ToArray(),
            AtmosNeighborSelection.All("probe"));
        second.SetSuspended(true);
        world.Tick();
        Assert.That(edges, Is.Empty);

        var suspended = world.CaptureCheckpoint();
        world.CreatePortal(firstCell, mixture.CellRef);
        world.Solvers.SetLayout(NumosLayouts.Legacy.Stages
            .Select(static name => new AtmosWorldSolverLayoutEntry(name, true))
            .Append(new AtmosWorldSolverLayoutEntry("probe", true))
            .ToArray());
        world.Tick();
        var visibleEdge = edges.Single();
        Assert.That(new[] { visibleEdge.First, visibleEdge.Second },
            Is.EquivalentTo(new[] { firstCell, mixture.CellRef }));

        second.SetSuspended(false);
        world.Tick();
        Assert.That(edges, Has.Length.EqualTo(2));

        world.RestoreCheckpoint(suspended);
        world.Tick();
        Assert.That(edges, Is.Empty);

        second.SetSuspended(false);
        world.Tick();
        var restoredEdge = edges.Single();
        Assert.That(new[] { restoredEdge.First, restoredEdge.Second },
            Is.EquivalentTo(new[] { firstCell, secondCell }));
    }

    [Test]
    public void CartesianSelectionVisitsNoEdgesInAnEmptyOrFullySuspendedWorld()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var edgeCounts = new List<int>();
        world.Solvers.Register("probe", context => edgeCounts.Add(context.Topology.GetOwnedEdges().Count()),
            AtmosNeighborSelection.All("probe"));

        world.Tick();
        var simulation = world.CreateSimulation(2, 1, 1);
        simulation.CreateAndRegisterChunk(default);
        world.Tick();
        simulation.SetSuspended(true);
        world.Tick();
        simulation.SetSuspended(false);
        world.Tick();

        Assert.That(edgeCounts, Is.EqualTo(new[] { 0, 1, 0, 1 }));
    }
}