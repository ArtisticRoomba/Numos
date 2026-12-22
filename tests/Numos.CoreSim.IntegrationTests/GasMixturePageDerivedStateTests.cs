using Numos.API;
using Numos.CoreSim.Solvers;

namespace Numos.CoreSim.IntegrationTests;

/// <summary>
///     A configuration change leaves the pressure, heat capacity, and vacuum caches of every pooled mixture cell
///     bit-equal to a fresh sum. The sum comes from the moles, temperature, and volume of the cell.
/// </summary>
/// <remarks>
///     No stage refreshes a page. The heat-only rows of a transfer commit read the cached heat capacity. Thus a stale
///     cache after a change to the heat capacity of a gas breaks the energy balance of a thermal link.
/// </remarks>
[TestFixture]
public sealed class GasMixturePageDerivedStateTests
{
    private const int Air = 0;
    private const int Oxygen = 1;
    private const int Carbon = 2;

    [Test]
    public void RoundedZeroPressure_KeepsGasThroughVolumeChangeReplayAndRestore()
    {
        using var world = new AtmosWorld(CreateConfig());
        using var tank = world.CreateGasMixture(1f, 300f);
        using var empty = world.CreateGasMixture(1f, 300f);
        tank.SetMoles(Air, 1e-20f);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        tank.Temperature = 1e-28f;
        empty.Temperature = 1e-28f;
        Assert.That(tank.Pressure, Is.Zero);
        AssertPagesMatchFreshSum(world, "after cooling");
        var cold = world.CaptureCheckpoint();

        tank.Volume = 0.5f;
        AssertPagesMatchFreshSum(world, "after changing volume");
        var recording = world.StopRecording();
        var head = world.ComputeStateHash();
        world.ReplayTo(start, recording.Operations, cold.Position);
        AssertPagesMatchFreshSum(world, "after replaying the temperature change");
        world.ReplayTo(start, recording);
        AssertPagesMatchFreshSum(world, "after replaying the volume change");
        Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
        world.RestoreCheckpoint(cold);
        AssertPagesMatchFreshSum(world, "after restoring the checkpoint");
    }

    private static IEnumerable<TestCaseData> ConfigChanges()
    {
        yield return Case(
            "heat capacity",
            static config =>
                config.GasRegistry.Replace(Air, config.GasRegistry[Air] with { MolarHeatCapacityAtConstantVolume = 41.5f }));

        yield return Case("temperature fallback", static config => config.DefaultTemperatureFallback = 410f);
        yield return Case("voxel volume", static config => config.VoxelVolume = 3.7f);
    }

