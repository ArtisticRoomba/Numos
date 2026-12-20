using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class ChunkActivityIndexTests
{
    [Test]
    public void DenseQueries_RetireOnlyTheirOwnIndexAndReuseTheStorageAfterward()
    {
        var fast = ChunkFieldRegistry.Register<int>("tests/activity-index/fast", true, 1);
        var slow = ChunkFieldRegistry.Register<int>("tests/activity-index/slow", true, 1);
        using var kernel = new AtmosKernel(1, 1, 1);
        for (int i = 0; i < 64; i++)
            kernel.CreateAndRegisterChunk(new Int3(i * 2, 0, 0), 1, 1, 1);

        var chunks = kernel.CheckpointChunks;
        var activity = chunks[0].Activity!;
        int[] held = chunks[7].GetOrCreateField(fast);
        var indices = new int[chunks.Length];
        int Find(ChunkFieldDescriptor<int> field) =>
            activity.FindSleepStampChanged(field.Slot, indices, includeAwake: false, canIndex: true);

        foreach (var chunk in chunks)
            chunk.StampWrittenAsleep();

        Assert.That(Find(fast), Is.EqualTo(chunks.Length));
        Assert.That(Find(slow), Is.EqualTo(chunks.Length));
        Assert.That(activity.IndexedFieldCount, Is.Zero);
        for (int cycle = 0; cycle < 3; cycle++)
        {
            foreach (var chunk in chunks)
            {
                chunk.AcknowledgeSleepStamp(fast);
                chunk.AcknowledgeSleepStamp(slow);
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            int fastCount = Find(fast);
            int slowCount = Find(slow);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (cycle > 0)
                Assert.That(allocated, Is.Zero);

            Assert.That(fastCount, Is.Zero);
            Assert.That(slowCount, Is.Zero);
            Assert.That(activity.IndexedFieldCount, Is.EqualTo(2));
            held[0] = -1;
            Assert.That(Find(fast), Is.EqualTo(1));
            Assert.That(indices[0], Is.EqualTo(7));
            Assert.That(Find(slow), Is.Zero);

            foreach (var chunk in chunks)
                chunk.StampWrittenAsleep();

            Assert.That(Find(fast), Is.EqualTo(chunks.Length));
            Assert.That(activity.IndexedFieldCount, Is.EqualTo(1));
            foreach (var chunk in chunks)
                chunk.AcknowledgeSleepStamp(fast);

            Assert.That(Find(slow), Is.EqualTo(chunks.Length));
            Assert.That(activity.IndexedFieldCount, Is.Zero);
        }
    }

    [Test]
    public void RemovingThePenultimateEntry_PreservesAnEarlierChangeOfOrder()
    {
        var set = new OrderedIndexSet(5);
        for (int index = 0; index < 5; index++)
            set.Add(index);

        set.Remove(0);
        set.Remove(2);
        Assert.That(set.Ordered().ToArray(), Is.EqualTo(new[] { 1, 3, 4 }));

        set.Remove(4);
        set.Add(0);
        Assert.That(set.Ordered().ToArray(), Is.EqualTo(new[] { 0, 1, 3 }));
    }

    [Test]
    public void ChangingTheCollection_DetachesTheOldIndexUntilTheNextOrderedRead()
    {
        var kernel = new AtmosKernel(1, 1, 1);
        kernel.CreateAndRegisterChunk(default, 1, 1, 1);
        var chunk = kernel.GetChunkForDangerousAccess(default);
        Assert.That(chunk.Activity, Is.Null);
        var checkpoint = kernel.CaptureCheckpoint();
        Assert.That(chunk.Activity, Is.Not.Null);

        kernel.CreateAndRegisterChunk(Int3.PosX, 1, 1, 1);
        Assert.That(chunk.Activity, Is.Null);
        var neighbor = kernel.CheckpointChunks[1];
        Assert.That(chunk.Activity!.Awake.Ordered().ToArray(), Is.EqualTo(new[] { 0 }));
        kernel.UnregisterChunk(Int3.PosX);
        Assert.That(neighbor.Activity, Is.Null);
        Assert.That(chunk.Activity, Is.Null);

        kernel.CaptureCheckpoint();
        kernel.RestoreCheckpoint(checkpoint, 0);
        Assert.That(chunk.Activity, Is.Null);
        var restored = kernel.GetChunkForDangerousAccess(default);
        Assert.That(restored.Activity, Is.Null);
        kernel.CaptureCheckpoint();
        Assert.That(restored.Activity!.Awake.Count, Is.Zero);
        kernel.Dispose();
        Assert.That(restored.Activity, Is.Null);
    }
}
