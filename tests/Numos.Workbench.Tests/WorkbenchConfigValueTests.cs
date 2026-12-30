using System.Globalization;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.Workbench.Tests;

/// <summary>
///     The generic configuration and gas component API edits a mod's types by key, with no type names.
/// </summary>
[TestFixture]
public sealed partial class WorkbenchConfigValueTests
{
    private const string FireKey = "numos-workbench-tests/fire";
    private const string WindKey = "numos-workbench-tests/wind";
    private const string GlowKey = "numos-workbench-tests/glow";

    [Test]
    public void AtmosConfigMembers_ShowTheAttributesAndTheRegistryAsACount()
    {
        using var session = CreateSession();
        var members = session.GetAtmosConfigMembers();
        var temperature = members.Single(member => member.Name == nameof(AtmosConfig.GlobalTemperature));
        var registry = members.Single(member => member.Name == nameof(AtmosConfig.GasRegistry));

        Assert.Multiple(() =>
        {
            Assert.That(temperature.CanWrite, Is.True);
            Assert.That(temperature.Unit, Is.EqualTo("Kelvin"));
            Assert.That(temperature.Description, Is.Not.Null.And.Not.Empty);
            Assert.That(temperature.Minimum, Is.EqualTo(0d));
            Assert.That(temperature.MinimumIsExclusive, Is.True);
            Assert.That(registry.CanWrite, Is.False);
            Assert.That(registry.ItemCount, Is.EqualTo(session.Config!.GasRegistry.Count));
        });
    }

    /// <summary>
    ///     Each editable member reaches the world. The session copies <see cref="AtmosConfig" /> scalars by name, so a
    ///     member missing from that copy fails here.
    /// </summary>
    [Test]
    public void SetAtmosConfigMember_AppliesEveryEditableMember()
    {
        using var session = CreateSession();
        foreach (var member in session.GetAtmosConfigMembers().Where(member => member.CanWrite))
        {
            string text = member.Value switch
            {
                float value => (value * 2f).ToString(CultureInfo.InvariantCulture),
                ulong value => (value + 1).ToString(CultureInfo.InvariantCulture),
                _ => throw new AssertionException($"No test value for {member.Name} ({member.TypeName}).")
            };

            var result = session.SetAtmosConfigMember(member.Name, text);
            var reread = session.GetAtmosConfigMembers().Single(candidate => candidate.Name == member.Name);
            Assert.That(result.Text, Is.EqualTo(text), member.Name);
            Assert.That(reread.Text, Is.EqualTo(text), member.Name);
        }

        Assert.That(session.World!.Config.RandomSeed, Is.EqualTo(new AtmosConfig().RandomSeed + 1));
    }

    [Test]
    public void SetAtmosConfigMember_KeepsTheRegistryAndTheSolverConfigurations()
    {
        using var session = CreateSession();
        session.ApplyConfigChange(c => c.GasRegistry.SetComponent(1, new Glow { Brightness = 0.5f }), "glow");
        var config = session.Config!;
        var registry = config.GasRegistry;
        int gases = registry.Count;
        var solverConfigurations = config.SolverConfigurations.ToArray();
        int operations = session.Timeline!.Operations.Count;

        session.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "310");

