using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     These tests cover the host and stage occupied volumes of a chunk. Only air voxels hold a non-zero value, and
///     the occupied-voxel count follows the two fields together. Each kernel test starts from a 4x4x4 chunk at the
///     origin and its six face neighbours.
/// </summary>
[TestFixture]
public sealed class OccupiedVolumeStorageTests
{
    private const int Size = 4;

    private static readonly Int3[] Neighbors = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ];

    private static AtmosKernel CreateKernel()
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        foreach (var neighbor in Neighbors)
            kernel.CreateAndRegisterChunk(neighbor, Size, Size, Size);

        return kernel;
    }

    private static AtmosChunk Chunk(AtmosKernel kernel, Int3 position)
    {
        Assert.That(kernel.TryGetChunk(position, out var chunk), Is.True);
        return chunk;
    }

    [Test]
    public void NewChunk_HasNoOccupiedVolume()
    {
        var chunk = Chunk(CreateKernel(), Int3.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.HostOccupiedVolume.ToArray(), Is.All.EqualTo(0f));
            Assert.That(chunk.StageOccupiedVolume.ToArray(), Is.All.EqualTo(0f));
            Assert.That(chunk.HasOccupiedVolume, Is.False);
        });
    }

    [Test]
    public void Setters_StoreTheValue_AndCountEachVoxelOnce()
    {
        var chunk = Chunk(CreateKernel(), Int3.Zero);
        ushort first = chunk.GetIndex(1, 1, 1);
        ushort second = chunk.GetIndex(2, 1, 1);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.SetHostOccupiedVolume(first, 0.25f), Is.True);
            Assert.That(chunk.SetHostOccupiedVolume(first, 0.25f), Is.False);
            Assert.That(chunk.SetStageOccupiedVolume(first, 0.5f), Is.True);
            Assert.That(chunk.OccupiedVoxelCount, Is.EqualTo(1));
            Assert.That(chunk.SetStageOccupiedVolume(second, -0.125f), Is.True);
            Assert.That(chunk.OccupiedVoxelCount, Is.EqualTo(2));
            Assert.That(chunk.HostOccupiedVolume[first], Is.EqualTo(0.25f));
            Assert.That(chunk.StageOccupiedVolume[second], Is.EqualTo(-0.125f));

            // The stage field still holds the first voxel.
            Assert.That(chunk.SetHostOccupiedVolume(first, 0f), Is.True);
            Assert.That(chunk.OccupiedVoxelCount, Is.EqualTo(2));
            Assert.That(chunk.SetStageOccupiedVolume(first, 0f), Is.True);
            Assert.That(chunk.OccupiedVoxelCount, Is.EqualTo(1));

            // Negative zero is zero, so the voxel stops counting.
            Assert.That(chunk.SetStageOccupiedVolume(second, -0f), Is.True);
            Assert.That(chunk.OccupiedVoxelCount, Is.Zero);
            Assert.That(chunk.HasOccupiedVolume, Is.False);
        });
    }

    [Test]
    public void Rebuild_CountsRawWrites_AndSkipsNegativeZero()
    {
        var chunk = Chunk(CreateKernel(), Int3.Zero);
        chunk.HostOccupiedVolume[3] = -0f;
        chunk.HostOccupiedVolume[5] = 0.1f;
        chunk.StageOccupiedVolume[5] = 0.2f;
        chunk.StageOccupiedVolume[9] = 0.3f;

        chunk.RebuildOccupiedVoxelCount();

        Assert.That(chunk.OccupiedVoxelCount, Is.EqualTo(2));
    }

    [Test]
    public void VoxelClassification_ToSolidOrVoid_ResetsBothFields()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        chunk.SetHostOccupiedVolume(chunk.GetIndex(1, 1, 1), 0.5f);
        chunk.SetStageOccupiedVolume(chunk.GetIndex(1, 1, 1), 0.25f);
        chunk.SetStageOccupiedVolume(chunk.GetIndex(2, 1, 1), 0.25f);

        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 2, 1, 1, VoxelClassification.RoomVoid);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.HostOccupiedVolume.ToArray(), Is.All.EqualTo(0f));
            Assert.That(chunk.StageOccupiedVolume.ToArray(), Is.All.EqualTo(0f));
            Assert.That(chunk.OccupiedVoxelCount, Is.Zero);
        });
    }

    // Each path that turns air voxels solid or void must reset their occupied volumes, or the restore check would
    // reject the next checkpoint.
    [TestCase("chunk")]
    [TestCase("boundary")]
    [TestCase("box")]
    public void RegionClassification_ToSolidOrVoid_ResetsTheOccupiedVolumesItCovers(string path)
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        chunk.SetHostOccupiedVolume(chunk.GetIndex(0, 1, 1), 0.5f);
        chunk.SetStageOccupiedVolume(chunk.GetIndex(1, 1, 1), 0.25f);

        switch (path)
        {
            case "chunk":
                kernel.SetChunkClassification(Int3.Zero, VoxelClassification.RoomVoid);
                break;
            case "boundary":
                kernel.SetChunkBoundaryClassification(Int3.Zero, VoxelClassification.RoomSolid);
                break;
            default:
                kernel.EditVoxelBox(
                    new EditVoxelBoxOperation(
                        Int3.Zero,
                        new Int3(0, Size - 1, Size - 1),
                        AtmosVoxelBoxParts.Classification,
                        VoxelClassification.RoomSolid,
                        VoxelFaces.None,
                        0f,
                        0f,
                        0f,
                        []));

                break;
        }

        bool interiorSurvives = path != "chunk";
        Assert.Multiple(() =>
        {
            Assert.That(chunk.HostOccupiedVolume[chunk.GetIndex(0, 1, 1)], Is.Zero);
            Assert.That(chunk.StageOccupiedVolume[chunk.GetIndex(1, 1, 1)], Is.EqualTo(interiorSurvives ? 0.25f : 0f));
            Assert.That(chunk.OccupiedVoxelCount, Is.EqualTo(interiorSurvives ? 1 : 0));
            Assert.DoesNotThrow(() => AtmosChunkCheckpoint.Capture(chunk).Materialize().Release());
        });
    }

    [Test]
    public void MixturePoolRelease_ResetsTheCellOccupiedVolumes()
    {
        using var pool = new AtmosGasMixturePool();
        var mixture = pool.Allocate(1f, 300f);
        var page = pool.GetPage(0);
        var cell = (ushort)mixture.Slot;
        page.SetHostOccupiedVolume(cell, 0.5f);
        page.SetStageOccupiedVolume(cell, 0.25f);

        pool.Release(mixture.Slot, mixture.Generation);

        Assert.Multiple(() =>
        {
            Assert.That(page.HostOccupiedVolume[cell], Is.Zero);
            Assert.That(page.StageOccupiedVolume[cell], Is.Zero);
            Assert.That(page.OccupiedVoxelCount, Is.Zero);
        });
    }

    [Test]
    public void Checkpoint_RoundTripsBothFields_RebuildsTheCount_AndHashesThem()
    {
        var kernel = CreateKernel();
        ulong empty = kernel.CaptureCheckpoint().ComputeStateHash();
        var chunk = Chunk(kernel, Int3.Zero);
        chunk.SetHostOccupiedVolume(chunk.GetIndex(1, 2, 3), 0.125f);
        chunk.SetStageOccupiedVolume(chunk.GetIndex(1, 2, 3), 0.25f);
        chunk.SetStageOccupiedVolume(chunk.GetIndex(3, 0, 0), 0.5f);
        var checkpoint = kernel.CaptureCheckpoint();
        var chunkCheckpoint = checkpoint.Chunks.Single(static entry => entry.Position == Int3.Zero);

        var sink = new StateBinarySink();
        NumosState.Write(ref sink, chunkCheckpoint);
        var reader = new StateReader(sink.WrittenSpan.ToArray());
        var decoded = NumosState.Read<AtmosChunkCheckpoint>(ref reader);

        var restored = CreateKernel();
        restored.RestoreCheckpoint(checkpoint, 0);
        var restoredChunk = Chunk(restored, Int3.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint.ComputeStateHash(), Is.Not.EqualTo(empty));
            Assert.That(decoded.HostOccupiedVolume, Is.EqualTo(chunkCheckpoint.HostOccupiedVolume));
            Assert.That(decoded.StageOccupiedVolume, Is.EqualTo(chunkCheckpoint.StageOccupiedVolume));
            Assert.That(restoredChunk.HostOccupiedVolume[restoredChunk.GetIndex(1, 2, 3)], Is.EqualTo(0.125f));
            Assert.That(restoredChunk.StageOccupiedVolume[restoredChunk.GetIndex(3, 0, 0)], Is.EqualTo(0.5f));
            Assert.That(restoredChunk.OccupiedVoxelCount, Is.EqualTo(2));
            Assert.That(restored.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        });
    }

    [Test]
    public void Checkpoint_HashesTheHostAndStageFieldsApart()
    {
        var host = CreateKernel();
        var stage = CreateKernel();
        Chunk(host, Int3.Zero).SetHostOccupiedVolume(5, 0.25f);
        Chunk(stage, Int3.Zero).SetStageOccupiedVolume(5, 0.25f);

        Assert.That(
            host.CaptureCheckpoint().ComputeStateHash(),
            Is.Not.EqualTo(stage.CaptureCheckpoint().ComputeStateHash()));
    }

    // A raw array write skips the setters. This is how a corrupt or hand-built checkpoint gets an occupied volume on
    // a wall or a non-finite value on an air voxel.
    [TestCase("solid", "host", 0.5f)]
    [TestCase("void", "stage", 0.5f)]
    [TestCase("air", "host", float.NaN)]
    [TestCase("air", "stage", float.PositiveInfinity)]
    [TestCase("air", "host", float.NegativeInfinity)]
    public void Restore_RejectsInvalidOccupiedVolume(string voxel, string field, float volume)
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = chunk.GetIndex(1, 1, 1);
        if (voxel == "solid")
            kernel.SetVoxelClassification(Int3.Zero, index, VoxelClassification.RoomSolid);
        else if (voxel == "void")
            kernel.SetVoxelClassification(Int3.Zero, index, VoxelClassification.RoomVoid);

        if (field == "host")
            chunk.HostOccupiedVolume[index] = volume;
        else
            chunk.StageOccupiedVolume[index] = volume;

        var checkpoint = kernel.CaptureCheckpoint();
        var chunkCheckpoint = checkpoint.Chunks.Single(static entry => entry.Position == Int3.Zero);
        var sink = new StateBinarySink();
        NumosState.Write(ref sink, chunkCheckpoint);
        byte[] bytes = sink.WrittenSpan.ToArray();

        var target = CreateKernel();
        ulong before = target.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => target.RestoreCheckpoint(checkpoint, 0));
            Assert.That(target.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
            Assert.Throws<InvalidDataException>(() =>
            {
                var reader = new StateReader(bytes);
                NumosState.Read<AtmosChunkCheckpoint>(ref reader);
            });
        });
    }

    [Test]
    public void Restore_AcceptsNegativeZeroOnASolidVoxel()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = chunk.GetIndex(1, 1, 1);
        kernel.SetVoxelClassification(Int3.Zero, index, VoxelClassification.RoomSolid);
        chunk.HostOccupiedVolume[index] = -0f;

        var checkpoint = kernel.CaptureCheckpoint();
        var target = CreateKernel();

        Assert.DoesNotThrow(() => target.RestoreCheckpoint(checkpoint, 0));
        Assert.That(Chunk(target, Int3.Zero).OccupiedVoxelCount, Is.Zero);
    }

    [Test]
    public void Snapshots_CarryTheOccupiedVolumes_AndTheGasVolume()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = chunk.GetIndex(2, 2, 2);
        ushort solid = chunk.GetIndex(0, 0, 0);
        chunk.SetHostOccupiedVolume(index, 0.25f);
        chunk.SetStageOccupiedVolume(index, 0.125f);
        kernel.SetVoxelClassification(Int3.Zero, solid, VoxelClassification.RoomSolid);

        var full = kernel.GetChunkSnapshot(Int3.Zero);
        var without = chunk.GetNetworkSnapshot(AtmosChunkSnapshotFields.Pressure);
        var voxel = kernel.GetVoxelSnapshot(Int3.Zero, index);
        var open = kernel.GetVoxelSnapshot(Int3.Zero, chunk.GetIndex(1, 2, 2));
        var wall = kernel.GetVoxelSnapshot(Int3.Zero, solid);

        Assert.Multiple(() =>
        {
            Assert.That(full.HasFields(AtmosChunkSnapshotFields.OccupiedVolume), Is.True);
            Assert.That(full.HostOccupiedVolume[index], Is.EqualTo(0.25f));
            Assert.That(full.StageOccupiedVolume[index], Is.EqualTo(0.125f));
            Assert.That(without.HostOccupiedVolume, Is.Empty);
            Assert.That(without.StageOccupiedVolume, Is.Empty);
            Assert.That(without.HasFields(AtmosChunkSnapshotFields.OccupiedVolume), Is.False);
            Assert.That(voxel.GasVolume, Is.EqualTo(AtmosConfigDefaults.VoxelVolume - 0.25f - 0.125f));
            Assert.That(open.GasVolume, Is.EqualTo(AtmosConfigDefaults.VoxelVolume));
            Assert.That(wall.GasVolume, Is.Zero);
        });
    }
}