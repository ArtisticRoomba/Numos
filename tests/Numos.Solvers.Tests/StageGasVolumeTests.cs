using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.GasReactions;

namespace Numos.Solvers.Tests;

/// <summary>
///     <c>thermodynamics</c>, <c>gas-reactions</c> and <c>explicit-gas-transport</c> on voxels with occupied volume. A
///     voxel with gas volume <c>V_i</c> must act as a mixture cell of volume <c>V_i</c>, except that its flame front
///     crosses the whole voxel.
/// </summary>
[TestFixture]
public sealed class StageGasVolumeTests
{
    private const int TickRate = 960;
    private const int ThermalInterval = TickRate / 10;
    private const string Nitrogen = "Nitrogen";
    private const string Water = "Water Vapour";
    private const int Hydrogen = 0;
    private const int Oxygen = 1;
    private const int ReactionNitrogen = 2;
    private const int ReactionGasCount = 4;

    /// <summary>
    ///     A voxel at half its volume condenses as a mixture cell of that volume, bit for bit. With the configured
    ///     volume, it would see twice the vapor pressure that it holds and condense too much.
    /// </summary>
    [Test]
    public void AnOccupiedVoxel_CondensesAsAMixtureOfItsGasVolume()
    {
        using var world = CreateThermodynamicsWorld(0.5f);
        float gasVolume = 0.5f * world.Config.VoxelVolume;
        var (simulation, chunk) = CreateIsolatedVoxel(world);
        simulation.SetVoxelGasVolume(chunk, 1, 1, 1, gasVolume, GasVolumeMode.Delete);
        IGasMixture voxel = simulation.GetVoxelGasMixture(chunk, 1, 1, 1);
        using var mixture = world.CreateGasMixture(gasVolume, 293f);
        foreach (IGasMixture target in new[] { voxel, mixture })
        {
            target.AddGas(Water, 4500f / 256f, 293f);
            target.AddGas(Nitrogen, 2f, 293f);
        }

        for (int run = 1; run <= 50; run++)
        {
            world.Tick(ThermalInterval);
            Assert.Multiple(() =>
            {
                Assert.That(voxel.GetMoles(Water), Is.EqualTo(mixture.GetMoles(Water)), $"water, run {run}");
                Assert.That(voxel.GetMoles(Nitrogen), Is.EqualTo(mixture.GetMoles(Nitrogen)), $"nitrogen, run {run}");
                Assert.That(voxel.Temperature, Is.EqualTo(mixture.Temperature), $"temperature, run {run}");
                Assert.That(voxel.Pressure, Is.EqualTo(mixture.Pressure), $"pressure, run {run}");
            });
        }

        Assert.That(voxel.GetMoles(Water), Is.LessThan(4500f / 256f), "the vapor should condense");
    }

    /// <summary>
    ///     A full voxel and a voxel at half its volume start at the same partial pressures and temperature. They must
    ///     follow the same temperature and pressure path, and the half voxel condenses half the moles.
    /// </summary>
    [Test]
    public void CondensedMoles_ScaleWithTheGasVolume()
    {
        // A slow rate keeps the run clear of the absolute leftover cutoff, which would end the half voxel's
        // condensation earlier than the full voxel's.
        using var world = CreateThermodynamicsWorld(0.1f);
        float voxelVolume = world.Config.VoxelVolume;
        var (fullSimulation, fullChunk) = CreateIsolatedVoxel(world);
        var (halfSimulation, halfChunk) = CreateIsolatedVoxel(world);
        halfSimulation.SetVoxelGasVolume(halfChunk, 1, 1, 1, 0.5f * voxelVolume, GasVolumeMode.Delete);
        IGasMixture full = fullSimulation.GetVoxelGasMixture(fullChunk, 1, 1, 1);
        IGasMixture half = halfSimulation.GetVoxelGasMixture(halfChunk, 1, 1, 1);
        float water = 9000f / 256f * voxelVolume;
        full.AddGas(Water, water, 293f);
        half.AddGas(Water, 0.5f * water, 293f);
        full.AddGas(Nitrogen, 4f * voxelVolume, 293f);
        half.AddGas(Nitrogen, 2f * voxelVolume, 293f);

        for (int run = 1; run <= 20; run++)
        {
            world.Tick(ThermalInterval);
            Assert.That(
                half.Temperature, Is.EqualTo(full.Temperature).Within(1e-4f).Percent, $"temperature, run {run}");
            Assert.That(half.Pressure, Is.EqualTo(full.Pressure).Within(1e-3f).Percent, $"pressure, run {run}");
            Assert.That(
                half.GetMoles(Water),
                Is.EqualTo(0.5f * full.GetMoles(Water)).Within(1e-3f).Percent,
                $"vapor, run {run}");
        }

        Assert.That(full.GetMoles(Water), Is.LessThan(water), "the vapor should condense");
    }

