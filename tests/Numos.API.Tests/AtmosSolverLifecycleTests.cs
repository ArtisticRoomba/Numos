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
        world.Solvers.Register(
            "numos-tests/lifecycle/edit-first",
            context =>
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
        world.Solvers.Register(
            "numos-tests/lifecycle/sleep-first",
            context =>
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
            Assert.That(sleepStampAfter, Is.EqualTo(sleepStampBefore + 2 & ~1));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AWake_CancelsASleepRequestOfTheSameStage(bool queued)
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        world.Solvers.Register(
            "numos-tests/lifecycle/sleep-then-wake",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk))
                        continue;

                    chunk.RequestSleep();
                    if (queued)
                        chunk.QueueWake();
                    else
                        chunk.Wake();
                }
            });

        world.Tick(1);

        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
    }

    /// <summary>
    ///     A writer opened after a sleep request of the same stage cancels the request when it changes the chunk. Thus
    ///     the chunk cannot fall asleep with changes that the stage made after its decision. This is the advection bug
    ///     where diffusion wrote into a chunk that the earlier sleep decision put to sleep, and the mixing front froze.
    ///     A writer that changes nothing leaves the request.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void AWriterThatChangesTheChunk_CancelsASleepRequestOfTheSameStage(bool changes)
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.AddGasToVoxel(first, 0, 0, 1f, 293f);
        world.Solvers.Register(
            "numos-tests/lifecycle/sleep-then-write",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk) || !chunk.IsAwake)
                        continue;

                    chunk.RequestSleep();
                    var writer = chunk.BeginWrite([]);
                    writer.ApplyVoxel(0, [changes ? 0.5f : 0f], 0d);
                    writer.Complete();
                }
            });

        world.Tick(1);

        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.EqualTo(changes));
    }

    /// <summary>
    ///     A wake queued on a worker waits for the stage, also after a nested and an outer
    ///     <see cref="AtmosParallel.Run{TAction}" /> return. <see cref="AtmosWorldSolverContext.RunQueuedWakes" />
    ///     runs it earlier.
    /// </summary>
    [Test]
    public void QueueWake_OnAWorker_WaitsForRunQueuedWakes()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.SleepChunk(first);
        bool awakeAfterTheNestedRun = true;
        bool awakeAfterTheRun = true;
        bool awakeAfterRunQueuedWakes = false;
        world.Solvers.Register(
            "numos-tests/lifecycle/worker-wake",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk))
                        continue;

                    AtmosParallel.Run(
                        1,
                        new RunBody(_ =>
                        {
                            AtmosParallel.Run(1, new RunBody(_ => Task.Run(chunk.QueueWake).Wait()));
                            awakeAfterTheNestedRun = chunk.IsAwake;
                        }));

                    awakeAfterTheRun = chunk.IsAwake;
                    context.RunQueuedWakes();
                    awakeAfterRunQueuedWakes = chunk.IsAwake;
                }
            });

        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(awakeAfterTheNestedRun, Is.False);
            Assert.That(awakeAfterTheRun, Is.False);
            Assert.That(awakeAfterRunQueuedWakes, Is.True);
        });
    }

    [Test]
    public void DuplicateQueuedWakes_AfterAnImmediateWake_LeaveALaterSleepRequestAlone()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.SleepChunk(first);
        world.Solvers.Register(
            "numos-tests/lifecycle/duplicate-wakes",
            context =>
            {
                var chunk = context.Chunks(simulation)[0];
                AtmosParallel.Run(64, new RunBody(_ => chunk.QueueWake()));
                chunk.Wake();
                var version = chunk.Version;
                chunk.RequestSleep();
                context.RunQueuedWakes();
                Assert.That(chunk.Version, Is.EqualTo(version));
            });
        world.Tick();
        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.False);

        world.Solvers.Unregister("numos-tests/lifecycle/duplicate-wakes");
        world.Solvers.Register(
            "numos-tests/lifecycle/queue-again",
            context => context.Chunks(simulation)[0].QueueWake());
        world.Tick();
        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
    }

    [Test]
    public void RunQueuedWakes_DrainsWritersAndTransfersInSeparatePasses()
    {
        using var world = CreateWorld(out var simulation, out var first, out var second);
        var other = world.CreateSimulation(1, 1, 1);
        var target = other.CreateAndRegisterChunk(default);
        using var mixture = world.CreateGasMixture(2f, 300f);
        mixture.AddGas(0, 1f, 300f);
        ushort cell = mixture.CellRef.LocalVoxelIndex;
        simulation.AddGasToVoxel(first, 0, 0, 1f, 300f);
        simulation.SleepChunk(first);
        other.SleepChunk(target);
        world.Solvers.Register(
            "numos-tests/lifecycle/flush-twice",
            context =>
            {
                var source = context.Chunks(simulation)[0];
                var destination = context.Chunks(other)[0];
                var untouched = context.Chunks(simulation)[1];
                untouched.RequestSleep();
                var writer = source.BeginWrite([]);
                writer.ApplyVoxel(0, [0.5f], 0d);
                writer.Complete();
                context.RunQueuedWakes();
                Assert.That(source.IsAwake, Is.True);
                Assert.That(destination.IsAwake, Is.False);

                var page = context.GasMixtures[0];
                var pageWriter = page.BeginWrite([]);
                pageWriter.Apply(0, 1, GasRows.Interleaved([0.5f], 1, GasKey.Column), [0d]);
                pageWriter.Complete();
                source.RequestSleep();
                var transfers = context.BeginTransfers();
                var to = new AtmosTransferCell(destination, 0);
                transfers.Move(new AtmosTransferCell(page, cell), to, 0, 0.25f);
                transfers.Move(new AtmosTransferCell(source, 0), to, 0, 0.25f);
                transfers.Apply();
                Assert.That(destination.IsAwake, Is.False);
                context.RunQueuedWakes();
                Assert.That(destination.IsAwake, Is.True);
                Assert.That(untouched.IsAwake, Is.True);
            });

        world.Tick();
        Assert.That(mixture.TotalMoles, Is.EqualTo(1.25f));
        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
        Assert.That(simulation.GetChunkSnapshot(second).IsAwake, Is.False);
    }

    [Test]
    public void ThrowingStage_DrainsItsWakesAndLeavesTheQueueReusable()
    {
        using var world = CreateWorld(out var simulation, out var first, out var second);
        simulation.SleepChunk(first);
        simulation.SleepChunk(second);
        world.Solvers.Register(
            "numos-tests/lifecycle/throw",
            context =>
            {
                var chunks = context.Chunks(simulation);
                chunks[1].QueueWake();
                chunks[0].QueueWake();
                throw new InvalidOperationException("Stage failed.");
            });

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.EqualTo("Stage failed."));
        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
        Assert.That(simulation.GetChunkSnapshot(second).IsAwake, Is.True);

        world.Solvers.Unregister("numos-tests/lifecycle/throw");
        simulation.SleepChunk(first);
        simulation.SleepChunk(second);
        world.Solvers.Register(
            "numos-tests/lifecycle/retry",
            context => context.Chunks(simulation)[1].QueueWake());
        world.Tick();
        Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.False);
        Assert.That(simulation.GetChunkSnapshot(second).IsAwake, Is.True);
    }

    /// <summary>
    ///     <see cref="AtmosWorldSolverContext.RunQueuedWakes" /> runs a queue that other threads can still fill, so it
    ///     throws off the callback thread and inside a phase.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void RunQueuedWakes_OffTheCallbackThreadOrInAPhase_Throws(bool inPhase)
    {
        using var world = CreateWorld(out _, out _, out _);
        Exception? thrown = null;
        world.Solvers.Register(
            "numos-tests/lifecycle/run-queued-wakes",
            context =>
            {
                void Run()
                {
                    try
                    {
                        context.RunQueuedWakes();
                    }
                    catch (Exception exception)
                    {
                        thrown = exception;
                    }
                }

                if (inPhase)
                    AtmosParallel.Run(1, new RunBody(_ => Run()));
                else
                    Task.Run(Run).Wait();
            });

        world.Tick(1);

        Assert.That(thrown, Is.InstanceOf<InvalidOperationException>());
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
        world.Solvers.Register(
            "numos-tests/lifecycle/heat-then-wake",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk))
                        continue;

                    revisionBefore = context.SleepRevision;
                    double[] heat = new double[chunk.VoxelCount];
                    heat[0] = 10.0;
                    var writer = chunk.BeginWrite([]);
                    writer.ApplyHeat(0, 1, heat);
                    writer.Complete();
                    revisionAfterHeat = context.SleepRevision;
                    chunk.Wake();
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

    /// <summary>
    ///     A heat-only write after a queued wake makes the sleep stamp odd, because the chunk sleeps until the queue
    ///     runs. The bug: the writer skipped the stamp when a wake was queued, so a
    ///     <see cref="AtmosSolverChunk.QueueWake" /> from another item decided by timing whether the hashed stamp
    ///     changed.
    /// </summary>
    [Test]
    public void AHeatOnlyWriteAfterAQueuedWake_StillAdvancesTheSleepStamp()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.AddGasToVoxel(first, 0, 0, 1f, 293f);
        simulation.SleepChunk(first);
        int stampBefore = ReadSleepStamp(world, first);
        int stampAfterHeat = -1;
        world.Solvers.Register(
            "numos-tests/lifecycle/queue-then-heat",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk))
                        continue;

                    chunk.QueueWake();
                    double[] heat = new double[chunk.VoxelCount];
                    heat[0] = 10.0;
                    var writer = chunk.BeginWrite([]);
                    writer.ApplyHeat(0, 1, heat);
                    writer.Complete();
                    stampAfterHeat = chunk.SleepStamp;
                }
            });

        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(stampAfterHeat, Is.EqualTo(stampBefore + 1));
            Assert.That(simulation.GetChunkSnapshot(first).IsAwake, Is.True);
        });
    }

    /// <summary>
    ///     A wake rebuilds the active-air list, so only the callback thread can cause a wake. A worker that read the
    ///     chunk while another thread rebuilt the list would see a short list.
    /// </summary>
    [Test]
    public void Wake_OffTheCallbackThread_Throws()
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.SleepChunk(first);
        Exception? thrown = null;
        world.Solvers.Register(
            "numos-tests/lifecycle/wake-on-worker",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk))
                        continue;

                    Task.Run(() =>
                    {
                        try
                        {
                            chunk.Wake();
                        }
                        catch (Exception exception)
                        {
                            thrown = exception;
                        }
                    }).Wait();
                }
            });

        world.Tick(1);

        Assert.That(thrown, Is.InstanceOf<InvalidOperationException>());
    }

    /// <summary>
    ///     A commit on the callback thread outside a phase queues its wake like a commit in a phase item, so the stage
    ///     sees the chunk asleep until it returns. <see cref="AtmosSolverChunk.Wake" /> wakes it at once.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void CompleteOnTheCallbackThread_WakesTheChunkWhenTheStageReturns(bool wakeNow)
    {
        using var world = CreateWorld(out var simulation, out var first, out _);
        simulation.AddGasToVoxel(first, 0, 0, 1f, 293f);
        simulation.SleepChunk(first);
        bool awakeAfterComplete = true;
        bool awakeAfterWake = false;
        world.Solvers.Register(
            "numos-tests/lifecycle/complete-then-wake",
            context =>
            {
                foreach (var each in context.Simulations)
                {
                    if (!context.Chunks(each).TryGet(first, out var chunk))
                        continue;

                    var writer = chunk.BeginWrite([]);
                    writer.ApplyVoxel(0, [0.5f], 0d);
                    writer.Complete();
                    awakeAfterComplete = chunk.IsAwake;
                    if (wakeNow)
                        chunk.Wake();

                    awakeAfterWake = chunk.IsAwake;
                }
            });

        world.Tick(1);

        Assert.Multiple(() =>
        {
            Assert.That(awakeAfterComplete, Is.False);
            Assert.That(awakeAfterWake, Is.EqualTo(wakeNow));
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
        world.Solvers.Register(
            "numos-tests/lifecycle/read-sleep-stamp",
            context =>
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