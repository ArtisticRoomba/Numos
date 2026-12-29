namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class SimMathTests
{
    // The reference values use the exact binary inputs, evaluated at 100 decimal digits and rounded to the result type.
    [Test]
    public void CubeEdge_RoundsTheEdgeToTheNearestFloat()
    {
        // This volume exposed a one-ULP difference between x64 and ARM64 in the first Euler step.
        Assert.That(BitConverter.SingleToUInt32Bits(SimMath.CubeEdge(4.0040407f)), Is.EqualTo(0x3FCB4178u));
    }

    [Test]
    public void LogExpAndPower_RoundToDoublePrecision()
    {
        Assert.Multiple(() =>
        {
            Assert.That(BitConverter.DoubleToUInt64Bits(SimMath.Log(0.691)), Is.EqualTo(0xBFD7A7C7950F81ACUL));
            Assert.That(BitConverter.DoubleToUInt64Bits(SimMath.Exp(2.467)), Is.EqualTo(0x402792F5F1D61273UL));
            Assert.That(BitConverter.DoubleToUInt64Bits(SimMath.Pow(1.325, 0.35)), Is.EqualTo(0x3FF1A7F831E50275UL));
        });
    }

    [Test]
    public void Cbrt_PreservesTheSignOfNegativeValuesAndZero()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SimMath.Cbrt(-8f), Is.EqualTo(-2f));
            Assert.That(BitConverter.SingleToUInt32Bits(SimMath.Cbrt(-0f)), Is.EqualTo(0x80000000u));
        });
    }

    [Test]
    public void Pow_FractionalExponentDistinguishesFiniteNegativeBasesFromNegativeInfinity()
    {
        Assert.Multiple(() =>
        {
            Assert.That(SimMath.Pow(-8f, 0.5f), Is.NaN);
            Assert.That(SimMath.Pow(-8d, 0.5d), Is.NaN);
            Assert.That(SimMath.Pow(float.NegativeInfinity, 0.5f), Is.EqualTo(float.PositiveInfinity));
            Assert.That(SimMath.Pow(double.NegativeInfinity, 0.5d), Is.EqualTo(double.PositiveInfinity));
        });
    }
}
