using Numos.API.Generators.Common;

namespace Numos.API.Generators.Tests;

[TestFixture]
public sealed class EquatableArrayTests
{
    [Test]
    public void EmptyArray_EqualsDefaultAndHashesTheSame()
    {
        // Guards against an empty array that hashes to 17 while default hashes to 0. Equals calls the two equal, so a
        // cache keyed on the hash would treat equal models as different.
        EquatableArray<int> empty = Enumerable.Empty<int>().ToEquatableArray();
        EquatableArray<int> none = default;

        Assert.Multiple(() =>
        {
            Assert.That(empty, Is.EqualTo(none));
            Assert.That(empty.GetHashCode(), Is.EqualTo(none.GetHashCode()));
            Assert.That(EquatableArray<int>.Empty.GetHashCode(), Is.EqualTo(new EquatableArray<int>([]).GetHashCode()));
        });
    }
}
