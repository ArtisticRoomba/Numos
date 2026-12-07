using Numos.CoreSim;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

/// <summary>
///     <see cref="TransportConfig" /> keeps its own copy of the temperature rule for speed. The copy must give the bits
///     of <see cref="AtmosConfigSnapshot.GetValidatedTemp" />, or else the transport stages and the snapshot's
///     <see cref="AtmosConfigSnapshot.CalculatePressure(float, float)" /> disagree about a voxel with a bad
///     temperature.
/// </summary>
[TestFixture]
public sealed class TransportConfigTests
{
    [Test]
    public void GetValidatedTemp_MatchesTheSnapshot()
    {
        AtmosConfigSnapshot snapshot = new AtmosConfig { DefaultTemperatureFallback = 250f }.CreateSnapshot();
        TransportConfig? cache = null;
        TransportConfig config = TransportConfig.Get(ref cache, snapshot);
        float[] temperatures =
        [
            293.15f, 1e-30f, float.Epsilon, 3e35f, float.MaxValue, 0f, -0f, -5f, float.MinValue, float.NaN,
            float.PositiveInfinity, float.NegativeInfinity
        ];

        Assert.Multiple(() =>
        {
            Assert.That(Bits(config.DefaultTemperatureFallback), Is.EqualTo(Bits(snapshot.DefaultTemperatureFallback)));
            foreach (float temperature in temperatures)
            {
                Assert.That(
                    Bits(config.GetValidatedTemp(temperature)),
                    Is.EqualTo(Bits(snapshot.GetValidatedTemp(temperature))),
                    $"{temperature} K");
            }
        });
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }
}