    /// <summary>
    ///     An occupied grid voxel burns its flame front across the whole voxel edge. It must follow a full voxel that
    ///     holds the same concentrations and starts at the same ignited fraction. A mixture cell of the same gas volume
    ///     has a shorter edge, so its front grows faster. This guards against a front measured with the edge of the gas
    ///     volume, which would let furniture speed up a fire.
    /// </summary>
    [TestCase(0.5f)]
    [TestCase(0.6f)]
    public void AnOccupiedVoxel_BurnsItsFlameFrontAcrossTheWholeVoxel(float gasFraction)
    {
        using var world = CreateReactionWorld();
        float voxelVolume = world.Config.VoxelVolume;
        float gasVolume = gasFraction * voxelVolume;
        const float sparkVolume = 0.01f;
        const float sparkTemperature = 1300f;
        ushort voxelIndex = 1 + 1 * 3 + 1 * 9;
        var (fullSimulation, fullChunk) = CreateIsolatedVoxel(world);
        var (occupiedSimulation, occupiedChunk) = CreateIsolatedVoxel(world);
        occupiedSimulation.SetVoxelGasVolume(occupiedChunk, voxelIndex, gasVolume, GasVolumeMode.Delete);
        IGasMixture full = fullSimulation.GetVoxelGasMixture(fullChunk, voxelIndex);
        IGasMixture occupied = occupiedSimulation.GetVoxelGasMixture(occupiedChunk, voxelIndex);
        using var cell = world.CreateGasMixture(gasVolume, 300f);

        // The nitrogen keeps the flame cool, so the front grows over about 25 passes instead of filling the voxel in
        // one or two.
        full.AddGas(Hydrogen, 10f, 300f);
        full.AddGas(Oxygen, 5f, 300f);
        full.AddGas(ReactionNitrogen, 100f, 300f);
        foreach (IGasMixture target in new[] { occupied, cell })
        {
            target.AddGas(Hydrogen, 10f * gasFraction, 300f);
            target.AddGas(Oxygen, 5f * gasFraction, 300f);
            target.AddGas(ReactionNitrogen, 100f * gasFraction, 300f);
        }

        // The sparks scale with the gas volume, so all three start at the same ignited fraction.
        float smallSpark = sparkVolume * gasFraction;
        fullSimulation.IgniteVoxel(fullChunk, voxelIndex, sparkTemperature, sparkVolume);
        occupiedSimulation.IgniteVoxel(occupiedChunk, voxelIndex, sparkTemperature, smallSpark);
        bool sparked = false;
        world.Solvers.Register(
            "tests/spark-cell",
            context =>
            {
                if (sparked)
                    return;

                Assert.That(context.GasMixtures.TryGetPage(cell.CellRef, out AtmosSolverGasMixturePage page), Is.True);
                page.Get(ReactionIgnition.Fields.SourceVolume)[cell.CellRef.LocalVoxelIndex] = smallSpark;
                page.Get(ReactionIgnition.Fields.SourceTemperature)[cell.CellRef.LocalVoxelIndex] = sparkTemperature;
                sparked = true;
            },
            before: NumosStages.GasReactions);

        float[] cellPercent = new float[1];
        world.Solvers.Register(
            "tests/read-cell",
            context =>
            {
                context.GasMixtures.TryGetPage(cell.CellRef, out AtmosSolverGasMixturePage page);
                cellPercent[0] = page.TryGet(ReactionIgnition.Fields.Percent, out var values)
                    ? values[cell.CellRef.LocalVoxelIndex]
                    : 0f;
            },
            after: NumosStages.GasReactions);

        float maxPercentDifference = 0f;
        float maxMolesDifference = 0f;
        float maxTemperatureDifference = 0f;
        float minCellLead = float.PositiveInfinity;
        float maxPercent = 0f;
        for (int tick = 1; tick <= 30; tick++)
        {
            world.Tick();
            float fullPercent = ReadPercent(fullSimulation, fullChunk, voxelIndex);
            float occupiedPercent = ReadPercent(occupiedSimulation, occupiedChunk, voxelIndex);
            maxPercent = MathF.Max(maxPercent, occupiedPercent);
            maxPercentDifference = MathF.Max(maxPercentDifference, RelativeDifference(occupiedPercent, fullPercent));
            for (int gasId = 0; gasId < ReactionGasCount; gasId++)
            {
                maxMolesDifference = MathF.Max(
                    maxMolesDifference,
                    RelativeDifference(occupied.GetMoles(gasId), gasFraction * full.GetMoles(gasId)));
            }

            maxTemperatureDifference = MathF.Max(
                maxTemperatureDifference,
                RelativeDifference(occupied.Temperature, full.Temperature));

            // The cell's flame fills it at about tick 25. Before that its front must stay ahead.
            if (tick <= 20)
                minCellLead = MathF.Min(minCellLead, cellPercent[0] / occupiedPercent - 1f);
        }

        TestContext.Out.WriteLine(
            $"occupied vs full: percent {maxPercentDifference:E3}, moles {maxMolesDifference:E3}, " +
            $"temperature {maxTemperatureDifference:E3}; cell lead over occupied {minCellLead:E3}");

        // At half the volume every quantity scales by a power of two, so the two voxels stay bit-equal. At 0.6 the
        // division by V_i and the product rate * dt * V_i round differently, which reached about 1.5e-6 relative
        // over the run. A front measured with cbrt(V_i) would put the percent more than 5% ahead in the first pass.
        Assert.Multiple(() =>
        {
            Assert.That(maxPercent, Is.EqualTo(1f), "the flame should fill the voxel");
            Assert.That(occupied.GetMoles(Hydrogen), Is.Zero, "the hydrogen should burn out");
            Assert.That(maxPercentDifference, Is.LessThan(1e-5f), "ignition percent, occupied vs full");
            Assert.That(maxMolesDifference, Is.LessThan(1e-5f), "moles, occupied vs full");
            Assert.That(maxTemperatureDifference, Is.LessThan(1e-5f), "temperature, occupied vs full");
            Assert.That(minCellLead, Is.GreaterThan(0.02f), "the cell's front should grow faster");
        });
    }

