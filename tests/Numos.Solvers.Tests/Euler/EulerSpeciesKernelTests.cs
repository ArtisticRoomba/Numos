using System.Numerics;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

public class EulerSpeciesKernelTests
{
    private const int Pad = 3;

    [Test]
    public void UpdateRunGases_MatchesTheScalarCellUpdateBitForBit([Range(1, 37)] int length)
    {
        var random = new Random(1234 + length);
        int total = length + 2 * Pad;
        float[] source = new float[total];
        float[] flux = new float[total + 1 + Pad];
        for (int i = 0; i < source.Length; i++)
            source[i] = i % 11 == 4 ? -0f : (float)random.NextDouble();

        for (int i = 0; i < flux.Length; i++)
        {
            flux[i] = i %
                      13 switch
                      {
                          3 => float.NaN,
                          5 => float.PositiveInfinity,
                          7 => float.NegativeInfinity,
                          _ => (float)(random.NextDouble() - 0.5) * 2f
                      };
        }

        Run(source, flux, length, out var vector, out int vectorNegatives);
        Run(source, flux, length, out var scalar, out int scalarNegatives, true);

        Assert.Multiple(() =>
        {
            Assert.That(vectorNegatives, Is.EqualTo(scalarNegatives));
            Assert.That(Bits(vector.Target), Is.EqualTo(Bits(scalar.Target)));
            Assert.That(Bits(vector.MassSum), Is.EqualTo(Bits(scalar.MassSum)));
            Assert.That(Bits(vector.MoleSum), Is.EqualTo(Bits(scalar.MoleSum)));
            Assert.That(
                vector.HeatSum.Select(BitConverter.DoubleToInt64Bits),
                Is.EqualTo(scalar.HeatSum.Select(BitConverter.DoubleToInt64Bits)));

            Assert.That(vector.NonFinite, Is.EqualTo(scalar.NonFinite));
        });
    }

    [Test]
    public void UpdateRunGases_RepairsNonFiniteAndNegativeCellsAndKeepsNegativeZero()
    {
        const int length = 12;
        float[] source = new float[length];
        float[] flux = new float[length + 1];
        Array.Fill(source, 1f);
        source[0] = -0f;
        flux[3] = 0.5f;
        flux[4] = 0f;
        flux[2] = float.NaN;
        flux[8] = float.PositiveInfinity;

        Run(source, flux, length, 0, 0, 1, out var result, out int negatives);

        Assert.Multiple(() =>
        {
            // Face 2 is NaN, so cells 1 and 2 are non-finite. Face 8 is +inf, so cells 7 and 8 are.
            Assert.That(result.NonFinite.Where(f => f).Count(), Is.EqualTo(4));
            Assert.That(new[] { 1, 2, 7, 8 }.All(cell => result.NonFinite[cell] && result.Target[cell] == 0f), Is.True);

            // Cell 3 has behind face 0.5 and ahead face 0, so it gains 0.5.
            Assert.That(result.Target[3], Is.EqualTo(1.5f));
            // A cell that stays at -0f is not negative and is not repaired.
            Assert.That(BitConverter.SingleToInt32Bits(result.Target[0]), Is.EqualTo(BitConverter.SingleToInt32Bits(-0f)));
            Assert.That(negatives, Is.Zero);
        });
    }

    [Test]
    public void UpdateRunGases_CountsAStrongOutflowAsOneNegativeRepairPerCell()
    {
        const int length = 16;
        float[] source = new float[length];
        float[] flux = new float[length + 1];
        Array.Fill(source, 0.1f);
        for (int i = 0; i <= length; i++)
            flux[i] = i % 2 == 0 ? 0f : 5f;

        Run(source, flux, length, 0, 0, 1, out var result, out int negatives);

        // Odd faces carry 5, so even cells lose 5 (ahead face odd) and odd cells gain it.
        Assert.Multiple(() =>
        {
            Assert.That(negatives, Is.EqualTo(8));
            for (int cell = 0; cell < length; cell++)
            {
                if (cell % 2 == 0)
                    Assert.That(result.Target[cell], Is.Zero);
                else
                    Assert.That(result.Target[cell], Is.EqualTo(5.1f).Within(1e-5f));
            }
        });
    }

