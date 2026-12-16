using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim.IntegrationTests;

/// <summary>
///     <see cref="AtmosChunkWriter.SetState" /> stores contiguous voxels a vector at a time and the rest one at a time.
///     Both loops must store the same bits, repairs included.
/// </summary>
/// <remarks>
///     <see cref="ChunkCommit.VectorizeSetState" /> is process-wide, so the fixture does not run at the same time as
///     another fixture.
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class ChunkCommitSetStateVectorTests
{
    private const int GasCount = 3;
    private const string StageName = "tests/commit/set-state-vector";
    private static readonly AtmosChunkHandle ScalarChunk = new(new Int3(0, 0, 0));
    private static readonly AtmosChunkHandle VectorChunk = new(new Int3(2, 0, 0));

    /// <summary>
    ///     A wall in every row and some void voxels split the active-air list into runs of many lengths. Thus the
    ///     vector loop also meets short runs and run tails.
    /// </summary>
    [TestCase(20, 9, 61)]
    [TestCase(17, 4, 62)]
    [TestCase(36, 17, 63)]
    public void VectorSetState_GivesTheSameBitsAsTheScalarSetState(int dimension, int wallX, int seed)
    {
        Assume.That(ChunkCommit.VectorizeSetState, "No vector hardware: SetState keeps the scalar loop.");

        using var world = new AtmosWorld(CreateConfig());
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, false);

        world.Solvers.CheckedCommits = false;
        AtmosSimulation simulation = world.CreateSimulation(dimension, dimension, dimension);
        CreateChunk(simulation, ScalarChunk, dimension, wallX, seed);
        CreateChunk(simulation, VectorChunk, dimension, wallX, seed);
        // A chunk without gas sleeps, and only a wake rebuilds its active-air list after the classification edits.
        simulation.WakeChunk(ScalarChunk);
        simulation.WakeChunk(VectorChunk);

        AtmosCommitDiagnostics expectedTotals = default;
        AtmosCommitDiagnostics actualTotals = default;
        ChunkReadback? expected = null;
        ChunkReadback? actual = null;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunks chunks = context.Chunks(simulation);
                Assert.That(chunks.TryGet(ScalarChunk, out AtmosSolverChunk scalar), Is.True);
                Assert.That(chunks.TryGet(VectorChunk, out AtmosSolverChunk vector), Is.True);
                expectedTotals = Commit(scalar, seed, useVectors: false);
                actualTotals = Commit(vector, seed, useVectors: true);
                expected = ChunkReadback.Capture(scalar);
                actual = ChunkReadback.Capture(vector);
            });

        world.Tick();

        AtmosCommitRepairs repairs = expectedTotals.Repairs;
        Assert.That(repairs.EnergyClamped, Is.Positive, "The disturbance must reach the negative-energy path.");
        Assert.That(repairs.NonFiniteEnergy, Is.Positive, "The disturbance must reach the non-finite energy path.");
        Assert.That(repairs.NegativeMoles, Is.Positive, "The disturbance must reach the negative-moles repair.");
        Assert.That(actualTotals, Is.EqualTo(expectedTotals));
        AssertSameBits(expected!, actual!);
    }

    private static AtmosConfig CreateConfig()
    {
        float heatCapacity = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;
        return new AtmosConfig
        {
            VoxelVolume = 1f,
            GasRegistry =
            [
                new GasProperties { Name = "Air", MolarMass = 0.02897f, MolarHeatCapacityAtConstantVolume = heatCapacity },
                new GasProperties { Name = "Heavy", MolarMass = 0.044f, MolarHeatCapacityAtConstantVolume = heatCapacity },
                new GasProperties { Name = "Extra", MolarMass = 0.02f, MolarHeatCapacityAtConstantVolume = heatCapacity }
            ]
        };
    }

    private static void CreateChunk(
        AtmosSimulation simulation, AtmosChunkHandle handle, int dimension, int wallX, int seed)
    {
        SimSetup.CreateOpenChunk(simulation, handle.Position);
        var random = new Random(seed * 13);
        for (int z = 0; z < dimension; z++)
        for (int y = 0; y < dimension; y++)
        {
            simulation.SetVoxelClassification(handle, wallX, y, z, VoxelClassification.RoomSolid);
            if (random.Next(3) == 0)
                simulation.SetVoxelClassification(handle, random.Next(dimension), y, z, VoxelClassification.RoomVoid);
        }
    }

    /// <summary>
    ///     Writes the same rows and energies to <paramref name="chunk" /> for each value of
    ///     <paramref name="useVectors" />. Some voxels get no gas, a negative amount, or an energy that is negative,
    ///     zero, NaN or infinite, so every repair path runs.
    /// </summary>
    private static AtmosCommitDiagnostics Commit(AtmosSolverChunk chunk, int seed, bool useVectors)
    {
        int voxelCount = chunk.VoxelCount;
        var rows = new float[]?[GasCount];
        for (int gas = 0; gas < GasCount; gas++)
            rows[gas] = new float[voxelCount];

        var energy = new double[voxelCount];
        var random = new Random(seed * 7907);
        foreach (ushort voxel in chunk.ActiveAirIndices)
        {
            rows[0]![voxel] = 0.5f + random.NextSingle();
            rows[1]![voxel] = 0.5f * random.NextSingle();
            rows[2]![voxel] = random.Next(5) == 0 ? 0.01f : 0f;
            energy[voxel] = (rows[0]![voxel] + rows[1]![voxel]) * 20.8 * (250.0 + 100.0 * random.NextDouble());

            switch (random.Next(30))
            {
                case 0:
                    for (int gas = 0; gas < GasCount; gas++)
                        rows[gas]![voxel] = 0f;

                    break;
                case 1:
                    rows[1]![voxel] = -0.5f;
                    break;
                case 2:
                    energy[voxel] = -1.0;
                    break;
                case 3:
                    energy[voxel] = double.NaN;
                    break;
                case 4:
                    energy[voxel] = double.PositiveInfinity;
                    break;
                case 5:
                    energy[voxel] = 0.0;
                    break;
            }
        }

        bool saved = ChunkCommit.VectorizeSetState;
        ChunkCommit.VectorizeSetState = useVectors;
        try
        {
            AtmosChunkWriter writer = chunk.BeginWrite([0, 1, 2]);
            writer.SetState(0, chunk.ActiveAirIndices.Length, GasRows.Columns(rows, GasKey.GasId), energy);
            return writer.Complete();
        }
        finally
        {
            ChunkCommit.VectorizeSetState = saved;
        }
    }

    private static void AssertSameBits(ChunkReadback expected, ChunkReadback actual)
    {
        Assert.That(actual.ActiveGasCount, Is.EqualTo(expected.ActiveGasCount));
        int vacuumVoxels = 0;
        int differences = 0;
        foreach (ushort voxel in expected.ActiveAirIndices)
        {
            bool same = Same(expected.Temperature[voxel], actual.Temperature[voxel]) &&
                        Same(expected.TotalHeatCapacity[voxel], actual.TotalHeatCapacity[voxel]) &&
                        Same(expected.TotalPressure[voxel], actual.TotalPressure[voxel]) &&
                        expected.IsVacuum[voxel] == actual.IsVacuum[voxel];

            for (int channel = 0; channel < expected.ActiveGasCount && same; channel++)
            {
                same = expected.GetGasChannel(channel).GasId == actual.GetGasChannel(channel).GasId &&
                       Same(expected.GetGasChannel(channel).Moles[voxel], actual.GetGasChannel(channel).Moles[voxel]);
            }

            if (expected.IsVacuum[voxel])
                vacuumVoxels++;

            if (!same)
                differences++;
        }

        Assert.That(vacuumVoxels, Is.Positive, "The disturbance must reach the vacuum path.");
        Assert.That(differences, Is.Zero, $"{differences} voxels differ between the scalar and vector SetState");
    }

    private static bool Same(float expected, float actual)
    {
        return BitConverter.SingleToInt32Bits(expected) == BitConverter.SingleToInt32Bits(actual);
    }
}