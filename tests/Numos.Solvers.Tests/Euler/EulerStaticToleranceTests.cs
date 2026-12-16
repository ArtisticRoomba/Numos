using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     The static test compares each cell with the reference voxel to within
///     <see cref="EulerStaticChunk.RelativeTolerance" />. A skip then equals a sweep only to within a few τ, and rooms
///     with float noise or occupied voxels skip too.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EulerStaticToleranceTests
{
    [TearDown]
    public void RestoreSwitches()
    {
        EulerFlowSolver.SkipStaticChunks = true;
    }

    private const float Tau = EulerStaticChunk.RelativeTolerance;
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;
    private const int LightGasId = 2;
    private const int HeavyGasId = 3;
    private const int FlatSize = 16;
    private const int FlatGridSize = 6;
    private static readonly Int3 Block = new(5, 2, 2);

    /// <summary>
    ///     One voxel of a two-gas chunk is shifted by a multiple of τ in one quantity. Pressure is <c>c·R·T</c>, so a
    ///     shift of the pressure alone moves the concentrations or the temperature too. The pressure and temperature
    ///     cases go to 4/3 τ, where the other two quantities stay at 2/3 τ. Voxel 5 is in the vector loop and voxel
    ///     18 in the scalar tail.
    /// </summary>
    [Test]
    public void OneShiftedQuantity_PassesAtHalfTauAndFailsBeyondTau(
        [Values("concentration", "pressure", "temperature")]
        string quantity, [Values(-1, 1)] int sign,
        [Values(false, true)] bool beyond, [Values(5, 18)] int voxel)
    {
        double shift = sign * (beyond ? quantity == "concentration" ? 2.0 : 4.0 / 3.0 : 0.5);
        (double air, double unit, double temperature) = quantity switch
        {
            "concentration" => (shift, -shift, 0.0),
            "pressure" => (shift / 2, shift / 2, shift / 2),
            _ => (-shift / 2, -shift / 2, shift)
        };

        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, Block);
        var chunk = world.AddChunk(default);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature) / 2f;
        for (ushort index = 0; index < Block.X * Block.Y * Block.Z; index++)
        {
            bool shifted = index == voxel;
            world.Simulation.AddGasToVoxel(
                chunk,
                index,
                SimTestHelpers.EulerAirGasId,
                shifted ? Shift(moles, air) : moles,
                Temperature);

            world.Simulation.AddGasToVoxel(
                chunk,
                index,
                SimTestHelpers.EulerUnitGasId,
                shifted ? Shift(moles, unit) : moles,
                Temperature);

            if (shifted)
                world.Simulation.SetVoxelTemperature(chunk, index, Shift(Temperature, temperature));
        }

        AtmosChunkSnapshot snapshot = world.Simulation.GetChunkSnapshot(chunk);
        double pressureShift = Deviation(snapshot.TotalPressure, voxel);
        double temperatureShift = Deviation(snapshot.Temperature, voxel);
        double concentrationShift = Math.Max(
            Deviation(snapshot, SimTestHelpers.EulerAirGasId, voxel),
            Deviation(snapshot, SimTestHelpers.EulerUnitGasId, voxel));

        double tested = quantity switch
        {
            "concentration" => concentrationShift,
            "pressure" => pressureShift,
            _ => temperatureShift
        };

        Assert.Multiple(() =>
        {
            Assert.That(tested > Tau, Is.EqualTo(beyond), $"the {quantity} shift is {tested / Tau:F2} τ");
            if (quantity != "concentration")
                Assert.That(concentrationShift, Is.LessThan(Tau), "concentration shift");

            if (quantity != "pressure")
                Assert.That(pressureShift, Is.LessThan(Tau), "pressure shift");

            if (quantity != "temperature")
                Assert.That(temperatureShift, Is.LessThan(Tau), "temperature shift");
        });

        Assert.That(IsStatic(world, default, out _, out _), Is.EqualTo(!beyond));
    }

    /// <summary>
    ///     The reference voxel holds none of the second gas. A trace of it anywhere else fails, however small, so the
    ///     skip never hides a gas the sweep would spread.
    /// </summary>
    [Test]
    public void TraceOfAGasTheReferenceLacks_IsNotStatic()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, Block);
        var chunk = world.AddChunk(default);
        FillAir(world.Simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature));
        Assert.That(IsStatic(world, default, out _, out _), Is.True, "static before the trace");
        world.Simulation.AddGasToVoxel(chunk, 7, SimTestHelpers.EulerUnitGasId, 1e-30f, Temperature);

        AtmosChunkSnapshot snapshot = world.Simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(
                BitConverter.SingleToInt32Bits(SimTestHelpers.Moles(snapshot, SimTestHelpers.EulerUnitGasId, 0)),
                Is.Zero,
                "the reference holds +0");

            Assert.That(SimTestHelpers.Moles(snapshot, SimTestHelpers.EulerUnitGasId, 7), Is.EqualTo(1e-30f));
        });

        Assert.That(IsStatic(world, default, out _, out _), Is.False);
    }

    /// <summary>
    ///     A voxel with half the gas volume has the room's concentration but half its moles. At 1.5 times the trace
    ///     limit per full voxel, the small voxel falls below it, and a sweep would treat it as empty. The test checks
    ///     each voxel, not only the reference.
    /// </summary>
    [TestCase(1.5f, false)]
    [TestCase(3f, true)]
    public void SmallVoxelBelowTheTraceLimit_IsNotStatic(float tracesPerVoxel, bool expected)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, Block);
        var chunk = world.AddChunk(default);
        FillAir(world.Simulation, chunk, tracesPerVoxel * TransportSchedule.MinimumTrackedMoles);
        world.Simulation.SetVoxelGasVolume(chunk, 6, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);

        Assert.That(IsStatic(world, default, out _, out _), Is.EqualTo(expected));
    }

    /// <summary>
    ///     An exactly uniform chunk reports the speed of its reference voxel bit for bit, so its skip gives the shared
    ///     time step of a sweep. A second call reuses the stored pass, and a call without it scans again. All three
    ///     give the same bits.
    /// </summary>
    [Test]
    public void ExactlyUniformChunk_ReportsTheReferenceSpeed()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, Block);
        var chunk = world.AddChunk(default);
        FillAir(world.Simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature));

        (float speed, float stored, float reference, float largest) = ScanTwice(world);
        bool rescanned = IsStatic(world, default, out float rescan, out _);
        Assert.Multiple(() =>
        {
            Assert.That(rescanned, Is.True, "static");
            Assert.That(Bits(speed), Is.EqualTo(Bits(reference)));
            Assert.That(Bits(largest), Is.EqualTo(Bits(reference)));
            Assert.That(Bits(stored), Is.EqualTo(Bits(speed)));
            Assert.That(Bits(rescan), Is.EqualTo(Bits(speed)));
        });
    }

    /// <summary>
    ///     A chunk of air, a light monatomic gas, and a heavy polyatomic gas, where each voxel's concentrations and
    ///     temperature are shifted by up to 0.45 τ. The chunk reports the reference speed times
    ///     <see cref="EulerStaticChunk.SignalSpeedMargin" />, and that must not be less than the speed of any voxel.
    ///     A smaller speed would give the skipped chunk a longer time step than a sweep of it allows.
    /// </summary>
    [Test]
    public void NoisyMixedChunk_ReportsTheMarginAboveEveryVoxel()
    {
        var config = CreateMixedConfig();
        using var world = new EulerTestWorld(config, Block);
        var chunk = world.AddChunk(default);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature) / 3f;
        var random = new Random(17);
        for (ushort index = 0; index < Block.X * Block.Y * Block.Z; index++)
        {
            foreach (int gasId in new[] { SimTestHelpers.EulerAirGasId, LightGasId, HeavyGasId })
            {
                double shift = index == 0 ? 0d : 0.9 * random.NextDouble() - 0.45;
                world.Simulation.AddGasToVoxel(chunk, index, gasId, Shift(moles, shift), Temperature);
            }

            if (index != 0)
            {
                world.Simulation.SetVoxelTemperature(chunk, index, Shift(Temperature, 0.9 * random.NextDouble() - 0.45));
            }
        }

        (float speed, float stored, float reference, float largest) = ScanTwice(world);
        bool rescanned = IsStatic(world, default, out float rescan, out _);
        TestContext.Out.WriteLine($"largest speed: reference + {((double)largest / reference - 1d) / Tau:F3} τ");
        Assert.Multiple(() =>
        {
            Assert.That(rescanned, Is.True, "static");
            Assert.That(largest, Is.Not.EqualTo(reference), "the voxels differ in speed");
            Assert.That(Bits(speed), Is.EqualTo(Bits(reference * EulerStaticChunk.SignalSpeedMargin)));
            Assert.That(speed, Is.GreaterThanOrEqualTo(largest));
            Assert.That(Bits(stored), Is.EqualTo(Bits(speed)));
            Assert.That(Bits(rescan), Is.EqualTo(Bits(speed)));
        });
    }

    /// <summary>
    ///     One voxel holds 0.9 τ more of the light gas and 0.9 τ less of the heavy gas, and it is 0.8 τ hotter.
    ///     The two gases have equal moles, so its pressure moves with the temperature and stays within τ. That raises
    ///     its speed above the reference about as far as the tolerances allow. The reported speed must still bound it.
    /// </summary>
    [Test]
    public void FastestVoxelTheToleranceAllows_StaysBelowTheMargin()
    {
        const ushort fast = 13;
        var config = CreateMixedConfig();
        using var world = new EulerTestWorld(config, Block);
        var chunk = world.AddChunk(default);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature) / 2f;
        for (ushort index = 0; index < Block.X * Block.Y * Block.Z; index++)
        {
            bool shifted = index == fast;
            world.Simulation.AddGasToVoxel(chunk, index, LightGasId, shifted ? Shift(moles, 0.9) : moles, Temperature);
            world.Simulation.AddGasToVoxel(chunk, index, HeavyGasId, shifted ? Shift(moles, -0.9) : moles, Temperature);
            if (shifted)
                world.Simulation.SetVoxelTemperature(chunk, index, Shift(Temperature, 0.8));
        }

        AtmosChunkSnapshot snapshot = world.Simulation.GetChunkSnapshot(chunk);
        TestContext.Out.WriteLine(
            $"shifts: p {Deviation(snapshot.TotalPressure, fast) / Tau:F3} τ, " +
            $"T {Deviation(snapshot.Temperature, fast) / Tau:F3} τ, " +
            $"light {Deviation(snapshot, LightGasId, fast) / Tau:F3} τ, " +
            $"heavy {Deviation(snapshot, HeavyGasId, fast) / Tau:F3} τ");

        (float speed, _, float reference, float largest) = ScanTwice(world);
        double margin = ((double)largest / reference - 1d) / Tau;
        TestContext.Out.WriteLine($"fastest voxel: reference + {margin:F3} τ");
        Assert.Multiple(() =>
        {
            Assert.That(margin, Is.GreaterThan(0.5), "the shifted voxel is faster than the reference");
            Assert.That(speed, Is.GreaterThanOrEqualTo(largest));
        });
    }

    /// <summary>
    ///     Every voxel of the right chunk holds half the gas volume and half the moles. The face pass must divide each
    ///     cell's moles by its own gas volume, or the face would read half the concentration. One face cell then
    ///     gets extra gas: 0.5 τ passes and 2 τ fails.
    /// </summary>
    [TestCase(0.0, true)]
    [TestCase(0.5, true)]
    [TestCase(2.0, false)]
    public void OccupiedNeighbour_MatchesByConcentration(double extra, bool expected)
    {
        const int size = 4;
        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, new Int3(size, size, size));
        var left = world.AddChunk(default);
        var right = world.AddChunk(Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        FillAir(world.Simulation, left, moles);
        FillAir(world.Simulation, right, moles);
        for (ushort index = 0; index < size * size * size; index++)
            world.Simulation.SetVoxelGasVolume(right, index, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);

        ushort faceCell = (ushort)SimTestHelpers.Index(0, 1, 2, size, size);
        float held = SimTestHelpers.Moles(world.Simulation.GetChunkSnapshot(right), SimTestHelpers.EulerAirGasId, faceCell);
        if (extra > 0)
        {
            world.Simulation.AddGasToVoxel(right, faceCell, SimTestHelpers.EulerAirGasId, (float)(held * extra * Tau), Temperature);
        }

        Assert.That(IsStatic(world, default, out _, out _), Is.EqualTo(expected));
    }

    /// <summary>
    ///     The right chunk holds the concentration of the left one, and one of its face cells has half the gas volume.
    ///     At 1.5 times the trace limit per full voxel, that face cell is trace, so a sweep would treat it as empty.
    /// </summary>
    [TestCase(1.5f, false)]
    [TestCase(3f, true)]
    public void OccupiedNeighbourWithATraceFaceCell_IsNotStatic(float tracesPerVoxel, bool expected)
    {
        const int size = 4;
        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, new Int3(size, size, size));
        var left = world.AddChunk(default);
        var right = world.AddChunk(Int3.PosX);
        float moles = tracesPerVoxel * TransportSchedule.MinimumTrackedMoles;
        FillAir(world.Simulation, left, moles);
        FillAir(world.Simulation, right, moles);
        ushort faceCell = (ushort)SimTestHelpers.Index(0, 1, 2, size, size);
        world.Simulation.SetVoxelGasVolume(right, faceCell, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);

        Assert.That(IsStatic(world, default, out _, out _), Is.EqualTo(expected));
    }

    /// <summary>
    ///     Every voxel of the left chunk has twice the voxel volume and the right chunk has no occupied volume. At the
    ///     same concentration, each right cell holds half the moles of the reference. At 0.75 times the trace limit,
    ///     the right face cells are trace where the reference is not. The face pass skipped the trace test when only
    ///     the chunk under test had occupied volume, so it called this chunk static.
    /// </summary>
    [TestCase(0.75f, false)]
    [TestCase(1.5f, true)]
    public void EnlargedChunkNextToATraceNeighbour_IsNotStatic(float tracesPerNeighbourVoxel, bool expected)
    {
        const int size = 4;
        var config = SimTestHelpers.CreateEulerConfig();
        using var world = new EulerTestWorld(config, new Int3(size, size, size));
        var left = world.AddChunk(default);
        var right = world.AddChunk(Int3.PosX);
        for (ushort index = 0; index < size * size * size; index++)
            world.Simulation.SetVoxelGasVolume(left, index, 2f * config.VoxelVolume, GasVolumeMode.Delete);

        float moles = tracesPerNeighbourVoxel * TransportSchedule.MinimumTrackedMoles;
        FillAir(world.Simulation, left, 2f * moles);
        FillAir(world.Simulation, right, moles);

        Assert.That(IsStatic(world, default, out _, out _), Is.EqualTo(expected));
    }

    /// <summary>
    ///     The flat grid of <see cref="EulerStaticChunkTests" />, with up to three float steps of noise in the moles
    ///     of each voxel. The noisy rooms are static, so the skipping copy leaves them alone where the sweeping copy
    ///     moves gas by a fraction of τ. The copies must take the same substeps and stay within a few τ.
    /// </summary>
    [TestCase(SimTestHelpers.PinnedTickRate)]
    [TestCase(960)]
    public void NoisyRooms_SkipAndSweepAgreeWithinAFewTau(int tickRate)
    {
        using var skipping = CreateNoisyGrid(tickRate);
        using var sweeping = CreateNoisyGrid(tickRate);
        AtmosChunkHandle[] chunks = skipping.GetChunkHandles();
        int skipped = 0;
        double largest = 0d;
        for (int tick = 1; tick <= 3 * tickRate / 10; tick++)
        {
            EulerFlowSolver.SkipStaticChunks = true;
            EulerFlowSolver.LastSkippedCount = 0;
            skipping.Tick();
            skipped += EulerFlowSolver.LastSkippedCount;
            EulerFlowSolver.SkipStaticChunks = false;
            sweeping.Tick();
            Assert.That(
                skipping.GetLastFlowDiagnostics().Substeps,
                Is.EqualTo(sweeping.GetLastFlowDiagnostics().Substeps),
                $"substeps, tick {tick}");

            foreach (var chunk in chunks)
            {
                AtmosChunkSnapshot skip = skipping.GetChunkSnapshot(chunk);
                AtmosChunkSnapshot sweep = sweeping.GetChunkSnapshot(chunk);
                for (int index = 0; index < skip.TotalPressure.Length; index++)
                {
                    largest = Math.Max(largest, Relative(skip.TotalPressure[index], sweep.TotalPressure[index]));
                    largest = Math.Max(largest, Relative(skip.Temperature[index], sweep.Temperature[index]));
                    largest = Math.Max(
                        largest,
                        Relative(
                            SimTestHelpers.Moles(skip, SimTestHelpers.EulerAirGasId, index),
                            SimTestHelpers.Moles(sweep, SimTestHelpers.EulerAirGasId, index)));
                }
            }
        }

        TestContext.Out.WriteLine($"skipped: {skipped}, largest difference: {largest / Tau:F3} τ");
        Assert.Multiple(() =>
        {
            Assert.That(skipped, Is.GreaterThan(0), "the noisy rooms are skipped");
            Assert.That(largest, Is.LessThan(4 * Tau), "skip and sweep differ by a few τ at most");
        });
    }

    /// <summary>
    ///     A chunk at rest whose pressures span about 0.5 τ scores about 5e-5 percent. At the default
    ///     <see cref="GasTransportConfig.SleepEpsilon" /> it falls asleep on the schedule of a uniform chunk. With a
    ///     sleep threshold below its score, it stays awake and skipped. An exactly uniform chunk scores 0 and sleeps
    ///     under the same threshold.
    /// </summary>
    [TestCase(true, 3.5f, true)]
    [TestCase(true, 1e-5f, false)]
    [TestCase(false, 1e-5f, true)]
    public void SkippedChunk_SleepsByItsPressureSpread(bool noisy, float sleepEpsilon, bool sleeps)
    {
        const int size = 4;
        const int sleepDelayTicks = 5;
        var config = CreateConfig(48);
        config.WithGasTransport(t => new(t) { SleepDelay = 0.25f, SleepEpsilon = sleepEpsilon });
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, size, size, size, out var chunk);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (ushort index = 0; index < size * size * size; index++)
        {
            float each = noisy && index == 21 ? Shift(moles, 0.5) : moles;
            simulation.AddGasToVoxel(chunk, index, SimTestHelpers.EulerAirGasId, each, Temperature);
        }

        float[] pressures = simulation.GetChunkSnapshot(chunk).TotalPressure;
        Assert.That(pressures.Distinct().Count(), Is.EqualTo(noisy ? 2 : 1), "pressures in the chunk");
        for (int tick = 1; tick <= sleepDelayTicks; tick++)
        {
            simulation.Tick();
            Assert.Multiple(() =>
            {
                Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), $"skipped on tick {tick}");
                Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.True, $"awake on tick {tick}");
            });
        }

        simulation.Tick();
        Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.EqualTo(!sleeps), "awake after the delay");
        if (sleeps)
            return;

        for (int tick = 0; tick < 20; tick++)
            simulation.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.True, "awake after 20 more ticks");
            Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "still skipped");
        });
    }

    /// <summary>
    ///     The static test keeps its passes between calls, and a restore drops them. A copy restored mid-run must
    ///     still follow the uninterrupted copy bit for bit.
    /// </summary>
    [Test]
    public void RestoreMidRun_FollowsTheUninterruptedRunBitwise()
    {
        using var reference = CreateNoisyGrid(960);
        using var restored = CreateNoisyGrid(960);
        int skipped = 0;
        for (int tick = 0; tick < 40; tick++)
        {
            reference.Tick();
            restored.Tick();
        }

        var checkpoint = restored.World.CaptureCheckpoint();
        for (int tick = 0; tick < 20; tick++)
            restored.Tick();

        restored.World.RestoreCheckpoint(checkpoint);
        Assert.That(restored.World.ComputeStateHash(), Is.EqualTo(reference.World.ComputeStateHash()), "restored");
        for (int tick = 1; tick <= 60; tick++)
        {
            EulerFlowSolver.LastSkippedCount = 0;
            reference.Tick();
            skipped += EulerFlowSolver.LastSkippedCount;
            restored.Tick();
            Assert.That(restored.World.ComputeStateHash(), Is.EqualTo(reference.World.ComputeStateHash()), $"tick {tick}");
        }

        Assert.That(skipped, Is.GreaterThan(0), "the run skipped nothing");
    }

    /// <summary>
    ///     A room with furniture placed under <see cref="GasVolumeMode.Delete" /> keeps its concentration in every
    ///     voxel, so it is skipped from the first tick.
    /// </summary>
    [Test]
    public void FurnishedRoom_IsSkipped()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, 8, 8, 4, out var chunk);
        FillAir(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), 8 * 8 * 4);
        float[] shares = [0.3f, 0.6f, 0.9f, 0.45f];
        for (int index = 0; index < shares.Length; index++)
        {
            simulation.SetVoxelGasVolume(chunk, 1 + 2 * index, 3, 1, shares[index] * config.VoxelVolume, GasVolumeMode.Delete);
        }

        simulation.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "skipped");
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Zero, "no chunk is swept");
        });
    }

    /// <summary>
    ///     A tank dragged across a room hands the gas it displaces to the voxel it leaves, so the room keeps its
    ///     concentration and the chunk is skipped between the moves.
    /// </summary>
    [Test]
    public void DraggedTank_IsSkippedBetweenTheMoves()
    {
        const int width = 16;
        const float share = 0.75f;
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, width, 4, 4, out var chunk, tickRate: 960);
        FillAir(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), width * 4 * 4);
        int[] rows = [1, 2];
        foreach (int y in rows)
            simulation.ChangeVoxelGasVolume(chunk, 2, y, 1, -share, GasVolumeMode.Delete);

        int calls = 0;
        int skippedCalls = 0;
        for (int x = 2; x < 5; x++)
        {
            foreach (int y in rows)
                simulation.MoveVoxelOccupiedVolume(chunk, x, y, 1, chunk, x + 1, y, 1, share);

            for (int tick = 0; tick < 64; tick++)
            {
                EulerFlowSolver.LastSkippedCount = -1;
                simulation.Tick();
                if (EulerFlowSolver.LastSkippedCount < 0)
                    continue;

                calls++;
                skippedCalls += EulerFlowSolver.LastSkippedCount;
            }
        }

        TestContext.Out.WriteLine($"euler-flow calls: {calls}, skipped: {skippedCalls}");
        Assert.That(skippedCalls, Is.GreaterThan(0));
    }

    private static bool IsStatic(EulerTestWorld world, Int3 position, out float signalSpeed, out float spread)
    {
        var interior = new EulerStaticChunk.InteriorPass();
        bool result = false;
        float speed = 0f;
        float score = 0f;
        world.Run(context => result = EulerStaticChunk.IsStatic(
            EulerTestWorld.Chunk(context, position),
            context,
            ref interior,
            out speed,
            out score));

        signalSpeed = speed;
        spread = score;
        return result;
    }

    /// <summary>
    ///     Runs the static test on chunk 0 twice with one stored pass, and gets the rest speed of each air voxel.
    /// </summary>
    private static (float Speed, float Stored, float Reference, float Largest) ScanTwice(EulerTestWorld world)
    {
        var interior = new EulerStaticChunk.InteriorPass();
        bool first = false;
        bool second = false;
        float speed = 0f;
        float stored = 0f;
        float largest = 0f;
        float reference = 0f;
        world.Run(context =>
        {
            TransportChunk transport = EulerTestWorld.Chunk(context, default);
            first = EulerStaticChunk.IsStatic(transport, context, ref interior, out speed, out _);
            second = EulerStaticChunk.IsStatic(transport, context, ref interior, out stored, out _);
            AtmosSolverChunk view = transport.Solver;
            int[] order = new int[view.ColumnCount];
            EulerChunkWorkspace.GetGasOrder(in view, order);
            foreach (ushort voxel in view.ActiveAirIndices)
            {
                Assert.That(
                    EulerChunkWorkspace.TryGetRestSignalSpeed(in view, voxel, context.TickConfig, order, out float each),
                    Is.True);

                largest = MathF.Max(largest, each);
                if (voxel == 0)
                    reference = each;
            }
        });

        Assert.That(first && second, Is.True, "static");
        return (speed, stored, reference, largest);
    }

    /// <summary>
    ///     The Euler test configuration with a light monatomic gas and a heavy gas with many degrees of freedom. More
    ///     of the light gas and less of the heavy one lowers the mean molar mass and raises γ, so both raise the speed.
    /// </summary>
    private static AtmosConfig CreateMixedConfig()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        config.GasRegistry.Add(
            new GasProperties
            {
                Name = "Light",
                MolarMass = 0.004f,
                MolarHeatCapacityAtConstantVolume = 1.5f * AtmosPhysicalConstants.MolarGasConstant
            });

        config.GasRegistry.Add(
            new GasProperties
            {
                Name = "Heavy",
                MolarMass = 0.146f,
                MolarHeatCapacityAtConstantVolume = 10f * AtmosPhysicalConstants.MolarGasConstant
            });

        return config;
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }

    private static float Shift(float value, double tau)
    {
        return (float)(value * (1d + tau * Tau));
    }

    private static double Relative(float value, float reference)
    {
        return reference == 0f ? Math.Abs(value) : Math.Abs((double)value - reference) / Math.Abs(reference);
    }

    private static double Deviation(float[] values, int voxel)
    {
        return Relative(values[voxel], values[0]);
    }

    private static double Deviation(AtmosChunkSnapshot snapshot, int gasId, int voxel)
    {
        return Relative(SimTestHelpers.Moles(snapshot, gasId, voxel), SimTestHelpers.Moles(snapshot, gasId, 0));
    }

    private static void FillAir(AtmosSimulation simulation, AtmosChunkHandle chunk, float moles, int count = 0)
    {
        if (count == 0)
            count = simulation.GetChunkSnapshot(chunk).Temperature.Length;

        for (ushort index = 0; index < count; index++)
            simulation.AddGasToVoxel(chunk, index, SimTestHelpers.EulerAirGasId, moles, Temperature);
    }

    private static AtmosConfig CreateConfig(int substepCap)
    {
        var config = SimTestHelpers.CreateEulerConfig(
            new EulerFlowConfig { MaxSubstepsPerSecond = substepCap * 20, SettlePeriod = 0.05f });

        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
            config.GasRegistry.SetTransport(gasId, 0.02f);

        return config;
    }

    /// <summary>
    ///     A 6x6 grid of open 16x16x1 chunks of air, with a +50% pressure block in chunk (1, 1). Each voxel's moles
    ///     are 0 to 3 float steps above the ambient value, so no two neighbouring voxels need to share bits.
    /// </summary>
    private static AtmosSimulation CreateNoisyGrid(int tickRate)
    {
        var config = CreateConfig(16);
        var simulation = SimTestHelpers.CreateEulerSimulation(config, FlatSize, FlatSize, 1, out var first, tickRate: tickRate);
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int gridY = 0; gridY < FlatGridSize; gridY++)
        for (int gridX = 0; gridX < FlatGridSize; gridX++)
        {
            var position = new Int3(gridX, gridY, 0);
            var chunk = position == default ? first : SimTestHelpers.CreateOpenChunk(simulation, position);
            bool disturbed = gridX == 1 && gridY == 1;
            for (int y = 0; y < FlatSize; y++)
            for (int x = 0; x < FlatSize; x++)
            {
                float moles = disturbed && x is >= 4 and < 12 && y is >= 4 and < 12 ? 1.5f * ambient : ambient;
                for (int step = (7 * x + 13 * y + 3 * gridX + 5 * gridY) % 4; step > 0; step--)
                    moles = MathF.BitIncrement(moles);

                simulation.AddGasToVoxel(chunk, x, y, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);
            }
        }

        return simulation;
    }
}