    [Test]
    public void UpdateRunGases_SumsManyGasesInAscendingOrderBitForBit([Range(1, 37, 4)] int length, [Values(1, 2, 5, 32)] int gasCount)
    {
        AssertManyGasesMatchTheScalarCellUpdate(length, gasCount, 777 + length * 100 + gasCount);
    }

    /// <summary>
    ///     Runs from one vector plus one cell to two vectors minus one end with a vector that overlaps the one before
    ///     it. The overlapped cells must keep the same bits and count once.
    /// </summary>
    [Test]
    public void UpdateRunGases_EndsARunWithAnOverlappingVectorBitForBit([Values(1, 3, 32)] int gasCount)
    {
        int width = Vector<float>.Count;
        for (int length = width + 1; length < 2 * width; length++)
            AssertManyGasesMatchTheScalarCellUpdate(length, gasCount, 4242 + length * 100 + gasCount);
    }

    private static void AssertManyGasesMatchTheScalarCellUpdate(int length, int gasCount, int seed)
    {
        var random = new Random(seed);
        int total = length + 2 * Pad;
        int cells = total;
        float[][] sources = new float[gasCount][];
        float[][] fluxes = new float[gasCount][];
        float[] molarMass = new float[gasCount];
        float[] molarHeat = new float[gasCount];
        for (int gas = 0; gas < gasCount; gas++)
        {
            sources[gas] = new float[total];
            fluxes[gas] = new float[total + 1 + Pad];
            for (int i = 0; i < total; i++)
            {
                sources[gas][i] = random.Next(7) switch
                {
                    0 => 0f,
                    1 => -0f,
                    2 => float.NaN,
                    _ => (float)random.NextDouble() * 1e3f
                };
            }

            for (int i = 0; i < fluxes[gas].Length; i++)
            {
                fluxes[gas][i] = random.Next(11) switch
                {
                    0 => float.PositiveInfinity,
                    1 => float.NegativeInfinity,
                    2 => -0f,
                    _ => (float)(random.NextDouble() - 0.5) * 2e3f
                };
            }

            molarMass[gas] = 0.01f + 0.003f * gas;
            molarHeat[gas] = 12.5f + 0.7f * gas;
        }

        EulerSpeciesPass[] fused = BuildGasPasses(sources, fluxes, molarMass, molarHeat, cells, out var fusedShared);
        EulerSpeciesPass[] reference = BuildGasPasses(sources, fluxes, molarMass, molarHeat, cells, out var referenceShared);

        int fusedNegatives = 0;
        int referenceNegatives = 0;
        EulerSpeciesKernel.UpdateRunGases(fused, gasCount, Pad, Pad, Pad, Pad + 1, length, ref fusedNegatives);
        for (int gas = 0; gas < gasCount; gas++)
        {
            for (int i = 0; i < length; i++)
            {
                EulerSpeciesKernel.UpdateCell(in reference[gas], Pad + i, Pad + i, Pad + i, Pad + 1 + i, ref referenceNegatives);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(fusedNegatives, Is.EqualTo(referenceNegatives), $"length {length}");
            Assert.That(Bits(fusedShared.MassSum), Is.EqualTo(Bits(referenceShared.MassSum)));
            Assert.That(Bits(fusedShared.MoleSum), Is.EqualTo(Bits(referenceShared.MoleSum)));
            Assert.That(
                fusedShared.HeatSum.Select(BitConverter.DoubleToInt64Bits),
                Is.EqualTo(referenceShared.HeatSum.Select(BitConverter.DoubleToInt64Bits)));

            Assert.That(fusedShared.NonFinite, Is.EqualTo(referenceShared.NonFinite));
            for (int gas = 0; gas < gasCount; gas++)
                Assert.That(Bits(fused[gas].Target), Is.EqualTo(Bits(reference[gas].Target)), $"gas {gas}");
        });
    }

