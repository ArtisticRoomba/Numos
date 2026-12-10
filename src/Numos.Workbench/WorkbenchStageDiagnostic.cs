namespace Numos.Workbench;

/// <summary>
///     One value that a stage reported about its most recent run.
/// </summary>
/// <param name="Stage">The name of the stage that reported the value, such as <c>euler-flow</c>.</param>
/// <param name="Key">
///     A stable camel-case name, such as <c>maxCourantNumber</c>. The headless runner writes it as the JSON property
///     name, and the Viewer builds its locale key from it.
/// </param>
/// <param name="Label">The English label, for a front end that has no locale entry for <paramref name="Key" />.</param>
/// <param name="Value">
///     The value, an <see cref="int" />, <see cref="float" />, <see cref="double" /> or <see cref="bool" />.
/// </param>
/// <param name="Unit">
///     The name of the quantity alias of the value, such as <c>MetrePerSecond</c>, or <see langword="null" /> for a
///     count, a flag, or a dimensionless number.
/// </param>
/// <param name="IsWarning">
///     <see langword="true" /> if the value shows that the stage did not complete its run correctly.
/// </param>
public sealed record WorkbenchStageDiagnostic(
    string Stage,
    string Key,
    string Label,
    object Value,
    string? Unit,
    bool IsWarning);
