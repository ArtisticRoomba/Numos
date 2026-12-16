using System.Globalization;
using System.Text;
using Numos.CoreSim;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

/// <summary>
///     The type of section that a locale key is for. Each type has its own key prefix.
/// </summary>
internal enum ConfigLabelKind
{
    /// <summary>
    ///     The <see cref="AtmosConfig" /> members and the solver configurations, with the prefix `config-`.
    /// </summary>
    Config,

    /// <summary>
    ///     A gas component, with the prefix `gas-component-`.
    /// </summary>
    GasComponent
}

/// <summary>
///     Builds the locale keys and the display text of configuration sections, gas components, their members, and
///     solver layouts.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="GetMemberKey" /> contains the key rule. The <see cref="AtmosConfig" /> members use the
///         configuration key <see cref="AtmosKey" />. A section title uses the key without the member part, and a
///         member tooltip is the `tooltip` attribute of the member key.
///     </para>
///     <para>
///         A label is the locale message, then the member name divided into words. A tooltip is the locale attribute,
///         then the member's <see cref="WorkbenchStateMember.Description" />.
///     </para>
/// </remarks>
internal static class ConfigLabels
{
    /// <summary>
    ///     The configuration key of the <see cref="AtmosConfig" /> members.
    /// </summary>
    public const string AtmosKey = "atmos";

    public static string GetSectionKey(ConfigLabelKind kind, string key)
    {
        string prefix = kind == ConfigLabelKind.GasComponent ? "gas-component-" : "config-";
        return prefix + ToFluentId(key);
    }

    /// <summary>
    ///     Builds the locale key of a member: the prefix of the type, the section key, then `-` and the member name in
    ///     kebab case. In the section key, each `/` changes to `_`, and each other character that is not in
    ///     `[A-Za-z0-9_-]` changes to `-`. For example, the solver configuration `numos/gas-transport` gives
    ///     `config-numos_gas-transport-sleep-delay`, and the gas component `numos/gas/transport` gives
    ///     `gas-component-numos_gas_transport-diffusion-coefficient`.
    /// </summary>
    public static string GetMemberKey(ConfigLabelKind kind, string key, string member)
    {
        return GetSectionKey(kind, key) + "-" + ToKebabCase(member);
    }

    public static string GetLayoutKey(string layout)
    {
        return "layout-" + ToFluentId(layout);
    }

    /// <returns>The locale message, or <paramref name="configKey" /> when the locale has no message for it.</returns>
    public static string GetSectionTitle(ConfigLabelKind kind, string configKey)
    {
        return Locale.TryGetString(GetSectionKey(kind, configKey), out string? title) ? title! : configKey;
    }

    /// <returns>The locale message, or <paramref name="layout" /> when the locale has no message for it.</returns>
    public static string GetLayoutLabel(string layout)
    {
        return Locale.TryGetString(GetLayoutKey(layout), out string? label) ? label! : layout;
    }

    public static string GetLabel(ConfigLabelKind kind, string configKey, WorkbenchStateMember member)
    {
        if (Locale.TryGetString(GetMemberKey(kind, configKey, member.Name), out string? label))
            return label!;

        return Humanize(member.Name);
    }

    public static string GetLabelWithUnit(ConfigLabelKind kind, string configKey, WorkbenchStateMember member)
    {
        string label = GetLabel(kind, configKey, member);
        return GetUnit(member) is { } unit ? $"{label} ({unit})" : label;
    }

    /// <returns>
    ///     The tooltip and the range of the member on different lines, or <see langword="null" /> when the member has
    ///     no tooltip and no range.
    /// </returns>
    public static string? GetTooltip(ConfigLabelKind kind, string configKey, WorkbenchStateMember member)
    {
        string? text = Locale.TryGetString(GetMemberKey(kind, configKey, member.Name) + ".tooltip", out string? tooltip)
            ? tooltip
            : member.Description;

        if (DescribeRange(member) is not { } range)
            return text;

        string line = Locale.GetString("config-member-range", ("range", range));
        return text is null ? line : text + "\n" + line;
    }

    /// <summary>
    ///     Builds the locale key of a quantity alias's unit symbol: `unit-` and the alias in kebab case, such as
    ///     `unit-joule-per-mole-kelvin`.
    /// </summary>
    public static string GetUnitKey(string alias)
    {
        return "unit-" + ToKebabCase(alias);
    }

    /// <returns>
    ///     The unit symbol of the quantity alias of the member, or the alias when the locale has no symbol for it. The
    ///     value is <see langword="null" /> for a member without an alias or with the dimensionless `Scalar`.
    /// </returns>
    public static string? GetUnit(WorkbenchStateMember member)
    {
        if (member.Unit is null or "Scalar")
            return null;

        return Locale.TryGetString(GetUnitKey(member.Unit), out string? symbol) ? symbol : member.Unit;
    }

