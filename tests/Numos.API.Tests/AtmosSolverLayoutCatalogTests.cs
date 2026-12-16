using Numos.CoreSim;
using Numos.Solvers;

namespace Numos.API.Tests;

/// <summary>
///     The layout catalog is process-wide and never forgets an entry, so each test registers layouts under its own
///     <c>numos-api-tests/</c> name.
/// </summary>
[TestFixture]
public sealed class AtmosSolverLayoutCatalogTests
{
    private static readonly AtmosSolverLayout ThermalOnly = new(
        "numos-api-tests/thermal-only",
        [NumosStages.Thermodynamics, NumosStages.ThermalBoundary]);

    private static readonly AtmosSolverLayout Preferred = new(
        "numos-api-tests/placement-preferred",
        ["numos-api-tests/p-a", "numos-api-tests/p-x", "numos-api-tests/p-b"]);

    private static readonly AtmosSolverLayout ReactionsFirst = new(
        "numos-api-tests/placement-reactions-first",
        [NumosStages.GasReactions, NumosStages.Thermodynamics]);

    /// <summary>
    ///     Registered by the test, never the default, so it decides only after the preferred and default layouts.
    /// </summary>
    private static readonly AtmosSolverLayout Other = new(
        "numos-api-tests/placement-other",
        ["numos-api-tests/o-a", "numos-api-tests/o-x", "numos-api-tests/o-b"]);

    private static readonly TestCaseData[] PlacementCases =
    [
        new TestCaseData(new[] { "q", "numos-api-tests/p-a", "numos-api-tests/p-b" }, "numos-api-tests/p-x", Preferred, 2)
            .SetName("Preferred_AfterTheNearestEarlierStage"),
        new TestCaseData(new[] { "numos-api-tests/p-b" }, "numos-api-tests/p-x", Preferred, 0)
            .SetName("Preferred_BeforeTheNearestLaterStage"),
        new TestCaseData(
                new[] { NumosStages.EulerFlow, NumosStages.GasReactions, NumosStages.ExplicitGasTransport },
                NumosStages.Thermodynamics,
                ReactionsFirst,
                2)
            .SetName("Preferred_WinsOverTheDefault"),
        new TestCaseData(
                new[] { NumosStages.EulerFlow, NumosStages.GasReactions, NumosStages.ExplicitGasTransport },
                NumosStages.Thermodynamics,
                null,
                3)
            .SetName("Default_WithoutAPreferredLayout"),
        new TestCaseData(
                new[] { NumosStages.EulerFlow, NumosStages.ExplicitGasTransport, NumosStages.GasReactions },
                NumosStages.Thermodynamics,
                Preferred,
                2)
            .SetName("Default_WhenThePreferredLayoutDoesNotListTheStage"),
        new TestCaseData(new[] { "numos-api-tests/o-b", "numos-api-tests/o-a" }, "numos-api-tests/o-x", null, 2)
            .SetName("OtherLayout_WhenNeitherListsTheStage"),
        new TestCaseData(new[] { "q", "r" }, "numos-api-tests/unlisted", Preferred, 2)
            .SetName("NoLayout_GoesLast"),
        new TestCaseData(new[] { "q", "r" }, "numos-api-tests/o-x", null, 2)
            .SetName("NothingOfTheLayoutPresent_GoesLast"),
        new TestCaseData(Array.Empty<string>(), NumosStages.Thermodynamics, null, 0)
            .SetName("EmptyList_GoesFirst"),
    ];

    [TestCaseSource(nameof(PlacementCases))]
    public void GetInsertionIndex_TriesPreferredThenDefaultThenOtherLayouts(
        string[] stages,
        string name,
        AtmosSolverLayout? preferred,
        int expected)
    {
        AtmosSolverLayoutCatalog.Register(Other);

        Assert.That(AtmosSolverLayoutCatalog.GetInsertionIndex(stages, name, preferred), Is.EqualTo(expected));
    }

    [Test]
    public void Layout_RejectsBadNamesAndStageLists()
    {
        Assert.Multiple(() =>
        {
            Assert.That(() => new AtmosSolverLayout(" ", ["a"]), Throws.ArgumentException);
            Assert.That(() => new AtmosSolverLayout("x", null!), Throws.ArgumentNullException);
            Assert.That(() => new AtmosSolverLayout("x", []), Throws.ArgumentException);
            Assert.That(() => new AtmosSolverLayout("x", ["a", " "]), Throws.ArgumentException);
            Assert.That(
                () => new AtmosSolverLayout("x", ["a", "b", "a"]),
                Throws.ArgumentException.With.Message.Contains("'a' twice"));
        });
    }

