using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.IntegrationTests;

[TestFixture]
public sealed class ThermodynamicsIntegrationTests
{
    [Test]
    public void IntraChunkThermalDiffusion_RunsOnlyOnEvenTicks()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.SetVoxelTemperature(chunk, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(chunk, 1, 0, 0, 200f);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 2f, 200f);

        simulation.Tick();
        var afterOddTick = simulation.GetChunkSnapshot(chunk);
        simulation.Tick();
        var afterEvenTick = simulation.GetChunkSnapshot(chunk);
        simulation.Tick();
        var afterNextOddTick = simulation.GetChunkSnapshot(chunk);

        Assert.Multiple(() =>
        {
            Assert.That(
                afterOddTick.Temperature[0],
                Is.EqualTo(400f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                afterOddTick.Temperature[1],
                Is.EqualTo(200f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                afterEvenTick.Temperature[0],
                Is.EqualTo(390f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                afterEvenTick.Temperature[1],
                Is.EqualTo(205f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                afterNextOddTick.Temperature,
                Is.EqualTo(afterEvenTick.Temperature).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void IntraChunkThermalDiffusion_IsBlockedBySolidVoxel()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { VacuumThreshold = 1f });
        using var simulation = new AtmosSimulation(config, 2, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.SetVoxelClassification(chunk, 1, 0, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelTemperature(chunk, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(chunk, 1, 0, 0, 200f);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.That(snapshot.Temperature, Is.EqualTo(new[] { 400f, 200f }));
    }

    [Test]
    public void IntraChunkThermalDiffusion_IgnoresVacuumVoxel()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f, VacuumThreshold = 1f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.SetVoxelTemperature(chunk, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(chunk, 1, 0, 0, 200f);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.That(snapshot.Temperature, Is.EqualTo(new[] { 400f, 200f }));
    }

    [Test]
    public void CrossChunkThermalDiffusion_TransfersHeatAcrossBoundaryOnEvenTick()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var hot = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        var cold = SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
        simulation.SetVoxelTemperature(hot, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(cold, 0, 0, 0, 200f);
        simulation.AddGasToVoxel(hot, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(cold, 0, 0, 0, SimConfigs.FirstGasName, 2f, 200f);

        simulation.Tick();
        var afterOddHot = simulation.GetChunkSnapshot(hot);
        var afterOddCold = simulation.GetChunkSnapshot(cold);
        simulation.Tick();
        var afterEvenHot = simulation.GetChunkSnapshot(hot);
        var afterEvenCold = simulation.GetChunkSnapshot(cold);

        Assert.Multiple(() =>
        {
            Assert.That(afterOddHot.Temperature[0], Is.EqualTo(400f));
            Assert.That(afterOddCold.Temperature[0], Is.EqualTo(200f));
            Assert.That(
                afterEvenHot.Temperature[0],
                Is.EqualTo(390f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                afterEvenCold.Temperature[0],
                Is.EqualTo(205f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void CrossChunkThermalDiffusion_LowCapacityVoxelsStopAtEquilibrium()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 0.01f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var hot = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        var cold = SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
        simulation.AddGasToVoxel(hot, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(cold, 0, 0, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        float energyBeforeDiffusion = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(hot),
            simulation.GetChunkSnapshot(cold));

        simulation.Tick();

        var hotSnapshot = simulation.GetChunkSnapshot(hot);
        var coldSnapshot = simulation.GetChunkSnapshot(cold);
        Assert.Multiple(() =>
        {
            Assert.That(
                hotSnapshot.Temperature[0],
                Is.EqualTo(300f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                coldSnapshot.Temperature[0],
                Is.EqualTo(300f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, hotSnapshot, coldSnapshot),
                Is.EqualTo(energyBeforeDiffusion).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void CrossChunkThermalDiffusion_MultipleFacesUseOneSymmetricSnapshot()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = 1f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var center = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        Int3[] neighborPositions = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY];
        AtmosChunkHandle[] neighbors = neighborPositions
            .Select(position => SimSetup.CreateOpenChunk(simulation, position))
            .ToArray();

        simulation.AddGasToVoxel(center, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        foreach (var neighbor in neighbors)
            simulation.AddGasToVoxel(neighbor, 0, 0, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        AtmosChunkSnapshot[] initialSnapshots = neighbors.Select(simulation.GetChunkSnapshot)
            .Prepend(simulation.GetChunkSnapshot(center))
            .ToArray();

        float initialEnergy = SimMetrics.TotalThermalEnergy(config, initialSnapshots);
        simulation.Tick();

        var centerSnapshot = simulation.GetChunkSnapshot(center);
        AtmosChunkSnapshot[] neighborSnapshots = neighbors.Select(simulation.GetChunkSnapshot).ToArray();
        AtmosChunkSnapshot[] finalSnapshots = neighborSnapshots.Prepend(centerSnapshot).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(
                centerSnapshot.Temperature[0],
                Is.EqualTo(200f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                neighborSnapshots.Select(snapshot => snapshot.Temperature[0]),
                Is.All.EqualTo(250f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, finalSnapshots),
                Is.EqualTo(initialEnergy).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void BoundaryGasFlow_OnEvenTickUpdatesCapacitiesBeforeThermalDiffusion()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        var first = config.GasRegistry[SimConfigs.FirstGasId];
        first.MolarHeatCapacityAtConstantVolume = 1f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, first);
        var second = config.GasRegistry[SimConfigs.SecondGasId];
        second.MolarHeatCapacityAtConstantVolume = 4f;
        config.GasRegistry.Replace(SimConfigs.SecondGasId, second);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        var target = SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.FirstGasName, 3f, 400f);
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.SecondGasName, 1f, 400f);
        simulation.AddGasToVoxel(target, 0, 0, 0, SimConfigs.FirstGasName, 1f, 200f);
        var initialSource = simulation.GetChunkSnapshot(source);
        var initialTarget = simulation.GetChunkSnapshot(target);
        float initialMoles = SimMetrics.TotalMoles(initialSource, initialTarget);
        float initialEnergy = SimMetrics.TotalThermalEnergy(config, initialSource, initialTarget);

        simulation.Tick();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0.25f });
        simulation.SetAtmosConfig(config);
        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                sourceSnapshot.Temperature[0],
                Is.EqualTo(399.277588f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                targetSnapshot.Temperature[0],
                Is.EqualTo(322.548401f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(initialMoles).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, sourceSnapshot, targetSnapshot),
                Is.EqualTo(initialEnergy).Within(SimTestHelpers.EnergyTolerance));
        });
    }

    [TestCase(1, 0, 0, 2, 1, 1, 0, 1, 1)]
    [TestCase(-1, 0, 0, 0, 1, 1, 2, 1, 1)]
    [TestCase(0, 1, 0, 1, 2, 1, 1, 0, 1)]
    [TestCase(0, -1, 0, 1, 0, 1, 1, 2, 1)]
    [TestCase(0, 0, 1, 1, 1, 2, 1, 1, 0)]
    [TestCase(0, 0, -1, 1, 1, 0, 1, 1, 2)]
    public void CrossChunkThermalDiffusion_MapsEveryFaceToTheOppositeNeighborFace(
        int dx, int dy, int dz,
        int sourceX, int sourceY, int sourceZ,
        int targetX, int targetY, int targetZ)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 3, 3, 3);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            sourceX,
            sourceY,
            sourceZ,
            SimSetup.RoomId,
            400f);

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(dx, dy, dz),
            targetX,
            targetY,
            targetZ,
            SimSetup.RoomId + 1,
            200f);

        simulation.AddGasToVoxel(
            source,
            sourceX,
            sourceY,
            sourceZ,
            SimConfigs.FirstGasName,
            1f,
            400f);

        simulation.AddGasToVoxel(
            target,
            targetX,
            targetY,
            targetZ,
            SimConfigs.FirstGasName,
            2f,
            200f);

        simulation.Tick();
        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int sourceIndex = SimTestHelpers.Index(sourceX, sourceY, sourceZ, 3, 3);
        int targetIndex = SimTestHelpers.Index(targetX, targetY, targetZ, 3, 3);
        Assert.Multiple(() =>
        {
            Assert.That(
                sourceSnapshot.Temperature[sourceIndex],
                Is.EqualTo(390f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                targetSnapshot.Temperature[targetIndex],
                Is.EqualTo(205f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void IntraChunkThermalDiffusion_LowCapacityVoxelsStopAtEquilibrium()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 0.01f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        float energyBeforeDiffusion = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(chunk));

        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                snapshot.Temperature[0],
                Is.EqualTo(300f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                snapshot.Temperature[1],
                Is.EqualTo(300f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, snapshot),
                Is.EqualTo(energyBeforeDiffusion).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void IntraChunkThermalDiffusion_AggregateOutflowCannotExceedSourceEnergy()
    {
        const int size = 3;
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f, VacuumThreshold = 1f });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 0.01f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        (int X, int Y)[] coldNeighbors = [(0, 1), (2, 1), (1, 0), (1, 2)];
        simulation.AddGasToVoxel(chunk, 1, 1, 0, SimConfigs.FirstGasName, 1f, 300f);
        foreach ((int x, int y) in coldNeighbors)
            simulation.AddGasToVoxel(chunk, x, y, 0, SimConfigs.FirstGasName, 1f, 100f);

        simulation.Tick();
        float energyBeforeDiffusion = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(chunk));

        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                snapshot.Temperature.All(temperature =>
                    float.IsFinite(temperature) && temperature >= 0f && temperature <= 300f),
                Is.True);

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, snapshot),
                Is.EqualTo(energyBeforeDiffusion).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void IntraChunkThermalDiffusion_FloatArithmeticBoundsLongRunningEnergyDrift()
    {
        const int size = 4;
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.7f });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 2.75f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, size);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            int sequence = x + y * size + z * size * size;
            float moles = 0.5f + sequence % 7 * 0.37f;
            float temperature = 150f + sequence % 11 * 23.7f;
            simulation.AddGasToVoxel(chunk, x, y, z, SimConfigs.FirstGasName, moles, temperature);
        }

        double initialEnergy = SimMetrics.TotalThermalEnergyPrecise(
            config,
            simulation.GetChunkSnapshot(chunk));

        for (int tick = 0; tick < 200; tick++)
            simulation.Tick();

        double finalEnergy = SimMetrics.TotalThermalEnergyPrecise(
            config,
            simulation.GetChunkSnapshot(chunk));

        double relativeDrift = Math.Abs(finalEnergy - initialEnergy) / initialEnergy;

        Assert.That(relativeDrift, Is.LessThan(2e-6d));
    }

    [Test]
    public void IntraChunkThermalDiffusion_LargeHeatCapacitiesAvoidIntermediateOverflow()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = float.MaxValue });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = float.MaxValue;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);

        using var simulation = new AtmosSimulation(config, 2, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.That(snapshot.Temperature, Is.All.EqualTo(300f).Within(SimTestHelpers.Tolerance));
    }

    [Test]
    public void EulerFlow_MaximumHeatCapacitiesStayFiniteByFallingBackToVacuumTransport()
    {
        // C = n·Cv fits in float here, but C·T/V does not, so the Euler stage cannot form an energy density for
        // either voxel. It must sweep them as vacuum, count them, and leave every field finite with the gas intact.
        var config = SimConfigs.CreateDeterministicConfig();
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = float.MaxValue;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);

        using var simulation = new AtmosSimulation(config, 2, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 200f);
        float initialMoles = SimMetrics.TotalMoles(simulation.GetChunkSnapshot(chunk));

        simulation.Tick();
        var flow = simulation.GetLastFlowDiagnostics();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        TestContext.Out.WriteLine(flow.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(flow.NonFiniteCellCount, Is.GreaterThan(0));
            Assert.That(snapshot.Temperature, Is.All.Matches<float>(float.IsFinite));
            Assert.That(snapshot.TotalPressure, Is.All.Matches<float>(float.IsFinite));
            Assert.That(snapshot.Velocity(simulation).X, Is.All.Zero);
            Assert.That(snapshot.Gases.Single().Moles, Is.All.Matches<float>(float.IsFinite));
            Assert.That(SimMetrics.TotalMoles(snapshot), Is.EqualTo(initialMoles).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void EulerFlow_LargeHeatCapacitiesFlowWithoutFallingBack()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 1e30f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);

        using var simulation = new AtmosSimulation(config, 2, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 200f);
        var initial = simulation.GetChunkSnapshot(chunk);
        float initialMoles = SimMetrics.TotalMoles(initial);
        float initialPressureGap = initial.TotalPressure[0] - initial.TotalPressure[1];

        simulation.Tick();
        var flow = simulation.GetLastFlowDiagnostics();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        TestContext.Out.WriteLine(flow.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(flow.NonFiniteCellCount, Is.Zero);
            Assert.That(flow.Substeps, Is.GreaterThan(0));
            Assert.That(snapshot.Temperature, Is.All.Matches<float>(float.IsFinite));
            Assert.That(snapshot.TotalPressure, Is.All.Matches<float>(float.IsFinite));
            Assert.That(snapshot.Velocity(simulation).X, Is.All.Matches<float>(float.IsFinite));
            Assert.That(
                snapshot.TotalPressure[0] - snapshot.TotalPressure[1],
                Is.LessThan(initialPressureGap),
                "gas should have moved down the pressure gradient");

            Assert.That(SimMetrics.TotalMoles(snapshot), Is.EqualTo(initialMoles).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void CrossChunkThermalDiffusion_MaximumHeatCapacitiesAvoidIntermediateOverflow()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = float.MaxValue });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = float.MaxValue;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);

        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var hot = SimSetup.CreateOpenChunk(simulation, default);
        var cold = SimSetup.CreateOpenChunk(simulation, Int3.PosX);
        simulation.AddGasToVoxel(hot, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(cold, 0, 0, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        simulation.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(
                simulation.GetVoxelSnapshot(hot, 0).Temperature,
                Is.EqualTo(300f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                simulation.GetVoxelSnapshot(cold, 0).Temperature,
                Is.EqualTo(300f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DepthOneChunks_ConductThermalEnergyAcrossZBoundaryWhenAnotherEdgeAlsoEmitsAnEvent()
    {
        const int width = 3;
        const int height = 3;
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, width, height, 1);
        var hot = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            0,
            1,
            0,
            SimSetup.RoomId,
            400f);

        var cold = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 1),
            0,
            1,
            0,
            SimSetup.RoomId + 1,
            200f);

        simulation.AddGasToVoxel(hot, 0, 1, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(cold, 0, 1, 0, SimConfigs.FirstGasName, 2f, 200f);
        float initialEnergy = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(hot),
            simulation.GetChunkSnapshot(cold));

        simulation.Tick();
        simulation.Tick();

        int index = SimTestHelpers.Index(0, 1, 0, width, height);
        var hotSnapshot = simulation.GetChunkSnapshot(hot);
        var coldSnapshot = simulation.GetChunkSnapshot(cold);
        Assert.Multiple(() =>
        {
            // The voxel at (0, 1, 0) sits on the chunk's X edge, so it already emits a boundary
            // event regardless of depth. This confirms the Z boundary conducts too, rather than
            // being skipped just because an X-facing event happened to fire for the same voxel.
            Assert.That(hotSnapshot.Temperature[index], Is.LessThan(400f));
            Assert.That(coldSnapshot.Temperature[index], Is.GreaterThan(200f));
            Assert.That(
                SimMetrics.TotalThermalEnergy(config, hotSnapshot, coldSnapshot),
                Is.EqualTo(initialEnergy).Within(SimTestHelpers.EnergyTolerance));
        });
    }

    [Test]
    public void CrossChunkThermalDiffusion_IsBlockedBySolidNeighbor()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { VacuumThreshold = 1f });
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var hot = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        var solid = simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.SetChunkClassification(solid, VoxelClassification.RoomSolid);
        simulation.SetVoxelTemperature(hot, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(solid, 0, 0, 0, 200f);
        simulation.AddGasToVoxel(hot, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);

        simulation.Tick();
        simulation.Tick();

        var hotSnapshot = simulation.GetChunkSnapshot(hot);
        var solidSnapshot = simulation.GetChunkSnapshot(solid);
        Assert.Multiple(() =>
        {
            Assert.That(hotSnapshot.Temperature[0], Is.EqualTo(400f));
            Assert.That(solidSnapshot.Temperature[0], Is.EqualTo(200f));
        });
    }

    [Test]
    public void CrossChunkThermalDiffusion_IgnoresVacuumNeighbor()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f, VacuumThreshold = 1f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var hot = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        var vacuum = SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
        simulation.SetVoxelTemperature(hot, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(vacuum, 0, 0, 0, 200f);
        simulation.AddGasToVoxel(hot, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);

        simulation.Tick();
        simulation.Tick();

        var hotSnapshot = simulation.GetChunkSnapshot(hot);
        var vacuumSnapshot = simulation.GetChunkSnapshot(vacuum);
        Assert.Multiple(() =>
        {
            Assert.That(hotSnapshot.Temperature[0], Is.EqualTo(400f));
            Assert.That(vacuumSnapshot.Temperature[0], Is.EqualTo(200f));
        });
    }

    [Test]
    public void IntraChunkThermalDiffusion_VoidNeighborWithRetainedGasDoesNotConduct()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 200f);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.Temperature[0], Is.EqualTo(400f));
            Assert.That(snapshot.Temperature[1], Is.EqualTo(200f));
        });
    }

    [Test]
    public void Condensation_RunsOnEvenTickAndReleasesInternalPhaseChangeEnergy()
    {
        var config = CreateCondensationConfig();
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.SetVoxelTemperature(chunk, 0, 0, 0, 200f);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 10f, 200f);

        simulation.Tick();
        var afterOddTick = simulation.GetChunkSnapshot(chunk);
        simulation.Tick();
        var afterEvenTick = simulation.GetChunkSnapshot(chunk);

        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(afterOddTick, SimConfigs.FirstGasId, 0),
                Is.EqualTo(10f));

