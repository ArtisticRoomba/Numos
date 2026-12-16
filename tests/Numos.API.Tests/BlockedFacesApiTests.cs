using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class BlockedFacesApiTests
{
    private static AtmosSimulation CreateSimulation()
    {
        return new AtmosSimulation(
            new AtmosConfig { GasRegistry = [new GasProperties { Name = "A", MolarMass = 0.029f }] }.WithTransport(0, 0.02f),
            4,
            4,
            1);
    }

    private static AtmosOperation[] Unwrap(AtmosWorldRecording recording)
    {
        return recording.Operations
            .Select(static entry => ((AtmosWorldSimulationOperation)entry.Operation).Operation)
            .ToArray();
    }

    // A repeated mask changes nothing, but the call is still recorded, as classification calls are.
    [Test]
    public void SetVoxelBlockedFaces_RecordsEveryCall()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.World.StartRecording();

        simulation.SetVoxelBlockedFaces(chunk, 5, VoxelFaces.PosX);
        simulation.SetVoxelBlockedFaces(chunk, 1, 1, 0, VoxelFaces.PosX);

        AtmosOperation[] operations = Unwrap(simulation.World.StopRecording());
        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetBlockedFaces(chunk, 5), Is.EqualTo(VoxelFaces.PosX));
            Assert.That(
                operations,
                Is.EqualTo(
                    new[]
                    {
                        new SetVoxelBlockedFacesOperation(default, 5, VoxelFaces.PosX),
                        new SetVoxelBlockedFacesOperation(default, 5, VoxelFaces.PosX)
                    }));
        });
    }

    [Test]
    public void SetVoxelBlockedFaces_RejectsNonAirVoxelsAndReservedBitsWithoutRecording()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);
        var before = simulation.World.ComputeStateHash();
        simulation.World.StartRecording();

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => simulation.SetVoxelBlockedFaces(chunk, 0, VoxelFaces.All));
            Assert.Throws<InvalidOperationException>(() => simulation.SetVoxelBlockedFaces(chunk, 1, VoxelFaces.All));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                simulation.SetVoxelBlockedFaces(chunk, 2, (VoxelFaces)0b0100_0001));
        });

        var recording = simulation.World.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(recording.Operations, Is.Empty);
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void EditVoxelBox_ReportsTheSolidAndVoidVoxelsItSkipped()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);

        // The row y = 0 holds the solid and the void voxel. The same edit without faces skips nothing.
        var withFaces = simulation.EditVoxelBox(
            new Int3(0, 0, 0),
            new Int3(3, 0, 0),
            new AtmosVoxelBoxEdit { BlockedFaces = VoxelFaces.NegY });

        var withoutFaces = simulation.EditVoxelBox(new Int3(0, 0, 0), new Int3(3, 0, 0), new AtmosVoxelBoxEdit { TemperatureK = 300f });

        Assert.Multiple(() =>
        {
            Assert.That(withFaces.SolidOrVoidVoxelsSkipped, Is.EqualTo(2));
            Assert.That(withFaces.VoxelsEdited, Is.EqualTo(4));
            Assert.That(withoutFaces.SolidOrVoidVoxelsSkipped, Is.Zero);
            Assert.That(simulation.GetBlockedFaces(chunk, 0), Is.EqualTo(VoxelFaces.None));
            Assert.That(simulation.GetBlockedFaces(chunk, 2), Is.EqualTo(VoxelFaces.NegY));
            Assert.That(simulation.GetVoxelSnapshot(chunk, 3).BlockedFaces, Is.EqualTo(VoxelFaces.NegY));
        });
    }

    [Test]
    public void FaceEdits_ReplayToTheLiveState()
    {
        using var simulation = CreateSimulation();
        var world = simulation.World;
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.AddGasToVoxel(chunk, 0, 0, 2f, 300f);
        var initial = world.CaptureCheckpoint();
        world.StartRecording();

        simulation.SetVoxelBlockedFaces(chunk, 1, 0, 0, VoxelFaces.PosX);
        world.Tick();
        simulation.EditVoxelBox(
            new Int3(0, 1, 0),
            new Int3(3, 1, 0),
            new AtmosVoxelBoxEdit { Classification = new VoxelClassification(2), BlockedFaces = VoxelFaces.All });

        simulation.SetVoxelClassification(chunk, 2, 1, 0, VoxelClassification.RoomSolid);
        world.Tick();

        var head = world.CaptureCheckpoint();
        var recording = world.StopRecording();
        var liveHash = world.ComputeStateHash();

        world.ReplayTo(initial, recording.Operations, head.Position);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(liveHash));
            Assert.That(simulation.GetBlockedFaces(chunk, 1), Is.EqualTo(VoxelFaces.PosX));
            Assert.That(simulation.GetBlockedFaces(chunk, 4), Is.EqualTo(VoxelFaces.All));
            Assert.That(simulation.GetBlockedFaces(chunk, 6), Is.EqualTo(VoxelFaces.None));
        });
    }
}