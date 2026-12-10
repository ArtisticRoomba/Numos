using System.Globalization;
using System.Numerics;
using ImGuiNET;

namespace Numos.Viewer.Ui;

/// <summary>
///     What a <see cref="RateTape" /> shows.
/// </summary>
internal enum RateTapeState
{
    /// <summary>
    ///     The rate is not known yet, so the track is empty.
    /// </summary>
    Unknown,

    /// <summary>
    ///     The value changes by less than <see cref="RateTape.SteadyFraction" /> of full scale. The ticks stand still in
    ///     secondary text, with no caret.
    /// </summary>
    Steady,

    /// <summary>
    ///     The value rises, so the ticks scroll up under a caret at the top.
    /// </summary>
    Rising,

    /// <summary>
    ///     The value falls, so the ticks scroll down under a caret at the bottom.
    /// </summary>
    Falling,
}

/// <summary>
///     How a <see cref="RateTape" /> moves for one rate.
/// </summary>
/// <param name="State">What the tape shows.</param>
/// <param name="PastScale">Whether the rate is past full scale, which lights the leading border row.</param>
/// <param name="Speed">The scroll speed in pixels per second, 0 unless the value rises or falls.</param>
internal readonly record struct RateTapeMotion(RateTapeState State, bool PastScale, float Speed)
{
    public bool IsMoving => State is RateTapeState.Rising or RateTapeState.Falling;
}

/// <summary>
///     Draws how fast a value changes: a short vertical track whose ticks scroll the way the value moves.
/// </summary>
/// <remarks>
///     Full scale is the normal band width per 60 s, so a value that crosses the band in a minute scrolls at full
///     speed.
/// </remarks>
internal static class RateTape
{
    public const float Width = 9f;
    public const float Height = 13f;

    /// <summary>
    ///     The scroll speed at full scale, in pixels per second.
    /// </summary>
    public const float FullSpeed = 12f;

    /// <summary>
    ///     The fraction of full scale below which the value counts as steady.
    /// </summary>
    public const double SteadyFraction = 0.02;

    /// <summary>
    ///     The length of the tick pattern, a long and a short tick, in pixels.
    /// </summary>
    public const float Period = 12f;

    private const double FullScaleSeconds = 60d;
    private const int MinRateDecimals = 2;
    private const int MaxRateDecimals = 4;
    private const float TickSpacing = 6f;
    private const int InnerTop = 1;
    private const int InnerBottom = 12;

    /// <summary>
    ///     Classifies a rate against the normal range of its quantity.
    /// </summary>
    /// <param name="rate">The rate in SI units per second, or NaN when it is unknown.</param>
    /// <param name="range">The normal range. Its minimum is below its maximum.</param>
    public static RateTapeMotion Classify(double rate, NormalRange range)
    {
        if (double.IsNaN(rate))
            return new RateTapeMotion(RateTapeState.Unknown, false, 0f);

        double fullScale = (range.Maximum - range.Minimum) / FullScaleSeconds;
        double fraction = Math.Abs(rate / fullScale);
        if (fraction < SteadyFraction)
            return new RateTapeMotion(RateTapeState.Steady, false, 0f);

        return new RateTapeMotion(
            rate > 0d ? RateTapeState.Rising : RateTapeState.Falling,
            fraction > 1d,
            FullSpeed * (float)Math.Min(fraction, 1d));
    }

    /// <summary>
    ///     Moves the tick pattern by <paramref name="motion" /> over <paramref name="deltaSeconds" />.
    /// </summary>
    /// <param name="phase">The offset of the pattern from the top of the track, in [0, <see cref="Period" />).</param>
    /// <param name="motion">The motion. A tape that does not rise or fall keeps its phase.</param>
    /// <param name="deltaSeconds">The wall time since the last frame.</param>
    /// <returns>The new phase, in [0, <see cref="Period" />).</returns>
    public static float AdvancePhase(float phase, RateTapeMotion motion, float deltaSeconds)
    {
        if (!motion.IsMoving)
            return phase;

        // A rising value moves the ticks up, towards a smaller offset.
        float direction = motion.State == RateTapeState.Rising ? -1f : 1f;
        float next = (phase + direction * motion.Speed * deltaSeconds) % Period;
        return next < 0f ? next + Period : next;
    }

