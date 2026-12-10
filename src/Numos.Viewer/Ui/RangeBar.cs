using System.Numerics;
using ImGuiNET;

namespace Numos.Viewer.Ui;

/// <summary>
///     Where a value lands on a <see cref="RangeBar" />.
/// </summary>
internal enum RangeBarMark
{
    /// <summary>
    ///     The value is NaN, so the bar shows no mark.
    /// </summary>
    None,

    /// <summary>
    ///     The value is on the scale and gets a pointer or a tick.
    /// </summary>
    OnScale,

    /// <summary>
    ///     The value is below the scale and gets the left end arrow.
    /// </summary>
    BelowScale,

    /// <summary>
    ///     The value is above the scale and gets the right end arrow.
    /// </summary>
    AboveScale,
}

/// <summary>
///     The mark for one value and its x position from the bar's left edge, in pixels.
/// </summary>
/// <param name="Mark">The kind of mark.</param>
/// <param name="X">
///     The centre of the pointer or tick, or of the end arrow when the value is off the scale. NaN when
///     <paramref name="Mark" /> is <see cref="RangeBarMark.None" />.
/// </param>
internal readonly record struct RangeBarPosition(RangeBarMark Mark, float X);

/// <summary>
///     Draws a value against its normal range: a recessed track, the normal band, and a pointer at the value.
/// </summary>
/// <remarks>
///     The scale runs from half the band width below the band to half the band width above it, so the band always
///     fills the middle half of the track.
/// </remarks>
internal static class RangeBar
{
    public const float Width = 120f;
    public const float Height = 13f;

    private const float ScaleLeft = 1f;
    private const float ScaleWidth = 118f;
    private const float LeftArrowCentre = 3.25f;
    private const float RightArrowCentre = 116.75f;

    /// <summary>
    ///     Maps a value to its mark on a bar for <paramref name="range" />.
    /// </summary>
    /// <param name="value">The value, in the SI unit of the range.</param>
    /// <param name="range">The normal range. Its minimum is below its maximum.</param>
    public static RangeBarPosition Locate(float value, NormalRange range)
    {
        if (float.IsNaN(value))
            return new RangeBarPosition(RangeBarMark.None, float.NaN);

        float halfBand = (range.Maximum - range.Minimum) * 0.5f;
        float low = range.Minimum - halfBand;
        float high = range.Maximum + halfBand;
        if (value < low)
            return new RangeBarPosition(RangeBarMark.BelowScale, LeftArrowCentre);

        if (value > high)
            return new RangeBarPosition(RangeBarMark.AboveScale, RightArrowCentre);

        return new RangeBarPosition(RangeBarMark.OnScale, ScaleLeft + (value - low) / (high - low) * ScaleWidth);
    }

    /// <summary>
    ///     Draws a bar with a pointer at <paramref name="value" />.
    /// </summary>
    /// <param name="drawList">The draw list to add to.</param>
    /// <param name="origin">The top-left corner of the <see cref="Width" /> by <see cref="Height" /> bar.</param>
    /// <param name="value">The value, in the SI unit of the range.</param>
    /// <param name="range">The normal range.</param>
    public static void Draw(ImDrawListPtr drawList, Vector2 origin, float value, NormalRange range)
    {
        DrawTrack(drawList, origin);
        uint color = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        var position = Locate(value, range);
        switch (position.Mark)
        {
            case RangeBarMark.OnScale:
                DrawTick(drawList, origin, position.X, color);
                drawList.AddTriangleFilled(
                    origin + new Vector2(position.X - 3.5f, 0f),
                    origin + new Vector2(position.X + 3.5f, 0f),
                    origin + new Vector2(position.X, 5f),
                    color);

                break;
            case RangeBarMark.BelowScale:
            case RangeBarMark.AboveScale:
                DrawEndArrow(drawList, origin, position.Mark, color);
                break;
        }
    }

