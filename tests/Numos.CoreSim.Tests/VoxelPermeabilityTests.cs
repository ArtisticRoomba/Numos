using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class VoxelPermeabilityTests
{
    [TestCase(1f, true)]
    [TestCase(0.5f, true)]
    [TestCase(float.Epsilon * 8388608f, true)] // The smallest normal float, 2^-126.
    [TestCase(0f, false)]
    [TestCase(-0f, false)]
    [TestCase(float.Epsilon, false)] // Subnormal.
    [TestCase(1.1754942E-38f, false)] // The largest subnormal.
    [TestCase(-0.5f, false)]
    [TestCase(1.0000001f, false)]
    [TestCase(float.NaN, false)]
    [TestCase(float.PositiveInfinity, false)]
    [TestCase(float.NegativeInfinity, false)]
    public void IsValid_AcceptsOnlyNormalFloatsInTheHalfOpenUnitInterval(float value, bool expected)
    {
        Assert.That(VoxelPermeability.IsValid(value), Is.EqualTo(expected));
    }

    [Test]
    public void FaceFactor_IsOneForTwoOpenSides_AndTheHarmonicMeanOtherwise()
    {
        Assert.Multiple(() =>
        {
            Assert.That(VoxelPermeability.FaceFactor(1f, 1f), Is.EqualTo(1f));
            Assert.That(VoxelPermeability.FaceFactor(0.5f, 0.5f), Is.EqualTo(0.5f));
            Assert.That(VoxelPermeability.FaceFactor(1f, 0.1f), Is.EqualTo(2f * 0.1f / 1.1f).Within(1e-6f));
            Assert.That(VoxelPermeability.FaceFactor(0.25f, 0.75f), Is.EqualTo(0.375f).Within(1e-6f));
        });
    }

    // A stage visits a face from either side. Thus a factor that depended on the argument order would break the
    // conservation of whatever crosses the face.
    [Test]
    public void FaceFactor_IsSymmetricBitForBit_AndStaysInsideTheUnitInterval()
    {
        float smallestNormal = float.Epsilon * 8388608f;
        float[] values = [smallestNormal, 1e-30f, 0.02f, 0.1f, 0.3333333f, 0.7f, 0.99999994f, 1f];
        Assert.Multiple(() =>
        {
            foreach (float a in values)
            foreach (float b in values)
            {
                float ab = VoxelPermeability.FaceFactor(a, b);
                float ba = VoxelPermeability.FaceFactor(b, a);
                Assert.That(BitConverter.SingleToInt32Bits(ab), Is.EqualTo(BitConverter.SingleToInt32Bits(ba)), $"{a}, {b}");
                Assert.That(ab, Is.GreaterThan(0f).And.LessThanOrEqualTo(1f), $"{a}, {b}");
            }
        });
    }
}
