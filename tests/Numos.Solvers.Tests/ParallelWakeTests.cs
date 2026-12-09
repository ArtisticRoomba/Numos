using Numos.API;
using Numos.Testing;
using Numos.Maths;

namespace Numos.Solvers.Tests;

[TestFixture]
[NonParallelizable]
public sealed class ParallelWakeTests
{
    private const int ChunkCount = 64;

    /// <summary>
    ///     Writers that complete in phase items queue the wakes of their sleeping chunks, and
    ///     <see cref="AtmosWorldSolverContext.RunQueuedWakes" /> runs them. <c>gas-reactions</c> relies on this,
    ///     because its ignition transfer skips sleeping chunks.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void RunQueuedWakes_WakesTheChunksThatAPhaseChanged(int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = CreateSleepingWorld(out AtmosSimulation simulation, out _);
        int awakeAfterThePhase = -1;
        int awakeAfterTheRun = -1;
        world.Solvers.Register("numos-tests/parallel-wake", context =>
        {
            AtmosSolverChunks chunks = context.Chunks(simulation);
            AtmosParallel.Run(chunks.Count, new WriteEach(chunks));
            awakeAfterThePhase = context.AwakeChunkCount;
            context.RunQueuedWakes();
            awakeAfterTheRun = context.AwakeChunkCount;
        });

        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(awakeAfterThePhase, Is.Zero);
            Assert.That(awakeAfterTheRun, Is.EqualTo(ChunkCount));
        });
    }

    /// <summary>
    ///     An item that completes a writer on a sleeping chunk must see the chunk still asleep, for each worker count.
    ///     The code after the phase must see it asleep too, as after a serial loop. The bugs: a callback thread item
    ///     woke the chunk at once, so one worker saw 64 awake chunks and four workers saw about 16. Then the end of
    ///     the phase ran the queue, so a phase and a serial loop left different chunks awake.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void CompleteInAnItem_WakesTheChunkWhenTheStageReturns(int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = CreateSleepingWorld(out AtmosSimulation simulation, out AtmosChunkHandle[] handles);
        bool[] awakeInItem = new bool[ChunkCount];
        int awakeAfterThePhase = -1;
        world.Solvers.Register(
            "numos-tests/parallel-wake-in-item",
            context =>
            {
                AtmosParallel.Run(ChunkCount, new WriteThenRead(context.Chunks(simulation), awakeInItem));
                awakeAfterThePhase = context.AwakeChunkCount;
            });

        world.Tick(1);

        Assert.That(awakeInItem.Count(awake => awake), Is.Zero);
        Assert.That(awakeAfterThePhase, Is.Zero);
        Assert.That(handles.Count(handle => ChunkReadback.Read(simulation, handle).IsAwake), Is.EqualTo(ChunkCount));
    }

    /// <summary>
    ///     Numos cannot see a <see cref="Parallel.For(int, int, Action{int})" /> loop, so its commits must queue on the
    ///     callback thread too. The bug: an item that ran on the callback thread woke its chunk at once, so the awake
    ///     count in the items changed with the worker count.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void CompleteInAParallelForItem_WakesTheChunkWhenTheStageReturns(int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = CreateSleepingWorld(out AtmosSimulation simulation, out AtmosChunkHandle[] handles);
        bool[] awakeInItem = new bool[ChunkCount];
        world.Solvers.Register(
            "numos-tests/parallel-for-wake",
            context =>
            {
                var action = new WriteThenRead(context.Chunks(simulation), awakeInItem);
                var options = new ParallelOptions { MaxDegreeOfParallelism = AtmosParallel.WorkerCount };
                Parallel.For(0, ChunkCount, options, action.Invoke);
            });

        world.Tick(1);

        Assert.That(awakeInItem.Count(awake => awake), Is.Zero);
        Assert.That(handles.Count(handle => ChunkReadback.Read(simulation, handle).IsAwake), Is.EqualTo(ChunkCount));
    }

    /// <summary>
    ///     <see cref="AtmosSolverChunk.Wake" /> throws in every item, also in one that runs on the callback thread.
    ///     With one worker, every item runs there.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void WakeInAnItem_Throws(int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = CreateSleepingWorld(out AtmosSimulation simulation, out AtmosChunkHandle[] handles);
        int thrown = 0;
        world.Solvers.Register(
            "numos-tests/parallel-wake-now",
            context => AtmosParallel.Run(
                ChunkCount,
                new WakeEach(context.Chunks(simulation), () => Interlocked.Increment(ref thrown))));

        world.Tick(1);

        Assert.That(thrown, Is.EqualTo(ChunkCount));
        Assert.That(handles.Count(handle => ChunkReadback.Read(simulation, handle).IsAwake), Is.Zero);
    }

    /// <summary>
    ///     A host can tick a world from an <see cref="AtmosParallel.Run{TAction}" /> item. The checks of
    ///     <see cref="AtmosSolverChunk.Wake" />, the transfer batch and
    ///     <see cref="AtmosWorldSolverContext.RunQueuedWakes" /> count only the phases that the tick opened, so each
    ///     world gets the hash of a plain tick. The bug: the checks compared the phase depth with zero, so they threw
    ///     in an item on the callback thread. With one worker, every item runs there.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void TickInAPhaseItem_GivesTheHashOfAPlainTick(int workerCount)
    {
        const int Ticks = 100;
        using var workers = new AtmosWorkerCountScope(workerCount);
        using AtmosWorld plainFirst = CreateFlowWorld();
        using AtmosWorld plainSecond = CreateFlowWorld();
        using AtmosWorld inItemFirst = CreateFlowWorld();
        using AtmosWorld inItemSecond = CreateFlowWorld();

        plainFirst.Tick(Ticks);
        plainSecond.Tick(Ticks);
        AtmosParallel.Run(2, new TickEach([inItemFirst, inItemSecond], Ticks));

        Assert.Multiple(() =>
        {
            Assert.That(inItemFirst.ComputeStateHash(), Is.EqualTo(plainFirst.ComputeStateHash()));
            Assert.That(inItemSecond.ComputeStateHash(), Is.EqualTo(plainSecond.ComputeStateHash()));
        });
    }

    /// <summary>
    ///     Creates a world with the default layout and two face-adjacent chunks with a pressure step, so
    ///     <c>euler-flow</c> wakes and steps them. A last stage opens a transfer batch, runs the queued wakes, and
    ///     wakes a chunk now.
    /// </summary>
    private static AtmosWorld CreateFlowWorld()
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        AtmosSimulation simulation = world.CreateSimulation(4, 4, 4);
        AtmosChunkHandle first = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        AtmosChunkHandle second = SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
        for (ushort voxel = 0; voxel < 64; voxel++)
        {
            simulation.AddGasToVoxel(first, voxel, 0, 4f, 300f);
            simulation.AddGasToVoxel(second, voxel, 0, 1f, 300f);
        }

        world.Solvers.Register("numos-tests/serial-calls", context =>
        {
            context.BeginTransfers().Apply();
            context.RunQueuedWakes();
            context.Chunks(simulation)[0].Wake();
        });

        return world;
    }

    private static AtmosWorld CreateSleepingWorld(out AtmosSimulation simulation, out AtmosChunkHandle[] handles)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        simulation = world.CreateSimulation(2, 2, 2);
        handles = new AtmosChunkHandle[ChunkCount];
        for (int index = 0; index < ChunkCount; index++)
        {
            handles[index] = SimSetup.CreateOpenChunk(simulation, new Int3(index, 0, 0));
            simulation.AddGasToVoxel(handles[index], 0, 0, 2f, 300f);
        }

        // A host write wakes the sleeping neighbours of the chunk, so the chunks sleep after the last write.
        foreach (AtmosChunkHandle handle in handles)
            simulation.SleepChunk(handle);

        return world;
    }

    private readonly struct WriteEach(AtmosSolverChunks chunks) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            AtmosChunkWriter writer = chunks[index].BeginWrite([]);
            writer.ApplyVoxel(0, [0.5f], 0d);
            writer.Complete();
        }
    }

    private readonly struct WriteThenRead(AtmosSolverChunks chunks, bool[] awakeInItem) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            AtmosSolverChunk chunk = chunks[index];
            AtmosChunkWriter writer = chunk.BeginWrite([]);
            writer.ApplyVoxel(0, [0.5f], 0d);
            writer.Complete();

            // The spin keeps the item running while the workers complete other items, so a wake that ran at once
            // from another thread would show here.
            Thread.SpinWait(200_000);
            awakeInItem[index] = chunk.IsAwake;
        }
    }

    private readonly struct WakeEach(AtmosSolverChunks chunks, Action onThrow) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            try
            {
                chunks[index].Wake();
            }
            catch (InvalidOperationException)
            {
                onThrow();
            }
        }
    }

    private readonly struct TickEach(AtmosWorld[] worlds, int ticks) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            worlds[index].Tick(ticks);
        }
    }
}
