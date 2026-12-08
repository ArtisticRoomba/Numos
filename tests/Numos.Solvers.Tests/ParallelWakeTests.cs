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
    ///     Writers that complete on workers queue the wakes of their sleeping chunks, and the phase runs them before it
    ///     returns. The code after the phase must see every changed chunk awake. <c>gas-reactions</c> relies on this,
    ///     because its ignition transfer skips sleeping chunks. If the wakes waited for the end of the stage, the
    ///     transfer would depend on the worker count.
    /// </summary>
    [Test]
    public void AtmosParallelRun_WakesTheChunksThatWorkersChanged()
    {
        using var workers = new AtmosWorkerCountScope(4);
        using var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, false);

        AtmosSimulation simulation = world.CreateSimulation(1, 1, 1);
        for (int index = 0; index < ChunkCount; index++)
        {
            AtmosChunkHandle chunk = simulation.CreateAndRegisterChunk(new Int3(2 * index, 0, 0));
            simulation.AddGasToVoxel(chunk, 0, 0, 1f, 293f);
            simulation.SleepChunk(chunk);
        }

        int awakeAfterThePhase = -1;
        int itemsOnWorkers = 0;
        world.Solvers.Register("numos-tests/parallel-wake", context =>
        {
            AtmosSolverChunks chunks = context.Chunks(simulation);
            int callbackThread = Environment.CurrentManagedThreadId;
            AtmosParallel.Run(chunks.Count, new WriteEach(chunks, callbackThread, () => Interlocked.Increment(ref itemsOnWorkers)));
            awakeAfterThePhase = context.AwakeChunkCount;
        });

        world.Tick(1);

        if (itemsOnWorkers == 0)
            Assert.Inconclusive("Every item ran on the callback thread, so no wake was queued.");

        Assert.That(awakeAfterThePhase, Is.EqualTo(ChunkCount));
    }

    private readonly struct WriteEach(AtmosSolverChunks chunks, int callbackThread, Action onWorker) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            // This delay is long enough for the helpers to start and take items.
            Thread.Sleep(1);
            if (Environment.CurrentManagedThreadId != callbackThread)
                onWorker();

            AtmosChunkWriter writer = chunks[index].BeginWrite([]);
            writer.ApplyVoxel(0, [0.5f], 0d);
            writer.Complete();
        }
    }
}
