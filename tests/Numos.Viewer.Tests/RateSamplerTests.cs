using Numos.API;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class RateSamplerTests
{
    private const int TickRate = 100;

    [Test]
    public void Rate_LessThanOneSecondOfSamples_IsUnknown()
    {
        var sampler = new RateSampler();
        for (long tick = 0; tick < 100; tick += 10)
            sampler.Add(tick, TickRate, tick * 0.5);

        Assert.That(sampler.Rate, Is.NaN);
    }

    [Test]
    public void Rate_LinearRamp_IsItsSlope()
    {
        var sampler = new RateSampler();
        for (long tick = 0; tick <= 200; tick += 10)
            sampler.Add(tick, TickRate, 3.0 + tick / (double)TickRate * 2.5);

        Assert.That(sampler.Rate, Is.EqualTo(2.5).Within(1e-9));
    }

    [Test]
    public void Rate_NoisyRamp_IsTheLeastSquaresSlope()
    {
        // Values 0, 2, 1 and 3 at 0 to 3 s fit a line of slope 0.8.
        var sampler = new RateSampler();
        double[] values = [0d, 2d, 1d, 3d];
        for (int second = 0; second < values.Length; second++)
            sampler.Add(second * TickRate, TickRate, values[second]);

        Assert.That(sampler.Rate, Is.EqualTo(0.8).Within(1e-9));
    }

    [Test]
    public void Add_OlderThanTheWindow_DropsTheOldSamples()
    {
        // A steep start followed by 5 s of a flat value leaves only the flat samples in the window.
        var sampler = new RateSampler();
        for (long tick = 0; tick <= 300; tick += 50)
            sampler.Add(tick, TickRate, tick * 10d);

        for (long tick = 350; tick <= 900; tick += 50)
            sampler.Add(tick, TickRate, 7.0);

        Assert.That(sampler.Rate, Is.EqualTo(0d).Within(1e-9));
    }

    [Test]
    public void Add_SameTick_IsIgnored()
    {
        // A busy job republishes its last frame, which must not count twice or clear the window.
        var sampler = new RateSampler();
        sampler.Add(0, TickRate, 0d);
        sampler.Add(100, TickRate, 1d);
        sampler.Add(100, TickRate, 50d);

        Assert.That(sampler.Rate, Is.EqualTo(1d).Within(1e-9));
    }

    [Test]
    public void Add_EarlierTick_ClearsTheWindow()
    {
        var sampler = new RateSampler();
        sampler.Add(500, TickRate, 0d);
        sampler.Add(600, TickRate, 1d);
        sampler.Add(400, TickRate, 1d);

        Assert.That(sampler.Rate, Is.NaN);

        sampler.Add(500, TickRate, 3d);
        Assert.That(sampler.Rate, Is.EqualTo(2d).Within(1e-9));
    }

    [Test]
    public void Add_MoreThanTheWindowAfterTheLast_ClearsTheWindow()
    {
        var sampler = new RateSampler();
        sampler.Add(0, TickRate, 0d);
        sampler.Add(100, TickRate, 1d);
        sampler.Add(100 + 501, TickRate, 1d);

        Assert.That(sampler.Rate, Is.NaN);
    }

    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void Add_NonFiniteValue_ClearsTheWindow(double value)
    {
        var sampler = new RateSampler();
        sampler.Add(0, TickRate, 0d);
        sampler.Add(100, TickRate, 1d);
        sampler.Add(200, TickRate, value);

        Assert.That(sampler.Rate, Is.NaN);

        // The next finite sample starts a new window instead of fitting across the gap.
        sampler.Add(300, TickRate, 5d);
        Assert.That(sampler.Rate, Is.NaN);
    }

    [Test]
    public void Track_NewSubject_ClearsEverySampler()
    {
        var rates = new VoxelRates();
        var first = new RateSubject(1, new AtmosSimulationId(1, 1), new VoxelAddress(new ChunkIdentity(Int3.Zero, 1), 4));
        rates.Track(first);
        foreach (var quantity in Enum.GetValues<NormalRangeQuantity>())
        {
            rates[quantity].Add(0, TickRate, 0d);
            rates[quantity].Add(100, TickRate, 1d);
        }

        rates.Track(first);
        Assert.That(rates[NormalRangeQuantity.Pressure].Rate, Is.EqualTo(1d).Within(1e-9));

        rates.Track(first with { ProjectEpoch = 2 });
        foreach (var quantity in Enum.GetValues<NormalRangeQuantity>())
            Assert.That(rates[quantity].Rate, Is.NaN, quantity.ToString());
    }
}
