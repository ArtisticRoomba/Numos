using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class ThermodynamicsSolverTests
{
    private const int TickRate = 960;
    private const int ThermalInterval = TickRate / 10;
    private const string Nitrogen = "Nitrogen";
    private const string Water = "Water Vapour";

    [TestCase(NumosStages.Thermodynamics)]
    [TestCase(NumosStages.ThermalBoundary)]
    public void TheCatalogEntry_ComesFromNumosSolvers_AtTheThermalRate(string name)
    {
        Assert.That(AtmosSolverCatalog.TryGet(name, out var descriptor), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(descriptor!.SolverType.Assembly.GetName().Name, Is.EqualTo("Numos.Solvers"));
            Assert.That(descriptor.RunsPerSecond, Is.EqualTo(10));
            Assert.That(descriptor.Neighbors, Is.Null);
        });
    }

    [TestCase(AtmosTransportModel.Euler, NumosStages.Thermodynamics, 3)]
    [TestCase(AtmosTransportModel.Euler, NumosStages.ThermalBoundary, 5)]
    [TestCase(AtmosTransportModel.Legacy, NumosStages.Thermodynamics, 4)]
    [TestCase(AtmosTransportModel.Legacy, NumosStages.ThermalBoundary, 6)]
    public void TheStage_IsACatalogStepAtItsDefaultPosition(AtmosTransportModel model, string name, int position)
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Get(model), TickRate);

        var step = world.Solvers.Steps[position];
        Assert.Multiple(() =>
        {
            Assert.That(step.Name, Is.EqualTo(name));
            Assert.That(step.Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog));
            Assert.That(step.Interval, Is.EqualTo(ThermalInterval));
            Assert.That(step.NeighborSelectionKey, Is.Null);
            Assert.That(world.Solvers.TryGetState(name, out _, out IReadOnlyList<AtmosStateMember> members), Is.True);
            Assert.That(members, Is.Empty);
        });
    }

    /// <summary>
    ///     A mixture with the volume of one voxel must condense exactly as an isolated grid voxel does. The grid voxel
    ///     has only solid neighbors, so diffusion changes nothing there.
    /// </summary>
    [Test]
    public void AMixture_CondensesAsAnIsolatedGridVoxelOfTheSameVolume()
    {
        using var world = CreateWorld(0.5f);
        var simulation = world.CreateSimulation(3, 3, 3);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(VoxelClassification.RoomSolid));
        simulation.SetVoxelClassification(chunk, 1, 1, 1, new VoxelClassification(0));
        var voxel = simulation.GetVoxelGasMixture(chunk, 1, 1, 1);
        using var mixture = world.CreateGasMixture(world.Config.VoxelVolume, 293f);
        foreach (var target in new[] { voxel, mixture })
        {
            target.AddGas(Water, 9000f / 256f, 293f);
            target.AddGas(Nitrogen, 4f, 293f);
        }

        float initialTemperature = mixture.Temperature;
        for (int run = 1; run <= 50; run++)
        {
            world.Tick(ThermalInterval);
            Assert.Multiple(() =>
            {
                Assert.That(mixture.GetMoles(Water), Is.EqualTo(voxel.GetMoles(Water)), $"water, run {run}");
                Assert.That(mixture.GetMoles(Nitrogen), Is.EqualTo(voxel.GetMoles(Nitrogen)), $"nitrogen, run {run}");
                Assert.That(mixture.Temperature, Is.EqualTo(voxel.Temperature), $"temperature, run {run}");
                Assert.That(mixture.Pressure, Is.EqualTo(voxel.Pressure), $"pressure, run {run}");
            });
        }

        Assert.That(mixture.Temperature, Is.GreaterThan(initialTemperature));
        Assert.That(mixture.GetMoles(Water), Is.LessThan(9000f / 256f));
    }

    /// <summary>
    ///     Each cell condenses at its own <c>R / V</c>. A cell four times as large with four times the gas must follow
    ///     the same temperature and pressure path.
    /// </summary>
    [Test]
    public void AMixture_ScalesCondensationWithItsVolume()
    {
        // A slow rate keeps the run clear of the absolute leftover cutoff, which would end the 1x cell's
        // condensation earlier than the 4x cell's.
        using var world = CreateWorld(0.1f);
        using var one = world.CreateGasMixture(1f, 293f);
        using var four = world.CreateGasMixture(4f, 293f);
        const float moles = 9000f / 256f;
        one.AddGas(Water, moles, 293f);
        four.AddGas(Water, 4f * moles, 293f);
        one.AddGas(Nitrogen, 2f, 293f);
        four.AddGas(Nitrogen, 8f, 293f);

        float startTemperature = one.Temperature;
        for (int run = 1; run <= 20; run++)
        {
            world.Tick(ThermalInterval);
            Assert.That(four.Temperature, Is.EqualTo(one.Temperature).Within(1e-4f).Percent, $"temperature, run {run}");
            Assert.That(four.Pressure, Is.EqualTo(one.Pressure).Within(1e-3f).Percent, $"pressure, run {run}");
            Assert.That(
                four.GetMoles(Water),
                Is.EqualTo(4f * one.GetMoles(Water)).Within(1e-3f).Percent,
                $"vapour, run {run}");
        }

        Assert.That(one.Temperature, Is.GreaterThan(startTemperature));
        Assert.That(one.GetMoles(Water), Is.LessThan(moles));
    }

    /// <summary>
    ///     Mixture cells have no neighbors. A condensing cell must warm up without moving heat into the cold cell next
    ///     to it in the same page.
    /// </summary>
    [Test]
    public void AMixture_NeverMovesHeatIntoTheNextCell()
    {
        using var world = CreateWorld(0.5f);
        using var condensing = world.CreateGasMixture(1f, 330f);
        using var inert = world.CreateGasMixture(1f, 90f);
        condensing.AddGas(Water, 30f, 330f);
        inert.AddGas(Nitrogen, 7f, 90f);
        float water = condensing.GetMoles(Water);

        world.Tick(ThermalInterval * 20);

        Assert.Multiple(() =>
        {
            Assert.That(inert.Temperature, Is.EqualTo(90f));
            Assert.That(inert.GetMoles(Nitrogen), Is.EqualTo(7f));
            Assert.That(inert.GetMoles(Water), Is.Zero);
            Assert.That(condensing.GetMoles(Water), Is.LessThan(water));
        });
    }

    /// <summary>
    ///     The world runs only the thermodynamics stage at its default interval, so every
    ///     <see cref="ThermalInterval" /> ticks make one run at a step scale of 1.
    /// </summary>
    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void SparseGrid_CondensesOnlyInTheAwakePopulatedChunks(AtmosTransportModel model)
    {
        using var world = CreateWorld(0.5f, model);
        var simulation = world.CreateSimulation(1, 1, 1);
        world.CreateSimulation(1, 1, 1);
        var east = SimSetup.CreateOpenChunk(simulation, new Int3(8, 0, 0));
        var west = SimSetup.CreateOpenChunk(simulation, new Int3(-8, 0, 0));
        var empty = SimSetup.CreateOpenChunk(simulation, default);
        var eastGas = simulation.GetVoxelGasMixture(east, 0, 0, 0);
        var westGas = simulation.GetVoxelGasMixture(west, 0, 0, 0);
        using var mixture = world.CreateGasMixture(world.Config.VoxelVolume, 293f);
        const float initialMoles = 9000f / 256f;
        foreach (var gas in new[] { eastGas, westGas, mixture })
            gas.AddGas(Water, initialMoles, 293f);

        simulation.SleepChunk(east);
        simulation.SleepChunk(west);
        simulation.SleepChunk(empty);
        var initial = world.CaptureCheckpoint();
        world.StartRecording();
        world.Tick(ThermalInterval);
        Assert.That(eastGas.GetMoles(Water), Is.EqualTo(initialMoles));
        Assert.That(westGas.GetMoles(Water), Is.EqualTo(initialMoles));
        Assert.That(mixture.GetMoles(Water), Is.LessThan(initialMoles));

        simulation.WakeChunk(empty);
        simulation.WakeChunk(east);
        world.Tick(ThermalInterval);
        float eastMoles = eastGas.GetMoles(Water);
        Assert.That(eastMoles, Is.LessThan(initialMoles));
        Assert.That(westGas.GetMoles(Water), Is.EqualTo(initialMoles));

        simulation.SleepChunk(east);
        simulation.WakeChunk(west);
        world.Tick(ThermalInterval);
        Assert.That(eastGas.GetMoles(Water), Is.EqualTo(eastMoles));
        Assert.That(westGas.GetMoles(Water), Is.EqualTo(eastMoles));

        var recording = world.StopRecording();
        var hash = world.ComputeStateHash();
        world.ReplayTo(initial, recording.Operations, hash.Position);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
    }

    private static AtmosWorld CreateWorld(float condensationRateFactor, AtmosTransportModel model = AtmosTransportModel.Euler)
    {
        var config = new AtmosConfig().WithThermal(t => new ThermalConfig(t) { CondensationRateFactor = condensationRateFactor });
        config.GasRegistry.AddGas(
            new GasProperties
            {
                Name = Nitrogen,
                MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
                MolarMass = 0.028014f
            },
            0.02f);

        config.GasRegistry.AddGas(
            new GasProperties
            {
                Name = Water,
                MolarHeatCapacityAtConstantVolume = 28f,
                MolarMass = 0.018015f
            },
            0.02f,
            boilingPoint: 373.15f,
            condensation: true,
            enthalpy: 40_657f);

        var world = new AtmosWorld(config, NumosLayouts.Get(model), TickRate);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.Thermodynamics);

        return world;
    }
}