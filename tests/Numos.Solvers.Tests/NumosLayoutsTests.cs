using System.Reflection;
using Numos.API;
using Numos.CoreSim;

namespace Numos.Solvers.Tests;

/// <summary>
///     <see cref="NumosStages" /> and <see cref="NumosLayouts" /> are the one list of the <c>Numos.Solvers</c> stages
///     and layouts. These tests fail when a stage exists in the public names, the solver catalog, or a layout without
///     the others. They also fail when a preset changes the stage order that existing worlds and archives use.
/// </summary>
[TestFixture]
public sealed class NumosLayoutsTests
{
    private static IEnumerable<string> PublicNames()
    {
        return typeof(NumosStages)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field is { IsLiteral: true } && field.FieldType == typeof(string))
            .Select(static field => (string)field.GetRawConstantValue()!);
    }

    // Every stage name in an order that a world accepts: the legacy layout with euler-flow first.
    private static string[] AllStages()
    {
        return [NumosStages.EulerFlow, .. NumosLayouts.Legacy.Stages];
    }

    [Test]
    public void EveryPublicName_IsInALayout_AndEveryLayoutStageHasAPublicName()
    {
        string[] names = PublicNames().ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.Unique);
            Assert.That(AllStages(), Is.Unique);
            Assert.That(AllStages(), Is.EquivalentTo(names));
            Assert.That(NumosLayouts.Euler.Stages.Union(NumosLayouts.Legacy.Stages), Is.EquivalentTo(names));
        });
    }

    [Test]
    public void EveryStage_HasACatalogSolverWithARate()
    {
        Assert.Multiple(() =>
        {
            foreach (string name in AllStages())
            {
                Assert.That(AtmosSolverCatalog.TryGet(name, out AtmosSolverDescriptor? descriptor), Is.True, name);
                Assert.That(descriptor!.RunsPerSecond, Is.Positive, name);
                Assert.That(descriptor.Interval, Is.Zero, name);
                Assert.That(descriptor.Description, Is.Not.Null.And.Not.Empty, name);
            }
        });
    }

    /// <summary>
    ///     A world checkpoint stores the full type name of the solver of each catalog stage, and a restore accepts only
    ///     the same name. After you rename or move a class, Numos cannot load an archive that you saved before.
    /// </summary>
    [Test]
    public void EveryStage_KeepsTheSolverTypeNameThatArchivesStore()
    {
        var pinned = new Dictionary<string, string>
        {
            [NumosStages.EulerFlow] = "Numos.Solvers.Euler.EulerFlowStage",
            [NumosStages.Advection] = "Numos.Solvers.Legacy.AdvectionSolver",
            [NumosStages.VacuumCleanup] = "Numos.Solvers.VacuumCleanupSolver",
            [NumosStages.ExplicitGasTransport] = "Numos.Solvers.ExplicitGasTransportSolver",
            [NumosStages.BoundaryFlow] = "Numos.Solvers.Legacy.BoundaryFlowSolver",
            [NumosStages.Thermodynamics] = "Numos.Solvers.ThermodynamicsSolver",
            [NumosStages.ExplicitThermalTransport] = "Numos.Solvers.ExplicitThermalTransportSolver",
            [NumosStages.ThermalBoundary] = "Numos.Solvers.ThermalBoundarySolver",
            [NumosStages.GasReactions] = "Numos.Solvers.GasReactions.ReactionSolver",
        };

        Assert.Multiple(() =>
        {
            Assert.That(pinned.Keys, Is.EquivalentTo(AllStages()));
            foreach (string name in AllStages())
            {
                Assert.That(AtmosSolverCatalog.TryGet(name, out AtmosSolverDescriptor? descriptor), Is.True, name);
                Assert.That(
                    descriptor!.SolverType.FullName,
                    Is.EqualTo(pinned.GetValueOrDefault(name)),
                    $"Stage '{name}' changed its solver type name. Archives store that name, so renaming or moving " +
                    "a solver class is an archive format change.");
            }
        });
    }

    /// <summary>
    ///     Each consumer that reads a producer's batch on the same tick names the producer. Thus tools can warn when a
    ///     layout gives the pair different intervals.
    /// </summary>
    [Test]
    public void TheBoundaryStages_ShareTheIntervalOfTheirProducer()
    {
        var shared = AllStages()
            .Select(static name => (name, AtmosSolverCatalog.TryGet(name, out var d) ? d.SharesIntervalWith : null))
            .Where(static pair => pair.Item2 is not null)
            .ToArray();

        Assert.That(
            shared,
            Is.EqualTo(
                new[]
                {
                    (NumosStages.BoundaryFlow, (string?)NumosStages.Advection),
                    (NumosStages.ThermalBoundary, (string?)NumosStages.Thermodynamics)
                }));
    }

    /// <summary>
    ///     The presets fix the stage order of every new world. Thus a change here changes the simulated state of every
    ///     host that relies on the defaults.
    /// </summary>
    [Test]
    public void ThePresets_HaveTheirExactStageOrder()
    {
        Assert.Multiple(() =>
        {
            Assert.That(NumosLayouts.Euler.Name, Is.EqualTo("euler"));
            Assert.That(
                NumosLayouts.Euler.Stages,
                Is.EqualTo(
                    new[]
                    {
                        "euler-flow", "vacuum-cleanup", "explicit-gas-transport", "thermodynamics",
                        "explicit-thermal-transport", "thermal-boundary", "gas-reactions"
                    }));

            Assert.That(NumosLayouts.Legacy.Name, Is.EqualTo("legacy"));
            Assert.That(
                NumosLayouts.Legacy.Stages,
                Is.EqualTo(
                    new[]
                    {
                        "advection", "vacuum-cleanup", "explicit-gas-transport", "boundary-flow", "thermodynamics",
                        "explicit-thermal-transport", "thermal-boundary", "gas-reactions"
                    }));
        });
    }

    [Test]
    public void TheModuleInitializer_RegistersBothPresets_WithEulerAsTheDefault()
    {
        Assert.Multiple(() =>
        {
            Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(NumosLayouts.Euler));
            Assert.That(AtmosSolverLayoutCatalog.TryGet("euler", out var euler) ? euler : null, Is.SameAs(NumosLayouts.Euler));
            Assert.That(AtmosSolverLayoutCatalog.TryGet("legacy", out var legacy) ? legacy : null, Is.SameAs(NumosLayouts.Legacy));
        });
    }

    [Test]
    public void Get_RejectsAnUndefinedModel()
    {
        Assert.That(() => NumosLayouts.Get((AtmosTransportModel)42), Throws.TypeOf<ArgumentOutOfRangeException>());
    }

    [Test]
    public void AWorld_CanInstallEveryStage_WithItsDefaultInterval()
    {
        using var world = new AtmosWorld(new AtmosConfig());
        world.Solvers.SetLayout(
            AllStages()
                .Select(static name => new AtmosWorldSolverLayoutEntry(name, false))
                .ToArray());

        var steps = world.Solvers.Steps;
        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(static step => step.Name), Is.EqualTo(AllStages()));
            foreach (var step in steps)
            {
                Assert.That(step.Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog), step.Name);
                Assert.That(
                    AtmosSolverCatalog.TryGet(step.Name, out AtmosSolverDescriptor? descriptor),
                    Is.True,
                    step.Name);

                Assert.That(
                    step.Interval,
                    Is.EqualTo(Math.Max(1, world.TickRate / descriptor!.RunsPerSecond)),
                    step.Name);
            }
        });
    }
}