    /// <summary>
    ///     Formats a rate in fixed point with an explicit sign and its display unit, such as "+0.012 kPa/s".
    /// </summary>
    /// <remarks>
    ///     With the range on, the rate gets enough decimals to show 1 % of full scale, from 2 to 4. With the range off,
    ///     it gets 2. A rate that rounds to zero prints with no sign, such as "0.000 kPa/s".
    /// </remarks>
    /// <param name="rate">The rate in SI units per second.</param>
    /// <param name="quantity">The quantity, which picks the display unit.</param>
    /// <param name="range">The normal range of the quantity, which sets full scale.</param>
    public static string FormatRate(double rate, NormalRangeQuantity quantity, NormalRange range)
    {
        string unit = quantity == NormalRangeQuantity.Speed
            ? "m/s²"
            : NormalRanges.DisplayUnit(quantity) + "/s";

        double scale = NormalRanges.DisplayScale(quantity);
        double value = rate * scale;
        if (!double.IsFinite(value))
            return QuantityFormat.Format(value, unit);

        int decimals = MinRateDecimals;
        if (range.Enabled)
        {
            double onePercent = 0.01 * (range.Maximum - range.Minimum) * scale / FullScaleSeconds;
            // The tolerance keeps a step of exactly 0.01 at 2 decimals when float rounding puts it a hair under.
            int needed = (int)Math.Ceiling(-Math.Log10(onePercent) - 1e-9);
            decimals = Math.Clamp(needed, MinRateDecimals, MaxRateDecimals);
        }

        double rounded = Math.Round(value, decimals);
        string number = Math.Abs(rounded).ToString(
            "F" + decimals.ToString(CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);

        string sign = rounded > 0d ? "+" : rounded < 0d ? "-" : string.Empty;
        return sign + number + " " + unit;
    }

    /// <summary>
    ///     Draws the tape.
    /// </summary>
    /// <param name="drawList">The draw list to add to.</param>
    /// <param name="origin">The top-left corner of the <see cref="Width" /> by <see cref="Height" /> track.</param>
    /// <param name="motion">The motion from <see cref="Classify" />.</param>
    /// <param name="phase">The offset of the tick pattern, from <see cref="AdvancePhase" />.</param>
    public static void Draw(ImDrawListPtr drawList, Vector2 origin, RateTapeMotion motion, float phase)
    {
        drawList.AddRectFilled(
            origin,
            origin + new Vector2(Width, Height),
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface));

        drawList.AddRect(
            origin,
            origin + new Vector2(Width, Height),
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));

        if (motion.State == RateTapeState.Unknown)
            return;

        // The caret takes rows 2 to 4 at the top, or 8 to 10 at the bottom, and one clear row parts it from the ticks.
        (int clipTop, int clipBottom) = motion.State switch
        {
            RateTapeState.Rising => (6, InnerBottom),
            RateTapeState.Falling => (InnerTop, 7),
            _ => (InnerTop, InnerBottom),
        };

        uint tickColor = ImGui.ColorConvertFloat4ToU32(
            motion.State == RateTapeState.Steady ? ViewerTheme.SecondaryText : ViewerTheme.Trace);

        float start = InnerTop + phase - Period;
        bool isLong = true;
        for (float y = start; y < InnerBottom; y += TickSpacing, isLong = !isLong)
        {
            int row = (int)MathF.Floor(y);
            if (row < clipTop || row >= clipBottom)
                continue;

            DrawRow(drawList, origin, row, isLong ? 5 : 3, tickColor);
        }

        if (!motion.IsMoving)
            return;

        uint primary = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        bool rising = motion.State == RateTapeState.Rising;
        for (int step = 0; step < 3; step++)
        {
            int row = rising ? 2 + step : 10 - step;
            DrawRow(drawList, origin, row, 1 + step * 2, primary);
        }

        if (motion.PastScale)
        {
            float edge = rising ? 0f : Height - 1f;
            drawList.AddRectFilled(origin + new Vector2(0f, edge), origin + new Vector2(Width, edge + 1f), primary);
        }
    }

    private static void DrawRow(ImDrawListPtr drawList, Vector2 origin, int row, int width, uint color)
    {
        float left = (Width - width) * 0.5f;
        drawList.AddRectFilled(
            origin + new Vector2(left, row),
            origin + new Vector2(left + width, row + 1),
            color);
    }
}
