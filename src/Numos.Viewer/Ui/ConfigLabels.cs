using System.Globalization;
using System.Text;
using Numos.CoreSim;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

/// <summary>
///     The kind of keyed section a locale key belongs to. Each kind has its own key prefix.
/// </summary>
internal enum ConfigLabelKind
{
    /// <summary>
    ///     The <see cref="AtmosConfig" /> members and the solver configurations, under `config-`.
    /// </summary>
    Config,

    /// <summary>
    ///     A gas component, under `gas-component-`.
    /// </summary>
    GasComponent,
}

/// <summary>
///     Builds the locale keys and the display text of configuration sections, gas components, their members, and
///     solver layouts.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="GetMemberKey" /> holds the key rule. The <see cref="AtmosConfig" /> members use the
///         configuration key <see cref="AtmosKey" />. A section title uses the key without the member part, and a
///         member tooltip is the `tooltip` attribute of the member key.
///     </para>
///     <para>
///         A label is the locale message, then the member name split into words. A tooltip is the locale attribute,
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
    ///     Builds the locale key of a member: the kind's prefix, the section key with each `/` turned to `_` and each
    ///     other character outside `[A-Za-z0-9_-]` turned to `-`, then `-` and the member name in kebab case. For
    ///     example, the solver configuration `numos/gas-transport` gives `config-numos_gas-transport-sleep-delay`, and the gas
    ///     component `numos/gas/transport` gives `gas-component-numos_gas_transport-diffusion-coefficient`.
    /// </summary>
    public static string GetMemberKey(ConfigLabelKind kind, string key, string member)
    {
        return GetSectionKey(kind, key) + "-" + ToKebabCase(member);
    }

    public static string GetLayoutKey(string layout)
    {
        return "layout-" + ToFluentId(layout);
    }

    /// <returns>The locale message, or <paramref name="configKey" /> itself.</returns>
    public static string GetSectionTitle(ConfigLabelKind kind, string configKey)
    {
        return Locale.TryGetString(GetSectionKey(kind, configKey), out string? title) ? title! : configKey;
    }

    /// <returns>The locale message, or <paramref name="layout" /> itself.</returns>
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

    /// <returns>The tooltip and the member's range on separate lines, or <see langword="null" /> when it has neither.</returns>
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
    ///     The unit symbol of the quantity alias the member is declared with, or the alias itself when the locale has
    ///     no symbol for it. <see langword="null" /> for a member without an alias or a dimensionless `Scalar`.
    /// </returns>
    public static string? GetUnit(WorkbenchStateMember member)
    {
        if (member.Unit is null or "Scalar")
            return null;

        return Locale.TryGetString(GetUnitKey(member.Unit), out string? symbol) ? symbol : member.Unit;
    }

    /// <returns>
    ///     The member's range in words with the unit symbol after each bound, such as `above 0 m³` or `at least 0 and at most 1`, or
    ///     <see langword="null" /> without one. A bound at <see cref="double.MinValue" /> or
    ///     <see cref="double.MaxValue" /> is open.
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
            _ => Locale.GetString("config-range-finite"),
        };
    }

    /// <summary>
    ///     Checks the text of a number member against its type and range. The message uses the member's label and unit
    ///     symbol.
    /// </summary>
    /// <param name="kind">The kind of section that holds the member.</param>
    /// <param name="configKey">The section key.</param>
    /// <param name="member">The member as last read.</param>
    /// <param name="text">The value text the editor would receive.</param>
    /// <returns>
    ///     The parse or range message, or <see langword="null" /> when the text is a number in range, or the member
    ///     holds no number. NaN is out of every range, and a bound at <see cref="double.MaxValue" /> rejects infinity.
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
    ///     Splits a member name into words and capitalizes the first one, so `MaxSubstepsPerSecond` reads
    ///     `Max substeps per second`. An all-capital word such as `CFL` keeps its case.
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

    // Splits at a lowercase-or-digit to uppercase step, before the last capital of a run that a lowercase letter
    // follows (`CFLNumber` gives `CFL`, `Number`), and at each character that is not a letter or digit.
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