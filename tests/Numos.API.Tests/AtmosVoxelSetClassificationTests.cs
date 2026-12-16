using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;
using Numos.Serialization;

namespace Numos.API.Tests;

/// <summary>
///     <see
///         cref="AtmosSimulation.SetVoxelClassification(IReadOnlyList{AtmosCellRef}, VoxelClassification, GasDisplacement)" />
///     on two 4x4x1 chunks side by side along x, every voxel air with a different amount of gas.
/// </summary>
[TestFixture]
public sealed class AtmosVoxelSetClassificationTests
{
    private const int Size = 4;

    private static AtmosSimulation CreateSimulation(bool populated = true)
    {
        var simulation = new AtmosSimulation(
            new AtmosConfig
            {
                GasRegistry =
                [
                    new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 20.8f, MolarMass = 0.029f },
                    new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 28.5f, MolarMass = 0.044f }
                ]
            },
            Size,
            Size,
            1);

        if (!populated)
            return simulation;

        int seed = 11;
        foreach (var position in new[] { Int3.Zero, Int3.PosX })
        {
            var chunk = simulation.CreateAndRegisterChunk(position);
            simulation.SetChunkClassification(chunk, new VoxelClassification(1));
            for (int index = 0; index < Size * Size; index++)
            {
                seed = seed * 1103515245 + 12345;
                float temperature = 250f + (seed >>> 4 & 0x7F);
                simulation.AddGasToVoxel(chunk, (ushort)index, 0, 0.5f + (seed >>> 16 & 0xFF) / 128f, temperature);
                simulation.AddGasToVoxel(chunk, (ushort)index, 1, 0.25f + (seed >>> 8 & 0x7F) / 256f, temperature);
            }
        }

        return simulation;
    }

    // The global box x = 3..4, y = 1..2, in the order a host might collect it.
    private static AtmosCellRef[] DoorCells(AtmosSimulation simulation)
    {
        var right = new AtmosChunkHandle(Int3.PosX);
        var left = new AtmosChunkHandle(Int3.Zero);
        return
        [
            simulation.GetCellRef(right, 0 + Size * 2),
            simulation.GetCellRef(left, 3 + Size * 1),
            simulation.GetCellRef(right, 0 + Size * 1),
            simulation.GetCellRef(left, 3 + Size * 2)
        ];
    }

    [Test]
    public void VoxelSet_MatchesTheBoxEdit_AndRecordsOneCanonicalOperation()
    {
        using var set = CreateSimulation();
        using var box = CreateSimulation();
        set.World.StartRecording();
        set.SetVoxelClassification(DoorCells(set), VoxelClassification.RoomSolid, GasDisplacement.Displace);
        var recording = set.World.StopRecording();
        box.EditVoxelBox(
            new Int3(3, 1, 0),
            new Int3(4, 2, 0),
            new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace });

        var operation = recording.Operations
            .Select(static entry => entry.Operation)
            .OfType<AtmosWorldSimulationOperation>()
            .Select(static entry => entry.Operation)
            .Single();

        Assert.Multiple(() =>
        {
            Assert.That(
                set.World.CaptureCheckpoint().Simulations[0].Checkpoint.ComputeStateHash(),
                Is.EqualTo(box.World.CaptureCheckpoint().Simulations[0].Checkpoint.ComputeStateHash()));

            Assert.That(
                ((SetVoxelSetClassificationOperation)operation).Voxels,
                Is.EqualTo(
                    new[]
                    {
                        new AtmosVoxelAddress(Int3.Zero, 3 + Size * 1),
                        new AtmosVoxelAddress(Int3.Zero, 3 + Size * 2),
                        new AtmosVoxelAddress(Int3.PosX, 0 + Size * 1),
                        new AtmosVoxelAddress(Int3.PosX, 0 + Size * 2)
                    }));

            // The recording holds a read-only view, so a host cannot edit the recorded list through a cast.
            Assert.That(((SetVoxelSetClassificationOperation)operation).Voxels, Is.Not.InstanceOf<AtmosVoxelAddress[]>());
        });
    }

    [Test]
    public void VoxelSet_RejectsACellOfAnotherSimulation_BeforeAnyChange()
    {
        using var simulation = CreateSimulation();
        var other = simulation.World.CreateSimulation(Size, Size, 1);
        var otherChunk = other.CreateAndRegisterChunk(Int3.Zero);
        var before = simulation.World.ComputeStateHash();
        AtmosCellRef[] cells = [.. DoorCells(simulation), other.GetCellRef(otherChunk, 5)];

        Assert.Throws<ArgumentException>(() =>
            simulation.SetVoxelClassification(cells, VoxelClassification.RoomSolid, GasDisplacement.Displace));

        Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void VoxelSet_RoundTripsThroughANumosArchiveAndReplaysToTheHead()
    {
        using var simulation = CreateSimulation();
        var world = simulation.World;
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        simulation.SetVoxelClassification(DoorCells(simulation), VoxelClassification.RoomSolid, GasDisplacement.Displace);
        world.Tick();
        var archive = timeline.CaptureReplay();

        var metadata = new NumosReplayMetadata("Voxel set displacement", DateTimeOffset.UnixEpoch, "tests", "1", "1");
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(metadata, archive));
        stream.Position = 0;
        var restored = NumosWorldReplaySerializer.Deserialize(stream).Replay;

        using var replayed = CreateSimulation(false);
        replayed.World.ReplayTo(restored.InitialCheckpoint, restored.Recording);
        Assert.That(replayed.World.ComputeStateHash(), Is.EqualTo(world.ComputeStateHash()));
    }
}