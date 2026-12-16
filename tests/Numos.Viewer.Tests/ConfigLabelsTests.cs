using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ConfigLabelsTests
{
    [TestCase("numos/euler-flow", "CourantNumber", "config-numos_euler-flow-courant-number")]
    [TestCase("atmos", "DefaultMolarHeatCapacityAtConstantVolume", "config-atmos-default-molar-heat-capacity-at-constant-volume")]
    [TestCase("fire.mod/oxidizer", "CFLNumber", "config-fire-mod_oxidizer-cfl-number")]
    [TestCase("mod", "Stage2Rate", "config-mod-stage2-rate")]
    public void GetMemberKey_BuildsAFluentId(string key, string member, string expected)
    {
        Assert.That(ConfigLabels.GetMemberKey(ConfigLabelKind.Config, key, member), Is.EqualTo(expected));
    }

    [Test]
    public void GetMemberKey_PrefixesAGasComponent()
    {
        Assert.That(
            ConfigLabels.GetMemberKey(ConfigLabelKind.GasComponent, "numos/gas/phase-change", "BoilingPoint"),
            Is.EqualTo("gas-component-numos_gas_phase-change-boiling-point"));
    }

    // The two keys differ only in a `/` against a `-`.
    [Test]
    public void GetSectionKey_SeparatesTheTransportComponentFromTheTransportConfiguration()
    {
        string component = ConfigLabels.GetSectionKey(ConfigLabelKind.GasComponent, "numos/gas/transport");
        string configuration = ConfigLabels.GetSectionKey(ConfigLabelKind.Config, "numos/gas-transport");
        Assert.That(component, Is.Not.EqualTo(configuration));
        Assert.That(
            ConfigLabels.GetSectionKey(ConfigLabelKind.Config, "numos/gas/transport"),
            Is.Not.EqualTo(configuration));
    }

    [TestCase("MaxSubstepsPerSecond", "Max substeps per second")]
    [TestCase("CFLNumber", "CFL number")]
    [TestCase("value", "Value")]
    public void Humanize_SplitsTheMemberName(string name, string expected)
    {
        Assert.That(ConfigLabels.Humanize(name), Is.EqualTo(expected));
    }

    [Test]
    public void EveryRegisteredConfigurationMember_HasALabelInEnglish()
    {
        NumosToolDefaults.EnsureRegistered();
        var config = new AtmosConfig();
        var keys = new List<string> { ConfigLabels.GetSectionKey(ConfigLabelKind.Config, ConfigLabels.AtmosKey) };
        foreach (var configuration in AtmosConfigEditor.GetSolverConfigurations(config))
            keys.Add(ConfigLabels.GetSectionKey(ConfigLabelKind.Config, configuration.Key));

        keys.AddRange(
            GetConfigurationMembers()
                .Select(entry => ConfigLabels.GetMemberKey(ConfigLabelKind.Config, entry.Key, entry.Member.Name)));

        HashSet<string> ids = LocaleFiles.ReadMessageIds("en");
        Assert.That(keys.Where(key => !ids.Contains(key)), Is.Empty);
    }

    [Test]
    public void EveryRegisteredGasComponentMember_HasALabelInEnglish()
    {
        var keys = new List<string>();
        foreach ((string key, IReadOnlyList<WorkbenchStateMember> members) in GetGasComponentMembers())
        {
            keys.Add(ConfigLabels.GetSectionKey(ConfigLabelKind.GasComponent, key));
            keys.AddRange(members.Select(member => ConfigLabels.GetMemberKey(ConfigLabelKind.GasComponent, key, member.Name)));
        }

        HashSet<string> ids = LocaleFiles.ReadMessageIds("en");
        Assert.That(keys.Where(key => !ids.Contains(key)), Is.Empty);
    }

    [Test]
    public void EveryQuantityAliasOfARegisteredMember_HasAUnitSymbolInEnglish()
    {
        NumosToolDefaults.EnsureRegistered();
        var config = new AtmosConfig();
        var members = new List<WorkbenchStateMember>(AtmosConfigEditor.GetAtmosConfigMembers(config));
        foreach (var configuration in AtmosConfigEditor.GetSolverConfigurations(config))
            members.AddRange(configuration.Members);

        foreach ((string _, IReadOnlyList<WorkbenchStateMember> componentMembers) in GetGasComponentMembers())
            members.AddRange(componentMembers);

        string[] keys = members
            .Select(member => member.Unit)
            .OfType<string>()
            .Where(unit => unit != "Scalar")
            .Distinct()
            .Select(ConfigLabels.GetUnitKey)
            .ToArray();

        Assert.That(keys, Is.Not.Empty);
        HashSet<string> ids = LocaleFiles.ReadMessageIds("en");
        string[] missing = keys.Where(key => !ids.Contains(key)).ToArray();
        Assert.That(missing, Is.Empty, $"en is missing: {string.Join(", ", missing)}");
    }

    [TestCase("JoulePerMoleKelvin", "unit-joule-per-mole-kelvin")]
    [TestCase("Kelvin", "unit-kelvin")]
    public void GetUnitKey_IsTheAliasInKebabCase(string alias, string expected)
    {
        Assert.That(ConfigLabels.GetUnitKey(alias), Is.EqualTo(expected));
    }

    [Test]
    public void DescribeRange_WritesAnOpenBoundInWords()
    {
        Locale.SetCulture();
        var open = Member(0f, 0d, double.MaxValue, true);
        var closed = Member(0.5f, 0d, 1d);

        Assert.Multiple(() =>
        {
            Assert.That(ConfigLabels.DescribeRange(open), Is.EqualTo("above 0"));
            Assert.That(ConfigLabels.DescribeRange(closed), Is.EqualTo("at least 0 and at most 1"));
            Assert.That(ConfigLabels.DescribeRange(Member(0f, null, null)), Is.Null);
        });
    }

    [Test]
    public void AMemberWithoutALocaleLabel_ShowsItsNameAsTheLabelAndItsDescriptionAsTheTooltip()
    {
        Locale.SetCulture();
        var member = new WorkbenchStateMember(
            "MaxSubstepsPerSecond",
            "MaxSubstepsPerSecond",
            "float",
            null,
            true,
            true,
            1f,
            "1",
            "The most substeps one second of simulation may take.");

        Assert.Multiple(() =>
        {
            Assert.That(ConfigLabels.GetLabel(ConfigLabelKind.Config, "tests", member), Is.EqualTo("Max substeps per second"));
            Assert.That(ConfigLabels.GetTooltip(ConfigLabelKind.Config, "tests", member), Is.EqualTo(member.Description));
        });
    }

    [TestCase("2", false)]
    [TestCase("0", true)]
    [TestCase("NaN", true)]
    [TestCase("Infinity", true)]
    [TestCase("1e39", true)]
    [TestCase("abc", true)]
    public void Validate_RejectsUnparseableAndOutOfRangeText(string text, bool rejected)
    {
        Locale.SetCulture();
        var member = Member(1f, 0d, double.MaxValue, true);
        string? message = ConfigLabels.Validate(ConfigLabelKind.Config, "tests", member, text);

        Assert.That(message, rejected ? Does.StartWith("Strength") : Is.Null);
    }

    private static WorkbenchStateMember Member(
        float value, double? minimum, double? maximum, bool minimumIsExclusive = false)
    {
        return new WorkbenchStateMember(
            "Strength",
            "Strength",
            "float",
            null,
            true,
            true,
            value,
            "1",
            Minimum: minimum,
            Maximum: maximum,
            MinimumIsExclusive: minimumIsExclusive);
    }

    // The tooltip text copies the description, so a reworded description must reword the tooltip too.
    [Test]
    public void EveryEnglishTooltip_EqualsTheMemberDescription()
    {
        (ConfigLabelKind, string Key, WorkbenchStateMember)[] members = GetConfigurationMembers()
            .Select(entry => (ConfigLabelKind.Config, entry.Key, entry.Member))
            .Concat(
                GetGasComponentMembers()
                    .SelectMany(entry => entry.Members.Select(member => (ConfigLabelKind.GasComponent, entry.Key, member))))
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Item3.Description))
            .ToArray();

        Locale.SetCulture();
        int compared = 0;
        Assert.Multiple(() =>
        {
            foreach ((var kind, string key, var member) in members)
            {
                string id = ConfigLabels.GetMemberKey(kind, key, member.Name) + ".tooltip";
                if (!Locale.TryGetString(id, out string? tooltip))
                    continue;

                compared++;
                Assert.That(tooltip, Is.EqualTo(member.Description), id);
            }
        });

        Assert.That(compared, Is.GreaterThan(0));
    }

    private static IEnumerable<(string Key, WorkbenchStateMember Member)> GetConfigurationMembers()
    {
        NumosToolDefaults.EnsureRegistered();
        var config = new AtmosConfig();
        foreach (var member in AtmosConfigEditor.GetAtmosConfigMembers(config))
            yield return (ConfigLabels.AtmosKey, member);

        foreach (var configuration in AtmosConfigEditor.GetSolverConfigurations(config))
        {
            foreach (var member in configuration.Members)
                yield return (configuration.Key, member);
        }
    }

    private static IEnumerable<(string Key, IReadOnlyList<WorkbenchStateMember> Members)> GetGasComponentMembers()
    {
        NumosToolDefaults.EnsureRegistered();
        var types = new GasComponentTypes();
        foreach (string key in AtmosConfigEditor.GetGasComponentKeys())
        {
            Assert.That(types.TryCreateDefault(key, out var entry), key);
            if (entry!.ComponentType.Assembly == typeof(ConfigLabelsTests).Assembly)
                continue;

            yield return (key, entry.Members.Select(member => WorkbenchStateValues.Read(member, entry.Value)).ToArray());
        }
    }
}