using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.SimDrawer.Tests;

[TestFixture]
public sealed class FaceDataFrameTests
{
    [Test]
    public void GetRequiredSnapshotFields_AddsFaceFieldsOnlyWhenAsked()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());

        Assert.Multiple(() =>
        {
            Assert.That(
                builder.GetRequiredSnapshotFields(BuiltInVisualizationIds.Temperature),
                Is.EqualTo(AtmosChunkSnapshotFields.VoxelClassification | AtmosChunkSnapshotFields.Temperature));

            Assert.That(
                builder.GetRequiredSnapshotFields(BuiltInVisualizationIds.Permeability),
                Is.EqualTo(AtmosChunkSnapshotFields.VoxelClassification | AtmosChunkSnapshotFields.Permeability));

            Assert.That(
                builder.GetRequiredSnapshotFields(
                    BuiltInVisualizationIds.Temperature,
                    VisualizationDataRequirements.BlockedFaces),
                Is.EqualTo(
                    AtmosChunkSnapshotFields.VoxelClassification |
                    AtmosChunkSnapshotFields.Temperature |
                    AtmosChunkSnapshotFields.BlockedFaces));
        });
    }

    [Test]
    public void BuildSimulation_CarriesFaceDataOnEveryCellWhenAsked()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(
            new AtmosChunkVersion(1, 1),
            [VoxelFaces.PosX, VoxelFaces.None, (VoxelFaces)0xC0 | VoxelFaces.NegY],
            [1f, 0.25f, 1f],
            [1, 1, VoxelClassification.RoomSolid]);

        var plain = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Temperature, 1);
        var withFaces = builder.BuildSimulation(
            [snapshot],
            BuiltInVisualizationIds.Temperature,
            2,
            additionalData: VisualizationDataRequirements.BlockedFaces | VisualizationDataRequirements.Permeability);

        var plainChunk = plain.Chunks.Values.Single();
        var chunk = withFaces.Chunks.Values.Single();
        Assert.Multiple(() =>
        {
            Assert.That(plainChunk.FaceData, Is.EqualTo(VisualizationDataRequirements.None));
            Assert.That(plainChunk.FaceDataVersion, Is.Zero);
            Assert.That(plainChunk.GetCell(0).BlockedFaces, Is.EqualTo(VoxelFaces.None));
            Assert.That(plainChunk.GetCell(1).Permeability, Is.NaN);

            Assert.That(
                chunk.FaceData,
                Is.EqualTo(VisualizationDataRequirements.BlockedFaces | VisualizationDataRequirements.Permeability));

            Assert.That(chunk.FaceDataVersion, Is.Not.Zero);
            Assert.That(chunk.GetCell(0).BlockedFaces, Is.EqualTo(VoxelFaces.PosX));
            Assert.That(chunk.GetCell(1).Permeability, Is.EqualTo(0.25f));
            // The solid cell is hidden under temperature but keeps its face data. Reserved bits are dropped.
            Assert.That(chunk.GetCell(2).IsVisible, Is.False);
            Assert.That(chunk.GetCell(2).BlockedFaces, Is.EqualTo(VoxelFaces.NegY));
        });
    }

    [Test]
    public void BuildSimulation_ReusesAChunkOnlyForTheSameFaceData()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(
            new AtmosChunkVersion(1, 1),
            [VoxelFaces.PosX, VoxelFaces.None, VoxelFaces.None],
            [1f, 1f, 1f]);

        var first = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Temperature, 1);
        var same = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Temperature, 2, first);
        var withFaces = builder.BuildSimulation(
            [snapshot],
            BuiltInVisualizationIds.Temperature,
            3,
            same,
            additionalData: VisualizationDataRequirements.BlockedFaces);

        Assert.Multiple(() =>
        {
            Assert.That(same.Chunks.Values.Single(), Is.SameAs(first.Chunks.Values.Single()));
            Assert.That(withFaces.Chunks.Values.Single(), Is.Not.SameAs(same.Chunks.Values.Single()));
            Assert.That(withFaces.Chunks.Values.Single().GetCell(0).BlockedFaces, Is.EqualTo(VoxelFaces.PosX));
        });
    }

    [Test]
    public void BuildSimulation_FaceDataVersionFollowsTheFaces()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        const VisualizationDataRequirements faces = VisualizationDataRequirements.BlockedFaces;
        var open = CreateSnapshot(new AtmosChunkVersion(1, 1), [VoxelFaces.None, VoxelFaces.None, VoxelFaces.None], [1f, 1f, 1f]);
        var blocked = CreateSnapshot(new AtmosChunkVersion(1, 2), [VoxelFaces.PosX, VoxelFaces.None, VoxelFaces.None], [1f, 1f, 1f]);
        var openAgain = CreateSnapshot(new AtmosChunkVersion(1, 3), [VoxelFaces.None, VoxelFaces.None, VoxelFaces.None], [1f, 1f, 1f]);

        ulong first = Version(builder.BuildSimulation([open], BuiltInVisualizationIds.Temperature, 1, additionalData: faces));
        ulong second = Version(builder.BuildSimulation([blocked], BuiltInVisualizationIds.Temperature, 2, additionalData: faces));
        ulong third = Version(builder.BuildSimulation([openAgain], BuiltInVisualizationIds.Temperature, 3, additionalData: faces));

        Assert.Multiple(() =>
        {
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(third, Is.EqualTo(first));
        });
    }

    [Test]
    public void BuildSimulation_RejectsASnapshotWithoutTheRequestedFaceField()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(default, null, null);

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => builder.BuildSimulation(
                [snapshot],
                BuiltInVisualizationIds.Permeability,
                1));

            Assert.Throws<ArgumentException>(() => builder.BuildSimulation(
                [snapshot],
                BuiltInVisualizationIds.Temperature,
                1,
                additionalData: VisualizationDataRequirements.BlockedFaces));
        });
    }

    [Test]
    public void PermeabilityVisualization_UsesAUnitRangeAndHidesSolids()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(
            default,
            null,
            [0.5f, 0.5f, 1f],
            [1, 1, VoxelClassification.RoomSolid]);

        var frame = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Permeability, 1);
        var chunk = frame.Chunks.Values.Single();

        Assert.Multiple(() =>
        {
            Assert.That(frame.Visualization.Range.Minimum, Is.Zero);
            Assert.That(frame.Visualization.Range.Maximum, Is.EqualTo(1f));
            Assert.That(chunk.GetCell(0).IsVisible, Is.True);
            Assert.That(chunk.GetCell(0).Permeability, Is.EqualTo(0.5f));
            Assert.That(chunk.GetCell(2).IsVisible, Is.False);
        });
    }

    [TestCase(SliceAxis.Z, VoxelFaces.PosX, SliceCellSides.PositiveU)]
    [TestCase(SliceAxis.Z, VoxelFaces.NegY | VoxelFaces.PosZ, SliceCellSides.NegativeV | SliceCellSides.OutOfPage)]
    [TestCase(SliceAxis.Z, VoxelFaces.PosZ, SliceCellSides.OutOfPage)]
    [TestCase(SliceAxis.Z, VoxelFaces.NegZ, SliceCellSides.IntoPage)]
    [TestCase(SliceAxis.Z, VoxelFaces.NegZ | VoxelFaces.PosZ, SliceCellSides.OutOfPage | SliceCellSides.IntoPage)]
    [TestCase(SliceAxis.X, VoxelFaces.NegX, SliceCellSides.OutOfPage)]
    [TestCase(SliceAxis.X, VoxelFaces.PosX, SliceCellSides.IntoPage)]
    [TestCase(SliceAxis.X, VoxelFaces.NegX | VoxelFaces.PosX, SliceCellSides.OutOfPage | SliceCellSides.IntoPage)]
    [TestCase(SliceAxis.Y, VoxelFaces.NegY, SliceCellSides.OutOfPage)]
    [TestCase(SliceAxis.Y, VoxelFaces.PosY, SliceCellSides.IntoPage)]
    [TestCase(SliceAxis.Y, VoxelFaces.NegY | VoxelFaces.PosY, SliceCellSides.OutOfPage | SliceCellSides.IntoPage)]
    [TestCase(SliceAxis.X, VoxelFaces.NegZ | VoxelFaces.PosY, SliceCellSides.NegativeU | SliceCellSides.PositiveV)]
    [TestCase(SliceAxis.Y, VoxelFaces.PosZ | VoxelFaces.NegX, SliceCellSides.PositiveV | SliceCellSides.NegativeU)]
    [TestCase(SliceAxis.Y, VoxelFaces.None, SliceCellSides.None)]
    public void ProjectFacesOntoSlice_MatchesTheSliceAxes(SliceAxis axis, VoxelFaces faces, SliceCellSides expected)
    {
        Assert.That(SimulationFrameBuilder.ProjectFacesOntoSlice(axis, faces), Is.EqualTo(expected));
    }

    [TestCase(SliceAxis.X, VoxelFaces.NegX, VoxelFaces.PosX)]
    [TestCase(SliceAxis.Y, VoxelFaces.NegY, VoxelFaces.PosY)]
    [TestCase(SliceAxis.Z, VoxelFaces.PosZ, VoxelFaces.NegZ)]
    public void GetSliceAxisFaces_PointsOutOfThePageAlongUCrossV(SliceAxis axis, VoxelFaces outOfPage, VoxelFaces intoPage)
    {
        Assert.That(SimulationFrameBuilder.GetSliceAxisFaces(axis), Is.EqualTo((outOfPage, intoPage)));
    }

    [Test]
    public void GetSliceAxisFaces_MatchesTheCrossProductOfTheSliceAxes()
    {
        // Screen right is +U and screen up is +V, so the face toward the viewer points along U x V.
        foreach (var axis in new[] { SliceAxis.X, SliceAxis.Y, SliceAxis.Z })
        {
            var origin = SimulationFrameBuilder.MapSliceToLocal(axis, 0, 0, 0);
            var stepU = SimulationFrameBuilder.MapSliceToLocal(axis, 0, 1, 0);
            var stepV = SimulationFrameBuilder.MapSliceToLocal(axis, 0, 0, 1);
            (int x, int y, int z) u = (stepU.x - origin.x, stepU.y - origin.y, stepU.z - origin.z);
            (int x, int y, int z) v = (stepV.x - origin.x, stepV.y - origin.y, stepV.z - origin.z);
            (int x, int y, int z) normal = (u.y * v.z - u.z * v.y, u.z * v.x - u.x * v.z, u.x * v.y - u.y * v.x);
            var expected = normal switch
            {
                (1, 0, 0) => VoxelFaces.PosX,
                (-1, 0, 0) => VoxelFaces.NegX,
                (0, 1, 0) => VoxelFaces.PosY,
                (0, -1, 0) => VoxelFaces.NegY,
                (0, 0, 1) => VoxelFaces.PosZ,
                _ => VoxelFaces.NegZ
            };

            Assert.That(SimulationFrameBuilder.GetSliceAxisFaces(axis).OutOfPage, Is.EqualTo(expected), axis.ToString());
        }
    }

    [Test]
    public void ProjectFacesOntoSlice_AgreesWithTheSliceCoordinates()
    {
        // A +U step in the slice must land on the voxel that the +U face points at, for every axis.
        foreach (var axis in new[] { SliceAxis.X, SliceAxis.Y, SliceAxis.Z })
        {
            var origin = SimulationFrameBuilder.MapSliceToLocal(axis, 0, 0, 0);
            var stepU = SimulationFrameBuilder.MapSliceToLocal(axis, 0, 1, 0);
            var stepV = SimulationFrameBuilder.MapSliceToLocal(axis, 0, 0, 1);
            var faceU = FaceToward(origin, stepU);
            var faceV = FaceToward(origin, stepV);

            Assert.Multiple(() =>
            {
                Assert.That(SimulationFrameBuilder.ProjectFacesOntoSlice(axis, faceU), Is.EqualTo(SliceCellSides.PositiveU));
                Assert.That(SimulationFrameBuilder.ProjectFacesOntoSlice(axis, faceV), Is.EqualTo(SliceCellSides.PositiveV));
            });
        }
    }

    private static VoxelFaces FaceToward((int x, int y, int z) from, (int x, int y, int z) to)
    {
        if (to.x > from.x)
            return VoxelFaces.PosX;

        return to.y > from.y ? VoxelFaces.PosY : VoxelFaces.PosZ;
    }

    private static ulong Version(SimulationDrawData frame)
    {
        return frame.Chunks.Values.Single().FaceDataVersion;
    }

    private static AtmosChunkSnapshot CreateSnapshot(
        AtmosChunkVersion version,
        VoxelFaces[]? blockedFaces,
        float[]? permeability,
        int[]? rooms = null)
    {
        const int count = 3;
        return new AtmosChunkSnapshot
        {
            Version = version,
            GridPosition = Int3.Zero,
            Dimensions = new Int3(count, 1, 1),
            TotalPressure = [100f, 100f, 100f],
            Temperature = [290f, 300f, 310f],
            VoxelRoomMap = rooms ?? [1, 1, 1],
            Gases = [],
            BlockedFaces = blockedFaces ?? [],
            Permeability = permeability ?? [],
            ActiveAirCount = count
        };
    }
}