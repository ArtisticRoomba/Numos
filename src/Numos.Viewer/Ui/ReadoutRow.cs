namespace Numos.Viewer.Ui;

/// <summary>
///     Lays out the pieces of a readout value cell in one line: the value, then optional pieces such as a range bar.
/// </summary>
internal static class ReadoutRow
{
    /// <summary>
    ///     Counts the leading pieces that fit in <paramref name="available" />. A narrow cell drops pieces from the
    ///     end, so the last piece goes first, and the value always shows.
    /// </summary>
    /// <param name="available">The width of the cell, in pixels.</param>
    /// <param name="spacing">The gap before each piece after the value, in pixels.</param>
    /// <param name="widths">
    ///     The width of each piece in display order, the value first. A width of 0 marks a piece the row does not
    ///     have, which takes no gap.
    /// </param>
    /// <returns>The number of leading pieces to draw, at least 1.</returns>
    public static int Fit(float available, float spacing, ReadOnlySpan<float> widths)
    {
        if (widths.Length == 0)
            return 0;

        float used = widths[0];
        int count = 1;
        for (int index = 1; index < widths.Length; index++)
        {
            if (widths[index] > 0f)
            {
                used += spacing + widths[index];
                if (used > available)
                    break;
            }

            count = index + 1;
        }

        return count;
    }
}
