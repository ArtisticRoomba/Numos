using Numos.API.Dangerous;
using Numos.CoreSim;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosSolverLifecycleTests
{
    /// <summary>
    ///     A stage advances the revision of the chunks it writes and no other. The pipeline does not bump every awake
    ///     chunk before a stage, so a renderer does not copy a chunk that nothing wrote.
    /// </summary>
    [Test]
    public void AStage_AdvancesOnlyTheRevisionOfTheChunkItWrites()
    {
        using var world = CreateWorld(out var simulation, out var edited, out var untouched);
        world.Solvers.Register("numos-tests/lifecycle/edit-first", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (context.Chunks(each).TryGet(edited, out var chunk))
                    SolverWrites.AddMoles(chunk, 0, 0, 1f);
            }
        });

        var editedBefore = simulation.GetChunkSnapshot(edited).Version;
        var untouchedBefore = simulation.GetChunkSnapshot(untouched).Version;
        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(edited).Version, Is.Not.EqualTo(editedBefore));
            Assert.That(simulation.GetChunkSnapshot(untouched).Version, Is.EqualTo(untouchedBefore));
        });
    }

    /// <summary>
    ///     A requested sleep waits for the stage to return, so the rest of the stage sees the chunk awake.
    /// </summary>
    [Test]
    public void RequestSleep_TakesEffectAfterTheStage()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        bool awakeAfterRequest = false;
        int sleepStampBefore = -1;
        world.Solvers.Register("numos-tests/lifecycle/sleep-first", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (!context.Chunks(each).TryGet(first, out var chunk) || !chunk.IsAwake)
                    continue;

                sleepStampBefore = chunk.SleepStamp;
                chunk.RequestSleep();
                awakeAfterRequest = chunk.IsAwake;
            }
        });

        world.Tick(1);
        int sleepStampAfter = ReadSleepStamp(world, first);

        Assert.Multiple(() =>
        {
            Assert.That(awakeAfterRequest, Is.True);
            Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.False);
            Assert.That(sleepStampAfter, Is.EqualTo((sleepStampBefore + 2) & ~1));
        });
    }

    [Test]
    public void RequestWake_CancelsASleepRequestOfTheSameStage()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        world.Solvers.Register("numos-tests/lifecycle/sleep-then-wake", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (!context.Chunks(each).TryGet(first, out var chunk))
                    continue;

                chunk.RequestSleep();
                chunk.RequestWake();
            }
        });

        world.Tick(1);

        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
    }

    /// <summary>
    ///     A writer opened after a sleep request of the same stage cancels the request when it changes the chunk, so the
    ///     chunk cannot fall asleep with changes the stage made after it decided. This is the advection bug where
    ///     diffusion wrote into a chunk that the sleep decision before it had put to sleep, and the mixing front froze.
    ///     A writer that changes nothing leaves the request.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void AWriterThatChangesTheChunk_CancelsASleepRequestOfTheSameStage(bool changes)
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.AddGasToVoxel(first, 0, 0, 1f, 293f);
        world.Solvers.Register("numos-tests/lifecycle/sleep-then-write", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (!context.Chunks(each).TryGet(first, out var chunk) || !chunk.IsAwake)
                    continue;

                chunk.RequestSleep();
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                writer.ApplyVoxel(0, [changes ? 0.5f : 0f], 0d);
                writer.Complete();
            }
        });

        world.Tick(1);

        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.EqualTo(changes));
    }

    /// <summary>
    ///     A wake asked for on a worker waits until the outermost <see cref="AtmosParallel.Run{TAction}" /> returns. The
    ///     code after the phase then sees the chunk awake whichever worker asked first, and a nested phase does not wake
    ///     it while items of the outer phase can still run.
    /// </summary>
    [Test]
    public void RequestWake_OnAWorker_WaitsForTheOutermostParallelRun()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.SleepChunk(first);
        bool awakeAfterTheNestedRun = true;
        bool awakeAfterTheRun = false;
        world.Solvers.Register("numos-tests/lifecycle/worker-wake", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (!context.Chunks(each).TryGet(first, out var chunk))
                    continue;

                AtmosParallel.Run(1, new RunBody(_ =>
                {
                    AtmosParallel.Run(1, new RunBody(_ => Task.Run(chunk.RequestWake).Wait()));
                    awakeAfterTheNestedRun = chunk.IsAwake;
                }));
                awakeAfterTheRun = chunk.IsAwake;
            }
        });

        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(awakeAfterTheNestedRun, Is.False);
            Assert.That(awakeAfterTheRun, Is.True);
        });
    }

    /// <summary>
    ///     A write that leaves a sleeping chunk asleep makes its stamp odd and advances the sleep revision. A wake
    ///     advances neither, and the stamp keeps its value.
    /// </summary>
    [Test]
    public void AHeatOnlyWrite_AdvancesTheSleepStampAndTheRevision()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.AddGasToVoxel(first, 0, 0, 1f, 293f);
        simulation.SleepChunk(first);
        int stampBefore = ReadSleepStamp(world, first);
        long revisionBefore = 0;
        long revisionAfterHeat = 0;
        long revisionAfterWake = 0;
        int stampAfterWake = -1;
        world.Solvers.Register("numos-tests/lifecycle/heat-then-wake", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (!context.Chunks(each).TryGet(first, out var chunk))
                    continue;

                revisionBefore = context.SleepRevision;
                double[] heat = new double[chunk.VoxelCount];
                heat[0] = 10.0;
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                writer.ApplyHeat(0, 1, heat);
                writer.Complete();
                revisionAfterHeat = context.SleepRevision;
                chunk.RequestWake();
                revisionAfterWake = context.SleepRevision;
                stampAfterWake = chunk.SleepStamp;
            }
        });

        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(stampBefore % 2, Is.Zero);
            Assert.That(stampAfterWake, Is.EqualTo(stampBefore + 1));
            Assert.That(revisionAfterHeat, Is.GreaterThan(revisionBefore));
            Assert.That(revisionAfterWake, Is.EqualTo(revisionAfterHeat));
            Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
        });
    }

    private static AtmosWorld CreateWorld(
        out AtmosSimulation simulation, out AtmosChunkHandle first, out AtmosChunkHandle second)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, false);

        simulation = world.CreateSimulation(1, 1, 1);
        first = simulation.CreateAndRegisterChunk(default);
        second = simulation.CreateAndRegisterChunk(new Int3(4, 0, 0));
        simulation.WakeChunk(first);
        simulation.WakeChunk(second);
        return world;
    }

    private static int ReadSleepStamp(AtmosWorld world, AtmosChunkHandle handle)
    {
        int stamp = -1;
        world.Solvers.Register("numos-tests/lifecycle/read-sleep-stamp", context =>
        {
            foreach (var each in context.Simulations)
            {
                if (context.Chunks(each).TryGet(handle, out var chunk))
                    stamp = chunk.SleepStamp;
            }
        });

        world.Tick(1);
        world.Solvers.Unregister("numos-tests/lifecycle/read-sleep-stamp");
        return stamp;
    }

    private readonly struct RunBody(Action<int> body) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            body(index);
        }
    }
}
