using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     A classification edit wakes the edited chunk and the sleeping chunks across the faces that a changed voxel
///     sits on. Every test starts from a 4x4x4 chunk at the origin and its six face neighbours, all asleep.
/// </summary>
[TestFixture]
public sealed class ClassificationWakeTests
{
    private const int Size = 4;

    private static readonly Int3[] Neighbors = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ];

    private static AtmosKernel CreateSleepingKernel()
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        foreach (var neighbor in Neighbors)
            kernel.CreateAndRegisterChunk(neighbor, Size, Size, Size);

        Assert.That(kernel.TryGetChunk(Int3.Zero, out var origin), Is.True);
        int channel = origin.GetOrCreateGasChannel(0);
        origin.ActiveGases[channel].Moles.AsSpan().Fill(2f);

        kernel.SleepChunk(Int3.Zero);
        foreach (var neighbor in Neighbors)
            kernel.SleepChunk(neighbor);

        return kernel;
    }

    private static Int3[] AwakeChunks(AtmosKernel kernel)
    {
        return new[] { Int3.Zero }.Concat(Neighbors)
            .Where(position => kernel.TryGetChunk(position, out var chunk) && chunk.IsAwake)
            .ToArray();
    }

    [Test]
    public void InteriorVoxelEdit_WakesOnlyItsChunk()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelClassification(Int3.Zero, 1, 2, 1, VoxelClassification.RoomSolid);

        Assert.That(AwakeChunks(kernel), Is.EqualTo(new[] { Int3.Zero }));
    }

    [Test]
    public void EdgeVoxelEdit_WakesTheNeighborAcrossThatFaceOnly()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelClassification(Int3.Zero, 0, 1, 2, VoxelClassification.RoomSolid);

        Assert.That(AwakeChunks(kernel), Is.EquivalentTo(new[] { Int3.Zero, Int3.NegX }));
    }

    [Test]
    public void VoxelSet_WakesNeighborsOnlyAcrossFacesThatChange()
    {
        var kernel = CreateSleepingKernel();
        kernel.SetVoxelClassification(Int3.Zero, 0, 0, 0, VoxelClassification.RoomSolid);
        foreach (var position in AwakeChunks(kernel))
            kernel.SleepChunk(position);

        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        kernel.SetVoxelSetClassification(
            [new AtmosVoxelAddress(Int3.Zero, 0), new AtmosVoxelAddress(Int3.Zero, chunk.GetIndex(Size - 1, 1, 1))],
            VoxelClassification.RoomSolid);

        Assert.That(AwakeChunks(kernel), Is.EquivalentTo(new[] { Int3.Zero, Int3.PosX }));
    }

    [Test]
    public void CornerVoxelEdit_WakesTheNeighborsAcrossEachFaceItSitsOn()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelClassification(Int3.Zero, Size - 1, Size - 1, 0, VoxelClassification.RoomVoid);

        Assert.That(AwakeChunks(kernel), Is.EquivalentTo(new[] { Int3.Zero, Int3.PosX, Int3.PosY, Int3.NegZ }));
    }

    [Test]
    public void ChunkAndBoundaryEdits_WakeAllSixNeighbors()
    {
        var expected = new[] { Int3.Zero }.Concat(Neighbors).ToArray();
        var chunkEdit = CreateSleepingKernel();
        var boundaryEdit = CreateSleepingKernel();

        chunkEdit.SetChunkClassification(Int3.Zero, VoxelClassification.RoomVoid);
        boundaryEdit.SetChunkBoundaryClassification(Int3.Zero, VoxelClassification.RoomSolid);

        Assert.Multiple(() =>
        {
            Assert.That(AwakeChunks(chunkEdit), Is.EquivalentTo(expected));
            Assert.That(AwakeChunks(boundaryEdit), Is.EquivalentTo(expected));
        });
    }

    // New chunks hold room 0 everywhere, so each edit assigns the classification the voxels already have.
    [Test]
    public void EditsThatChangeNothing_WakeNothing()
    {
        var kernel = CreateSleepingKernel();
        var unassigned = new VoxelClassification(VoxelClassification.RoomUnassigned);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        kernel.SetVoxelClassification(Int3.Zero, 0, 0, 0, unassigned);
        kernel.SetChunkBoundaryClassification(Int3.Zero, unassigned);
        kernel.SetChunkClassification(Int3.Zero, unassigned);
        kernel.EditVoxelBox(Box(new Int3(-2, -2, -2), new Int3(5, 5, 5), unassigned));

        Assert.Multiple(() =>
        {
            Assert.That(AwakeChunks(kernel), Is.Empty);
            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
        });
    }

    // No stage reads the room ID, so moving voxels from one air room to another changes nothing a chunk simulates.
    [Test]
    public void AirRoomRelabels_WakeNothing()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelClassification(Int3.Zero, 0, 0, 0, new VoxelClassification(2));
        kernel.SetChunkBoundaryClassification(Int3.Zero, new VoxelClassification(3));
        kernel.SetChunkClassification(Int3.Zero, new VoxelClassification(4));
        kernel.EditVoxelBox(Box(new Int3(-2, -2, -2), new Int3(5, 5, 5), new VoxelClassification(5)));
        kernel.SetVoxelSetClassification([new AtmosVoxelAddress(Int3.Zero, 0)], new VoxelClassification(6));

        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(AwakeChunks(kernel), Is.Empty);
            Assert.That(chunk.VoxelRoomMap[0], Is.EqualTo(6));
        });
    }

    [Test]
    public void SolidToVoid_WakesTheChunk()
    {
        var kernel = CreateSleepingKernel();
        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, VoxelClassification.RoomSolid);
        kernel.SleepChunk(Int3.Zero);

        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, VoxelClassification.RoomVoid);

        Assert.That(AwakeChunks(kernel), Is.EqualTo(new[] { Int3.Zero }));
    }

    // The box is a wall two voxels thick across the face that the origin shares with +X. It changes voxels on the two
    // sides of that face, so it wakes the two chunks and the chunks across the y faces that it reaches.
    [Test]
    public void BoxEditAndReplayedOperations_GiveTheWakesAndStateOfTheDirectCalls()
    {
        var min = new Int3(Size - 1, 0, 1);
        var max = new Int3(Size, Size - 1, 1);
        var direct = CreateSleepingKernel();
        var box = CreateSleepingKernel();
        var replayedDirect = CreateSleepingKernel();
        var replayedBox = CreateSleepingKernel();
        var directOperations = new List<AtmosOperation>();
        for (int y = min.Y; y <= max.Y; y++)
        for (int x = min.X; x <= max.X; x++)
        {
            var chunk = x < Size ? Int3.Zero : Int3.PosX;
            var index = (ushort)(x % Size + Size * (y + Size * min.Z));
            directOperations.Add(new SetVoxelClassificationOperation(chunk, index, VoxelClassification.RoomSolid));
            direct.SetVoxelClassification(chunk, index, VoxelClassification.RoomSolid);
        }

        var boxOperation = Box(min, max, VoxelClassification.RoomSolid);
        box.EditVoxelBox(boxOperation);
        foreach (var operation in directOperations)
            replayedDirect.ApplyRecordedOperation(operation);

        replayedBox.ApplyRecordedOperation(boxOperation);

        ulong expected = direct.CaptureCheckpoint().ComputeStateHash();
        Assert.Multiple(() =>
        {
            Assert.That(
                AwakeChunks(direct),
                Is.EquivalentTo(new[] { Int3.Zero, Int3.PosX, Int3.NegY, Int3.PosY }));

            Assert.That(AwakeChunks(box), Is.EquivalentTo(AwakeChunks(direct)));
            Assert.That(AwakeChunks(replayedDirect), Is.EquivalentTo(AwakeChunks(direct)));
            Assert.That(AwakeChunks(replayedBox), Is.EquivalentTo(AwakeChunks(direct)));
            Assert.That(box.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(replayedDirect.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(replayedBox.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(expected));
        });
    }

    private static EditVoxelBoxOperation Box(Int3 min, Int3 max, VoxelClassification classification)
    {
        return new EditVoxelBoxOperation(min, max, AtmosVoxelBoxParts.Classification, classification, VoxelFaces.None, 0f, 0f, 0f, []);
    }
}
