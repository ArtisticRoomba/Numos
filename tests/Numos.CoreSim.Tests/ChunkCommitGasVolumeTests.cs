using System.Numerics;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     Each <see cref="ChunkCommit" /> path stores a voxel's pressure with the <c>R/V_i</c> of its own gas volume when
///     the chunk has occupied volume, and with the configured <c>R/V</c> for the other voxels. Each test fills one
///     8x8x8 air chunk with gas, occupies a few voxels through <see cref="AtmosChunk.SetHostOccupiedVolume" />, commits
///     through one path, and compares the stored pressure bits with <see cref="GasLaw.Pressure" />.
/// </summary>
/// <remarks>
///     A sleeping chunk makes the writer track <see cref="ChunkCommit.BitsChanged" />, so each test runs once for each
///     tracking specialization. The SetState test sets the process-wide <see cref="ChunkCommit.VectorizeSetState" />,
///     so the fixture does not run at the same time as another fixture.
/// </remarks>
[TestFixture]
[NonParallelizable]
public sealed class ChunkCommitGasVolumeTests
{
    private const int Size = 8;
    private const int GasCount = 2;
    private const float HeavyCv = 20.8f;
    private const float LightCv = 12.5f;
    private const float VoxelVolume = 2.5f;
    private const float HostVolume = 0.75f;
    private const string StageName = "tests/commit/gas-volume";

    // Voxels 20 and 21 share a vector for every width up to 16. The SetState test sends that vector to the per-lane
    // path, and voxel 508 lands in the tail of a range that ends at 509.
    private static readonly ushort[] Occupied = [3, 21, 61, 200, 508];

    private static AtmosConfigSnapshot CreateConfig()
    {
        var config = new AtmosConfig { VoxelVolume = VoxelVolume };
        config.GasRegistry.Add(new GasProperties { Name = "Heavy", MolarHeatCapacityAtConstantVolume = HeavyCv });
        config.GasRegistry.Add(new GasProperties { Name = "Light", MolarHeatCapacityAtConstantVolume = LightCv });
        return config.CreateSnapshot();
    }

    private static (AtmosKernel Kernel, AtmosChunk Chunk) CreateFilledChunk(bool asleep)
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.SetAtmosConfig(CreateConfig());
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        chunk.Wake();
        Assert.That(chunk.ActiveAirCount, Is.EqualTo(chunk.VoxelCount));

        for (int gas = 0; gas < GasCount; gas++)
            chunk.GetOrCreateGasChannel(gas);

        for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
        {
            float heavy = 1f + 0.013f * voxel;
            float light = 0.5f + 0.007f * (voxel % 17);
            chunk.ActiveGases[0].Moles[voxel] = heavy;
            chunk.ActiveGases[1].Moles[voxel] = light;
            chunk.Temperature[voxel] = 280f + 0.37f * voxel;
            chunk.TotalHeatCapacity[voxel] = heavy * HeavyCv + light * LightCv;
            chunk.IsVacuum[voxel] = false;
        }

        foreach (ushort voxel in Occupied)
            chunk.SetHostOccupiedVolume(voxel, HostVolume);

