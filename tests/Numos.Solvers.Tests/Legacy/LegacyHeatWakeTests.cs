using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;
using Numos.Testing;

namespace Numos.Solvers.Tests.Legacy;

/// <summary>
///     Covers how <c>advection</c> wakes a sleeping chunk that a heat-only commit changed.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class LegacyHeatWakeTests
{
    private const int TickRate = 960;
    private const int Width = 8;
    private const int Height = 8;
    private const int Depth = 4;
    private const float ColdTemperature = 293f;
    private const float HotTemperature = 400f;
    private const float OneAtmosphere = 101325f;
    private static readonly float DefaultConductance = ThermalConfig.Default.ThermalConductance;

    /// <summary>
    ///     The <c>advection</c> interval at 960 Hz.
    /// </summary>
    private const int AdvectionInterval = TickRate / NumosStages.GasRunsPerSecond;

    /// <summary>
    ///     The portal's end in the heated chunk: voxel (3, 3, 1), away from every chunk face.
    /// </summary>
    private const ushort HeatedCell = 3 + 3 * Width + 1 * Width * Height;

    private static readonly AtmosChunkHandle Hot = new(new Int3(0, 0, 0));
    private static readonly AtmosChunkHandle Cold = new(new Int3(1, 0, 0));
    private static readonly AtmosChunkHandle Heated = new(new Int3(3, 0, 0));

    /// <summary>
    ///     A hot awake chunk sits beside a cold sleeping one at the same pressure. <c>thermal-boundary</c> heats the
    ///     face layer of the sleeping chunk at 100 times the default conductance. Without the heat check the chunk
    ///     never woke, and a 12.7 kPa step built up inside it over 10 s.
    /// </summary>
    /// <remarks>
    ///     The face layer passes the 3.5% sleep threshold against the next layer at tick 1968, 1872 ticks after the
    ///     first heat. The chunk must wake inside that <c>advection</c> run and take part in it, so the run's bulk
    ///     flow changes its gas in the same tick. The step then relaxes while the chunk stays awake.
    /// </remarks>
    [Test]
    public void HeatAtHundredTimesTheConductance_WakesTheSleepingChunk()
    {
        using AtmosWorld world = CreateFaceWorld(100f * DefaultConductance, out AtmosSimulation simulation);
        HeatWakeProbe probe = HeatWakeProbe.Attach(world, simulation, Cold);

        while (probe.WakeTick < 0 && world.TickCount < 10 * TickRate)
            world.Tick();

        float stepAtWake = MaximumRelativeStep(ChunkReadback.Read(simulation, Cold));
        world.Tick(TickRate);
        ChunkReadback after = ChunkReadback.Read(simulation, Cold);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.FirstHeatTick, Is.GreaterThan(0), "thermal-boundary never heated the chunk");
            Assert.That(probe.WakeTick, Is.GreaterThan(probe.FirstHeatTick), "advection never woke the heated chunk");
            Assert.That(probe.WakeTick - probe.FirstHeatTick, Is.LessThanOrEqualTo(3 * TickRate));
            Assert.That(probe.WokeByAnotherStage, Is.False);
            Assert.That(probe.GasChangedInTheWakeRun, Is.True, "the woken chunk missed the advection run that woke it");
            Assert.That(after.IsAwake, Is.True);
            Assert.That(MaximumRelativeStep(after), Is.LessThan(stepAtWake));
        }
    }

    /// <summary>
    ///     At the default conductance the face layer of the sleeping chunk warms by about 0.6 K in 10 s, a pressure
    ///     step near 0.2%. <c>advection</c> keeps an awake chunk awake only from 3.5%
    ///     (<see cref="GasTransportConfig.SleepEpsilon" />), so the heat check leaves this chunk asleep too. A lower
    ///     threshold would wake it, and the next runs would put it back to sleep after the sleep delay, over and over.
    ///     The stored stamp is odd, so the last check saw the heat.
    /// </summary>
    [Test]
    public void HeatAtTheDefaultConductance_LeavesTheChunkAsleep()
    {
        using AtmosWorld world = CreateFaceWorld(DefaultConductance, out AtmosSimulation simulation);
        HeatWakeProbe probe = HeatWakeProbe.Attach(world, simulation, Cold);

        world.Tick(10 * TickRate);

        ChunkReadback cold = ChunkReadback.Read(simulation, Cold);
        int? checkedStamp = CheckedStamp(simulation, Cold);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.FirstHeatTick, Is.GreaterThan(0), "thermal-boundary never heated the chunk");
            Assert.That(cold.IsAwake, Is.False);
            Assert.That(cold.Temperature[0], Is.GreaterThan(ColdTemperature + 0.3f));
            Assert.That(MaximumRelativeStep(cold), Is.GreaterThan(0f).And.LessThan(GasTransportConfig.Default.SleepEpsilon));
            Assert.That(checkedStamp, Is.Not.Null, "advection never checked the heated chunk");
            Assert.That(checkedStamp & 1, Is.EqualTo(1), "the last check must have seen the heat");
        }
    }

    /// <summary>
    ///     A thermal portal heats one cell of a sleeping chunk whose only face neighbour sleeps too. Thus no awake
    ///     chunk compares pressures with it, and <c>boundary-flow</c> cannot see it. The portal's other end sleeps in
    ///     one case, so no chunk of the world is awake. The heat check must still wake the chunk once the cell passes
    ///     the sleep threshold against the cells next to it, near 304 K against 293 K.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void HeatThroughAThermalPortal_WakesTheSleepingChunk(bool sourceAwake)
    {
        using AtmosWorld world = CreatePortalWorld(sourceAwake, out AtmosSimulation simulation);
        HeatWakeProbe probe = HeatWakeProbe.Attach(world, simulation, Heated);

        while (probe.WakeTick < 0 && world.TickCount < 20 * TickRate)
            world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.FirstHeatTick, Is.GreaterThan(0), "the portal never heated the chunk");
            Assert.That(probe.WakeTick, Is.GreaterThan(probe.FirstHeatTick), "advection never woke the heated chunk");
            Assert.That(probe.WakeTick - probe.FirstHeatTick, Is.LessThanOrEqualTo(3 * TickRate));
            Assert.That(probe.WokeByAnotherStage, Is.False);
            Assert.That(probe.GasChangedInTheWakeRun, Is.True);
        }
    }

    /// <summary>
    ///     Heat that reaches every voxel of a sleeping chunk alike opens no pressure step inside it, so the heat check
    ///     leaves the chunk asleep. The heat stays in the chunk until something else wakes it. This pins that gap.
    /// </summary>
    [Test]
    public void EvenHeat_LeavesTheChunkAsleep()
    {
        using var world = new AtmosWorld(
            new TestAtmosConfig().WithGasTransport(t => new(t) { SleepDelay = 1e6f }),
            NumosLayouts.Legacy,
            TickRate);

        AtmosSimulation simulation = world.CreateSimulation(Width, Height, Depth);
        CreateChunkAtOneAtmosphere(world, simulation, Cold.Position, ColdTemperature);
        simulation.SleepChunk(Cold);
        world.Solvers.Register(
            "tests/heat-every-voxel",
            context =>
            {
                if (!context.Chunks(simulation).TryGet(Cold, out AtmosSolverChunk chunk))
                    return;

                int count = chunk.ActiveAirIndices.Length;
                double[] heat = new double[count];
                Array.Fill(heat, 50.0);
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                writer.ApplyHeat(0, count, heat);
                writer.Complete();
            },
            before: NumosStages.Advection,
            interval: AdvectionInterval);

        world.Tick(2 * TickRate);

        ChunkReadback cold = ChunkReadback.Read(simulation, Cold);
        int? checkedStamp = CheckedStamp(simulation, Cold);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cold.IsAwake, Is.False);
            Assert.That(cold.Temperature, Is.All.EqualTo(cold.Temperature[0]));
            Assert.That(cold.Temperature[0], Is.GreaterThan(ColdTemperature + 1f));
            Assert.That(checkedStamp & 1, Is.EqualTo(1), "the last check must have seen the heat");
        }
    }

    /// <summary>
    ///     A reaction in a sleeping chunk commits through <see cref="AtmosChunkWriter.React" />. This guards against
    ///     reactions that changed the temperatures of a sleeping chunk and left it asleep. A linear reaction with no
    ///     speed factors still runs in a spent mixture, but its speeds scale to zero. Thus the writer skips every voxel
    ///     and the chunk keeps every bit. A reaction that releases heat changes the temperature bits, so its commit
    ///     wakes the chunk. The test ticks one interval, and <c>advection</c> runs before <c>gas-reactions</c> in that
    ///     tick. Thus the wake comes from the writer and not from the heat check.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AReactionInASleepingChunk_ChangesNothingOrWakesIt(bool releasesHeat)
    {
        GasProperties inert = Gas("Inert", 20.786f);
        GasProperties fuel = Gas("Fuel", 25.31f);
        GasProperties oxidizer = Gas("Ox", 21.73f);
        GasProperties product = Gas("Product", 30.97f);

        // The heat case moves moles below float resolution, so only the energy changes.
        float energy = releasesHeat ? 1e10f : 60_000f;
        float speed = releasesHeat ? 2e-7f : 5f;
        var reaction = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 1f, [oxidizer] = 1f },
            new Dictionary<GasProperties, float> { [product] = 2f },
            energy,
            100f,
            2000f,
            speed,
            speed,
            false,
            false,
            new HashSet<LinearGasReaction.LinearSpeedFactor>());

        var config = new AtmosConfig
        {
            GasRegistry = [inert, fuel, oxidizer, product],
            SolverConfigurations = { new GasReactionConfig([reaction]), new GasTransportConfig { SleepDelay = 1e6f } }
        };

        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
            config.GasRegistry.SetTransport(gasId, 0.02f);

        using var world = new AtmosWorld(config, NumosLayouts.Legacy, TickRate);
        AtmosSimulation simulation = world.CreateSimulation(Width, Height, Depth);
        AtmosChunkHandle chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        var random = new Random(3);
        for (ushort voxel = 0; voxel < Width * Height * Depth; voxel++)
        {
            float temperature = 300f + 40f * (float)random.NextDouble();
            simulation.AddGasToVoxel(chunk, voxel, 0, 30f + (float)random.NextDouble(), temperature);
            simulation.AddGasToVoxel(chunk, voxel, 2, 3f + (float)random.NextDouble(), temperature);
            simulation.AddGasToVoxel(chunk, voxel, 3, 2f, temperature);
            if (releasesHeat)
                simulation.AddGasToVoxel(chunk, voxel, 1, 3f, temperature);
        }

        simulation.SleepChunk(chunk);
        float[] before = ChunkReadback.Read(simulation, chunk).Temperature;
        world.Tick(AdvectionInterval);
        ChunkReadback after = ChunkReadback.Read(simulation, chunk);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(after.IsAwake, Is.EqualTo(releasesHeat));
            if (releasesHeat)
                Assert.That(after.Temperature, Is.Not.EqualTo(before));
            else
                Assert.That(after.Temperature, Is.EqualTo(before));
        }
    }

    /// <summary>
    ///     The heat check runs on the tick thread in grid order, so one worker and four give the same wake tick and the
    ///     same state.
    /// </summary>
    [Test]
    public void TheWake_DoesNotDependOnTheWorkerCount()
    {
        (long Wake, AtmosWorldStateHash Hash) one = RunWithWorkers(1);
        (long Wake, AtmosWorldStateHash Hash) four = RunWithWorkers(4);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(one.Wake, Is.GreaterThan(0));
            Assert.That(four.Wake, Is.EqualTo(one.Wake));
            Assert.That(four.Hash, Is.EqualTo(one.Hash));
        }

        static (long, AtmosWorldStateHash) RunWithWorkers(int workers)
        {
            using var scope = new AtmosWorkerCountScope(workers);
            using AtmosWorld world = CreateFaceWorld(100f * DefaultConductance, out AtmosSimulation simulation);
            HeatWakeProbe probe = HeatWakeProbe.Attach(world, simulation, Cold);
            world.Tick(5 * TickRate);
            return (probe.WakeTick, world.CaptureCheckpoint().ComputeStateHash());
        }
    }

    /// <summary>
    ///     Reads the stamp that the heat check stored on the chunk, or <see langword="null" /> when it stored none.
    /// </summary>
    private static int? CheckedStamp(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        return simulation.TryGetChunkField(chunk, TransportHeatCheck.Fields.SleepStamp, out var values)
            ? values[0]
            : null;
    }

    /// <summary>
    ///     The largest relative pressure difference, in percent, across a face between two voxels of the chunk.
    /// </summary>
    private static float MaximumRelativeStep(ChunkReadback chunk)
    {
        float maximum = 0f;
        for (int z = 0; z < Depth; z++)
        for (int y = 0; y < Height; y++)
        for (int x = 0; x < Width; x++)
        {
            int voxel = x + y * Width + z * Width * Height;
            float pressure = chunk.TotalPressure[voxel];
            if (x + 1 < Width)
                maximum = MathF.Max(maximum, Step(pressure, chunk.TotalPressure[voxel + 1]));

            if (y + 1 < Height)
                maximum = MathF.Max(maximum, Step(pressure, chunk.TotalPressure[voxel + Width]));

            if (z + 1 < Depth)
                maximum = MathF.Max(maximum, Step(pressure, chunk.TotalPressure[voxel + Width * Height]));
        }

        return maximum;

        static float Step(float pressure, float other)
        {
            return MathF.Abs(pressure - other) / MathF.Max(pressure, other) * 100f;
        }
    }

    /// <summary>
    ///     Two 8×8×4 chunks side by side on x at 1 atm in the full legacy layout. The hot awake one is at 400 K and the
    ///     cold sleeping one is at 293 K. The one gas does not diffuse, and the sleep delay is 1e6 s, so the hot chunk
    ///     stays awake.
    /// </summary>
    private static AtmosWorld CreateFaceWorld(float conductance, out AtmosSimulation simulation)
    {
        var world = new AtmosWorld(
            new AtmosConfig
            {
                GasRegistry = [Gas("Air", 20.8f)],
                SolverConfigurations =
                {
                    new GasTransportConfig { SleepDelay = 1e6f },
                    new ThermalConfig { ThermalConductance = conductance }
                }
            },
            NumosLayouts.Legacy,
            TickRate);

        simulation = world.CreateSimulation(Width, Height, Depth);
        CreateChunkAtOneAtmosphere(world, simulation, Hot.Position, HotTemperature);
        CreateChunkAtOneAtmosphere(world, simulation, Cold.Position, ColdTemperature);
        simulation.SleepChunk(Cold);
        return world;
    }

    /// <summary>
    ///     Three 8×8×4 chunks at 1 atm in the full legacy layout: a hot source at the origin and two cold chunks at x =
    ///     3 and 4. The two cold chunks touch and sleep. A thermal portal links a source cell with
    ///     <see cref="HeatedCell" />, at 100 times the default conductance.
    /// </summary>
    private static AtmosWorld CreatePortalWorld(bool sourceAwake, out AtmosSimulation simulation)
    {
        var world = new AtmosWorld(
            new AtmosConfig
            {
                GasRegistry = [Gas("Air", 20.8f)],
                SolverConfigurations =
                {
                    new GasTransportConfig { SleepDelay = 1e6f },
                    new ThermalConfig { ThermalConductance = 100f * DefaultConductance }
                }
            },
            NumosLayouts.Legacy,
            TickRate);

        simulation = world.CreateSimulation(Width, Height, Depth);
        AtmosChunkHandle source = CreateChunkAtOneAtmosphere(world, simulation, Hot.Position, HotTemperature);
        CreateChunkAtOneAtmosphere(world, simulation, Heated.Position, ColdTemperature);
        AtmosChunkHandle neighbour =
            CreateChunkAtOneAtmosphere(world, simulation, new Int3(4, 0, 0), ColdTemperature);

        world.CreatePortal(
            simulation.GetCellRef(source, 0),
            simulation.GetCellRef(Heated, HeatedCell),
            ExplicitLinkFlags.ThermalTransport);

        // A new portal wakes both ends at the next tick boundary.
        world.Tick();
        simulation.SleepChunk(Heated);
        simulation.SleepChunk(neighbour);
        if (!sourceAwake)
            simulation.SleepChunk(source);

        return world;
    }

    private static AtmosChunkHandle CreateChunkAtOneAtmosphere(
        AtmosWorld world, AtmosSimulation simulation, Int3 position, float temperature)
    {
        AtmosChunkHandle chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        float moles = OneAtmosphere / (world.Config.PressurePerMoleKelvin * temperature);
        for (ushort voxel = 0; voxel < Width * Height * Depth; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, 0, moles, temperature);

        return chunk;
    }

    private static GasProperties Gas(string name, float heatCapacity)
    {
        return new GasProperties { Name = name, MolarHeatCapacityAtConstantVolume = heatCapacity, MolarMass = 0.029f };
    }

    /// <summary>
    ///     Watches one chunk from stages just before and after <c>advection</c> and after the thermal stages.
    /// </summary>
    private sealed class HeatWakeProbe
    {
        private bool _asleepBefore;
        private float[]? _molesBefore;
        private float[]? _temperatureBefore;

        /// <summary>
        ///     The tick of the first thermal run that changed the chunk's temperature, or -1.
        /// </summary>
        internal long FirstHeatTick { get; private set; } = -1;

        /// <summary>
        ///     The tick whose <c>advection</c> run woke the chunk, or -1.
        /// </summary>
        internal long WakeTick { get; private set; } = -1;

        /// <summary>
        ///     Whether the <c>advection</c> run that woke the chunk changed its gas.
        /// </summary>
        internal bool GasChangedInTheWakeRun { get; private set; }

        /// <summary>
        ///     Whether a stage other than <c>advection</c> woke the chunk first.
        /// </summary>
        internal bool WokeByAnotherStage { get; private set; }

        internal static HeatWakeProbe Attach(AtmosWorld world, AtmosSimulation simulation, AtmosChunkHandle handle)
        {
            var probe = new HeatWakeProbe();
            world.Solvers.Register(
                "tests/before-advection",
                context =>
                {
                    if (!context.Chunks(simulation).TryGet(handle, out AtmosSolverChunk chunk))
                        return;

                    probe._asleepBefore = !chunk.IsAwake;
                    probe._molesBefore = chunk.ColumnMoles(0).ToArray();
                },
                before: NumosStages.Advection);

            world.Solvers.Register(
                "tests/after-advection",
                context =>
                {
                    if (!context.Chunks(simulation).TryGet(handle, out AtmosSolverChunk chunk) ||
                        probe.WakeTick >= 0 ||
                        !probe._asleepBefore ||
                        !chunk.IsAwake)
                        return;

                    probe.WakeTick = context.TickCount;
                    probe.GasChangedInTheWakeRun = !chunk.ColumnMoles(0).SequenceEqual(probe._molesBefore);
                },
                after: NumosStages.Advection);

            world.Solvers.Register(
                "tests/after-thermal",
                context =>
                {
                    if (!context.Chunks(simulation).TryGet(handle, out AtmosSolverChunk chunk))
                        return;

                    float[] temperature = chunk.Temperature.ToArray();
                    if (probe.FirstHeatTick < 0 &&
                        probe._temperatureBefore != null &&
                        !temperature.SequenceEqual(probe._temperatureBefore))
                        probe.FirstHeatTick = context.TickCount;

                    probe._temperatureBefore = temperature;
                    probe.WokeByAnotherStage |= probe.WakeTick < 0 && chunk.IsAwake;
                });

            return probe;
        }
    }
}