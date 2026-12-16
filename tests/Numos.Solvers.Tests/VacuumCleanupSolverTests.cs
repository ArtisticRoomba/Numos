using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class VacuumCleanupSolverTests
{
    private const int TickRate = 960;

    [Test]
    public void TheCatalogEntry_ComesFromNumosSolvers_AtTheGasRate()
    {
        Assert.That(AtmosSolverCatalog.TryGet(NumosStages.VacuumCleanup, out var descriptor), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(descriptor!.SolverType.Assembly.GetName().Name, Is.EqualTo("Numos.Solvers"));
            Assert.That(descriptor.RunsPerSecond, Is.EqualTo(20));
            Assert.That(descriptor.Interval, Is.Zero);
            Assert.That(descriptor.Neighbors, Is.Null);
        });
    }

    /// <summary>
    ///     The default layout creates the stage from its catalog entry, so the checkpoint names the solver type.
    /// </summary>
    [TestCase(AtmosTransportModel.Euler, 1)]
    [TestCase(AtmosTransportModel.Legacy, 1)]
    public void TheStage_IsACatalogStepAtItsDefaultPosition(AtmosTransportModel model, int position)
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Get(model), TickRate);

        var step = world.Solvers.Steps[position];
        var saved = world.CaptureCheckpoint().Solvers[position];
        Assert.Multiple(() =>
        {
            Assert.That(step.Name, Is.EqualTo(NumosStages.VacuumCleanup));
            Assert.That(step.Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog));
            Assert.That(step.Interval, Is.EqualTo(48));
            Assert.That(step.NeighborSelectionKey, Is.Null);
            Assert.That(saved.Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog));
            Assert.That(saved.SolverType, Is.EqualTo(typeof(VacuumCleanupSolver).FullName));
            Assert.That(saved.NeighborSelectionKey, Is.Null);
            Assert.That(
                world.Solvers.TryGetState(NumosStages.VacuumCleanup, out _, out IReadOnlyList<AtmosStateMember> members),
                Is.True);

            Assert.That(members, Is.Empty);
        });
    }

    /// <summary>
    ///     At 960 Hz the stage runs every 48 ticks, so sub-threshold gas survives tick 47 and is gone after tick 48.
    ///     The untouched chunk keeps its revision, because the stage marks its own changes.
    /// </summary>
    [Test]
    public void TheStage_EmptiesSubThresholdGasOnTheGasTicks_AndLeavesOtherChunksAlone()
    {
        using var world = CreateWorld(out var simulation, out var thin, out var full);
        var fullVersion = simulation.GetChunkSnapshot(full).Version;

        world.Tick(47);
        float thinAfter47 = simulation.GetChunkSnapshot(thin).TotalPressure[0];
        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(thinAfter47, Is.GreaterThan(0f));
            Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.Zero);
            Assert.That(simulation.GetChunkSnapshot(full).TotalPressure[0], Is.GreaterThan(1000f));
            Assert.That(simulation.GetChunkSnapshot(full).IsAwake, Is.True, "an asleep chunk would keep its revision anyway");
            Assert.That(simulation.GetChunkSnapshot(full).Version, Is.EqualTo(fullVersion));
        });
    }

    [Test]
    public void AThinVoxelBesideAFullChunk_KeepsItsGas()
    {
        using var world = CreateWorld(out var simulation, out var thin, out _);
        var beside = simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.SetVoxelTemperature(beside, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(beside, 0, "TestGas0", 40f, 300f);

        world.Tick(48);

        Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.GreaterThan(0f));
    }

    /// <summary>
    ///     A full voxel behind a blocked face does not keep a thin voxel's gas, whichever voxel stores the mask. This
    ///     is true in the same chunk and across a chunk edge. A face at half permeability still keeps it.
    /// </summary>
    [TestCase(false, "thin")]
    [TestCase(false, "full")]
    [TestCase(false, "partial")]
    [TestCase(true, "thin")]
    [TestCase(true, "full")]
    [TestCase(true, "partial")]
    public void AFullNeighbourBehindABlockedFace_DoesNotKeepTheGas(bool acrossChunks, string face)
    {
        var config = new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
            { VacuumThreshold = 1000f, SleepDelay = float.MaxValue });

        using var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        DisableAllBut(world, NumosStages.VacuumCleanup);
        var simulation = world.CreateSimulation(acrossChunks ? 1 : 2, 1, 1);
        var thin = simulation.CreateAndRegisterChunk(default);
        var full = acrossChunks ? simulation.CreateAndRegisterChunk(new Int3(1, 0, 0)) : thin;
        ushort thinVoxel = 0;
        ushort fullVoxel = acrossChunks ? (ushort)0 : (ushort)1;
        simulation.SetVoxelTemperature(thin, thinVoxel, 300f);
        simulation.AddGasToVoxel(thin, thinVoxel, "TestGas0", 0.01f, 300f);
        simulation.SetVoxelTemperature(full, fullVoxel, 300f);
        simulation.AddGasToVoxel(full, fullVoxel, "TestGas0", 40f, 300f);
        if (face == "thin")
            simulation.SetVoxelBlockedFaces(thin, thinVoxel, VoxelFaces.PosX);
        else if (face == "full")
            simulation.SetVoxelBlockedFaces(full, fullVoxel, VoxelFaces.NegX);
        else
            simulation.SetVoxelPermeability(full, fullVoxel, 0.5f);

        world.Tick(48);

        float thinPressure = simulation.GetChunkSnapshot(thin).TotalPressure[thinVoxel];
        if (face == "partial")
            Assert.That(thinPressure, Is.GreaterThan(0f));
        else
            Assert.That(thinPressure, Is.Zero);
    }

    [Test]
    public void AChunkTheHostPutsToSleep_IsEmptiedOnceAndStaysAsleep()
    {
        using var world = CreateWorld(out var simulation, out var thin, out _);
        simulation.SleepChunk(thin);

        world.Tick(48);
        var afterFirst = simulation.GetChunkSnapshot(thin);
        world.Tick(48);

        Assert.Multiple(() =>
        {
            Assert.That(afterFirst.TotalPressure[0], Is.Zero);
            Assert.That(afterFirst.IsAwake, Is.False);
            Assert.That(simulation.GetChunkSnapshot(thin).Version, Is.EqualTo(afterFirst.Version), "covered once");
        });
    }

    /// <summary>
    ///     The stage skips a run when every chunk sleeps and the sleep revision did not change. A swap of a covered
    ///     chunk for a new one that the host puts to sleep must move the revision. Thus the stage still empties the new
    ///     chunk once.
    /// </summary>
    [Test]
    public void AChunkSwappedInWhileEverythingSleeps_IsStillCovered()
    {
        using var world = CreateWorld(out var simulation, out var thin, out var full);
        simulation.SleepChunk(thin);
        simulation.SleepChunk(full);
        world.Tick(48);
        Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.Zero, "the first chunk is covered");

        Assert.That(simulation.UnregisterChunk(thin), Is.True);
        var swapped = simulation.CreateAndRegisterChunk(new Int3(8, 0, 0));
        simulation.SetVoxelTemperature(swapped, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(swapped, 0, "TestGas0", 0.01f, 300f);
        simulation.SleepChunk(swapped);
        world.Tick(48);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(swapped).TotalPressure[0], Is.Zero);
            Assert.That(simulation.GetChunkSnapshot(swapped).IsAwake, Is.False);
        });
    }

    /// <summary>
    ///     A removal of the stage and a later add reuse the world's instance, and the stage runs on the gas ticks
    ///     again.
    /// </summary>
    [Test]
    public void ResetToDefaults_PutsTheStageBack()
    {
        using var world = CreateWorld(out var simulation, out var thin, out _);
        Assert.That(world.Solvers.Unregister(NumosStages.VacuumCleanup), Is.True);
        world.Tick(48);
        Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.GreaterThan(0f));

        world.Solvers.ResetToLayout(NumosLayouts.Euler);
        DisableAllBut(world, NumosStages.VacuumCleanup);
        world.Tick(48);

        Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.Zero);
    }

    /// <summary>
    ///     A restore into a world that does not have the stage creates it again from the checkpoint's layout. The run
    ///     then continues as if nothing happened.
    /// </summary>
    [Test]
    public void ARestore_RecreatesTheStage_AndMatchesAnUnbrokenRun()
    {
        using var unbroken = CreateWorld(out _, out _, out _);
        using var restored = CreateWorld(out var simulation, out var thin, out _);
        var checkpoint = restored.CaptureCheckpoint();
        Assert.That(restored.Solvers.Unregister(NumosStages.VacuumCleanup), Is.True);

        restored.RestoreCheckpoint(checkpoint);
        restored.Tick(48);
        unbroken.Tick(48);

        Assert.Multiple(() =>
        {
            Assert.That(restored.Solvers.Steps[1].Name, Is.EqualTo(NumosStages.VacuumCleanup));
            Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.Zero);
            Assert.That(
                restored.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(unbroken.CaptureCheckpoint().ComputeStateHash()));
        });
    }

    /// <summary>
    ///     Heat that cools a covered sleeping chunk below the threshold advances its sleep stamp without a wake. Thus
    ///     the next run covers the chunk again and empties it. A move into a new world between the cooling and that run
    ///     must give the same state. Only the checkpointed stamps tell the stage which chunk is due.
    /// </summary>
    [Test]
    public void ASleepingChunkThatHeatCooled_IsCoveredAgain_AcrossACheckpointMove()
    {
        using var unbroken = CreateCoolingWorld(out var unbrokenSimulation, out var cooled);
        unbroken.Tick(96);

        using var first = CreateCoolingWorld(out var simulation, out _);
        first.Tick(CoolingTick);
        float afterCooling = simulation.GetChunkSnapshot(cooled).TotalPressure[0];
        var checkpoint = first.CaptureCheckpoint();
        using var moved = CreateCoolingWorld(out var movedSimulation, out _);
        moved.RestoreCheckpoint(checkpoint);
        moved.Tick(96 - CoolingTick);

        Assert.Multiple(() =>
        {
            Assert.That(afterCooling, Is.InRange(1f, 999f), "the cooling leaves gas under the threshold");
            Assert.That(unbrokenSimulation.GetChunkSnapshot(cooled).TotalPressure[0], Is.Zero);
            Assert.That(unbrokenSimulation.GetChunkSnapshot(cooled).IsAwake, Is.False);
            Assert.That(movedSimulation.GetChunkSnapshot(cooled).TotalPressure[0], Is.Zero);
            Assert.That(
                moved.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(unbroken.CaptureCheckpoint().ComputeStateHash()));
        });
    }

    /// <summary>
    ///     A sleeping chunk keeps its stamp when the threshold rises, so the stage does not look at it again. A gas
    ///     edit wakes the chunk, and the next run covers it under the new threshold.
    /// </summary>
    [Test]
    public void ARaisedThreshold_ReachesASettledSleepingChunk_OnlyAfterItWakes()
    {
        var oldConfig = new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
            { VacuumThreshold = 10f, SleepDelay = float.MaxValue });

        using var world = new AtmosWorld(oldConfig, NumosLayouts.Euler, TickRate);
        DisableAllBut(world, NumosStages.VacuumCleanup);
        var simulation = world.CreateSimulation(1, 1, 1);
        var thin = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelTemperature(thin, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(thin, 0, "TestGas0", 0.01f, 300f);
        simulation.SleepChunk(thin);
        world.Tick(96);
        float settled = simulation.GetChunkSnapshot(thin).TotalPressure[0];

        world.SetAtmosConfig(
            new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
                { VacuumThreshold = 1000f, SleepDelay = float.MaxValue }));

        world.Tick(96);
        float afterRaise = simulation.GetChunkSnapshot(thin).TotalPressure[0];

        simulation.AddGasToVoxel(thin, 0, "TestGas0", 0.001f, 300f);
        world.Tick(48);

        Assert.Multiple(() =>
        {
            Assert.That(settled, Is.InRange(10f, 1000f), "the old threshold keeps the gas");
            Assert.That(afterRaise, Is.EqualTo(settled), "the stamp did not change, so the stage skips the chunk");
            Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.Zero);
        });
    }

    /// <summary>
    ///     A checkpoint taken while a sleeping chunk is settled replays to the state hash of the recorded run. The
    ///     recording after it holds a threshold change, a wake, and more ticks.
    /// </summary>
    [Test]
    public void AThresholdChangeOnASettledSleepingChunk_ReplaysToTheRecordedState()
    {
        var oldConfig = new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
            { VacuumThreshold = 10f, SleepDelay = float.MaxValue });

        using var world = new AtmosWorld(oldConfig, NumosLayouts.Euler, TickRate);
        DisableAllBut(world, NumosStages.VacuumCleanup);
        var simulation = world.CreateSimulation(1, 1, 1);
        var thin = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelTemperature(thin, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(thin, 0, "TestGas0", 0.01f, 300f);
        simulation.SleepChunk(thin);
        world.Tick(96);

        var checkpoint = world.CaptureCheckpoint();
        world.StartRecording();
        world.SetAtmosConfig(
            new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
                { VacuumThreshold = 1000f, SleepDelay = float.MaxValue }));

        world.Tick(96);
        simulation.AddGasToVoxel(thin, 0, "TestGas0", 0.001f, 300f);
        world.Tick(48);
        var expected = world.ComputeStateHash();
        var recording = world.StopRecording();

        world.ReplayTo(checkpoint, recording);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(simulation.GetChunkSnapshot(thin).TotalPressure[0], Is.Zero);
        });
    }

    private const int CoolingTick = 60;

    /// <summary>
    ///     One sleeping chunk at 1100 Pa and 300 K, over the 1000 Pa threshold, so the run at tick 48 covers it and
    ///     leaves its gas. A stage cools it to 250 K at <see cref="CoolingTick" />, which puts it near 917 Pa.
    /// </summary>
    private static AtmosWorld CreateCoolingWorld(out AtmosSimulation simulation, out AtmosChunkHandle chunk)
    {
        var config = new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
            { VacuumThreshold = 1000f, SleepDelay = float.MaxValue });

        var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        DisableAllBut(world, NumosStages.VacuumCleanup);
        simulation = world.CreateSimulation(1, 1, 1);
        var handle = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelTemperature(handle, 0, 0, 0, 300f);
        float moles = 1100f / (world.Config.PressurePerMoleKelvin * 300f);
        simulation.AddGasToVoxel(handle, 0, "TestGas0", moles, 300f);
        simulation.SleepChunk(handle);

        var owner = simulation;
        double heat = (double)moles * world.Config.GetMolarHeatCapacityAtConstantVolume(0) * (250.0 - 300.0);
        world.Solvers.Register(
            "numos-tests/cool",
            context =>
            {
                if (context.TickCount != CoolingTick || !context.Chunks(owner).TryGet(handle, out var view))
                    return;

                var writer = view.BeginWrite([]);
                writer.ApplyHeat(0, 1, [heat]);
                writer.Complete();
            });

        chunk = handle;
        return world;
    }

    private static AtmosWorld CreateWorld(
        out AtmosSimulation simulation, out AtmosChunkHandle thin, out AtmosChunkHandle full)
    {
        var config = new TestAtmosConfig().WithGasTransport(t => new GasTransportConfig(t)
            { VacuumThreshold = 1000f, SleepDelay = float.MaxValue });

        var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        DisableAllBut(world, NumosStages.VacuumCleanup);
        simulation = world.CreateSimulation(1, 1, 1);

        // 0.01 mol at 300 K is a few tens of pascals, far under the 1000 Pa threshold. The other chunk holds about
        // 100 kPa and is not adjacent, so the pass leaves it alone.
        thin = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelTemperature(thin, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(thin, 0, "TestGas0", 0.01f, 300f);
        full = simulation.CreateAndRegisterChunk(new Int3(4, 0, 0));
        simulation.SetVoxelTemperature(full, 0, 0, 0, 300f);
        simulation.AddGasToVoxel(full, 0, "TestGas0", 40f, 300f);
        return world;
    }

    private static void DisableAllBut(AtmosWorld world, string name)
    {
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == name);
    }
}