    /// <summary>
    ///     A full voxel and a voxel at half its volume hold the same hot mixture concentrations. In the first pass each
    ///     reacts the same fraction of its gas, so the half voxel reacts half the moles. With the configured volume,
    ///     the half voxel would see half the concentration and react more slowly.
    /// </summary>
    [Test]
    public void ReactedMoles_ScaleWithTheGasVolume()
    {
        // At 1000 K the first pass burns about a quarter of the hydrogen, so neither voxel runs out of fuel.
        const float hot = 1000f;
        using var world = CreateReactionWorld();
        float voxelVolume = world.Config.VoxelVolume;
        var (fullSimulation, fullChunk) = CreateIsolatedVoxel(world);
        var (halfSimulation, halfChunk) = CreateIsolatedVoxel(world);
        halfSimulation.SetVoxelGasVolume(halfChunk, 1, 1, 1, 0.5f * voxelVolume, GasVolumeMode.Delete);
        IGasMixture full = fullSimulation.GetVoxelGasMixture(fullChunk, 1, 1, 1);
        IGasMixture half = halfSimulation.GetVoxelGasMixture(halfChunk, 1, 1, 1);
        full.AddGas(Hydrogen, 20f, hot);
        full.AddGas(Oxygen, 10f, hot);
        half.AddGas(Hydrogen, 10f, hot);
        half.AddGas(Oxygen, 5f, hot);

        world.Tick();

        float fullReacted = 20f - full.GetMoles(Hydrogen);
        float halfReacted = 10f - half.GetMoles(Hydrogen);
        TestContext.Out.WriteLine($"reacted {fullReacted} mol in V, {halfReacted} mol in V/2");
        Assert.Multiple(() =>
        {
            Assert.That(fullReacted, Is.GreaterThan(0f), "the full voxel should react");
            Assert.That(halfReacted, Is.EqualTo(0.5f * fullReacted).Within(1e-3f).Percent, "reacted moles");
            Assert.That(half.Temperature, Is.EqualTo(full.Temperature).Within(1e-3f).Percent, "temperature");
        });
    }

