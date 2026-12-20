using Numos.API.Dangerous;
using Numos.Collections;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.API.Tests;

[ChunkComponent("tests/sleep-stamp/coverage")]
internal partial struct TestCoverage
{
    [NumosSerialize, PerChunk]
    public int Seen;
}

[TestFixture]
public sealed class SleepStampCoverageTests
{
    private static readonly ChunkField<int> Seen = TestCoverage.Fields.Seen;

    [Test]
    public void ConcurrentReaders_KeepEveryArrayVisibleAcrossIndexCreationAndReuse()
    {
        const int count = 512;
        using var world = CreateWorld(out var grid, count);
        world.Solvers.Register("tests/sleep-stamp/concurrent", context =>
        {
            var chunks = context.Chunks(grid);
            foreach (var chunk in chunks)
                chunk.AcknowledgeSleepStamp(Seen);

            var arrays = new FlatArray<int>[count];
            var indices = new int[count];
            for (int pass = 0; pass < 2; pass++)
            {
                // A reader can get its first writable view while the callback thread builds or reads the index.
                // Only after both readers finish do we change any values.
                using var start = new Barrier(2);
                int first = pass * (count / 2);
                var worker = Task.Run(() =>
                {
                    start.SignalAndWait();
                    for (int i = first; i < first + count / 2; i++)
                    {
                        if (i % 2 == 0)
                            arrays[i] = chunks[i].Get(Seen);
                        else if (!chunks[i].TryGet(Seen, out arrays[i]))
                            throw new InvalidOperationException("The stamp field is missing.");
                    }
                });

                start.SignalAndWait();
                int found = 0;
                for (int i = 0; i < 32; i++)
                    found += chunks.FindSleepStampChanged(Seen, indices, includeAwake: false);

                worker.GetAwaiter().GetResult();
                Assert.That(found, Is.Zero);
                int exposed = first + count / 2;
                for (int i = 0; i < exposed; i++)
                {
                    arrays[i][0] = -1;
                    chunks[i].MarkChanged();
                }

                Check(chunks, Seen, Enumerable.Range(0, exposed).ToArray());
                for (int i = 0; i < exposed; i++)
                    chunks[i].AcknowledgeSleepStamp(Seen);
            }

            Check(chunks, Seen);
        });

        world.Tick();
    }

    [TestCase(4)]
    [TestCase(32)]
    [TestCase(64)]
    public void RetainedArrays_StayVisibleAfterAcknowledgmentAndReordering(int chunkCount)
    {
        using var world = CreateWorld(out var grid, chunkCount);
        var arrays = new FlatArray<int>[3];
        arrays[0] = grid.Dangerous().GetChunkField(new AtmosChunkHandle(default), Seen);
        world.Solvers.Register("tests/sleep-stamp/raw", context =>
        {
            var chunks = context.Chunks(grid);
            Check(chunks, Seen);
            if (context.TickCount == 1)
            {
                arrays[1] = chunks[1].Get(Seen);
                chunks[2].AcknowledgeSleepStamp(Seen);
                Assert.That(chunks[2].TryGet(Seen, out arrays[2]), Is.True);
            }

            int offset = chunks.Count - chunkCount;
            Span<int> generated = chunks[offset + 3].GetTestCoverage().Seen;
            for (int i = 0; i < 4; i++)
            {
                int index = i + offset;
                Span<int> field = i < arrays.Length ? arrays[i].AsSpan() : generated;
                field[0] = 7;
                chunks[index].MarkChanged();
                Check(chunks, Seen, index);
                Check(chunks, Seen, index);
                var before = chunks[index].Version;
                chunks[index].AcknowledgeSleepStamp(Seen);
                Assert.That(chunks[index].Version, Is.Not.EqualTo(before));
                Assert.That(field[0], Is.Zero);
                Check(chunks, Seen);
            }
        });

        world.Tick();
        var first = grid.CreateAndRegisterChunk(new Int3(-2, 0, 0));
        world.Tick();
        grid.UnregisterChunk(first);
        world.Tick();
    }

    [TestCase(32)]
    [TestCase(33)]
    public void RecordedWrites_ChangeTheNextQueryAndReplayFromTheSavedStamp(int chunkCount)
    {
        using var world = CreateWorld(out var grid, chunkCount);
        var first = new AtmosChunkHandle(default);
        grid.SetChunkData(first, Seen, 0, 3);
        world.Solvers.Register("tests/sleep-stamp/recorded", context =>
        {
            var chunks = context.Chunks(grid);
            if (context.TickCount is 1 or 3)
            {
                Check(chunks, Seen, 0);
                chunks[0].AcknowledgeSleepStamp(Seen);
            }

            Check(chunks, Seen);
            Assert.That(chunks[1].Has(Seen), Is.False);
        });
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        world.Tick();
        world.Tick();
        grid.WriteChunkData(first, Seen, [-1]);
        world.Tick();
        var recording = world.StopRecording();
        var hash = world.ComputeStateHash();
        world.ReplayTo(start, recording);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(hash));
    }

    [TestCase(1)]
    [TestCase(64)]
    public void ClearPoliciesAndLongerFields_CompareTheLiveFirstElement(int chunkCount)
    {
        var cleared = ChunkField<int>.Register("tests/sleep-stamp/clear", length: 1, clearOnSleep: true);
        var pair = ChunkField<int>.Register("tests/sleep-stamp/pair", length: 2);
        using var world = CreateWorld(out var grid, chunkCount);
        var first = new AtmosChunkHandle(default);
        grid.WakeChunk(first);
        grid.SleepChunk(first);
        world.Solvers.Register("tests/sleep-stamp/clear", context =>
        {
            var chunks = context.Chunks(grid);
            Check(chunks, cleared, 0);
            chunks[0].AcknowledgeSleepStamp(cleared);
            Check(chunks, cleared);
            chunks[0].Get(pair)[1] = chunks[0].SleepStamp;
            Check(chunks, pair, 0);
            chunks[0].Get(pair)[0] = chunks[0].SleepStamp;
            Check(chunks, pair);
            Assert.That(() => chunks[0].AcknowledgeSleepStamp(pair), Throws.ArgumentException);
            Assert.That(() => chunks[0].AcknowledgeSleepStamp(null!), Throws.ArgumentNullException);
            Task.Run(() =>
            {
                Check(chunks, Seen, 0);
                Assert.That(() => chunks[0].AcknowledgeSleepStamp(Seen), Throws.InvalidOperationException);
            }).GetAwaiter().GetResult();
        });
        world.Tick();
        grid.SleepChunk(first);
        grid.Dangerous().GetChunkField(first, pair)[0] = 0;
        world.Tick();
    }

    private static AtmosWorld CreateWorld(out AtmosSimulation grid, int count)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, false);

        grid = world.CreateSimulation(1, 1, 1);
        for (int i = 0; i < count; i++)
            grid.CreateAndRegisterChunk(new Int3(i * 2, 0, 0));

        return world;
    }

    private static void Check(AtmosSolverChunks chunks, ChunkField<int> field, params int[] expected)
    {
        int[] indices = new int[chunks.Count];
        int count = chunks.FindSleepStampChanged(field, indices, includeAwake: false);
        Assert.That(indices[..count], Is.EqualTo(expected));
    }
}
