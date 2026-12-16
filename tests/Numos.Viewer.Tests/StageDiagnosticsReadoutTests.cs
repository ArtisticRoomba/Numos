using Numos.API;
using Numos.CoreSim;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class StageDiagnosticsReadoutTests
{
    [Test]
    public void Describe_FormatsEachKindOfValueWithItsUnit()
    {
        WorkbenchStageDiagnostic[] diagnostics =
        [
            new("euler-flow", "substepsLastTick", "Substeps", 3, null, false),
            new("euler-flow", "simulatedSeconds", "Simulated time", 0.05d, "Second", false),
            new("euler-flow", "substepCapEngaged", "Substep cap engaged", true, null, true),
            new("euler-flow", "maxCourantNumber", "Max Courant number", 0.45f, null, false),
            new("euler-flow", "maxSignalSpeedMps", "Max signal speed", 412.5f, "MetrePerSecond", false),
            new("euler-flow", "mod/widgets", "Widgets", 2, "Widget", true)
        ];

        IReadOnlyList<StageDiagnosticsReadoutRow> rows = StageDiagnosticsReadout.Describe(diagnostics);

        Assert.Multiple(() =>
        {
            Assert.That(
                rows.Select(static row => (row.Label, row.Value)),
                Is.EqualTo(
                    new[]
                    {
                        ("Substeps", "3"),
                        ("Simulated time", "0.050 s"),
                        ("Substep cap engaged", "Yes"),
                        ("Max Courant number", "0.450"),
                        ("Max signal speed", "412.500 m/s"),
                        ("Widgets", "2 Widget")
                    }));

            Assert.That(rows.Select(static row => row.IsWarning), Is.EqualTo(diagnostics.Select(static d => d.IsWarning)));
        });
    }

    [Test]
    public void IsEmpty_IsTrueOnlyWhileEveryValueIsZero()
    {
        WorkbenchStageDiagnostic[] zero =
        [
            new("euler-flow", "a", "A", 0, null, false),
            new("euler-flow", "b", "B", 0f, null, false),
            new("euler-flow", "c", "C", 0d, null, false),
            new("euler-flow", "d", "D", false, null, false)
        ];

        Assert.Multiple(() =>
        {
            Assert.That(StageDiagnosticsReadout.IsEmpty(zero), Is.True);
            Assert.That(
                StageDiagnosticsReadout.IsEmpty([.. zero, new WorkbenchStageDiagnostic("euler-flow", "e", "E", 1, null, true)]),
                Is.False);

            Assert.That(
                StageDiagnosticsReadout.IsEmpty([.. zero, new WorkbenchStageDiagnostic("euler-flow", "e", "E", true, null, true)]),
                Is.False);
        });
    }

    [Test]
    public void EveryNumosDiagnostic_HasALabelInEnglish()
    {
        using var simulation = new AtmosSimulation(new AtmosConfig(), 1, 1, 1);
        string[] keys = NumosToolDefaults.GetStageDiagnostics(simulation)
            .Select(static diagnostic => StageDiagnosticsReadout.GetLabelKey(diagnostic.Key))
            .ToArray();

        Assert.That(keys, Is.Not.Empty);
        HashSet<string> ids = LocaleFiles.ReadMessageIds("en");
        Assert.That(keys.Where(key => !ids.Contains(key)), Is.Empty);
    }
}