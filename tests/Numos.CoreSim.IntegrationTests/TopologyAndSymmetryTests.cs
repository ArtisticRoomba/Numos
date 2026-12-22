using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.IntegrationTests;

[TestFixture]
public sealed class TopologyAndSymmetryTests
{
    [Test]
    public void Restore_RejectsCartesianEdgesUsingSavedDimensions([Values] bool active, [Values] bool crossChunk)
    {
        using var source = new AtmosWorld(SimConfigs.CreateDeterministicConfig());
        var simulation = source.CreateSimulation(3, 2, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var first = crossChunk
            ? simulation.GetCellRef(simulation.CreateAndRegisterChunk(new Int3(-1, 0, 0)), 2)
            : simulation.GetCellRef(chunk, 0);
        var neighbor = simulation.GetCellRef(chunk, crossChunk ? (ushort)0 : (ushort)1);
        Assert.That(() => source.CreatePortal(first, neighbor), Throws.ArgumentException);
        source.CreatePortal(first, simulation.GetCellRef(chunk, 2));
        if (active)
            source.Tick();

        var checkpoint = source.CaptureCheckpoint();
        var links = checkpoint.LinkSlots.Single().Links;
        links[0] = links[0] with { Second = neighbor };
        using var target = new AtmosWorld(SimConfigs.CreateDeterministicConfig());
        var before = target.ComputeStateHash();
        Assert.That(() => target.RestoreCheckpoint(checkpoint), Throws.ArgumentException);
        Assert.That(target.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void Restore_AcceptsNonneighborsAndLinksOutsideTheGrid([Values] bool active)
    {
        using var source = new AtmosWorld(SimConfigs.CreateDeterministicConfig());
        var first = source.CreateSimulation(3, 1, 1);
        var second = source.CreateSimulation(3, 1, 1);
        var chunk = first.CreateAndRegisterChunk(default);
        var other = second.CreateAndRegisterChunk(default);
        var origin = first.GetCellRef(chunk, 0);
        using var tank = source.CreateGasMixture(1f);
        using var spare = source.CreateGasMixture(1f);
        source.CreatePortal(origin, first.GetCellRef(chunk, 2));
        source.CreatePortal(origin, second.GetCellRef(other, 1));
        source.CreatePortal(tank.CellRef, spare.CellRef);
        source.CreatePortal(tank.CellRef, first.GetCellRef(chunk, 1));
        if (active)
            source.Tick();

        var checkpoint = source.CaptureCheckpoint();
        using var target = new AtmosWorld(SimConfigs.CreateDeterministicConfig());
        target.RestoreCheckpoint(checkpoint);
        Assert.That(target.ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        target.Tick();
        Assert.That(target.ActiveLinkCount, Is.EqualTo(4));
    }

    [Test]
    public void Restore_AllowsRetiringLinksAfterTheirSimulationIsGone([Values] bool active)
    {
        using var world = new AtmosWorld(SimConfigs.CreateDeterministicConfig());
        var simulation = world.CreateSimulation(3, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        world.CreatePortal(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 2));
        if (active)
            world.Tick();

        world.DestroySimulation(simulation);
        var checkpoint = world.CaptureCheckpoint();
        Assert.That(checkpoint.LinkSets.Single().State, Is.EqualTo(AtmosWorldLinkSetState.PendingRemoval));
        world.Tick();
        world.RestoreCheckpoint(checkpoint);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        world.Tick();
        Assert.That(world.CaptureCheckpoint().LinkSets, Is.Empty);
    }

    [Test]
    public void ClassificationChangeWhileAwake_RebuildsFlowTopologyImmediately()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 3, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        SimSetup.SetAllTemperatures(simulation, chunk, 3, 1, 1);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 2f, 300f);
        simulation.SetVoxelClassification(chunk, 1, 0, 0, VoxelClassification.RoomSolid);

        simulation.Tick();
        var whileBlocked = simulation.GetChunkSnapshot(chunk);
        simulation.SetVoxelClassification(
            chunk,
            1,
            0,
            0,
            new VoxelClassification(SimSetup.RoomId));

        simulation.Tick();
        var afterOpening = simulation.GetChunkSnapshot(chunk);

        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(whileBlocked, SimConfigs.FirstGasId, 0),
                Is.EqualTo(2f));

            Assert.That(SimMetrics.Moles(whileBlocked, SimConfigs.FirstGasId, 1), Is.Zero);
            Assert.That(
                SimMetrics.Moles(afterOpening, SimConfigs.FirstGasId, 0),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(afterOpening, SimConfigs.FirstGasId, 1),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(afterOpening),
                Is.EqualTo(2f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void MirroredInitialState_ProducesMirroredResultWithoutDirectionalBias()
    {
        float[] initialMoles = [2f, 0.5f, 1.25f, 0.25f, 3f];
        float[] forward = RunSingleTick(initialMoles);
        float[] mirrored = RunSingleTick(initialMoles.Reverse().ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(mirrored, Is.EqualTo(forward.Reverse()).Within(SimTestHelpers.Tolerance));
            Assert.That(forward.Sum(), Is.EqualTo(initialMoles.Sum()).Within(SimTestHelpers.Tolerance));
            Assert.That(mirrored.Sum(), Is.EqualTo(initialMoles.Sum()).Within(SimTestHelpers.Tolerance));
            Assert.That(forward, Is.All.GreaterThanOrEqualTo(0f));
            Assert.That(mirrored, Is.All.GreaterThanOrEqualTo(0f));
        });
    }

    [Test]
    public void ThermalDiffusion_MirroredLineProducesMirroredTemperatures()
    {
        float[] initialTemperatures = [400f, 200f, 200f];
        float[] forward = RunThermalDiffusion(initialTemperatures);
        float[] mirrored = RunThermalDiffusion(initialTemperatures.Reverse().ToArray());

        Assert.Multiple(() =>
        {
            Assert.That(
                forward,
                Is.EqualTo(new[] { 390f, 210f, 200f }).Within(SimTestHelpers.Tolerance));

            Assert.That(
                mirrored,
                Is.EqualTo(forward.Reverse()).Within(SimTestHelpers.Tolerance));

            Assert.That(
                forward.Sum(),
                Is.EqualTo(initialTemperatures.Sum()).Within(SimTestHelpers.Tolerance));

            Assert.That(
                mirrored.Sum(),
                Is.EqualTo(initialTemperatures.Sum()).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void ThermalDiffusion_SymmetricHotCenterHeatsEquivalentNeighborsEqually()
    {
        const int size = 3;
        var config = CreateThermalOnlyConfig(0.05f);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        (int X, int Y)[] neighbors = [(0, 1), (2, 1), (1, 0), (1, 2)];
        simulation.AddGasToVoxel(chunk, 1, 1, 0, SimConfigs.FirstGasName, 1f, 400f);
        foreach ((int x, int y) in neighbors)
            simulation.AddGasToVoxel(chunk, x, y, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        float energyBeforeDiffusion = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(chunk));

        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        int centerIndex = SimTestHelpers.Index(1, 1, 0, size, size);
        float[] neighborTemperatures = neighbors
            .Select(position => snapshot.Temperature[SimTestHelpers.Index(position.X, position.Y, 0, size, size)])
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(
                snapshot.Temperature[centerIndex],
                Is.EqualTo(360f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                neighborTemperatures,
                Is.EqualTo(Enumerable.Repeat(210f, neighbors.Length)).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, snapshot),
                Is.EqualTo(energyBeforeDiffusion).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void ThermalDiffusion_GasBearingVoxelsRemainWithinInitialExtrema()
    {
        const int size = 3;
        var config = CreateThermalOnlyConfig(1f);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        (int X, int Y)[] neighbors = [(0, 1), (2, 1), (1, 0), (1, 2)];
        simulation.AddGasToVoxel(chunk, 1, 1, 0, SimConfigs.FirstGasName, 1f, 200f);
        foreach ((int x, int y) in neighbors)
            simulation.AddGasToVoxel(chunk, x, y, 0, SimConfigs.FirstGasName, 1f, 400f);

        simulation.Tick();
        float energyBeforeDiffusion = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(chunk));

        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        int centerIndex = SimTestHelpers.Index(1, 1, 0, size, size);
        int[] populatedIndices =
        [
            centerIndex,
            .. neighbors.Select(position => SimTestHelpers.Index(position.X, position.Y, 0, size, size))
        ];

        Assert.Multiple(() =>
        {
            Assert.That(
                snapshot.Temperature[centerIndex],
                Is.EqualTo(400f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                populatedIndices.All(index =>
                    float.IsFinite(snapshot.Temperature[index]) &&
                    snapshot.Temperature[index] >= 200f &&
                    snapshot.Temperature[index] <= 400f),
                Is.True);

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, snapshot),
                Is.EqualTo(energyBeforeDiffusion).Within(SimTestHelpers.Tolerance));
        });
    }

    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    [TestCase(float.NegativeInfinity)]
    [TestCase(0f)]
    [TestCase(-0.05f)]
    public void ThermalDiffusion_NonFiniteOrNonPositiveConductanceIsNoOp(float thermalConductance)
    {
        var config = CreateThermalOnlyConfig(thermalConductance);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 200f);

        simulation.Tick();
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        Assert.That(
            snapshot.Temperature,
            Is.EqualTo(new[] { 400f, 200f }).Within(SimTestHelpers.Tolerance));
    }

    private static float[] RunThermalDiffusion(float[] initialTemperatures)
    {
        var config = CreateThermalOnlyConfig(0.05f);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, initialTemperatures.Length, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        for (int x = 0; x < initialTemperatures.Length; x++)
        {
            simulation.AddGasToVoxel(
                chunk,
                x,
                0,
                0,
                SimConfigs.FirstGasName,
                1f,
                initialTemperatures[x]);
        }

        simulation.Tick();
        simulation.Tick();

        return simulation.GetChunkSnapshot(chunk).Temperature;
    }

    private static AtmosConfig CreateThermalOnlyConfig(float thermalConductance)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.WithThermal(t => new ThermalConfig(t) { ThermalConductance = thermalConductance });
        var gas = config.GasRegistry[SimConfigs.FirstGasId];
        gas.MolarHeatCapacityAtConstantVolume = 1f;
        config.GasRegistry.Replace(SimConfigs.FirstGasId, gas);
        return config;
    }

    private static float[] RunSingleTick(float[] initialMoles)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = new AtmosSimulation(config, initialMoles.Length, 1, 1, tickRate: SimTestHelpers.PinnedTickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        SimSetup.SetAllTemperatures(simulation, chunk, initialMoles.Length, 1, 1);
        for (int x = 0; x < initialMoles.Length; x++)
        {
            simulation.AddGasToVoxel(
                chunk,
                x,
                0,
                0,
                SimConfigs.FirstGasName,
                initialMoles[x],
                SimConfigs.DefaultTemperature);
        }

        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        return Enumerable.Range(0, initialMoles.Length)
            .Select(index => SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, index))
            .ToArray();
    }
}