    [Test]
    public void Layout_KeepsACopyOfItsStages()
    {
        var stages = new List<string> { "a", "b" };
        var layout = new AtmosSolverLayout("x", stages);
        stages.Add("c");

        Assert.That(layout.Stages, Is.EqualTo(new[] { "a", "b" }));
    }

    [Test]
    public void Register_IsANoOpForTheSameLayout_AndRejectsOtherStagesUnderATakenName()
    {
        AtmosSolverLayoutCatalog.Register(ThermalOnly);
        AtmosSolverLayoutCatalog.Register(new AtmosSolverLayout(ThermalOnly.Name, ThermalOnly.Stages));
        var other = new AtmosSolverLayout(ThermalOnly.Name, [NumosStages.Thermodynamics]);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => AtmosSolverLayoutCatalog.Register(other),
                Throws.InvalidOperationException.With.Message.Contains(ThermalOnly.Name));

            Assert.That(AtmosSolverLayoutCatalog.TryGet(ThermalOnly.Name, out var found) ? found : null, Is.SameAs(ThermalOnly));
            Assert.That(AtmosSolverLayoutCatalog.Names, Contains.Item(ThermalOnly.Name));
            Assert.That(AtmosSolverLayoutCatalog.Names, Is.Ordered.Using((IComparer<string>)StringComparer.Ordinal));
        });
    }

    /// <summary>
    ///     <c>Numos.Solvers</c> registers <c>euler</c> as the default when this assembly loads. A second default is
    ///     rejected without registering the layout, and registering the default again changes nothing.
    /// </summary>
    [Test]
    public void Register_AllowsOneDefault()
    {
        var second = new AtmosSolverLayout("numos-api-tests/second-default", [NumosStages.Thermodynamics]);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => AtmosSolverLayoutCatalog.Register(second, isDefault: true),
                Throws.InvalidOperationException.With.Message.Contains("euler").And.Message.Contains(second.Name));

            Assert.That(AtmosSolverLayoutCatalog.TryGet(second.Name, out _), Is.False);
            Assert.That(
                () => AtmosSolverLayoutCatalog.Register(new AtmosSolverLayout("euler", NumosLayouts.Euler.Stages), true),
                Throws.Nothing);

            Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(NumosLayouts.Euler));
        });
    }

    [Test]
    public void ATestAssemblyLayout_CreatesAWorld_AndSetLayoutAndResetToLayoutInstallIt()
    {
        AtmosSolverLayoutCatalog.Register(ThermalOnly);

        using var world = new AtmosWorld(new AtmosConfig(), ThermalOnly);
        var created = world.Solvers.Steps.Select(static step => step.Name).ToArray();

        world.Solvers.ResetToDefaults();
        var defaults = world.Solvers.Steps.Select(static step => step.Name).ToArray();

        world.Solvers.SetLayout(
            ThermalOnly.Stages
                .Select(static name => new AtmosWorldSolverLayoutEntry(name, true))
                .ToArray());

        var set = world.Solvers.Steps.Select(static step => step.Name).ToArray();

        world.Solvers.ResetToLayout(NumosLayouts.Legacy);
        world.Solvers.ResetToLayout(ThermalOnly);
        var reset = world.Solvers.Steps.Select(static step => step.Name).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(created, Is.EqualTo(ThermalOnly.Stages));
            Assert.That(defaults, Is.EqualTo(NumosLayouts.Euler.Stages));
            Assert.That(set, Is.EqualTo(ThermalOnly.Stages));
            Assert.That(reset, Is.EqualTo(ThermalOnly.Stages));
        });
    }

    [Test]
    public void ALayoutWithAStageThatNoSolverImplements_IsRejectedByName()
    {
        var unknown = new AtmosSolverLayout("numos-api-tests/unknown", [NumosStages.Thermodynamics, "numos-api-tests/none"]);
        using var world = new AtmosWorld();
        var before = world.Solvers.Steps;

        Assert.Multiple(() =>
        {
            Assert.That(
                () => new AtmosWorld(new AtmosConfig(), unknown),
                Throws.InvalidOperationException
                    .With.Message.Contains("'numos-api-tests/none'")
                    .And.Message.Contains("'numos-api-tests/unknown'"));

            Assert.That(() => world.Solvers.ResetToLayout(unknown), Throws.InvalidOperationException);
            Assert.That(world.Solvers.Steps, Is.EqualTo(before));
        });
    }
}