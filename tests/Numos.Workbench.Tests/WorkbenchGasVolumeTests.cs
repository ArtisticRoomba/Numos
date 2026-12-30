using System.Globalization;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchGasVolumeTests
{
    private const float VoxelVolume = 8.31446262f;

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(
            new WorkbenchProjectOptions("Gas volume", 4, 2, 1, false, TickRate: 20),
            config =>
            {
                config.VoxelVolume = VoxelVolume;
                config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 1f });
            });

        session.AddChunk(Int3.Zero, 1);
        return session;
    }

    [Test]
    public void GasVolumeEdits_ReturnWhatTheyApplied()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 1, 0, 0);

        float applied = session.ChangeVoxelGasVolume(cell, -2f, GasVolumeMode.Compress);
        float afterChange = session.GetVoxelGasVolume(cell);
        float set = session.SetVoxelGasVolume(cell, 3f, GasVolumeMode.Delete);
        float reset = session.ResetVoxelGasVolume(cell, GasVolumeMode.Displace);
        int edited = session.SetVoxelGasVolume(
            [session.GetCell(Int3.Zero, 2, 0, 0), session.GetCell(Int3.Zero, 3, 0, 0)],
            4f,
            GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(-2f).Within(1e-5f));
            Assert.That(afterChange, Is.EqualTo(VoxelVolume - 2f).Within(1e-5f));
            Assert.That(set, Is.EqualTo(3f));
            Assert.That(reset, Is.EqualTo(VoxelVolume));
            Assert.That(edited, Is.EqualTo(2));
            Assert.That(session.GetVoxelGasVolume(session.GetCell(Int3.Zero, 3, 0, 0)), Is.EqualTo(4f));
        });
    }

    [Test]
    public void MoveVoxelOccupiedVolume_MovesTheRoomAndReturnsWhatMoved()
    {
        using var session = CreateSession();
        var from = session.GetCell(Int3.Zero, 1, 0, 0);
        var to = session.GetCell(Int3.Zero, 2, 0, 0);
        session.ChangeVoxelGasVolume(from, -2f, GasVolumeMode.Displace);

        float moved = session.MoveVoxelOccupiedVolume(from, to, 3f);
        string movedMessage = session.Log.Snapshot().Last().Message;
        session.MoveVoxelOccupiedVolume(from, from, 3f);
        string selfMessage = session.Log.Snapshot().Last().Message;

        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(2f).Within(1e-6f));
            Assert.That(
                movedMessage,
                Is.EqualTo(
                    string.Create(CultureInfo.InvariantCulture, $"Moved {moved:G6} m³ of occupied volume") +
                    $" from voxel 1 of chunk (0, 0, 0) to voxel 2 of chunk (0, 0, 0) in '{session.GetSimulationName(session.ActiveSimulationId!.Value)}'."));

            Assert.That(selfMessage, Does.StartWith("Moved no occupied volume"));
            Assert.That(session.GetVoxelGasVolume(from), Is.EqualTo(VoxelVolume).Within(1e-5f));
            Assert.That(session.GetVoxelGasVolume(to), Is.EqualTo(VoxelVolume - 2f).Within(1e-5f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.MoveVoxelOccupiedVolume(to, from, -1f));
        });
    }

    [Test]
    public void GasVolumeMessages_ReportReachedVolumesAppliedDeltasAndFloorCounts()
    {
        using var session = CreateSession();
        var first = session.GetCell(Int3.Zero, 1, 0, 0);
        var second = session.GetCell(Int3.Zero, 2, 0, 0);
        int before = session.Log.Snapshot().Length;

        float reached = session.SetVoxelGasVolume(first, 0.01f, GasVolumeMode.Delete);
        session.ChangeVoxelGasVolume(first, -0.1f, GasVolumeMode.Delete);
        session.ChangeVoxelGasVolume([first, second], -0.1f, GasVolumeMode.Delete);
        session.ResetVoxelGasVolume(first, GasVolumeMode.Delete);
        var messages = session.Log.Snapshot()[before..];

        Assert.Multiple(() =>
        {
            Assert.That(messages[0].Message, Does.StartWith(FormattableString.Invariant($"Reached gas volume of {reached:G6} m³")));
            Assert.That(messages[0].Message, Does.Contain("minimum gas volume limited 1 voxel"));
            Assert.That(messages[1].Message, Does.StartWith("Applied gas volume change of 0 m³"));
            Assert.That(messages[1].Message, Does.Contain("Gas volume changed in 0 voxels"));
            Assert.That(messages[2].Message, Does.Contain("Gas volume changed in 1 voxel. The minimum gas volume limited 1 voxel."));
            Assert.That(messages[3].Message, Does.StartWith("Reset host-occupied volume."));
        });
    }

    [Test]
    public void GasVolumeEdits_OnASolidVoxelThrowAndLogAnError()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 0, 0, 0);
        session.SetVoxelClassification(cell, VoxelClassification.RoomSolid);
        int errorsBefore = session.Log.UnseenErrorCount;

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => session.SetVoxelGasVolume(cell, 1f, GasVolumeMode.Delete));
            Assert.Throws<InvalidOperationException>(() => session.ResetVoxelGasVolume(cell, GasVolumeMode.Delete));
            Assert.That(session.Log.UnseenErrorCount, Is.EqualTo(errorsBefore + 2));
            Assert.That(session.GetVoxelGasVolume(cell), Is.Zero);
        });
    }

    [Test]
    public void GasVolumeAndDensityFields_ReadTheVoxelsGasVolume()
    {
        using var session = CreateSession();
        session.SetVoxelGasVolume(session.GetCell(Int3.Zero, 1, 0, 0), VoxelVolume / 2f, GasVolumeMode.Delete);
        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(1, 0, 0)),
            new RegionEdit(ClearGas: true, TemperatureK: 300f, Gases: [new RegionGas(0, PartialPressurePa: 3000f)]));

        float[][] fields = session.ReadBox(
            new VoxelBox(new Int3(0, 0, 0), new Int3(1, 0, 0)),
            ["gasVolume", "pressure", "totalMoles", "density"]);

        Assert.Multiple(() =>
        {
            Assert.That(fields[0], Is.EqualTo(new[] { VoxelVolume, VoxelVolume / 2f }));
            Assert.That(fields[1], Is.EqualTo(new[] { 3000f, 3000f }).Within(0.01f));
            Assert.That(fields[2][1], Is.EqualTo(fields[2][0] / 2f).Within(1e-4f));
            Assert.That(fields[3][1], Is.EqualTo(fields[3][0]).Within(1e-6f));
        });
    }

    [Test]
    public void GasVolumeField_IsZeroInSolid_AndTheVoxelVolumeInVoid()
    {
        using var session = CreateSession();
        session.SetVoxelClassification(session.GetCell(Int3.Zero, 0, 0, 0), VoxelClassification.RoomSolid);
        session.SetVoxelClassification(session.GetCell(Int3.Zero, 1, 0, 0), VoxelClassification.RoomVoid);

        float[][] fields = session.ReadBox(
            new VoxelBox(new Int3(0, 0, 0), new Int3(1, 0, 0)),
            ["gasVolume", "density"]);

        Assert.Multiple(() =>
        {
            Assert.That(fields[0], Is.EqualTo(new[] { 0f, VoxelVolume }));
            Assert.That(fields[1], Is.All.NaN);
        });
    }

    [Test]
    public void GasVolumeEdits_ReplayToTheSameStateHash()
    {
        using var session = CreateSession();
        var cell = session.GetCell(Int3.Zero, 1, 0, 0);
        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)),
            new RegionEdit(TemperatureK: 300f, Gases: [new RegionGas(0, 2f)]));

        session.Tick(2);
        session.ChangeVoxelGasVolume(cell, -4f, GasVolumeMode.Displace);
        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(3, 0, 0)),
            new RegionEdit(Gases: [new RegionGas(0, PartialPressurePa: 100f)]));

        session.Tick(3);
        var head = session.World!.ComputeStateHash();

        session.SeekTick(1);
        float before = session.GetVoxelGasVolume(cell);
        session.SeekTick(5);
        var replayed = session.World.ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(VoxelVolume));
            Assert.That(session.GetVoxelGasVolume(cell), Is.EqualTo(VoxelVolume - 4f).Within(1e-5f));
            Assert.That(replayed, Is.EqualTo(head));
        });
    }
}
