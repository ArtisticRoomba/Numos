namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class GasPhysicsTests
{
    private static readonly float[] SpecialMoles =
    [
        float.NaN, -0f, 0f, -1f, float.Epsilon, -float.Epsilon, 1e-38f, float.PositiveInfinity,
        float.NegativeInfinity, 1e30f, 3.3f, 0.1f
    ];

    private static readonly float[] MolarHeatCapacities = [20.8f, 12.471f, 29.1f, 1e-3f, 3e4f];

    [Test]
    public void AddHeatCapacity_ScalarMatchesRunBitForBit()
    {
        // The run form is the TensorPrimitives path that a chunk refresh uses. The scalar form must give the same
        // cache bits, or a stage that sums one voxel would disagree with a refresh of the whole chunk.
        var random = new Random(1234);
        for (int length = 1; length <= 70; length++)
        {
            float[][] channels = new float[MolarHeatCapacities.Length][];
            for (int gas = 0; gas < channels.Length; gas++)
            {
                channels[gas] = new float[length];
                for (int voxel = 0; voxel < length; voxel++)
                {
                    channels[gas][voxel] = random.Next(3) == 0
                        ? SpecialMoles[random.Next(SpecialMoles.Length)]
                        : (float)(random.NextDouble() * 100d);
                }
            }

            float[] run = new float[length];
            float[] scratch = new float[length + 3];
            for (int gas = 0; gas < channels.Length; gas++)
                GasPhysics.AddHeatCapacity(channels[gas], MolarHeatCapacities[gas], scratch, run);

            for (int voxel = 0; voxel < length; voxel++)
            {
                float scalar = 0f;
                for (int gas = 0; gas < channels.Length; gas++)
                    scalar = GasPhysics.AddHeatCapacity(scalar, channels[gas][voxel], MolarHeatCapacities[gas]);

                Assert.That(
                    BitConverter.SingleToInt32Bits(scalar),
                    Is.EqualTo(BitConverter.SingleToInt32Bits(run[voxel])),
                    $"length {length}, voxel {voxel}");
            }
        }
    }

    [Test]
    public void AddHeatCapacity_NegativeAndNaNMolesAddNothing()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GasPhysics.AddHeatCapacity(5f, float.NaN, 20f), Is.EqualTo(5f));
            Assert.That(GasPhysics.AddHeatCapacity(5f, -2f, 20f), Is.EqualTo(5f));
            Assert.That(GasPhysics.AddHeatCapacity(5f, 2f, 20f), Is.EqualTo(45f));
        });
    }

    [Test]
    public void TemperatureAfterHeat_StoresOnlyFiniteAndPositiveTemperatures()
    {
        // Guards against a delta commit that stores 0 K when the energy takes the gas below absolute zero, or NaN when
        // the energy is not finite. Neither is a valid stored temperature.
        const float temperature = 300f;
        const float fallback = 293.15f;
        Assert.Multiple(() =>
        {
            Assert.That(After(200d), Is.EqualTo(310f));
            Assert.That(After(-7000d), Is.EqualTo(fallback), "below 0 K");
            Assert.That(After(-6000d), Is.EqualTo(fallback), "exactly 0 K");
            Assert.That(After(double.NaN), Is.EqualTo(temperature));
            Assert.That(After(double.PositiveInfinity), Is.EqualTo(temperature));
            Assert.That(After(double.NegativeInfinity), Is.EqualTo(temperature));

            // 1e300 J over 20 J/K fits in a double but not in a float, so the cast gives infinity.
            Assert.That(After(1e300d), Is.EqualTo(temperature));
        });

        static float After(double heat)
        {
            return GasPhysics.TemperatureAfterHeat(temperature, 20f, heat, fallback);
        }
    }
}
