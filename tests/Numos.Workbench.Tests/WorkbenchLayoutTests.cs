using Numos.API;
using Numos.Solvers;
using Numos.Testing;

namespace Numos.Workbench.Tests;

/// <summary>
///     The layout catalog is process-wide, so each test that registers a layout saves the catalog and restores it in
///     a <c>finally</c>.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class WorkbenchLayoutTests
{
    /// <summary>
    ///     Its transport is a mod stage, so it holds neither <c>euler-flow</c> nor <c>advection</c>.
    /// </summary>
    private static readonly AtmosSolverLayout ModLayout = new(
        "numos-workbench-tests/mod-transport",
        [WorkbenchStateSolver.Name, NumosStages.Thermodynamics, NumosStages.ThermalBoundary]);

    private static WorkbenchProjectOptions Options(string? layout)
    {
        return new WorkbenchProjectOptions("Layouts", 4, 4, 1, false, layout, TickRate: 20);
    }

    private static WorkbenchSession CreateSession(string? layout)
    {
        var session = new WorkbenchSession();
        session.CreateProject(Options(layout));
        return session;
    }

    private static string[] StageNames(WorkbenchSession session)
    {
        return session.GetSolverSteps().Select(static step => step.Name).ToArray();
    }

    /// <summary>
    ///     The project options and the reset took a Numos transport model. Thus a project could not start with or reset
    ///     to a mod layout, and the editor warned that no stage moved gas.
    /// </summary>
    [Test]
    public void AModLayout_StartsTheProject_ResetsToItself_AndGetsNoTransportWarning()
    {
        using (new AtmosSolverLayoutCatalogScope())
        {
            AtmosSolverLayoutCatalog.Register(ModLayout);
            using var session = CreateSession(ModLayout.Name);

            Assert.Multiple(() =>
            {
                Assert.That(session.LayoutName, Is.EqualTo(ModLayout.Name));
                Assert.That(StageNames(session), Is.EqualTo(ModLayout.Stages));
                Assert.That(SolverPipelineEditor.GetWarnings(session.GetSolverSteps()), Is.Empty);
            });

            session.SetSolverEnabled(NumosStages.Thermodynamics, false);
            session.SetSolverInterval(WorkbenchStateSolver.Name, 4);
            session.SetSolverLayout(
            [
                new AtmosWorldSolverLayoutEntry(NumosStages.ThermalBoundary, true),
                new AtmosWorldSolverLayoutEntry(NumosStages.Thermodynamics, false),
                new AtmosWorldSolverLayoutEntry(WorkbenchStateSolver.Name, true)
            ]);

            Assert.That(session.ResetSolvers().Applied, Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(StageNames(session), Is.EqualTo(ModLayout.Stages));
                Assert.That(session.GetSolverSteps().All(static step => step.IsEnabled), Is.True);
                Assert.That(session.GetSolverSteps()[0].Interval, Is.EqualTo(1));
            });
        }
    }

    [Test]
    public void ANullLayout_StartsTheProjectWithTheCatalogDefault_AndKeepsItsName()
    {
        using var session = CreateSession(null);

        Assert.Multiple(() =>
        {
            Assert.That(session.LayoutName, Is.EqualTo(AtmosSolverLayoutCatalog.Default!.Name));
            Assert.That(StageNames(session), Is.EqualTo(AtmosSolverLayoutCatalog.Default.Stages));
        });

        session.CloseProject();
        Assert.That(session.LayoutName, Is.Null);
    }

    [Test]
    public void AnUnknownLayout_FailsCreation_NamesTheLayout_AndKeepsTheOpenProject()
    {
        using var session = CreateSession(NumosLayouts.Legacy.Name);
        var world = session.World;

        Assert.Multiple(() =>
        {
            Assert.That(
                () => session.CreateProject(new WorkbenchProjectOptions("Bad", 4, 4, 1, Layout: "no-such-layout")),
                Throws.ArgumentException.With.Message.Contains("no-such-layout"));

            Assert.That(session.World, Is.SameAs(world));
            Assert.That(session.LayoutName, Is.EqualTo(NumosLayouts.Legacy.Name));
        });
    }

    [Test]
    public void ResetSolvers_WithAnUnknownName_Throws_AndKeepsTheStages()
    {
        using var session = CreateSession(NumosLayouts.Euler.Name);
        session.SetSolverEnabled(NumosStages.GasReactions, false);
        var before = session.GetSolverSteps().ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(
                () => session.ResetSolvers("no-such-layout"),
                Throws.ArgumentException.With.Message.Contains("no-such-layout"));

            Assert.That(session.GetSolverSteps(), Is.EqualTo(before));
        });
    }

    [Test]
    public void ResetSolvers_WithoutAName_InstallsTheProjectLayout_NotTheModelThePipelineRuns()
    {
        using var session = CreateSession(NumosLayouts.Euler.Name);
        session.TryApplyTransportPreset(NumosLayouts.Legacy.Name, out _);

        var reset = session.ResetSolvers();
        Assert.That(StageNames(session), Is.EqualTo(NumosLayouts.Euler.Stages));
        Assert.That(reset.Message, Does.StartWith("Restored the solver pipeline defaults for 'euler'.")
            .And.Contain("Removed 'advection'.").And.Contain("Added 'euler-flow'"));

        session.ResetSolvers(NumosLayouts.Legacy.Name);
        Assert.That(StageNames(session), Is.EqualTo(NumosLayouts.Legacy.Stages));
    }

    /// <summary>
    ///     When the catalog no longer holds the project's layout, the reset reads the transport model from the stages.
    ///     It takes the default when the stages run neither model. A catalog restore is the only way to remove a
    ///     layout, so the test removes it with one.
    /// </summary>
    [Test]
    public void ResetSolvers_WithAnUnregisteredProjectLayout_FallsBackToTheDetectedModel_ThenTheDefault()
    {
        using var detected = new WorkbenchSession();
        using var fallback = new WorkbenchSession();
        using (new AtmosSolverLayoutCatalogScope())
        {
            AtmosSolverLayoutCatalog.Register(ModLayout);
            detected.CreateProject(Options(ModLayout.Name));
            fallback.CreateProject(Options(ModLayout.Name));
            detected.TryApplyTransportPreset(NumosLayouts.Legacy.Name, out _);
        }

        detected.ResetSolvers();
        fallback.ResetSolvers();

        Assert.Multiple(() =>
        {
            Assert.That(StageNames(detected), Is.EqualTo(NumosLayouts.Legacy.Stages));
            Assert.That(StageNames(fallback), Is.EqualTo(AtmosSolverLayoutCatalog.Default!.Stages));
        });
    }
}
