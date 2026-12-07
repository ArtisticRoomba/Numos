using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

using Numos.Solvers.Euler;
using Numos.Solvers;

namespace Numos.API.Dangerous.Tests;

[TestFixture]
public sealed class AtmosDangerousApiTests
{
    private static readonly ChunkField<float> Scratch = ChunkField<float>.Register("tests/dangerous-api/scratch");

    [Test]
    public void Dangerous_WithNullSimulation_Throws()
    {
        AtmosSimulation? simulation = null;

        Assert.That(
            () => simulation!.Dangerous(),
            Throws.TypeOf<ArgumentNullException>()
                .With.Property(nameof(ArgumentNullException.ParamName)).EqualTo("simulation"));
    }

    [Test]
    public void Dangerous_WithLiveSimulation_ReturnsEntryPoint()
    {
        using var simulation = new AtmosSimulation();

        var dangerous = simulation.Dangerous();

        Assert.That(dangerous, Is.TypeOf<AtmosDangerousApi>());
    }

    [Test]
    public void Dangerous_WithDisposedSimulation_ReturnsEntryPoint()
    {
        var simulation = new AtmosSimulation();
        simulation.Dispose();

        Assert.That(simulation.Dangerous, Throws.Nothing);
    }

    [Test]
    public void RetainedDangerousApi_RejectsChunkAccessAfterSimulationIsDisposed()
    {
        var simulation = new AtmosSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        var dangerous = simulation.Dangerous();
        simulation.Dispose();

        Assert.That(() => dangerous.GetChunkField(chunk, Scratch), Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public void GetChunkField_WithUnknownHandle_Throws()
    {
        using var simulation = new AtmosSimulation();

        Assert.That(
            () => simulation.Dangerous().GetChunkField(new AtmosChunkHandle(Int3.PosX), Scratch),
            Throws.TypeOf<KeyNotFoundException>());
    }

    /// <summary>
    ///     The call hands out a writable array, so each call for a rollback field advances the revision, also when the
    ///     storage already exists. A snapshot leaves a transient field out, so a call for one leaves the revision.
    /// </summary>
    [Test]
    public void GetChunkField_AdvancesTheRevisionForARollbackFieldOnly()
    {
        using var simulation = new AtmosSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.Dangerous().GetChunkField(chunk, EulerMomentum.Fields.X);
        var created = simulation.GetChunkSnapshot(chunk).Version;

        simulation.Dangerous().GetChunkField(chunk, EulerMomentum.Fields.X);
        var again = simulation.GetChunkSnapshot(chunk).Version;
        simulation.Dangerous().GetChunkField(chunk, Scratch);
        simulation.Dangerous().GetChunkField(chunk, Scratch);

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.Not.EqualTo(created));
            Assert.That(simulation.GetChunkSnapshot(chunk).Version, Is.EqualTo(again));
        });
    }

    [Test]
    public void WorldSolver_CanResolvePortalNeighborStorage()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(7));
        second.SetChunkClassification(secondChunk, new VoxelClassification(7));
        var source = first.GetCellRef(firstChunk, 0);
        var target = second.GetCellRef(secondChunk, 0);
        world.CreatePortal(source, target);
        Int3 observedPosition = new(int.MinValue, int.MinValue, int.MinValue);

        world.Solvers.Register(
            "dangerous-neighbor",
            context =>
            {
                foreach (var neighbor in context.Topology.GetNeighbors(source))
                {
                    Assert.That(context.TryGetChunk(neighbor.Cell, out AtmosSolverChunk chunk), Is.True);
                    observedPosition = chunk.Position;
                    break;
                }
            },
            AtmosNeighborSelection.All("tests/dangerous-neighbor-v1"));

        world.Tick();

        Assert.That(observedPosition, Is.EqualTo(secondChunk.Position));
    }

    [Test]
    public void CustomSolver_UsesValidatedSimulationInjection()
    {
        var config = new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "1", MolarHeatCapacityAtConstantVolume = 10f },
                new GasProperties { Name = "2", MolarHeatCapacityAtConstantVolume = 30f }
            ]
        };

        using var simulation = new AtmosSimulation(config, 1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(7));
        simulation.AddGasToVoxel(chunk, 0, 0, 1f, 300f);
        simulation.World.Solvers.Register(
            "inject",
            _ => simulation.AddGasToVoxel(chunk, 0, 1, 1f, 600f),
            before: NumosStages.EulerFlow);

        simulation.Tick();

        Assert.That(simulation.GetChunkSnapshot(chunk).Temperature[0], Is.EqualTo(525f).Within(0.0001f));
    }
}
