using System.Collections.Immutable;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Viewer.Rendering;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class VoxelFaceToolsTests
{
    [SetUp]
    public void SetUp()
    {
        // Describe reads the locale, and the fixture must not depend on another fixture setting it first.
        Locale.SetCulture("en");
    }

    private static readonly Int3 Dimensions = new(4, 1, 1);

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(
            new WorkbenchProjectOptions("Faces", 4, 1, 1, false, TickRate: 20),
            config => config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 1f }));

        session.AddChunk(Int3.Zero, 1);
        return session;
    }

    [TestCase("Set", VoxelFaces.NegX | VoxelFaces.PosY, VoxelFaces.PosX, VoxelFaces.PosX)]
    [TestCase("Block", VoxelFaces.NegX, VoxelFaces.PosX, VoxelFaces.NegX | VoxelFaces.PosX)]
    [TestCase("Unblock", VoxelFaces.NegX | VoxelFaces.PosX, VoxelFaces.PosX, VoxelFaces.NegX)]
    [TestCase("Set", VoxelFaces.None, (VoxelFaces)0xC1, VoxelFaces.NegX)]
    public void Combine_AppliesTheMode(
        string mode,
        VoxelFaces current,
        VoxelFaces draft,
        VoxelFaces expected)
    {
        Assert.That(VoxelFaceEdits.Combine(current, draft, Enum.Parse<BlockedFacesEditMode>(mode)), Is.EqualTo(expected));
    }

    [Test]
    public void SetBlockedFaces_SkipsSolidAndVoidVoxelsAndEditsTheRest()
    {
        using var session = CreateSession();
        var cells = Enumerable.Range(0, 4).Select(x => session.GetCell(Int3.Zero, x, 0, 0)).ToArray();
        session.SetVoxelClassification(cells[0], VoxelClassification.RoomSolid);
        session.SetVoxelClassification(cells[3], VoxelClassification.RoomVoid);
        session.SetVoxelBlockedFaces(cells[2], VoxelFaces.PosZ);
        int before = session.Timeline!.Operations.Count;

        var result = VoxelFaceEdits.SetBlockedFaces(
            session,
            [cells[2], cells[3], cells[1], cells[0], cells[3], cells[2]],
            VoxelFaces.NegX,
            BlockedFacesEditMode.Block,
            Dimensions,
            null);

        var edits = session.Timeline.Operations.Skip(before)
            .Select(entry => (SetVoxelBlockedFacesOperation)((AtmosWorldSimulationOperation)entry.Operation).Operation)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new VoxelFaceEditResult(2, 2)));
            Assert.That(edits.Select(edit => edit.LocalVoxelIndex), Is.EqualTo(new ushort[] { 1, 2 }));
            Assert.That(session.GetVoxelFaceState(cells[1]).BlockedFaces, Is.EqualTo(VoxelFaces.NegX));
            // Block keeps the face the voxel already blocked.
            Assert.That(session.GetVoxelFaceState(cells[2]).BlockedFaces, Is.EqualTo(VoxelFaces.NegX | VoxelFaces.PosZ));
        });
    }

    [Test]
    public void SetBlockedFaces_SetOnABoxRecordsOneBoxOperationAndCountsTheSkippedWall()
    {
        using var session = CreateSession();
        var cells = Enumerable.Range(0, 4).Select(x => session.GetCell(Int3.Zero, x, 0, 0)).ToArray();
        session.SetVoxelClassification(cells[0], VoxelClassification.RoomSolid);
        int before = session.Timeline!.Operations.Count;

        var result = VoxelFaceEdits.SetBlockedFaces(
            session,
            cells,
            VoxelFaces.PosY,
            BlockedFacesEditMode.Set,
            Dimensions,
            null);

        var added = session.Timeline.Operations.Skip(before).ToArray();
        Assert.Multiple(() =>
        {
            // One box operation for the four voxels, not one SetVoxelBlockedFaces per voxel.
            Assert.That(added, Has.Length.EqualTo(1));
            Assert.That(
                ((AtmosWorldSimulationOperation)added[0].Operation).Operation,
                Is.InstanceOf<EditVoxelBoxOperation>());

            Assert.That(result, Is.EqualTo(new VoxelFaceEditResult(3, 1)));
            Assert.That(session.GetVoxelFaceData(cells[3]).BlockedFaces, Is.EqualTo(VoxelFaces.PosY));
        });
    }

    [Test]
    public void SetPermeability_OnABoxRecordsOneBoxOperation()
    {
        using var session = CreateSession();
        var cells = Enumerable.Range(1, 3).Select(x => session.GetCell(Int3.Zero, x, 0, 0)).ToArray();
        int before = session.Timeline!.Operations.Count;

        var result = VoxelFaceEdits.SetPermeability(session, cells, 0.25f, Dimensions, null);

        Assert.Multiple(() =>
        {
            Assert.That(session.Timeline.Operations.Count - before, Is.EqualTo(1));
            Assert.That(result, Is.EqualTo(new VoxelFaceEditResult(3, 0)));
            Assert.That(session.GetVoxelFaceData(cells[0]).Permeability, Is.EqualTo(0.25f));
            Assert.That(session.GetVoxelFaceData(session.GetCell(Int3.Zero, 0, 0, 0)).Permeability, Is.EqualTo(1f));
        });
    }

    [Test]
    public void SetPermeability_CompactsBoxesBeforeEditingDistinctAirRemainders()
    {
        using var session = CreateSession();
        session.AddChunk(Int3.PosX, 1);
        var solid = session.GetCell(Int3.PosX, 0, 0, 0);
        var boxedAir = session.GetCell(Int3.PosX, 1, 0, 0);
        var voidCell = session.GetCell(Int3.Zero, 2, 0, 0);
        var first = session.GetCell(Int3.Zero, 3, 0, 0);
        var second = session.GetCell(Int3.Zero, 0, 0, 0);
        session.SetVoxelClassification(solid, VoxelClassification.RoomSolid);
        session.SetVoxelClassification(voidCell, VoxelClassification.RoomVoid);
        int before = session.Timeline!.Operations.Count;

        var result = VoxelFaceEdits.SetPermeability(
            session, [first, solid, voidCell, second, boxedAir, first, voidCell, solid], 0.25f, Dimensions, null);

        var edits = session.Timeline.Operations.Skip(before)
            .Select(entry => ((AtmosWorldSimulationOperation)entry.Operation).Operation)
            .ToArray();
        Assert.That(edits, Has.Length.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new VoxelFaceEditResult(3, 2)));
            Assert.That(edits[0], Is.TypeOf<EditVoxelBoxOperation>());
            Assert.That(edits[1..], Is.EqualTo(new AtmosOperation[]
            {
                new SetVoxelPermeabilityOperation(Int3.Zero, first.LocalIndex, 0.25f),
                new SetVoxelPermeabilityOperation(Int3.Zero, second.LocalIndex, 0.25f)
            }));
            Assert.That(session.GetVoxelFaceData(boxedAir).Permeability, Is.EqualTo(0.25f));
        });
    }

    [Test]
    public void SetBlockedFaces_BlockOnABoxKeepsEachVoxelsOwnMask()
    {
        using var session = CreateSession();
        var cells = Enumerable.Range(0, 4).Select(x => session.GetCell(Int3.Zero, x, 0, 0)).ToArray();
        session.SetVoxelBlockedFaces(cells[1], VoxelFaces.NegZ);
        int before = session.Timeline!.Operations.Count;

        var result = VoxelFaceEdits.SetBlockedFaces(
            session,
            cells,
            VoxelFaces.PosX,
            BlockedFacesEditMode.Block,
            Dimensions,
            null);

        Assert.Multiple(() =>
        {
            // A box edit would give every voxel the same mask, so Block stays per voxel.
            Assert.That(session.Timeline.Operations.Count - before, Is.EqualTo(4));
            Assert.That(result, Is.EqualTo(new VoxelFaceEditResult(4, 0)));
            Assert.That(session.GetVoxelFaceData(cells[1]).BlockedFaces, Is.EqualTo(VoxelFaces.NegZ | VoxelFaces.PosX));
            Assert.That(session.GetVoxelFaceData(cells[2]).BlockedFaces, Is.EqualTo(VoxelFaces.PosX));
        });
    }

    [Test]
    public void TryGetFilledBox_FindsOnlyABoxTheCellsFill()
    {
        var dimensions = new Int3(4, 2, 1);
        VoxelCell Cell(int x, int y) => new(new Int3(1, 0, 0), (ushort)(x + 4 * y));

        bool filled = VoxelFaceEdits.TryGetFilledBox(
            new Int3(1, 0, 0),
            [Cell(1, 0), Cell(2, 0), Cell(1, 1), Cell(2, 1)],
            dimensions,
            out var box);

        bool gap = VoxelFaceEdits.TryGetFilledBox(new Int3(1, 0, 0), [Cell(0, 0), Cell(2, 0)], dimensions, out _);

        Assert.Multiple(() =>
        {
            Assert.That(filled, Is.True);
            Assert.That(box, Is.EqualTo(new VoxelBox(new Int3(5, 0, 0), new Int3(6, 1, 0))));
            Assert.That(gap, Is.False);
        });
    }

    [Test]
    public void SetBlockedFaces_UnblockClearsOnlyTheDraftFaces()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 1, 0, 0);
        session.SetVoxelBlockedFaces(cell, VoxelFaces.All);

        VoxelFaceEdits.SetBlockedFaces(
            session,
            [cell],
            VoxelFaces.PosX | VoxelFaces.NegX,
            BlockedFacesEditMode.Unblock,
            Dimensions,
            null);

        Assert.That(
            session.GetVoxelFaceState(cell).BlockedFaces,
            Is.EqualTo(VoxelFaces.All & ~(VoxelFaces.PosX | VoxelFaces.NegX)));
    }

    [Test]
    public void SetPermeability_OnASolidVoxelEditsNothingAndReportsAnError()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 0, 0, 0);
        session.SetVoxelClassification(cell, VoxelClassification.RoomSolid);
        int errorsBefore = session.Log.UnseenErrorCount;

        var result = VoxelFaceEdits.SetPermeability(session, [cell], 0.1f, Dimensions, null);
        var feedback = VoxelFaceEdits.Describe("Set permeability to 0.1 for", result);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.EqualTo(new VoxelFaceEditResult(0, 1)));
            Assert.That(feedback.IsError, Is.True);
            Assert.That(feedback.Message, Is.EqualTo("Nothing changed: the voxel is solid or void."));
            // The session never saw the solid voxel, so it logged nothing. The viewer logs the feedback instead.
            Assert.That(session.Log.UnseenErrorCount, Is.EqualTo(errorsBefore));
        });
    }

    [Test]
    public void GasVolumeEdits_SkipSolidAndVoidVoxelsAndEditDistinctAirInOrder()
    {
        using var session = CreateSession();
        var solid = session.GetCell(Int3.Zero, 0, 0, 0);
        var first = session.GetCell(Int3.Zero, 1, 0, 0);
        var second = session.GetCell(Int3.Zero, 2, 0, 0);
        var voidCell = session.GetCell(Int3.Zero, 3, 0, 0);
        session.SetVoxelClassification(solid, VoxelClassification.RoomSolid);
        session.SetVoxelClassification(voidCell, VoxelClassification.RoomVoid);
        VoxelCell[] cells = [solid, second, voidCell, first, second, solid, voidCell];
        int before = session.Timeline!.Operations.Count;

        // The session stops at the first solid voxel, so without the air filter the edit would change nothing.
        var set = VoxelGasVolumeEdits.Apply(session, cells, GasVolumeEditKind.Set, 0.5f, GasVolumeMode.Delete, null);
        var setEdits = session.Timeline.Operations.Skip(before)
            .Select(entry => (SetVoxelOccupiedVolumeOperation)((AtmosWorldSimulationOperation)entry.Operation).Operation)
            .ToArray();
        float afterSet = session.GetVoxelGasVolume(first);
        var change = VoxelGasVolumeEdits.Apply(session, cells, GasVolumeEditKind.Change, -0.25f, GasVolumeMode.Compress, null);
        float afterChange = session.GetVoxelGasVolume(second);
        var reset = VoxelGasVolumeEdits.Apply(session, cells, GasVolumeEditKind.Reset, 0f, GasVolumeMode.Displace, null);

        Assert.Multiple(() =>
        {
            Assert.That(set, Is.EqualTo(new VoxelFaceEditResult(2, 2)));
            Assert.That(setEdits.Select(edit => edit.LocalVoxelIndex), Is.EqualTo(new ushort[] { 2, 1 }));
            Assert.That(afterSet, Is.EqualTo(0.5f));
            Assert.That(change, Is.EqualTo(new VoxelFaceEditResult(2, 2)));
            Assert.That(afterChange, Is.EqualTo(0.25f));
            Assert.That(reset, Is.EqualTo(new VoxelFaceEditResult(2, 2)));
            Assert.That(session.GetVoxelGasVolume(first), Is.EqualTo(1f));
            Assert.That(session.GetVoxelGasVolume(solid), Is.Zero);
        });
    }

    [Test]
    public void SetPermeability_InvalidValueThrowsTheSessionError()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 1, 0, 0);

        Assert.Throws<ArgumentOutOfRangeException>(() => VoxelFaceEdits.SetPermeability(session, [cell], 0f, Dimensions, null));
        Assert.That(session.GetVoxelFaceState(cell).Permeability, Is.EqualTo(VoxelPermeability.Open));
    }

    [TestCase(1, "Nothing changed: the voxel is solid or void.")]
    [TestCase(3, "Nothing changed: all 3 voxels are solid or void.")]
    public void Describe_OnlySolidOrVoidSaysNothingChanged(int skipped, string expected)
    {
        // The one-voxel branch once read "the voxel was changed".
        var feedback = VoxelFaceEdits.Describe("Set permeability to 0.5 for", new VoxelFaceEditResult(0, skipped));

        Assert.Multiple(() =>
        {
            Assert.That(feedback.IsError, Is.True);
            Assert.That(feedback.Message, Is.EqualTo(expected));
        });
    }

    [Test]
    public void Describe_AddsTheSkippedCountToTheEditedLine()
    {
        var feedback = VoxelFaceEdits.Describe("Set permeability to 0.5 for", new VoxelFaceEditResult(3, 1));

        Assert.Multiple(() =>
        {
            Assert.That(feedback.IsError, Is.False);
            Assert.That(feedback.Message, Does.StartWith("Set permeability to 0.5 for 3 voxels."));
            Assert.That(feedback.Message, Does.Contain("Skipped 1 solid or void voxel."));
        });
    }

    [Test]
    public void ChunkBox_EditRegionFillsTheWholeChunkAndCountsSolidVoxels()
    {
        using var session = CreateSession();
        session.AddChunk(new Int3(-1, 0, 0), 1);
        session.SetVoxelClassification(session.GetCell(new Int3(-1, 0, 0), 0, 0, 0, null), VoxelClassification.RoomSolid);
        var box = VoxelFaceEdits.GetChunkBox(new Int3(-1, 0, 0), new Int3(4, 1, 1));

        var result = session.EditRegion(box, new RegionEdit(BlockedFaces: VoxelFaces.PosY));

        Assert.Multiple(() =>
        {
            Assert.That(box, Is.EqualTo(new VoxelBox(new Int3(-4, 0, 0), new Int3(-1, 0, 0))));
            Assert.That(result.VoxelsEdited, Is.EqualTo(4));
            Assert.That(result.SolidOrVoidVoxelsSkipped, Is.EqualTo(1));
            Assert.That(
                session.GetVoxelFaceState(session.GetCell(new Int3(-1, 0, 0), 3, 0, 0, null)).BlockedFaces,
                Is.EqualTo(VoxelFaces.PosY));

            // The neighbouring chunk is outside the box.
            Assert.That(
                session.GetVoxelFaceState(session.GetCell(Int3.Zero, 0, 0, 0, null)).BlockedFaces,
                Is.EqualTo(VoxelFaces.None));
        });
    }

    [Test]
    public void Presets_AreValidPermeabilitiesWithLabelsInEnglish()
    {
        var failures = new List<string>();
        foreach (var preset in VoxelFaceEdits.Presets)
        {
            if (!VoxelPermeability.IsValid(preset.Value))
                failures.Add($"{preset.LabelKey}: {preset.Value}");
        }

        var ids = LocaleFiles.ReadMessageIds("en");
        foreach (var preset in VoxelFaceEdits.Presets)
        {
            if (!ids.Contains(preset.LabelKey))
                failures.Add(preset.LabelKey);
        }

        Assert.That(failures, Is.Empty, string.Join(Environment.NewLine, failures));
        Assert.That(VoxelPermeability.IsValid(VoxelFaceEdits.MinimumSliderPermeability), Is.True);
    }

    [Test]
    public void OverlayData_RequestsBlockedFacesWhileEitherViewShowsThem()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var off = RenderOverlayData.Get(default, default);
        var on2D = RenderOverlayData.Get(default, new Render2DStyleOptions(ShowBlockedFaces: true));
        var on3D = RenderOverlayData.Get(new Render3DStyleOptions(ShowBlockedFaces: true), default);

        Assert.Multiple(() =>
        {
            Assert.That(off, Is.EqualTo(VisualizationDataRequirements.None));
            Assert.That(on2D, Is.EqualTo(VisualizationDataRequirements.BlockedFaces));
            Assert.That(on3D, Is.EqualTo(VisualizationDataRequirements.BlockedFaces));
            Assert.That(
                builder.GetRequiredSnapshotFields(BuiltInVisualizationIds.Temperature, on3D) &
                AtmosChunkSnapshotFields.BlockedFaces,
                Is.EqualTo(AtmosChunkSnapshotFields.BlockedFaces));
        });
    }

    [Test]
    public void DrawBuildInputs_DifferInTheirOverlayData()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var plain = new DrawBuildInputs(
            builder,
            ImmutableDictionary<Int3, AtmosChunkSnapshot>.Empty,
            [],
            1,
            0,
            BuiltInVisualizationIds.Temperature,
            0,
            AtmosChunkSnapshotFields.Temperature,
            32,
            0,
            0f,
            null);

        // A frame built without masks must not count as current once the overlay is on, or the panes never appear.
        Assert.That(plain with { AdditionalData = VisualizationDataRequirements.BlockedFaces }, Is.Not.EqualTo(plain));
    }

    [Test]
    public void PaneBuilder_WritesOneSlabPerBlockedFaceOnTheFace()
    {
        var chunk = BuildChunk([VoxelFaces.PosX, VoxelFaces.None, VoxelFaces.NegY | VoxelFaces.PosZ], faceData: true);

        int count = BlockedFacePaneBuilder.CountVertices(chunk);
        float[] positions = new float[count * 3];
        byte[] colors = new byte[count * 4];
        int written = BlockedFacePaneBuilder.Write(chunk, positions, colors);

        Assert.Multiple(() =>
        {
            Assert.That(count, Is.EqualTo(3 * BlockedFacePaneBuilder.VerticesPerPane));
            Assert.That(written, Is.EqualTo(count));
            // The +X slab of voxel 0 straddles the plane x = 1, half a thickness on each side.
            float half = BlockedFacePaneBuilder.Thickness * 0.5f;
            float[] firstX = Enumerable.Range(0, BlockedFacePaneBuilder.VerticesPerPane).Select(v => positions[v * 3]).ToArray();
            Assert.That(firstX.Min(), Is.EqualTo(1f - half).Within(1e-6f));
            Assert.That(firstX.Max(), Is.EqualTo(1f + half).Within(1e-6f));
            Assert.That(colors[3], Is.EqualTo(255));
        });
    }

    [Test]
    public void PaneBuilder_DrawsNothingWithoutFaceData()
    {
        var chunk = BuildChunk([VoxelFaces.PosX, VoxelFaces.None, VoxelFaces.None], faceData: false);

        Assert.That(BlockedFacePaneBuilder.CountVertices(chunk), Is.Zero);
    }

    [Test]
    public void PaneBuilder_PlacesASlabInAThinChunkAwayFromTheOrigin()
    {
        var faces = new VoxelFaces[6];
        faces[5] = VoxelFaces.PosZ;
        var chunk = BuildChunk(faces, faceData: true, new Int3(-2, 3, -1), new Int3(2, 1, 3));
        int count = BlockedFacePaneBuilder.CountVertices(chunk);
        float[] positions = new float[count * 3];
        int written = BlockedFacePaneBuilder.Write(chunk, positions, new byte[count * 4]);

        Assert.That(written, Is.EqualTo(BlockedFacePaneBuilder.VerticesPerPane));
        float[] center = [-2.5f, 3.5f, 0f];
        float[] size = [BlockedFacePaneBuilder.Width, BlockedFacePaneBuilder.Width, BlockedFacePaneBuilder.Thickness];
        for (int axis = 0; axis < 3; axis++)
        {
            float[] coordinates = Enumerable.Range(0, written).Select(vertex => positions[vertex * 3 + axis]).ToArray();
            Assert.That(coordinates.Min(), Is.EqualTo(center[axis] - size[axis] * 0.5f).Within(1e-6f));
            Assert.That(coordinates.Max(), Is.EqualTo(center[axis] + size[axis] * 0.5f).Within(1e-6f));
        }
    }

    private static ChunkDrawData BuildChunk(VoxelFaces[] faces, bool faceData, Int3 position = default, Int3? dimensions = null)
    {
        var snapshot = new AtmosChunkSnapshot
        {
            Version = new AtmosChunkVersion(1, 1),
            GridPosition = position,
            Dimensions = dimensions ?? new Int3(faces.Length, 1, 1),
            TotalPressure = Enumerable.Repeat(100f, faces.Length).ToArray(),
            Temperature = Enumerable.Repeat(293.15f, faces.Length).ToArray(),
            VoxelRoomMap = Enumerable.Repeat(1, faces.Length).ToArray(),
            Gases = [],
            BlockedFaces = faces,
            ActiveAirCount = faces.Length
        };

        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var frame = builder.BuildSimulation(
            [snapshot],
            BuiltInVisualizationIds.Temperature,
            1,
            additionalData: faceData ? VisualizationDataRequirements.BlockedFaces : VisualizationDataRequirements.None);

        return frame.Chunks[position];
    }
}