    /// <summary>
    ///     A link from a voxel at half its volume to a full voxel moves gas as a link from a mixture cell of that
    ///     volume does, bit for bit. Both pairs settle at equal pressure and keep their moles.
    /// </summary>
    [Test]
    public void ALinkFromAnOccupiedVoxel_MatchesALinkFromAMixtureOfItsGasVolume()
    {
        using var world = CreateLinkWorld();
        float gasVolume = 0.5f * world.Config.VoxelVolume;
        var (occupiedSimulation, occupiedChunk) = CreateLinkVoxel(world);
        occupiedSimulation.SetVoxelGasVolume(occupiedChunk, 0, gasVolume, GasVolumeMode.Delete);
        IGasMixture occupied = occupiedSimulation.GetVoxelGasMixture(occupiedChunk, 0);
        IGasMixture occupiedPeer = LinkPeer(world, occupiedSimulation.GetCellRef(occupiedChunk, 0));
        using var cell = world.CreateGasMixture(gasVolume, 300f);
        IGasMixture cellPeer = LinkPeer(world, cell.CellRef);
        foreach (IGasMixture source in new[] { occupied, (IGasMixture)cell })
            source.AddGas("TestGas0", 40f, 300f);

        foreach (IGasMixture peer in new[] { occupiedPeer, cellPeer })
            peer.AddGas("TestGas0", 10f, 300f);

        for (int run = 1; run <= 200; run++)
        {
            world.Tick();
            string at = $"run {run}";
            Assert.That(occupied.TotalMoles, Is.EqualTo(cell.TotalMoles), $"source moles, {at}");
            Assert.That(occupiedPeer.TotalMoles, Is.EqualTo(cellPeer.TotalMoles), $"peer moles, {at}");
            Assert.That(occupied.Pressure, Is.EqualTo(cell.Pressure), $"source pressure, {at}");
        }

        Assert.Multiple(() =>
        {
            Assert.That(occupied.TotalMoles + occupiedPeer.TotalMoles, Is.EqualTo(50f).Within(1e-4).Percent, "moles");
            Assert.That(occupied.Pressure, Is.EqualTo(occupiedPeer.Pressure).Within(1e-3).Percent, "pressure");
        });
    }

