using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class VoxelFaceLabelsTests
{
    [TestCase(VoxelFaces.None, "none")]
    [TestCase(VoxelFaces.PosX, "+X")]
    [TestCase(VoxelFaces.NegX | VoxelFaces.PosZ, "-X, +Z")]
    [TestCase(VoxelFaces.All, "-X, +X, -Y, +Y, -Z, +Z")]
    [TestCase((VoxelFaces)0b1100_0010, "+X")]
    public void Format_ListsSetFacesInSlotOrder(VoxelFaces faces, string expected)
    {
        Assert.That(VoxelFaceLabels.Format(faces, "none"), Is.EqualTo(expected));
    }

    [Test]
    public void Faces_FollowTheSlotOrderOfTheCore()
    {
        for (int slot = 0; slot < 6; slot++)
            Assert.That(VoxelFaceLabels.Faces[slot].Face, Is.EqualTo(VoxelFaceDirections.FromSlot(slot)), $"slot {slot}");
    }

    [TestCase(1f, "1")]
    [TestCase(0.02f, "0.02")]
    [TestCase(0.001f, "0.001")]
    public void FormatPermeability_UsesUpToThreeDecimals(float value, string expected)
    {
        Assert.That(VoxelFaceLabels.FormatPermeability(value), Is.EqualTo(expected));
    }
}
