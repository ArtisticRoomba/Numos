using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchDisplacementTests
{
    private static readonly VoxelBox WholeGrid = new(new Int3(-4, -4, 0), new Int3(7, 7, 0));

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(
            new WorkbenchProjectOptions("Displacement", 4, 4, 1, false, TickRate: 20),
            config =>
            {
                config.VoxelVolume = 8.31446262f;
                config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 1f });
            });

        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(7, 3, 0)),
            new RegionEdit(true, 1, false, 300f, [new RegionGas(0, 2f)]));

        return session;
    }

    private static float TotalMoles(WorkbenchSession session)
    {
        return session.ReadBox(WholeGrid, ["totalMoles"])[0].Sum(static value => float.IsNaN(value) ? 0f : value);
    }

    private static T LastOperation<T>(WorkbenchSession session) where T : AtmosOperation
    {
        var operations = session.Timeline!.Operations;
        var last = (AtmosWorldSimulationOperation)operations[^1].Operation;
        return (T)last.Operation;
    }

    [Test]
    public void SetVoxelClassification_Displace_KeepsTheMolesAndRecordsTheMode()
    {
        using var session = CreateSession();
        float before = TotalMoles(session);

        session.SetVoxelClassification(
            session.GetCell(default, 1, 1, 0),
            VoxelClassification.RoomSolid,
            displacement: GasDisplacement.Displace);

        Assert.Multiple(() =>
        {
            Assert.That(TotalMoles(session), Is.EqualTo(before).Within(1e-4f));
            Assert.That(
                LastOperation<SetVoxelSetClassificationOperation>(session).Displacement,
                Is.EqualTo(GasDisplacement.Displace));
        });
    }

    [Test]
    public void SetVoxelClassification_Delete_RemovesTheGas()
    {
        using var session = CreateSession();
        float before = TotalMoles(session);

        session.SetVoxelClassification(session.GetCell(default, 1, 1, 0), VoxelClassification.RoomSolid);

        Assert.Multiple(() =>
        {
            Assert.That(TotalMoles(session), Is.EqualTo(before - 2f).Within(1e-4f));
            Assert.That(
                LastOperation<SetVoxelSetClassificationOperation>(session).Displacement,
                Is.EqualTo(GasDisplacement.Delete));
        });
    }

    [Test]
    public void SetVoxelClassification_DisplaceEnclosedSelection_KeepsTheMolesInOneOperation()
    {
        // One edit per voxel lost the gas of (0, 0): its only open neighbours were closed by the earlier edits.
        using var session = new WorkbenchSession();
        session.CreateProject(
            new WorkbenchProjectOptions("Enclosed", 3, 3, 1, false, TickRate: 20),
            config =>
            {
                config.VoxelVolume = 8.31446262f;
                config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 1f });
            });

        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(2, 2, 0)),
            new RegionEdit(true, 1, false, 300f, [new RegionGas(0, 10f)]));

        int operations = session.Timeline!.Operations.Count;
        VoxelCell[] corner =
        [
            session.GetCell(default, 1, 0, 0),
            session.GetCell(default, 0, 1, 0),
            session.GetCell(default, 1, 1, 0),
            session.GetCell(default, 0, 0, 0)
        ];

        int edited = session.SetVoxelClassification(
            corner,
            VoxelClassification.RoomSolid,
            displacement: GasDisplacement.Displace);

        Assert.Multiple(() =>
        {
            Assert.That(edited, Is.EqualTo(4));
            Assert.That(TotalMoles(session), Is.EqualTo(90f).Within(1e-3f));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 1));
            Assert.That(LastOperation<SetVoxelSetClassificationOperation>(session).Voxels, Has.Count.EqualTo(4));
        });
    }

    [Test]
    public void SetVoxelClassification_DisplaceToAir_LogsNoPush()
    {
        using var session = CreateSession();
        var cell = session.GetCell(default, 1, 1, 0);

        session.SetVoxelClassification(cell, VoxelClassification.RoomSolid, displacement: GasDisplacement.Displace);
        string solid = session.Log.Snapshot().Last().Message;
        session.SetVoxelClassification(cell, 2, displacement: GasDisplacement.Displace);
        string air = session.Log.Snapshot().Last().Message;

        Assert.Multiple(() =>
        {
            Assert.That(solid, Does.Contain("pushing gas out"));
            Assert.That(air, Does.Contain("classification 2").And.Not.Contain("pushing gas out"));
        });
    }

    [Test]
    public void EditRegion_DisplaceToAir_LogsNoPush()
    {
        using var session = CreateSession();

        var box = new VoxelBox(new Int3(1, 1, 0), new Int3(1, 1, 0));

        session.EditRegion(
            box,
            new RegionEdit(Classification: VoxelClassification.RoomSolid, Displacement: GasDisplacement.Displace));
        string solid = session.Log.Snapshot().Last().Message;
        session.EditRegion(box, new RegionEdit(Classification: 2, Displacement: GasDisplacement.Displace));
        string air = session.Log.Snapshot().Last().Message;

        Assert.Multiple(() =>
        {
            Assert.That(solid, Does.Contain("pushing gas out"));
            Assert.That(air, Does.Contain("classification 2").And.Not.Contain("pushing gas out"));
        });
    }

    [Test]
    public void FillChunk_Displace_PushesTheChunkIntoItsNeighbour()
    {
        using var session = CreateSession();
        float before = TotalMoles(session);

        session.FillChunk(default, VoxelClassification.RoomSolid, displacement: GasDisplacement.Displace);

        Assert.Multiple(() =>
        {
            Assert.That(TotalMoles(session), Is.EqualTo(before).Within(1e-3f));
            Assert.That(
                LastOperation<SetChunkClassificationOperation>(session).Displacement,
                Is.EqualTo(GasDisplacement.Displace));
        });
    }

    [Test]
    public void SealChunk_Displace_RecordsTheMode()
    {
        using var session = CreateSession();

        session.SealChunk(default, displacement: GasDisplacement.Displace);

        Assert.That(
            LastOperation<SetChunkBoundaryClassificationOperation>(session).Displacement,
            Is.EqualTo(GasDisplacement.Displace));
    }

    [Test]
    public void EditRegion_Displace_PassesTheModeToTheBoxEdit()
    {
        using var session = CreateSession();
        float before = TotalMoles(session);

        session.EditRegion(
            new VoxelBox(new Int3(3, 1, 0), new Int3(4, 2, 0)),
            new RegionEdit(Classification: VoxelClassification.RoomSolid, Displacement: GasDisplacement.Displace));

        Assert.Multiple(() =>
        {
            Assert.That(TotalMoles(session), Is.EqualTo(before).Within(1e-3f));
            Assert.That(
                LastOperation<EditVoxelBoxOperation>(session).Displacement,
                Is.EqualTo(GasDisplacement.Displace));
        });
    }

    [Test]
    public void EditRegion_DisplaceWithoutClassification_ThrowsBeforeCreatingChunks()
    {
        using var session = CreateSession();
        int chunks = session.ActiveSimulation!.ChunkCount;

        Assert.Throws<ArgumentException>(() => session.EditRegion(
            new VoxelBox(new Int3(8, 0, 0), new Int3(9, 1, 0)),
            new RegionEdit(CreateChunks: true, TemperatureK: 290f, Displacement: GasDisplacement.Displace)));

        Assert.That(session.ActiveSimulation.ChunkCount, Is.EqualTo(chunks));
    }
}
