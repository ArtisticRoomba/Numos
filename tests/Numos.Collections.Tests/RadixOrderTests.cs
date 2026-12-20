namespace Numos.Collections.Tests;

[TestFixture]
public sealed class RadixOrderTests
{
    [Test]
    public void Sort_MatchesStableKeyOrderAcrossBufferReuse()
    {
        var order = new RadixOrder();
        var random = new Random(1024);
        Check([]);
        Check([ulong.MaxValue]);
        Check([0, 0, 1, ulong.MaxValue]);
        Check([1UL << 63, 1, 1, 0, 1UL << 63, ulong.MaxValue]);
        Check([1UL << 48, 1UL << 16, 1UL << 8, 1UL << 16, 0, ulong.MaxValue]);
        Check(Enumerable.Range(0, 2048).Select(value => (ulong)(2048 - value)).ToArray());
        for (int shift = 0; shift < 64; shift += 8)
        {
            Check(Enumerable.Range(0, 257).Select(_ => (ulong)random.Next(12) << shift).ToArray());
            Check(Enumerable.Range(0, 257).Select(_ => (ulong)random.NextInt64() << 1 | 1).ToArray());
        }

        Check([2, 1]);
        Check([]);
        Assert.Throws<ArgumentOutOfRangeException>(() => order.GetKeys(-1));
        return;

        void Check(ulong[] keys)
        {
            keys.CopyTo(order.GetKeys(keys.Length));
            int[] expected = Enumerable.Range(0, keys.Length).OrderBy(index => keys[index]).ToArray();
            Assert.That(order.Sort().ToArray(), Is.EqualTo(expected));
            Assert.That(order.Sort().ToArray(), Is.EqualTo(expected));
        }
    }
}