using Numos.API;
using Numos.CoreSim.Solvers;

namespace Numos.CoreSim.IntegrationTests;

[TestFixture]
public sealed class NeighborKindMappingTests
{
    /// <summary>
    ///     <c>AtmosSolverChunk.ResolveNeighbors</c> casts its public kind span to the internal kind span without a
    ///     copy. Thus each pair of members must share a value, and the two types must share a size.
    /// </summary>
    [Test]
    public void AtmosVoxelNeighborKind_MatchesTheInternalNeighborKind()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                Enum.GetNames<AtmosVoxelNeighborKind>(),
                Is.EquivalentTo(Enum.GetNames<NeighborKind>()));

            foreach (string name in Enum.GetNames<NeighborKind>())
            {
                Assert.That(
                    (byte)Enum.Parse<AtmosVoxelNeighborKind>(name),
                    Is.EqualTo((byte)Enum.Parse<NeighborKind>(name)),
                    name);
            }

            Assert.That(Enum.GetUnderlyingType(typeof(AtmosVoxelNeighborKind)), Is.EqualTo(typeof(byte)));
            Assert.That(Enum.GetUnderlyingType(typeof(NeighborKind)), Is.EqualTo(typeof(byte)));
        });
    }
}