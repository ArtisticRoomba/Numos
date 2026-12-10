namespace Numos.Viewer.Ui;

/// <summary>
///     Lays out a normal range row: the checkbox and label, the minimum field, "to", the maximum field and the unit.
///     A pane too narrow for one line puts the fields on a second line under the label.
/// </summary>
internal static class NormalRangeLayout
{
    /// <summary>
    ///     Checks whether the row fits on one line.
    /// </summary>
    /// <param name="available">The width of the pane, in pixels.</param>
    /// <param name="spacing">The gap between two pieces, in pixels.</param>
    /// <param name="label">The width of the checkbox and its label, in pixels.</param>
    /// <param name="field">The width of each of the two fields, in pixels.</param>
    /// <param name="to">The width of "to", in pixels.</param>
    /// <param name="unit">The width of the unit, in pixels.</param>
    public static bool FitsOneLine(float available, float spacing, float label, float field, float to, float unit)
    {
        return label + field + to + field + unit + 4f * spacing <= available;
    }

    /// <summary>
    ///     Gets the width of each field on the second line, where the two fields share what the other pieces leave.
    /// </summary>
    /// <param name="available">The width of the pane, in pixels.</param>
    /// <param name="spacing">The gap between two pieces, in pixels.</param>
    /// <param name="indent">The indent of the second line, in pixels.</param>
    /// <param name="to">The width of "to", in pixels.</param>
    /// <param name="unit">The width of the unit, in pixels.</param>
    /// <param name="minimumField">The narrowest a field gets, in pixels. A narrower pane clips the line.</param>
    public static float StackedFieldWidth(
        float available,
        float spacing,
        float indent,
        float to,
        float unit,
        float minimumField)
    {
        float shared = available - indent - to - unit - 3f * spacing;
        return Math.Max(minimumField, MathF.Floor(shared * 0.5f));
    }
}
