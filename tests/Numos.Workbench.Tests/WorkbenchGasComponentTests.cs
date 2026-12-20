using System.Globalization;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.Workbench.Tests;

/// <summary>
///     The session's config copies keep gas components that no tool form edits.
/// </summary>
[TestFixture]
public sealed partial class WorkbenchGasComponentTests
{
    [Test]
    public void RejectedChange_RestoresTheComponents()
    {
        using var session = CombustionFixture.CreateSession();
        session.ApplyConfigChange(c => c.GasRegistry.SetComponent(1, new Marker { Value = 1f }), "mark oxygen");

        // The fixture's combustion reaction uses hydrogen, so the world rejects a change that removes hydrogen.
        Assert.Throws<ConfigurationRejectedException>(() => session.ApplyConfigChange(
            c =>
            {
                c.GasRegistry.SetComponent(2, new Marker { Value = 2f });
                c.GasRegistry.RemoveAt(0);
            },
            "remove hydrogen"));

        Assert.Multiple(() =>
        {
            Assert.That(session.Config!.GasRegistry.TryGetComponent(1, out Marker kept) ? kept.Value : 0f, Is.EqualTo(1f));
            Assert.That(session.Config.GasRegistry.TryGetComponent(2, out Marker _), Is.False);
        });
    }

    [Test]
    public void SyncConfigFromWorld_KeepsTheComponents()
    {
        using var session = CreateSession();
        session.ApplyConfigChange(c => c.GasRegistry.SetComponent(1, new Marker { Value = 3f }), "mark oxygen");
        session.Config!.GasRegistry.RemoveComponent<Marker>(1);

        session.SyncConfigFromWorld();

        Assert.That(session.Config.GasRegistry.TryGetComponent(1, out Marker synced) ? synced.Value : 0f, Is.EqualTo(3f));
    }

    private static readonly GasComponentEntry[] OutOfRangeComponents =
    [
        GasComponentEntry.Create(new GasTransportProperties { DiffusionCoefficient = -1f }),
        GasComponentEntry.Create(new GasTransportProperties { DiffusionCoefficient = float.NaN }),
        GasComponentEntry.Create(new GasTransportProperties { DiffusionCoefficient = float.PositiveInfinity }),
        GasComponentEntry.Create(new GasPhaseChange { BoilingPoint = -1f }),
        GasComponentEntry.Create(new GasPhaseChange { BoilingPoint = float.NaN }),
        GasComponentEntry.Create(new GasPhaseChange { MolarEnthalpyOfVaporization = float.PositiveInfinity }),
        GasComponentEntry.Create(new GasPhaseChange { MolarEnthalpyOfVaporization = float.NegativeInfinity }),
    ];

    [TestCaseSource(nameof(OutOfRangeComponents))]
    public void AddGas_RejectsAComponentMemberOutsideItsRange(GasComponentEntry component)
    {
        using var session = CreateSession();
        int count = session.Config!.GasRegistry.Count;

        var exception = Assert.Throws<ArgumentException>(() =>
            session.AddGas(new GasProperties { Name = "Argon" }, [component]));

        Assert.That(exception!.Message, Does.Contain(component.Key));
        Assert.That(session.Config.GasRegistry.Count, Is.EqualTo(count));
    }

    [Test]
    public void AddGas_TakesZeroAndAComponentWithoutARange()
    {
        using var session = CreateSession();
        int gasId = session.AddGas(
            new GasProperties { Name = "Argon" },
            [
                GasComponentEntry.Create(new GasTransportProperties()),
                GasComponentEntry.Create(new GasPhaseChange()),
                GasComponentEntry.Create(new Marker { Value = -5f })
            ]);

        Assert.That(session.Config!.GasRegistry.TryGetComponent(gasId, out Marker marker) ? marker.Value : 0f, Is.EqualTo(-5f));
    }

    [Test]
    public void AddGasComponent_StartsFromTheToolDefault()
    {
        using var session = CreateSession();
        int gasId = session.AddGas(new GasProperties { Name = "Argon" });

        var added = session.AddGasComponent(gasId, GasTransportProperties.ComponentKey);
        var form = NumosToolDefaults.CreateNewGasComponents()
            .Single(entry => entry.Key == GasTransportProperties.ComponentKey);

        Assert.Multiple(() =>
        {
            Assert.That(
                added.Members.Single(member => member.Name == nameof(GasTransportProperties.DiffusionCoefficient)).Value,
                Is.EqualTo(GasTransportConfig.Default.DefaultDiffusionCoefficient));

            Assert.That(session.Config!.GasRegistry.GetComponents(gasId).Single().Value, Is.EqualTo(form.Value));
        });
    }

    [Test]
    public void DiffersFromDefault_OnlyForAChangedWritableMember()
    {
        NumosToolDefaults.EnsureRegistered();
        var config = new AtmosConfig();
        const string key = GasTransportConfig.ConfigurationKey;
        bool missing = AtmosConfigEditor.DiffersFromDefault(config, key);
        AtmosConfigEditor.SetSolverConfigurationMember(
            config,
            key,
            nameof(GasTransportConfig.BulkFlowCoefficient),
            GasTransportConfig.Default.BulkFlowCoefficient.ToString("R", CultureInfo.InvariantCulture));

        bool same = AtmosConfigEditor.DiffersFromDefault(config, key);
        AtmosConfigEditor.SetSolverConfigurationMember(config, key, nameof(GasTransportConfig.BulkFlowCoefficient), "0.5");
        bool changed = AtmosConfigEditor.DiffersFromDefault(config, key);

        Assert.Multiple(() =>
        {
            Assert.That(missing, Is.False);
            Assert.That(same, Is.False);
            Assert.That(changed, Is.True);
        });
    }

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 4, 4, 1, true, TickRate: 20));
        return session;
    }

    [GasComponent("numos-tests/workbench-marker")]
    public partial record struct Marker
    {
        [NumosSerialize]
        public float Value;
    }
}
