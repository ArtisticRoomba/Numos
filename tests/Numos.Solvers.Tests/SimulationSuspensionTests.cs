using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;
using Numos.Testing;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class SimulationSuspensionTests
{
    private const int TickRate = 20;
    private const float Temperature = 300f;

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    [NonParallelizable]
    public void CartesianFlowPausesAndResumesWithIdenticalStateAcrossWorkerCounts(AtmosTransportModel model)
    {
        var serial = RunCartesianFlow(model, 1);
        var parallel = RunCartesianFlow(model, 4);

        Assert.That(parallel, Is.EqualTo(serial));
    }

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void ASharedDockTransfersGasAndHeatOnlyOnAvailableEdges(AtmosTransportModel model)
    {
        using var world = new AtmosWorld(new TestAtmosConfig().WithTransport(0, 0.02f, 0.1f),
            NumosLayouts.Get(model), TickRate);
        var paused = world.CreateSimulation(1, 1, 1);
        var running = world.CreateSimulation(1, 1, 1);
        var pausedGas = AddChunk(paused, default, 40f);
        var runningGas = AddChunk(running, default, 40f);
        var pausedHeat = AddChunk(paused, Int3.PosX * 3, 20f, 450f);
        var runningHeat = AddChunk(running, Int3.PosX * 3, 20f, 450f);
        using var pausedGasTarget = world.CreateGasMixture(1f, Temperature);
        using var runningGasTarget = world.CreateGasMixture(1f, Temperature);
        using var pausedHeatTarget = world.CreateGasMixture(1f, Temperature);
        using var runningHeatTarget = world.CreateGasMixture(1f, Temperature);
        pausedHeatTarget.AddGas(0, 20f, Temperature);
        runningHeatTarget.AddGas(0, 20f, Temperature);

        world.CreateDock(
        [
            new ExplicitLinkDefinition(paused.GetCellRef(pausedGas, 0), pausedGasTarget.CellRef,
                ExplicitLinkFlags.GasTransport, 1f),
            new ExplicitLinkDefinition(running.GetCellRef(runningGas, 0), runningGasTarget.CellRef,
                ExplicitLinkFlags.GasTransport, 1f),
            new ExplicitLinkDefinition(paused.GetCellRef(pausedHeat, 0), pausedHeatTarget.CellRef,
                ExplicitLinkFlags.ThermalTransport),
            new ExplicitLinkDefinition(running.GetCellRef(runningHeat, 0), runningHeatTarget.CellRef,
                ExplicitLinkFlags.ThermalTransport)
        ]);
        world.Tick(2);
        float gasBefore = pausedGasTarget.TotalMoles;
        float heatBefore = pausedHeatTarget.Temperature;
        Assert.Multiple(() =>
        {
            Assert.That(gasBefore, Is.Positive);
            Assert.That(heatBefore, Is.GreaterThan(Temperature));
        });

        paused.SetSuspended(true);
        ulong pausedHash = paused.CaptureCheckpoint().ComputeStateHash();
        world.Tick(4);

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.EqualTo(4));
            Assert.That(paused.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(pausedHash));
            Assert.That(pausedGasTarget.TotalMoles, Is.EqualTo(gasBefore));
            Assert.That(pausedHeatTarget.Temperature, Is.EqualTo(heatBefore));
            Assert.That(runningGasTarget.TotalMoles, Is.GreaterThan(gasBefore));
            Assert.That(runningHeatTarget.Temperature, Is.GreaterThan(heatBefore));
        });

        paused.SetSuspended(false);
        world.Tick(2);

        Assert.Multiple(() =>
        {
            Assert.That(pausedGasTarget.TotalMoles, Is.GreaterThan(gasBefore));
            Assert.That(pausedHeatTarget.Temperature, Is.GreaterThan(heatBefore));
        });
    }

    [Test]
    public void StandaloneMixturesReactCondenseAndExchangeGasWithEveryGridSuspended()
    {
        var config = new TestAtmosConfig();
        var reactant = config.GasRegistry[1];
        var product = config.GasRegistry[2];
        var vapor = new GasProperties { Name = "Water Vapor", MolarMass = 0.018015f, LiquidId = 0 };
        int vaporId = config.GasRegistry.Count;
        config.GasRegistry.Add(vapor);
        config.WithPhaseChange(vaporId, 373.15f, 40_657f);
        var reaction = new StandardGasReaction(new Dictionary<GasProperties, float> { [reactant] = 1f },
            new Dictionary<GasProperties, float> { [product] = 1f }, 0f, 2f, 0f,
            new Dictionary<GasProperties, float> { [reactant] = 1f });
        config.SolverConfigurations.Add(new GasReactionConfig(standardReactions: [reaction]));

        using var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = AddChunk(simulation, default, 0f);
        simulation.AddGasToVoxel(chunk, 0, 1, 20f, Temperature);
        simulation.AddGasToVoxel(chunk, 0, vaporId, 30f, 330f);
        simulation.SetSuspended(true);
        ulong gridHash = simulation.CaptureCheckpoint().ComputeStateHash();
        using var reacting = world.CreateGasMixture(1f, Temperature);
        using var condensing = world.CreateGasMixture(1f, 330f);
        using var donor = world.CreateGasMixture(1f, Temperature);
        using var receiver = world.CreateGasMixture(1f, Temperature);
        reacting.AddGas(1, 20f, Temperature);
        condensing.AddGas(vaporId, 30f, 330f);
        donor.AddGas(0, 40f, Temperature);
        world.CreatePortal(donor.CellRef, receiver.CellRef, ExplicitLinkFlags.GasTransport, 1f);

        world.Tick(4);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(gridHash));
            Assert.That(reacting.GetMoles(2), Is.Positive);
            Assert.That(condensing.GetMoles(vaporId), Is.LessThan(30f));
            Assert.That(receiver.TotalMoles, Is.Positive);
        });
    }

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void VacuumCleanupExaminesAnUncoveredSleepStampAfterResume(AtmosTransportModel model)
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Get(model), TickRate);
        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = AddChunk(simulation, default, 1e-4f);
        simulation.SleepChunk(chunk);
        simulation.SetSuspended(true);
        ulong gridHash = simulation.CaptureCheckpoint().ComputeStateHash();

        world.Tick(4);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(gridHash));
            Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.False);
            Assert.That(simulation.GetChunkSnapshot(chunk).TotalPressure[0], Is.Positive);
            Assert.That(simulation.TryGetChunkField(chunk, VacuumCleanupCoverage.Fields.SleepStamp, out _), Is.False);
        });

        simulation.SetSuspended(false);
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.False);
            Assert.That(simulation.GetChunkSnapshot(chunk).TotalPressure[0], Is.Zero);
            Assert.That(simulation.TryGetChunkField(chunk, VacuumCleanupCoverage.Fields.SleepStamp, out var stamps),
                Is.True);
            Assert.That(stamps[0], Is.Positive);
        });
    }

    private static (AtmosWorldStateHash Paused, AtmosWorldStateHash Resumed) RunCartesianFlow(
        AtmosTransportModel model, int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Get(model), TickRate);
        var paused = world.CreateSimulation(1, 1, 1);
        var running = world.CreateSimulation(1, 1, 1);
        foreach (var simulation in world.Simulations)
        {
            for (int row = 0; row < 4; row++)
            {
                var origin = new Int3(0, 0, row * 3);
                AddChunk(simulation, origin, 20f);
                AddChunk(simulation, origin + Int3.PosX, 5f);
            }
        }

        var receiver = new AtmosChunkHandle(Int3.PosX);
        world.Tick();
        var pausedGas = paused.GetVoxelGasMixture(receiver, 0);
        var runningGas = running.GetVoxelGasMixture(receiver, 0);
        float molesBefore = pausedGas.TotalMoles;
        Assert.That(molesBefore, Is.GreaterThan(5f));

        paused.SetSuspended(true);
        ulong pausedGrid = paused.CaptureCheckpoint().ComputeStateHash();
        world.Tick(1_000);
        var pausedWorld = world.ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.That(paused.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(pausedGrid));
            Assert.That(runningGas.TotalMoles, Is.Not.EqualTo(molesBefore));
        });

        paused.SetSuspended(false);
        world.Tick();
        Assert.That(pausedGas.TotalMoles, Is.Not.EqualTo(molesBefore));

        return (pausedWorld, world.ComputeStateHash());
    }

    private static AtmosChunkHandle AddChunk(
        AtmosSimulation simulation, Int3 position, float moles, float temperature = Temperature)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(VoxelClassification.RoomUnassigned));
        simulation.SetVoxelTemperature(chunk, 0, temperature);
        if (moles > 0f)
            simulation.AddGasToVoxel(chunk, 0, 0, moles, temperature);

        return chunk;
    }
}