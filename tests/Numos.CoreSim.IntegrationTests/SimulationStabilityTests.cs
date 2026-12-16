using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.IntegrationTests;

// Convergence and sleep timing are pinned for the legacy transport law.
[TestFixture]
public sealed class SimulationStabilityTests
{
    [TestCase(0.001f, 0.98f, false)]
    [TestCase(1000f, 0.98f, false)]
    [TestCase(0.001f, 0.96f, true)]
    [TestCase(1000f, 0.96f, true)]
    public void SleepEpsilon_UsesRelativePressureDifference(
        float pressureScale,
        float lowerPressureFraction,
        bool expectedAwake)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { SleepDelay = 0f, SleepEpsilon = 3.5f, BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        SimSetup.SetAllTemperatures(simulation, chunk, 2, 1, 1);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, pressureScale, 300f);
        simulation.AddGasToVoxel(
            chunk,
            1,
            0,
            0,
            SimConfigs.FirstGasName,
            pressureScale * lowerPressureFraction,
            300f);

        simulation.Tick();

        Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.EqualTo(expectedAwake));
    }

    [Test]
    public void StableChunk_SleepsAtConfiguredThresholdUntilExplicitlyWoken()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { SleepDelay = 0f, SleepEpsilon = 0.1f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 2, 1, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        SimSetup.SetAllTemperatures(simulation, chunk, 2, 1, 1);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, SimConfigs.FirstGasName, 1f, 300f);
        simulation.AddGasToVoxel(chunk, 1, 0, 0, SimConfigs.FirstGasName, 1f, 300f);

        simulation.Tick();
        simulation.SetVoxelTemperature(chunk, 0, 0, 0, 600f);
        simulation.SleepChunk(chunk);
        simulation.Tick();
        var whileSleeping = simulation.GetChunkSnapshot(chunk);
        simulation.WakeChunk(chunk);
        simulation.Tick();
        var afterWake = simulation.GetChunkSnapshot(chunk);

        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(whileSleeping, SimConfigs.FirstGasId, 0),
                Is.EqualTo(1f));

            Assert.That(
                SimMetrics.Moles(whileSleeping, SimConfigs.FirstGasId, 1),
                Is.EqualTo(1f));

            Assert.That(
                SimMetrics.Moles(afterWake, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.875f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(afterWake, SimConfigs.FirstGasId, 1),
                Is.EqualTo(1.125f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(afterWake),
                Is.EqualTo(2f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void LShapedRoom_ConvergesWithoutLosingMass()
    {
        AssertGeometryConverges(
            4,
            4,
            [
                (0, 0), (1, 0), (2, 0), (3, 0),
                (0, 1), (0, 2), (0, 3)
            ]);
    }

    [Test]
    public void DonutShapedRoom_ConvergesWithoutLosingMass()
    {
        AssertGeometryConverges(
            3,
            3,
            [
                (0, 0), (1, 0), (2, 0),
                (0, 1), (2, 1),
                (0, 2), (1, 2), (2, 2)
            ]);
    }

    [Test]
    public void ZigzagRoom_ConvergesWithoutLosingMass()
    {
        AssertGeometryConverges(
            4,
            4,
            [
                (0, 0), (1, 0),
                (1, 1), (2, 1),
                (2, 2), (3, 2),
                (3, 3)
            ]);
    }

    private static void AssertGeometryConverges(int width, int height, (int X, int Y)[] openVoxels)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, width, height, 1);
        var chunk = simulation.CreateAndRegisterChunk(new Int3(0, 0, 0));
        simulation.SetChunkClassification(chunk, VoxelClassification.RoomSolid);

        foreach ((int x, int y) in openVoxels)
        {
            simulation.SetVoxelClassification(
                chunk,
                x,
                y,
                0,
                new VoxelClassification(SimSetup.RoomId));

            simulation.SetVoxelTemperature(chunk, x, y, 0, SimConfigs.DefaultTemperature);
        }

        (int sourceX, int sourceY) = openVoxels[0];
        simulation.AddGasToVoxel(
            chunk,
            sourceX,
            sourceY,
            0,
            SimConfigs.FirstGasName,
            openVoxels.Length,
            SimConfigs.DefaultTemperature);

        for (int i = 0; i < 400; i++)
            simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        float[] finalMoles = openVoxels
            .Select(voxel => SimMetrics.Moles(
                snapshot,
                SimConfigs.FirstGasId,
                SimTestHelpers.Index(voxel.X, voxel.Y, 0, width, height)))
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(finalMoles, Is.All.EqualTo(1f).Within(0.002f));
            Assert.That(finalMoles, Is.All.GreaterThanOrEqualTo(0f));
            Assert.That(
                SimMetrics.TotalMoles(snapshot),
                Is.EqualTo(openVoxels.Length).Within(0.002f));
        });
    }
}