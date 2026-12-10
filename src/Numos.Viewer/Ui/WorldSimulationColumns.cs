namespace Numos.Viewer.Ui;

/// <summary>
///     Picks the columns of the World overview's simulation table that fit the pane.
/// </summary>
internal static class WorldSimulationColumns
{
    /// <summary>
    ///     The most characters the Name column keeps room for, so one long name cannot push the other columns out.
    /// </summary>
    public const int MaxNameCharacters = 16;

    /// <summary>
    ///     Decides which optional columns fit at their content width. Name, Total gas and Warnings always show. A
    ///     narrow pane drops Change first, then Awake chunks.
    /// </summary>
    /// <param name="available">The width of the pane, in pixels.</param>
    /// <param name="spacing">The gap between two columns, in pixels.</param>
    /// <param name="name">The width the Name column keeps, in pixels.</param>
    /// <param name="awakeChunks">The content width of the Awake chunks column, in pixels.</param>
    /// <param name="totalGas">The content width of the Total gas column, in pixels.</param>
    /// <param name="change">The content width of the Change column, in pixels.</param>
    /// <param name="warnings">The content width of the Warnings column, in pixels.</param>
    /// <returns>Whether the Awake chunks and Change columns show.</returns>
    public static (bool AwakeChunks, bool Change) Fit(
        float available,
        float spacing,
        float name,
        float awakeChunks,
        float totalGas,
        float change,
        float warnings)
    {
        float required = name + spacing + totalGas + spacing + warnings;
        int shown = ReadoutRow.Fit(available, spacing, [required, awakeChunks, change]);
        return (shown >= 2, shown >= 3);
    }
}
