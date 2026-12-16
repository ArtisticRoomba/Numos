using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

/// <summary>
///     Checks that a chunk's <see cref="AtmosChunkVersion" /> changes on every tick that changes its checkpointed
///     state, for every built-in stage of both layouts.
/// </summary>
/// <remarks>
///     A conditional snapshot trusts the version, so a stage that writes a rollback chunk field without
///     <see cref="AtmosSolverChunk.MarkChanged" /> hands a renderer stale solver arrays. The scene covers flow, sleep,
///     heat into a sleeping chunk, vacuum cleanup, a fire, and a portal into a second simulation.
/// </remarks>
[TestFixture]
public sealed class ChunkRevisionInvariantTests
{
    private const int TickRate = 60;
    private const int Size = 4;
    private const float RoomTemperature = 300f;

    private static readonly GasProperties Hydrogen = new()
    {
        Name = "Hydrogen",
        MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
        MolarMass = 0.002016f
    };

    private static readonly GasProperties Oxygen = new()
    {
        Name = "Oxygen",
        MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
        MolarMass = 0.031998f
    };

    private static readonly GasProperties Nitrogen = new()
    {
        Name = "Nitrogen",
        MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
        MolarMass = 0.028014f
    };

    private static readonly GasProperties Water = new()
    {
        Name = "Water Vapour",
        MolarHeatCapacityAtConstantVolume = 28f,
        MolarMass = 0.018015f
    };

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void EveryTickThatChangesAChunk_AdvancesItsVersion(AtmosTransportModel model)
    {
        List<string> misses = Run(model, null, out bool slept, out bool burned);

        Assert.Multiple(() =>
        {
            Assert.That(misses, Is.Empty, "the chunk state changed while its version held");
            Assert.That(slept, Is.True, "the scene must reach a sleeping chunk");
            Assert.That(burned, Is.True, "the fire must reach the reaction stage");
        });
    }

    /// <summary>
    ///     Runs the scene once for each stage of the layout with only that stage enabled.
    /// </summary>
    /// <remarks>
    ///     In the full layout a transport stage gives each quiet awake chunk a new timer value, and so a new revision,
    ///     on every run. That mark hides a missing one in a later stage, such as a flame that changes in gas that
    ///     does not burn. Alone, each stage has to mark its own writes.
    /// </remarks>
    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void EveryStageAlone_AdvancesTheVersionOfEachChunkItChanges(AtmosTransportModel model)
    {
        string[] stages;
        using (var world = new AtmosWorld(CreateConfig(), NumosLayouts.Get(model), TickRate))
            stages = world.Solvers.Steps.Select(step => step.Name).ToArray();

        var misses = new List<string>();
        foreach (string stage in stages)
            misses.AddRange(Run(model, stage, out _, out _).Select(miss => $"{stage}: {miss}"));

        Assert.That(misses, Is.Empty, "the chunk state changed while its version held");
    }

    /// <summary>
    ///     A resting awake chunk that <c>euler-flow</c> skips as static gets no writer, but its
    ///     <see cref="Transport.TransportSleep" /> timer still advances. A conditional snapshot at the old version must
    ///     return the new timer, or else a renderer keeps stale solver arrays.
    /// </summary>
    [Test]
    public void ATimerOnlyRun_GivesAConditionalSnapshotTheNewSolverArrays()
    {
        var config = new AtmosConfig { GasRegistry = [Nitrogen] }
            .WithTransport(0, 0f, 0.024f)
            .WithGasTransport(t => new(t) { SleepDelay = float.MaxValue });

        using var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.EulerFlow);

        AtmosSimulation simulation = world.CreateSimulation(Size, Size, Size);
        AtmosChunkHandle chunk = SimSetup.CreateOpenChunk(simulation, default);
        Fill(simulation, chunk, Nitrogen.Name, Moles(101_325f, RoomTemperature), RoomTemperature);
        for (int tick = 0; tick < TickRate; tick++)
            world.Tick();

        const AtmosChunkSnapshotFields fields = AtmosChunkSnapshotFields.Gases |
                                                AtmosChunkSnapshotFields.Temperature |
                                                AtmosChunkSnapshotFields.SolverArrays;

        simulation.TryGetChunkSnapshot(chunk, default, fields, out AtmosChunkSnapshot first);
        bool copiedUnchanged = simulation.TryGetChunkSnapshot(chunk, first.Version, fields, out _);

        AtmosChunkSnapshot after = default;
        bool copied = false;
        for (int tick = 0; tick < 2 * TickRate && !copied; tick++)
        {
            world.Tick();
            copied = simulation.TryGetChunkSnapshot(chunk, first.Version, fields, out after);
        }

