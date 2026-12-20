using Numos.API;
using Numos.Maths;

namespace Numos.CoreSim.IntegrationTests;

[TestFixture]
public sealed class QueuedWakeOrderTests
{
    private static AtmosWorld CreateWorld(int gridCount, int chunksPerGrid, Action<int> onWake)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, false);

        for (int grid = 0; grid < gridCount; grid++)
        {
            var simulation = world.CreateSimulation(1, 1, 1);
            for (int index = chunksPerGrid - 1; index >= 0; index--)
            {
                var chunk = new WakeProbe(grid * chunksPerGrid + index, onWake);
                chunk.InitializeConstructed(new Int3(0, 0, 2 * index - chunksPerGrid));
                simulation.Kernel.RegisterChunk(chunk);
            }
        }

        return world;
    }

    [Test]
    public void ReverseQueues_WakeInSimulationAndGridOrderOnEachFlush()
    {
        const int chunksPerGrid = 514;
        const int gridCount = 2;
        var calls = new List<int>();
        using var world = CreateWorld(gridCount, chunksPerGrid, calls.Add);
        world.Solvers.Register("tests/wake-order", context =>
        {
            for (int parity = 0; parity < 2; parity++)
            {
                for (int grid = gridCount - 1; grid >= 0; grid--)
                {
                    var chunks = context.Chunks(context.Simulations[grid]);
                    for (int index = chunksPerGrid - 2 + parity; index >= 0; index -= 2)
                        chunks[index].QueueWake();
                }

                Assert.That(calls, Is.Empty);
                context.RunQueuedWakes();
                Assert.That(calls, Is.EqualTo(Enumerable.Range(0, gridCount * chunksPerGrid)
                    .Where(index => index % 2 == parity)));
                calls.Clear();
            }
        });

        world.Tick();
        Assert.That(calls, Is.Empty);
    }

    [Test]
    public void ConcurrentDuplicates_WakeEveryChunkOnceInOrder()
    {
        const int count = 129;
        var calls = new List<int>();
        using var world = CreateWorld(1, count, calls.Add);
        world.Solvers.Register("tests/concurrent-wakes", context =>
        {
            var chunks = context.Chunks(context.Simulations[0]);
            Parallel.For(0, count * 16, i => chunks[i % count].QueueWake());
            Assert.That(chunks.AwakeCount, Is.Zero);
            context.RunQueuedWakes();
            Assert.That(chunks.AwakeCount, Is.EqualTo(count));
        });

        var initial = world.CaptureCheckpoint();
        world.Tick();
        Assert.That(calls, Is.EqualTo(Enumerable.Range(0, count)));
        var expected = world.ComputeStateHash();
        world.RestoreCheckpoint(initial);
        world.Tick();
        Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
    }

    [Test]
    public void ThrowingWake_ReleasesAllWordsIncludingThoseStillWaiting()
    {
        var calls = new List<int>();
        using var world = CreateWorld(1, 130, index =>
        {
            if (index == 64)
                throw new InvalidOperationException("Wake failed.");

            calls.Add(index);
        });
        world.Solvers.Register("tests/wake-failure", context =>
        {
            var chunks = context.Chunks(context.Simulations[0]);
            chunks[128].QueueWake();
            chunks[64].QueueWake();
            chunks[0].QueueWake();
            Assert.That(() => context.RunQueuedWakes(),
                Throws.InvalidOperationException.With.Message.EqualTo("Wake failed."));
            Assert.That(calls, Is.EqualTo(new[] { 0 }));

            chunks[129].QueueWake();
            chunks[65].QueueWake();
            chunks[1].QueueWake();
        });

        world.Tick();
        Assert.That(calls, Is.EqualTo(new[] { 0, 1, 65, 129 }));
    }

    private sealed class WakeProbe(int ordinal, Action<int> onWake) : AtmosChunk(1, 1, 1)
    {
        public override void Wake()
        {
            onWake(ordinal);
            base.Wake();
        }
    }
}