    /// <summary>
    ///     Two grid voxels of different gas volume settle at equal pressure, which at equal temperature puts twice the
    ///     moles into the voxel that has twice the gas volume.
    /// </summary>
    [Test]
    public void ALinkBetweenUnequalVoxels_SettlesAtEqualPressure()
    {
        using var world = CreateLinkWorld();
        float voxelVolume = world.Config.VoxelVolume;
        var (firstSimulation, firstChunk) = CreateLinkVoxel(world);
        var (secondSimulation, secondChunk) = CreateLinkVoxel(world);
        firstSimulation.SetVoxelGasVolume(firstChunk, 0, 0.25f * voxelVolume, GasVolumeMode.Delete);
        secondSimulation.SetVoxelGasVolume(secondChunk, 0, 0.5f * voxelVolume, GasVolumeMode.Delete);
        IGasMixture first = firstSimulation.GetVoxelGasMixture(firstChunk, 0);
        IGasMixture second = secondSimulation.GetVoxelGasMixture(secondChunk, 0);
        first.AddGas("TestGas0", 30f, 300f);
        world.CreatePortal(
            firstSimulation.GetCellRef(firstChunk, 0), secondSimulation.GetCellRef(secondChunk, 0),
            ExplicitLinkFlags.GasTransport);

        world.Tick(200);

        Assert.Multiple(() =>
        {
            Assert.That(first.TotalMoles + second.TotalMoles, Is.EqualTo(30f).Within(1e-4).Percent, "moles");
            Assert.That(first.Pressure, Is.EqualTo(second.Pressure).Within(1e-3).Percent, "pressure");
            Assert.That(second.TotalMoles, Is.EqualTo(20f).Within(1e-2).Percent, "moles in the larger voxel");
        });
    }

    /// <summary>
    ///     A full voxel links the same way whether or not its chunk holds a voxel with occupied volume. The occupied
    ///     voxel has no link, and only the link stage runs.
    /// </summary>
    [Test]
    public void AFullVoxelInAnOccupiedChunk_LinksAsInAPlainChunk()
    {
        using var world = CreateLinkWorld();
        var plain = world.CreateSimulation(2, 1, 1);
        var plainChunk = plain.CreateAndRegisterChunk(default);
        var occupied = world.CreateSimulation(2, 1, 1);
        var occupiedChunk = occupied.CreateAndRegisterChunk(default);
        var pairs = new[] { (plain, plainChunk), (occupied, occupiedChunk) };
        foreach ((AtmosSimulation simulation, AtmosChunkHandle chunk) in pairs)
        {
            simulation.SetChunkClassification(chunk, new VoxelClassification(1));
            simulation.SetVoxelTemperature(chunk, 0, 300f);
            simulation.GetVoxelGasMixture(chunk, 0).AddGas("TestGas0", 40f, 300f);
        }

        occupied.SetVoxelGasVolume(occupiedChunk, 1, 0.5f * world.Config.VoxelVolume, GasVolumeMode.Delete);
        IGasMixture plainPeer = LinkPeer(world, plain.GetCellRef(plainChunk, 0));
        IGasMixture occupiedPeer = LinkPeer(world, occupied.GetCellRef(occupiedChunk, 0));
        IGasMixture plainVoxel = plain.GetVoxelGasMixture(plainChunk, 0);
        IGasMixture occupiedVoxel = occupied.GetVoxelGasMixture(occupiedChunk, 0);

        for (int run = 1; run <= 50; run++)
        {
            world.Tick();
            Assert.That(occupiedVoxel.TotalMoles, Is.EqualTo(plainVoxel.TotalMoles), $"source, run {run}");
            Assert.That(occupiedPeer.TotalMoles, Is.EqualTo(plainPeer.TotalMoles), $"peer, run {run}");
        }

        Assert.That(plainPeer.TotalMoles, Is.GreaterThan(0f), "the link should move gas");
    }

    /// <summary>
    ///     The world runs only the thermodynamics stage at its default interval, so every
    ///     <see cref="ThermalInterval" /> ticks make one run at a step scale of 1.
    /// </summary>
    private static AtmosWorld CreateThermodynamicsWorld(float condensationRateFactor)
    {
        var config = new AtmosConfig().WithThermal(t => new(t) { CondensationRateFactor = condensationRateFactor });
        config.GasRegistry.AddGas(new GasProperties
        {
            Name = Nitrogen,
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.028014f
        }, diffusion: 0.02f);

        config.GasRegistry.AddGas(new GasProperties
        {
            Name = Water,
            MolarHeatCapacityAtConstantVolume = 28f,
            MolarMass = 0.018015f
        }, diffusion: 0.02f, boilingPoint: 373.15f, condensation: true, enthalpy: 40_657f);

        return CreateWorldWithOnly(config, NumosStages.Thermodynamics, TickRate);
    }

