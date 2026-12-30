using System.Diagnostics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchHostTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "numos-workbench-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, true);
    }

    private static WorkbenchSession CreateSession(int tickRate = 20)
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 4, 4, 1, true, TickRate: tickRate));
        return session;
    }

    /// <summary>
    ///     One step of a script that runs either directly on a session or through a host.
    /// </summary>
    private sealed record ScriptStep(Action<WorkbenchSession>? Edit, int Ticks = 0);

    private static ScriptStep[] CreateScript()
    {
        return
        [
            new ScriptStep(s => s.AddChunk(default, 1)),
            new ScriptStep(s => s.AddVoxelGas(s.GetCell(default, 1, 1, 0), 0, 40f, 300f)),
            new ScriptStep(null, 10),
            new ScriptStep(s => s.SetVoxelTemperature(s.GetCell(default, 2, 2, 0), 450f)),
            new ScriptStep(s => s.IgniteVoxel(s.GetCell(default, 1, 1, 0), 1200f, 0.01f)),
            new ScriptStep(s => s.SetSolverEnabled("thermodynamics", false)),
            new ScriptStep(null, 7),
            new ScriptStep(s => s.AddChunk(new Int3(1, 0, 0), 1)),
            new ScriptStep(s => s.ApplyConfigChange(c => c.GlobalTemperature = 310f)),
            new ScriptStep(null, 5)
        ];
    }

    private static void WaitFor(WorkbenchHost host, Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > Timeout)
                Assert.Fail("The host did not finish in time.");

            host.WaitForCompletions(TimeSpan.FromMilliseconds(50));
            host.DrainCompletions();
        }
    }

    private static HostResult<T> Await<T>(WorkbenchHost host, Func<WorkbenchSession, T> work)
    {
        HostResult<T>? result = null;
        host.Submit(work, completed => result = completed);
        WaitFor(host, () => result != null);
        return result!.Value;
    }

    private static T Call<T>(WorkbenchHost host, Func<WorkbenchSession, T> work)
    {
        var result = Await(host, work);
        if (!result.Succeeded)
            Assert.Fail($"The host command failed: {result.Exception}");

        return result.Value!;
    }

    private static HostResult<long> StepAndWait(WorkbenchHost host, int count)
    {
        HostResult<long>? result = null;
        host.Step(count, completed => result = completed);
        WaitFor(host, () => result != null);
        return result!.Value;
    }

    /// <summary>
    ///     Waits for every command submitted so far, then for a frame published after them.
    /// </summary>
    private static WorkbenchFrame NextFrame(
        WorkbenchHost host,
        AtmosChunkSnapshotFields fields = AtmosChunkSnapshotFields.Pressure)
    {
        Call(host, static _ => 0);
        long sequence = host.Frame.Sequence;
        host.RequestFrame(fields);
        Assert.That(SpinWait.SpinUntil(() => host.Frame.Sequence > sequence, Timeout), Is.True);
        return host.Frame;
    }

    private static string[] DescribeOperations(WorkbenchSession session)
    {
        return session.Timeline!.Operations
            .Select(static operation => $"{operation.Position} {operation.Operation}")
            .ToArray();
    }

    private static WorkbenchSession CreateSolverStepSession(int warmupTicks = 95)
    {
        var session = CreateSession(960);
        session.AddChunk(default, 1);
        session.AddVoxelGas(session.GetCell(default, 1, 1, 0), 0, 40f, 300f);
        if (warmupTicks > 0)
            session.Tick(warmupTicks, progressInterval: 0);

        return session;
    }

    private static WorkbenchFrame WaitForPipelineFrame(WorkbenchHost host, Func<WorkbenchFrame, bool> matches)
    {
        WorkbenchFrame frame = host.Frame;
        Assert.That(
            SpinWait.SpinUntil(() =>
            {
                host.RequestFrame(AtmosChunkSnapshotFields.Pressure);
                frame = host.Frame;
                return matches(frame);
            }, Timeout),
            Is.True,
            "The host did not publish the expected pipeline position.");

        return frame;
    }

    private static bool IsPausedAfter(WorkbenchFrame frame, long tick, string stage)
    {
        return frame.SolverPipeline is { IsInFlight: true } pipeline && pipeline.Tick == tick &&
               pipeline.StageNames[pipeline.CompletedStageIndex] == stage;
    }

    [Test]
    public void NextStage_RunsRepeatedEulerPassesBeforeStoppingAtVacuumCleanup()
    {
        using var direct = CreateSolverStepSession(warmupTicks: 0);
        direct.Tick(48, progressInterval: 0);

        using var host = new WorkbenchHost(CreateSolverStepSession(warmupTicks: 0));
        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 16, "euler-flow"));
        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        var next = WaitForPipelineFrame(host, static frame => frame.SolverPipeline is { IsInFlight: true, Tick: > 16 });

        Assert.That(next.SolverPipeline!.Tick, Is.EqualTo(48));
        Assert.That(next.SolverPipeline.StageNames[next.SolverPipeline.CompletedStageIndex], Is.EqualTo("vacuum-cleanup"));

        host.StepSolverPipeline(WorkbenchSolverStepMode.FinishPipeline);
        WaitForPipelineFrame(host, static frame => frame.TickCount == 48 && frame.SolverPipeline?.IsInFlight != true);
        Assert.That(Call(host, static session => session.World!.ComputeStateHash()), Is.EqualTo(direct.World!.ComputeStateHash()));
    }

    [Test]
    public void NextStage_WithOneEnabledStageStopsAtItsNextRun()
    {
        using var host = new WorkbenchHost(CreateSession(960));
        Call(host, static session =>
        {
            foreach (var stage in session.GetSolverSteps())
            {
                if (stage.Name != "euler-flow")
                    session.SetSolverEnabled(stage.Name, false);
            }

            return 0;
        });

        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 16, "euler-flow"));
        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 32, "euler-flow"));
    }

    [Test]
    public void SolverSteps_AdvanceStagesAndPreserveCompletedTickReplay()
    {
        using var direct = CreateSolverStepSession();
        direct.Tick(49, progressInterval: 0);
        var expected = direct.World!.ComputeStateHash();
        string[] expectedOperations = DescribeOperations(direct);

        using var host = new WorkbenchHost(CreateSolverStepSession());
        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        var euler = WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 96, "euler-flow"));
        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        var cleanup = WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 96, "vacuum-cleanup"));

        // Vacuum cleanup runs again at tick 144. The thermal stages do not run there.
        host.StepSolverPipeline(WorkbenchSolverStepMode.FullRound);
        var round = WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 144, "vacuum-cleanup"));
        host.StepSolverPipeline(WorkbenchSolverStepMode.FinishPipeline);
        var finished = WaitForPipelineFrame(host, frame =>
            frame.TickCount == 144 && frame.SolverPipeline is { IsInFlight: false });

        var actual = Call(host, static session => session.World!.ComputeStateHash());
        string[] actualOperations = Call(host, DescribeOperations);
        string path = Path.Combine(_directory, "solver-steps");
        Call(host, session => session.SaveReplay(path));
        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"));
        loader.ReturnToHead();

        var eulerPosition = euler.SolverPipeline!;
        var cleanupPosition = cleanup.SolverPipeline!;
        var roundPosition = round.SolverPipeline!;
        var finishedPosition = finished.SolverPipeline!;
        int thermodynamicsIndex = Array.IndexOf(eulerPosition.StageNames.ToArray(), "thermodynamics");
        Assert.That(thermodynamicsIndex, Is.GreaterThan(cleanupPosition.CompletedStageIndex));
        Assert.Multiple(() =>
        {
            Assert.That(euler.TickCount, Is.EqualTo(95));
            Assert.That(euler.Timeline!.Head.Tick, Is.EqualTo(95UL));
            Assert.That(euler.Simulations.Single().SnapshotTickCount, Is.EqualTo(96));
            Assert.That(eulerPosition.StageScheduled, Has.Count.EqualTo(eulerPosition.StageNames.Count));
            Assert.That(eulerPosition.StageScheduled[eulerPosition.CompletedStageIndex], Is.True);
            Assert.That(eulerPosition.StageScheduled[cleanupPosition.CompletedStageIndex], Is.True);
            Assert.That(eulerPosition.StageScheduled[thermodynamicsIndex], Is.True);
            Assert.That(cleanup.TickCount, Is.EqualTo(95));
            Assert.That(cleanupPosition.StageScheduled[eulerPosition.CompletedStageIndex], Is.True);
            Assert.That(cleanupPosition.StageScheduled[thermodynamicsIndex], Is.True);
            Assert.That(round.TickCount, Is.EqualTo(143));
            Assert.That(round.Timeline!.Head.Tick, Is.EqualTo(143UL));
            Assert.That(roundPosition.StageScheduled[thermodynamicsIndex], Is.False);
            Assert.That(finished.Timeline!.Head.Tick, Is.EqualTo(144UL));
            Assert.That(finishedPosition.StageScheduled, Is.EqualTo(roundPosition.StageScheduled));
            Assert.That(finishedPosition.StageScheduled[finishedPosition.CompletedStageIndex], Is.True);
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(actualOperations, Is.EqualTo(expectedOperations));
            Assert.That(loader.World!.ComputeStateHash(), Is.EqualTo(expected));
        });
    }

    [Test]
    public void SolverStep_FinishesTheTickBeforeAQueuedEdit()
    {
        using var host = new WorkbenchHost(CreateSolverStepSession());
        host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
        WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 96, "euler-flow"));

        var edit = Call(host, static session =>
        {
            session.SetVoxelTemperature(session.GetCell(default, 0, 0, 0), 320f);
            return (session.World!.TickCount, LastOperation: session.Timeline!.Operations[^1]);
        });

        Assert.Multiple(() =>
        {
            Assert.That(edit.TickCount, Is.EqualTo(96));
            Assert.That(edit.LastOperation.Position.Tick, Is.EqualTo(96UL));
        });
    }

    [Test]
    public void FinishPipeline_AtATickBoundaryCompletesTheNextScheduledPass()
    {
        using var host = new WorkbenchHost(CreateSession(960));
        host.StepSolverPipeline(WorkbenchSolverStepMode.FinishPipeline);
        var frame = WaitForPipelineFrame(host, static frame => frame.SolverPipeline is { IsInFlight: false });

        Assert.Multiple(() =>
        {
            Assert.That(frame.TickCount, Is.EqualTo(16));
            Assert.That(frame.SolverPipeline!.Tick, Is.EqualTo(16));
            Assert.That(frame.Timeline!.Head.Tick, Is.EqualTo(16UL));
        });
    }

    [Test]
    public async Task Dispose_WakesAHostPausedInsideThePipeline()
    {
        var host = new WorkbenchHost(CreateSolverStepSession());
        try
        {
            host.StepSolverPipeline(WorkbenchSolverStepMode.NextStage);
            WaitForPipelineFrame(host, frame => IsPausedAfter(frame, 96, "euler-flow"));
        }
        finally
        {
            await Task.Run(host.Dispose).WaitAsync(Timeout);
        }
    }

    [Test]
    public void Script_GivesTheSameStateThroughTheHostAsDirectly()
    {
        AtmosWorldStateHash directHash;
        string[] directOperations;
        using (var session = CreateSession())
        {
            foreach (var step in CreateScript())
            {
                step.Edit?.Invoke(session);
                if (step.Ticks > 0)
                    session.Tick(step.Ticks);
            }

            directHash = session.World!.ComputeStateHash();
            directOperations = DescribeOperations(session);
        }

        using var host = new WorkbenchHost(CreateSession());
        foreach (var step in CreateScript())
        {
            if (step.Edit is { } edit)
                host.Post(edit);

            // A command submitted during a step runs between its ticks, so the script waits for each step.
            if (step.Ticks > 0)
                StepAndWait(host, step.Ticks);
        }

        var hostHash = Call(host, static s => s.World!.ComputeStateHash());
        string[] hostOperations = Call(host, DescribeOperations);

        Assert.Multiple(() =>
        {
            Assert.That(hostHash, Is.EqualTo(directHash));
            Assert.That(hostOperations, Is.EqualTo(directOperations));
            Assert.That(host.Log.Snapshot().Any(entry => entry.Level >= WorkbenchLogLevel.Error), Is.False);
        });
    }

    [Test]
    public void EditsWhileRunning_ReplayToTheSameState()
    {
        string path = Path.Combine(_directory, "running");
        using var host = new WorkbenchHost(CreateSession(960));
        Call(host, static s => s.AddChunk(default, 1));
        host.Run();
        for (int index = 0; index < 20; index++)
        {
            int x = index % 4;
            host.Post(s => s.AddVoxelGas(s.GetCell(default, x, 1, 0), 0, 5f, 300f));
            NextFrame(host);
        }

        host.Pause();
        var expected = Call(host, static s => s.World!.ComputeStateHash());
        Call(host, s => s.SaveReplay(path));

        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"));
        loader.ReturnToHead();

        Assert.That(loader.World!.ComputeStateHash(), Is.EqualTo(expected));
    }

    [TestCase(0UL)]
    [TestCase(3UL)]
    public void Run_ResumesRecordingAfterTheLastEditsAtTheHeadTick(ulong start)
    {
        var session = CreateSession(960);
        session.Tick(3);
        session.AddChunk(default, 1);
        session.ApplyConfigChange(config => config.GlobalTemperature = 310f);
        string[] operations = DescribeOperations(session);
        session.SeekTick(start);

        using var host = new WorkbenchHost(session);
        host.Run();
        WaitFor(host, () => NextFrame(host) is { TickCount: > 3 } or { RunState: WorkbenchRunState.Paused });
        var frame = NextFrame(host);
        host.Pause();

        Assert.Multiple(() =>
        {
            Assert.That(frame.RunState, Is.EqualTo(WorkbenchRunState.Running));
            Assert.That(frame.TickCount, Is.GreaterThan(3));
            Assert.That(frame.Timeline!.IsInspecting, Is.False);
            Assert.That(Call(host, static s => s.World!.IsRecording), Is.True);
            Assert.That(Call(host, static s => s.Config!.GlobalTemperature), Is.EqualTo(310f));
            Assert.That(Call(host, DescribeOperations), Is.EqualTo(operations));
        });
    }

    [Test]
    public void Run_PausesAnImportedReplayAfterTheLastEdit()
    {
        using var source = CreateSession(960);
        source.Tick(3);
        source.AddChunk(default, 1);
        var expected = source.World!.ComputeStateHash();
        string path = source.SaveReplay(Path.Combine(_directory, "imported"));
        var session = new WorkbenchSession();
        session.InstallReplay(session.LoadReplay(path));

        using var host = new WorkbenchHost(session);
        host.Run();
        WaitFor(host, () => NextFrame(host).RunState == WorkbenchRunState.Paused);
        var frame = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(frame.Timeline!.IsInspecting, Is.True);
            Assert.That(frame.Timeline.Position, Is.EqualTo(frame.Timeline.Head));
            Assert.That(Call(host, static s => s.World!.IsRecording), Is.False);
            Assert.That(Call(host, static s => s.World!.ComputeStateHash()), Is.EqualTo(expected));
        });
    }

    [Test]
    public void Run_LeavesAFailedVerificationVisible()
    {
        var session = CreateSession(960);
        session.Tick(3);
        session.SeekTick(3);
        // Bypass the session's edit guard so the checkpoint comparison finds a mismatch at the head.
        session.World!.Solvers.SetEnabled("thermodynamics", false);
        session.SeekPosition(session.Timeline!.Head);
        Assert.That(session.Timeline.IsVerified, Is.False);

        using var host = new WorkbenchHost(session);
        host.Run();
        WaitFor(host, () => NextFrame(host).RunState == WorkbenchRunState.Paused);
        var frame = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(frame.Timeline!.IsInspecting, Is.True);
            Assert.That(frame.Timeline.IsVerified, Is.False);
            Assert.That(Call(host, static s => s.World!.IsRecording), Is.False);
            Assert.That(host.Log.Snapshot().Count(entry => entry.Level == WorkbenchLogLevel.Error), Is.EqualTo(1));
        });
    }

    [Test]
    public void Step_StaysInHistoryAtTheLastTick()
    {
        var session = CreateSession();
        session.Tick(3);
        session.SeekTick(0);

        using var host = new WorkbenchHost(session);
        var overshoot = StepAndWait(host, 5);
        var atHead = StepAndWait(host, 1);
        var frame = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(overshoot.Value, Is.EqualTo(3));
            Assert.That(atHead.Value, Is.EqualTo(3));
            Assert.That(frame.RunState, Is.EqualTo(WorkbenchRunState.Paused));
            Assert.That(frame.Timeline!.IsInspecting, Is.True);
        });
    }

    [Test]
    public void Commands_RunBetweenTicksInSubmissionOrder()
    {
        using var host = new WorkbenchHost(CreateSession(960));
        Call(host, static s => s.AddChunk(default, 1));
        host.Run();

        // Only the host thread touches the list until the last command has completed.
        var seen = new List<(int Index, long Tick)>();
        const int count = 200;
        for (int index = 0; index < count; index++)
        {
            int captured = index;
            host.Post(s => seen.Add((captured, s.World!.TickCount)));
        }

        Call(host, static _ => 0);
        host.Pause();

        Assert.Multiple(() =>
        {
            Assert.That(seen.Select(static entry => entry.Index), Is.EqualTo(Enumerable.Range(0, count)));
            Assert.That(seen.Select(static entry => entry.Tick), Is.Ordered);
        });
    }

    [Test]
    public void Pause_StopsARunningHostWithinOneTick()
    {
        using var host = new WorkbenchHost(CreateSession(960));
        Call(host, static s => s.AddChunk(default, 1));
        host.Run();
        var watch = Stopwatch.StartNew();
        while (NextFrame(host).TickCount == 0)
        {
            if (watch.Elapsed > Timeout)
                Assert.Fail("The host never ticked.");
        }

        Assert.That(NextFrame(host).RunState, Is.EqualTo(WorkbenchRunState.Running));
        host.Pause();
        long paused = Call(host, static s => s.World!.TickCount);
        for (int frame = 0; frame < 5; frame++)
            NextFrame(host);

        var last = NextFrame(host);
        Assert.Multiple(() =>
        {
            Assert.That(last.TickCount, Is.EqualTo(paused));
            Assert.That(last.RunState, Is.EqualTo(WorkbenchRunState.Paused));
            Assert.That(last.RealtimeFactor, Is.EqualTo(0d));
        });
    }

    [Test]
    public void Pause_StopsALongStepWithinOneTick()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s => s.AddChunk(default, 1));
        HostResult<long>? stepped = null;
        host.Step(1_000_000_000, completed => stepped = completed);

        var busy = NextFrame(host);
        host.Pause();
        WaitFor(host, () => stepped != null);
        long after = Call(host, static s => s.World!.TickCount);
        var last = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(busy.RunState, Is.EqualTo(WorkbenchRunState.Busy));
            Assert.That(busy.BusyLabel, Is.EqualTo(WorkbenchHost.AdvanceJobLabel));
            Assert.That(busy.BusyProgress, Is.LessThan(1d));
            Assert.That(stepped!.Value.Succeeded, Is.True);
            Assert.That(stepped.Value.Value, Is.EqualTo(after));
            Assert.That(after, Is.LessThan(1_000_000_000));
            Assert.That(last.TickCount, Is.EqualTo(after));
            Assert.That(last.RunState, Is.EqualTo(WorkbenchRunState.Paused));
        });
    }

    [Test]
    public void Step_AdvancesExactlyAndResumesAfterOtherCommands()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s => s.AddChunk(default, 1));

        HostResult<long>? stepped = null;
        host.Step(40, completed => stepped = completed);
        host.Post(static s => s.AddVoxelGas(s.GetCell(default, 0, 0, 0), 0, 1f, 300f));
        WaitFor(host, () => stepped != null);

        Assert.Multiple(() =>
        {
            Assert.That(stepped!.Value.Value, Is.EqualTo(40));
            Assert.That(StepAndWait(host, 3).Value, Is.EqualTo(43));
            Assert.That(NextFrame(host).RunState, Is.EqualTo(WorkbenchRunState.Paused));
        });
    }

    [Test]
    public void ThrowingCommand_FailsLogsAndLeavesTheHostRunning()
    {
        using var host = new WorkbenchHost(CreateSession());
        var failed = Await<int>(host, static _ => throw new InvalidOperationException("boom"));
        Call(host, static s => s.AddChunk(default, 1));
        int errorsBefore = host.Log.Snapshot().Count(entry => entry.Level >= WorkbenchLogLevel.Error);
        var duplicate = Await(host, static s => s.AddChunk(default, 1));
        int errorsAfter = host.Log.Snapshot().Count(entry => entry.Level >= WorkbenchLogLevel.Error);

        Assert.Multiple(() =>
        {
            Assert.That(failed.Succeeded, Is.False);
            Assert.That(failed.Exception, Is.TypeOf<InvalidOperationException>().With.Message.EqualTo("boom"));
            Assert.That(
                host.Log.Snapshot().Any(entry => entry.Level == WorkbenchLogLevel.Error && entry.Message.Contains("boom")),
                Is.True);

            // The session already logs its own failures, so the host adds no second entry.
            Assert.That(duplicate.Succeeded, Is.False);
            Assert.That(errorsAfter, Is.EqualTo(errorsBefore + 1));
            Assert.That(StepAndWait(host, 2).Value, Is.EqualTo(2));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TickFailure_ReportsTheCompletedPositionAndStopsRunning(bool realtime)
    {
        const string stageName = "numos-workbench-tests/logging/tick-failure";
        AtmosSolverCatalog.Register(new AtmosSolverDescriptor(
            stageName, typeof(SecondTickFailure), static () => new SecondTickFailure(), interval: 1));
        using var host = new WorkbenchHost(CreateSession());
        Call(host, session => session.AddSolver(stageName));

        if (realtime)
        {
            host.Run();
            WaitFor(host, () => host.Log.UnseenErrorCount > 0);
        }
        else
        {
            Assert.That(StepAndWait(host, 5).Succeeded, Is.False);
        }

        var frame = NextFrame(host);
        var error = host.Log.Snapshot().Single(entry => entry.Level == WorkbenchLogLevel.Error);
        Assert.Multiple(() =>
        {
            Assert.That(frame.TickCount, Is.EqualTo(1));
            Assert.That(frame.RunState, Is.EqualTo(WorkbenchRunState.Paused));
            Assert.That(error.Tick, Is.EqualTo(1));
            Assert.That(error.Branch, Is.EqualTo("main"));
            Assert.That(error.Message, Does.StartWith(realtime
                    ? "Paused simulation at tick 1"
                    : "Step stopped at tick 1 after completing 1 of 5 ticks")
                .And.Contain("Test solver failed on tick 2."));
        });
    }

    private sealed class SecondTickFailure : IAtmosWorldSolver
    {
        public void Solve(AtmosWorldSolverContext context)
        {
            if (context.TickCount == 2)
                throw new InvalidOperationException("Test solver failed on tick 2.");
        }
    }

    [Test]
    public void ProjectEpoch_IncreasesOnCreateOpenAndClose()
    {
        string path = Path.Combine(_directory, "epoch");
        using var host = new WorkbenchHost(new WorkbenchSession());
        var empty = host.Frame;

        Call(host, static s =>
        {
            s.CreateProject(new WorkbenchProjectOptions("First", 4, 4, 1, true, TickRate: 20));
            return 0;
        });

        var created = NextFrame(host);
        Call(host, s =>
        {
            s.AddChunk(default, 1);
            s.Tick(3);
            return s.SaveReplay(path);
        });

        Call(host, static s =>
        {
            s.CreateProject(new WorkbenchProjectOptions("Second", 4, 4, 1, true, TickRate: 20));
            return 0;
        });

        var replaced = NextFrame(host);
        HostResult<bool>? loaded = null;
        host.SubmitJob(
            "load",
            (s, _) =>
            {
                s.InstallReplay(s.LoadReplay(path + ".numos"));
                return true;
            },
            completed => loaded = completed);

        WaitFor(host, () => loaded != null);
        var opened = NextFrame(host);
        Call(host, static s =>
        {
            s.CloseProject();
            return 0;
        });

        var closed = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(empty.HasProject, Is.False);
            Assert.That(empty.ProjectEpoch, Is.EqualTo(0));
            Assert.That(created.ProjectEpoch, Is.EqualTo(1));
            Assert.That(created.ProjectName, Is.EqualTo("First"));
            Assert.That(replaced.ProjectEpoch, Is.EqualTo(2));
            Assert.That(loaded!.Value.Succeeded, Is.True);
            Assert.That(opened.ProjectEpoch, Is.EqualTo(3));
            Assert.That(opened.Timeline!.IsInspecting, Is.True);
            Assert.That(closed.ProjectEpoch, Is.EqualTo(4));
            Assert.That(closed.HasProject, Is.False);
            Assert.That(host.ProjectEpoch, Is.EqualTo(4));
        });
    }

    [Test]
    public void Frames_AreImmutableAndTheirSnapshotMapsAreCumulative()
    {
        var first = new Int3(0, 0, 0);
        var second = new Int3(1, 0, 0);
        var asleep = new Int3(5, 0, 0);
        using var host = new WorkbenchHost(CreateSession());
        Call(host, s =>
        {
            s.AddChunk(first, 1);
            s.AddChunk(second, 1);
            s.AddChunk(asleep, 1);
            s.SleepChunk(asleep);
            return 0;
        });

        var before = NextFrame(host);
        var beforeSimulation = before.Simulations[0];
        var beforeFirst = beforeSimulation.Snapshots[first];
        var beforeSecond = beforeSimulation.Snapshots[second];
        long beforeTick = before.TickCount;

        // No frame is requested between these edits, so each change has to reach the next frame through the map.
        host.Post(s => s.AddVoxelGas(s.GetCell(first, 1, 1, 0), 0, 20f, 300f));
        StepAndWait(host, 2);
        host.Post(s => s.AddVoxelGas(s.GetCell(second, 1, 1, 0), 0, 20f, 300f));
        StepAndWait(host, 2);
        var after = NextFrame(host);
        var afterSimulation = after.Simulations[0];

        Assert.Multiple(() =>
        {
            Assert.That(before.TickCount, Is.EqualTo(beforeTick));
            Assert.That(beforeSimulation.Snapshots[first].Version, Is.EqualTo(beforeFirst.Version));
            Assert.That(beforeSimulation.Snapshots[second].Version, Is.EqualTo(beforeSecond.Version));
            Assert.That(afterSimulation.Snapshots, Has.Count.EqualTo(3));
            Assert.That(afterSimulation.Snapshots[first].Version, Is.Not.EqualTo(beforeFirst.Version));
            Assert.That(afterSimulation.Snapshots[second].Version, Is.Not.EqualTo(beforeSecond.Version));
            Assert.That(afterSimulation.Snapshots[first].TotalPressure.Max(), Is.GreaterThan(0f));
            Assert.That(afterSimulation.Snapshots[second].TotalPressure.Max(), Is.GreaterThan(0f));
            Assert.That(
                afterSimulation.Snapshots[asleep].TotalPressure,
                Is.SameAs(beforeSimulation.Snapshots[asleep].TotalPressure));

            Assert.That(after.TickCount, Is.EqualTo(beforeTick + 4));
        });
    }

    [Test]
    public void Frames_ReuseSectionsWhoseRevisionDidNotChange()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s => s.AddChunk(default, 1));
        var first = NextFrame(host);
        var second = NextFrame(host);

        Call(host, static s => s.SetSolverEnabled("thermodynamics", false));
        var afterSolver = NextFrame(host);
        Call(host, static s => s.AddGas(new GasProperties { Name = "Argon", MolarHeatCapacityAtConstantVolume = 12.5f }));
        var afterGas = NextFrame(host);
        Call(host, static s => s.AddChunk(new Int3(1, 0, 0), 1));
        var afterChunk = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(second.Sequence, Is.GreaterThan(first.Sequence));
            Assert.That(second.Simulations, Is.SameAs(first.Simulations));
            Assert.That(second.Simulations[0], Is.SameAs(first.Simulations[0]));
            Assert.That(second.Simulations[0].Snapshots, Is.SameAs(first.Simulations[0].Snapshots));
            Assert.That(second.LinkSets, Is.SameAs(first.LinkSets));
            Assert.That(second.SolverSteps, Is.SameAs(first.SolverSteps));
            Assert.That(second.Gases, Is.SameAs(first.Gases));
            Assert.That(second.Config, Is.SameAs(first.Config));
            Assert.That(second.Timeline, Is.SameAs(first.Timeline));

            Assert.That(afterSolver.DefinitionRevision, Is.GreaterThan(second.DefinitionRevision));
            Assert.That(afterSolver.SolverSteps, Is.Not.SameAs(second.SolverSteps));
            Assert.That(
                afterSolver.SolverSteps.Single(static step => step.Name == "thermodynamics").IsEnabled,
                Is.False);

            Assert.That(afterSolver.Config, Is.SameAs(second.Config));
            Assert.That(afterSolver.Simulations[0].ChunkHandles, Is.SameAs(second.Simulations[0].ChunkHandles));
            Assert.That(afterSolver.Timeline!.Operations, Is.Not.SameAs(second.Timeline!.Operations));

            Assert.That(afterGas.Gases, Is.Not.SameAs(afterSolver.Gases));
            Assert.That(afterGas.Gases.Last().Name, Is.EqualTo("Argon"));
            Assert.That(afterGas.Config, Is.Not.SameAs(afterSolver.Config));
            Assert.That(afterGas.Timeline!.Checkpoints, Is.SameAs(afterSolver.Timeline.Checkpoints));

            Assert.That(afterChunk.Simulations[0].ChunkHandles, Is.Not.SameAs(afterGas.Simulations[0].ChunkHandles));
            Assert.That(afterChunk.Simulations[0].ChunkHandles, Has.Count.EqualTo(2));
            Assert.That(afterChunk.Gases, Is.SameAs(afterGas.Gases));
        });
    }

    [Test]
    public void Frames_CarryTheReactionsAndRebuildThemOnConfigChanges()
    {
        using var host = new WorkbenchHost(CreateSession());
        using var empty = new WorkbenchHost(new WorkbenchSession());
        var first = NextFrame(host);
        var second = NextFrame(host);
        Call(host, static s =>
        {
            s.RemoveReaction(0);
            return 0;
        });
        var afterRemove = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(empty.Frame.Reactions, Is.Empty);
            Assert.That(first.Reactions, Has.Count.EqualTo(1));
            Assert.That(first.Reactions[0].Kind, Is.EqualTo(ReactionKind.Standard));
            Assert.That(second.Reactions, Is.SameAs(first.Reactions));
            Assert.That(afterRemove.Reactions, Is.Empty);
        });
    }

    [Test]
    public void PausedMixturePressureUsesTheAppliedTemperatureFallback()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s =>
        {
            var id = s.CreateMixture(1f, 0f);
            s.SetMixtureGas(id, 0, 1f);
            return id;
        });
        var before = NextFrame(host);
        Call(host, static s =>
        {
            s.ApplyConfigChange(c => c.DefaultTemperatureFallback = 600f);
            return 0;
        });
        var after = NextFrame(host);

        Assert.That(after.TickCount, Is.EqualTo(before.TickCount));
        Assert.That(after.Mixtures[0].Pressure, Is.EqualTo(600f * AtmosPhysicalConstants.MolarGasConstant));
        Assert.That(after.Mixtures[0].Pressure, Is.GreaterThan(before.Mixtures[0].Pressure));
    }

    [Test]
    public void Frames_CarryTheMixturesAndReuseThemWhilePaused()
    {
        using var host = new WorkbenchHost(CreateSession());
        using var empty = new WorkbenchHost(new WorkbenchSession());
        Call(host, static s => s.AddChunk(default, 1));
        var before = NextFrame(host);

        var id = Call(host, static s =>
        {
            var created = s.CreateMixture(1f);
            s.FillMixtureFromReaction(created, 0, 10f);
            return created;
        });

        var created = NextFrame(host);
        var paused = NextFrame(host);
        Call(host, s =>
        {
            s.IgniteMixture(id, 1500f, 0.01f);
            return 0;
        });

        var ignited = NextFrame(host);
        StepAndWait(host, 20);
        var ticked = NextFrame(host);
        Call(host, s =>
        {
            s.ReleaseMixture(id);
            return 0;
        });

        var released = NextFrame(host);

        Assert.Multiple(() =>
        {
            Assert.That(empty.Frame.Mixtures, Is.Empty);
            Assert.That(empty.Frame.MixturePageCount, Is.Zero);
            Assert.That(created.MixturePageSize, Is.EqualTo(AtmosWorld.GasMixturePageSize));
            Assert.That(created.MixturePageCount, Is.EqualTo(1));
            Assert.That(released.MixturePageCount, Is.EqualTo(1));
            Assert.That(before.Mixtures, Is.Empty);
            Assert.That(created.Mixtures.Select(static mixture => mixture.Id), Is.EqualTo(new[] { id }));
            Assert.That(created.Mixtures[0].TotalMoles, Is.EqualTo(30f));
            Assert.That(paused.Mixtures, Is.SameAs(created.Mixtures));
            Assert.That(ignited.Mixtures, Is.Not.SameAs(paused.Mixtures));
            Assert.That(ticked.Mixtures, Is.Not.SameAs(ignited.Mixtures));
            Assert.That(ticked.Mixtures[0].Temperature, Is.GreaterThan(created.Mixtures[0].Temperature));
            Assert.That(released.Mixtures, Is.Empty);
        });
    }

    [Test]
    public void SeekLatest_KeepsOnlyTheNewestTarget()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s => s.AddChunk(default, 1));
        StepAndWait(host, 30);
        long revision = NextFrame(host).TimelineRevision;

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        host.Post(_ =>
        {
            entered.Set();
            release.Wait(Timeout);
        });

        Assert.That(entered.Wait(Timeout), Is.True);
        host.SeekLatest(5);
        host.SeekLatest(10);
        host.SeekLatest(15);
        release.Set();

        WorkbenchFrame frame;
        var watch = Stopwatch.StartNew();
        do
        {
            frame = NextFrame(host);
            if (watch.Elapsed > Timeout)
                Assert.Fail("The seek never ran.");
        } while (!frame.Timeline!.IsInspecting);

        Assert.Multiple(() =>
        {
            Assert.That(frame.Timeline.Position.Tick, Is.EqualTo(15UL));
            Assert.That(frame.TimelineRevision, Is.EqualTo(revision + 1));
            Assert.That(frame.TickCount, Is.EqualTo(15));
        });
    }

    [Test]
    public void SeekLatest_BeforeAProjectChangeDoesNotSeekTheNewProject()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s => s.AddChunk(default, 1));
        StepAndWait(host, 30);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        host.Post(_ =>
        {
            entered.Set();
            release.Wait(Timeout);
        });

        Assert.That(entered.Wait(Timeout), Is.True);
        host.SeekLatest(5);
        HostResult<bool>? created = null;
        host.Submit(
            static s =>
            {
                s.CreateProject(new WorkbenchProjectOptions("Other", 4, 4, 1, true, TickRate: 20));
                return true;
            },
            result => created = result);
        release.Set();
        WaitFor(host, () => created != null);

        var frame = NextFrame(host);
        Assert.Multiple(() =>
        {
            Assert.That(created!.Value.Succeeded, Is.True);
            Assert.That(frame.Timeline!.IsInspecting, Is.False);
            Assert.That(host.Log.Snapshot().Where(static entry => entry.Level == WorkbenchLogLevel.Error).Select(static entry => entry.Message), Is.Empty);
        });
    }

    [Test]
    public void Step_EndsCleanlyWhenASeekLandsMidStep()
    {
        using var host = new WorkbenchHost(CreateSession());
        Call(host, static s => s.AddChunk(default, 1));

        HostResult<long>? result = null;
        host.Step(200_000, completed => result = completed);
        Assert.That(
            SpinWait.SpinUntil(() => Call(host, static s => s.World!.TickCount) > 5, Timeout),
            Is.True);
        host.SeekLatest(1);
        WaitFor(host, () => result != null);

        Assert.Multiple(() =>
        {
            Assert.That(result!.Value.Succeeded, Is.True);
            Assert.That(host.Log.Snapshot().Where(static entry => entry.Level == WorkbenchLogLevel.Error).Select(static entry => entry.Message), Is.Empty);
        });
    }

    [Test]
    public void CallsRacingDispose_OnlyThrowTheHostDisposedException()
    {
        for (int round = 0; round < 50; round++)
        {
            var host = new WorkbenchHost(CreateSession());
            var faults = new System.Collections.Concurrent.ConcurrentBag<Exception>();
            using var start = new ManualResetEventSlim(false);
            var workers = Enumerable.Range(0, 3).Select(index => new Thread(() =>
            {
                start.Wait();
                try
                {
                    for (int i = 0; i < 2000; i++)
                    {
                        if (index == 0)
                            host.SeekLatest(1);
                        else if (index == 1)
                            host.RequestFrame(AtmosChunkSnapshotFields.None);
                        else
                            host.Post(static _ => { });
                    }
                }
                catch (ObjectDisposedException exception) when (exception.ObjectName == typeof(WorkbenchHost).FullName)
                {
                }
                catch (Exception exception)
                {
                    faults.Add(exception);
                }
            })).ToArray();

            foreach (var worker in workers)
                worker.Start();

            start.Set();
            host.Dispose();
            foreach (var worker in workers)
                worker.Join();

            Assert.That(faults, Is.Empty);
        }
    }

    [Test]
    public void Dispose_JoinsTheThreadAndDisposesTheSession()
    {
        var session = CreateSession();
        var host = new WorkbenchHost(session);
        var thread = Call(host, static _ => Thread.CurrentThread);
        var selfDispose = Await(
            host,
            _ =>
            {
                host.Dispose();
                return true;
            });

        host.Dispose();
        host.Dispose();

        Assert.Multiple(() =>
        {
            Assert.That(thread.Name, Is.EqualTo(WorkbenchHost.ThreadName));
            Assert.That(thread, Is.Not.SameAs(Thread.CurrentThread));
            Assert.That(selfDispose.Exception, Is.TypeOf<InvalidOperationException>());
            Assert.That(thread.IsAlive, Is.False);
            Assert.That(() => session.Tick(), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => host.Post(static _ => { }), Throws.TypeOf<ObjectDisposedException>());
            Assert.That(() => host.RequestFrame(AtmosChunkSnapshotFields.None), Throws.TypeOf<ObjectDisposedException>());
        });
    }
}
