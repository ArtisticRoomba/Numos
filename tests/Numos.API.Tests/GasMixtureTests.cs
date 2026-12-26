using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class GasMixtureTests
{
    private static readonly ChunkField<float> VacuumCleared =
        ChunkField<float>.Register("tests/gas-mixture/vacuum-cleared", rollback: true, clearOnVacuum: true);

    private static readonly ChunkField<float> VacuumKept =
        ChunkField<float>.Register("tests/gas-mixture/vacuum-kept", rollback: true);

    [Test]
    public void RoundedZeroPressure_KeepsGasThroughReplayAndRestore()
    {
        using var simulation = new AtmosSimulation(CreateSimulationConfig(), 2, 1, 1);
        var world = simulation.World;
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        var chunk = simulation.CreateAndRegisterChunk(default);
        var gas = simulation.GetVoxelGasMixture(chunk, 0);
        gas.SetMoles(0, 1e-20f);
        gas.Temperature = 300f;
        bool[] vacuum = [];
        world.Solvers.Register(
            "tests/gas-mixture/observe-vacuum",
            context => vacuum = context.Chunks(simulation)[0].IsVacuum.ToArray());
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        gas.Temperature = 1e-28f;
        Assert.That(gas.Pressure, Is.Zero);
        var cold = world.CaptureCheckpoint();
        world.Tick();
        Assert.That(vacuum, Is.EqualTo(new[] { false, true }));

        simulation.SetVoxelGasVolume(chunk, 0, 0.5f, GasVolumeMode.Delete);
        var recording = world.StopRecording();
        var head = world.ComputeStateHash();
        Assert.That(gas.TotalMoles, Is.EqualTo(5e-21f));

        foreach (var checkpoint in new[] { start, cold })
        {
            vacuum = [];
            world.ReplayTo(checkpoint, recording.Operations, recording.Head);
            Assert.That(vacuum, Is.EqualTo(new[] { false, true }));
            Assert.That(simulation.GetVoxelGasMixture(chunk, 0).TotalMoles, Is.EqualTo(5e-21f));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
        }
    }

    [Test]
    public void VoxelMixtureWriteThatLeavesNoGas_ResetsVacuumFieldsAndReplaysTheSame()
    {
        using var simulation = new AtmosSimulation(CreateSimulationConfig(), 3, 1, 1);
        var world = simulation.World;
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        var chunk = simulation.CreateAndRegisterChunk(default);
        var cleared = simulation.GetVoxelGasMixture(chunk, 0);
        var empty = simulation.GetVoxelGasMixture(chunk, 1);
        var refilled = simulation.GetVoxelGasMixture(chunk, 2);
        cleared.SetMoles(0, 1f);
        refilled.SetMoles(0, 1f);
        float[] seenCleared = [];
        float[] seenKept = [];

        // Writes on the first tick and reads on the second, so replay repeats exactly what the live run did.
        world.Solvers.Register(
            "tests/gas-mixture/vacuum-fields",
            context =>
            {
                var view = context.Chunks(simulation)[0];
                Span<float> clearedValues = view.Get(VacuumCleared).AsSpan();
                Span<float> keptValues = view.Get(VacuumKept).AsSpan();
                if (world.TickCount == 0)
                {
                    clearedValues.Fill(5f);
                    keptValues.Fill(5f);
                }
                else
                {
                    seenCleared = clearedValues.ToArray();
                    seenKept = keptValues.ToArray();
                }
            });

        var start = world.CaptureCheckpoint();
        world.StartRecording();
        world.Tick();

        // Voxel 1 never held gas, so its temperature write leaves it empty too. Voxel 2 keeps gas.
        cleared.Clear();
        empty.Temperature = 280f;
        refilled.SetMoles(0, 2f);
        world.Tick();
        var recording = world.StopRecording();
        var head = world.ComputeStateHash();
        float[] liveCleared = seenCleared;
        float[] liveKept = seenKept;

        world.ReplayTo(start, recording.Operations, head.Position);

        Assert.Multiple(() =>
        {
            Assert.That(liveCleared, Is.EqualTo(new[] { 0f, 0f, 5f }));
            Assert.That(liveKept, Is.EqualTo(new[] { 5f, 5f, 5f }));
            Assert.That(seenCleared, Is.EqualTo(liveCleared));
            Assert.That(seenKept, Is.EqualTo(liveKept));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NamedMixtureOperations_ResolveRegisteredGases(bool useVoxel)
    {
        using var simulation = CreateSimulation();
        using var pooled = useVoxel ? null : simulation.World.CreateGasMixture(1f);
        IGasMixture mixture = pooled ?? simulation.GetVoxelGasMixture(simulation.CreateAndRegisterChunk(default), 0);

        mixture.SetMoles("Light", 2f);
        mixture.AdjustMoles("Light", -1f);
        mixture.AddGas("Heavy", 1f, 300f);

        Assert.Multiple(() =>
        {
            Assert.That(mixture.GetMoles("Light"), Is.EqualTo(1f));
            Assert.That(mixture.GetMoles("Heavy"), Is.EqualTo(1f));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MixtureMutations_RejectUnregisteredGasesWithoutMutation(bool useVoxel)
    {
        using var simulation = CreateSimulation();
        using var pooled = useVoxel ? null : simulation.World.CreateGasMixture(1f);
        IGasMixture mixture = pooled ?? simulation.GetVoxelGasMixture(simulation.CreateAndRegisterChunk(default), 0);

        mixture.SetMoles("Light", 2f);
        float beforeTemperature = mixture.Temperature;

        Assert.Multiple(() =>
        {
            foreach (int gasId in new[] { -1, simulation.Config.GasRegistry.Count, int.MaxValue })
            {
                Assert.That(() => mixture.SetMoles(gasId, 1f), Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => mixture.AdjustMoles(gasId, 1f), Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(() => mixture.AddGas(gasId, 1f, 600f), Throws.TypeOf<ArgumentOutOfRangeException>());
            }

            Assert.That(() => mixture.SetMoles("Unknown", 1f), Throws.TypeOf<KeyNotFoundException>());
            Assert.That(() => mixture.AdjustMoles("Unknown", 1f), Throws.TypeOf<KeyNotFoundException>());
            Assert.That(() => mixture.AddGas("Unknown", 1f, 600f), Throws.TypeOf<KeyNotFoundException>());
            Assert.That(mixture.TotalMoles, Is.EqualTo(2f));
            Assert.That(mixture.ActiveGasCount, Is.EqualTo(1));
            Assert.That(mixture.Temperature, Is.EqualTo(beforeTemperature));
        });
    }

    [Test]
    public void CreateGasMixture_ValidatesVolumeAndTemperature()
    {
        using var simulation = CreateSimulation();

        Assert.Multiple(() =>
        {
            Assert.That(() => simulation.World.CreateGasMixture(0f), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(
                () => simulation.World.CreateGasMixture(float.PositiveInfinity),
                Throws.TypeOf<ArgumentOutOfRangeException>());

            Assert.That(
                () => simulation.World.CreateGasMixture(1f, -1f),
                Throws.TypeOf<ArgumentOutOfRangeException>());

            Assert.That(
                () => simulation.World.CreateGasMixture(1f, float.NaN),
                Throws.TypeOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void OwnedMixture_SupportsSparseRegisteredGasIdsAndDeterministicSnapshots()
    {
        using var simulation = CreateSimulation();
        using var mixture = simulation.World.CreateGasMixture(2f, 300f);

        mixture.SetMoles(20, 1.5f);
        mixture.SetMoles(3, 2f);
        mixture.AdjustMoles(20, -0.5f);

        var snapshot = mixture.GetSnapshot();
        float expectedPressure = 3f * AtmosPhysicalConstants.MolarGasConstant * 300f / 2f;

        Assert.Multiple(() =>
        {
            Assert.That(mixture.World, Is.SameAs(simulation.World));
            Assert.That(mixture.ActiveGasCount, Is.EqualTo(2));
            Assert.That(mixture.TotalMoles, Is.EqualTo(3f));
            Assert.That(mixture.GetMoles(999), Is.Zero);
            Assert.That(mixture.Pressure, Is.EqualTo(expectedPressure).Within(0.001f));
            Assert.That(snapshot.Gases.Select(static gas => gas.GasId), Is.EqualTo(new[] { 3, 20 }));
            Assert.That(snapshot.GetMoles(3), Is.EqualTo(2f));
            Assert.That(snapshot.GetMoles(20), Is.EqualTo(1f));
        });

        snapshot.Gases[0] = new GasMixtureGas(3, 100f);
        Assert.That(mixture.GetMoles(3), Is.EqualTo(2f));
    }

    [Test]
    public void OwnedMixture_VolumeChangesPressureWithoutChangingContents()
    {
        using var simulation = CreateSimulation();
        using var mixture = simulation.World.CreateGasMixture(1f, 300f);
        mixture.SetMoles(0, 2f);
        float initialPressure = mixture.Pressure;

        mixture.Volume = 4f;

        Assert.Multiple(() =>
        {
            Assert.That(mixture.Volume, Is.EqualTo(4f));
            Assert.That(mixture.Pressure, Is.EqualTo(initialPressure / 4f).Within(0.001f));
            Assert.That(mixture.TotalMoles, Is.EqualTo(2f));
            Assert.That(() => mixture.Volume = float.NaN, Throws.TypeOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void EmptyDestination_TakesTheIncomingTemperature([Values] bool transfer, [Values] bool voxel)
    {
        using var simulation = CreateSimulation();
        var world = simulation.World;
        using var source = world.CreateGasMixture(1f, 1e-28f);
        source.SetMoles(0, 1f);
        using var tank = world.CreateGasMixture(1f, 300f);
        var chunk = simulation.CreateAndRegisterChunk(default);
        IGasMixture target = voxel ? simulation.GetVoxelGasMixture(chunk, 0) : tank;
        target.Temperature = 300f;
        float pressure = source.Pressure;
        var start = world.CaptureCheckpoint();
        world.StartRecording();

        if (transfer)
            source.TransferRatioTo(target, 1f);
        else
            target.AddGas(0, 1f, source.Temperature);

        var recording = world.StopRecording();
        var end = world.ComputeStateHash();
        Assert.That(target.Temperature, Is.EqualTo(1e-28f));
        Assert.That(target.Pressure, Is.EqualTo(pressure));
        world.ReplayTo(start, recording.Operations, end.Position);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(end));
    }

    [Test]
    public void AddGas_RejectsAnOverflowingMixedTemperatureBeforeWriting([Values] bool voxel)
    {
        using var simulation = CreateSimulation(10f);
        var world = simulation.World;
        using var tank = world.CreateGasMixture(10f, 300f);
        var chunk = simulation.CreateAndRegisterChunk(default);
        IGasMixture target = voxel ? simulation.GetVoxelGasMixture(chunk, 0) : tank;
        target.Temperature = 300f;
        target.SetMoles(1, 1f);
        var before = world.ComputeStateHash();
        world.StartRecording();

        Assert.Throws<InvalidOperationException>(() => target.AddGas(1, 1e35f, 600f));

        Assert.That(world.StopRecording().Operations, Is.Empty);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void AddGas_MixesTemperatureByConstantVolumeHeatCapacity()
    {
        using var simulation = CreateSimulation();
        using var mixture = simulation.World.CreateGasMixture(1f, 300f);
        mixture.SetMoles(0, 1f);

        mixture.AddGas(1, 1f, 600f);

        Assert.Multiple(() =>
        {
            Assert.That(mixture.TotalMoles, Is.EqualTo(2f));
            Assert.That(mixture.GetMoles(0), Is.EqualTo(1f));
            Assert.That(mixture.GetMoles(1), Is.EqualTo(1f));
            Assert.That(mixture.Temperature, Is.EqualTo(500f).Within(0.0001f));
        });
    }

    [Test]
    public void EnergyOperationsUseWorldsCurrentGasRegistry()
    {
        using var simulation = CreateSimulation();
        using var mixture = simulation.World.CreateGasMixture(1f, 300f);
        mixture.SetMoles(0, 1f);
        simulation.SetAtmosConfig(
            new AtmosConfig
            {
                GasRegistry =
                [
                    new GasProperties { Name = "Updated", MolarHeatCapacityAtConstantVolume = 20f },
                    new GasProperties { Name = "Incoming", MolarHeatCapacityAtConstantVolume = 10f }
                ]
            });

        mixture.AddGas(1, 1f, 600f);

        Assert.That(mixture.Temperature, Is.EqualTo(400f).Within(0.0001f));
    }

    [Test]
    public void RemoveRatio_PreservesCompositionTemperatureAndWorld()
    {
        using var simulation = CreateSimulation();
        using var source = simulation.World.CreateGasMixture(3f, 350f);
        source.SetMoles(0, 2f);
        source.SetMoles(7, 6f);

        using var removed = source.RemoveRatio(0.25f);

        Assert.Multiple(() =>
        {
            Assert.That(source.GetMoles(0), Is.EqualTo(1.5f));
            Assert.That(source.GetMoles(7), Is.EqualTo(4.5f));
            Assert.That(removed.GetMoles(0), Is.EqualTo(0.5f));
            Assert.That(removed.GetMoles(7), Is.EqualTo(1.5f));
            Assert.That(removed.Volume, Is.EqualTo(3f));
            Assert.That(removed.Temperature, Is.EqualTo(350f));
            Assert.That(removed.World, Is.SameAs(simulation.World));
            Assert.That(source.TotalMoles + removed.TotalMoles, Is.EqualTo(8f));
        });
    }

    [Test]
    public void CloneAndClear_DoNotShareBackingState()
    {
        using var simulation = CreateSimulation();
        using var source = simulation.World.CreateGasMixture(2f, 320f);
        source.SetMoles(4, 3f);

        using var clone = source.Clone();
        source.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(source.TotalMoles, Is.Zero);
            Assert.That(source.Temperature, Is.EqualTo(320f));
            Assert.That(clone.GetMoles(4), Is.EqualTo(3f));
            Assert.That(clone.Volume, Is.EqualTo(2f));
        });
    }

    [Test]
    public void TransferTo_ConservesMolesAndSensibleEnergy()
    {
        using var simulation = CreateSimulation();
        using var source = simulation.World.CreateGasMixture(1f, 600f);
        source.SetMoles(1, 2f);
        using var destination = simulation.World.CreateGasMixture(1f, 300f);
        destination.SetMoles(0, 1f);

        float transferred = source.TransferTo(destination, 1f);

        Assert.Multiple(() =>
        {
            Assert.That(transferred, Is.EqualTo(1f));
            Assert.That(source.GetMoles(1), Is.EqualTo(1f));
            Assert.That(source.Temperature, Is.EqualTo(600f));
            Assert.That(destination.GetMoles(0), Is.EqualTo(1f));
            Assert.That(destination.GetMoles(1), Is.EqualTo(1f));
            Assert.That(destination.Temperature, Is.EqualTo(500f).Within(0.0001f));
            Assert.That(source.TotalMoles + destination.TotalMoles, Is.EqualTo(3f));
        });
    }

    [Test]
    public void TransferTo_DifferentWorldIsRejectedWithoutMutation()
    {
        using var firstSimulation = CreateSimulation();
        using var secondSimulation = CreateSimulation();
        using var source = firstSimulation.World.CreateGasMixture(1f, 300f);
        source.SetMoles(0, 2f);
        using var destination = secondSimulation.World.CreateGasMixture(1f, 300f);

        Assert.That(() => source.TransferTo(destination, 1f), Throws.ArgumentException);
        Assert.Multiple(() =>
        {
            Assert.That(source.TotalMoles, Is.EqualTo(2f));
            Assert.That(destination.TotalMoles, Is.Zero);
        });
    }

    [Test]
    public void VoxelMixture_MutatesLiveSoaStateWithoutExposingStorage()
    {
        using var simulation = CreateSimulation(2f);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var before = simulation.GetChunkSnapshot(chunk).Version;
        var mixture = simulation.GetVoxelGasMixture(chunk, 0);

        mixture.AddGas(0, 2f, 300f);
        mixture.SetMoles(7, 1f);
        mixture.AdjustMoles(0, -0.5f);

        var voxel = simulation.GetVoxelSnapshot(chunk, 0);
        float expectedPressure = 2.5f * AtmosPhysicalConstants.MolarGasConstant * 300f / 2f;

        Assert.Multiple(() =>
        {
            Assert.That(mixture.Volume, Is.EqualTo(2f));
            Assert.That(mixture.TotalMoles, Is.EqualTo(2.5f));
            Assert.That(mixture.ActiveGasCount, Is.EqualTo(2));
            Assert.That(mixture.Pressure, Is.EqualTo(expectedPressure).Within(0.001f));
            Assert.That(voxel.Pressure, Is.EqualTo(expectedPressure).Within(0.001f));
            Assert.That(voxel.ChunkVersion, Is.Not.EqualTo(before));
            Assert.That(voxel.Gases.Single(gas => gas.GasId == 0).Moles, Is.EqualTo(1.5f));
            Assert.That(voxel.Gases.Single(gas => gas.GasId == 7).Moles, Is.EqualTo(1f));
        });
    }

    [Test]
    public void VoxelMixture_ChannelTableGrowsPastInitialCapacity()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        var mixture = simulation.GetVoxelGasMixture(chunk, 0);
        mixture.Temperature = 300f;
        var start = simulation.World.CaptureCheckpoint();
        simulation.World.StartRecording();

        int gasCount = AtmosChunkConstants.InitialGasChannelCapacity + 5;
        for (int gasId = 0; gasId < gasCount; gasId++)
            mixture.SetMoles(gasId, 1f);

        Assert.Multiple(() =>
        {
            Assert.That(mixture.ActiveGasCount, Is.EqualTo(gasCount));
            Assert.That(mixture.TotalMoles, Is.EqualTo(gasCount));
            Assert.That(
                mixture.GetSnapshot().Gases.Select(static gas => gas.GasId),
                Is.EqualTo(Enumerable.Range(0, gasCount)));
        });

        var recording = simulation.World.StopRecording();
        using var replay = new AtmosWorld(CreateSimulationConfig());
        replay.ReplayTo(start, recording);
        Assert.That(replay.ComputeStateHash(), Is.EqualTo(simulation.World.ComputeStateHash()));
    }

    [Test]
    public void Clone_PreservesARemovedGasOnItsExistingPage()
    {
        using var world = new AtmosWorld(CreateSimulationConfig());
        using var source = world.CreateGasMixture(1f, 300f);
        source.SetMoles(1, 2f);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        world.SetAtmosConfig(new AtmosConfig { GasRegistry = [new GasProperties { Name = "Light" }] });
        using var clone = source.Clone();
        Assert.That(clone.TotalMoles, Is.EqualTo(2f));
        var recording = world.StopRecording();
        using var replay = new AtmosWorld(CreateSimulationConfig());
        replay.ReplayTo(start, recording);
        Assert.That(replay.ComputeStateHash(), Is.EqualTo(world.ComputeStateHash()));
    }

    [Test]
    public void Clone_RejectsARemovedGasBeforeCreatingANewPage()
    {
        using var simulation = CreateSimulation();
        var source = simulation.GetVoxelGasMixture(simulation.CreateAndRegisterChunk(default), 0);
        source.SetMoles(1, 2f);
        var world = simulation.World;
        world.SetAtmosConfig(new AtmosConfig { GasRegistry = [new GasProperties { Name = "Light" }] });
        var before = world.ComputeStateHash();
        world.StartRecording();
        Assert.That(() => source.Clone(), Throws.InstanceOf<ArgumentException>());
        Assert.That(world.StopRecording().Operations, Is.Empty);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void StoredTemperature_AllowsRawValuesAndUsesConfiguredFallback()
    {
        var config = CreateSimulationConfig();
        config.DefaultTemperatureFallback = 123f;
        using var simulation = new AtmosSimulation(config, 1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        using var owned = simulation.World.CreateGasMixture(1f, 300f);
        var voxel = simulation.GetVoxelGasMixture(chunk, 0);

        owned.SetMoles(0, 1f);
        voxel.SetMoles(0, 1f);
        owned.Temperature = float.NaN;
        voxel.Temperature = float.NaN;

        float expectedPressure = AtmosPhysicalConstants.MolarGasConstant * config.DefaultTemperatureFallback;
        Assert.Multiple(() =>
        {
            Assert.That(owned.Temperature, Is.NaN);
            Assert.That(voxel.Temperature, Is.NaN);
            Assert.That(owned.Pressure, Is.EqualTo(expectedPressure).Within(0.001f));
            Assert.That(voxel.Pressure, Is.EqualTo(expectedPressure).Within(0.001f));
        });
    }

    [Test]
    public void VoxelMixture_ScalarMutationWakesEveryAirClassification()
    {
        using var simulation = new AtmosSimulation(CreateSimulationConfig(), 2, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, new VoxelClassification(1));
        simulation.SetVoxelClassification(chunk, 1, new VoxelClassification(2));
        var first = simulation.GetVoxelGasMixture(chunk, 0);
        var second = simulation.GetVoxelGasMixture(chunk, 1);
        first.SetMoles(0, 1f);

        second.SetMoles(0, 1f);
        Assert.That(second.TotalMoles, Is.EqualTo(1f));
    }

    [Test]
    public void VoxelMixture_IsBoundToOriginalChunkGeneration()
    {
        using var simulation = CreateSimulation();
        var position = new Int3(2, 3, 4);
        var original = simulation.CreateAndRegisterChunk(position);
        var stale = simulation.GetVoxelGasMixture(original, 0);
        Assert.That(simulation.UnregisterChunk(original), Is.True);
        var replacement = simulation.CreateAndRegisterChunk(position);

        Assert.That(() => stale.GetSnapshot(), Throws.InvalidOperationException);
        Assert.That(simulation.GetVoxelGasMixture(replacement, 0).TotalMoles, Is.Zero);
    }

    [Test]
    public void TransferTo_NonGasVoxelIsRejectedAtomically()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        using var source = simulation.World.CreateGasMixture(1f, 300f);
        source.SetMoles(0, 2f);
        var destination = simulation.GetVoxelGasMixture(chunk, 0);

        Assert.That(() => source.TransferTo(destination, 1f), Throws.InvalidOperationException);
        Assert.Multiple(() =>
        {
            Assert.That(source.TotalMoles, Is.EqualTo(2f));
            Assert.That(destination.TotalMoles, Is.Zero);
        });
    }

    [Test]
    public void TransferTo_DifferentAirClassificationsIsConservative()
    {
        using var simulation = new AtmosSimulation(CreateSimulationConfig(), 2, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, new VoxelClassification(1));
        simulation.SetVoxelClassification(chunk, 1, new VoxelClassification(2));
        var source = simulation.GetVoxelGasMixture(chunk, 0);
        var destination = simulation.GetVoxelGasMixture(chunk, 1);
        source.AddGas(0, 2f, 300f);

        source.TransferTo(destination, 1f);
        Assert.Multiple(() =>
        {
            Assert.That(source.TotalMoles, Is.EqualTo(1f));
            Assert.That(destination.TotalMoles, Is.EqualTo(1f));
        });
    }

    [Test]
    public void TransferRatioTo_RejectsOverflowInEitherOrderBeforeWriting(
        [Values] bool sourceVoxel, [Values] bool destinationVoxel, [Values] bool overflowInStorage)
    {
        using var simulation = new AtmosSimulation(CreateOverflowConfig(), 2, 1, 1);
        var world = simulation.World;
        var chunk = simulation.CreateAndRegisterChunk(default);
        using var first = world.CreateGasMixture(10f, 0.25f);
        using var second = world.CreateGasMixture(10f, 0.25f);
        IGasMixture source = sourceVoxel ? simulation.GetVoxelGasMixture(chunk, 0) : first;
        IGasMixture destination = destinationVoxel ? simulation.GetVoxelGasMixture(chunk, 1) : second;
        source.Temperature = destination.Temperature = 0.25f;

        // A single small amount rounds away at MaxValue. Their sum overflows when added to MaxValue.
        int large = overflowInStorage ? 0 : 2;
        if (!overflowInStorage)
        {
            destination.SetMoles(large, 1f);
            destination.Clear();
        }

        destination.SetMoles(1, 6e30f);
        destination.SetMoles(2 - large, 6e30f);
        source.SetMoles(large, float.MaxValue);
        var sourceBefore = source.GetSnapshot();
        var destinationBefore = destination.GetSnapshot();
        var revision = simulation.GetChunkSnapshot(chunk).Version;
        var start = world.CaptureCheckpoint();
        world.StartRecording();

        Assert.That(() => source.TransferRatioTo(destination, 1f), Throws.InvalidOperationException);

        var rejected = world.StopRecording();
        Assert.That(rejected.Operations, Is.Empty);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(start.ComputeStateHash()));
        Assert.That(simulation.GetChunkSnapshot(chunk).Version, Is.EqualTo(revision));
        AssertMixtureUnchanged(source, sourceBefore);
        AssertMixtureUnchanged(destination, destinationBefore);

        world.StartRecording();
        float moved = source.TransferRatioTo(destination, 0.5f);
        var recording = world.StopRecording();
        var head = world.ComputeStateHash();
        Assert.That(moved, Is.EqualTo(float.MaxValue * 0.5f));
        Assert.That(source.GetMoles(large), Is.EqualTo(moved));
        Assert.That(destination.GetMoles(large), Is.EqualTo(moved));
        Assert.That(recording.Operations, Has.Count.EqualTo(2));
        world.ReplayTo(start, recording);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
    }

    [Test]
    public void DetachedCopy_PreflightsReusedPageBeforeAllocating([Values] bool clone)
    {
        using var simulation = new AtmosSimulation(CreateOverflowConfig(), 1, 1, 1);
        var world = simulation.World;
        var chunk = simulation.CreateAndRegisterChunk(default);
        var source = simulation.GetVoxelGasMixture(chunk, 0);
        source.Temperature = 0.25f;
        source.SetMoles(0, float.MaxValue);
        source.SetMoles(1, 6e30f);
        source.SetMoles(2, 6e30f);
        var previous = world.CreateGasMixture(10f, 0.25f);
        previous.SetMoles(1, 1f);
        previous.SetMoles(2, 1f);
        var id = previous.Id;
        previous.Dispose();
        var revision = simulation.GetChunkSnapshot(chunk).Version;
        var start = world.CaptureCheckpoint();
        world.StartRecording();

        Assert.That(() => clone ? source.Clone() : source.RemoveRatio(1f), Throws.InvalidOperationException);

        Assert.That(world.StopRecording().Operations, Is.Empty);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(start.ComputeStateHash()));
        Assert.That(simulation.GetChunkSnapshot(chunk).Version, Is.EqualTo(revision));
        Assert.That(world.GetGasMixtureIds(), Is.Empty);
        using var next = world.CreateGasMixture(10f, 0.25f);
        Assert.That(next.Id, Is.EqualTo(new GasMixtureId(id.Slot, id.Generation + 1)));
    }

    private static AtmosConfig CreateOverflowConfig()
    {
        return new AtmosConfig
        {
            VoxelVolume = 10f,
            GasRegistry =
            [
                new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 0.25f },
                new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 0.25f },
                new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 0.25f }
            ]
        };
    }

    private static void AssertMixtureUnchanged(IGasMixture mixture, GasMixtureSnapshot before)
    {
        var after = mixture.GetSnapshot();
        Assert.That(after.Gases, Is.EqualTo(before.Gases));
        Assert.That(after with { Gases = before.Gases }, Is.EqualTo(before));
    }

    [Test]
    public void ContainerAndVoxelTransfersAreBidirectionalAndConservative()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        var voxel = simulation.GetVoxelGasMixture(chunk, 0, 0, 0);
        using var canister = simulation.World.CreateGasMixture(1f, 400f);
        canister.SetMoles(0, 4f);

        Assert.That(canister.TransferTo(voxel, 3f), Is.EqualTo(3f));
        using var sample = voxel.Remove(1f);

        Assert.Multiple(() =>
        {
            Assert.That(canister.TotalMoles, Is.EqualTo(1f));
            Assert.That(voxel.TotalMoles, Is.EqualTo(2f));
            Assert.That(sample.TotalMoles, Is.EqualTo(1f));
            Assert.That(canister.TotalMoles + voxel.TotalMoles + sample.TotalMoles, Is.EqualTo(4f));
            Assert.That(voxel.Temperature, Is.EqualTo(400f));
            Assert.That(sample.Temperature, Is.EqualTo(400f));
        });
    }

    [Test]
    public void TwoCapabilitiesForSameVoxelDoNotTransferToThemselves()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        var first = simulation.GetVoxelGasMixture(chunk, 0);
        var second = simulation.GetVoxelGasMixture(chunk, 0);
        first.AddGas(0, 2f, 300f);

        Assert.That(first.TransferTo(second, 1f), Is.Zero);
        Assert.That(first.TotalMoles, Is.EqualTo(2f));
    }

    [Test]
    public void MixtureOperationsAreSerializedAcrossThreads()
    {
        using var simulation = CreateSimulation();
        using var mixture = simulation.World.CreateGasMixture(1f, 300f);

        Parallel.For(0, 1000, _ => mixture.AdjustMoles(0, 1f));

        Assert.That(mixture.GetMoles(0), Is.EqualTo(1000f));
    }

    [Test]
    public void SimulationDisposalInvalidatesOwnedAndVoxelMixtures()
    {
        var simulation = CreateSimulation();
        using var owned = simulation.World.CreateGasMixture(1f, 300f);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var voxel = simulation.GetVoxelGasMixture(chunk, 0);

        simulation.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(() => _ = owned.TotalMoles, Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => _ = voxel.TotalMoles, Throws.TypeOf<ObjectDisposedException>());
            Assert.That(owned.World, Is.SameAs(simulation.World));
            Assert.That(voxel.World, Is.SameAs(simulation.World));
        });
    }

    [Test]
    public void TransferTo_RejectsExternalInterfaceImplementations()
    {
        using var simulation = CreateSimulation();
        using var source = simulation.World.CreateGasMixture(1f, 300f);
        source.SetMoles(0, 1f);

        Assert.That(() => source.TransferTo(new ExternalMixture(simulation), 1f), Throws.ArgumentException);
        Assert.That(source.TotalMoles, Is.EqualTo(1f));
    }

    private static AtmosSimulation CreateSimulation(float voxelVolume = 1f)
    {
        return new AtmosSimulation(CreateSimulationConfig(voxelVolume), 1, 1, 1);
    }

    private static AtmosConfig CreateSimulationConfig(float voxelVolume = 1f)
    {
        var config = new AtmosConfig
        {
            VoxelVolume = voxelVolume,
            GasRegistry =
            [
                new GasProperties { Name = "Light", MolarHeatCapacityAtConstantVolume = 10f },
                new GasProperties { Name = "Heavy", MolarHeatCapacityAtConstantVolume = 20f }
            ]
        };

        for (int index = config.GasRegistry.Count; index <= 20; index++)
            config.GasRegistry.Add(new GasProperties { Name = $"TestGas{index}", MolarHeatCapacityAtConstantVolume = 10f });

        return config;
    }

    private sealed class ExternalMixture(AtmosSimulation owner) : IGasMixture
    {
        public AtmosWorld World { get; } = owner.World;

        public float GetMoles(string gasName)
        {
            throw new NotSupportedException();
        }

        public void SetMoles(string gasName, float moles)
        {
            throw new NotSupportedException();
        }

        public void AdjustMoles(string gasName, float deltaMoles)
        {
            throw new NotSupportedException();
        }

        public void AddGas(string gasName, float moles, float temperature)
        {
            throw new NotSupportedException();
        }

        public float Volume => 1f;
        public float Temperature { get; set; }
        public float Pressure => 0f;
        public float TotalMoles => 0f;
        public int ActiveGasCount => 0;

        public float GetMoles(int gasId)
        {
            return 0f;
        }

        public void SetMoles(int gasId, float moles)
        {
            throw new NotSupportedException();
        }

        public void AdjustMoles(int gasId, float deltaMoles)
        {
            throw new NotSupportedException();
        }

        public void AddGas(int gasId, float moles, float temperature)
        {
            throw new NotSupportedException();
        }

        public void Clear()
        {
            throw new NotSupportedException();
        }

        public GasMixture Remove(float moles)
        {
            throw new NotSupportedException();
        }

        public GasMixture RemoveRatio(float ratio)
        {
            throw new NotSupportedException();
        }

        public GasMixture RemoveVolume(float volume)
        {
            throw new NotSupportedException();
        }

        public float TransferTo(IGasMixture destination, float moles)
        {
            throw new NotSupportedException();
        }

        public float TransferRatioTo(IGasMixture destination, float ratio)
        {
            throw new NotSupportedException();
        }

        public GasMixture Clone()
        {
            throw new NotSupportedException();
        }

        public GasMixtureSnapshot GetSnapshot()
        {
            throw new NotSupportedException();
        }
    }
}