    /// <summary>
    ///     Creates a 20 Hz world, so <c>gas-reactions</c> runs on every tick, with only that stage on.
    /// </summary>
    private static AtmosWorld CreateReactionWorld()
    {
        var hydrogen = new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.002016f
        };

        var oxygen = new GasProperties
        {
            Name = "Oxygen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.031998f
        };

        var nitrogen = new GasProperties
        {
            Name = "Nitrogen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.028014f
        };

        var water = new GasProperties
        {
            Name = "Water Vapour",
            MolarHeatCapacityAtConstantVolume = 28f,
            MolarMass = 0.018015f
        };

        var hydrogenFire = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { hydrogen, 2 }, { oxygen, 1 } },
            new Dictionary<GasProperties, float> { { water, 2 } },
            UnitConversions.FromKilojoulePerMole(483.6f),
            1.8e13f,
            UnitConversions.FromKilojoulePerMole(256f),
            new Dictionary<GasProperties, float> { { hydrogen, 1 }, { oxygen, 0.5f } },
            true);

        var config = new AtmosConfig
        {
            GasRegistry = [hydrogen, oxygen, nitrogen, water],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [hydrogenFire])]
        }
            .WithTransport(0, 0.02f, 0.168f)
            .WithTransport(1, 0.02f, 0.024f)
            .WithTransport(2, 0.02f, 0.024f)
            .WithTransport(3, 0.02f, 0.0245f);

        return CreateWorldWithOnly(config, NumosStages.GasReactions, 20);
    }

    /// <summary>
    ///     Creates a world where only <c>explicit-gas-transport</c> runs, once per tick.
    /// </summary>
    private static AtmosWorld CreateLinkWorld()
    {
        AtmosWorld world = CreateWorldWithOnly(new TestAtmosConfig(), NumosStages.ExplicitGasTransport, TickRate);
        world.Solvers.SetInterval(NumosStages.ExplicitGasTransport, 1);
        return world;
    }

    private static AtmosWorld CreateWorldWithOnly(AtmosConfig config, string stage, int tickRate)
    {
        var world = new AtmosWorld(config, NumosLayouts.Euler, tickRate);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == stage);

        return world;
    }

    /// <summary>
    ///     Creates a 3³ simulation whose only air voxel is the centre, so no stage has a neighbor to exchange with.
    /// </summary>
    private static (AtmosSimulation Simulation, AtmosChunkHandle Chunk) CreateIsolatedVoxel(AtmosWorld world)
    {
        var simulation = world.CreateSimulation(3, 3, 3);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(VoxelClassification.RoomSolid));
        simulation.SetVoxelClassification(chunk, 1, 1, 1, new VoxelClassification(0));
        simulation.WakeChunk(chunk);
        return (simulation, chunk);
    }

    private static float ReadPercent(AtmosSimulation simulation, AtmosChunkHandle chunk, ushort voxelIndex)
    {
        return simulation.TryGetChunkField(chunk, ReactionIgnition.Fields.Percent, out var values)
            ? values[voxelIndex]
            : 0f;
    }

    private static float RelativeDifference(float value, float expected)
    {
        float scale = MathF.Max(MathF.Abs(value), MathF.Abs(expected));
        return scale > 0f ? MathF.Abs(value - expected) / scale : 0f;
    }

    private static (AtmosSimulation Simulation, AtmosChunkHandle Chunk) CreateLinkVoxel(AtmosWorld world)
    {
        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.SetVoxelTemperature(chunk, 0, 300f);
        return (simulation, chunk);
    }

    /// <summary>
    ///     Creates a full voxel in its own simulation and links it to <paramref name="source" />.
    /// </summary>
    private static IGasMixture LinkPeer(AtmosWorld world, AtmosCellRef source)
    {
        var (simulation, chunk) = CreateLinkVoxel(world);
        world.CreatePortal(source, simulation.GetCellRef(chunk, 0), ExplicitLinkFlags.GasTransport);
        return simulation.GetVoxelGasMixture(chunk, 0);
    }
}
