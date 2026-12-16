using Numos.CoreSim.Datatypes.Primitives;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class VoxelFacePickerTests
{
    [SetUp]
    public void SetUp()
    {
        Locale.SetCulture();
    }

    [Test]
    public void Net_HasEachFaceOnceInSlotOrder_InDistinctCellsInsideTheGrid()
    {
        IReadOnlyList<(VoxelFaces Face, string Label, int Column, int Row)> net = VoxelFacePicker.Net;

        Assert.That(net.Select(entry => (entry.Face, entry.Label)), Is.EqualTo(VoxelFaceLabels.Faces));
        Assert.That(net.Select(entry => (entry.Column, entry.Row)), Is.Unique);
        Assert.That(
            net,
            Has.All.Matches<(VoxelFaces Face, string Label, int Column, int Row)>(entry =>
                entry.Column is >= 0 and < VoxelFacePicker.Columns && entry.Row is >= 0 and < VoxelFacePicker.Rows));
    }

    [Test]
    public void Net_NeverPutsOppositeFacesSideBySide()
    {
        // Opposite faces are slots 2k and 2k + 1. On a cube net they never share an edge, or the net would not fold.
        IReadOnlyList<(VoxelFaces Face, string Label, int Column, int Row)> net = VoxelFacePicker.Net;
        for (int a = 0; a < net.Count; a++)
        {
            int b = a ^ 1;
            int distance = Math.Abs(net[a].Column - net[b].Column) + Math.Abs(net[a].Row - net[b].Row);
            Assert.That(distance, Is.GreaterThan(1), $"{net[a].Label} touches {net[b].Label}");
        }
    }

    [TestCase(VoxelFaces.None, VoxelFaces.All)]
    [TestCase(VoxelFaces.All, VoxelFaces.None)]
    [TestCase(VoxelFaces.NegX | VoxelFaces.PosZ, VoxelFaces.PosX | VoxelFaces.NegY | VoxelFaces.PosY | VoxelFaces.NegZ)]
    public void Invert_KeepsTheResultInsideAll(VoxelFaces faces, VoxelFaces expected)
    {
        Assert.That(VoxelFacePicker.Invert(faces), Is.EqualTo(expected));
    }

    [TestCase("Set", VoxelFaces.NegX | VoxelFaces.PosZ, "-X, +Z")]
    [TestCase("Block", VoxelFaces.NegX, "Block -X")]
    [TestCase("Unblock", VoxelFaces.NegX, "Unblock -X")]
    [TestCase("Set", VoxelFaces.None, "none")]
    public void FormatSummary_PutsTheModeWordBeforeTheFaces(string mode, VoxelFaces faces, string expected)
    {
        Assert.That(
            VoxelFacePicker.FormatSummary(faces, Enum.Parse<BlockedFacesEditMode>(mode)),
            Is.EqualTo(expected));
    }

    [TestCase(true, 0f, "Blocked")]
    [TestCase(true, 1f, "Blocked")]
    [TestCase(true, null, "Blocked")]
    [TestCase(false, 0f, "BlockedByNeighbour")]
    [TestCase(false, 0.18f, "PartOpen")]
    [TestCase(false, 1f, "Open")]
    [TestCase(false, null, "Open")]
    public void GetStateLook_OwnBitWinsOverTheFactor(bool ownBlocked, float? factor, string expected)
    {
        Assert.That(
            VoxelFacePicker.GetStateLook(ownBlocked, factor),
            Is.EqualTo(Enum.Parse<VoxelFacePicker.FaceStateLook>(expected)));
    }

    [Test]
    public void FaceSelectionSummary_From_SplitsEveryFromAny()
    {
        var summary = FaceSelectionSummary.From(
            [VoxelFaces.NegX | VoxelFaces.PosZ, VoxelFaces.NegX, VoxelFaces.NegX | VoxelFaces.PosY]);

        Assert.That(
            summary,
            Is.EqualTo(
                new FaceSelectionSummary(
                    VoxelFaces.NegX,
                    VoxelFaces.NegX | VoxelFaces.PosY | VoxelFaces.PosZ,
                    3)));
    }

    [Test]
    public void FaceSelectionSummary_From_NoMasks_IsEmpty()
    {
        // Every starts as All, so an empty set must not report all six faces.
        Assert.That(FaceSelectionSummary.From([]), Is.EqualTo(new FaceSelectionSummary(VoxelFaces.None, VoxelFaces.None, 0)));
    }

    [TestCase("Set", VoxelFaces.NegX, VoxelFaces.NegX | VoxelFaces.PosX, VoxelFaces.PosX)]
    [TestCase("Set", VoxelFaces.NegX | VoxelFaces.PosZ, VoxelFaces.None, VoxelFaces.NegX | VoxelFaces.PosZ)]
    [TestCase("Block", VoxelFaces.NegX, VoxelFaces.NegX | VoxelFaces.PosX, VoxelFaces.PosX)]
    [TestCase("Unblock", VoxelFaces.NegX, VoxelFaces.NegX | VoxelFaces.PosX, VoxelFaces.NegX)]
    [TestCase("Unblock", VoxelFaces.None, VoxelFaces.All, VoxelFaces.None)]
    public void GetPreviewChanges_IsTheFacesThatFlip(string mode, VoxelFaces now, VoxelFaces draft, VoxelFaces expected)
    {
        Assert.That(
            VoxelFacePicker.GetPreviewChanges(now, draft, Enum.Parse<BlockedFacesEditMode>(mode)),
            Is.EqualTo(expected));
    }
}