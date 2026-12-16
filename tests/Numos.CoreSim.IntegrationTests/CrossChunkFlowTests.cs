using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.IntegrationTests;

// Every scenario here pins the legacy advection + boundary-flow pair's per-tick numbers and wake rules.
[TestFixture]
public sealed class CrossChunkFlowTests
{
    private const int ChunkSize = 3;

    [Test]
    public void AddingAdjacentChunk_WakesSleepingSourceAndAllowsBoundaryFlow()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(
            source,
            0,
            0,
            0,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.SleepChunk(source);

        var target = SimSetup.CreateOpenChunk(simulation, Int3.PosX);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(source).IsAwake, Is.True);
            Assert.That(simulation.GetChunkSnapshot(target).IsAwake, Is.False);
        });

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(targetSnapshot.IsAwake, Is.True);
        });
    }

    [Test]
    public void AddingAdjacentChunk_WakesSleepingSourceAndAllowsBoundaryFlowAcrossZBoundary()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(
            source,
            0,
            0,
            0,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.SleepChunk(source);

        var target = SimSetup.CreateOpenChunk(simulation, Int3.PosZ);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(source).IsAwake, Is.True);
            Assert.That(simulation.GetChunkSnapshot(target).IsAwake, Is.False);
        });

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(targetSnapshot.IsAwake, Is.True);
        });
    }

    [TestCase(1, 0, 0, 2, 1, 1, 0, 1, 1)]
    [TestCase(-1, 0, 0, 0, 1, 1, 2, 1, 1)]
    [TestCase(0, 1, 0, 1, 2, 1, 1, 0, 1)]
    [TestCase(0, -1, 0, 1, 0, 1, 1, 2, 1)]
    [TestCase(0, 0, 1, 1, 1, 2, 1, 1, 0)]
    [TestCase(0, 0, -1, 1, 1, 0, 1, 1, 2)]
    public void BoundaryFlow_WakesTargetAndMapsEveryFaceToTheOppositeNeighborFace(
        int dx, int dy, int dz,
        int sourceX, int sourceY, int sourceZ,
        int targetX, int targetY, int targetZ)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, ChunkSize, ChunkSize, ChunkSize);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            sourceX,
            sourceY,
            sourceZ,
            SimSetup.RoomId);

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(dx, dy, dz),
            targetX,
            targetY,
            targetZ,
            SimSetup.RoomId + 1);

        simulation.AddGasToVoxel(
            source,
            sourceX,
            sourceY,
            sourceZ,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int sourceIndex = SimTestHelpers.Index(sourceX, sourceY, sourceZ, ChunkSize, ChunkSize);
        int targetIndex = SimTestHelpers.Index(targetX, targetY, targetZ, ChunkSize, ChunkSize);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, sourceIndex),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, targetIndex),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(2f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void BoundaryFlow_TransfersEveryGasInSourceProportions()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, ChunkSize, ChunkSize, ChunkSize);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            2,
            1,
            1,
            SimSetup.RoomId);

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(1, 0, 0),
            0,
            1,
            1,
            SimSetup.RoomId + 1);

        simulation.AddGasToVoxel(source, 2, 1, 1, SimConfigs.FirstGasName, 3f, 100f);
        simulation.AddGasToVoxel(source, 2, 1, 1, SimConfigs.SecondGasName, 1f, 100f);
        simulation.SetVoxelTemperature(target, 0, 1, 1, 100f);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int sourceIndex = SimTestHelpers.Index(2, 1, 1, ChunkSize, ChunkSize);
        int targetIndex = SimTestHelpers.Index(0, 1, 1, ChunkSize, ChunkSize);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, targetIndex),
                Is.EqualTo(0.75f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.SecondGasId, targetIndex),
                Is.EqualTo(0.25f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, sourceIndex),
                Is.EqualTo(2.25f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.SecondGasId, sourceIndex),
                Is.EqualTo(0.75f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(4f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void BoundaryDiffusion_WakesTargetWhenBulkFlowIsDisabled()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.GasRegistry.SetTransport(SimConfigs.FirstGasId, 0.1f);
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateIsolatedVoxel(simulation, default, 0, 0, 0, SimSetup.RoomId);
        var target = SimSetup.CreateIsolatedVoxel(simulation, Int3.PosX, 0, 0, 0, SimSetup.RoomId + 1);
        simulation.AddGasToVoxel(
            source,
            0,
            0,
            0,
            SimConfigs.FirstGasName,
            1f,
            SimConfigs.DefaultTemperature);

        simulation.SleepChunk(target);
        Assert.That(simulation.GetChunkSnapshot(target).IsAwake, Is.False);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.995795906f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.00420410046f).Within(SimTestHelpers.Tolerance));

            Assert.That(targetSnapshot.IsAwake, Is.True);
            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(1f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void BoundaryFlow_TransferKeepsSourceAwakeForSubsequentTicks()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { SleepDelay = 0f, SleepEpsilon = 1f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateIsolatedVoxel(simulation, default, 0, 0, 0, SimSetup.RoomId);
        var target = SimSetup.CreateIsolatedVoxel(simulation, Int3.PosX, 0, 0, 0, SimSetup.RoomId + 1);
        simulation.AddGasToVoxel(
            source,
            0,
            0,
            0,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();
        var afterFirstTick = simulation.GetChunkSnapshot(target);
        simulation.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(source).IsAwake, Is.True);
            Assert.That(
                SimMetrics.Moles(afterFirstTick, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(
                    simulation.GetChunkSnapshot(target),
                    SimConfigs.FirstGasId,
                    0),
                Is.GreaterThan(0.25f));
        });
    }

    [Test]
    public void BoundaryFlow_WithUnequalMolarHeatCapacities_ConservesThermalEnergy()
    {
        var config = SimConfigs.CreateDeterministicConfig();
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
        simulation.SetVoxelTemperature(source, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(target, 0, 0, 0, 200f);
        float initialEnergy = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(source),
            simulation.GetChunkSnapshot(target));

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                sourceSnapshot.Temperature[0],
                Is.EqualTo(400f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                targetSnapshot.Temperature[0],
                Is.EqualTo(320.987671f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalThermalEnergy(config, sourceSnapshot, targetSnapshot),
                Is.EqualTo(initialEnergy).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void BoundaryFlow_ParallelInjectionBatchesRemainDeterministic()
    {
        ulong? expectedDigest = null;

        for (int run = 0; run < 16; run++)
        {
            var config = SimConfigs.CreateDeterministicConfig();
            using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
            var center = SimSetup.CreateOpenChunk(simulation, default);
            simulation.AddGasToVoxel(center, 0, 0, 0, SimConfigs.FirstGasName, 0.75f, 200f);
            simulation.AddGasToVoxel(center, 0, 0, 0, SimConfigs.SecondGasName, 0.25f, 200f);

            Int3[] sourcePositions = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY];
            float[] sourceTemperatures = [250f, 300f, 350f, 400f];
            var sources = new AtmosChunkHandle[sourcePositions.Length];
            for (int sourceIndex = 0; sourceIndex < sourcePositions.Length; sourceIndex++)
            {
                sources[sourceIndex] = SimSetup.CreateOpenChunk(simulation, sourcePositions[sourceIndex]);
                simulation.AddGasToVoxel(
                    sources[sourceIndex],
                    0,
                    0,
                    0,
                    SimConfigs.FirstGasName,
                    3f,
                    sourceTemperatures[sourceIndex]);

                simulation.AddGasToVoxel(
                    sources[sourceIndex],
                    0,
                    0,
                    0,
                    SimConfigs.SecondGasName,
                    1f,
                    sourceTemperatures[sourceIndex]);
            }

            simulation.World.Solvers.SetEnabled(NumosStages.Thermodynamics, false);
            simulation.World.Solvers.SetEnabled(NumosStages.GasReactions, false);

            AtmosChunkSnapshot[] initialSnapshots =
            [
                simulation.GetChunkSnapshot(center),
                .. sources.Select(simulation.GetChunkSnapshot)
            ];

            float initialEnergy = SimMetrics.TotalThermalEnergy(config, initialSnapshots);
            simulation.Tick();

            AtmosChunkSnapshot[] finalSnapshots =
            [
                simulation.GetChunkSnapshot(center),
                .. sources.Select(simulation.GetChunkSnapshot)
            ];

            ulong digest = simulation.CaptureCheckpoint().ComputeStateHash();
            expectedDigest ??= digest;

            Assert.Multiple(() =>
            {
                Assert.That(digest, Is.EqualTo(expectedDigest.Value), $"Run {run}");
                Assert.That(
                    SimMetrics.TotalMoles(finalSnapshots),
                    Is.EqualTo(17f).Within(SimTestHelpers.Tolerance));

                Assert.That(
                    SimMetrics.TotalThermalEnergy(config, finalSnapshots),
                    Is.EqualTo(initialEnergy).Within(SimTestHelpers.EnergyTolerance));

                Assert.That(
                    SimMetrics.TotalMoles(finalSnapshots[0]),
                    Is.GreaterThan(SimMetrics.TotalMoles(initialSnapshots[0])));

                Assert.That(finalSnapshots.All(static snapshot => snapshot.IsAwake), Is.True);
            });
        }
    }

    [Test]
    public void BoundaryWithoutRegisteredNeighbor_DoesNotLoseGas()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, ChunkSize, ChunkSize, ChunkSize);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            2,
            1,
            1,
            SimSetup.RoomId);

        simulation.AddGasToVoxel(
            source,
            2,
            1,
            1,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(source);
        int sourceIndex = SimTestHelpers.Index(2, 1, 1, ChunkSize, ChunkSize);
        Assert.That(
            SimMetrics.Moles(snapshot, SimConfigs.FirstGasId, sourceIndex),
            Is.EqualTo(2f));
    }

    [Test]
    public void SolidVoxelInNeighborChunk_BlocksBoundaryFlowWithoutLosingGas()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, ChunkSize, ChunkSize, ChunkSize);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            2,
            1,
            1,
            SimSetup.RoomId);

        var target = simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.SetChunkClassification(target, VoxelClassification.RoomSolid);
        simulation.AddGasToVoxel(
            source,
            2,
            1,
            1,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int sourceIndex = SimTestHelpers.Index(2, 1, 1, ChunkSize, ChunkSize);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, sourceIndex),
                Is.EqualTo(2f));

            Assert.That(SimMetrics.TotalMoles(targetSnapshot), Is.Zero);
        });
    }

    [Test]
    public void VoidVoxelInNeighborChunk_DestroysBoundaryFlow()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, ChunkSize, ChunkSize, ChunkSize);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            2,
            1,
            1,
            SimSetup.RoomId);

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(1, 0, 0),
            0,
            1,
            1,
            VoxelClassification.RoomVoid);

        simulation.AddGasToVoxel(
            source,
            2,
            1,
            1,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int sourceIndex = SimTestHelpers.Index(2, 1, 1, ChunkSize, ChunkSize);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, sourceIndex),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(SimMetrics.TotalMoles(targetSnapshot), Is.Zero);
            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DepthOneChunks_FlowAcrossZBoundary()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        var target = SimSetup.CreateOpenChunk(simulation, Int3.PosZ);
        simulation.AddGasToVoxel(
            source,
            0,
            0,
            0,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(2f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DepthOneChunks_FlowAcrossZBoundaryFromAnInteriorVoxel()
    {
        const int size = 3;
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, 1);
        var source = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 0),
            1,
            1,
            0,
            SimSetup.RoomId);

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 1),
            1,
            1,
            0,
            SimSetup.RoomId + 1);

        simulation.AddGasToVoxel(
            source,
            1,
            1,
            0,
            SimConfigs.FirstGasName,
            2f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int index = SimTestHelpers.Index(1, 1, 0, size, size);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, index),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, index),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(sourceSnapshot, targetSnapshot),
                Is.EqualTo(2f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DepthOneChunks_MiddleChunkFlowsToBothZNeighborsAtOnce()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var below = SimSetup.CreateOpenChunk(simulation, Int3.NegZ);
        var middle = SimSetup.CreateOpenChunk(simulation, default);
        var above = SimSetup.CreateOpenChunk(simulation, Int3.PosZ);
        simulation.AddGasToVoxel(
            middle,
            0,
            0,
            0,
            SimConfigs.FirstGasName,
            3f,
            SimConfigs.DefaultTemperature);

        simulation.Tick();

        var belowSnapshot = simulation.GetChunkSnapshot(below);
        var middleSnapshot = simulation.GetChunkSnapshot(middle);
        var aboveSnapshot = simulation.GetChunkSnapshot(above);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(belowSnapshot, SimConfigs.FirstGasId, 0),
                Is.GreaterThan(0f));

            Assert.That(
                SimMetrics.Moles(aboveSnapshot, SimConfigs.FirstGasId, 0),
                Is.GreaterThan(0f));

            Assert.That(
                SimMetrics.Moles(belowSnapshot, SimConfigs.FirstGasId, 0),
                Is.EqualTo(SimMetrics.Moles(aboveSnapshot, SimConfigs.FirstGasId, 0))
                    .Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.TotalMoles(belowSnapshot, middleSnapshot, aboveSnapshot),
                Is.EqualTo(3f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DepthOneChunks_TransferredGasCarriesEnergyAcrossZBoundary()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        var target = SimSetup.CreateOpenChunk(simulation, Int3.PosZ);
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(target, 0, 0, 0, SimConfigs.FirstGasName, 1f, 200f);
        simulation.SetVoxelTemperature(source, 0, 0, 0, 400f);
        simulation.SetVoxelTemperature(target, 0, 0, 0, 200f);
        float initialEnergy = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(source),
            simulation.GetChunkSnapshot(target));

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            // The source voxel's own temperature is unaffected by moles leaving it; only the
            // receiving voxel's blended temperature moves.
            Assert.That(
                sourceSnapshot.Temperature[0],
                Is.EqualTo(400f).Within(SimTestHelpers.Tolerance));

            Assert.That(targetSnapshot.Temperature[0], Is.GreaterThan(200f));
            Assert.That(
                SimMetrics.TotalThermalEnergy(config, sourceSnapshot, targetSnapshot),
                Is.EqualTo(initialEnergy).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DepthOneChunks_ConductThermalEnergyAcrossZBoundaryWithoutGasFlow()
    {
        const int size = 3;
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, 1);
        var source = SimSetup.CreateIsolatedVoxel(simulation, new Int3(0, 0, 0), 1, 1, 0, SimSetup.RoomId);
        var target = SimSetup.CreateIsolatedVoxel(simulation, new Int3(0, 0, 1), 1, 1, 0, SimSetup.RoomId + 1);
        simulation.AddGasToVoxel(source, 1, 1, 0, SimConfigs.FirstGasName, 1f, 400f);
        simulation.AddGasToVoxel(target, 1, 1, 0, SimConfigs.FirstGasName, 1f, 200f);
        simulation.SetVoxelTemperature(source, 1, 1, 0, 400f);
        simulation.SetVoxelTemperature(target, 1, 1, 0, 200f);
        float initialEnergy = SimMetrics.TotalThermalEnergy(
            config,
            simulation.GetChunkSnapshot(source),
            simulation.GetChunkSnapshot(target));

        // Thermodynamics (conduction) runs one time in 2 ticks at 20 Hz, so the test must tick two times.
        simulation.Tick();
        simulation.Tick();

        int index = SimTestHelpers.Index(1, 1, 0, size, size);
        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, index),
                Is.EqualTo(1f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, index),
                Is.EqualTo(1f).Within(SimTestHelpers.Tolerance));

            Assert.That(sourceSnapshot.Temperature[index], Is.LessThan(400f));
            Assert.That(targetSnapshot.Temperature[index], Is.GreaterThan(200f));
            Assert.That(
                SimMetrics.TotalThermalEnergy(config, sourceSnapshot, targetSnapshot),
                Is.EqualTo(initialEnergy).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DenseBoundary_DoesNotDropTheHighestIndexedFaceEvent()
    {
        const int size = 4;
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, size);
        var source = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        SimSetup.SetAllTemperatures(simulation, source, size, size, size);

        for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            if (x == 0 || x == size - 1 || y == 0 || y == size - 1 || z == 0 || z == size - 1)
            {
                simulation.AddGasToVoxel(
                    source,
                    x,
                    y,
                    z,
                    SimConfigs.FirstGasName,
                    2f,
                    SimConfigs.DefaultTemperature);
            }
        }

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            new Int3(0, 0, 1),
            size - 1,
            size - 1,
            0,
            SimSetup.RoomId + 1);

        simulation.Tick();

        var sourceSnapshot = simulation.GetChunkSnapshot(source);
        var targetSnapshot = simulation.GetChunkSnapshot(target);
        int sourceIndex = SimTestHelpers.Index(size - 1, size - 1, size - 1, size, size);
        int targetIndex = SimTestHelpers.Index(size - 1, size - 1, 0, size, size);
        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(sourceSnapshot, SimConfigs.FirstGasId, sourceIndex),
                Is.EqualTo(1.5f).Within(SimTestHelpers.Tolerance));

            Assert.That(
                SimMetrics.Moles(targetSnapshot, SimConfigs.FirstGasId, targetIndex),
                Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));
        });
    }

    [Test]
    public void DenseDepthOneBoundary_FitsExactBoundaryBufferCapacity()
    {
        const int size = 4;
        var config = SimConfigs.CreateDeterministicConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, size, size, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        SimSetup.SetAllTemperatures(simulation, source, size, size, 1);

        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            if (x == 0 || x == size - 1 || y == 0 || y == size - 1)
            {
                simulation.AddGasToVoxel(
                    source,
                    x,
                    y,
                    0,
                    SimConfigs.FirstGasName,
                    2f,
                    SimConfigs.DefaultTemperature);
            }
        }

        var target = SimSetup.CreateIsolatedVoxel(
            simulation,
            Int3.PosY,
            size - 1,
            0,
            0,
            SimSetup.RoomId + 1);

        simulation.Tick();

        int targetIndex = SimTestHelpers.Index(size - 1, 0, 0, size, size);
        Assert.That(
            SimMetrics.Moles(
                simulation.GetChunkSnapshot(target),
                SimConfigs.FirstGasId,
                targetIndex),
            Is.EqualTo(0.5f).Within(SimTestHelpers.Tolerance));
    }

    [Test]
    public void VacuumCleanup_UsesPressurizedNeighborAcrossChunkBoundary()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f, VacuumThreshold = 100f });
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var pressurized = SimSetup.CreateOpenChunk(simulation, default);
        var lowPressure = SimSetup.CreateOpenChunk(simulation, Int3.PosX);
        simulation.SetVoxelTemperature(pressurized, 0, 0, 0, 300f);
        simulation.SetVoxelTemperature(lowPressure, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(pressurized, 0, 0, 0, SimConfigs.FirstGasName, 0.5f, 300f);
        simulation.AddGasToVoxel(lowPressure, 0, 0, 0, SimConfigs.FirstGasName, 0.1f, 300f);

        simulation.Tick();

        Assert.That(
            SimMetrics.Moles(
                simulation.GetChunkSnapshot(lowPressure),
                SimConfigs.FirstGasId,
                0),
            Is.EqualTo(0.1f).Within(SimTestHelpers.Tolerance));
    }

    /// <summary>
    ///     The source holds Second then First. The neighbor holds First then Second, so the channel index of First in the
    ///     source is Second's index in the neighbor. Trace amounts of First sit on both sides and must stay put. That happens
    ///     only if suppression reads First in the neighbor, not Second.
    /// </summary>
    [Test]
    public void BoundaryDiffusion_SuppressesTraceGasByIdWhenChannelOrdersDiffer()
    {
        // Powers of two keep these exact. Both are below MinimumTrackedMoles, and so is either side plus
        // anything the other could diffuse into it.
        const float sourceTrace = 1f / 16384f;
        const float neighborTrace = 1f / 65536f;
        var config = CreateTraceDiffusionConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        var neighbor = SimSetup.CreateOpenChunk(simulation, Int3.PosX);
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.SecondGasName, 1f, SimConfigs.DefaultTemperature);
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.FirstGasName, sourceTrace, SimConfigs.DefaultTemperature);
        simulation.AddGasToVoxel(neighbor, 0, 0, 0, SimConfigs.FirstGasName, neighborTrace, SimConfigs.DefaultTemperature);
        simulation.AddGasToVoxel(neighbor, 0, 0, 0, SimConfigs.SecondGasName, 1f, SimConfigs.DefaultTemperature);

        simulation.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(simulation.GetChunkSnapshot(source), SimConfigs.FirstGasId, 0),
                Is.EqualTo(sourceTrace));

            Assert.That(
                SimMetrics.Moles(simulation.GetChunkSnapshot(neighbor), SimConfigs.FirstGasId, 0),
                Is.EqualTo(neighborTrace));
        });
    }

    /// <summary>
    ///     A neighbor that has never held First has no channel for it, and must count as zero moles of it.
    /// </summary>
    [Test]
    public void BoundaryDiffusion_TreatsMissingNeighborChannelAsZeroMoles()
    {
        const float sourceTrace = 1f / 16384f;
        var config = CreateTraceDiffusionConfig();
        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        var neighbor = SimSetup.CreateOpenChunk(simulation, Int3.PosX);
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.SecondGasName, 1f, SimConfigs.DefaultTemperature);
        simulation.AddGasToVoxel(source, 0, 0, 0, SimConfigs.FirstGasName, sourceTrace, SimConfigs.DefaultTemperature);
        simulation.AddGasToVoxel(neighbor, 0, 0, 0, SimConfigs.SecondGasName, 1f, SimConfigs.DefaultTemperature);

        simulation.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(
                SimMetrics.Moles(simulation.GetChunkSnapshot(source), SimConfigs.FirstGasId, 0),
                Is.EqualTo(sourceTrace));

            Assert.That(
                SimMetrics.Moles(simulation.GetChunkSnapshot(neighbor), SimConfigs.FirstGasId, 0),
                Is.Zero);
        });
    }

    /// <summary>
    ///     The corner voxel of a full 4³ chunk has three outward faces into empty air chunks. At a bulk-flow
    ///     coefficient of 0.5, each face asks for about 0.64 of the corner's gas. The faces must not each debit their
    ///     share from the same snapshot. Or else the corner goes negative, and the vacuum path creates gas when it
    ///     empties the voxel (bug B2). The second case diffuses only gas A, so a corner with negative A and positive B
    ///     would lose B when it is emptied (bug B3).
    /// </summary>
    [TestCase(0.02f, 0.02f, 0.5f)]
    [TestCase(50f, 0f, 0.98f)]
    public void BoundaryFlow_CornerWithThreeOutwardFaces_NeverOverdraws(
        float diffusionA, float diffusionB, float fractionA)
    {
        var config = new AtmosConfig
        {
            GasRegistry = [CreateGas("A", 20.8f), CreateGas("B", 29.1f)],
            SolverConfigurations = { new GasTransportConfig { SleepDelay = 1e6f, BulkFlowCoefficient = 0.5f } }
        }.WithTransport(0, diffusionA).WithTransport(1, diffusionB);

        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 4, 4, 4);
        simulation.World.Solvers.SetEnabled(NumosStages.GasReactions, false);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        AtmosChunkHandle[] neighbors =
        [
            SimSetup.CreateOpenChunk(simulation, Int3.PosX),
            SimSetup.CreateOpenChunk(simulation, Int3.PosY),
            SimSetup.CreateOpenChunk(simulation, Int3.PosZ)
        ];

        // Each 1 m³ voxel holds one atmosphere at 293 K.
        const float voxelMoles = 41.59f;
        for (ushort voxel = 0; voxel < 64; voxel++)
        {
            simulation.AddGasToVoxel(source, voxel, 0, fractionA * voxelMoles, 293f);
            simulation.AddGasToVoxel(source, voxel, 1, (1f - fractionA) * voxelMoles, 293f);
        }

        AtmosChunkHandle[] chunks = [source, .. neighbors];
        double[] before = SumPerGas(simulation, chunks);
        for (int tick = 0; tick < 4; tick++)
        {
            simulation.Tick();
            float lowest = chunks
                .SelectMany(chunk => simulation.GetChunkSnapshot(chunk).Gases)
                .SelectMany(gas => gas.Moles)
                .Min();

            Assert.That(lowest, Is.GreaterThanOrEqualTo(0f), $"tick {tick + 1}");
        }

        double[] after = SumPerGas(simulation, chunks);
        Assert.Multiple(() =>
        {
            // Float rounding over the run stays near 1e-4 mol of the 2662 mol in the source chunk. The overdraw created
            // about 10 mol.
            Assert.That(after[0], Is.EqualTo(before[0]).Within(1e-2));
            Assert.That(after[1], Is.EqualTo(before[1]).Within(1e-2));
        });
    }

    /// <summary>
    ///     The corner of a uniform 293 K chunk has three outward faces into void, and the overdraw guard drains it to
    ///     about 1e-6 mol. Gas that leaves at the voxel's own temperature must leave that temperature unchanged. The
    ///     corner must not compute <c>(C·T − Σ debits) / C_new</c>, because that difference is cancellation error over
    ///     a near-zero heat capacity and gave about 517 K.
    /// </summary>
    [Test]
    public void BoundaryFlow_CornerDrainedIntoVoid_KeepsItsTemperature()
    {
        var config = new AtmosConfig
        {
            GasRegistry = [CreateGas("A", 20.8f), CreateGas("B", 29.1f)],
            SolverConfigurations = { new GasTransportConfig { SleepDelay = 1e6f, BulkFlowCoefficient = 0.5f } }
        }.WithTransport(0, 50f).WithTransport(1, 50f);

        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 4, 4, 4);
        simulation.World.Solvers.SetEnabled(NumosStages.GasReactions, false);
        var source = SimSetup.CreateOpenChunk(simulation, default);
        var voidRoom = new VoxelClassification(VoxelClassification.RoomVoid);
        SimSetup.CreateOpenChunk(simulation, Int3.PosX, voidRoom);
        SimSetup.CreateOpenChunk(simulation, Int3.PosY, voidRoom);
        SimSetup.CreateOpenChunk(simulation, Int3.PosZ, voidRoom);

        const float voxelMoles = 41.59f;
        for (ushort voxel = 0; voxel < 64; voxel++)
        {
            simulation.AddGasToVoxel(source, voxel, 0, 0.5f * voxelMoles, 293f);
            simulation.AddGasToVoxel(source, voxel, 1, 0.5f * voxelMoles, 293f);
        }

        // Every voxel is at 293 K and nothing hotter or colder arrives. Thus every transfer has a zero temperature
        // difference, and each gas-bearing voxel must stay at exactly 293 K.
        const int corner = 3 + 4 * 3 + 16 * 3;
        float lowestGasBearingCornerMoles = float.MaxValue;
        for (int tick = 0; tick < 4; tick++)
        {
            simulation.Tick();
            var snapshot = simulation.GetChunkSnapshot(source);
            float cornerMoles = snapshot.Gases.Sum(gas => gas.Moles[corner]);
            if (cornerMoles > 0f)
                lowestGasBearingCornerMoles = MathF.Min(lowestGasBearingCornerMoles, cornerMoles);

            for (int voxel = 0; voxel < 64; voxel++)
            {
                if (snapshot.Gases.Sum(gas => gas.Moles[voxel]) > 0f)
                    Assert.That(snapshot.Temperature[voxel], Is.EqualTo(293f), $"tick {tick + 1}, voxel {voxel}");
            }
        }

        // Guard the setup: the corner must hold a trace of gas after some tick, or the test checks nothing.
        Assert.That(lowestGasBearingCornerMoles, Is.LessThan(1e-3f));
    }

    private static GasProperties CreateGas(string name, float molarHeatCapacity)
    {
        return new GasProperties
        {
            Name = name,
            MolarHeatCapacityAtConstantVolume = molarHeatCapacity,
            MolarMass = 0.029f
        };
    }

    private static double[] SumPerGas(AtmosSimulation simulation, AtmosChunkHandle[] chunks)
    {
        double[] sums = new double[2];
        foreach (var chunk in chunks)
        {
            foreach (var gas in simulation.GetChunkSnapshot(chunk).Gases)
            {
                foreach (float moles in gas.Moles)
                    sums[gas.GasId] += moles;
            }
        }

        return sums;
    }

    /// <summary>
    ///     Bulk flow off and only First diffusing, so the only thing that can move First across the boundary is
    ///     its own diffusion term.
    /// </summary>
    private static AtmosConfig CreateTraceDiffusionConfig()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.WithGasTransport(t => new GasTransportConfig(t) { BulkFlowCoefficient = 0f });
        config.GasRegistry.SetTransport(SimConfigs.FirstGasId, 0.1f);
        return config;
    }
}