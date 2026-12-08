using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class VoxelFaceDirectionsTests
{
    // The face bits must follow the solver direction table, or a stage reading bit `slot` would test the wrong face.
    [Test]
    public void Slots_FollowTheSolverDirectionTable()
    {
        var faces = new[]
        {
            VoxelFaces.NegX, VoxelFaces.PosX, VoxelFaces.NegY, VoxelFaces.PosY, VoxelFaces.NegZ, VoxelFaces.PosZ
        };

        Assert.Multiple(() =>
        {
            for (int slot = 0; slot < faces.Length; slot++)
            {
                Assert.That(VoxelFaceDirections.FromSlot(slot), Is.EqualTo(faces[slot]));
                Assert.That(faces[slot].ToSlot(), Is.EqualTo(slot));
                Assert.That(NeighborResolution.OppositeNeighborDirections[slot], Is.EqualTo(slot ^ 1));
            }

            Assert.That(NeighborResolution.NeighborDirections[0], Is.EqualTo(Numos.Maths.Int3.NegX));
            Assert.That(NeighborResolution.NeighborDirections[3], Is.EqualTo(Numos.Maths.Int3.PosY));
            Assert.That(NeighborResolution.NeighborDirections[5], Is.EqualTo(Numos.Maths.Int3.PosZ));
        });
    }

    [Test]
    public void IsFaceBlocked_IsBlockedWhenEitherSideBlocksIt()
    {
        Assert.Multiple(() =>
        {
            // The voxel blocks its +X side.
            Assert.That(VoxelFaceDirections.IsFaceBlocked(VoxelFaces.PosX, VoxelFaces.None, 1), Is.True);
            // The neighbour at +X blocks its -X side, which is the same face.
            Assert.That(VoxelFaceDirections.IsFaceBlocked(VoxelFaces.None, VoxelFaces.NegX, 1), Is.True);
            // A neighbour bit on another face does not block this one.
            Assert.That(VoxelFaceDirections.IsFaceBlocked(VoxelFaces.None, VoxelFaces.PosX, 1), Is.False);
            Assert.That(VoxelFaceDirections.IsFaceBlocked(VoxelFaces.NegX, VoxelFaces.None, 1), Is.False);
            Assert.That(VoxelFaceDirections.IsFaceBlocked(VoxelFaces.None, VoxelFaces.None, 1), Is.False);
        });
    }

    [Test]
    public void IsFaceBlocked_GivesTheSameAnswerFromEitherSide()
    {
        for (int a = 0; a <= (int)VoxelFaces.All; a++)
        for (int b = 0; b <= (int)VoxelFaces.All; b++)
        for (int slot = 0; slot < 6; slot++)
        {
            bool forward = VoxelFaceDirections.IsFaceBlocked((VoxelFaces)a, (VoxelFaces)b, slot);
            bool backward = VoxelFaceDirections.IsFaceBlocked((VoxelFaces)b, (VoxelFaces)a, slot ^ 1);
            Assert.That(backward, Is.EqualTo(forward), $"a={a} b={b} slot={slot}");
        }
    }

    [Test]
    public void ReservedBits_AreRejected()
    {
        var reserved = (VoxelFaces)0b0100_0000;
        Assert.Multiple(() =>
        {
            Assert.That(VoxelFaceDirections.IsValid(VoxelFaces.All), Is.True);
            Assert.That(VoxelFaceDirections.IsValid(reserved), Is.False);
            Assert.That(VoxelFaceDirections.IsValid((VoxelFaces)0b1000_0001), Is.False);
            Assert.Throws<ArgumentOutOfRangeException>(() => reserved.ToSlot());
            Assert.Throws<ArgumentOutOfRangeException>(() => (VoxelFaces.NegX | VoxelFaces.PosX).ToSlot());
            Assert.Throws<ArgumentOutOfRangeException>(() => VoxelFaces.None.ToSlot());
            Assert.Throws<ArgumentOutOfRangeException>(() => VoxelFaceDirections.FromSlot(6));
            Assert.Throws<ArgumentOutOfRangeException>(() => VoxelFaceDirections.IsFaceBlocked(0, 0, -1));
        });
    }
}