    [TestCaseSource(nameof(ConfigChanges))]
    public void ConfigChange_LeavesPageCachesAsAFreshSum(Action<AtmosConfig> change)
    {
        using var world = CreateWorld(out _);
        AssertPagesMatchFreshSum(world, "before the change");
        var initial = world.CaptureCheckpoint();
        world.StartRecording();

        var config = CreateConfig();
        change(config);
        world.SetAtmosConfig(config);
        var head = world.CaptureCheckpoint();
        var recording = world.StopRecording();

        AssertPagesMatchFreshSum(world, "after the change");

        world.ReplayTo(initial, recording.Operations, head.Position);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(head.ComputeStateHash()), "replayed state hash");
        AssertPagesMatchFreshSum(world, "replayed");
    }

    // A page cell takes its pressure law from its own volume, not the configured voxel volume.
    [Test]
    public void CellVolumeChange_LeavesPageCachesAsAFreshSum()
    {
        using var world = CreateWorld(out GasMixture[] tanks);
        foreach (var tank in tanks)
            tank.Volume *= 2.3f;

        AssertPagesMatchFreshSum(world, "after the change");
    }

    [TestCaseSource(nameof(ConfigChanges))]
    public void ConfigChangeQueuedByAStage_LeavesPageCachesAsAFreshSum(Action<AtmosConfig> change)
    {
        using var world = CreateWorld(out _);
        var config = CreateConfig();
        change(config);
        world.Solvers.Register("test/set-config", context => context.World.SetAtmosConfig(config));

        world.Tick();

        AssertPagesMatchFreshSum(world, "after the tick");
    }

    /// <summary>
    ///     An air tank and an oxygen tank share only a thermal link, and air's heat capacity then doubles. The
    ///     conducted heat leaves the air tank at its fresh heat capacity. A stale cache there drops its temperature
    ///     by twice as much, so the stored energy falls by about the conducted heat.
    /// </summary>
    [Test]
    public void ThermalLinkAfterAHeatCapacityChange_ConservesEnergy()
    {
        using var world = CreateWorld(out _);
        using var hot = world.CreateGasMixture(0.5f, 450f);
        using var cold = world.CreateGasMixture(0.5f, 250f);
        hot.AddGas(Air, 20f, 450f);
        cold.AddGas(Oxygen, 20f, 250f);
        world.CreatePortal(hot.CellRef, cold.CellRef, ExplicitLinkFlags.ThermalTransport, 1f);

        var config = CreateConfig();
        config.GasRegistry.Replace(Air, config.GasRegistry[Air] with { MolarHeatCapacityAtConstantVolume = 41.5f });
        world.SetAtmosConfig(config);

        GasMixture[] tanks = [hot, cold];
        double startEnergy = Energy(world, tanks);
        float startCold = cold.Temperature;
        for (int tick = 0; tick < 960; tick++)
            world.Tick();

        double conducted = (cold.Temperature - startCold) * 20d * 21.13d;
        double drift = Energy(world, tanks) - startEnergy;
        Assert.Multiple(() =>
        {
            Assert.That(conducted, Is.GreaterThan(50d), "heat conducted into the oxygen tank, in joules");
            Assert.That(Math.Abs(drift), Is.LessThan(conducted * 1e-3), "energy drift, in joules");
        });
    }

    private static TestCaseData Case(string name, Action<AtmosConfig> change)
    {
        return new TestCaseData(change).SetArgDisplayNames(name);
    }

    /// <summary>
    ///     Three tanks whose channel order differs from the gas ID order. The third sits at 0 K, so its pressure uses
    ///     the temperature fallback. The second tank receives gas through a transfer and a gas link tick before the
    ///     test starts. Thus the caches come from more than one write path.
    /// </summary>
    private static AtmosWorld CreateWorld(out GasMixture[] tanks)
    {
        var world = new AtmosWorld(CreateConfig());
        var hot = world.CreateGasMixture(0.5f, 300f);
        var cold = world.CreateGasMixture(1.7f, 300f);
        var frozen = world.CreateGasMixture(0.9f, 300f);
        hot.AddGas(Carbon, 3.1f, 430f);
        hot.AddGas(Air, 17.3f, 430f);
        hot.AddGas(Oxygen, 5.9f, 430f);
        cold.AddGas(Oxygen, 2.3f, 260f);
        cold.AddGas(Air, 11.9f, 260f);
        frozen.AddGas(Air, 7.7f, 300f);
        frozen.Temperature = 0f;

        using (var spare = world.CreateGasMixture(0.3f, 300f))
        {
            spare.AddGas(Carbon, 1.3f, 280f);
            spare.TransferTo(cold, 0.6f);
        }

        var portal = world.CreatePortal(hot.CellRef, cold.CellRef, ExplicitLinkFlags.GasTransport, 1f);
        world.Tick();
        world.DestroyPortal(portal);
        world.Tick();

        tanks = [hot, cold, frozen];
        return world;
    }

    private static AtmosConfig CreateConfig()
    {
        return new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 20.786f },
                new GasProperties { Name = "Oxygen", MolarHeatCapacityAtConstantVolume = 21.13f },
                new GasProperties { Name = "Carbon", MolarHeatCapacityAtConstantVolume = 28.46f }
            ]
        };
    }

    // Σ C·T over the tanks, with C summed from the moles under the world's present configuration.
    private static double Energy(AtmosWorld world, GasMixture[] tanks)
    {
        var config = world.CheckpointConfig;
        double energy = 0d;
        foreach (var tank in tanks)
        {
            (var page, ushort cell) = world.GasMixtures.Resolve(tank.Slot, tank.Generation);
            energy += (double)AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, page, cell) * page.Temperature[cell];
        }

        return energy;
    }

    private static void AssertPagesMatchFreshSum(AtmosWorld world, string when)
    {
        var pool = world.GasMixtures;
        var config = world.CheckpointConfig;
        var mismatches = new List<string>();
        foreach ((int slot, uint generation) in pool.GetAllocatedSlots())
        {
            (var page, ushort cell) = pool.Resolve(slot, generation);
            float coefficient = AtmosPhysicalConstants.MolarGasConstant / pool.GetVolume(slot, generation);
            float totalMoles = AtmosSolverMath.GetTotalMoles(page, cell);
            float heatCapacity = AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, page, cell);
            float pressure = totalMoles > 0f
                ? AtmosSolverMath.CalculatePressure(config, totalMoles, page.Temperature[cell], coefficient)
                : 0f;

            if (BitConverter.SingleToInt32Bits(pressure) != BitConverter.SingleToInt32Bits(page.TotalPressure[cell]))
                mismatches.Add($"slot {slot} pressure {page.TotalPressure[cell]:R}, fresh {pressure:R}");

            if (BitConverter.SingleToInt32Bits(heatCapacity) != BitConverter.SingleToInt32Bits(page.TotalHeatCapacity[cell]))
                mismatches.Add($"slot {slot} heat capacity {page.TotalHeatCapacity[cell]:R}, fresh {heatCapacity:R}");

            if (page.IsVacuum[cell] != (totalMoles <= 0f))
                mismatches.Add($"slot {slot} vacuum {page.IsVacuum[cell]}");
        }

        Assert.That(mismatches, Is.Empty, $"{when}: {mismatches.Count} page cache values differ from a fresh sum");
    }
}
