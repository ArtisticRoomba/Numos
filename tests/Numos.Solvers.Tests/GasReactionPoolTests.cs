using Numos.API;
using Numos.Collections;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Solvers.GasReactions;

namespace Numos.Solvers.Tests;

/// <summary>
///     Runs <c>gas-reactions</c> on standalone gas mixtures in a 20 Hz world where every other stage is off.
/// </summary>
[TestFixture]
public sealed class GasReactionPoolTests
{
    private const int Hydrogen = 0;
    private const int Oxygen = 1;
    private const int Nitrogen = 2;
    private const int Water = 3;
    private const int GasCount = 4;

    /// <summary>
    ///     Creates a 20 Hz world, so <c>gas-reactions</c> runs on every tick, with only that stage on.
    /// </summary>
    private static AtmosWorld CreateWorld(AtmosConfig config)
    {
        var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.GasReactions);

        return world;
    }

    /// <summary>
    ///     Reads the flame state and the caches of mixture cells inside a tick, after <c>gas-reactions</c>.
    /// </summary>
    private sealed class PageProbe
    {
        private readonly GasMixture[] _mixtures;

        internal PageProbe(AtmosWorld world, params GasMixture[] mixtures)
        {
            _mixtures = mixtures;
            Percent = new float[mixtures.Length];
            IgnitedTemperature = new float[mixtures.Length];
            Pressure = new float[mixtures.Length];
            HeatCapacity = new float[mixtures.Length];
            world.Solvers.Register("tests/page-probe", Read, after: NumosStages.GasReactions);
        }

        internal float[] Percent { get; }

        internal float[] IgnitedTemperature { get; }

        internal float[] Pressure { get; }

        internal float[] HeatCapacity { get; }

        private void Read(AtmosWorldSolverContext context)
        {
            for (int index = 0; index < _mixtures.Length; index++)
            {
                var cell = _mixtures[index].CellRef;
                Assert.That(context.GasMixtures.TryGetPage(cell, out var page), Is.True);
                ushort voxel = cell.LocalVoxelIndex;
                Percent[index] = page.TryGet(ReactionIgnition.Fields.Percent, out FlatArray<Single> percents) ? percents[voxel] : 0f;
                IgnitedTemperature[index] =
                    page.TryGet(ReactionIgnition.Fields.IgnitedVolumeTemperature, out FlatArray<Single> temperatures)
                        ? temperatures[voxel]
                        : 0f;

                Pressure[index] = page.Pressure[voxel];
                HeatCapacity[index] = page.HeatCapacity[voxel];
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InactiveReactionCannotSuppressAnotherFlame(bool alreadyLit)
    {
        var absent = new GasProperties { Name = "A" };
        var trace = new GasProperties { Name = "B" };
        var fuel = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 20f };
        var input = new Dictionary<GasProperties, float> { { fuel, 1f } };
        var inactive = new StandardGasReaction(
            input, new Dictionary<GasProperties, float>(), 10f, 1f, 0f,
            new Dictionary<GasProperties, float> { { absent, -1f }, { trace, -40f } }, true);
        var active = new StandardGasReaction(
            input, new Dictionary<GasProperties, float>(), 10f, 1f, 0f, new Dictionary<GasProperties, float>(), true);
        var config = new AtmosConfig
        {
            GasRegistry = [absent, trace, fuel],
            VoxelVolume = 1f,
            SolverConfigurations = [new GasReactionConfig(standardReactions: [inactive, active])]
        };

        using var world = CreateWorld(config);
        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var voxel = simulation.GetVoxelGasMixture(chunk, 0);
        using var cell = world.CreateGasMixture(1f, 300f);
        var probe = new PageProbe(world, cell);
        voxel.AddGas(2, 1f, 300f);
        cell.AddGas(2, 1f, 300f);
        if (alreadyLit)
        {
            world.Tick();
            Assert.That(probe.Percent[0], Is.Positive);
            Assert.That(ReadVoxel(simulation, chunk, ReactionIgnition.Fields.Percent, 0), Is.Positive);
        }

        // A is absent. Its zero rate must survive B's multiplier of 10^320.
        voxel.SetMoles(1, 1e-8f);
        cell.SetMoles(1, 1e-8f);
        float before = cell.GetMoles(2);
        world.Tick();

        var concentrations = new Dictionary<GasProperties, float> { { trace, 1e-8f }, { fuel, before } };
        Assert.That(inactive.GetReactionSpeed(concentrations, 300f), Is.Zero);
        // Only the active reaction consumes fuel, at 1 mol/(m³·s) in 1 m³ for one tick.
        Assert.That(cell.GetMoles(2), Is.EqualTo(before - 1f / world.TickRate).Within(1e-6f));
        Assert.That(voxel.GetMoles(2), Is.EqualTo(cell.GetMoles(2)));
        Assert.That(probe.Percent[0], Is.Positive);
        Assert.That(ReadVoxel(simulation, chunk, ReactionIgnition.Fields.Percent, 0), Is.EqualTo(probe.Percent[0]));
    }

    [Test]
    public void Tick_WithNoConfigurationDoesNothing()
    {
        using var world = CreateWorld(HydrogenCombustion.CreateConfig(reactions: false));
        using var cell = world.CreateGasMixture(1f, 300f);
        for (int tick = 1; tick <= 4; tick++)
            Assert.That(() => world.Tick(), Throws.Nothing);

        Assert.That(cell.Temperature, Is.EqualTo(300f));
    }

    [Test]
    public void Tick_NeverMovesGasOrHeatBetweenAdjacentCellsOrSpreadsIgnition()
    {
        using var world = CreateWorld(HydrogenCombustion.CreateConfig());
        using var burning = world.CreateGasMixture(1f, 300f);
        using var coldFuel = world.CreateGasMixture(1f, 300f);
        using var inert = world.CreateGasMixture(1f, 300f);
        using var condensing = world.CreateGasMixture(1f, 300f);

        burning.AddGas(Hydrogen, 20f, 1500f);
        burning.AddGas(Oxygen, 10f, 1500f);
        coldFuel.AddGas(Hydrogen, 20f, 250f);
        coldFuel.AddGas(Oxygen, 10f, 250f);
        inert.AddGas(Nitrogen, 7f, 90f);
        condensing.AddGas(Water, 30f, 330f);

        var probe = new PageProbe(world, burning, coldFuel);
        var coldBefore = coldFuel.GetSnapshot();
        var inertBefore = inert.GetSnapshot();
        float burningHydrogen = burning.GetMoles(Hydrogen);

        bool everIgnited = false;
        for (int tick = 1; tick <= 60; tick++)
        {
            world.Tick();

            everIgnited |= probe.Percent[0] > 0f;
            var cold = coldFuel.GetSnapshot();
            var cold2 = inert.GetSnapshot();
            Assert.That(cold.Temperature, Is.EqualTo(coldBefore.Temperature), $"cold fuel temperature, tick {tick}");
            Assert.That(cold.Gases, Is.EqualTo(coldBefore.Gases), $"cold fuel gases, tick {tick}");
            Assert.That(probe.Percent[1], Is.Zero, $"cold fuel ignition, tick {tick}");
            Assert.That(cold2.Temperature, Is.EqualTo(inertBefore.Temperature), $"inert temperature, tick {tick}");
            Assert.That(cold2.Gases, Is.EqualTo(inertBefore.Gases), $"inert gases, tick {tick}");
            Assert.That(burning.GetMoles(Nitrogen), Is.Zero);
            Assert.That(condensing.GetMoles(Hydrogen), Is.Zero);
        }

        Assert.That(everIgnited, Is.True, "the hot cell should ignite");
        Assert.That(burning.GetMoles(Hydrogen), Is.LessThan(burningHydrogen));
    }

    [Test]
    public void Tick_MatchesAnIsolatedGridVoxelWhenAFlammableMixtureIgnites()
    {
        AssertMatchesIsolatedVoxel(
            [(Hydrogen, 20f, 1500f), (Oxygen, 10f, 1500f), (Nitrogen, 2f, 1500f)],
            50,
            true);
    }

    [Test]
    public void Tick_MatchesAnIsolatedGridVoxelForAnIgnitionThatFadesOut()
    {
        AssertMatchesIsolatedVoxel(
            [(Hydrogen, 1f, 900f), (Oxygen, 30f, 900f), (Water, 3f, 900f)],
            50,
            null);
    }

    /// <summary>
    ///     A mixture cell of voxel volume and a grid voxel walled in by solid voxels hold the same gas. Neither has a
    ///     neighbor to exchange with, so the two must react bit for bit alike.
    /// </summary>
    private static void AssertMatchesIsolatedVoxel(
        (int GasId, float Moles, float Temperature)[] mixture, int ticks, bool? expectIgnition)
    {
        using var world = CreateWorld(HydrogenCombustion.CreateConfig());
        var simulation = world.CreateSimulation(3, 3, 3);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(VoxelClassification.RoomSolid));
        ushort voxel = 1 + 1 * 3 + 1 * 9;
        simulation.SetVoxelClassification(chunk, voxel, new VoxelClassification(VoxelClassification.RoomUnassigned));
        simulation.WakeChunk(chunk);

        using var cell = world.CreateGasMixture(world.Config.VoxelVolume, mixture[0].Temperature);
        var voxelMixture = simulation.GetVoxelGasMixture(chunk, voxel);
        foreach ((int gasId, float moles, float temperature) in mixture)
        {
            voxelMixture.AddGas(gasId, moles, temperature);
            cell.AddGas(gasId, moles, temperature);
        }

        var probe = new PageProbe(world, cell);
        bool sawIgnition = false;
        bool sawChange = false;
        float initialTemperature = cell.Temperature;
        for (int tick = 1; tick <= ticks; tick++)
        {
            world.Tick();

            string at = $"tick {tick}";
            var voxelState = simulation.GetVoxelSnapshot(chunk, voxel);
            for (int gasId = 0; gasId < GasCount; gasId++)
            {
                float voxelMoles = voxelState.Gases.FirstOrDefault(gas => gas.GasId == gasId).Moles;
                Assert.That(cell.GetMoles(gasId), Is.EqualTo(voxelMoles), $"gas {gasId}, {at}");
            }

            Assert.That(cell.Temperature, Is.EqualTo(voxelState.Temperature), $"temperature, {at}");
            Assert.That(
                probe.Percent[0],
                Is.EqualTo(ReadVoxel(simulation, chunk, ReactionIgnition.Fields.Percent, voxel)),
                $"ignition percent, {at}");

            Assert.That(
                probe.IgnitedTemperature[0],
                Is.EqualTo(ReadVoxel(simulation, chunk, ReactionIgnition.Fields.IgnitedVolumeTemperature, voxel)),
                $"ignited temperature, {at}");

            sawIgnition |= probe.Percent[0] > 0f;
            sawChange |= cell.Temperature != initialTemperature;
        }

        Assert.That(sawChange, Is.True, "the scenario should change the mixture");
        if (expectIgnition is { } expected)
            Assert.That(sawIgnition, Is.EqualTo(expected));
    }

    private static float ReadVoxel(
        AtmosSimulation simulation, AtmosChunkHandle chunk, ChunkField<float> field, ushort voxel)
    {
        return simulation.TryGetChunkField(chunk, field, out ReadOnlyFlatArray<float> values) ? values[voxel] : 0f;
    }

    [Test]
    public void Tick_KeepsTheCachesInSyncWithTheMoles()
    {
        var config = HydrogenCombustion.CreateConfig();
        using var world = CreateWorld(config);
        using var cell = world.CreateGasMixture(1f, 1500f);
        cell.AddGas(Hydrogen, 20f, 1500f);
        cell.AddGas(Oxygen, 10f, 1500f);
        var probe = new PageProbe(world, cell);

        for (int tick = 1; tick <= 20; tick++)
        {
            world.Tick();

            float heatCapacity = 0f;
            for (int gasId = 0; gasId < GasCount; gasId++)
            {
                float moles = cell.GetMoles(gasId);
                if (moles > 0f)
                    heatCapacity += moles * config.GasRegistry[gasId].MolarHeatCapacityAtConstantVolume;
            }

            Assert.That(probe.Pressure[0], Is.EqualTo(cell.Pressure), $"tick {tick}");
            Assert.That(probe.HeatCapacity[0], Is.EqualTo(heatCapacity), $"tick {tick}");
        }
    }
}
