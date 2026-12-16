using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     The Euler stage on voxels with occupied volume: primitives from each voxel's gas volume, the time step of a tube
///     with a small gas volume, the static-chunk test, and a pressure wave across a chunk face.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EulerGasVolumeTests
{
    [TearDown]
    public void RestoreSwitches()
    {
        EulerFlowSolver.SkipStaticChunks = true;
    }

    private const int Size = 4;
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;

    /// <summary>
    ///     Half the gas volume with half the moles has the room's pressure bit for bit and the room's concentration,
    ///     so the chunk is static and the stage skips it. A density or pressure from the configured volume would give
    ///     the voxel half the room's pressure, and the static test would fail.
    /// </summary>
    [Test]
    public void DeletedVoxelAtTheRoomPressure_IsSkippedAndSleeps()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        config.WithGasTransport(t => new(t) { SleepDelay = 0.25f, SleepEpsilon = 3.5f });
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, Size, out var chunk);
        Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature));
        ushort voxel = Index(1, 2, 1);
        simulation.SetVoxelGasVolume(chunk, voxel, 0.5f, GasVolumeMode.Delete);

        AtmosChunkSnapshot before = simulation.GetChunkSnapshot(chunk);
        Assert.That(
            BitConverter.SingleToInt32Bits(before.TotalPressure[voxel]),
            Is.EqualTo(BitConverter.SingleToInt32Bits(before.TotalPressure[0])),
            "the deleted voxel keeps the room pressure");

        simulation.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Zero, "no chunk is swept");
            Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "the chunk is static");
        });

        for (int tick = 0; tick < 20; tick++)
        {
            AssertSameGas(before, simulation.GetChunkSnapshot(chunk), $"tick {tick + 1}");
            for (int index = 0; index < before.Temperature.Length; index++)
                Assert.That(EulerSetup.Momentum(simulation, chunk, index), Is.EqualTo(Vector3.Zero), $"momentum at {index}");

            simulation.Tick();
        }

        Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.False, "the chunk sleeps");
    }

    [Test]
    public void CompressSqueezeHeldForAnInterval_SendsAWaveAndConservesMolesAndEnergy()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, 16, 1, 1, out var chunk);
        Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), 16, 1, 1);
        simulation.ChangeVoxelGasVolume(chunk, 8, 0, 0, -0.5f, GasVolumeMode.Compress);

        AtmosChunkSnapshot squeezed = simulation.GetChunkSnapshot(chunk);
        double moles = SimTestHelpers.TotalMoles(squeezed);
        double energy = SimTestHelpers.TotalEulerEnergy(config, squeezed);
        Assert.That(squeezed.TotalPressure[8], Is.GreaterThan(2.6f * Atmosphere), "the squeeze compresses the gas");

        simulation.Tick();

        AtmosChunkSnapshot after = simulation.GetChunkSnapshot(chunk);
        TestContext.Out.WriteLine(
            $"p[7..9] = {after.TotalPressure[7]:F1} {after.TotalPressure[8]:F1} {after.TotalPressure[9]:F1}, {simulation.GetLastFlowDiagnostics()}");

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0));
            Assert.That(after.TotalPressure[7], Is.GreaterThan(1.01f * Atmosphere), "the wave reaches -x");
            Assert.That(after.TotalPressure[9], Is.GreaterThan(1.01f * Atmosphere), "the wave reaches +x");
            Assert.That(after.TotalPressure[8], Is.LessThan(squeezed.TotalPressure[8]), "the squeezed voxel relaxes");
            Assert.That(SimTestHelpers.TotalMoles(after), Is.EqualTo(moles).Within(1e-5).Percent, "moles");
            Assert.That(SimTestHelpers.TotalEulerEnergy(config, after), Is.EqualTo(energy).Within(1e-4).Percent, "energy");
        });
    }

    /// <summary>
    ///     A squeeze that the stage never sees has no effect on the flow. The compression and the expansion are each
    ///     adiabatic, so the reset gives the first temperature back to float rounding.
    /// </summary>
    [Test]
    public void SqueezeAndResetInsideOneInterval_LeaveTheStateAndMomentum()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, Size, out var chunk, tickRate: 960);
        int interval = simulation.World.Solvers.Steps.Single(static step => step.Name == NumosStages.EulerFlow).Interval;
        Assert.That(interval, Is.GreaterThan(3), "the default schedule at 960 Hz");

        Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature));
        ushort voxel = Index(2, 1, 1);
        EulerSetup.SetMomentum(simulation, chunk, voxel, 0.25f, -0.125f, 0.5f);
        simulation.Tick();
        Assert.That(simulation.TickCount % interval, Is.Not.Zero, "no Euler step yet");

        AtmosChunkSnapshot before = simulation.GetChunkSnapshot(chunk);
        Vector3 momentum = EulerSetup.Momentum(simulation, chunk, voxel);
        simulation.ChangeVoxelGasVolume(chunk, voxel, -0.5f, GasVolumeMode.Compress);
        simulation.Tick();
        Assert.That(simulation.TickCount % interval, Is.Not.Zero, "no Euler step between the squeeze and the reset");
        simulation.ResetVoxelGasVolume(chunk, voxel, GasVolumeMode.Compress);

        AtmosChunkSnapshot after = simulation.GetChunkSnapshot(chunk);
        Assert.Multiple(() =>
        {
            Assert.That(EulerSetup.Momentum(simulation, chunk, voxel), Is.EqualTo(momentum), "momentum");
            Assert.That(simulation.GetVoxelGasVolume(chunk, voxel), Is.EqualTo(config.VoxelVolume), "gas volume");
            for (int index = 0; index < before.Temperature.Length; index++)
            {
                Assert.That(
                    SimTestHelpers.Moles(after, SimTestHelpers.EulerAirGasId, index),
                    Is.EqualTo(SimTestHelpers.Moles(before, SimTestHelpers.EulerAirGasId, index)),
                    $"moles at {index}");

                Assert.That(
                    after.Temperature[index],
                    Is.EqualTo(before.Temperature[index]).Within(1e-5).Percent,
                    $"temperature at {index}");

                Assert.That(
                    after.TotalPressure[index],
                    Is.EqualTo(before.TotalPressure[index]).Within(1e-5).Percent,
                    $"pressure at {index}");
            }
        });
    }

    /// <summary>
    ///     A cell with a quarter of the voxel volume has at most a quarter of each face open, so the Courant limit of a
    ///     full voxel holds for it, and the tube takes the substeps of the open tube. Faces at the full open area would
    ///     put the small cell at a Courant number of 2, and it could drain below zero. The pressure step speeds up the
    ///     signal inside the first substep, so the open tube itself ends that substep above the configured Courant
    ///     number. The bound is the open tube's.
    /// </summary>
    [Test]
    public void QuarterGasVolume_TakesTheSubstepsOfAnOpenTubeAndStaysBounded()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var open = CreateTube(config, out var openChunk);
        using var displaced = CreateTube(config, out var displacedChunk);
        displaced.SetVoxelGasVolume(displacedChunk, 7, 0, 0, 0.25f, GasVolumeMode.Delete);

        open.Tick();
        displaced.Tick();

        AtmosFlowDiagnostics openFlow = open.GetLastFlowDiagnostics();
        AtmosFlowDiagnostics displacedFlow = displaced.GetLastFlowDiagnostics();
        TestContext.Out.WriteLine($"open: {openFlow}");
        TestContext.Out.WriteLine($"displaced: {displacedFlow}");
        AtmosChunkSnapshot after = displaced.GetChunkSnapshot(displacedChunk);
        Assert.Multiple(() =>
        {
            Assert.That(displacedFlow.Substeps, Is.InRange(openFlow.Substeps - 1, openFlow.Substeps + 1), "substeps");
            Assert.That(
                displacedFlow.MaxCourantNumber,
                Is.LessThanOrEqualTo(1.05f * openFlow.MaxCourantNumber),
                "Courant number");

            Assert.That(displacedFlow.NonFiniteCellCount, Is.Zero);
            Assert.That(displacedFlow.NegativeMolesCount, Is.Zero);
            Assert.That(displacedFlow.NegativeInternalEnergyCount, Is.Zero);
            for (int x = 0; x < 16; x++)
            {
                float moles = SimTestHelpers.Moles(after, SimTestHelpers.EulerAirGasId, x);
                Assert.That(float.IsFinite(moles) && moles >= 0f, Is.True, $"moles at {x}: {moles}");
                Assert.That(float.IsFinite(after.TotalPressure[x]) && after.TotalPressure[x] >= 0f, Is.True, $"pressure at {x}");
                Assert.That(float.IsFinite(after.Temperature[x]) && after.Temperature[x] >= 0f, Is.True, $"temperature at {x}");
            }
        });
    }

    /// <summary>
    ///     The rows are 16 cells long, so the gather and the cell update take their vector paths, which load the gas
    ///     volumes per lane. The scalar paths must give the same bits.
    /// </summary>
    [Test]
    public void OccupiedRows_GiveTheSameBitsOnTheVectorAndScalarPaths()
    {
        Assume.That(EulerCellKernel.Enabled, Is.True, "the vector kernel needs vector hardware");
        ulong vector = RunOccupiedRows(vectorCells: true);
        ulong scalar = RunOccupiedRows(vectorCells: false);
        Assert.That(vector, Is.EqualTo(scalar));
    }

    /// <summary>
    ///     The occupied voxel matches the room in pressure, temperature, and moles bit for bit, and its gas volume is
    ///     one float step smaller. Its concentration is then about 6e-8 higher, inside the static tolerance, so the
    ///     chunk stays skipped.
    /// </summary>
    [Test]
    public void UniformChunkWithOneOccupiedVoxel_StaysSkipped()
    {
        var config = CreateTwinCoefficientConfig(out float gasVolume);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, Size, out var chunk);
        Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature));
        simulation.Tick();
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "the uniform chunk is skipped");

        ushort voxel = Index(1, 1, 2);
        OccupyWithoutChangingTheGas(simulation, chunk, [voxel], gasVolume);
        simulation.Tick();
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "the chunk with one occupied voxel is skipped");

        simulation.ResetVoxelGasVolume(chunk, voxel, GasVolumeMode.Compress);
        simulation.Tick();
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "the chunk is skipped after the reset");
    }

    /// <summary>
    ///     Each chunk is uniform inside. The gas volumes across the shared face differ by one float step, so the
    ///     concentrations differ by about 6e-8, inside the static tolerance of the face pass. Both chunks stay skipped.
    /// </summary>
    [Test]
    public void NeighbourWithOneStepLessGasVolume_KeepsBothChunksSkipped()
    {
        var config = CreateTwinCoefficientConfig(out float gasVolume);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, Size, out var left);
        var right = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        Fill(simulation, left, moles);
        Fill(simulation, right, moles);
        simulation.Tick();
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(2), "the uniform chunks are skipped");

        ushort[] all = Enumerable.Range(0, Size * Size * Size).Select(static index => (ushort)index).ToArray();
        OccupyWithoutChangingTheGas(simulation, right, all, gasVolume);
        simulation.Tick();
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(2), "the face differs in gas volume by one step");

        foreach (ushort voxel in all)
            simulation.ResetVoxelGasVolume(right, voxel, GasVolumeMode.Compress);

        simulation.Tick();
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(2), "the chunks are skipped after the reset");
    }

    /// <summary>
    ///     The host call wakes the neighbours of the squeezed voxel itself, so the sleeping case puts the neighbour
    ///     back to sleep after the call. The stage's pre-pass then has to wake it from the pressure across the face.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SqueezeInAChunkFaceVoxel_CrossesIntoTheNeighbour(bool neighbourAsleep)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, Size, out var source);
        var target = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        Fill(simulation, source, moles);
        Fill(simulation, target, moles);
        simulation.ChangeVoxelGasVolume(source, Size - 1, 1, 1, -0.5f, GasVolumeMode.Compress);
        if (neighbourAsleep)
        {
            simulation.SleepChunk(target);
            Assert.That(simulation.GetChunkSnapshot(target).IsAwake, Is.False);
        }

        double targetMoles = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(target));
        double totalMoles = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(source), simulation.GetChunkSnapshot(target));
        simulation.Tick();

        AtmosChunkSnapshot after = simulation.GetChunkSnapshot(target);
        TestContext.Out.WriteLine($"target: {targetMoles:F5} -> {SimTestHelpers.TotalMoles(after):F5} mol");
        Assert.Multiple(() =>
        {
            Assert.That(after.IsAwake, Is.True, "the neighbour is awake");
            Assert.That(SimTestHelpers.TotalMoles(after), Is.GreaterThan(targetMoles + 0.01d), "gas crosses the face");
            Assert.That(
                SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(source), after),
                Is.EqualTo(totalMoles).Within(1e-4).Percent,
                "moles");
        });
    }

    /// <summary>
    ///     Both chunks hold the same mixture at the same pressure, and every voxel of the right chunk has half the gas
    ///     volume. The concentrations match across the face, so diffusion moves nothing. Diffusion from the configured
    ///     volume would send half as much from the right side, and gas would drift into it.
    /// </summary>
    [Test]
    public void EqualConcentrationsAcrossAFaceOfUnequalVolumes_DiffuseNothing()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
            config.GasRegistry.SetTransport(gasId, 0.5f);

        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, Size, out var left);
        var right = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        foreach (AtmosChunkHandle chunk in new[] { left, right })
        {
            for (int index = 0; index < Size * Size * Size; index++)
            {
                simulation.AddGasToVoxel(chunk, (ushort)index, SimTestHelpers.EulerAirGasName, 0.75f * moles, Temperature);
                simulation.AddGasToVoxel(chunk, (ushort)index, SimTestHelpers.EulerUnitGasName, 0.25f * moles, Temperature);
            }
        }

        for (int index = 0; index < Size * Size * Size; index++)
            simulation.SetVoxelGasVolume(right, (ushort)index, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);

        AtmosChunkSnapshot[] before = [simulation.GetChunkSnapshot(left), simulation.GetChunkSnapshot(right)];
        for (int tick = 0; tick < 20; tick++)
            simulation.Tick();

        AtmosChunkSnapshot[] after = [simulation.GetChunkSnapshot(left), simulation.GetChunkSnapshot(right)];
        Assert.Multiple(() =>
        {
            for (int side = 0; side < 2; side++)
            {
                foreach (int gasId in new[] { SimTestHelpers.EulerAirGasId, SimTestHelpers.EulerUnitGasId })
                {
                    for (int index = 0; index < Size * Size * Size; index++)
                    {
                        Assert.That(
                            SimTestHelpers.Moles(after[side], gasId, index),
                            Is.EqualTo(SimTestHelpers.Moles(before[side], gasId, index)).Within(1e-5).Percent,
                            $"gas {gasId} at {index} of chunk {side}");
                    }
                }
            }
        });
    }

    /// <summary>
    ///     A 1.5 m³ tank fills 0.75 of two voxels side by side and crosses a room at 2 m/s, one voxel per 480 ticks at
    ///     960 Hz, with Euler flow between the moves. Each move hands the gas that no longer fits in the entered voxel to
    ///     the voxel the tank leaves, so the room's gas volume never changes and no voxel compresses. The tank is placed
    ///     under Delete, so the room starts uniform. The room stays static, so the stage skips it. The run measured a
    ///     largest change of 0 K and 0.008 Pa, one float step of pressure. The bounds leave room for rounding only.
    /// </summary>
    [Test]
    public void TankMovedAcrossARoomAtTwoMetresPerSecond_KeepsEveryTemperature()
    {
        const int width = 16;
        const int height = 4;
        const int depth = 4;
        const float share = 0.75f;
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, width, height, depth, out var chunk, tickRate: 960);
        Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), width, height, depth);
        int[] rows = [1, 2];
        foreach (int y in rows)
            simulation.ChangeVoxelGasVolume(chunk, 2, y, 1, -share, GasVolumeMode.Delete);

        AtmosChunkSnapshot start = simulation.GetChunkSnapshot(chunk);
        double moles = SimTestHelpers.TotalMoles(start);
        float largestTemperatureChange = 0f;
        float largestPressureChange = 0f;
        for (int x = 2; x < width - 2; x++)
        {
            foreach (int y in rows)
            {
                float moved = simulation.MoveVoxelOccupiedVolume(chunk, x, y, 1, chunk, x + 1, y, 1, share);
                Assert.That(moved, Is.EqualTo(share), $"move from x = {x}");
            }

            for (int tick = 0; tick < 480; tick++)
            {
                simulation.Tick();
                AtmosChunkSnapshot now = simulation.GetChunkSnapshot(chunk);
                for (int index = 0; index < now.Temperature.Length; index++)
                {
                    largestTemperatureChange = MathF.Max(largestTemperatureChange, MathF.Abs(now.Temperature[index] - Temperature));
                    largestPressureChange = MathF.Max(
                        largestPressureChange,
                        MathF.Abs(now.TotalPressure[index] - start.TotalPressure[0]));
                }
            }
        }

        AtmosChunkSnapshot end = simulation.GetChunkSnapshot(chunk);
        TestContext.Out.WriteLine($"largest change {largestTemperatureChange:G3} K, {largestPressureChange:G3} Pa");
        Assert.Multiple(() =>
        {
            Assert.That(largestTemperatureChange, Is.LessThan(1e-3f));
            Assert.That(largestPressureChange, Is.LessThan(0.1f));
            Assert.That(SimTestHelpers.TotalMoles(end), Is.EqualTo(moles).Within(moles * 1e-6));
            Assert.That(simulation.GetVoxelGasVolume(chunk, width - 2, 1, 1), Is.EqualTo(1f - share));
            Assert.That(simulation.GetVoxelGasVolume(chunk, 2, 1, 1), Is.EqualTo(1f));
        });
    }

    /// <summary>
    ///     Gets an Euler configuration whose voxel volume <c>V</c> divides <c>R</c> to the same float as the next
    ///     smaller float does. A voxel with that smaller gas volume then keeps the bits of its pressure.
    /// </summary>
    private static AtmosConfig CreateTwinCoefficientConfig(out float gasVolume)
    {
        const float r = AtmosPhysicalConstants.MolarGasConstant;
        float volume = 1f;
        for (int step = 0; step < 256; step++)
        {
            // Below 1 m³ the float spacing is half as wide, so R / V moves by about half an ulp per step.
            volume = MathF.BitDecrement(volume);
            gasVolume = MathF.BitDecrement(volume);
            if (BitConverter.SingleToInt32Bits(r / volume) != BitConverter.SingleToInt32Bits(r / gasVolume))
                continue;

            var config = SimTestHelpers.CreateEulerConfig();
            config.VoxelVolume = volume;
            return config;
        }

        throw new InvalidOperationException("No voxel volume near 1 m³ shares R / V with its next smaller float.");
    }

    /// <summary>
    ///     Gives the voxels the gas volume with <see cref="GasVolumeMode.Compress" /> and checks that no bit of
    ///     pressure, temperature, or moles changed.
    /// </summary>
    private static void OccupyWithoutChangingTheGas(
        AtmosSimulation simulation, AtmosChunkHandle chunk, ushort[] voxels, float gasVolume)
    {
        AtmosChunkSnapshot before = simulation.GetChunkSnapshot(chunk);
        foreach (ushort voxel in voxels)
            simulation.SetVoxelGasVolume(chunk, voxel, gasVolume, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetVoxelGasVolume(chunk, voxels[0]), Is.EqualTo(gasVolume), "gas volume");
            Assert.That(SameGas(before, simulation.GetChunkSnapshot(chunk)), Is.True, "the gas keeps its bits");
        });
    }

    private static bool SameGas(AtmosChunkSnapshot expected, AtmosChunkSnapshot actual)
    {
        for (int index = 0; index < expected.Temperature.Length; index++)
        {
            if (BitConverter.SingleToInt32Bits(expected.TotalPressure[index]) !=
                BitConverter.SingleToInt32Bits(actual.TotalPressure[index]) ||
                BitConverter.SingleToInt32Bits(expected.Temperature[index]) !=
                BitConverter.SingleToInt32Bits(actual.Temperature[index]) ||
                BitConverter.SingleToInt32Bits(SimTestHelpers.Moles(expected, SimTestHelpers.EulerAirGasId, index)) !=
                BitConverter.SingleToInt32Bits(SimTestHelpers.Moles(actual, SimTestHelpers.EulerAirGasId, index)))
                return false;
        }

        return true;
    }

    private static void AssertSameGas(AtmosChunkSnapshot expected, AtmosChunkSnapshot actual, string message)
    {
        Assert.That(SameGas(expected, actual), Is.True, $"{message}: the gas changed");
    }

    private static ulong RunOccupiedRows(bool vectorCells)
    {
        bool saved = EulerCellKernel.Enabled;
        EulerCellKernel.Enabled = vectorCells;
        try
        {
            var config = SimTestHelpers.CreateEulerConfig();
            using var simulation = SimTestHelpers.CreateEulerSimulation(config, 16, 4, 2, out var chunk);
            Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), 16, 4, 2);
            simulation.ChangeVoxelGasVolume(chunk, 5, 1, 0, -0.5f, GasVolumeMode.Compress);
            simulation.SetVoxelGasVolume(chunk, 11, 2, 1, 0.3f, GasVolumeMode.Delete);
            simulation.SetVoxelGasVolume(chunk, 2, 3, 1, 0.7f, GasVolumeMode.Compress);
            for (int tick = 0; tick < 3; tick++)
                simulation.Tick();

            return EulerCrossChunkTests.Digest(simulation.GetChunkSnapshot(chunk));
        }
        finally
        {
            EulerCellKernel.Enabled = saved;
        }
    }

    // A 16-cell tube with a 2:1 pressure step, so the step makes the signal speed and the substep count.
    private static AtmosSimulation CreateTube(AtmosConfig config, out AtmosChunkHandle chunk)
    {
        var simulation = SimTestHelpers.CreateEulerSimulation(config, 16, 1, 1, out chunk);
        float low = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int x = 0; x < 16; x++)
            simulation.AddGasToVoxel(chunk, x, 0, 0, SimTestHelpers.EulerAirGasName, x < 4 ? 2f * low : low, Temperature);

        return simulation;
    }

    private static void Fill(AtmosSimulation simulation, AtmosChunkHandle chunk, float moles)
    {
        Fill(simulation, chunk, moles, Size, Size, Size);
    }

    private static void Fill(
        AtmosSimulation simulation, AtmosChunkHandle chunk, float moles, int width, int height, int depth)
    {
        for (int z = 0; z < depth; z++)
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, SimTestHelpers.EulerAirGasName, moles, Temperature);
    }

    private static ushort Index(int x, int y, int z)
    {
        return (ushort)SimTestHelpers.Index(x, y, z, Size, Size);
    }
}