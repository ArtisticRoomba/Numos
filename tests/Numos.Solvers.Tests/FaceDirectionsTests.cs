using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class FaceDirectionsTests
{
    [TestCase(-1, 2, 1, 0, 2, 1)]
    [TestCase(1, 2, 1, 0, 2, 1)]
    [TestCase(0, -1, 1, 0, 3, 1)]
    [TestCase(0, 4, 1, 0, 0, 1)]
    [TestCase(0, 2, -1, 0, 2, 2)]
    [TestCase(0, 2, 3, 0, 2, 0)]
    public void WrapIntoNeighbor_CrossesOnlyTheSelectedFace(int x, int y, int z, int expectedX, int expectedY, int expectedZ)
    {
        var wrapped = FaceDirections.WrapIntoNeighbor(new Int3(x, y, z), new Int3(1, 4, 3));
        Assert.That(wrapped, Is.EqualTo(new Int3(expectedX, expectedY, expectedZ)));
    }
}
