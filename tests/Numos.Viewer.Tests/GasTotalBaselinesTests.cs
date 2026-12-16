using Numos.API;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class GasTotalBaselinesTests
{
    [OneTimeSetUp]
    public void UseEnglish() => Locale.SetCulture();

    private static readonly AtmosSimulationId Station = new(0, 1);
    private static readonly AtmosSimulationId Shuttle = new(1, 1);

    [Test]
    public void Observe_KeepsTheFirstTotalOfEachSimulation()
    {
        var baselines = new GasTotalBaselines();
        baselines.Sync(1, 0);

        baselines.Observe(Station, new WorkbenchGasTotal(100d, 10));
        baselines.Observe(Shuttle, new WorkbenchGasTotal(5d, 12));

        Assert.Multiple(() =>
        {
            Assert.That(baselines.Observe(Station, new WorkbenchGasTotal(90d, 50)), Is.EqualTo(new WorkbenchGasTotal(100d, 10)));
            Assert.That(baselines.Observe(Shuttle, new WorkbenchGasTotal(6d, 50)), Is.EqualTo(new WorkbenchGasTotal(5d, 12)));
        });
    }

    [Test]
    public void Observe_TotalBeforeTheBaselineTick_BecomesTheBaseline()
    {
        // A seek back in history shows totals from before the baseline, and a change against a later tick would be
        // meaningless there.
        var baselines = new GasTotalBaselines();
        baselines.Sync(1, 0);
        baselines.Observe(Station, new WorkbenchGasTotal(100d, 10));

        var earlier = new WorkbenchGasTotal(80d, 4);

        Assert.That(baselines.Observe(Station, earlier), Is.EqualTo(earlier));
    }

    [TestCase(2L, 0)]
    [TestCase(1L, 3)]
    public void Sync_AnotherProjectOrBranch_ClearsTheBaselines(long projectEpoch, int branchId)
    {
        var baselines = new GasTotalBaselines();
        baselines.Sync(1, 0);
        baselines.Observe(Station, new WorkbenchGasTotal(100d, 10));

        baselines.Sync(projectEpoch, branchId);
        var next = new WorkbenchGasTotal(40d, 20);

        Assert.That(baselines.Observe(Station, next), Is.EqualTo(next));
    }

    [Test]
    public void Sync_SameProjectAndBranch_KeepsTheBaselines()
    {
        var baselines = new GasTotalBaselines();
        baselines.Sync(1, 0);
        baselines.Observe(Station, new WorkbenchGasTotal(100d, 10));

        baselines.Sync(1, 0);

        Assert.That(baselines.Observe(Station, new WorkbenchGasTotal(40d, 20)), Is.EqualTo(new WorkbenchGasTotal(100d, 10)));
    }

    [Test]
    public void GetChange_IsAFractionOfTheBaseline()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                GasTotalBaselines.GetChange(new WorkbenchGasTotal(200d, 0), new WorkbenchGasTotal(199d, 10)),
                Is.EqualTo(-0.005d).Within(1e-12));

            Assert.That(GasTotalBaselines.GetChange(new WorkbenchGasTotal(0d, 0), new WorkbenchGasTotal(0d, 10)), Is.Zero);
            Assert.That(GasTotalBaselines.GetChange(new WorkbenchGasTotal(0d, 0), new WorkbenchGasTotal(1d, 10)), Is.Null);
        });
    }

    [Test]
    public void Describe_PrintsThePercentAndTheBaselineTick()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                GasTotalBaselines.Describe(new WorkbenchGasTotal(200d, 0), new WorkbenchGasTotal(199.2d, 10)),
                Is.EqualTo("-0.4 % since tick 0"));

            Assert.That(
                GasTotalBaselines.Describe(new WorkbenchGasTotal(200d, 720000), new WorkbenchGasTotal(199.99d, 720100)),
                Is.EqualTo("0.0 % since tick 720000"));

            Assert.That(
                GasTotalBaselines.Describe(new WorkbenchGasTotal(0d, 5), new WorkbenchGasTotal(3d, 10)),
                Is.EqualTo("since tick 5"));
        });
    }
}