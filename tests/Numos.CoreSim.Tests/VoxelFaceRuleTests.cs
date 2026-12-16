using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     The face rule on chunk data, and the in-chunk neighbour resolution that applies its blocked faces. Each test
///     uses a 4x1x1 row of voxels and checks the face between x = 1 and x = 2 (slot 1 from x = 1, slot 0 from x = 2).
/// </summary>
[TestFixture]
public sealed class VoxelFaceRuleTests
{
    private const int PosXSlot = 1;
    private const int NegXSlot = 0;

    private static AtmosChunk CreateRow()
    {
        var chunk = new AtmosChunk(4, 1, 1);
        chunk.InitializeConstructed(Int3.Zero);
        return chunk;
    }

    private static (float Forward, float Backward) Face(AtmosChunk chunk)
    {
        return (
            VoxelFaceRule.GetFaceFactor(chunk, 1, chunk, 2, PosXSlot),
            VoxelFaceRule.GetFaceFactor(chunk, 2, chunk, 1, NegXSlot));
    }

    [Test]
    public void OpenAirFace_IsOne()
    {
        Assert.That(Face(CreateRow()), Is.EqualTo((1f, 1f)));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void SolidOnEitherSide_ClosesTheFace(int solid)
    {
        var chunk = CreateRow();
        chunk.SetVoxelClassification((ushort)solid, VoxelClassification.RoomSolid);

        Assert.That(Face(chunk), Is.EqualTo((0f, 0f)));
    }

    [Test]
    public void TwoVoids_ShareNoFace_ButVoidBesideAirIsOpen()
    {
        var chunk = CreateRow();
        chunk.SetVoxelClassification(2, VoxelClassification.RoomVoid);
        var voidBesideAir = Face(chunk);
        chunk.SetVoxelClassification(1, VoxelClassification.RoomVoid);

        Assert.Multiple(() =>
        {
            Assert.That(voidBesideAir, Is.EqualTo((1f, 1f)));
            Assert.That(Face(chunk), Is.EqualTo((0f, 0f)));
        });
    }

    // Either voxel's own bit closes the shared face, and a bit on another face leaves it open.
    [TestCase(1, VoxelFaces.PosX, 0f)]
    [TestCase(2, VoxelFaces.NegX, 0f)]
    [TestCase(1, VoxelFaces.NegX, 1f)]
    [TestCase(2, VoxelFaces.PosX, 1f)]
    public void MaskOnEitherSide_ClosesOnlyItsFace(int voxel, VoxelFaces faces, float expected)
    {
        var chunk = CreateRow();
        chunk.SetBlockedFaces((ushort)voxel, faces);

        Assert.That(Face(chunk), Is.EqualTo((expected, expected)));
    }

    [Test]
    public void Permeability_GivesTheHarmonicMean_FromBothSides()
    {
        var chunk = CreateRow();
        chunk.SetPermeability(1, 0.2f);
        chunk.SetPermeability(2, 0.6f);
        float expected = VoxelPermeability.FaceFactor(0.2f, 0.6f);

        Assert.That(Face(chunk), Is.EqualTo((expected, expected)));
    }

    [Test]
    public void CrossChunkFace_ReadsTheNeighborChunk()
    {
        var left = CreateRow();
        var right = new AtmosChunk(4, 1, 1);
        right.InitializeConstructed(Int3.PosX);
        left.SetPermeability(3, 0.5f);
        right.SetBlockedFaces(1, VoxelFaces.NegX);

        float open = VoxelFaceRule.GetFaceFactor(left, 3, right, 0, PosXSlot);
        right.SetPermeability(0, 0.25f);
        float porous = VoxelFaceRule.GetFaceFactor(right, 0, left, 3, NegXSlot);
        right.SetBlockedFaces(0, VoxelFaces.NegX);
        float blocked = VoxelFaceRule.GetFaceFactor(left, 3, right, 0, PosXSlot);

        Assert.Multiple(() =>
        {
            // The open-air side of the face still sees the left voxel's permeability.
            Assert.That(open, Is.EqualTo(VoxelPermeability.FaceFactor(0.5f, 1f)));
            Assert.That(porous, Is.EqualTo(VoxelPermeability.FaceFactor(0.25f, 0.5f)));
            Assert.That(blocked, Is.Zero);
        });
    }

    [Test]
    public void ResolveNeighbors_ReportsAMaskBlockedFaceAsBlocked()
    {
        var chunk = CreateRow();
        chunk.SetBlockedFaces(1, VoxelFaces.PosX);
        chunk.SetBlockedFaces(3, VoxelFaces.PosX);
        Span<ushort> indices = stackalloc ushort[6];
        Span<NeighborKind> kinds = stackalloc NeighborKind[6];

        int fromLeft = NeighborResolution.ResolveNeighbors(chunk, new Int3(1, 0, 0), indices, kinds, 0);
        NeighborKind[] leftKinds = kinds.ToArray();
        int fromRight = NeighborResolution.ResolveNeighbors(chunk, new Int3(2, 0, 0), indices, kinds, 0);
        NeighborKind[] rightKinds = kinds.ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(fromLeft, Is.EqualTo(1));
            Assert.That(leftKinds[NegXSlot], Is.EqualTo(NeighborKind.Air));
            Assert.That(leftKinds[PosXSlot], Is.EqualTo(NeighborKind.Blocked));
            // The voxel at x = 2 stores no mask, but the face it shares with x = 1 is still blocked.
            Assert.That(fromRight, Is.EqualTo(1));
            Assert.That(rightKinds[NegXSlot], Is.EqualTo(NeighborKind.Blocked));
            Assert.That(rightKinds[PosXSlot], Is.EqualTo(NeighborKind.Air));
        });
    }
}