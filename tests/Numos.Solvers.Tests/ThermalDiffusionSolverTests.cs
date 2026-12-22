using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Solvers.Transport;
using Numos.Testing;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class ThermalDiffusionSolverTests
{
    /// <summary>
    ///     <see cref="ThermalDiffusionSolver.Solve" /> picks between a parallel per-voxel gather and a fully sequential
    ///     scatter, based on <c>awakeChunkCount</c>. This test runs the same 4x4x4 block of voxels on each branch for
    ///     several runs. Temperatures and heat capacities span nine orders of magnitude in every direction, and one
    ///     interior solid voxel blocks its neighbors. The two chunks must end bit-identical on the stored temperature
    ///     and pressure. The gather's neighbor visitation order exists to reproduce the scatter form's floating-point
    ///     summation order.
    /// </summary>
    [Test]
    [NonParallelizable]
    public void Solve_ParallelGatherMatchesSequentialScatter()
    {
        using var workers = new AtmosWorkerCountScope(2);
        // A huge global cap keeps every edge's conductance at its own heat-capacity-derived equilibrium value
        // (TransportPhysics.LimitThermalConductance's MathF.Min). Otherwise every edge collapses to the same constant,
        // and summation order stops mattering.
        var config = new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 1e9f });

        // The loop below makes the values once, and BuildChunk replays them into both chunks. Calling BuildChunk twice
        // against a shared Random would give each chunk different starting conditions.
        var random = new Random(20260920);
        float[] initialTemperatures = new float[64];
        float[] initialMoles = new float[64];
        for (int i = 0; i < 64; i++)
        {
            // Wide, irregular magnitudes in temperature and moles (heat capacity) expose a summation-order bug. Values
            // that differ by orders of magnitude round differently depending on which term is added first.
            initialTemperatures[i] = MathF.Pow(10f, -2f + random.NextSingle() * 9f);
            initialMoles[i] = MathF.Pow(10f, -6f + random.NextSingle() * 9f);
        }

        initialTemperatures[1] = initialTemperatures[0];

        void BuildChunk(SingleChunkHarness harness)
        {
            // An interior solid voxel blocks conductance and flux from every direction. This exercises the
            // neighbor-validity short-circuit from both sides of the gather.
            harness.Simulation.SetVoxelClassification(harness.Chunk, 2, 1, 1, VoxelClassification.RoomSolid);
            harness.Simulation.SetVoxelBlockedFaces(harness.Chunk, 0, 0, 0, VoxelFaces.PosX);
            for (int x = 0; x < 4; x++)
            for (int y = 0; y < 4; y++)
            for (int z = 0; z < 4; z++)
            {
                if (x == 2 && y == 1 && z == 1)
                    continue;

                int flatIndex = x * 16 + y * 4 + z;
                harness.Simulation.AddGasToVoxel(harness.Chunk, x, y, z, 0, initialMoles[flatIndex], initialTemperatures[flatIndex]);
            }
        }

        using var sequential = new SingleChunkHarness(config);
        using var parallel = new SingleChunkHarness(config);
        BuildChunk(sequential);
        BuildChunk(parallel);
        var initial = sequential.Capture();
        ushort[] sequentialEvents = new ushort[initial.VoxelCount];
        ushort[] parallelEvents = new ushort[initial.VoxelCount];

        int sequentialBoundaryCount = 0;
        int parallelBoundaryCount = 0;
        for (int tick = 0; tick < 20; tick++)
        {
            // With two workers, one awake chunk uses gather and two or more use scatter.
            sequential.Run((context, chunk) => sequentialBoundaryCount = ThermalDiffusionSolver.Solve(
                chunk,
                Tables(context),
                sequentialEvents,
                int.MaxValue,
                1f));

            parallel.Run((context, chunk) => parallelBoundaryCount = ThermalDiffusionSolver.Solve(
                chunk,
                Tables(context),
                parallelEvents,
                1,
                1f));
        }

        var sequentialState = sequential.Capture();
        var parallelState = parallel.Capture();
        ushort corner = GetIndex(0, 0, 0);

        // These assertions guard against a vacuous pass. The scenario must produce boundary events and move heat, or
        // the bit-exact comparisons below would match on unchanged state.
        Assert.That(sequentialBoundaryCount, Is.GreaterThan(0));
        Assert.That(sequentialState.Temperature[corner], Is.Not.EqualTo(initial.Temperature[corner]));
        Assert.That(parallelBoundaryCount, Is.EqualTo(sequentialBoundaryCount));
        Assert.That(
            parallelEvents.Take(parallelBoundaryCount).Order().ToArray(),
            Is.EqualTo(sequentialEvents.Take(sequentialBoundaryCount).Order().ToArray()));

        for (int i = 0; i < sequentialState.VoxelCount; i++)
        {
            Assert.That(parallelState.Temperature[i], Is.EqualTo(sequentialState.Temperature[i]), $"voxel {i} temperature");
            Assert.That(parallelState.Pressure[i], Is.EqualTo(sequentialState.Pressure[i]), $"voxel {i} pressure");
        }
    }

    /// <summary>
    ///     A chunk whose valid voxels share one temperature must come out unchanged and must still report every
    ///     boundary voxel. The solid case has a stored temperature that differs, and it leaves the other voxels as they
    ///     were.
    /// </summary>
    [TestCase(true, 1)]
    [TestCase(false, 1)]
    [TestCase(true, int.MaxValue)]
    [TestCase(false, int.MaxValue)]
    public void Solve_UniformTemperature_LeavesChunkUnchangedAndEmitsBoundaries(bool solidVoxel, int awakeChunkCount)
    {
        using var harness =
            new SingleChunkHarness(new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.5f }));

        BuildUniformChunk(harness, 300f, solidVoxel);
        var before = harness.Capture();
        ushort[] events = new ushort[before.VoxelCount];
        int count = 0;
        int expectedBoundaryCount = 0;

        harness.Run((context, chunk) =>
        {
            count = ThermalDiffusionSolver.Solve(chunk, Tables(context), events, awakeChunkCount, 1f);
            ReadOnlySpan<int> rooms = chunk.Classification;
            for (int index = 0; index < chunk.VoxelCount; index++)
            {
                var p = chunk.GetVoxelPosition(index);
                bool onFace = p.X == 0 || p.X == 15 || p.Y == 0 || p.Y == 15 || p.Z == 0 || p.Z == 15;
                if (onFace && rooms[index] != VoxelClassification.RoomSolid)
                    expectedBoundaryCount++;
            }
        });

        var after = harness.Capture();
        Assert.That(expectedBoundaryCount, Is.GreaterThan(0));
        Assert.That(count, Is.EqualTo(expectedBoundaryCount));
        Assert.That(after.Temperature, Is.EqualTo(before.Temperature));
        Assert.That(after.Pressure, Is.EqualTo(before.Pressure));
    }

    /// <summary>
    ///     One warmer voxel is enough to defeat the skip, in the full-air span scan and in the active-list scan.
    /// </summary>
    [TestCase(true, 1)]
    [TestCase(false, 1)]
    [TestCase(true, int.MaxValue)]
    [TestCase(false, int.MaxValue)]
    public void Solve_OneWarmerVoxel_StillDiffuses(bool solidVoxel, int awakeChunkCount)
    {
        using var harness =
            new SingleChunkHarness(new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.5f }));

        ushort warm = GetIndex(0, 0, 0);
        ushort neighbor = GetIndex(1, 0, 0);
        BuildUniformChunk(harness, 300f, solidVoxel);
        harness.Simulation.SetVoxelTemperature(harness.Chunk, warm, 400f);

        ushort[] events = new ushort[16 * 16 * 16];
        harness.Run((context, chunk) => ThermalDiffusionSolver.Solve(chunk, Tables(context), events, awakeChunkCount, 1f));

        var after = harness.Capture();
        Assert.That(after.Temperature[warm], Is.LessThan(400f));
        Assert.That(after.Temperature[neighbor], Is.GreaterThan(300f));
    }

    /// <summary>
    ///     A blocked face between two air voxels conducts no heat in the scatter and the gather form, on every axis,
    ///     whichever voxel stores the mask. A face at half permeability conducts the same heat as an open face.
    /// </summary>
    [Test]
    public void Solve_BlockedFaceConductsNothing_AndAPartialFaceConductsInFull(
        [Values(0, 1, 2)] int axis, [Values(1, int.MaxValue)] int awakeChunkCount)
    {
        var config = new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.5f });
        int[] size = [1, 1, 1];
        size[axis] = 2;

        // Slot 2 * axis + 1 is the positive face of the axis, and slot 2 * axis its negative face.
        var positive = (VoxelFaces)(1 << 2 * axis + 1);
        var negative = (VoxelFaces)(1 << 2 * axis);
        float[] open = SolvePair(_ => { });
        float[] partial = SolvePair(h => h.Simulation.SetVoxelPermeability(h.Chunk, 1, 0.5f));
        float[] maskOnWarm = SolvePair(h => h.Simulation.SetVoxelBlockedFaces(h.Chunk, 0, positive));
        float[] maskOnCold = SolvePair(h => h.Simulation.SetVoxelBlockedFaces(h.Chunk, 1, negative));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(open[0], Is.LessThan(400f), "the open face must conduct, or the test proves nothing");
            Assert.That(partial, Is.EqualTo(open));
            Assert.That(maskOnWarm, Is.EqualTo(new[] { 400f, 300f }));
            Assert.That(maskOnCold, Is.EqualTo(new[] { 400f, 300f }));
        }

        float[] SolvePair(Action<SingleChunkHarness> edit)
        {
            using var harness = new SingleChunkHarness(config, size[0], size[1], size[2]);
            harness.Simulation.AddGasToVoxel(harness.Chunk, 0, 0, 10f, 400f);
            harness.Simulation.AddGasToVoxel(harness.Chunk, 1, 0, 10f, 300f);
            edit(harness);
            ushort[] events = new ushort[2];
            harness.Run((context, chunk) =>
                ThermalDiffusionSolver.Solve(chunk, Tables(context), events, awakeChunkCount, 1f));

            return harness.Capture().Temperature;
        }
    }

    private static void BuildUniformChunk(SingleChunkHarness harness, float temperature, bool solidVoxel)
    {
        var simulation = harness.Simulation;
        ushort solid = GetIndex(2, 1, 1);
        for (ushort index = 0; index < 16 * 16 * 16; index++)
        {
            if (solidVoxel && index == solid)
                continue;

            simulation.AddGasToVoxel(harness.Chunk, index, 0, 1f + index % 5, temperature);
        }

        if (solidVoxel)
        {
            simulation.SetVoxelTemperature(harness.Chunk, solid, temperature * 3f);
            simulation.SetVoxelClassification(harness.Chunk, solid, VoxelClassification.RoomSolid);
        }
    }

    private static TransportConfig Tables(AtmosWorldSolverContext context)
    {
        TransportConfig? cache = null;
        return TransportConfig.Get(ref cache, context.Config);
    }

    private static ushort GetIndex(int x, int y, int z)
    {
        return (ushort)(x + y * 16 + z * 256);
    }
}