        Assert.That(copied, Is.True, "the timer never advanced the revision");
        Assert.Multiple(() =>
        {
            Assert.That(copiedUnchanged, Is.False);
            Assert.That(after.IsAwake, Is.True);
            Assert.That(Timer(after), Is.GreaterThan(Timer(first)));
            Assert.That(after.Temperature, Is.EqualTo(first.Temperature), "the run wrote no gas state");
            Assert.That(after.Gases!.Single().Moles, Is.EqualTo(first.Gases!.Single().Moles), "the run wrote no gas");
        });

        static int Timer(in AtmosChunkSnapshot snapshot)
        {
            return snapshot.SolverArrays.Single(static array => array.Key == TransportSleep.Fields.Timer.Key)
                .CopyValues<int>()[0];
        }
    }

    /// <summary>
    ///     Ticks the scene and lists each tick and chunk whose checkpointed state changed while its version held.
    /// </summary>
    /// <param name="model">The layout.</param>
    /// <param name="onlyStage">The one stage left enabled, or <see langword="null" /> for the whole layout.</param>
    /// <param name="slept">Whether any chunk slept after some tick.</param>
    /// <param name="burned">Whether the fire chunk got reaction ignition storage.</param>
    private static List<string> Run(AtmosTransportModel model, string? onlyStage, out bool slept, out bool burned)
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Get(model), TickRate);
        if (onlyStage != null)
        {
            foreach (var step in world.Solvers.Steps)
                world.Solvers.SetEnabled(step.Name, step.Name == onlyStage);
        }

        AtmosSimulation station = world.CreateSimulation(Size, Size, Size);
        AtmosSimulation shuttle = world.CreateSimulation(Size, Size, Size);
        BuildScene(world, station, shuttle);
        AddEvenHeat(world, station);
        AtmosSimulation[] simulations = [station, shuttle];

        Dictionary<(int, Int3), (ulong Hash, AtmosChunkVersion Version)> previous = Capture(world, simulations);
        var misses = new List<string>();
        slept = false;
        for (int tick = 1; tick <= 6 * TickRate; tick++)
        {
            world.Tick();
            Dictionary<(int, Int3), (ulong Hash, AtmosChunkVersion Version)> current = Capture(world, simulations);
            foreach (var (key, now) in current)
            {
                if (previous.TryGetValue(key, out var before) &&
                    now.Hash != before.Hash &&
                    now.Version == before.Version)
                    misses.Add($"tick {tick}: simulation {key.Item1}, chunk {key.Item2}");
            }

            slept |= simulations.Any(simulation => simulation.GetChunkHandles().Any(chunk => !IsAwake(simulation, chunk)));
            previous = current;
        }

        burned = station.TryGetChunkField(new AtmosChunkHandle(new Int3(0, 2, 0)), ReactionIgnition.Fields.Percent, out _);
        return misses;
    }

    private static AtmosConfig CreateConfig()
    {
        var config = new AtmosConfig
            {
                GasRegistry = [Hydrogen, Oxygen, Nitrogen, Water],
                SolverConfigurations = { new GasTransportConfig { VacuumThreshold = 50f, SleepDelay = 0.5f } }
            }
            .WithTransport(0, 0f, 0.168f)
            .WithTransport(1, 0f, 0.024f)
            .WithTransport(2, 0f, 0.024f)
            .WithTransport(3, 0f, 0.0245f);

        var fire = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { Hydrogen, 2 }, { Oxygen, 1 } },
            new Dictionary<GasProperties, float> { { Water, 2 } },
            UnitConversions.FromKilojoulePerMole(483.6f),
            1.8e13f,
            UnitConversions.FromKilojoulePerMole(256f),
            new Dictionary<GasProperties, float> { { Hydrogen, 1 }, { Oxygen, 0.5f } },
            true);

        config.SolverConfigurations.Add(new GasReactionConfig(standardReactions: [fire]));
        return config;
    }

    private static void BuildScene(AtmosWorld world, AtmosSimulation station, AtmosSimulation shuttle)
    {
        float atmosphere = Moles(101_325f, RoomTemperature);

        // A pressure step between two open chunks: flow, momentum, then a settle and sleep.
        AtmosChunkHandle high = SimSetup.CreateOpenChunk(station, new Int3(0, 0, 0));
        AtmosChunkHandle low = SimSetup.CreateOpenChunk(station, new Int3(1, 0, 0));
        Fill(station, high, Nitrogen.Name, 2f * atmosphere, RoomTemperature);
        Fill(station, low, Nitrogen.Name, atmosphere, RoomTemperature);

        // Gas under the vacuum threshold in an isolated chunk, for vacuum-cleanup.
        AtmosChunkHandle thin = SimSetup.CreateOpenChunk(station, new Int3(3, 0, 0));
        station.AddGasToVoxel(thin, 0, Nitrogen.Name, Moles(10f, RoomTemperature), RoomTemperature);

        // A hydrogen fire in an isolated chunk.
        AtmosChunkHandle fuel = SimSetup.CreateOpenChunk(station, new Int3(0, 2, 0));
        Fill(station, fuel, Hydrogen.Name, 0.6f * atmosphere, RoomTemperature);
        Fill(station, fuel, Oxygen.Name, 0.3f * atmosphere, RoomTemperature);
        station.IgniteVoxel(fuel, 0, 2000f, 0.5f);

        // A source in gas that cannot burn: the flame forms and dies out while the gas stays as it is.
        AtmosChunkHandle inert = SimSetup.CreateOpenChunk(station, new Int3(3, 2, 0));
        Fill(station, inert, Nitrogen.Name, atmosphere, RoomTemperature);
        station.IgniteVoxel(inert, 0, 2000f, 0.5f);

        // A hot chunk beside a sleeping cold one at the same pressure, so heat crosses into a sleeping chunk.
        AtmosChunkHandle hot = SimSetup.CreateOpenChunk(station, new Int3(0, 4, 0));
        AtmosChunkHandle cold = SimSetup.CreateOpenChunk(station, new Int3(1, 4, 0));
        Fill(station, hot, Nitrogen.Name, Moles(101_325f, 600f), 600f);
        Fill(station, cold, Nitrogen.Name, atmosphere, RoomTemperature);
        station.SleepChunk(cold);

        // A portal from the high-pressure chunk into a near-empty shuttle chunk.
        AtmosChunkHandle hold = SimSetup.CreateOpenChunk(shuttle, new Int3(0, 0, 0));
        Fill(shuttle, hold, Nitrogen.Name, 0.1f * atmosphere, RoomTemperature);
        world.CreatePortal(station.GetCellRef(high, 0), shuttle.GetCellRef(hold, 0));
    }

    /// <summary>
    ///     Adds a sleeping chunk that a test stage heats evenly on every second tick.
    /// </summary>
    /// <remarks>
    ///     The heat opens no pressure step, so the transport stage's heat check stores the new stamp and leaves the
    ///     chunk asleep. The heat lands every second tick and <c>advection</c> runs every third, so some stores fall
    ///     on a tick with no other write to the chunk. In the full layout <c>vacuum-cleanup</c> covers the same chunk
    ///     in the same tick, which hides a missing mark there.
    /// </remarks>
    private static void AddEvenHeat(AtmosWorld world, AtmosSimulation station)
    {
        AtmosChunkHandle warmed = SimSetup.CreateOpenChunk(station, new Int3(3, 4, 0));
        Fill(station, warmed, Nitrogen.Name, Moles(101_325f, RoomTemperature), RoomTemperature);
        station.SleepChunk(warmed);
        world.Solvers.Register(
            "tests/even-heat",
            context =>
            {
                if (!context.Chunks(station).TryGet(warmed, out AtmosSolverChunk chunk) || chunk.IsAwake)
                    return;

                double[] heat = new double[chunk.ActiveAirIndices.Length];
                Array.Fill(heat, 1.0);
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                writer.ApplyHeat(0, heat.Length, heat);
                writer.Complete();
            },
            interval: 2);
    }

    private static void Fill(
        AtmosSimulation simulation, AtmosChunkHandle chunk, string gas, float moles, float temperature)
    {
        for (ushort voxel = 0; voxel < Size * Size * Size; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, gas, moles, temperature);
    }

    // The default voxel volume is 1 m³.
    private static float Moles(float pressure, float temperature)
    {
        return pressure / (AtmosPhysicalConstants.MolarGasConstant * temperature);
    }

    private static bool IsAwake(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        simulation.TryGetChunkSnapshot(chunk, default, AtmosChunkSnapshotFields.None, out AtmosChunkSnapshot snapshot);
        return snapshot.IsAwake;
    }

    /// <summary>
    ///     Hashes each chunk's checkpoint and reads its version, keyed by simulation index and chunk position.
    /// </summary>
    /// <remarks>
    ///     The hash covers exactly the bytes the checkpoint saves for the chunk: gas, temperature, the sleep state, and
    ///     every rollback chunk field. Simulation components and mixture pages are outside it.
    /// </remarks>
    private static Dictionary<(int, Int3), (ulong Hash, AtmosChunkVersion Version)> Capture(
        AtmosWorld world, AtmosSimulation[] simulations)
    {
        AtmosWorldCheckpoint checkpoint = world.CaptureCheckpoint();
        var result = new Dictionary<(int, Int3), (ulong, AtmosChunkVersion)>();
        for (int index = 0; index < simulations.Length; index++)
        {
            AtmosSimulation simulation = simulations[index];
            AtmosSimulationCheckpoint grid =
                checkpoint.Simulations.Single(entry => entry.Simulation == simulation.Id).Checkpoint;

            foreach (AtmosChunkCheckpoint chunk in grid.Chunks)
            {
                simulation.TryGetChunkSnapshot(
                    new AtmosChunkHandle(chunk.Position),
                    default,
                    AtmosChunkSnapshotFields.None,
                    out AtmosChunkSnapshot snapshot);

                result[(index, chunk.Position)] = (NumosState.ComputeHash(chunk), snapshot.Version);
            }
        }

        return result;
    }
}