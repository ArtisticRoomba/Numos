using Numos.API;
using Numos.CoreSim;
using Numos.Testing;

namespace Numos.Solvers.Tests;

/// <summary>
///     The layout catalog is process-wide, so each test that changes it does so inside an
///     <see cref="AtmosSolverLayoutCatalogScope" />. The fixture also does not run at the same time as a different
///     fixture.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DefaultLayoutTests
{
    private static readonly AtmosSolverLayout HostLayout = new(
        "numos-solvers-tests/host-default",
        [NumosStages.Thermodynamics, NumosStages.ThermalBoundary]);

    /// <summary>
    ///     The <c>Numos.Solvers</c> module initializer always registered <c>euler</c> with <c>isDefault: true</c>, so a
    ///     host default registered before the assembly loaded made the initializer throw.
    /// </summary>
    [Test]
    public void AHostDefaultRegisteredBeforeNumos_StaysTheDefault()
    {
        using (new AtmosSolverLayoutCatalogScope(clearDefault: true))
        {
            AtmosSolverLayoutCatalog.Register(HostLayout, isDefault: true);

            Assert.That(NumosLayouts.RegisterLayouts, Throws.Nothing);
            Assert.Multiple(() =>
            {
                Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(HostLayout));
                Assert.That(AtmosSolverLayoutCatalog.TryGet("euler", out var euler) ? euler : null, Is.SameAs(NumosLayouts.Euler));
            });
        }
    }

    [Test]
    public void AHostDefaultRegisteredAfterNumos_Throws_AndNamesSetDefault()
    {
        using (new AtmosSolverLayoutCatalogScope())
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    () => AtmosSolverLayoutCatalog.Register(HostLayout, isDefault: true),
                    Throws.InvalidOperationException.With.Message.Contains(nameof(AtmosSolverLayoutCatalog.SetDefault)));

                Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(NumosLayouts.Euler));
            });
        }
    }

    [Test]
    public void SetDefault_ReplacesTheDefault_ForNewWorlds()
    {
        using (new AtmosSolverLayoutCatalogScope())
        {
            AtmosSolverLayoutCatalog.Register(HostLayout);
            AtmosSolverLayoutCatalog.SetDefault(HostLayout.Name);
            using var world = new AtmosWorld(new AtmosConfig());

            Assert.Multiple(() =>
            {
                Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(HostLayout));
                Assert.That(world.Solvers.Steps.Select(static step => step.Name), Is.EqualTo(HostLayout.Stages));
                Assert.That(NumosLayouts.RegisterLayouts, Throws.Nothing);
                Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(HostLayout), "a later Numos registration keeps it");
            });
        }

        Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(NumosLayouts.Euler));
    }

    [Test]
    public void SetDefault_OfAnUnknownName_Throws_AndKeepsTheDefault()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                () => AtmosSolverLayoutCatalog.SetDefault("numos-solvers-tests/missing"),
                Throws.TypeOf<KeyNotFoundException>().With.Message.Contains("numos-solvers-tests/missing"));

            Assert.That(() => AtmosSolverLayoutCatalog.SetDefault(null!), Throws.ArgumentNullException);
            Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(NumosLayouts.Euler));
        });
    }

    /// <summary>
    ///     A null configuration is the first argument error, whether or not a default layout exists.
    /// </summary>
    [Test]
    public void ANullConfig_IsReportedBeforeTheDefaultLayoutLookup()
    {
        using (new AtmosSolverLayoutCatalogScope(clearDefault: true))
        {
            Assert.Multiple(() =>
            {
                Assert.That(() => new AtmosWorld(null!), Throws.ArgumentNullException);
                Assert.That(() => new AtmosSimulation(null!), Throws.ArgumentNullException);
                Assert.That(
                    () => new AtmosSimulation(new AtmosConfig(), chunkWidth: 0),
                    Throws.TypeOf<ArgumentOutOfRangeException>(),
                    "chunk dimensions are checked before the default layout");

                Assert.That(() => new AtmosWorld(new AtmosConfig()), Throws.InvalidOperationException);
            });
        }
    }

    /// <summary>
    ///     An invalid tick rate is an argument error even when no default layout exists, so the constructor checks it
    ///     before it asks for the default.
    /// </summary>
    [Test]
    public void AnInvalidTickRate_IsReportedBeforeTheDefaultLayoutLookup()
    {
        using (new AtmosSolverLayoutCatalogScope(clearDefault: true))
        {
            Assert.That(
                () => new AtmosSimulation(new AtmosConfig(), tickRate: 30),
                Throws.TypeOf<ArgumentOutOfRangeException>().With.Property("ParamName").EqualTo("tickRate"));

            Assert.That(() => new AtmosSimulation(new AtmosConfig()), Throws.InvalidOperationException);
        }
    }
}