        Assert.That(chunk.HasOccupiedVolume, Is.True);
        chunk.IsAwake = !asleep;
        return (kernel, chunk);
    }

    private static ChunkCommit OpenCommit(AtmosKernel kernel, AtmosChunk chunk, bool asleep)
    {
        var commit = new ChunkCommit();
        chunk.OpenWriter = commit;
        commit.Open(chunk, null, kernel.GetAtmosConfig(), StageName, isChecked: false);
        commit.CaptureColumns();
        Assert.That(commit.TracksBits, Is.EqualTo(asleep));
        Assert.That(commit.ColumnCount, Is.EqualTo(GasCount));
        return commit;
    }

    private static void CloseCommit(AtmosChunk chunk, ChunkCommit commit)
    {
        commit.Close();
        chunk.OpenWriter = null;
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }

    /// <summary>
    ///     Checks the stored pressure of each voxel in <paramref name="voxels" /> against <c>n · T · R/V</c>, with the
    ///     moles summed in channel order and the stored temperature.
    /// </summary>
    private static void AssertPressures(AtmosChunk chunk, IEnumerable<int> voxels)
    {
        float scalarCoefficient = AtmosPhysicalConstants.MolarGasConstant / VoxelVolume;
        float occupiedCoefficient = AtmosPhysicalConstants.MolarGasConstant / (VoxelVolume - HostVolume);
        Assert.Multiple(() =>
        {
            foreach (int voxel in voxels)
            {
                Assert.That(chunk.IsVacuum[voxel], Is.False, $"voxel {voxel}");
                float moles = 0f;
                for (int gas = 0; gas < GasCount; gas++)
                    moles += chunk.ActiveGases[gas].Moles[voxel];

                float temperature = chunk.Temperature[voxel];
                float scalar = GasLaw.Pressure(moles, temperature, scalarCoefficient);
                if (Occupied.Contains((ushort)voxel))
                {
                    float expected = GasLaw.Pressure(moles, temperature, occupiedCoefficient);
                    Assert.That(Bits(expected), Is.Not.EqualTo(Bits(scalar)), $"voxel {voxel}");
                    Assert.That(Bits(chunk.TotalPressure[voxel]), Is.EqualTo(Bits(expected)), $"voxel {voxel}");
                }
                else
                {
                    Assert.That(Bits(chunk.TotalPressure[voxel]), Is.EqualTo(Bits(scalar)), $"voxel {voxel}");
                }
            }
        });
    }

    [Test]
    public void Apply_UsesEachVoxelsGasVolume([Values] bool asleep)
    {
        var (kernel, chunk) = CreateFilledChunk(asleep);
        int count = chunk.ActiveAirCount;
        var deltas = new float[count * GasCount];
        var energy = new double[count];
        for (int position = 0; position < count; position++)
        {
            deltas[position * GasCount] = 0.01f + 0.001f * position;
            deltas[position * GasCount + 1] = -0.002f;
            energy[position] = 3.5 * position;
        }

        ChunkCommit commit = OpenCommit(kernel, chunk, asleep);
        commit.Apply(0, count, deltas, GasCount, energy, out _);
        CloseCommit(chunk, commit);

        AssertPressures(chunk, Enumerable.Range(0, count));
    }

    [Test]
    public void React_UsesEachVoxelsGasVolume([Values] bool asleep)
    {
        var (kernel, chunk) = CreateFilledChunk(asleep);
        int count = chunk.ActiveAirCount;
        var deltas = new float[count * GasCount];
        var heat = new double[count];
        for (int position = 0; position < count; position++)
        {
            deltas[position * GasCount] = -0.05f;
            deltas[position * GasCount + 1] = 0.05f;
            heat[position] = 40.0 + position;
        }

        ChunkCommit commit = OpenCommit(kernel, chunk, asleep);
        commit.React(0, count, deltas, GasCount, deltasByGasId: false, heat, out _);
        CloseCommit(chunk, commit);

        AssertPressures(chunk, Enumerable.Range(0, count));
    }

    [Test]
    public void CommitTransfers_UsesEachVoxelsGasVolume([Values] bool asleep)
    {
        var (kernel, chunk) = CreateFilledChunk(asleep);
        // Voxels 61 and 62 get heat only, so they take the heat-only pressure path.
        ushort[] voxels = [3, 4, 21, 61, 62, 200, 201, 508];
        bool[] movesGas = [true, true, true, false, false, true, true, true];
        var deltas = new double[voxels.Length * GasCount];
        var energy = new double[voxels.Length];
        for (int row = 0; row < voxels.Length; row++)
        {
            if (movesGas[row])
            {
                deltas[row * GasCount] = row % 2 == 0 ? 0.125 : -0.0625;
                deltas[row * GasCount + 1] = 0.03125;
            }

            energy[row] = 15.0 * (row + 1);
        }

        ChunkCommit commit = OpenCommit(kernel, chunk, asleep);
        commit.CommitTransfers(voxels, movesGas, deltas, GasCount, energy, out _);
        CloseCommit(chunk, commit);

        AssertPressures(chunk, voxels.Select(voxel => (int)voxel));
    }

    [Test]
    public void ApplyVoxel_UsesEachVoxelsGasVolume([Values] bool asleep)
    {
        var (kernel, chunk) = CreateFilledChunk(asleep);
        ushort[] voxels = [3, 4, 61, 508];

        ChunkCommit commit = OpenCommit(kernel, chunk, asleep);
        foreach (ushort voxel in voxels)
            commit.ApplyVoxel(voxel, [0.2f, -0.01f], 12.0 + voxel, out _);

        CloseCommit(chunk, commit);

        AssertPressures(chunk, voxels.Select(voxel => (int)voxel));
    }

    [Test]
    public void ApplyHeat_UsesEachVoxelsGasVolume([Values] bool asleep)
    {
        var (kernel, chunk) = CreateFilledChunk(asleep);
        int count = chunk.ActiveAirCount;
        var heat = new double[chunk.VoxelCount];
        for (int voxel = 0; voxel < heat.Length; voxel++)
            heat[voxel] = voxel % 5 == 0 ? 0.0 : -2.0 * voxel;

        foreach (ushort voxel in Occupied)
            heat[voxel] = 25.0;

        ChunkCommit commit = OpenCommit(kernel, chunk, asleep);
        commit.ApplyHeat(0, count, heat, out _);
        CloseCommit(chunk, commit);

        AssertPressures(chunk, Enumerable.Range(0, count).Where(voxel => heat[voxel] != 0.0));
    }

    /// <summary>
    ///     The range ends three voxels before the end of the chunk, so its last voxels form a tail that the vector loop
    ///     leaves to the scalar loop. Voxel 20 gets a negative row value, so its whole vector goes to the per-lane path.
    /// </summary>
    [Test]
    public void SetState_UsesEachVoxelsGasVolume_InTheVectorLoopTheLaneFallbackAndTheTail(
        [Values] bool asleep, [Values] bool vectorize)
    {
        var (kernel, chunk) = CreateFilledChunk(asleep);
        int end = chunk.VoxelCount - 3;
        if (vectorize)
        {
            Assume.That(ChunkCommit.VectorizeSetState, "No vector hardware: SetState keeps the scalar loop.");
            Assume.That(Vector<float>.Count, Is.LessThanOrEqualTo(16));
            Assert.That(508, Is.GreaterThanOrEqualTo(end - end % Vector<float>.Count), "Voxel 508 must be in the tail.");
        }

        var rows = new float[]?[GasCount];
        for (int gas = 0; gas < GasCount; gas++)
            rows[gas] = new float[chunk.VoxelCount];

        var internalEnergy = new double[chunk.VoxelCount];
        for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
        {
            float heavy = 2f + 0.011f * voxel;
            float light = 0.25f + 0.003f * (voxel % 13);
            rows[0]![voxel] = heavy;
            rows[1]![voxel] = light;
            internalEnergy[voxel] = ((double)heavy * HeavyCv + (double)light * LightCv) * (300.0 + 0.5 * voxel);
        }

        rows[1]![20] = -0.5f;

        bool vectorizeBefore = ChunkCommit.VectorizeSetState;
        ChunkCommit commit = OpenCommit(kernel, chunk, asleep);
        try
        {
            ChunkCommit.VectorizeSetState = vectorize && vectorizeBefore;
            commit.SetState(0, end, rows, rowsByGasId: false, internalEnergy, out _);
        }
        finally
        {
            ChunkCommit.VectorizeSetState = vectorizeBefore;
            CloseCommit(chunk, commit);
        }

        AssertPressures(chunk, Enumerable.Range(0, end));
    }
}
