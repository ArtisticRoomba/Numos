using Numos.API;
using Numos.CoreSim;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchMixtureTests
{
    private const int Hydrogen = 0;
    private const int Oxygen = 1;
    private const int Water = 3;

    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "numos-workbench-mixtures-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, true);
    }

    private static WorkbenchSession CreateSession()
    {
        var session = CombustionFixture.CreateSession();
        session.AddChunk(default, 1);
        return session;
    }

    private static WorkbenchMixtureFrame GetMixture(WorkbenchSession session, GasMixtureId id)
    {
        return session.GetMixtures().Single(mixture => mixture.Id == id);
    }

    private static float GetMoles(WorkbenchMixtureFrame mixture, int gasId)
    {
        return mixture.Gases.Where(gas => gas.GasId == gasId).Sum(static gas => gas.Moles);
    }

    private static AtmosWorldOperationCode[] OperationCodes(WorkbenchSession session, int skip)
    {
        return session.Timeline!.Operations.Skip(skip).Select(static entry => entry.Operation.Code).ToArray();
    }

    [Test]
    public void Commands_RecordThePoolOperations()
    {
        using var session = CreateSession();
        int before = session.Timeline!.Operations.Count;
        int priorLogs = session.Log.Snapshot().Length;
        long revision = session.MixtureRevision;

        var id = session.CreateMixture(1f, 300f);
        session.SetMixtureVolume(id, 2f);
        session.SetMixtureTemperature(id, 310f);
        session.AddMixtureGas(id, Oxygen, 4f, 310f);
        session.SetMixtureGas(id, Oxygen, 2f);
        session.ClearMixture(id);
        session.FillMixtureFromReaction(id, 0, 3f);
        session.IgniteMixture(id, 1500f, 0.01f);
        var filled = GetMixture(session, id);
        session.ReleaseMixture(id);
        var logs = session.Log.Snapshot().Skip(priorLogs).Select(static entry => entry.Message).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(
                OperationCodes(session, before),
                Is.EqualTo(new[]
                {
                    AtmosWorldOperationCode.CreateGasMixture,
                    AtmosWorldOperationCode.SetGasMixtureVolume,
                    AtmosWorldOperationCode.SetGasMixture,
                    AtmosWorldOperationCode.SetGasMixture,
                    AtmosWorldOperationCode.SetGasMixture,
                    AtmosWorldOperationCode.SetGasMixture,
                    AtmosWorldOperationCode.SetGasMixture,
                    AtmosWorldOperationCode.SimulationOperation,
                    AtmosWorldOperationCode.SimulationOperation,
                    AtmosWorldOperationCode.ReleaseGasMixture
                }));

            Assert.That(filled.Volume, Is.EqualTo(2f));
            Assert.That(filled.Temperature, Is.EqualTo(310f));
            Assert.That(GetMoles(filled, Hydrogen), Is.EqualTo(6f));
            Assert.That(GetMoles(filled, Oxygen), Is.EqualTo(3f));
            Assert.That(filled.TotalMoles, Is.EqualTo(9f));
            Assert.That(logs[0], Does.StartWith("Created Mixture 1"));
            Assert.That(logs[3], Does.Contain("Oxygen").And.Contain("310 K").And.Contain("Mixture 1"));
            Assert.That(logs[7], Does.Contain("Mixture 1").And.Contain("1500 K").And.Contain("0.01 m³"));
            Assert.That(session.GetMixtures(), Is.Empty);
            Assert.That(session.MixtureRevision, Is.EqualTo(revision + 9));
        });
    }

    [Test]
    public void Fill_ZeroExtentKeepsOtherGasAndTemperature()
    {
        using var session = CreateSession();
        var id = session.CreateMixture(2f, 314f);
        session.SetMixtureGas(id, Water, 7f);
        session.FillMixtureFromReaction(id, 0, 3f);
        session.FillMixtureFromReaction(id, 0, 0f);

        var frame = GetMixture(session, id);
        Assert.That(frame.TotalMoles, Is.EqualTo(7f));
        Assert.That(GetMoles(frame, Water), Is.EqualTo(7f));
        Assert.That(frame.Temperature, Is.EqualTo(314f));
    }

    [TestCase(float.MaxValue, typeof(ArgumentOutOfRangeException))]
    [TestCase(1.2e38f, typeof(InvalidOperationException))]
    [TestCase(1e37f, typeof(InvalidOperationException))]
    [TestCase(5e34f, typeof(InvalidOperationException))]
    public void Fill_OverflowLeavesTheMixtureAndRecordingUnchanged(float extent, Type exception)
    {
        using var session = CreateSession();
        var id = session.CreateMixture(1f);
        session.SetMixtureGas(id, Oxygen, 3f);
        var before = session.World!.ComputeStateHash();
        int count = session.Timeline!.Operations.Count;

        Assert.Throws(exception, () => session.FillMixtureFromReaction(id, 0, extent));
        Assert.That(session.Timeline.Operations, Has.Count.EqualTo(count));
        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void HydrogenFire_BurnsOnlyAfterIgnition()
    {
        using var session = CreateSession();
        var id = session.CreateMixture(1f);
        session.FillMixtureFromReaction(id, 0, 10f);
        var filled = GetMixture(session, id);

        session.Tick(20);
        var cold = GetMixture(session, id);
        session.IgniteMixture(id, 1500f, 0.01f);
        session.FillMixtureFromReaction(id, 0, 10f);
        session.Tick(20);
        var burned = GetMixture(session, id);

        Assert.Multiple(() =>
        {
            Assert.That(GetMoles(cold, Hydrogen), Is.EqualTo(GetMoles(filled, Hydrogen)));
            Assert.That(GetMoles(cold, Water), Is.Zero);
            Assert.That(GetMoles(burned, Hydrogen), Is.LessThan(GetMoles(filled, Hydrogen)));
            Assert.That(GetMoles(burned, Oxygen), Is.LessThan(GetMoles(filled, Oxygen)));
            Assert.That(GetMoles(burned, Water), Is.GreaterThan(0f));
            Assert.That(burned.Temperature, Is.GreaterThan(cold.Temperature));
        });
    }

    [Test]
    public void Seek_HidesAMixtureBeforeItsCreationAndBringsItBack()
    {
        using var session = CreateSession();
        session.Tick(2);
        var id = session.CreateMixture(1f);
        session.FillMixtureFromReaction(id, 0, 5f);
        session.IgniteMixture(id, 1500f, 0.01f);
        session.Tick(4);
        var head = GetMixture(session, id);

        session.SeekTick(1);
        var inspected = session.GetMixtures();

        Assert.Multiple(() =>
        {
            Assert.That(inspected, Is.Empty);
            Assert.Throws<InvalidOperationException>(() => session.CreateMixture(1f));
            Assert.Throws<InvalidOperationException>(() => session.SetMixtureTemperature(id, 300f));
            Assert.Throws<InvalidOperationException>(() => session.ReleaseMixture(id));
        });

        session.ReturnToHead();
        var returned = GetMixture(session, id);

        Assert.Multiple(() =>
        {
            Assert.That(returned with { Gases = head.Gases }, Is.EqualTo(head));
            Assert.That(returned.Gases, Is.EqualTo(head.Gases));
        });
    }

    [Test]
    public void SaveReplay_ThenLoad_KeepsMixtureIds()
    {
        string path = Path.Combine(_directory, "mixtures");
        GasMixtureId kept;
        WorkbenchMixtureFrame expected;
        using (var session = CreateSession())
        {
            var released = session.CreateMixture(1f);
            kept = session.CreateMixture(0.5f);
            session.ReleaseMixture(released);
            session.FillMixtureFromReaction(kept, 0, 2f);
            session.Tick(3);
            expected = GetMixture(session, kept);
            session.SaveReplay(path);
        }

        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"));
        loader.ReturnToHead();
        var loaded = loader.GetMixtures();

        Assert.Multiple(() =>
        {
            Assert.That(loaded.Select(static mixture => mixture.Id), Is.EqualTo(new[] { kept }));
            Assert.That(loaded[0] with { Gases = expected.Gases }, Is.EqualTo(expected));
            Assert.That(loaded[0].Gases, Is.EqualTo(expected.Gases));
        });
    }

    [Test]
    public void DeadIds_ThrowAndLogTheFailure()
    {
        using var session = CreateSession();
        var id = session.CreateMixture(1f);
        session.ReleaseMixture(id);
        var reused = session.CreateMixture(1f);
        int operations = session.Timeline!.Operations.Count;

        Assert.Multiple(() =>
        {
            Assert.That(reused.Slot, Is.EqualTo(id.Slot));
            Assert.That(reused, Is.Not.EqualTo(id));
            Assert.Throws<KeyNotFoundException>(() => session.SetMixtureVolume(id, 2f));
            Assert.Throws<KeyNotFoundException>(() => session.IgniteMixture(default, 1500f, 0.01f));
            Assert.Throws<KeyNotFoundException>(() => session.ReleaseMixture(id));
            Assert.That(session.Log.Snapshot()[^1].Level, Is.EqualTo(WorkbenchLogLevel.Error));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
            Assert.That(session.GetMixtures().Single().Id, Is.EqualTo(reused));
        });
    }

    [Test]
    public void CreateMixture_RejectsPressureCoefficientOverflowBeforeAllocation()
    {
        using var session = CreateSession();
        var before = session.World!.ComputeStateHash();
        int count = session.Timeline!.Operations.Count;

        Assert.Throws<ArgumentOutOfRangeException>(() => session.CreateMixture(float.Epsilon));
        Assert.That(session.Timeline.Operations, Has.Count.EqualTo(count));
        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void SetMixtureTemperature_RejectsPressureOverflowBeforeWriting()
    {
        using var session = CreateSession();
        var id = session.CreateMixture(1f);
        session.SetMixtureGas(id, Oxygen, 2f);
        var before = session.World!.ComputeStateHash();
        int count = session.Timeline!.Operations.Count;

        Assert.Throws<InvalidOperationException>(() => session.SetMixtureTemperature(id, float.MaxValue));
        Assert.That(session.Timeline.Operations, Has.Count.EqualTo(count));
        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void InvalidArguments_ThrowAndRecordNothing()
    {
        using var session = CreateSession();
        var id = session.CreateMixture(1f);
        int operations = session.Timeline!.Operations.Count;

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => session.CreateMixture(0f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetMixtureVolume(id, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetMixtureTemperature(id, -1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetMixtureTemperature(id, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetMixtureTemperature(id, float.PositiveInfinity));
            Assert.That(GetMixture(session, id).Temperature, Is.EqualTo(AtmosPhysicalConstants.RoomTemperature));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetMixtureGas(id, 99, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.FillMixtureFromReaction(id, 1, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.FillMixtureFromReaction(id, 0, -1f));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
        });
    }

    [Test]
    public void RemoveGas_IsRejectedWhileAnyMixtureIsLive()
    {
        using var session = CreateSession();
        int argon = session.AddGas(new GasProperties { Name = "Argon", MolarHeatCapacityAtConstantVolume = 12.5f });
        var holder = session.CreateMixture(1f);
        session.AddMixtureGas(holder, argon, 2f, 300f);
        var other = session.CreateMixture(1f);
        session.AddMixtureGas(other, Hydrogen, 2f, 300f);

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => session.RemoveGas(argon));
            Assert.Throws<InvalidOperationException>(() => session.RemoveGas(Water));
            Assert.That(session.Config!.GasRegistry.Count, Is.EqualTo(argon + 1));
        });

        session.ReleaseMixture(holder);
        Assert.Throws<InvalidOperationException>(() => session.RemoveGas(argon));

        session.ReleaseMixture(other);
        session.RemoveGas(argon);
        Assert.That(session.Config!.GasRegistry.Count, Is.EqualTo(argon));
    }

    [Test]
    public void RemoveGas_AfterAMixtureDroppedTheGas_LeavesOtherMixturesOnThePageReacting()
    {
        using var session = CreateSession();
        int argon = session.AddGas(new GasProperties { Name = "Argon", MolarHeatCapacityAtConstantVolume = 12.5f });

        // Setting the amount to zero empties the cell, but the page keeps its argon channel.
        var emptied = session.CreateMixture(1f);
        session.AddMixtureGas(emptied, argon, 2f, 300f);
        session.SetMixtureGas(emptied, argon, 0f);

        var fuel = session.CreateMixture(1f);
        session.FillMixtureFromReaction(fuel, 0, 10f);
        var filled = GetMixture(session, fuel);

        Assert.Throws<InvalidOperationException>(() => session.RemoveGas(argon));

        session.IgniteMixture(fuel, 1500f, 0.01f);
        session.Tick(20);
        var burned = GetMixture(session, fuel);

        Assert.Multiple(() =>
        {
            Assert.That(session.Config!.GasRegistry.Count, Is.EqualTo(argon + 1));
            Assert.That(GetMoles(burned, Hydrogen), Is.LessThan(GetMoles(filled, Hydrogen)));
        });
    }
}
