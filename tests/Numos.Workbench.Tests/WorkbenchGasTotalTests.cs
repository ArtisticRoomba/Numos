using System.Diagnostics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Solvers;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchGasTotalTests
{
    [SetUp]
    public void SetUp()
    {
        _now = 0;
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly long HalfSecond = Stopwatch.Frequency / 2;
    private long _now;

    private WorkbenchHost CreateHost()
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 4, 4, 1, true, TickRate: 20));
        session.AddChunk(default, 1);
        session.AddVoxelGas(session.GetCell(default, 1, 1, 0), 0, 40f, 300f);
        return new WorkbenchHost(session, () => Volatile.Read(ref _now));
    }

    private void AdvanceClock(long ticks)
    {
        Interlocked.Add(ref _now, ticks);
    }

    private static void Call(WorkbenchHost host, Action<WorkbenchSession> work)
    {
        HostResult<int>? result = null;
        host.Submit(
            session =>
            {
                work(session);
                return 0;
            },
            completed => result = completed);

        var watch = Stopwatch.StartNew();
        while (result == null)
        {
            if (watch.Elapsed > Timeout)
                Assert.Fail("The host did not finish in time.");

            host.WaitForCompletions(TimeSpan.FromMilliseconds(50));
            host.DrainCompletions();
        }

        Assert.That(result.Value.Succeeded, Is.True, result.Value.Exception?.ToString());
    }

    private static WorkbenchSimulationFrame NextFrame(WorkbenchHost host, bool gasTotals)
    {
        Call(host, static _ => { });
        long sequence = host.Frame.Sequence;
        host.RequestFrame(AtmosChunkSnapshotFields.Pressure, gasTotals);
        Assert.That(SpinWait.SpinUntil(() => host.Frame.Sequence > sequence, Timeout), Is.True);
        return host.Frame.Simulations.Single();
    }

    [Test]
    public void GasTotal_IsSetOnlyWhileRequested()
    {
        using var host = CreateHost();

        var without = NextFrame(host, false);
        var with = NextFrame(host, true);
        var dropped = NextFrame(host, false);

        Assert.Multiple(() =>
        {
            Assert.That(without.GasTotal, Is.Null);
            Assert.That(
                without.Snapshots.Values.Select(static s => s.Fields & AtmosChunkSnapshotFields.Gases),
                Is.All.EqualTo(AtmosChunkSnapshotFields.None));

            Assert.That(with.GasTotal, Is.Not.Null);
            Assert.That(with.GasTotal!.Value.Moles, Is.GreaterThanOrEqualTo(40d));
            Assert.That(with.GasTotal.Value.TickCount, Is.EqualTo(with.SnapshotTickCount));
            Assert.That(dropped.GasTotal, Is.Null);
        });
    }

    [Test]
    public void GasTotal_SumsAgainAtMostEveryHalfSecond()
    {
        using var host = CreateHost();
        var first = NextFrame(host, true).GasTotal!.Value;

        Call(host, static session => session.AddVoxelGas(session.GetCell(default, 2, 2, 0), 0, 40f, 300f));
        var early = NextFrame(host, true).GasTotal!.Value;

        AdvanceClock(HalfSecond - 1);
        var stillEarly = NextFrame(host, true).GasTotal!.Value;

        AdvanceClock(1);
        var due = NextFrame(host, true).GasTotal!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(early, Is.EqualTo(first));
            Assert.That(stillEarly, Is.EqualTo(first));
            Assert.That(due.Moles, Is.EqualTo(first.Moles + 40d).Within(1e-3));
        });
    }

    [Test]
    public void GasTotal_SaysWhichTickItWasSummedAt()
    {
        using var host = CreateHost();
        var first = NextFrame(host, true);

        Call(host, static session => session.Tick(3));
        var early = NextFrame(host, true);

        AdvanceClock(HalfSecond);
        var due = NextFrame(host, true);

        Assert.Multiple(() =>
        {
            Assert.That(early.SnapshotTickCount, Is.EqualTo(first.SnapshotTickCount + 3));
            Assert.That(early.GasTotal!.Value.TickCount, Is.EqualTo(first.SnapshotTickCount));
            Assert.That(due.GasTotal!.Value.TickCount, Is.EqualTo(due.SnapshotTickCount));
        });
    }

    [Test]
    public void GasTotal_AfterATimelineMove_SumsTheRestoredStateAtOnce()
    {
        using var host = CreateHost();
        Call(host, static session => session.Tick(1));
        Call(host, static session => session.AddVoxelGas(session.GetCell(default, 2, 2, 0), 0, 40f, 300f));
        Call(host, static session => session.Tick(1));
        var head = NextFrame(host, true);

        // The clock does not move, so each frame below is inside the interval. A cache that kept the total across
        // the move would publish the head's 80 moles for the restored tick, and the viewer would take it as the
        // new baseline.
        Call(host, static session => session.SeekTick(1));
        var sought = NextFrame(host, true);

        Call(host, static session => session.ReturnToHead());
        var back = NextFrame(host, true);

        Assert.Multiple(() =>
        {
            Assert.That(head.GasTotal!.Value.Moles, Is.EqualTo(80d).Within(1e-3));
            Assert.That(sought.SnapshotTickCount, Is.Not.EqualTo(head.SnapshotTickCount));
            Assert.That(sought.GasTotal!.Value.TickCount, Is.EqualTo(sought.SnapshotTickCount));
            Assert.That(sought.GasTotal.Value.Moles, Is.EqualTo(40d).Within(1e-3));
            Assert.That(back.GasTotal!.Value.TickCount, Is.EqualTo(back.SnapshotTickCount));
            Assert.That(back.GasTotal.Value.Moles, Is.EqualTo(80d).Within(1e-3));
        });
    }

    [Test]
    public void SumChunkMoles_SkipsNegativeAndNonFiniteAmounts()
    {
        var snapshot = new AtmosChunkSnapshot
        {
            Gases =
            [
                new GasSnapshot { GasId = 0, Moles = [1f, -2f, float.NaN, 3f] },
                new GasSnapshot { GasId = 1, Moles = [float.PositiveInfinity, 0.5f, float.NegativeInfinity, 0f] }
            ]
        };

        Assert.That(WorkbenchHost.SumChunkMoles(snapshot), Is.EqualTo(4.5d));
    }

    [Test]
    public void StageDiagnostics_NameTheirStage()
    {
        using var simulation = new AtmosSimulation(new AtmosConfig(), 1, 1, 1);

        var diagnostics = NumosToolDefaults.GetStageDiagnostics(simulation);

        Assert.That(diagnostics, Is.Not.Empty);
        Assert.That(diagnostics.Select(static d => d.Stage), Is.All.EqualTo(NumosStages.EulerFlow));
    }
}