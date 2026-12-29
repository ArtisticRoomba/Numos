using Numos.CoreSim;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class SolverRoundingTests
{
    // Some inputs in this fixture expose a one-ULP difference in native math libraries. The reference values use
    // the exact binary inputs, evaluated at 100 decimal digits and rounded to the result type. Each subsequent
    // float operation rounds separately.
    [Test]
    public void GrowIgnition_RoundsTheRadiusBeforeAdvancingTheFlame()
    {
        float fraction = ReactionSolver.GrowIgnition(0.06814411f, 1f / 128f);
        Assert.That(BitConverter.SingleToUInt32Bits(fraction), Is.EqualTo(0x3D98DEC3u));
    }

    [Test]
    public void DiffusionAndEuler_UseDifferentExponentsForTheVoxelEdge()
    {
        // Diffusion raises the volume to a float approximation of 1/3. Euler takes the cube root.
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.SingleToUInt32Bits(SpeciesDiffusionKernel.GetVoxelEdge(0.1f)), Is.EqualTo(0x3EEDA63Bu));
            Assert.That(BitConverter.SingleToUInt32Bits(SimMath.CubeEdge(0.1f)), Is.EqualTo(0x3EEDA63Cu));
        });
    }

    [Test]
    public void ReactionFactors_RoundToSinglePrecision()
    {
        var reaction = new StandardGasReaction(
            new Dictionary<GasProperties, float>(), new Dictionary<GasProperties, float>(),
            0f, 1f, 50_000f, new Dictionary<GasProperties, float>());

        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.SingleToUInt32Bits(reaction.GetRateConstant(254.06f)), Is.EqualTo(0x2E66EDDCu));
            Assert.That(BitConverter.SingleToUInt32Bits(SimMath.Pow(252.26f / 300f, 0.7f)), Is.EqualTo(0x3F62C038u));
        });
    }
}
