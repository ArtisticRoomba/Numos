using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosWorldPipelineTests
{
    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void Defaults_AreTheBuiltInStagesOfTheTransportModel(AtmosTransportModel model)
    {
        using var world = new AtmosWorld(new AtmosConfig(), NumosLayouts.Get(model), 20);

        Assert.That(
            world.Solvers.Steps,
            Is.EqualTo(
                ExpectedBuiltInSteps(model)
                    .Select(static step => new AtmosWorldSolverStep(
                        step.Name,
                        step.Kind,
                        step.IsEnabled,
                        AtmosSolverCatalog.TryGet(step.Name, out var descriptor)
                            ? descriptor.Neighbors?.Key
                            : null,
                        step.Name is NumosStages.Thermodynamics
                            or NumosStages.ExplicitThermalTransport
                            or NumosStages.ThermalBoundary
                            ? 2
                            : 1))));
    }

    [Test]
    public void Defaults_WithoutAModel_AreTheEulerStages()
    {
        using var world = new AtmosWorld();

        Assert.That(
            world.Solvers.Steps.Select(static step => step.Name),
            Is.EqualTo(ExpectedBuiltInSteps(AtmosTransportModel.Euler).Select(static step => step.Name)));
    }

    [Test]
    public void UnregisterAndRegister_ReplacesBuiltInThroughTheSamePipeline()
    {
        using var world = new AtmosWorld();
        world.CreateSimulation(1, 1, 1);
        int calls = 0;

        Assert.That(world.Solvers.Unregister(NumosStages.EulerFlow), Is.True);
        world.Solvers.Register(
            NumosStages.EulerFlow,
            _ => calls++,
            before: NumosStages.VacuumCleanup);

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(1));
            Assert.That(world.Solvers.Steps[0].Name, Is.EqualTo(NumosStages.EulerFlow));
            Assert.That(world.Solvers.Steps[0].Kind, Is.EqualTo(AtmosWorldSolverKind.Host));
        });
    }

    [Test]
    public void Register_RejectsConflictingOrUnknownPlacement()
    {
        using var world = new AtmosWorld();

        Assert.Multiple(() =>
        {
            Assert.That(
                () => world.Solvers.Register(
                    "both",
                    _ => { },
                    before: NumosStages.Thermodynamics,
                    after: NumosStages.EulerFlow),
                Throws.ArgumentException);

            Assert.That(
                () => world.Solvers.Register("orphan", _ => { }, after: "missing"),
                Throws.TypeOf<KeyNotFoundException>());

            Assert.That(world.Solvers.Steps, Has.Count.EqualTo(7));
        });
    }

    [Test]
    public void DisabledEulerFlow_DoesNotStopExplicitGasTransport()
    {
        using var world = CreateTransportWorld(out var source, out var target);

        // Euler flow and explicit-gas-transport are independent stages: disabling grid transport must not silently
        // take portal transport down with it.
        Assert.That(world.Solvers.SetEnabled(NumosStages.EulerFlow, false), Is.True);

        world.Tick();

        Assert.That(Voxel0Moles(target.Simulation, target.Chunk), Is.GreaterThan(0f));
    }

    [Test]
    public void DisabledExplicitGasTransport_StopsPortalFlowOnly()
    {
        using var world = CreateTransportWorld(out var source, out var target);
        world.Solvers.SetEnabled(NumosStages.ExplicitGasTransport, false);

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(Voxel0Moles(source.Simulation, source.Chunk), Is.EqualTo(1f));
            Assert.That(Voxel0Moles(target.Simulation, target.Chunk), Is.Zero);
        });
    }

    [Test]
    public void PipelineEditsDuringCallback_TakeEffectOnTheNextTick()
    {
        using var world = new AtmosWorld();
        world.CreateSimulation(1, 1, 1);
        var calls = new List<string>();
        world.Solvers.Register(
            "first",
            _ =>
            {
                calls.Add("first");
                if (calls.Count == 1)
                    world.Solvers.Register("second", _ => calls.Add("second"));
            });

        world.Tick();
        Assert.That(calls, Is.EqualTo(new[] { "first" }));

        world.Tick();
        Assert.That(calls, Is.EqualTo(new[] { "first", "first", "second" }));
    }

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void ResetToDefaults_RemovesCustomStagesAndRestoresBuiltIns(AtmosTransportModel model)
    {
        using var world = new AtmosWorld();
        world.Solvers.SetEnabled(NumosStages.EulerFlow, false);
        world.Solvers.Unregister(NumosStages.Thermodynamics);
        world.Solvers.Register("custom", _ => { });

        world.Solvers.ResetToLayout(NumosLayouts.Get(model));

        Assert.That(
            world.Solvers.Steps.Select(static step => (step.Name, step.Kind, step.IsEnabled)),
            Is.EqualTo(ExpectedBuiltInSteps(model)));
    }

    [Test]
    public void ResetToDefaults_WithoutAModel_InstallsTheEulerStages()
    {
        using var world = new AtmosWorld(new AtmosConfig(), NumosLayouts.Legacy);
        world.Solvers.Register("custom", _ => { });

        world.Solvers.ResetToDefaults();

        Assert.That(
            world.Solvers.Steps.Select(static step => (step.Name, step.Kind, step.IsEnabled)),
            Is.EqualTo(ExpectedBuiltInSteps(AtmosTransportModel.Euler)));
    }

    [Test]
    public void Layout_RejectsNull()
    {
        using var world = new AtmosWorld();

        Assert.Multiple(() =>
        {
            Assert.That(() => new AtmosWorld(new AtmosConfig(), null!), Throws.ArgumentNullException);
            Assert.That(() => world.Solvers.ResetToLayout(null!), Throws.ArgumentNullException);
        });
    }

    private static (string Name, AtmosWorldSolverKind Kind, bool IsEnabled)[] ExpectedBuiltInSteps(
        AtmosTransportModel model)
    {
        string[] names = model == AtmosTransportModel.Euler
            ?
            [
                NumosStages.EulerFlow,
                NumosStages.VacuumCleanup,
                NumosStages.ExplicitGasTransport,
                NumosStages.Thermodynamics,
                NumosStages.ExplicitThermalTransport,
                NumosStages.ThermalBoundary,
                NumosStages.GasReactions
            ]
            :
            [
                NumosStages.Advection,
                NumosStages.VacuumCleanup,
                NumosStages.ExplicitGasTransport,
                NumosStages.BoundaryFlow,
                NumosStages.Thermodynamics,
                NumosStages.ExplicitThermalTransport,
                NumosStages.ThermalBoundary,
                NumosStages.GasReactions
            ];

        return names.Select(static name => (name, AtmosWorldSolverKind.Catalog, true)).ToArray();
    }

    private static AtmosWorld CreateTransportWorld(
        out (AtmosSimulation Simulation, AtmosChunkHandle Chunk) source,
        out (AtmosSimulation Simulation, AtmosChunkHandle Chunk) target)
    {
        var config = new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 20f }],
            SolverConfigurations =
            {
                new GasTransportConfig { BulkFlowCoefficient = 0.25f, DefaultDiffusionCoefficient = 0f },
                new ThermalConfig { ThermalConductance = 0f }
            }
        };

        var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var firstChunk = first.CreateAndRegisterChunk(default);
        var secondChunk = second.CreateAndRegisterChunk(default);
        first.SetChunkClassification(firstChunk, new VoxelClassification(1));
        second.SetChunkClassification(secondChunk, new VoxelClassification(1));
        first.AddGasToVoxel(firstChunk, 0, "Air", 1f, 300f);
        world.CreatePortal(first.GetCellRef(firstChunk, 0), second.GetCellRef(secondChunk, 0));
        source = (first, firstChunk);
        target = (second, secondChunk);
        return world;
    }

    private static float Voxel0Moles(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        return simulation.GetVoxelSnapshot(chunk, 0).Gases.Sum(static gas => gas.Moles);
    }
}