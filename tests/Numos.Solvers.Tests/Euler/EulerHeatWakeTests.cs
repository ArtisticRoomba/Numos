using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     Covers how <c>euler-flow</c> wakes a sleeping chunk that a heat-only commit changed, when no awake chunk sits
///     next to it.
/// </summary>
[TestFixture]
public sealed class EulerHeatWakeTests
{
    private const int TickRate = 960;
    private const int Width = 8;
    private const int Height = 8;
    private const int Depth = 4;
    private const float ColdTemperature = 293f;
    private const float HotTemperature = 400f;
    private const float OneAtmosphere = 101325f;

    /// <summary>
    ///     The portal's end in the heated chunk: voxel (3, 3, 1), away from every chunk face.
    /// </summary>
    private const ushort HeatedCell = 3 + 3 * Width + 1 * Width * Height;

    private static readonly AtmosChunkHandle HeatedChunk = new(new Int3(3, 0, 0));
    private static readonly AtmosChunkHandle UnevenChunk = new(new Int3(0, 2, 0));

    /// <summary>
    ///     The <c>euler-flow</c> interval at 960 Hz. A heated chunk must wake at the stage's first run after its
    ///     pressure difference passes <c>WakePressureDelta</c>.
    /// </summary>
    private const int EulerInterval = TickRate / 60;

