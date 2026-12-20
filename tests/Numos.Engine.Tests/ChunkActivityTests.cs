using Numos.API;
using Numos.Maths;
using Numos.Testing;

namespace Numos.Engine.Tests;

[TestFixture]
[NonParallelizable]
public sealed class ChunkActivityTests
{
    private static readonly AtmosSolverLayout Layout = new("tests/activity", [RunCounterSolver.Name]);

    [TestCase(8)]
    [TestCase(32)]
    [TestCase(33)]
    [TestCase(64)]
    public void ParallelHeat_ReachesEachFieldEvenWhenOneStageSkipsTheWriteTick(int chunkCount)
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), Layout);
        var grid = world.CreateSimulation(1, 1, 1);
        for (int i = 0; i < chunkCount; i++)
        {
            var handle = grid.CreateAndRegisterChunk(new Int3(i * 2, 0, 0));
            grid.AddGasToVoxel(handle, 0, 0, 1f, 293f);
            grid.SleepChunk(handle);
        }

        var fast = ChunkField<int>.Register("tests/activity/fast", rollback: true, length: 1);
        var slow = ChunkField<int>.Register("tests/activity/slow", rollback: true, length: 1);
        world.Solvers.Register("tests/activity/heat", context =>
        {
            var chunks = context.Chunks(grid);
            if (context.TickCount == 4)
            {
                // Chunk zero stayed awake. Only chunks one and two need another sleep stamp check.
                AtmosParallel.Run(3, new HeatChunk(chunks));
                return;
            }

            if (context.TickCount != 2)
                return;

            AtmosParallel.Run(chunks.Count, new HeatChunk(chunks));
            chunks[3].Wake();
            chunks[^1].Wake();
            chunks[0].QueueWake();
            chunks[3].RequestSleep();
            chunks[^1].RequestSleep();
            Assert.That(() => chunks[3].AcknowledgeSleepStamp(fast), Throws.InvalidOperationException);
            int[] all = new int[chunks.Count];
            Assert.That(chunks.FindSleepStampChanged(fast, all, includeAwake: true), Is.EqualTo(chunks.Count));
            Assert.That(all, Is.EqualTo(Enumerable.Range(0, chunks.Count)));
        });
        world.Solvers.Register("tests/activity/fast", context =>
        {
            var chunks = context.Chunks(grid);
            int[] expected = context.TickCount switch
            {
                1 => Enumerable.Range(0, chunks.Count).ToArray(),
                2 => Enumerable.Range(1, chunks.Count - 1).ToArray(),
                4 => [1, 2],
                _ => []
            };
            Cover(chunks, fast, expected);
        });
        world.Solvers.Register("tests/activity/slow", context =>
        {
            var chunks = context.Chunks(grid);
            int[] expected = context.TickCount switch
            {
                1 => Enumerable.Range(0, chunks.Count).ToArray(),
                3 => Enumerable.Range(1, chunks.Count - 1).ToArray(),
                4 => [1, 2],
                _ => []
            };
            Cover(chunks, slow, expected);
        });
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        using (new AtmosWorkerCountScope(1))
        {
            world.Tick();
            world.Solvers.SetEnabled("tests/activity/slow", false);
            world.Tick();
            world.Solvers.SetEnabled("tests/activity/slow", true);
            world.Tick();
            world.Tick();
            world.Tick();
        }

        var recording = world.StopRecording();
        var hash = world.ComputeStateHash();
        using (new AtmosWorkerCountScope(4))
            world.ReplayTo(start, recording.Operations, recording.Head);

        Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
    }

    private static void Cover(AtmosSolverChunks chunks, ChunkField<int> field, int[] expected)
    {
        int[] indices = new int[chunks.Count];
        int count = chunks.FindSleepStampChanged(field, indices, includeAwake: false);
        Assert.That(indices[..count], Is.EqualTo(expected));
        foreach (int index in expected)
            chunks[index].AcknowledgeSleepStamp(field);

        Assert.That(chunks.FindSleepStampChanged(field, indices, includeAwake: false), Is.Zero);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++)
            chunks.FindSleepStampChanged(field, indices, includeAwake: false);

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(allocated, Is.Zero);
    }

    private readonly struct HeatChunk(AtmosSolverChunks chunks) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var writer = chunks[index].BeginWrite([]);
            writer.ApplyHeat(0, 1, [10d]);
            writer.Complete();
        }
    }

    [Test]
    public void AwakeIndices_ChangeOnlyWhenRequestsTakeEffect()
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), Layout);
        var grid = world.CreateSimulation(1, 1, 1);
        var other = world.CreateSimulation(1, 1, 1);
        var empty = world.CreateSimulation(1, 1, 1);
        other.WakeChunk(other.CreateAndRegisterChunk(default));
        for (int i = 3; i >= 0; i--)
            grid.CreateAndRegisterChunk(new Int3(0, 2 * i, 0));

        grid.WakeChunk(new AtmosChunkHandle(new Int3(0, 4, 0)));
        world.Solvers.Register("tests/activity/change", context =>
        {
            var chunks = context.Chunks(grid);
            Check(context.Chunks(empty));
            Check(context.Chunks(other), 0);
            Check(chunks, 2);
            Assert.That(context.AwakeChunkCount, Is.EqualTo(2));
            Assert.That(() => chunks.CopyAwakeIndices([]), Throws.ArgumentException);

            chunks[2].RequestSleep();
            chunks[3].QueueWake();
            chunks[0].QueueWake();
            Check(chunks, 2);
            chunks[0].Wake();
            Check(chunks, 0, 2);
            Assert.That(context.AwakeChunkCount, Is.EqualTo(3));

            chunks[2].QueueWake();
            context.RunQueuedWakes();
            Check(chunks, 0, 2, 3);
            chunks[0].RequestSleep();
            chunks[3].RequestSleep();
            chunks[3].Wake();
            chunks[1].QueueWake();
            Check(chunks, 0, 2, 3);
        });
        world.Solvers.Register("tests/activity/observe", context =>
        {
            Check(context.Chunks(grid), 1, 2, 3);
            Assert.That(context.AwakeChunkCount, Is.EqualTo(4));
        });

        world.Tick();
    }

    [Test]
    public void GridIndex_FollowsPositionAcrossRemovalIdReuseAndRestore()
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), Layout);
        var grid = world.CreateSimulation(1, 1, 1);
        var last = grid.CreateAndRegisterChunk(new Int3(0, 0, 2));
        var middle = grid.CreateAndRegisterChunk(default);
        grid.WakeChunk(last);
        int[] expected = [1];
        int firstDenseId = -1;
        AtmosSolverChunks expired = default;
        AtmosSolverChunk view = default;
        world.Solvers.Register("tests/activity/order", context =>
        {
            var chunks = context.Chunks(grid);
            Check(chunks, expected);
            Assert.That(chunks.TryGet(last, out view), Is.True);
            Assert.That(view.GridIndex, Is.EqualTo(chunks.Count - 1));
            firstDenseId = chunks[0].DenseId;
            expired = chunks;
        });

        world.Tick();
        int removedId = firstDenseId;
        Assert.That(() => view.GridIndex, Throws.InvalidOperationException);
        Assert.That(() => expired.AwakeCount, Throws.InvalidOperationException);
        Assert.That(() => expired.CopyAwakeIndices([]), Throws.InvalidOperationException);
        var checkpoint = world.CaptureCheckpoint();
        var hash = world.ComputeStateHash();

        grid.UnregisterChunk(middle);
        var first = grid.CreateAndRegisterChunk(new Int3(-2, 0, 0));
        grid.WakeChunk(first);
        grid.SleepChunk(last);
        grid.SleepChunk(last);
        expected = [0];
        world.Tick();
        Assert.That(firstDenseId, Is.EqualTo(removedId));

        grid.UnregisterChunk(first);
        grid.WakeChunk(last);
        grid.WakeChunk(last);
        world.Tick();
        world.RestoreCheckpoint(checkpoint);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
        expected = [1];
        world.Tick();
    }

    [Test]
    public void ParallelRequests_ReplayInGridOrderWithDifferentWorkerCounts()
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), Layout);
        var grid = world.CreateSimulation(1, 1, 1);
        for (int i = 127; i >= 0; i--)
            grid.CreateAndRegisterChunk(new Int3(i * 2, 0, 0));

        world.Solvers.Register("tests/activity/parallel", context =>
        {
            var chunks = context.Chunks(grid);
            AtmosParallel.Run(chunks.Count, new ChangeActivity(chunks));
            context.RunQueuedWakes();
            int[] expected = chunks.Where(chunk => chunk.IsAwake).Select(chunk => chunk.GridIndex).ToArray();
            AtmosParallel.Run(16, new ReadActivity(chunks, expected));
            Check(chunks, expected);
        });
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        using (new AtmosWorkerCountScope(1))
        {
            for (int tick = 0; tick < 6; tick++)
                world.Tick();
        }

        var recording = world.StopRecording();
        var hash = world.ComputeStateHash();
        using (new AtmosWorkerCountScope(4))
            world.ReplayTo(start, recording.Operations, recording.Head);

        Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
    }

    private static void Check(AtmosSolverChunks chunks, params int[] expected)
    {
        Assert.That(chunks.AwakeCount, Is.EqualTo(expected.Length));
        int[] indices = new int[chunks.AwakeCount];
        Assert.That(chunks.CopyAwakeIndices(indices), Is.EqualTo(expected.Length));
        Assert.That(indices, Is.EqualTo(expected));
        for (int index = 0; index < chunks.Count; index++)
        {
            Assert.That(chunks[index].GridIndex, Is.EqualTo(index));
            Assert.That(chunks[index].IsAwake, Is.EqualTo(expected.Contains(index)));
        }
    }

    private readonly struct ChangeActivity(AtmosSolverChunks chunks) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var chunk = chunks[index];
            if (index % 3 == 0 && chunk.IsAwake)
                chunk.RequestSleep();
            else
                chunk.QueueWake();
        }
    }

    private readonly struct ReadActivity(AtmosSolverChunks chunks, int[] expected) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            Span<int> indices = stackalloc int[chunks.Count];
            int count = chunks.CopyAwakeIndices(indices);
            if (!indices[..count].SequenceEqual(expected))
                throw new InvalidOperationException("The awake indices differ from the grid scan.");
        }
    }
}
