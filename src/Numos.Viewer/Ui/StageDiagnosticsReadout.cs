using System.Globalization;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

/// <summary>
///     One row of the stage diagnostics readout.
/// </summary>
/// <param name="Label">Row label.</param>
/// <param name="Value">Formatted value.</param>
/// <param name="IsWarning">Whether the value deserves the caution colour.</param>
internal readonly record struct StageDiagnosticsReadoutRow(string Label, string Value, bool IsWarning);

/// <summary>
///     Turns <see cref="WorkbenchSimulationFrame.StageDiagnostics" /> into labelled rows for the Simulation properties.
///     It stays out of the ImGui code so the formatting can be tested.
/// </summary>
internal static class StageDiagnosticsReadout
{
    /// <summary>
    ///     Builds the locale key of a diagnostic's label: `diagnostic-` and the key in kebab case, such as
    ///     `diagnostic-max-courant-number`.
    /// </summary>
    public static string GetLabelKey(string key)
    {
        return "diagnostic-" + ConfigLabels.ToKebabCase(key);
    }

    /// <summary>
    ///     Whether every value is zero or <see langword="false" />, as before the first run of a stage.
    /// </summary>
    public static bool IsEmpty(IReadOnlyList<WorkbenchStageDiagnostic> diagnostics)
    {
        return diagnostics.All(static diagnostic => diagnostic.Value switch
        {
            bool flag => !flag,
            int count => count == 0,
            float single => single == 0f,
            double real => real == 0d,
            _ => false
        });
    }

    /// <summary>
    ///     Describes the diagnostics in their order. The label comes from the locale, then from
    ///     <see cref="WorkbenchStageDiagnostic.Label" />. A float shows three decimals and the unit symbol.
    /// </summary>
    public static IReadOnlyList<StageDiagnosticsReadoutRow> Describe(IReadOnlyList<WorkbenchStageDiagnostic> diagnostics)
    {
        var rows = new StageDiagnosticsReadoutRow[diagnostics.Count];
        for (int index = 0; index < rows.Length; index++)
        {
            var diagnostic = diagnostics[index];
            string label = Locale.TryGetString(GetLabelKey(diagnostic.Key), out string? text) ? text! : diagnostic.Label;
            rows[index] = new StageDiagnosticsReadoutRow(label, Format(diagnostic), diagnostic.IsWarning);
        }

        return rows;
    }

    private static string Format(WorkbenchStageDiagnostic diagnostic)
    {
        string unit = diagnostic.Unit is null or "Scalar"
            ? string.Empty
            : Locale.TryGetString(ConfigLabels.GetUnitKey(diagnostic.Unit), out string? symbol)
                ? symbol!
                : diagnostic.Unit;

        return diagnostic.Value switch
        {
            bool flag => Locale.GetString(flag ? "common-yes" : "common-no"),
            float single => QuantityFormat.Format(single, unit, 3),
            double real => QuantityFormat.Format(real, unit, 3),
            _ => Append(Convert.ToString(diagnostic.Value, CultureInfo.InvariantCulture) ?? string.Empty, unit)
        };
    }

    private static string Append(string value, string unit)
    {
        return unit.Length == 0 ? value : value + " " + unit;
    }
}
