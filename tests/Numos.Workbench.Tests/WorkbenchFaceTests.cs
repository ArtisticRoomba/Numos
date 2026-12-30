using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchFaceTests
{
    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(
            new WorkbenchProjectOptions("Faces", 4, 2, 1, false, TickRate: 20),
            config =>
            {
                config.VoxelVolume = 8.31446262f;
                config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 1f });
            });

        session.AddChunk(Int3.Zero, 1);
        return session;
    }

    [Test]
    public void SetVoxelBlockedFacesAndPermeability_RoundTripThroughTheFaceState()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 1, 0, 0);
        var neighbour = session.GetCell(Int3.Zero, 2, 0, 0);

        session.SetVoxelBlockedFaces(cell, VoxelFaces.NegX | VoxelFaces.PosY);
        session.SetVoxelPermeability(neighbour, 0.25f);

        var state = session.GetVoxelFaceState(cell);
        var neighbourState = session.GetVoxelFaceState(neighbour);
        Assert.Multiple(() =>
        {
            Assert.That(state.Classification, Is.EqualTo(1));
            Assert.That(state.BlockedFaces, Is.EqualTo(VoxelFaces.NegX | VoxelFaces.PosY));
            Assert.That(state.Permeability, Is.EqualTo(1f));
            // -X is blocked by the mask. +X meets the 0.25 neighbour: 2 * 1 * 0.25 / 1.25 = 0.4. -Y is outside the
            // chunk grid, +Y is blocked, and Z has no neighbour.
            Assert.That(state.FaceFactors[0], Is.Zero);
            Assert.That(state.FaceFactors[1], Is.EqualTo(0.4f).Within(1e-6f));
            Assert.That(state.FaceFactors[2], Is.Zero);
            Assert.That(state.FaceFactors[3], Is.Zero);
            Assert.That(neighbourState.Permeability, Is.EqualTo(0.25f));
            Assert.That(neighbourState.FaceFactors[0], Is.EqualTo(0.4f).Within(1e-6f));
        });
    }

    [Test]
    public void GetVoxelFaceData_ReadsClassificationMaskAndPermeabilityInOrder()
    {
        using var session = CreateSession();
        session.AddChunk(new Int3(1, 0, 0), 2);
        var air = session.GetCell(Int3.Zero, 1, 0, 0);
        var solid = session.GetCell(Int3.Zero, 2, 0, 0);
        var other = session.GetCell(new Int3(1, 0, 0), 0, 1, 0);
        session.SetVoxelBlockedFaces(air, VoxelFaces.PosY);
        session.SetVoxelPermeability(air, 0.5f);
        session.SetVoxelClassification(solid, VoxelClassification.RoomSolid);

        VoxelFaceData[] data = session.GetVoxelFaceData([air, solid, other, air]);

        Assert.Multiple(() =>
        {
            Assert.That(data[0], Is.EqualTo(new VoxelFaceData(1, VoxelFaces.PosY, 0.5f)));
            Assert.That(data[0].IsAir, Is.True);
            Assert.That(data[1], Is.EqualTo(new VoxelFaceData(VoxelClassification.RoomSolid, VoxelFaces.None, 1f)));
            Assert.That(data[1].IsAir, Is.False);
            Assert.That(data[2], Is.EqualTo(new VoxelFaceData(2, VoxelFaces.None, 1f)));
            Assert.That(data[3], Is.EqualTo(data[0]));
            Assert.That(session.GetVoxelFaceData(air), Is.EqualTo(data[0]));
            Assert.Throws<KeyNotFoundException>(() => session.GetVoxelFaceData(new VoxelCell(new Int3(5, 0, 0), 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.GetVoxelFaceData(new VoxelCell(Int3.Zero, 8)));
        });
    }

    [Test]
    public void FaceEdits_LogTheFacesInAxisNotation()
    {
        using var session = CreateSession();
        session.SetSimulationName(session.ActiveSimulationId!.Value, "Chamber A");
        session.SetVoxelBlockedFaces(session.GetCell(Int3.Zero, 1, 0, 0), VoxelFaces.NegX | VoxelFaces.PosY);
        session.EditRegion(new VoxelBox(new Int3(0, 0, 0), new Int3(1, 0, 0)), new RegionEdit(BlockedFaces: VoxelFaces.All));

        string[] messages = session.Log.Snapshot().Select(static entry => entry.Message).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(messages, Has.Some.EqualTo("Set blocked faces -X, +Y for voxel (1, 0, 0) of chunk (0, 0, 0) in 'Chamber A'."));
            Assert.That(messages, Has.Some.Contains("Blocked faces (-X, +X, -Y, +Y, -Z, +Z) applied to 2 voxels."));
            Assert.That(messages, Has.None.Contains("NegX"));
            Assert.That(messages, Has.None.Contains("All"));
        });
    }

    [Test]
    public void SelectionEdit_ReportsWhereItStoppedAndHowManyVoxelsItAppliedTo()
    {
        using var session = CreateSession();
        session.SetSimulationName(session.ActiveSimulationId!.Value, "Chamber A");
        var first = session.GetCell(Int3.Zero, 1, 0, 0);
        var solid = session.GetCell(Int3.Zero, 2, 0, 0);
        var last = session.GetCell(Int3.Zero, 3, 0, 0);
        session.SetVoxelClassification(solid, VoxelClassification.RoomSolid);

        Assert.Throws<InvalidOperationException>(() => session.SetVoxelPermeability([first, solid, last], 0.5f));

        Assert.Multiple(() =>
        {
            Assert.That(session.GetVoxelFaceData(first).Permeability, Is.EqualTo(0.5f));
            Assert.That(session.GetVoxelFaceData(last).Permeability, Is.EqualTo(1f));
            Assert.That(session.Log.Snapshot()[^1].Message, Does.Contain(
                "Could not set permeability for voxel (2, 0, 0) of chunk (0, 0, 0) in 'Chamber A'. Applied to 1 voxel before stopping"));
        });
    }

    [Test]
    public void InjectionAndIgnition_ReportSkippedSolidAndVoidVoxels()
    {
        using var session = CreateSession();
        session.SetSimulationName(session.ActiveSimulationId!.Value, "Chamber A");
        var air = session.GetCell(Int3.Zero, 1, 0, 0);
        var solid = session.GetCell(Int3.Zero, 2, 0, 0);
        var space = session.GetCell(Int3.Zero, 3, 0, 0);
        session.SetVoxelClassification(solid, VoxelClassification.RoomSolid);
        session.SetVoxelClassification(space, VoxelClassification.RoomVoid);
        int start = session.Log.Snapshot().Length;

        int selected = session.AddVoxelGas([air, solid, space, air], 0, 2f, 300f);
        bool ignitedSolid = session.TryQueueVoxelIgnition(solid, 1500f, 0.01f, null);
        bool ignitedSpace = session.TryQueueVoxelIgnition(space, 1500f, 0.01f, null);
        bool ignitedAir = session.TryQueueVoxelIgnition(air, 1500f, 0.01f, null);
        var entries = session.Log.Snapshot()[start..];

        Assert.Multiple(() =>
        {
            Assert.That(selected, Is.EqualTo(3));
            Assert.That(ignitedSolid, Is.False);
            Assert.That(ignitedSpace, Is.False);
            Assert.That(ignitedAir, Is.True);
            Assert.That(entries, Has.Length.EqualTo(4));
            Assert.That(entries[0].Message, Does.Contain("Injected 2 mol Air (0) per voxel at 300 K into 1 voxel"));
            Assert.That(entries[0].Message, Does.Contain("Skipped 2 voxels (solid or void)"));
            Assert.That(entries[1].Message, Does.Contain("because the voxel is solid"));
            Assert.That(entries[2].Message, Does.Contain("because the voxel is void"));
            Assert.That(entries[3].Message, Is.EqualTo(
                "Queued ignition at 1500 K with a source volume of 0.01 m³ for voxel (1, 0, 0) of chunk (0, 0, 0) in 'Chamber A'."));
        });
    }

    [Test]
    public void SetVoxelFaceData_OnASolidVoxelThrowsAndLogsAnError()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 0, 0, 0);
        session.SetVoxelClassification(cell, VoxelClassification.RoomSolid);
        int errorsBefore = session.Log.UnseenErrorCount;

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => session.SetVoxelBlockedFaces(cell, VoxelFaces.PosX));
            Assert.Throws<InvalidOperationException>(() => session.SetVoxelPermeability(cell, 0.5f));
            Assert.That(session.Log.UnseenErrorCount, Is.EqualTo(errorsBefore + 2));
            Assert.That(session.GetVoxelFaceState(cell).BlockedFaces, Is.EqualTo(VoxelFaces.None));
        });
    }

    [Test]
    public void SetVoxelFaceData_RejectsInvalidValues()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 0, 0, 0);

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetVoxelBlockedFaces(cell, (VoxelFaces)64));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetVoxelPermeability(cell, 0f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetVoxelPermeability(cell, 1.5f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetVoxelPermeability(cell, float.NaN));
        });
    }

    [Test]
    public void EditRegion_WritesFaceDataToAirAndCountsSkippedSolids()
    {
        using var session = CreateSession();
        session.SetVoxelClassification(session.GetCell(Int3.Zero, 1, 1, 0), VoxelClassification.RoomSolid);

        var result = session.EditRegion(
            new VoxelBox(new Int3(0, 1, 0), new Int3(3, 1, 0)),
            new RegionEdit(BlockedFaces: VoxelFaces.PosZ | VoxelFaces.NegZ, Permeability: 0.5f));

        float[][] fields = session.ReadBox(
            new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)),
            ["blockedFaces", "permeability"]);

        Assert.Multiple(() =>
        {
            Assert.That(result.SolidOrVoidVoxelsSkipped, Is.EqualTo(1));
            Assert.That(result.VoxelsEdited, Is.EqualTo(4));
            // Row y = 0 keeps open faces. Row y = 1 holds the mask 48 and 0.5, except the solid voxel at x = 1.
            Assert.That(fields[0], Is.EqualTo(new[] { 0f, 0f, 0f, 0f, 48f, float.NaN, 48f, 48f }));
            Assert.That(fields[1], Is.EqualTo(new[] { 1f, 1f, 1f, 1f, 0.5f, float.NaN, 0.5f, 0.5f }));
        });
    }

    [Test]
    public void EditRegion_RejectsInvalidFaceDataBeforeCreatingChunks()
    {
        using var session = CreateSession();
        var box = new VoxelBox(new Int3(0, 0, 0), new Int3(7, 1, 0));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => session.EditRegion(box, new RegionEdit(true, BlockedFaces: (VoxelFaces)128)));
            Assert.Throws<ArgumentException>(() => session.EditRegion(box, new RegionEdit(true, Permeability: 0f)));
            Assert.That(session.ActiveSimulation!.ChunkCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void FaceEdits_ReplayToTheSameStateHash()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 1, 0, 0);
        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)),
            new RegionEdit(TemperatureK: 300f, Gases: [new RegionGas(0, 2f)]));

        session.Tick(2);
        session.SetVoxelBlockedFaces(cell, VoxelFaces.PosX);
        session.SetVoxelPermeability(session.GetCell(Int3.Zero, 2, 1, 0), 0.1f);
        session.EditRegion(
            new VoxelBox(new Int3(3, 0, 0), new Int3(3, 1, 0)),
            new RegionEdit(BlockedFaces: VoxelFaces.NegY));

        session.Tick(3);
        var head = session.World!.ComputeStateHash();

        session.SeekTick(1);
        var before = session.GetVoxelFaceState(cell).BlockedFaces;
        session.SeekTick(5);
        var replayed = session.World.ComputeStateHash();
        var after = session.GetVoxelFaceState(cell).BlockedFaces;

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(VoxelFaces.None));
            Assert.That(after, Is.EqualTo(VoxelFaces.PosX));
            Assert.That(replayed, Is.EqualTo(head));
        });
    }
}