    /// <returns>
    ///     The range of the member in words, with the unit symbol after each limit, such as `above 0 m³` or `at least 0
    ///     and at most 1`. The value is <see langword="null" /> when the member has no range. A limit at
    ///     <see cref="double.MinValue" /> or <see cref="double.MaxValue" /> is open.
    /// </returns>
    public static string? DescribeRange(WorkbenchStateMember member)
    {
        if (member.Minimum is null && member.Maximum is null)
            return null;

        string? unit = GetUnit(member);
        string? low = member.Minimum is { } min && min > double.MinValue
            ? Locale.GetString(
                member.MinimumIsExclusive ? "config-range-above" : "config-range-at-least",
                ("value", FormatBound(min, unit)))
            : null;

        string? high = member.Maximum is { } max && max < double.MaxValue
            ? Locale.GetString(
                member.MaximumIsExclusive ? "config-range-below" : "config-range-at-most",
                ("value", FormatBound(max, unit)))
            : null;

        return (low, high) switch
        {
            ({ } lowText, { } highText) => Locale.GetString("config-range-between", ("low", lowText), ("high", highText)),
            ({ } only, null) => only,
            (null, { } only) => only,
            _ => Locale.GetString("config-range-finite")
        };
    }

    /// <summary>
    ///     Validates the text of a number member against its type and range. The message uses the label and unit symbol
    ///     of the member.
    /// </summary>
    /// <param name="kind">The type of the section that has the member.</param>
    /// <param name="configKey">The section key.</param>
    /// <param name="member">The member as last read.</param>
    /// <param name="text">The value text that the editor will receive.</param>
    /// <returns>
    ///     The parse message or the range message, or <see langword="null" /> when the text is a number in range or the
    ///     member has no number value. NaN is out of all ranges, and a limit at <see cref="double.MaxValue" /> rejects
    ///     infinity.
    /// </returns>
    public static string? Validate(ConfigLabelKind kind, string configKey, WorkbenchStateMember member, string? text)
    {
        if (text is null || member.Value is not IConvertible current || current is Enum or bool or string)
            return null;

        string label = GetLabel(kind, configKey, member);
        if (!WorkbenchStateValues.TryParse(current.GetType(), text, out object? parsed, out _) || parsed is null)
            return Locale.GetString("config-field-parse-error", ("field", label), ("text", text));

        double number = Convert.ToDouble(parsed, CultureInfo.InvariantCulture);
        bool belowMinimum = member.Minimum is { } minimum &&
                            (member.MinimumIsExclusive ? !(number > minimum) : !(number >= minimum));

        bool aboveMaximum = member.Maximum is { } maximum &&
                            (member.MaximumIsExclusive ? !(number < maximum) : !(number <= maximum));

        if (!belowMinimum && !aboveMaximum)
            return null;

        return Locale.GetString("config-field-range-error", ("field", label), ("range", DescribeRange(member)!));
    }

    private static string FormatBound(double bound, string? unit)
    {
        string value = bound.ToString("G6", CultureInfo.InvariantCulture);
        return unit is null ? value : value + " " + unit;
    }

    public static string ToKebabCase(string name)
    {
        return string.Join('-', SplitWords(name)).ToLowerInvariant();
    }

    /// <summary>
    ///     Divides a member name into words and makes the first letter uppercase, so `MaxSubstepsPerSecond` becomes
    ///     `Max substeps per second`. A word in all capitals, such as `CFL`, keeps its letter case.
    /// </summary>
    public static string Humanize(string name)
    {
        List<string> words = SplitWords(name);
        for (int index = 0; index < words.Count; index++)
        {
            string word = words[index];
            bool acronym = word.Length > 1 && word.All(static c => !char.IsLower(c));
            if (index == 0)
                words[index] = char.ToUpperInvariant(word[0]) + (acronym ? word[1..] : word[1..].ToLowerInvariant());
            else if (!acronym)
                words[index] = word.ToLowerInvariant();
        }

        return string.Join(' ', words);
    }

    // SplitWords starts a new word at each change from a lowercase letter or digit to an uppercase letter. It also
    // starts one before the last capital of an uppercase run when a lowercase letter comes after it (`CFLNumber` gives
    // `CFL`, `Number`). It divides the name at each character that is not a letter or digit.
    private static List<string> SplitWords(string name)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        for (int index = 0; index < name.Length; index++)
        {
            char c = name[index];
            if (!char.IsLetterOrDigit(c))
            {
                Flush();
                continue;
            }

            if (word.Length > 0 && char.IsUpper(c))
            {
                char previous = word[^1];
                bool nextIsLower = index + 1 < name.Length && char.IsLower(name[index + 1]);
                if (char.IsLower(previous) || char.IsDigit(previous) || char.IsUpper(previous) && nextIsLower)
                    Flush();
            }

            word.Append(c);
        }

        Flush();
        return words;

        void Flush()
        {
            if (word.Length == 0)
                return;

            words.Add(word.ToString());
            word.Clear();
        }
    }

    private static string ToFluentId(string key)
    {
        var id = new StringBuilder(key.Length);
        foreach (char c in key)
            id.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : c == '/' ? '_' : '-');

        return id.ToString();
    }
}