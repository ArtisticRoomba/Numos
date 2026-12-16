using System.Text;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     These tests cover the permeability field of a chunk. Only air voxels carry a value below 1, and the
///     restricted-voxel count follows the mask and the permeability together. A change wakes the chunk and the
///     neighbours across its chunk edges. Each kernel test starts from a 4x4x4 chunk at the origin and its six face
///     neighbours, all asleep.
/// </summary>
[TestFixture]
public sealed class PermeabilityTests
{
    private const int Size = 4;

    private static readonly Int3[] Neighbors = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ];

    private static AtmosKernel CreateSleepingKernel()
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        foreach (var neighbor in Neighbors)
            kernel.CreateAndRegisterChunk(neighbor, Size, Size, Size);

        SleepAll(kernel);
        return kernel;
    }

    private static void SleepAll(AtmosKernel kernel)
    {
        kernel.SleepChunk(Int3.Zero);
        foreach (var neighbor in Neighbors)
            kernel.SleepChunk(neighbor);
    }

    private static AtmosChunk Chunk(AtmosKernel kernel, Int3 position)
    {
        Assert.That(kernel.TryGetChunk(position, out var chunk), Is.True);
        return chunk;
    }

    private static Int3[] AwakeChunks(AtmosKernel kernel)
    {
        return new[] { Int3.Zero }.Concat(Neighbors)
            .Where(position => kernel.TryGetChunk(position, out var chunk) && chunk.IsAwake)
            .ToArray();
    }

    private static EditVoxelBoxOperation Box(
        Int3 min, Int3 max, AtmosVoxelBoxParts parts, VoxelFaces faces = VoxelFaces.None, float permeability = 0f,
        VoxelClassification classification = default)
    {
        return new EditVoxelBoxOperation(min, max, parts, classification, faces, permeability, 0f, 0f, []);
    }

    [Test]
    public void NewChunk_IsOpen()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.Permeability.ToArray(), Is.All.EqualTo(VoxelPermeability.Open));
            Assert.That(chunk.HasRestrictedFaces, Is.False);
        });
    }

    [Test]
    public void Setter_StoresTheValue_BumpsTheTopology_AndKeepsTheCount()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        long topology = chunk.AirTopologyVersion;

        kernel.SetVoxelPermeability(Int3.Zero, 1, 1, 1, 0.25f);

        Assert.Multiple(() =>
        {
            Assert.That(kernel.GetPermeability(Int3.Zero, chunk.GetIndex(1, 1, 1)), Is.EqualTo(0.25f));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(1));
            Assert.That(chunk.AirTopologyVersion, Is.GreaterThan(topology));
        });

        kernel.SetVoxelPermeability(Int3.Zero, 1, 1, 1, VoxelPermeability.Open);

        Assert.That(chunk.HasRestrictedFaces, Is.False);
    }

    // A voxel with a mask and a permeability below 1 is one restricted voxel. Counting it twice would leave the chunk
    // restricted after both fields are cleared, and counting it once per field cleared would go negative.
    [Test]
    public void RestrictedCount_CountsEachVoxelOnce()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);

        kernel.SetVoxelBlockedFaces(Int3.Zero, 0, 0, 0, VoxelFaces.PosX);
        kernel.SetVoxelPermeability(Int3.Zero, 1, 0, 0, 0.5f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 0, 0, VoxelFaces.NegY);
        kernel.SetVoxelPermeability(Int3.Zero, 2, 0, 0, 0.5f);
        int all = chunk.RestrictedVoxelCount;

        kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 0, 0, VoxelFaces.None);
        int permeabilityLeft = chunk.RestrictedVoxelCount;
        kernel.SetVoxelPermeability(Int3.Zero, 2, 0, 0, VoxelPermeability.Open);
        int bothCleared = chunk.RestrictedVoxelCount;
        chunk.RebuildRestrictedVoxelCount();

        Assert.Multiple(() =>
        {
            Assert.That(all, Is.EqualTo(3));
            Assert.That(permeabilityLeft, Is.EqualTo(3));
            Assert.That(bothCleared, Is.EqualTo(2));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(2));
        });
    }

    [TestCase(0f)]
    [TestCase(float.Epsilon)]
    [TestCase(float.NaN)]
    [TestCase(1.5f)]
    [TestCase(float.PositiveInfinity)]
    public void Setters_RejectInvalidValuesWithoutChangingState(float permeability)
    {
        var kernel = CreateSleepingKernel();
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => kernel.SetVoxelPermeability(Int3.Zero, 1, 1, 1, permeability));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.ApplyRecordedOperation(new SetVoxelPermeabilityOperation(Int3.Zero, 5, permeability)));

            Assert.Throws<ArgumentException>(() =>
                kernel.EditVoxelBox(Box(Int3.Zero, new Int3(1, 1, 1), AtmosVoxelBoxParts.Permeability, permeability: permeability)));

            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
            Assert.That(AwakeChunks(kernel), Is.Empty);
        });
    }

    [Test]
    public void Setter_RejectsSolidAndVoidVoxelsWithoutChangingState()
    {
        var kernel = CreateSleepingKernel();
        kernel.SetVoxelClassification(Int3.Zero, 0, 0, 0, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 1, 0, 0, VoxelClassification.RoomVoid);
        SleepAll(kernel);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => kernel.SetVoxelPermeability(Int3.Zero, 0, 0, 0, 0.5f));
            Assert.Throws<InvalidOperationException>(() => kernel.SetVoxelPermeability(Int3.Zero, 1, 0, 0, 0.5f));
            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
            Assert.That(AwakeChunks(kernel), Is.Empty);
        });
    }

    [Test]
    public void InteriorChange_WakesOnlyItsChunk()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelPermeability(Int3.Zero, 1, 1, 1, 0.5f);

        Assert.That(AwakeChunks(kernel), Is.EqualTo(new[] { Int3.Zero }));
    }

    // A permeability scales all six faces, so a corner voxel wakes the neighbour across each of its three chunk edges.
    [Test]
    public void CornerChange_WakesTheNeighborsAcrossEachChunkEdgeItSitsOn()
    {
        var kernel = CreateSleepingKernel();

        kernel.SetVoxelPermeability(Int3.Zero, 0, 0, Size - 1, 0.5f);

        Assert.That(AwakeChunks(kernel), Is.EquivalentTo(new[] { Int3.Zero, Int3.NegX, Int3.NegY, Int3.PosZ }));
    }

    [Test]
    public void UnchangedValue_WakesNothing()
    {
        var kernel = CreateSleepingKernel();
        kernel.SetVoxelPermeability(Int3.Zero, 0, 0, 0, 0.5f);
        SleepAll(kernel);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        kernel.SetVoxelPermeability(Int3.Zero, 0, 0, 0, 0.5f);
        kernel.EditVoxelBox(Box(Int3.Zero, Int3.Zero, AtmosVoxelBoxParts.Permeability, permeability: 0.5f));

        Assert.Multiple(() =>
        {
            Assert.That(AwakeChunks(kernel), Is.Empty);
            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void VoxelClassification_ToSolidOrVoid_ResetsThePermeability_AndAirComesBackOpen()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        kernel.SetVoxelPermeability(Int3.Zero, 1, 1, 1, 0.5f);
        kernel.SetVoxelPermeability(Int3.Zero, 2, 1, 1, 0.5f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 2, 1, 1, VoxelFaces.PosZ);

        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 2, 1, 1, VoxelClassification.RoomVoid);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.Permeability.ToArray(), Is.All.EqualTo(VoxelPermeability.Open));
            Assert.That(chunk.RestrictedVoxelCount, Is.Zero);
        });

        kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, new VoxelClassification(3));

        Assert.That(kernel.GetPermeability(Int3.Zero, chunk.GetIndex(1, 1, 1)), Is.EqualTo(VoxelPermeability.Open));
    }

    // Each path that turns air voxels solid or void must reset their permeability, or the restore check would reject
    // the next checkpoint.
    [TestCase("chunk")]
    [TestCase("boundary")]
    [TestCase("box")]
    public void RegionClassification_ToSolidOrVoid_ResetsThePermeabilityItCovers(string path)
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        kernel.SetVoxelPermeability(Int3.Zero, 0, 1, 1, 0.5f);
        kernel.SetVoxelPermeability(Int3.Zero, 1, 1, 1, 0.25f);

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
                    Box(
                        Int3.Zero,
                        new Int3(0, Size - 1, Size - 1),
                        AtmosVoxelBoxParts.Classification,
                        classification: VoxelClassification.RoomSolid));

                break;
        }

        bool interiorSurvives = path != "chunk";
        Assert.Multiple(() =>
        {
            Assert.That(chunk.Permeability[chunk.GetIndex(0, 1, 1)], Is.EqualTo(VoxelPermeability.Open));
            Assert.That(
                chunk.Permeability[chunk.GetIndex(1, 1, 1)],
                Is.EqualTo(interiorSurvives ? 0.25f : VoxelPermeability.Open));

            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(interiorSurvives ? 1 : 0));
            Assert.DoesNotThrow(() => AtmosChunkCheckpoint.Capture(chunk).Materialize().Release());
        });
    }

    [Test]
    public void MixturePoolRelease_ResetsTheCellPermeability()
    {
        using var pool = new AtmosGasMixturePool();
        var mixture = pool.Allocate(1f, 300f);
        var page = pool.GetPage(0);
        var cell = (ushort)mixture.Slot;
        page.SetPermeability(cell, 0.5f);

        pool.Release(mixture.Slot, mixture.Generation);

        Assert.Multiple(() =>
        {
            Assert.That(page.Permeability[cell], Is.EqualTo(VoxelPermeability.Open));
            Assert.That(page.RestrictedVoxelCount, Is.Zero);
        });
    }

    [Test]
    public void BoxPart_WritesAirVoxelsAfterTheClassificationPart()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        kernel.SetVoxelClassification(Int3.Zero, 3, 0, 0, VoxelClassification.RoomSolid);

        // The classification part turns (3, 0, 0) back into air before the permeability part runs.
        var counts = kernel.EditVoxelBox(
            Box(
                new Int3(1, 0, 0),
                new Int3(3, 0, 0),
                AtmosVoxelBoxParts.Classification | AtmosVoxelBoxParts.Permeability,
                permeability: 0.5f,
                classification: new VoxelClassification(2)));

        Assert.Multiple(() =>
        {
            Assert.That(counts.SolidOrVoidVoxelsSkipped, Is.Zero);
            Assert.That(chunk.Permeability[chunk.GetIndex(3, 0, 0)], Is.EqualTo(0.5f));
            Assert.That(chunk.Permeability[chunk.GetIndex(0, 0, 0)], Is.EqualTo(VoxelPermeability.Open));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(3));
        });
    }

    // Painting faces and permeability over a wall in one edit skips each wall voxel once. A count per part would
    // report twice the walls the host painted over.
    [Test]
    public void BoxParts_CountEachSkippedVoxelOnce()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        kernel.SetVoxelClassification(Int3.Zero, 1, 0, 0, VoxelClassification.RoomSolid);
        kernel.SetVoxelClassification(Int3.Zero, 2, 0, 0, VoxelClassification.RoomVoid);

        var both = kernel.EditVoxelBox(
            Box(
                Int3.Zero,
                new Int3(Size - 1, 0, 0),
                AtmosVoxelBoxParts.BlockedFaces | AtmosVoxelBoxParts.Permeability,
                VoxelFaces.PosZ,
                0.5f));

        var permeabilityOnly = kernel.EditVoxelBox(
            Box(Int3.Zero, new Int3(Size - 1, 0, 0), AtmosVoxelBoxParts.Permeability, permeability: 0.25f));

        Assert.Multiple(() =>
        {
            Assert.That(both.SolidOrVoidVoxelsSkipped, Is.EqualTo(2));
            Assert.That(permeabilityOnly.SolidOrVoidVoxelsSkipped, Is.EqualTo(2));
            Assert.That(chunk.BlockedFaces[chunk.GetIndex(0, 0, 0)], Is.EqualTo(VoxelFaces.PosZ));
            Assert.That(chunk.Permeability[chunk.GetIndex(0, 0, 0)], Is.EqualTo(0.25f));
            Assert.That(chunk.Permeability[chunk.GetIndex(1, 0, 0)], Is.EqualTo(VoxelPermeability.Open));
            Assert.That(chunk.Permeability[chunk.GetIndex(2, 0, 0)], Is.EqualTo(VoxelPermeability.Open));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(2));
        });
    }

    [Test]
    public void BoxPart_WakesLikeTheSingleVoxelSetter()
    {
        var box = CreateSleepingKernel();
        var direct = CreateSleepingKernel();

        // The box holds the voxels (0..1, 2, 2). Only (0, 2, 2) sits on a chunk edge, -X.
        box.EditVoxelBox(Box(new Int3(0, 2, 2), new Int3(1, 2, 2), AtmosVoxelBoxParts.Permeability, permeability: 0.5f));
        direct.SetVoxelPermeability(Int3.Zero, 0, 2, 2, 0.5f);
        direct.SetVoxelPermeability(Int3.Zero, 1, 2, 2, 0.5f);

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
            new SetVoxelPermeabilityOperation(Int3.Zero, 5, 0.3f),
            Box(
                new Int3(-1, 0, 0),
                new Int3(1, 1, 0),
                AtmosVoxelBoxParts.Permeability | AtmosVoxelBoxParts.BlockedFaces,
                VoxelFaces.NegZ,
                0.7f)
        };

        live.SetVoxelPermeability(Int3.Zero, 5, 0.3f);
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
    public void ReplayCodec_RoundTripsOpcode20AndThePermeabilityPart_AndRejectsAnInvalidSelectedValue()
    {
        var operations = new AtmosOperation[]
        {
            new SetVoxelPermeabilityOperation(new Int3(1, -2, 3), 7, 0.3f),
            Box(new Int3(-1, 0, 0), new Int3(1, 1, 0), AtmosVoxelBoxParts.Permeability, permeability: 0.7f)
        };

        var decoded = operations.Select(RoundTrip).ToArray();
        var invalid = Box(Int3.Zero, Int3.Zero, AtmosVoxelBoxParts.Permeability, permeability: 0f);

        Assert.Multiple(() =>
        {
            Assert.That(decoded[0], Is.EqualTo(operations[0]));
            var box = (EditVoxelBoxOperation)decoded[1];
            Assert.That(box.Parts, Is.EqualTo(AtmosVoxelBoxParts.Permeability));
            Assert.That(box.Permeability, Is.EqualTo(0.7f));
            Assert.Throws<InvalidDataException>(() => RoundTrip(invalid));
        });
    }

    private static AtmosOperation RoundTrip(AtmosOperation operation)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            AtmosReplayCodec.WriteOperation(writer, operation);

        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        return AtmosReplayCodec.ReadOperation(reader, (ushort)operation.Code, 1024);
    }

    [Test]
    public void Checkpoint_RoundTripsThePermeability_RebuildsTheCount_AndHashesIt()
    {
        var kernel = CreateSleepingKernel();
        ulong open = kernel.CaptureCheckpoint().ComputeStateHash();
        kernel.SetVoxelPermeability(Int3.Zero, 1, 2, 3, 0.125f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, 1, 2, 3, VoxelFaces.PosX);
        kernel.SleepChunk(Int3.Zero);
        var checkpoint = kernel.CaptureCheckpoint();
        var chunkCheckpoint = checkpoint.Chunks.Single(static chunk => chunk.Position == Int3.Zero);

        var sink = new StateBinarySink();
        NumosState.Write(ref sink, chunkCheckpoint);
        var reader = new StateReader(sink.WrittenSpan.ToArray());
        var decoded = NumosState.Read<AtmosChunkCheckpoint>(ref reader);

        var restored = CreateSleepingKernel();
        restored.RestoreCheckpoint(checkpoint, 0);
        var chunk = Chunk(restored, Int3.Zero);

        Assert.Multiple(() =>
        {
            Assert.That(checkpoint.ComputeStateHash(), Is.Not.EqualTo(open));
            Assert.That(decoded.Permeability, Is.EqualTo(chunkCheckpoint.Permeability));
            Assert.That(chunk.Permeability[chunk.GetIndex(1, 2, 3)], Is.EqualTo(0.125f));
            Assert.That(chunk.RestrictedVoxelCount, Is.EqualTo(1));
            Assert.That(restored.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        });
    }

    // A raw array write skips the setters. This is how a corrupt or hand-built checkpoint gets a permeability on a wall
    // or an invalid value on an air voxel.
    [TestCase("solid", 0.5f)]
    [TestCase("air", 0f)]
    [TestCase("air", float.NaN)]
    [TestCase("air", 2f)]
    public void Restore_RejectsInvalidPermeability(string voxel, float permeability)
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = chunk.GetIndex(1, 1, 1);
        if (voxel == "solid")
            kernel.SetVoxelClassification(Int3.Zero, index, VoxelClassification.RoomSolid);

        chunk.Permeability[index] = permeability;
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

    [Test]
    public void Snapshots_CarryThePermeability()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = chunk.GetIndex(2, 2, 2);
        kernel.SetVoxelPermeability(Int3.Zero, index, 0.5f);

        var full = kernel.GetChunkSnapshot(Int3.Zero);
        var without = chunk.GetNetworkSnapshot(AtmosChunkSnapshotFields.Pressure);
        var voxel = kernel.GetVoxelSnapshot(Int3.Zero, index);

        Assert.Multiple(() =>
        {
            Assert.That(full.HasFields(AtmosChunkSnapshotFields.Permeability), Is.True);
            Assert.That(full.Permeability[index], Is.EqualTo(0.5f));
            Assert.That(without.Permeability, Is.Empty);
            Assert.That(without.HasFields(AtmosChunkSnapshotFields.Permeability), Is.False);
            Assert.That(voxel.Permeability, Is.EqualTo(0.5f));
        });
    }

    [Test]
    public void GetFaceFactor_CrossesChunkEdges_AndIsZeroAtAnUnregisteredChunk()
    {
        var kernel = CreateSleepingKernel();
        var chunk = Chunk(kernel, Int3.Zero);
        var neighbor = Chunk(kernel, Int3.PosX);
        ushort edge = chunk.GetIndex(Size - 1, 1, 1);
        kernel.SetVoxelPermeability(Int3.Zero, edge, 0.5f);
        kernel.SetVoxelPermeability(Int3.PosX, neighbor.GetIndex(0, 1, 1), 0.25f);
        kernel.SetVoxelBlockedFaces(Int3.PosX, neighbor.GetIndex(0, 2, 1), VoxelFaces.NegX);
        float expected = VoxelPermeability.FaceFactor(0.5f, 0.25f);

        Assert.Multiple(() =>
        {
            Assert.That(kernel.GetFaceFactor(Int3.Zero, edge, VoxelFaces.PosX), Is.EqualTo(expected));
            Assert.That(kernel.GetFaceFactor(Int3.PosX, neighbor.GetIndex(0, 1, 1), VoxelFaces.NegX), Is.EqualTo(expected));
            Assert.That(kernel.GetFaceFactor(Int3.Zero, chunk.GetIndex(Size - 1, 2, 1), VoxelFaces.PosX), Is.Zero);
            Assert.That(
                kernel.GetFaceFactor(Int3.Zero, chunk.GetIndex(Size - 2, 1, 1), VoxelFaces.PosX),
                Is.EqualTo(VoxelPermeability.FaceFactor(1f, 0.5f)));

            // The chunk at +X +X is not registered.
            Assert.That(kernel.GetFaceFactor(Int3.PosX, neighbor.GetIndex(Size - 1, 1, 1), VoxelFaces.PosX), Is.Zero);
            Assert.Throws<ArgumentException>(() => kernel.GetFaceFactor(Int3.Zero, edge, VoxelFaces.None));
            Assert.Throws<ArgumentException>(() => kernel.GetFaceFactor(Int3.Zero, edge, VoxelFaces.PosX | VoxelFaces.NegX));
        });
    }
}