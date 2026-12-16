using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     These tests cover the blocked-face field of a chunk. Only air voxels carry a mask, and the restricted-voxel
///     count follows every write. A change wakes the chunks whose shared faces it changed. Each kernel test starts from
///     a 4x4x4 chunk at the origin and its six face neighbours, all asleep.
/// </summary>
[TestFixture]
public sealed class BlockedFacesTests
{
    private const int Size = 4;

    private static readonly Int3[] Neighbors = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ];

    private static AtmosKernel CreateSleepingKernel()
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        foreach (var neighbor in Neighbors)
            kernel.CreateAndRegisterChunk(neighbor, Size, Size, Size);

        kernel.SleepChunk(Int3.Zero);
        foreach (var neighbor in Neighbors)
            kernel.SleepChunk(neighbor);

        return kernel;
    }

    private static AtmosChunk Origin(AtmosKernel kernel)
    {
        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        return chunk;
    }

    private static Int3[] AwakeChunks(AtmosKernel kernel)
    {
        return new[] { Int3.Zero }.Concat(Neighbors)
            .Where(position => kernel.TryGetChunk(position, out var chunk) && chunk.IsAwake)
            .ToArray();
    }

    private static EditVoxelBoxOperation FacesBox(Int3 min, Int3 max, VoxelFaces faces)
    {
        return new EditVoxelBoxOperation(min, max, AtmosVoxelBoxParts.BlockedFaces, default, faces, 0f, 0f, 0f, []);
    }

    [Test]
    public void Setter_StoresTheMaskAndKeepsTheRestrictedCount()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        long topology = chunk.AirTopologyVersion;

        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 1, 1, VoxelFaces.PosX | VoxelFaces.NegY);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 1, 1, VoxelFaces.All);

        Assert.Multiple(() =>
        {
            Assert.That(kernel.GetBlockedFaces(Int3.Zero, chunk.GetIndex(1, 1, 1)), Is.EqualTo(VoxelFaces.PosX | VoxelFaces.NegY));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(2));
            Assert.That(chunk.HasRestrictedFaces, Is.True);
            Assert.That(chunk.AirTopologyVersion, Is.GreaterThan(topology));
        });

        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 1, 1, VoxelFaces.None);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 1, 1, VoxelFaces.NegZ);

        Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(1));
    }

    [Test]
    public void Setter_RejectsNonAirVoxelsAndReservedBitsWithoutChangingState()
    {
        var kernel = CreateSleepingKernel();
        kernel.SetVoxelClassification(Int3.Zero, 0, 0, 0, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 1, 0, 0, VoxelClassification.RoomVoid);
        kernel.SleepChunk(Int3.Zero);
        foreach (var neighbor in Neighbors)
            kernel.SleepChunk(neighbor);

        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() =>
                kernel.SetVoxelBlockedFaces(Int3.Zero, 0, 0, 0, VoxelFaces.PosX));

            Assert.Throws<InvalidOperationException>(() =>
                kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 0, 0, VoxelFaces.PosX));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 0, 0, (VoxelFaces)0b0100_0000));

            Assert.Throws<ArgumentException>(() =>
                kernel.EditVoxelBox(FacesBox(Int3.Zero, Int3.Zero, (VoxelFaces)0b1000_0000)));

            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
            Assert.That(AwakeChunks(kernel), Is.Empty);
        });
    }

    [Test]
    public void InteriorChange_WakesOnlyItsChunk()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 1, 1, VoxelFaces.All);

        Assert.That(AwakeChunks(kernel), Is.EqualTo(new[] { Int3.Zero }));
    }

    // The corner voxel sits on the -X, -Y and -Z chunk faces, but only its -X and +Y bits change. +Y is interior.
    [Test]
    public void EdgeChange_WakesOnlyTheNeighborsAcrossChangedEdgeFaces()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelBlockedFaces(Int3.Zero, 0, 0, 0, VoxelFaces.NegX | VoxelFaces.PosY);

        Assert.That(AwakeChunks(kernel), Is.EquivalentTo(new[] { Int3.Zero, Int3.NegX }));
    }

    [Test]
    public void UnchangedMask_WakesNothing()
    {
        var kernel = CreateSleepingKernel();
        kernel.SetVoxelBlockedFaces(Int3.Zero, 0, 0, 0, VoxelFaces.NegX);
        kernel.SleepChunk(Int3.Zero);
        kernel.SleepChunk(Int3.NegX);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        kernel.SetVoxelBlockedFaces(Int3.Zero, 0, 0, 0, VoxelFaces.NegX);
        kernel.EditVoxelBox(FacesBox(Int3.Zero, Int3.Zero, VoxelFaces.NegX));

        Assert.Multiple(() =>
        {
            Assert.That(AwakeChunks(kernel), Is.Empty);
            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void VoxelClassification_ToSolidOrVoid_ResetsTheMask_AndAirComesBackOpen()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 1, 1, VoxelFaces.All);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 1, 1, VoxelFaces.PosZ);

        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 2, 1, 1, VoxelClassification.RoomVoid);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.BlockedFaces.ToArray(), Is.All.EqualTo(VoxelFaces.None));
            Assert.That(chunk.RestrictedVoxelCount, Is.Zero);
        });

        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, new VoxelClassification(3));

        Assert.That(kernel.GetBlockedFaces(Int3.Zero, chunk.GetIndex(1, 1, 1)), Is.EqualTo(VoxelFaces.None));
    }

    // Each path that turns air voxels solid or void must reset their masks. Or else a stage would read a stale mask on
    // a wall, and the restore check would reject the next checkpoint.
    [TestCase("chunk")]
    [TestCase("boundary")]
    [TestCase("box")]
    public void RegionClassification_ToSolidOrVoid_ResetsTheMasksItCovers(string path)
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 0, 1, 1, VoxelFaces.PosX);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 1, 1, VoxelFaces.PosY);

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
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(0, 1, 1)], Is.EqualTo(VoxelFaces.None));
            Assert.That(
                chunk.BlockedFaces[chunk.GetIndex(1, 1, 1)],
                Is.EqualTo(interiorSurvives ? VoxelFaces.PosY : VoxelFaces.None));

            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(interiorSurvives ? 1 : 0));
            Assert.DoesNotThrow(() => AtmosChunkCheckpoint.Capture(chunk).Materialize().Release());
        });
    }

    [Test]
    public void MixturePoolRelease_ResetsTheCellMask()
    {
        using var pool = new AtmosGasMixturePool();
        var mixture = pool.Allocate(1f, 300f);
        var page = pool.GetPage(0);
        var cell = (ushort)mixture.Slot;
        page.SetBlockedFaces(cell, VoxelFaces.All);

        pool.Release(mixture.Slot, mixture.Generation);

        Assert.Multiple(() =>
        {
            Assert.That(page.BlockedFaces[cell], Is.EqualTo(VoxelFaces.None));
            Assert.That(page.RestrictedVoxelCount, Is.Zero);
        });
    }

    [Test]
    public void BoxPart_WritesAirVoxelsAfterTheClassificationPart_AndCountsTheSkippedOnes()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        kernel.SetVoxelClassification(Int3.Zero, 1, 0, 0, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 2, 0, 0, VoxelClassification.RoomVoid);

        // The row runs from x = 0 to x = 4. The voxel at x = 4 lies in the +X neighbour, which is all air.
        var counts = kernel.EditVoxelBox(
            new EditVoxelBoxOperation(
                Int3.Zero,
                new Int3(Size, 0, 0),
                AtmosVoxelBoxParts.BlockedFaces,
                default,
                VoxelFaces.PosZ,
                0f,
                0f,
                0f,
                []));

        Assert.Multiple(() =>
        {
            Assert.That(counts.SolidOrVoidVoxelsSkipped, Is.EqualTo(2));
            Assert.That(counts.VoxelsEdited, Is.EqualTo(Size + 1));
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(0, 0, 0)], Is.EqualTo(VoxelFaces.PosZ));
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(1, 0, 0)], Is.EqualTo(VoxelFaces.None));
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(2, 0, 0)], Is.EqualTo(VoxelFaces.None));
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(3, 0, 0)], Is.EqualTo(VoxelFaces.PosZ));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(2));
        });

        // Here the classification part turns (3, 0, 0) back into air before the faces part runs, so nothing is skipped.
        var sequenced = CreateSleepingKernel();
        sequenced.SetVoxelClassification(Int3.Zero, 3, 0, 0, VoxelClassification.RoomSolid);
        var both = sequenced.EditVoxelBox(
            new EditVoxelBoxOperation(
                new Int3(1, 0, 0),
                new Int3(3, 0, 0),
                AtmosVoxelBoxParts.Classification | AtmosVoxelBoxParts.BlockedFaces,
                new VoxelClassification(2),
                VoxelFaces.NegY,
                0f,
                0f,
                0f,
                []));

        var sequencedChunk = Origin(sequenced);
        Assert.Multiple(() =>
        {
            Assert.That(both.SolidOrVoidVoxelsSkipped, Is.Zero);
            Assert.That(sequencedChunk.BlockedFaces[sequencedChunk.GetIndex(3, 0, 0)], Is.EqualTo(VoxelFaces.NegY));
            Assert.That(sequencedChunk.RestrictedVoxelCount, Is.EqualTo(3));
        });
    }

    [Test]
    public void BoxPart_WakesLikeTheSingleVoxelSetter()
    {
        var box = CreateSleepingKernel();
        var direct = CreateSleepingKernel();

        // The box holds the voxels (0..1, 2, 2). Only (0, 2, 2) sits on a chunk face, -X, and its -X bit changes.
        box.EditVoxelBox(FacesBox(new Int3(0, 2, 2), new Int3(1, 2, 2), VoxelFaces.NegX | VoxelFaces.PosY));
        direct.SetVoxelBlockedFaces(Int3.Zero, 0, 2, 2, VoxelFaces.NegX | VoxelFaces.PosY);
        direct.SetVoxelBlockedFaces(Int3.Zero, 1, 2, 2, VoxelFaces.NegX | VoxelFaces.PosY);

        Assert.Multiple(() =>
        {
            Assert.That(AwakeChunks(box), Is.EquivalentTo(new[] { Int3.Zero, Int3.NegX }));
            Assert.That(AwakeChunks(direct), Is.EquivalentTo(AwakeChunks(box)));
            Assert.That(box.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(direct.CaptureCheckpoint().ComputeStateHash()));
        });
    }

    [Test]
    public void ReplayedOperations_GiveTheLiveState()
    {
        var live = CreateSleepingKernel();
        var replayed = CreateSleepingKernel();
        var operations = new AtmosOperation[]
        {
            new SetVoxelBlockedFacesOperation(Int3.Zero, 5, VoxelFaces.PosX),
            FacesBox(new Int3(-1, 0, 0), new Int3(1, 1, 0), VoxelFaces.NegZ | VoxelFaces.PosZ)
        };

        live.SetVoxelBlockedFaces(Int3.Zero, 5, VoxelFaces.PosX);
        live.EditVoxelBox((EditVoxelBoxOperation)operations[1]);
        foreach (var operation in operations)
            replayed.ApplyRecordedOperation(operation);

        Assert.Multiple(() =>
        {
            Assert.That(replayed.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(live.CaptureCheckpoint().ComputeStateHash()));
            Assert.That(AwakeChunks(replayed), Is.EquivalentTo(AwakeChunks(live)));
        });
    }

    [Test]
    public void Checkpoint_RoundTripsTheMask_RebuildsTheCount_AndHashesIt()
    {
        var kernel = CreateSleepingKernel();
        ulong open = kernel.CaptureCheckpoint().ComputeStateHash();
        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 2, 3, VoxelFaces.NegY | VoxelFaces.PosZ);
        kernel.SleepChunk(Int3.Zero);
        var checkpoint = kernel.CaptureCheckpoint();
        var chunkCheckpoint = checkpoint.Chunks.Single(static chunk => chunk.Position == Int3.Zero);

        var sink = new StateBinarySink();
        NumosState.Write(ref sink, chunkCheckpoint);
        var reader = new StateReader(sink.WrittenSpan.ToArray());
        var decoded = NumosState.Read<AtmosChunkCheckpoint>(ref reader);

        var restored = CreateSleepingKernel();
        restored.RestoreCheckpoint(checkpoint, 0);
        var chunk = Origin(restored);

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint.ComputeStateHash(), Is.Not.EqualTo(open));
            Assert.That(decoded.BlockedFaces, Is.EqualTo(chunkCheckpoint.BlockedFaces));
            Assert.That(NumosState.ComputeHash(decoded), Is.EqualTo(NumosState.ComputeHash(chunkCheckpoint)));
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(1, 2, 3)], Is.EqualTo(VoxelFaces.NegY | VoxelFaces.PosZ));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(1));
            Assert.That(restored.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        });
    }

    // A raw array write skips the setters, which is how a corrupt or hand-built checkpoint gets a mask on a wall.
    [Test]
    public void Restore_RejectsASolidOrVoidVoxelWithBlockedFaces()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, VoxelClassification.RoomSolid);
        chunk.BlockedFaces[chunk.GetIndex(1, 1, 1)] = VoxelFaces.PosX;
        var checkpoint = kernel.CaptureCheckpoint();
        var chunkCheckpoint = checkpoint.Chunks.Single(static entry => entry.Position == Int3.Zero);
        var sink = new StateBinarySink();
        NumosState.Write(ref sink, chunkCheckpoint);
        byte[] bytes = sink.WrittenSpan.ToArray();

        var target = CreateSleepingKernel();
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

    // The check skips runs of open voxels, so the reported index guards the offset arithmetic of that skip.
    [Test]
    public void Decode_NamesTheFirstBadVoxelAfterOpenVoxels()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        ushort reserved = chunk.GetIndex(1, 1, 1);
        ushort later = chunk.GetIndex(2, 2, 2);
        ushort permeable = chunk.GetIndex(3, 1, 2);
        chunk.BlockedFaces[reserved] = (VoxelFaces)0x80;
        chunk.BlockedFaces[later] = (VoxelFaces)0x80;
        chunk.Permeability[permeable] = 2f;

        Assert.That(
            DecodeError(kernel),
            Is.EqualTo($"The blocked-face mask of voxel {reserved} sets a reserved bit."));

        chunk.BlockedFaces[reserved] = VoxelFaces.None;
        chunk.BlockedFaces[later] = VoxelFaces.None;
        Assert.That(
            DecodeError(kernel),
            Is.EqualTo($"The permeability of voxel {permeable} is not a normal float in (0, 1]."));
    }

    private static string DecodeError(AtmosKernel kernel)
    {
        var chunkCheckpoint = kernel.CaptureCheckpoint().Chunks.Single(static entry => entry.Position == Int3.Zero);
        var sink = new StateBinarySink();
        NumosState.Write(ref sink, chunkCheckpoint);
        byte[] bytes = sink.WrittenSpan.ToArray();
        return Assert.Throws<InvalidDataException>(() =>
        {
            var reader = new StateReader(bytes);
            NumosState.Read<AtmosChunkCheckpoint>(ref reader);
        })!.Message;
    }

    [Test]
    public void Snapshots_CarryTheMask()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Origin(kernel);
        ushort index = chunk.GetIndex(2, 2, 2);
        kernel.SetVoxelBlockedFaces(Int3.Zero, index, VoxelFaces.NegZ);

        var full = kernel.GetChunkSnapshot(Int3.Zero);
        var withoutFaces = chunk.GetNetworkSnapshot(AtmosChunkSnapshotFields.Pressure);
        var voxel = kernel.GetVoxelSnapshot(Int3.Zero, index);

        Assert.Multiple(() =>
        {
            Assert.That(full.HasFields(AtmosChunkSnapshotFields.BlockedFaces), Is.True);
            Assert.That(full.BlockedFaces[index], Is.EqualTo(VoxelFaces.NegZ));
            Assert.That(withoutFaces.BlockedFaces, Is.Empty);
            Assert.That(withoutFaces.HasFields(AtmosChunkSnapshotFields.BlockedFaces), Is.False);
            Assert.That(voxel.BlockedFaces, Is.EqualTo(VoxelFaces.NegZ));
        });
    }
}