            Assert.That(afterOddTick.Temperature[0], Is.EqualTo(200f));
            Assert.That(
                SimMetrics.Moles(afterEvenTick, SimConfigs.FirstGasId, 0),
                Is.EqualTo(7.5000255f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                afterEvenTick.Temperature[0],
                Is.EqualTo(200.6666576f).Within(SimTestHelpers.Tolerance));
        });
    }

    [TestCase(0f)]
    [TestCase(-2f)]
    public void Condensation_NonPositiveMolarHeatCapacityAtConstantVolumeUsesConfiguredFallback(
        float configuredMolarHeatCapacityAtConstantVolume)
    {
        var config = CreateCondensationConfig();
        config.DefaultMolarHeatCapacityAtConstantVolume = 2f;
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = configuredMolarHeatCapacityAtConstantVolume;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 10f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(7.4996104f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                snapshot.Temperature[0],
                Is.EqualTo(201.667013f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void Condensation_RequiresEnabledGate()
    {
        var config = CreateCondensationConfig();
        config.GasRegistry.EditPhaseChange(SimConfigs.FirstGasId, gas => gas with { CondensationEnabled = false });
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 10f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0), Is.EqualTo(10f));
            Assert.That(snapshot.Temperature[0], Is.EqualTo(200f));
        });
    }

    [Test]
    public void Condensation_DoesNotOccurAtSaturationPressure()
    {
        var config = CreateCondensationConfig();
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 5f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0), Is.EqualTo(5f));
            Assert.That(snapshot.Temperature[0], Is.EqualTo(200f));
        });
    }

    [Test]
    public void CondensationRateFactor_AboveOneIsClampedToOne()
    {
        var config = CreateCondensationConfig();
        config.WithThermal(t => new ThermalConfig(t) { CondensationRateFactor = 2f });
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 10f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(5.000051f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                snapshot.Temperature[0],
                Is.EqualTo(201.9999592f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void Condensation_LatentHeatingConvergesWaterVaporToWarmedSaturation()
    {
        const float initialMoles = 9000f / 256f;
        const float initialTemperature = 293f;
        var config = SimConfigs.CreateDeterministicConfig();
        config.VoxelVolume = 1f;
        config.SaturationReferencePressure = AtmosPhysicalConstants.StandardAtmosphericPressure;
        config.WithThermal(t => new ThermalConfig(t) { CondensationRateFactor = 1f });
        config.GasRegistry =
        [
            new GasProperties
            {
                Name = "Water vapor",
                MolarHeatCapacityAtConstantVolume = 33f
            }
        ];

        config.WithPhaseChange(0, 373f, 40_650f);

        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(
            chunk,
            0,
            0,
            0,
            "Water vapor",
            initialMoles,
            initialTemperature);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        float remainingMoles = SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0);
        float finalTemperature = snapshot.Temperature[0];
        double partialPressure = remainingMoles *
                                 AtmosPhysicalConstants.MolarGasConstant *
                                 finalTemperature /
                                 config.VoxelVolume;

        var water = config.GasRegistry.GetPhaseChange(0);
        double exponent = -water.MolarEnthalpyOfVaporization /
                          AtmosPhysicalConstants.MolarGasConstant *
                          (1d / finalTemperature - 1d / water.BoilingPoint);

        double saturationPressure = config.SaturationReferencePressure * Math.Exp(exponent);
        double relativeSaturationError = Math.Abs(partialPressure - saturationPressure) /
                                         saturationPressure;

        Assert.Multiple(() =>
        {
            Assert.That(remainingMoles, Is.EqualTo(32.87925f).Within(0.002f));
            Assert.That(finalTemperature, Is.EqualTo(373.195f).Within(0.05f));
            Assert.That(finalTemperature, Is.LessThan(400f));
            Assert.That(float.IsFinite(remainingMoles) && float.IsFinite(finalTemperature), Is.True);
            Assert.That(relativeSaturationError, Is.LessThan(1e-4d));
        });
    }

    [Test]
    public void Condensation_MixedInertGasUsesOtherHeatCapacityBeforeApplyingRateFactor()
    {
        const float initialTemperature = 200f;
        const float initialVaporMoles = 10f;
        const float inertMoles = 10f;
        const float molarHeatCapacity = 5f;
        const float molarEnthalpyOfVaporization = 5000f;
        const float equilibriumCondensedMoles = 4f;
        const float condensationRateFactor = 0.5f;
        float molarInternalEnergyOfVaporization = MathF.Max(
            0f,
            molarEnthalpyOfVaporization -
            AtmosPhysicalConstants.MolarGasConstant * initialTemperature);

        float equilibriumRemainingHeatCapacity =
            (initialVaporMoles - equilibriumCondensedMoles + inertMoles) * molarHeatCapacity;

        float equilibriumTemperature = initialTemperature +
                                       equilibriumCondensedMoles /
                                       equilibriumRemainingHeatCapacity *
                                       molarInternalEnergyOfVaporization;

        var config = SimConfigs.CreateDeterministicConfig();
        config.WithThermal(t => new ThermalConfig(t) { CondensationRateFactor = condensationRateFactor });
        config.SaturationReferencePressure =
            (initialVaporMoles - equilibriumCondensedMoles) *
            (AtmosPhysicalConstants.MolarGasConstant / config.VoxelVolume) *
            equilibriumTemperature;

        config.GasRegistry =
        [
            new GasProperties
            {
                Name = "Condensable",
                MolarHeatCapacityAtConstantVolume = molarHeatCapacity
            },
            new GasProperties
            {
                Name = "Inert",
                MolarHeatCapacityAtConstantVolume = molarHeatCapacity
            }
        ];

        config.WithPhaseChange(0, equilibriumTemperature, molarEnthalpyOfVaporization);

        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(
            chunk,
            0,
            0,
            0,
            "Condensable",
            initialVaporMoles,
            initialTemperature);

        simulation.AddGasToVoxel(
            chunk,
            0,
            0,
            0,
            "Inert",
            inertMoles,
            initialTemperature);

        simulation.Tick();
        simulation.Tick();

        float expectedCondensedMoles = equilibriumCondensedMoles * condensationRateFactor;
        float expectedVaporMoles = initialVaporMoles - expectedCondensedMoles;
        float expectedRemainingHeatCapacity =
            (expectedVaporMoles + inertMoles) * molarHeatCapacity;

        float expectedTemperature = initialTemperature +
                                    expectedCondensedMoles /
                                    expectedRemainingHeatCapacity *
                                    molarInternalEnergyOfVaporization;

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(expectedVaporMoles).Within(0.001f));

            Assert.That(
                SimMetrics.Moles(snapshot, SimConfigs.SecondGasId, 0),
                Is.EqualTo(inertMoles));

            Assert.That(
                snapshot.Temperature[0],
                Is.EqualTo(expectedTemperature).Within(0.001f));
        });
    }

    [Test]
    public void Condensation_ZeroFloatInternalEnergyUsesTheIsothermalEquilibrium()
    {
        const float initialTemperature = 200f;
        var config = CreateCondensationConfig();
        config.WithThermal(t => new ThermalConfig(t) { CondensationRateFactor = 1f });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 1e-9f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        var phaseChange = config.GasRegistry.EditPhaseChange(
            SimConfigs.FirstGasId,
            current => current with
            {
                MolarEnthalpyOfVaporization = AtmosPhysicalConstants.MolarGasConstant * initialTemperature
            });

        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(
            chunk,
            0,
            0,
            0,
            "Condensable",
            10f,
            initialTemperature);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                phaseChange.MolarEnthalpyOfVaporization -
                AtmosPhysicalConstants.MolarGasConstant * initialTemperature,
                Is.Zero);

            Assert.That(
                SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(5f).Within(SimTestHelpers.Tolerance));

            Assert.That(snapshot.Temperature[0], Is.EqualTo(initialTemperature));
        });
    }

    [Test]
    public void Condensation_ClausiusClapeyronExponentUsesMolarGasConstant()
    {
        const float temperature = 150f;
        const float initialMoles = 6f;
        var config = CreateCondensationConfig();
        var gas = config.GasRegistry.EditPhaseChange(
            SimConfigs.FirstGasId,
            current => current with { MolarEnthalpyOfVaporization = 1000f });

        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", initialMoles, temperature);

        simulation.Tick();
        simulation.Tick();

        double exponent = -gas.MolarEnthalpyOfVaporization /
                          AtmosPhysicalConstants.MolarGasConstant *
                          (1d / temperature - 1d / gas.BoilingPoint);

        double saturationPressure = config.SaturationReferencePressure * Math.Exp(exponent);
        double expectedCondensedMoles =
            (initialMoles * temperature - saturationPressure) /
            temperature *
            simulation.Config.GetThermal().CondensationRateFactor;

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.That(
            SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0),
            Is.EqualTo(initialMoles - expectedCondensedMoles).Within(SimTestHelpers.Tolerance));
    }

    [Test]
    public void Condensation_LargeHeatCapacityAvoidsEnergyCancellationOverflow()
    {
        var config = CreateCondensationConfig();
        config.SaturationReferencePressure = 200f;
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 1e37f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        config.GasRegistry.EditPhaseChange(
            SimConfigs.FirstGasId,
            current => current with { MolarEnthalpyOfVaporization = AtmosPhysicalConstants.MolarGasConstant * 200f });

        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 2f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(snapshot.Temperature[0], Is.EqualTo(200f));
            Assert.That(float.IsFinite(snapshot.Temperature[0]), Is.True);
        });
    }

    [Test]
    public void Condensation_InfiniteSaturationPressureDoesNotCondense()
    {
        var config = CreateCondensationConfig();
        config.GasRegistry.EditPhaseChange(
            SimConfigs.FirstGasId,
            current => current with { BoilingPoint = 1f, MolarEnthalpyOfVaporization = float.MaxValue });

        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, "Condensable", 10f, 200f);

        simulation.Tick();
        simulation.Tick();

        Assert.That(
            SimMetrics.Moles(
                simulation.GetChunkSnapshot(chunk),
                SimConfigs.FirstGasId,
                0),
            Is.EqualTo(10f));
    }

    [Test]
    public void Condensation_SkipsGasMissingFromRegistry()
    {
        var config = CreateCondensationConfig();
        config.GasRegistry.Add(TestGases.Create(SimConfigs.SecondGasName));
        using var simulation = new AtmosSimulation(config, 1, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.SecondGasName, 10f, 200f);
        // Existing gas can outlive its registration after a configuration replacement.
        config.GasRegistry.RemoveAt(SimConfigs.SecondGasId);
        simulation.SetAtmosConfig(config);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(SimMetrics.Moles(snapshot, SimConfigs.SecondGasId, 0), Is.EqualTo(10f));
            Assert.That(snapshot.Temperature[0], Is.EqualTo(200f));
        });
    }

    private static AtmosConfig CreateCondensationConfig()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.GasRegistry =
        [
            new GasProperties
            {
                Name = "Condensable",
                MolarHeatCapacityAtConstantVolume = 5f,
                LiquidId = 12
            }
        ];

        return config.WithPhaseChange(0, 200f, AtmosPhysicalConstants.MolarGasConstant * 200f + 10f);
    }
}