    /// <summary>
    ///     A thermal portal heats one cell of a sleeping chunk whose only face neighbour sleeps too. No awake chunk
    ///     compares pressures with it, so <c>euler-flow</c> must find it through the heat it received while asleep.
    ///     The portal's other end sleeps in one case, so no chunk of the world is awake. Without the check the chunk
    ///     never wakes, and the cell heats up for as long as the portal runs.
    /// </summary>
    /// <remarks>
    ///     At 0.5 J/K the third thermal run (tick 288) is the first to put the cell 50 Pa above the cell next to it.
    ///     <c>euler-flow</c> wakes the chunk in tick 304, 208 ticks after the first heat.
    /// </remarks>
    [TestCase(true)]
    [TestCase(false)]
    public void HeatThroughAThermalPortal_WakesTheSleepingChunk(bool sourceAwake)
    {
        using var world = CreateWorld(0.5f, sourceAwake, out var simulation, out var heated);
        long wakeTick = -1;
        bool wokeByAnotherStage = false;
        bool awakeAfterEulerFlow = false;
        world.Solvers.Register(
            "tests/after-euler-flow",
            _ =>
            {
                // Inside a stage the count does not include the running tick. The other ticks here are counts after a
                // tick, so the wake counts the tick it happens in.
                awakeAfterEulerFlow = ChunkReadback.Read(simulation, heated).IsAwake;
                if (awakeAfterEulerFlow && wakeTick < 0)
                    wakeTick = world.TickCount + 1;
            },
            after: NumosStages.EulerFlow);

        world.Solvers.Register(
            "tests/after-thermal",
            _ => wokeByAnotherStage |= !awakeAfterEulerFlow && ChunkReadback.Read(simulation, heated).IsAwake,
            after: NumosStages.ThermalBoundary);

        long heatTick = TickUntilHeated(world, simulation, heated);
        Assert.That(ChunkReadback.Read(simulation, heated).IsAwake, Is.False, "Heat alone must not wake the chunk.");

        // The tick at which the heated cell first differs from the cell next to it by more than the wake delta.
        long passTick = -1;
        while (wakeTick < 0 && world.TickCount < heatTick + 4 * TickRate)
        {
            ChunkReadback view = ChunkReadback.Read(simulation, heated);
            if (passTick < 0 && view.TotalPressure[HeatedCell] - view.TotalPressure[HeatedCell + 1] > 50f)
                passTick = world.TickCount;

            world.Tick();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wakeTick, Is.GreaterThan(heatTick), "euler-flow never woke the heated chunk.");
            Assert.That(passTick, Is.GreaterThan(0));
            Assert.That(wakeTick - passTick, Is.InRange(1, EulerInterval));
            Assert.That(wakeTick - heatTick, Is.LessThanOrEqualTo(3 * TickRate / 10));
            Assert.That(wokeByAnotherStage, Is.False);
        }
    }

    /// <summary>
    ///     A run that moves into a new world through a checkpoint must match an unbroken run: same wake tick and the
    ///     same state every 40 ticks. Two <c>euler-flow</c> runs check the heated chunk and leave it asleep before a
    ///     third wakes it. The moves fall between a heat write and the next check (ticks 100 and 200) and after a check
    ///     that left the chunk asleep (tick 150). A new world does not know of the heat, so only the checkpointed
    ///     counts can tell the stage which chunk to check. A fourth chunk sleeps with a pressure difference above
    ///     <c>WakePressureDelta</c> inside it and gets no heat, so it must stay asleep in both runs.
    /// </summary>
    [Test]
    public void MovesBetweenHeatAndCheck_MatchAnUnbrokenRun()
    {
        const float conductance = 0.5f;
        const int ticks = TickRate;
        var worlds = new List<AtmosWorld>();
        try
        {
            AtmosWorld unbroken = CreateWorldWithUnevenChunk(conductance, worlds, out var unbrokenSimulation);
            long unbrokenWake = -1;
            var unbrokenHashes = new List<AtmosWorldStateHash>();
            while (unbroken.TickCount < ticks)
            {
                unbroken.Tick();
                if (unbrokenWake < 0 && ChunkReadback.Read(unbrokenSimulation, HeatedChunk).IsAwake)
                    unbrokenWake = unbroken.TickCount;

                if (unbroken.TickCount % 40 == 0)
                    unbrokenHashes.Add(unbroken.CaptureCheckpoint().ComputeStateHash());
            }

            AtmosWorld moved = CreateWorldWithUnevenChunk(conductance, worlds, out var simulation);
            long movedWake = -1;
            var movedHashes = new List<AtmosWorldStateHash>();
            while (moved.TickCount < ticks)
            {
                moved.Tick();
                if (movedWake < 0 && ChunkReadback.Read(simulation, HeatedChunk).IsAwake)
                    movedWake = moved.TickCount;

                if (moved.TickCount % 40 == 0)
                    movedHashes.Add(moved.CaptureCheckpoint().ComputeStateHash());

                if (moved.TickCount is 100 or 150 or 200)
                {
                    AtmosWorldCheckpoint checkpoint = moved.CaptureCheckpoint();
                    moved = CreateWorldWithUnevenChunk(conductance, worlds, out simulation);
                    moved.RestoreCheckpoint(checkpoint);
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(unbrokenWake, Is.GreaterThan(200), "The first checks must leave the chunk asleep.");
                Assert.That(movedWake, Is.EqualTo(unbrokenWake));
                Assert.That(ChunkReadback.Read(unbrokenSimulation, UnevenChunk).IsAwake, Is.False);
                Assert.That(ChunkReadback.Read(simulation, UnevenChunk).IsAwake, Is.False);
                Assert.That(movedHashes, Is.EqualTo(unbrokenHashes));
            }
        }
        finally
        {
            foreach (AtmosWorld world in worlds)
                world.Dispose();
        }
    }

    /// <summary>
    ///     A write that reaches a chunk after it falls asleep and before the next <c>euler-flow</c> run still gets the
    ///     heat check. The stage first sees the chunk with both events behind it. A stage that only records a new sleep
    ///     stamp there leaves the 100 Pa step inside the chunk asleep for good.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void AWriteBetweenTheFallAndTheNextRun_IsChecked(bool write)
    {
        var worlds = new List<AtmosWorld>();
        try
        {
            AtmosWorld world = CreateWorldWithUnevenChunk(0.5f, worlds, out var simulation);
            long writeTick = world.TickCount + 1;
            world.Solvers.Register(
                "tests/heat-the-uneven-chunk",
                context =>
                {
                    if (!write ||
                        context.TickCount != writeTick ||
                        !context.Chunks(simulation).TryGet(UnevenChunk, out AtmosSolverChunk chunk))
                        return;

                    double[] heat = new double[chunk.VoxelCount];
                    heat[chunk.ActiveAirIndices[0]] = 100.0;
                    AtmosChunkWriter writer = chunk.BeginWrite([]);
                    writer.ApplyHeat(0, 1, heat);
                    writer.Complete();
                },
                before: NumosStages.EulerFlow);

            world.Tick(EulerInterval);

            Assert.That(ChunkReadback.Read(simulation, UnevenChunk).IsAwake, Is.EqualTo(write));
        }
        finally
        {
            foreach (AtmosWorld world in worlds)
                world.Dispose();
        }
    }

    private static AtmosWorld CreateWorldWithUnevenChunk(
        float conductance, List<AtmosWorld> worlds, out AtmosSimulation simulation)
    {
        AtmosWorld world = CreateWorld(conductance, false, out simulation, out _);
        worlds.Add(world);
        AddUnevenSleepingChunk(world, simulation);
        return world;
    }

    /// <summary>
    ///     Ticks until the portal's thermal run changes the heated cell's temperature.
    /// </summary>
    /// <returns>The tick of that run.</returns>
    private static long TickUntilHeated(AtmosWorld world, AtmosSimulation simulation, AtmosChunkHandle heated)
    {
        while (world.TickCount < 2 * TickRate)
        {
            world.Tick();
            if (ChunkReadback.Read(simulation, heated).Temperature[HeatedCell] > ColdTemperature)
                return world.TickCount;
        }

        Assert.Fail("The portal never heated the cell.");
        return -1;
    }

    /// <summary>
    ///     Three 8×8×4 chunks at 1 atm in the full Euler layout: a hot source at the origin and two cold chunks at x =
    ///     3 and 4. The two cold chunks touch and sleep. A thermal portal links a source cell with
    ///     <see cref="HeatedCell" /> of the chunk at x = 3. The sleep delay is 1e6 s, so an awake chunk stays awake.
    /// </summary>
    private static AtmosWorld CreateWorld(
        float conductance, bool sourceAwake, out AtmosSimulation simulation, out AtmosChunkHandle heated)
    {
        var world = new AtmosWorld(
            new TestAtmosConfig().WithThermal(t => new(t) { ThermalConductance = conductance })
                .WithGasTransport(t => new(t) { SleepDelay = 1e6f }),
            NumosLayouts.Euler,
            TickRate);

        simulation = world.CreateSimulation(Width, Height, Depth);
        AtmosChunkHandle source = CreateChunkAtOneAtmosphere(world, simulation, default, HotTemperature);
        heated = CreateChunkAtOneAtmosphere(world, simulation, HeatedChunk.Position, ColdTemperature);
        AtmosChunkHandle neighbour = CreateChunkAtOneAtmosphere(world, simulation, new Int3(4, 0, 0), ColdTemperature);
        world.CreatePortal(
            simulation.GetCellRef(source, 0),
            simulation.GetCellRef(heated, HeatedCell),
            ExplicitLinkFlags.ThermalTransport);

        // A new portal wakes both ends at the next tick boundary.
        world.Tick();
        simulation.SleepChunk(heated);
        simulation.SleepChunk(neighbour);
        if (!sourceAwake)
            simulation.SleepChunk(source);

        return world;
    }

    /// <summary>
    ///     Adds a sleeping chunk at y = 2, apart from the others, whose two x halves differ by 100 Pa.
    /// </summary>
    private static void AddUnevenSleepingChunk(AtmosWorld world, AtmosSimulation simulation)
    {
        var chunk = simulation.CreateAndRegisterChunk(UnevenChunk.Position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        for (ushort voxel = 0; voxel < Width * Height * Depth; voxel++)
        {
            float pressure = voxel % Width < Width / 2 ? OneAtmosphere : OneAtmosphere + 100f;
            float moles = pressure / (world.Config.PressurePerMoleKelvin * ColdTemperature);
            simulation.AddGasToVoxel(chunk, voxel, 0, moles, ColdTemperature);
        }

        simulation.SleepChunk(chunk);
    }

    private static AtmosChunkHandle CreateChunkAtOneAtmosphere(
        AtmosWorld world, AtmosSimulation simulation, Int3 position, float temperature)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        float moles = OneAtmosphere / (world.Config.PressurePerMoleKelvin * temperature);
        for (ushort voxel = 0; voxel < Width * Height * Depth; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, 0, moles, temperature);

        return chunk;
    }
}