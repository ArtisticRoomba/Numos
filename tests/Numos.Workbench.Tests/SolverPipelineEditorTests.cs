using Numos.API;
using Numos.Solvers;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class SolverPipelineEditorTests
{
    private static AtmosWorldSolverStep Step(string name, bool enabled = true, bool host = false)
    {
        return new AtmosWorldSolverStep(
            name,
            host ? AtmosWorldSolverKind.Host : AtmosWorldSolverKind.Catalog,
            enabled,
            null,
            1);
    }

    private static AtmosWorldSolverStep[] EulerSteps()
    {
        return NumosLayouts.Get(AtmosTransportModel.Euler).Stages.Select(name => Step(name)).ToArray();
    }

    private static string[] Names(IReadOnlyList<AtmosWorldSolverLayoutEntry>? layout)
    {
        return layout!.Select(static entry => entry.Name).ToArray();
    }

    [Test]
    public void MoveUp_And_MoveDown_SwapNeighbours_AndKeepEnabledFlags()
    {
        AtmosWorldSolverStep[] steps = new[] { Step("a", false, true), Step("b"), Step("c") };

        IReadOnlyList<AtmosWorldSolverLayoutEntry> up = SolverPipelineEditor.MoveUp(steps, 1)!;
        IReadOnlyList<AtmosWorldSolverLayoutEntry> down = SolverPipelineEditor.MoveDown(steps, 0)!;

        Assert.Multiple(() =>
        {
            Assert.That(Names(up), Is.EqualTo(new[] { "b", "a", "c" }));
            Assert.That(up[1].Enabled, Is.False);
            Assert.That(Names(down), Is.EqualTo(new[] { "b", "a", "c" }));
        });
    }

    [Test]
    public void Move_ReturnsNullAtTheEdges()
    {
        AtmosWorldSolverStep[] steps = new[] { Step("a"), Step("b") };

        Assert.Multiple(() =>
        {
            Assert.That(SolverPipelineEditor.MoveUp(steps, 0), Is.Null);
            Assert.That(SolverPipelineEditor.MoveDown(steps, 1), Is.Null);
            Assert.That(SolverPipelineEditor.MoveUp(steps, 5), Is.Null);
            Assert.That(SolverPipelineEditor.MoveDown(steps, -1), Is.Null);
        });
    }

    [Test]
    public void Remove_DropsCatalogStages_AndRefusesHostOnes()
    {
        AtmosWorldSolverStep[] steps = new[] { Step(NumosStages.Thermodynamics), Step("mine", true, true) };

        Assert.Multiple(() =>
        {
            Assert.That(Names(SolverPipelineEditor.Remove(steps, 0)), Is.EqualTo(new[] { "mine" }));
            Assert.That(SolverPipelineEditor.Remove(steps, 1), Is.Null);
            Assert.That(SolverPipelineEditor.Remove(steps, 2), Is.Null);
        });
    }

    [Test]
    public void GetAddableStages_ListsEveryCatalogStageThePipelineLacks_InCatalogOrder()
    {
        AtmosWorldSolverStep[] steps = EulerSteps();
        IReadOnlyList<string> addable = SolverPipelineEditor.GetAddableStages(steps);

        Assert.Multiple(() =>
        {
            Assert.That(addable, Does.Contain(NumosStages.Advection).And.Contain(NumosStages.BoundaryFlow));
            Assert.That(addable, Does.Contain(WorkbenchStateSolver.Name));
            Assert.That(addable.Intersect(steps.Select(static step => step.Name)), Is.Empty);
            Assert.That(addable, Is.EqualTo(AtmosSolverCatalog.Names.Where(addable.Contains)));
        });
    }

    [Test]
    public void Add_InsertsAtCanonicalPosition_IgnoringCustomStages()
    {
        var steps = new List<AtmosWorldSolverStep>(EulerSteps());
        steps.Insert(1, Step("mine", true, true));

        IReadOnlyList<AtmosWorldSolverLayoutEntry> layout = SolverPipelineEditor.Add(steps, NumosStages.BoundaryFlow)!;

        Assert.That(
            Names(layout),
            Is.EqualTo(
                new[]
                {
                    NumosStages.EulerFlow,
                    "mine",
                    NumosStages.VacuumCleanup,
                    NumosStages.ExplicitGasTransport,
                    NumosStages.BoundaryFlow,
                    NumosStages.Thermodynamics,
                    NumosStages.ExplicitThermalTransport,
                    NumosStages.ThermalBoundary,
                    NumosStages.GasReactions
                }));
    }

    [Test]
    public void Add_AppendsWhenNothingFollows_AndRejectsPresentOrUnknownNames()
    {
        AtmosWorldSolverStep[] steps = new[] { Step(NumosStages.Thermodynamics) };

        IReadOnlyList<AtmosWorldSolverLayoutEntry> layout = SolverPipelineEditor.Add(steps, NumosStages.GasReactions)!;

        Assert.Multiple(() =>
        {
            Assert.That(Names(layout), Is.EqualTo(new[] { NumosStages.Thermodynamics, NumosStages.GasReactions }));
            Assert.That(layout[1].Enabled, Is.True);
            Assert.That(SolverPipelineEditor.Add(steps, NumosStages.Thermodynamics), Is.Null);
            Assert.That(SolverPipelineEditor.Add(steps, "mine"), Is.Null);
        });
    }

    /// <summary>
    ///     A list without <c>euler-flow</c> or <c>advection</c> can run a mod's transport stage, so it got a "no
    ///     stage moves gas" warning that was wrong for every mod layout.
    /// </summary>
    [Test]
    public void GetWarnings_FlagsTransportProblems_ButNotOrder()
    {
        AtmosWorldSolverStep[] legacy = NumosLayouts.Get(AtmosTransportModel.Legacy).Stages.Select(name => Step(name)).ToArray();
        AtmosWorldSolverStep[] reordered = EulerSteps().Reverse().ToArray();
        AtmosWorldSolverStep[] modTransport = new[] { Step("numos-workbench-tests/mod-transport"), Step(NumosStages.Thermodynamics) };
        AtmosWorldSolverStep[] both = EulerSteps().Append(Step(NumosStages.Advection)).ToArray();
        AtmosWorldSolverStep[] orphanBoundary = EulerSteps().Append(Step(NumosStages.BoundaryFlow)).ToArray();
        AtmosWorldSolverStep[] disabled = new[] { Step(NumosStages.EulerFlow, false) };

        Assert.Multiple(() =>
        {
            Assert.That(SolverPipelineEditor.GetWarnings(EulerSteps()), Is.Empty);
            Assert.That(SolverPipelineEditor.GetWarnings(legacy), Is.Empty);
            Assert.That(SolverPipelineEditor.GetWarnings(reordered), Is.Empty);
            Assert.That(SolverPipelineEditor.GetWarnings(modTransport), Is.Empty);
            Assert.That(SolverPipelineEditor.GetWarnings(both), Has.Count.EqualTo(1));
            Assert.That(SolverPipelineEditor.GetWarnings(orphanBoundary), Has.Count.EqualTo(1));
            Assert.That(SolverPipelineEditor.GetWarnings(disabled), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void Describe_ReadsTheDescriptionOfEveryNumosStage()
    {
        foreach (string name in NumosLayouts.Euler.Stages.Union(NumosLayouts.Legacy.Stages))
        {
            Assert.That(AtmosSolverCatalog.TryGet(name, out var descriptor), Is.True, name);
            Assert.That(SolverPipelineEditor.Describe(name), Is.EqualTo(descriptor!.Description), name);
        }

        Assert.That(SolverPipelineEditor.Describe("mine"), Does.Contain("host"));
    }

    [Test]
    public void GetWarnings_FlagsMismatchedIntervalsOfPairedStages()
    {
        AtmosWorldSolverStep[] legacy = NumosLayouts.Get(AtmosTransportModel.Legacy).Stages
            .Select(name => Step(name))
            .ToArray();

        AtmosWorldSolverStep[] advectionSlow = legacy
            .Select(step => step.Name == NumosStages.Advection ? step with { Interval = 4 } : step)
            .ToArray();

        AtmosWorldSolverStep[] thermalSlow = legacy
            .Select(step => step.Name == NumosStages.ThermalBoundary ? step with { Interval = 3 } : step)
            .ToArray();

        AtmosWorldSolverStep[] boundaryDisabled = advectionSlow
            .Select(step => step.Name == NumosStages.BoundaryFlow ? step with { IsEnabled = false } : step)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(SolverPipelineEditor.GetWarnings(advectionSlow), Has.Count.EqualTo(1));
            Assert.That(SolverPipelineEditor.GetWarnings(advectionSlow)[0], Does.Contain("advection").And.Contain("boundary-flow"));
            Assert.That(SolverPipelineEditor.GetWarnings(thermalSlow), Has.Count.EqualTo(1));
            Assert.That(
                SolverPipelineEditor.GetWarnings(thermalSlow)[0],
                Does.Contain("thermodynamics").And.Contain("thermal-boundary"));

            Assert.That(SolverPipelineEditor.GetWarnings(boundaryDisabled).Any(warning => warning.Contains("every")), Is.False);
        });
    }

    /// <summary>
    ///     A Numos stage that the user added from the catalog list went last, after the stages that read its output.
    ///     The catalog list does not include the Numos stages. <see cref="SolverPipelineEditor.GetAddableStages" />
    ///     gives them, and <see cref="SolverPipelineEditor.Add" /> puts each one at its canonical position.
    /// </summary>
    [Test]
    public void GetAddableCatalogSolvers_ListsCatalogNamesThePipelineLacks_InCatalogOrder_WithoutNumosStages()
    {
        AtmosWorldSolverStep[] steps = EulerSteps().Append(Step("mod/b")).ToArray();
        AtmosWorldSolverStep[] withoutVacuum = steps.Where(step => step.Name != NumosStages.VacuumCleanup).ToArray();
        string[] catalog = ["mod/c", "mod/b", NumosStages.VacuumCleanup, "mod/a"];

        Assert.Multiple(() =>
        {
            Assert.That(
                SolverPipelineEditor.GetAddableCatalogSolvers(withoutVacuum, catalog),
                Is.EqualTo(new[] { "mod/c", "mod/a" }));

            Assert.That(SolverPipelineEditor.GetAddableCatalogSolvers(steps, catalog), Is.EqualTo(new[] { "mod/c", "mod/a" }));
            Assert.That(SolverPipelineEditor.GetAddableCatalogSolvers(steps, []), Is.Empty);
            Assert.That(
                SolverPipelineEditor.GetAddableCatalogSolvers(withoutVacuum),
                Does.Contain(WorkbenchStateSolver.Name).And.Not.Contain(NumosStages.VacuumCleanup),
                "the overload without a catalog reads AtmosSolverCatalog");

            Assert.That(
                SolverPipelineEditor.GetAddableCatalogSolvers([])
                    .Intersect(NumosLayouts.Euler.Stages.Union(NumosLayouts.Legacy.Stages)),
                Is.Empty);
        });
    }

    [Test]
    public void GetWarnings_SkipsAHostStageUnderANumosName()
    {
        AtmosWorldSolverStep[] legacy = NumosLayouts.Get(AtmosTransportModel.Legacy).Stages.Select(name => Step(name)).ToArray();
        AtmosWorldSolverStep[] hostBoundary = legacy
            .Select(step => step.Name == NumosStages.ThermalBoundary ? Step(step.Name, host: true) with { Interval = 3 } : step)
            .ToArray();

        Assert.That(SolverPipelineEditor.GetWarnings(hostBoundary), Is.Empty);
    }

    [Test]
    public void IsCatalogStage_And_Describe_TellCatalogStagesFromHostStages()
    {
        var catalog = Step(WorkbenchStateSolver.Name);
        var host = Step("numos-workbench-tests/host", host: true);

        Assert.Multiple(() =>
        {
            Assert.That(SolverPipelineEditor.IsCatalogStage(catalog), Is.True);
            Assert.That(SolverPipelineEditor.IsCatalogStage(host), Is.False);
            Assert.That(SolverPipelineEditor.IsCatalogStage(Step(NumosStages.EulerFlow)), Is.True);
            Assert.That(SolverPipelineEditor.Describe(catalog.Name), Is.EqualTo("From a loaded assembly."));
            Assert.That(SolverPipelineEditor.Describe(host.Name), Is.EqualTo("Added by the host."));
        });
    }
}