    private static EulerSpeciesPass[] BuildGasPasses(
        float[][] sources, float[][] fluxes, float[] molarMass, float[] molarHeat, int cells,
        out EulerSpeciesPassResult shared)
    {
        // The sweep clears the sums before the species pass, and the kernel relies on that.
        shared = new EulerSpeciesPassResult(sources[0].Length, cells);
        var passes = new EulerSpeciesPass[sources.Length];
        for (int gas = 0; gas < passes.Length; gas++)
        {
            passes[gas] = new EulerSpeciesPass(
                sources[gas],
                new float[sources[gas].Length],
                fluxes[gas],
                shared.NonFinite,
                shared.MassSum,
                shared.MoleSum,
                shared.HeatSum,
                0.5f,
                molarMass[gas],
                molarHeat[gas]);
        }

        return passes;
    }

    [Test]
    public void FaceFluxRun_MatchesTheScalarUpwindProduct([Range(1, 37)] int length, [Values(1, 5)] int upperOffset)
    {
        // Callers pad the face scratch and the species rows by one vector, so a short run can load a whole one.
        int width = Vector<float>.Count;
        const int firstFace = 2;
        const int lowerVoxel = 3;
        var random = new Random(99 + length * 10 + upperOffset);
        float[] source = new float[lowerVoxel + upperOffset + length + width];
        for (int i = 0; i < source.Length; i++)
            source[i] = (float)random.NextDouble();

        int faceCount = firstFace + length + 2;
        float[] rate = new float[faceCount + width];
        int[] mask = new int[faceCount + width];
        for (int i = 0; i < rate.Length; i++)
        {
            rate[i] = (float)(random.NextDouble() - 0.5);
            mask[i] = random.Next(2) == 0 ? 0 : -1;
        }

        float[] flux = new float[faceCount];
        Array.Fill(flux, float.NaN);
        EulerSpeciesKernel.FaceFluxRun(rate, mask, source, flux, firstFace, lowerVoxel, upperOffset, length);

        Assert.Multiple(() =>
        {
            for (int face = 0; face < faceCount; face++)
            {
                int i = face - firstFace;
                float expected = i >= 0 && i < length
                    ? rate[face] * source[lowerVoxel + i + (mask[face] == 0 ? 0 : upperOffset)]
                    : float.NaN;

                Assert.That(
                    BitConverter.SingleToInt32Bits(flux[face]),
                    Is.EqualTo(BitConverter.SingleToInt32Bits(expected)),
                    $"face {face}");
            }
        });
    }

    private static void Run(
        float[] source, float[] flux, int length, out EulerSpeciesPassResult result, out int negatives,
        bool forceScalar = false)
    {
        Run(source, flux, length, Pad, Pad, Pad + 1, out result, out negatives, forceScalar);
    }

    private static void Run(
        float[] source, float[] flux, int length, int firstVoxel, int firstBehind, int firstAhead,
        out EulerSpeciesPassResult result, out int negatives, bool forceScalar = false)
    {
        int cells = length + 2 * Pad;
        result = new EulerSpeciesPassResult(source.Length, cells);
        var pass = new EulerSpeciesPass(
            source,
            result.Target,
            flux,
            result.NonFinite,
            result.MassSum,
            result.MoleSum,
            result.HeatSum,
            1f,
            0.02897f,
            20.8f);

        negatives = 0;
        if (forceScalar)
        {
            for (int i = 0; i < length; i++)
                EulerSpeciesKernel.UpdateCell(in pass, firstVoxel + i, firstVoxel + i, firstBehind + i, firstAhead + i, ref negatives);
        }
        else
        {
            EulerSpeciesKernel.UpdateRunGases([pass], 1, firstVoxel, firstVoxel, firstBehind, firstAhead, length, ref negatives);
        }
    }

    private static IEnumerable<int> Bits(float[] values)
    {
        return values.Select(BitConverter.SingleToInt32Bits);
    }

    private sealed class EulerSpeciesPassResult
    {
        public EulerSpeciesPassResult(int voxels, int cells)
        {
            Target = new float[voxels];
            MassSum = new float[cells];
            MoleSum = new float[cells];
            HeatSum = new double[cells];
            NonFinite = new bool[cells];
        }

        public float[] Target { get; }
        public float[] MassSum { get; }
        public float[] MoleSum { get; }
        public double[] HeatSum { get; }
        public bool[] NonFinite { get; }
    }
}