        Assert.Multiple(() =>
        {
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 1));
            Assert.That(session.World!.Config.GlobalTemperature, Is.EqualTo(310f));
            Assert.That(config.GasRegistry, Is.SameAs(registry));
            Assert.That(config.GasRegistry, Has.Count.EqualTo(gases));
            Assert.That(config.GasRegistry.TryGetComponent(1, out Glow glow) ? glow.Brightness : 0f, Is.EqualTo(0.5f));
            Assert.That(config.SolverConfigurations, Is.EqualTo(solverConfigurations));
            Assert.That(solverConfigurations, Is.Not.Empty, "the default project holds the reaction configuration");
            Assert.That(session.World.Config.SolverConfigurations, Has.Count.EqualTo(solverConfigurations.Length));
        });
    }

    [Test]
    public void TryApplyConfiguration_LogsTheAppliedValueAndSkipsAnUnchangedCandidate()
    {
        using var session = CreateSession();
        var world = session.World!;
        string defaultTemperature = WorkbenchStateValues.Format(world.Config.GlobalTemperature);
        session.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "275");
        int before = session.Log.Snapshot().Length;
        var candidate = new AtmosConfig(world.Config) { GlobalTemperature = -1f };

        Assert.That(session.TryApplyConfiguration(candidate, out string? error), Is.True, error);
        Assert.That(session.TryApplyConfiguration(candidate, out error), Is.True, error);

        Assert.That(session.Log.Snapshot().Skip(before).Select(static entry => entry.Message), Is.EqualTo(new[]
        {
            $"Changed 'GlobalTemperature' of the atmosphere configuration from 275 Kelvin to {defaultTemperature} Kelvin."
        }));
    }

    [Test]
    public void SetAtmosConfigMember_RejectsOutOfRangeAndReadOnlyMembers()
    {
        using var session = CreateSession();
        int operations = session.Timeline!.Operations.Count;

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                session.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "0"));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                session.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "NaN"));

            Assert.Throws<ArgumentException>(() =>
                session.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "warm"));

            Assert.Throws<InvalidOperationException>(() =>
                session.SetAtmosConfigMember(nameof(AtmosConfig.GasRegistry), "1"));

            Assert.Throws<KeyNotFoundException>(() => session.SetAtmosConfigMember("Missing", "1"));
            Assert.That(session.Config!.GlobalTemperature, Is.EqualTo(new AtmosConfig().GlobalTemperature));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
        });
    }

    [Test]
    public void SolverConfigurations_ListAModConfigurationFromItsDefault()
    {
        using var session = CreateSession();
        var fire = session.GetSolverConfigurations().Single(entry => entry.Key == FireKey);
        var spread = fire.Members.Single(member => member.Name == nameof(FireConfig.Spread));
        var fuels = fire.Members.Single(member => member.Name == nameof(FireConfig.Fuels));

        Assert.Multiple(() =>
        {
            Assert.That(fire.IsPresent, Is.False);
            Assert.That(spread.Value, Is.EqualTo(0.25f));
            Assert.That(spread.Description, Is.EqualTo("How far a fire spreads per run."));
            Assert.That(spread.Maximum, Is.EqualTo(1d));
            Assert.That(spread.MaximumIsExclusive, Is.True);
            Assert.That(fuels.CanWrite, Is.False);
            Assert.That(fuels.ItemCount, Is.EqualTo(0));
        });
    }

    [Test]
    public void SetSolverConfigurationMember_AddsTheDefaultWithTheChange()
    {
        using var session = CreateSession();
        int operations = session.Timeline!.Operations.Count;

        var result = session.SetSolverConfigurationMember(WindKey, nameof(WindConfig.Speed), "4");
        session.SetSolverConfigurationMember(WindKey, nameof(WindConfig.Gusts), "true");
        var wind = session.GetSolverConfigurations().Single(entry => entry.Key == WindKey);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value, Is.EqualTo(4f));
            Assert.That(wind.IsPresent, Is.True);
            Assert.That(wind.Members.Single(member => member.Name == nameof(WindConfig.Speed)).Value, Is.EqualTo(4f));
            Assert.That(wind.Members.Single(member => member.Name == nameof(WindConfig.Gusts)).Value, Is.EqualTo(true));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 2));
            Assert.That(
                session.World!.Config.TryGetSolverConfiguration(WindKey, out WindConfig? applied) ? applied!.Speed : 0f,
                Is.EqualTo(4f));
        });
    }

    [Test]
    public void SetSolverConfigurationMember_ChecksInclusiveAndExclusiveBounds()
    {
        using var session = CreateSession();

        session.SetSolverConfigurationMember(FireKey, nameof(FireConfig.Spread), "0");
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                session.SetSolverConfigurationMember(FireKey, nameof(FireConfig.Spread), "1"));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                session.SetSolverConfigurationMember(FireKey, nameof(FireConfig.Spread), "-0.1"));

            Assert.Throws<KeyNotFoundException>(() =>
                session.SetSolverConfigurationMember("numos-workbench-tests/missing", "Spread", "0"));
        });

        session.SetSolverConfigurationMember(FireKey, nameof(FireConfig.Spread), "0.999");
    }

    [Test]
    public void ResetSolverConfiguration_RemovesTheEntry()
    {
        using var session = CreateSession();
        session.SetSolverConfigurationMember(WindKey, nameof(WindConfig.Speed), "4");
        int operations = session.Timeline!.Operations.Count;

        bool removed = session.ResetSolverConfiguration(WindKey);
        bool again = session.ResetSolverConfiguration(WindKey);

        Assert.Multiple(() =>
        {
            Assert.That(removed, Is.True);
            Assert.That(again, Is.False);
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 1));
            Assert.That(session.Config!.SolverConfigurations.Any(entry => entry.Key == WindKey), Is.False);
            Assert.That(session.World!.Config.TryGetSolverConfiguration(WindKey, out WindConfig? _), Is.False);
        });
    }

    /// <summary>
    ///     Reset removes a configuration tools can edit in full and keeps the list of one they cannot, with its
    ///     scalars back at the default.
    /// </summary>
    [Test]
    public void ResetConfiguration_RemovesScalarConfigurationsAndKeepsLists()
    {
        using var session = CreateSession();
        session.ApplyConfigChange(c =>
        {
            c.SolverConfigurations.Add(new FireConfig { Spread = 0.5f, Fuels = [1, 2] });
            c.SolverConfigurations.Add(new WindConfig { Speed = 3f });
        });

        int before = session.Log.Snapshot().Length;
        session.ResetConfiguration();

        var fire = session.Config!.SolverConfigurations.OfType<FireConfig>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(fire.Spread, Is.EqualTo(0.25f));
            Assert.That(fire.Fuels, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(session.Config.SolverConfigurations.OfType<WindConfig>(), Is.Empty);
            Assert.That(session.Log.Snapshot().Skip(before).Select(static entry => entry.Message), Is.EqualTo(new[]
            {
                $"Changed 'Spread' of solver configuration '{FireKey}' from 0.5 to 0.25.",
                $"Reset 'Speed' of solver configuration '{WindKey}' from 3 to 1."
            }));
        });
    }

    /// <summary>
    ///     A section reset keeps the list that tools cannot edit. Removing the entry instead dropped the reaction list
    ///     of gas-reactions, so hydrogen stopped burning after a reset in the viewer.
    /// </summary>
    [Test]
    public void ResetSolverConfigurationMembers_KeepsListsAndResetsScalars()
    {
        var config = new AtmosConfig();
        config.SolverConfigurations.Add(new FireConfig { Spread = 0.5f, Fuels = [1, 2] });

        bool reset = AtmosConfigEditor.ResetSolverConfigurationMembers(config, FireKey);

        var fire = config.SolverConfigurations.OfType<FireConfig>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(reset, Is.True);
            Assert.That(fire.Spread, Is.EqualTo(0.25f));
            Assert.That(fire.Fuels, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(AtmosConfigEditor.DiffersFromDefault(config, FireKey), Is.False);
        });
    }

    [Test]
    public void ResetSolverConfigurationMembers_RemovesAFullyEditableEntry()
    {
        var config = new AtmosConfig();
        config.SolverConfigurations.Add(new WindConfig { Speed = 3f });

        bool reset = AtmosConfigEditor.ResetSolverConfigurationMembers(config, WindKey);

        Assert.Multiple(() =>
        {
            Assert.That(reset, Is.True);
            Assert.That(config.SolverConfigurations.Any(entry => entry.Key == WindKey), Is.False);
            Assert.That(AtmosConfigEditor.DiffersFromDefault(config, WindKey), Is.False);
        });
    }

    [Test]
    public void ResetSolverConfigurationMembers_ChangesNothingWithoutAnEntryOrAtTheDefaults()
    {
        var config = new AtmosConfig();
        var fire = new FireConfig { Fuels = [3] };
        config.SolverConfigurations.Add(fire);

        bool missing = AtmosConfigEditor.ResetSolverConfigurationMembers(config, WindKey);
        bool atDefaults = AtmosConfigEditor.ResetSolverConfigurationMembers(config, FireKey);

        Assert.Multiple(() =>
        {
            Assert.That(missing, Is.False);
            Assert.That(atDefaults, Is.False);
            Assert.That(config.SolverConfigurations, Has.Count.EqualTo(1));
            Assert.That(config.SolverConfigurations[0], Is.SameAs(fire));
            Assert.That(AtmosConfigEditor.DiffersFromDefault(config, WindKey), Is.False);
            Assert.That(AtmosConfigEditor.DiffersFromDefault(config, FireKey), Is.False);
        });
    }

    [Test]
    public void GasComponents_AddSetAndRemoveByKey()
    {
        using var session = CreateSession();
        session.ApplyConfigChange(c => c.GasRegistry.SetComponent(1, new Other { Value = 7 }), "other");
        int operations = session.Timeline!.Operations.Count;

        var added = session.AddGasComponent(1, GlowKey);
        var set = session.SetGasComponentMember(1, GlowKey, nameof(Glow.Brightness), "0.75");
        var listed = session.GetGasComponents(1);
        bool removed = session.RemoveGasComponent(1, GlowKey);
        bool again = session.RemoveGasComponent(1, GlowKey);

        Assert.Multiple(() =>
        {
            Assert.That(session.GetGasComponentKeys(), Does.Contain(GlowKey));
            Assert.That(AtmosConfigEditor.GetGasComponentKeys(), Does.Contain(GlowKey));
            Assert.That(added.Members.Single().Value, Is.EqualTo(0f));
            Assert.That(added.Members.Single().Description, Is.EqualTo("Light the gas gives off."));
            Assert.That(set.Value, Is.EqualTo(0.75f));
            Assert.That(listed.Single(component => component.Key == GlowKey).Members.Single().Value, Is.EqualTo(0.75f));
            Assert.That(removed, Is.True);
            Assert.That(again, Is.False);
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 3));
            Assert.That(session.Config!.GasRegistry.TryGetComponent(1, out Glow _), Is.False);
            Assert.That(session.Config.GasRegistry.TryGetComponent(1, out Other other) ? other.Value : 0, Is.EqualTo(7));
            Assert.That(session.World!.Config.GasRegistry.TryGetComponent(1, out Glow _), Is.False);
        });
    }

    [Test]
    public void GasComponents_RejectBadEdits()
    {
        using var session = CreateSession();
        session.AddGasComponent(1, GlowKey);

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => session.AddGasComponent(1, GlowKey));
            Assert.Throws<KeyNotFoundException>(() => session.AddGasComponent(1, "numos-workbench-tests/missing"));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                session.SetGasComponentMember(1, GlowKey, nameof(Glow.Brightness), "-1"));

            Assert.Throws<KeyNotFoundException>(() =>
                session.SetGasComponentMember(0, GlowKey, nameof(Glow.Brightness), "1"));

            Assert.Throws<ArgumentOutOfRangeException>(() => session.GetGasComponents(99));
        });
    }

    [Test]
    public void SolverCatalog_CarriesTheDescriptorConfigurations()
    {
        using var session = CreateSession();
        foreach (var solver in session.GetSolverCatalog())
        {
            Assert.That(AtmosSolverCatalog.TryGet(solver.Name, out var descriptor), Is.True);
            Assert.That(solver.Configurations, Is.EqualTo(descriptor!.Configurations), solver.Name);
            Assert.That(solver.Description, Is.EqualTo(descriptor.Description), solver.Name);
        }

        Assert.That(session.GetSolverCatalog().Any(solver => solver.Configurations.Count > 0), Is.True);
    }

    [Test]
    public void ApplyConfigEdits_AppliesEveryKindAsOneRecordedChange()
    {
        using var session = CreateSession();
        int operations = session.Timeline!.Operations.Count;
        int before = session.Log.Snapshot().Length;

        bool changed = session.ApplyConfigEdits(
        [
            WorkbenchConfigEdit.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "250"),
            WorkbenchConfigEdit.SetSolverConfigurationMember(WindKey, nameof(WindConfig.Speed), "4"),
            WorkbenchConfigEdit.AddGasComponent(1, GlowKey),
            WorkbenchConfigEdit.SetGasComponentMember(1, GlowKey, nameof(Glow.Brightness), "0.5")
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(changed, Is.True);
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 1));
            Assert.That(session.World!.Config.GlobalTemperature, Is.EqualTo(250f));
            Assert.That(
                session.World.Config.TryGetSolverConfiguration(WindKey, out WindConfig? wind) ? wind!.Speed : 0f,
                Is.EqualTo(4f));

            Assert.That(
                session.World.Config.GasRegistry.TryGetComponent(1, out Glow glow) ? glow.Brightness : 0f,
                Is.EqualTo(0.5f));

            Assert.That(session.ApplyConfigEdits([]), Is.False);
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations + 1));
            string gas = session.Config!.GasRegistry[1].Name;
            string[] messages = session.Log.Snapshot().Skip(before).Select(static entry => entry.Message).ToArray();
            Assert.That(messages, Has.Length.EqualTo(3));
            Assert.That(messages, Does.Contain($"Changed 'Speed' of solver configuration '{WindKey}' from 1 to 4."));
            Assert.That(messages, Does.Contain($"Added gas component '{GlowKey}' on gas '{gas}' (ID 1) with 'Brightness' = 0.5."));
        });
    }

    /// <summary>
    ///     A bad edit late in the list leaves the configuration and the timeline as they were. Thus the edits before it
    ///     do not get to the world on their own.
    /// </summary>
    [Test]
    public void ApplyConfigEdits_FailedEditAppliesNothing()
    {
        using var session = CreateSession();
        float temperature = session.Config!.GlobalTemperature;
        int operations = session.Timeline!.Operations.Count;

        Assert.Throws<ArgumentOutOfRangeException>(() => session.ApplyConfigEdits(
        [
            WorkbenchConfigEdit.SetAtmosConfigMember(nameof(AtmosConfig.GlobalTemperature), "250"),
            WorkbenchConfigEdit.RemoveGasComponent(1, GlowKey),
            WorkbenchConfigEdit.SetSolverConfigurationMember(FireKey, nameof(FireConfig.Spread), "2")
        ]));

        Assert.Multiple(() =>
        {
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
            Assert.That(session.Config.GlobalTemperature, Is.EqualTo(temperature));
            Assert.That(session.World!.Config.GlobalTemperature, Is.EqualTo(temperature));
            Assert.That(session.Config.SolverConfigurations.Any(entry => entry.Key == FireKey), Is.False);
        });
    }

    [Test]
    public void ApplyConfigEdits_RollsBackWhenTheTargetLacksTheParsedMember()
    {
        using var session = CreateSession();
        float temperature = session.Config!.GlobalTemperature;
        int operations = session.Timeline!.Operations.Count;
        var descriptor = NumosState.StateMembers<AtmosConfig>()
            .Single(static member => member.Name == nameof(AtmosConfig.GlobalTemperature));
        Assert.That(WorkbenchStateValues.CheckValue(descriptor, "250", out var parsed, out _),
            Is.EqualTo(WorkbenchValueError.None));

        Assert.Throws<ArgumentException>(() => session.ApplyConfigEdits(
        [
            WorkbenchConfigEdit.SetAtmosConfigMember(parsed),
            WorkbenchConfigEdit.AddGasComponent(1, GlowKey),
            WorkbenchConfigEdit.SetGasComponentMember(1, GlowKey, parsed)
        ]));

        Assert.Multiple(() =>
        {
            Assert.That(session.Config.GlobalTemperature, Is.EqualTo(temperature));
            Assert.That(session.Config.GasRegistry.TryGetComponent(1, out Glow _), Is.False);
            Assert.That(session.World!.Config.GlobalTemperature, Is.EqualTo(temperature));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
        });
    }

    /// <summary>
    ///     The editor works on a configuration that no world holds, the way a front end edits a draft.
    /// </summary>
    [Test]
    public void AtmosConfigEditor_EditsADetachedConfigInPlace()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "Neon", MolarHeatCapacityAtConstantVolume = 12.5f });
        config.SolverConfigurations.Add(new FireConfig { Fuels = [3] });
        var registry = config.GasRegistry;

        AtmosConfigEditor.SetAtmosConfigMember(config, nameof(AtmosConfig.VoxelVolume), "0.5");
        AtmosConfigEditor.SetSolverConfigurationMember(config, FireKey, nameof(FireConfig.Spread), "0.75");
        AtmosConfigEditor.AddGasComponent(config, 0, GlowKey);
        var brightness = AtmosConfigEditor.SetGasComponentMember(config, 0, GlowKey, nameof(Glow.Brightness), "2");
        var draft = AtmosConfigEditor.GetSolverConfigurations(config).Single(entry => entry.Key == FireKey);

        Assert.Throws<KeyNotFoundException>(() => AtmosConfigEditor.Apply(
            config,
            [
                WorkbenchConfigEdit.SetAtmosConfigMember(nameof(AtmosConfig.VoxelVolume), "4"),
                WorkbenchConfigEdit.RemoveGasComponent(0, GlowKey),
                WorkbenchConfigEdit.SetAtmosConfigMember("NoSuchMember", "1")
            ]));

        var fire = config.SolverConfigurations.OfType<FireConfig>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(config.VoxelVolume, Is.EqualTo(0.5f));
            Assert.That(config.GasRegistry, Is.Not.SameAs(registry));
            Assert.That(config.GasRegistry.Count, Is.EqualTo(1));
            Assert.That(config.GasRegistry.TryGetComponent(0, out Glow glow) ? glow.Brightness : 0f, Is.EqualTo(2f));
            Assert.That(brightness.Value, Is.EqualTo(2f));
            Assert.That(fire.Spread, Is.EqualTo(0.75f));
            Assert.That(fire.Fuels, Is.EqualTo(new[] { 3 }));
            Assert.That(draft.IsPresent, Is.True);
        });
    }

    [Test]
    public void ParsedSolverEdit_UsesTheRegisteredMemberWhenDescriptorsAreRecreated()
    {
        SolverConfigurationTypes.RegisterDefault<FreshConfig>();
        var config = new AtmosConfig();
        config.SolverConfigurations.Add(new FreshConfig(1f));
        var member = NumosState.StateMembers<FreshConfig>().Single();
        Assert.That(NumosState.StateMembers<FreshConfig>().Single(), Is.Not.SameAs(member));

        var parsed = WorkbenchSession.ParseValue(member, "2.5");
        AtmosConfigEditor.Apply(config, [WorkbenchConfigEdit.SetSolverConfigurationMember(FreshConfig.ConfigKey, parsed)]);

        Assert.That(config.SolverConfigurations.OfType<FreshConfig>().Single().Rate, Is.EqualTo(2.5f));
    }

    [Test]
    public void ParsedGasEdit_UsesTheHeldComponentsDescriptorAndRange()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "Neon" });
        config.GasRegistry.SetComponent(0, new Glow { Brightness = 1f });
        const string memberName = nameof(Glow.Brightness);
        var detachedMember = new AtmosStateMember(
            memberName, memberName, typeof(float), static value => ((Glow)value).Brightness,
            withValue: static (_, _) => throw new AssertionException("The copy must use the held component's descriptor."));

        var parsed = WorkbenchSession.ParseValue(detachedMember, "2.5");
        AtmosConfigEditor.Apply(config, [WorkbenchConfigEdit.SetGasComponentMember(0, GlowKey, parsed)]);
        var outOfRange = WorkbenchSession.ParseValue(detachedMember, "-1");
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AtmosConfigEditor.Apply(config, [WorkbenchConfigEdit.SetGasComponentMember(0, GlowKey, outOfRange)]));
        var integerMember = new AtmosStateMember(memberName, memberName, typeof(int), static _ => 0);
        var wrongType = WorkbenchSession.ParseValue(integerMember, "2");
        Assert.Throws<ArgumentException>(() =>
            AtmosConfigEditor.Apply(config, [WorkbenchConfigEdit.SetGasComponentMember(0, GlowKey, wrongType)]));

        Assert.That(config.GasRegistry.TryGetComponent(0, out Glow glow) ? glow.Brightness : 0f, Is.EqualTo(2.5f));
    }

    private sealed record FreshConfig(float Rate) : IAtmosSolverConfiguration, INumosState<FreshConfig>
    {
        internal const string ConfigKey = "numos-workbench-tests/fresh-descriptors";

        public string Key => ConfigKey;
        public static string StateKey => ConfigKey;
        public static ulong SchemaFingerprint => 1;

        public static IReadOnlyList<AtmosStateMember> StateMembers =>
        [
            new AtmosStateMember(nameof(Rate), nameof(Rate), typeof(float), static instance => ((FreshConfig)instance).Rate,
                withValue: static (instance, value) => ((FreshConfig)instance) with { Rate = (float)value! })
        ];

        public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry) => this;
        public bool SemanticallyEquals(IAtmosSolverConfiguration other) => other is FreshConfig config && StateEquals(this, config);
        public ulong ComputeStateHash() => BitConverter.SingleToUInt32Bits(Rate);

        public static bool StateEquals(FreshConfig left, FreshConfig right) => CompareState(left, right) == 0;
        public static int CompareState(FreshConfig left, FreshConfig right) => left.ComputeStateHash().CompareTo(right.ComputeStateHash());

        public void WriteState<TSink>(ref TSink sink) where TSink : struct, IStateSink => WriteState(ref sink, this);
        public static void WriteState<TSink>(ref TSink sink, FreshConfig value) where TSink : struct, IStateSink => sink.WriteSingle(value.Rate);
        public static FreshConfig ReadState(ref StateReader reader, IGasRegistry? gases) => new(reader.ReadSingle());
    }

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 4, 4, 1, true, TickRate: 20));
        return session;
    }

    public sealed partial class FireConfig : IAtmosSolverConfiguration
    {
        [NumosSerialize]
        [System.ComponentModel.Description("How far a fire spreads per run.")]
        [System.ComponentModel.DataAnnotations.Range(0, 1, MaximumIsExclusive = true)]
        public float Spread { get; init; } = 0.25f;

        [NumosSerialize]
        public IReadOnlyList<int> Fuels { get; init; } = [];
        public string Key => FireKey;
    }

    public sealed partial class WindConfig : IAtmosSolverConfiguration
    {
        [NumosSerialize]
        public float Speed { get; init; } = 1f;

        [NumosSerialize]
        public bool Gusts { get; init; }
        public string Key => WindKey;
    }

    [GasComponent(GlowKey)]
    public partial record struct Glow
    {
        [NumosSerialize]
        [System.ComponentModel.Description("Light the gas gives off.")]
        [System.ComponentModel.DataAnnotations.Range(0, double.MaxValue)]
        public float Brightness;
    }

    [GasComponent("numos-workbench-tests/other")]
    public partial record struct Other
    {
        [NumosSerialize]
        public int Value;
    }
}