    /// <summary>
    ///     Draws a bar with a tick at the average and one at the maximum, and their labels under the bar.
    /// </summary>
    /// <remarks>
    ///     The bar and labels take <see cref="Height" /> plus one text line. A tick off the scale becomes the end
    ///     arrow in its colour. NaN draws no tick and no label.
    /// </remarks>
    /// <param name="drawList">The draw list to add to.</param>
    /// <param name="origin">The top-left corner of the bar.</param>
    /// <param name="average">The average, in the SI unit of the range, drawn in primary text.</param>
    /// <param name="maximum">The maximum, drawn in secondary text.</param>
    /// <param name="range">The normal range.</param>
    /// <param name="averageLabel">The label under the average tick.</param>
    /// <param name="maximumLabel">The label under the maximum tick.</param>
    public static void DrawAverageAndMaximum(
        ImDrawListPtr drawList,
        Vector2 origin,
        float average,
        float maximum,
        NormalRange range,
        string averageLabel,
        string maximumLabel)
    {
        DrawTrack(drawList, origin);
        var averagePosition = Locate(average, range);
        var maximumPosition = Locate(maximum, range);
        uint averageColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        uint maximumColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);

        // The average draws last, so it stays on top when both values share a pixel or an end arrow.
        DrawMark(drawList, origin, maximumPosition, maximumColor);
        DrawMark(drawList, origin, averagePosition, averageColor);

        float averageWidth = ImGui.CalcTextSize(averageLabel).X;
        float maximumWidth = ImGui.CalcTextSize(maximumLabel).X;
        float averageLeft = averagePosition.X - averageWidth * 0.5f;
        float maximumLeft = maximumPosition.X - maximumWidth * 0.5f;

        // Close values would print one label over the other, so the maximum's label moves right of the average's.
        // Near the right end, both labels then move left, so the maximum's label stays within the bar.
        if (averagePosition.Mark != RangeBarMark.None && maximumPosition.Mark != RangeBarMark.None)
        {
            float gap = ImGui.GetStyle().ItemInnerSpacing.X;
            maximumLeft = Math.Max(maximumLeft, averageLeft + averageWidth + gap);
            float overflow = Math.Max(maximumLeft + maximumWidth - Width, 0f);
            maximumLeft -= overflow;
            averageLeft = Math.Min(averageLeft, maximumLeft - gap - averageWidth);
        }

        float labelTop = origin.Y + Height;
        uint labelColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        if (averagePosition.Mark != RangeBarMark.None)
            drawList.AddText(new Vector2(origin.X + averageLeft, labelTop), labelColor, averageLabel);

        if (maximumPosition.Mark != RangeBarMark.None)
            drawList.AddText(new Vector2(origin.X + maximumLeft, labelTop), labelColor, maximumLabel);
    }

    private static void DrawTrack(ImDrawListPtr drawList, Vector2 origin)
    {
        var trackMinimum = origin + new Vector2(0f, 2f);
        var trackMaximum = origin + new Vector2(Width, 11f);
        drawList.AddRectFilled(trackMinimum, trackMaximum, ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface));
        drawList.AddRectFilled(
            origin + new Vector2(ScaleLeft + ScaleWidth * 0.25f, 3f),
            origin + new Vector2(ScaleLeft + ScaleWidth * 0.75f, 10f),
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.NormalBand));

        drawList.AddRect(trackMinimum, trackMaximum, ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));
    }

    private static void DrawMark(ImDrawListPtr drawList, Vector2 origin, RangeBarPosition position, uint color)
    {
        if (position.Mark == RangeBarMark.OnScale)
            DrawTick(drawList, origin, position.X, color);
        else if (position.Mark != RangeBarMark.None)
            DrawEndArrow(drawList, origin, position.Mark, color);
    }

    private static void DrawTick(ImDrawListPtr drawList, Vector2 origin, float x, uint color)
    {
        drawList.AddRectFilled(origin + new Vector2(x - 1f, 0f), origin + new Vector2(x + 1f, Height), color);
    }

    private static void DrawEndArrow(ImDrawListPtr drawList, Vector2 origin, RangeBarMark mark, uint color)
    {
        if (mark == RangeBarMark.AboveScale)
        {
            drawList.AddTriangleFilled(
                origin + new Vector2(114f, 3f),
                origin + new Vector2(119.5f, 6.5f),
                origin + new Vector2(114f, 10f),
                color);
        }
        else
        {
            drawList.AddTriangleFilled(
                origin + new Vector2(6f, 3f),
                origin + new Vector2(6f, 10f),
                origin + new Vector2(0.5f, 6.5f),
                color);
        }
    }
}
