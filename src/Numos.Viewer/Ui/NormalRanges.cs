namespace Numos.Viewer.Ui;

/// <summary>
///     A quantity that can have a normal range.
/// </summary>
internal enum NormalRangeQuantity
{
    Pressure,
    Temperature,
    Speed,
}

/// <summary>
///     The band of values the user considers normal for one quantity, in SI units (Pa, K, m/s).
/// </summary>
/// <param name="Enabled">Whether readouts draw a range bar for the quantity.</param>
/// <param name="Minimum">The lower end of the band. Always below <paramref name="Maximum" />.</param>
/// <param name="Maximum">The upper end of the band.</param>
internal readonly record struct NormalRange(bool Enabled, float Minimum, float Maximum);

/// <summary>
///     The normal range of each <see cref="NormalRangeQuantity" />. Range bars and the rate tape read them.
/// </summary>
/// <remarks>
///     Like every viewer setting, the ranges are not saved, so a restart restores the defaults.
/// </remarks>
internal sealed class NormalRanges
{
    private readonly NormalRange[] _ranges =
    [
        new(true, 95_000f, 110_000f),
        new(true, 283.15f, 303.15f),
        new(false, 0f, 5f),
    ];

    public NormalRange this[NormalRangeQuantity quantity] => _ranges[(int)quantity];

    public NormalRange Pressure => this[NormalRangeQuantity.Pressure];

    public NormalRange Temperature => this[NormalRangeQuantity.Temperature];

    public NormalRange Speed => this[NormalRangeQuantity.Speed];

    public void SetEnabled(NormalRangeQuantity quantity, bool enabled)
    {
        _ranges[(int)quantity] = _ranges[(int)quantity] with { Enabled = enabled };
    }

    /// <summary>
    ///     Sets the lower end of a range, in SI units.
    /// </summary>
    /// <returns>
    ///     False, with the range unchanged, when <paramref name="minimum" /> is not finite or not below the maximum.
    /// </returns>
    public bool TrySetMinimum(NormalRangeQuantity quantity, float minimum)
    {
        var range = _ranges[(int)quantity];
        if (!float.IsFinite(minimum) || minimum >= range.Maximum)
            return false;

        _ranges[(int)quantity] = range with { Minimum = minimum };
        return true;
    }

    /// <summary>
    ///     Sets the upper end of a range, in SI units.
    /// </summary>
    /// <returns>
    ///     False, with the range unchanged, when <paramref name="maximum" /> is not finite or not above the minimum.
    /// </returns>
    public bool TrySetMaximum(NormalRangeQuantity quantity, float maximum)
    {
        var range = _ranges[(int)quantity];
        if (!float.IsFinite(maximum) || maximum <= range.Minimum)
            return false;

        _ranges[(int)quantity] = range with { Maximum = maximum };
        return true;
    }

    /// <summary>
    ///     Gets the factor from SI to the unit the user types and reads, which is kPa for pressure.
    /// </summary>
    public static float DisplayScale(NormalRangeQuantity quantity)
    {
        return quantity == NormalRangeQuantity.Pressure ? QuantityFormat.KilopascalsPerPascal : 1f;
    }

    /// <summary>
    ///     Gets the symbol of the display unit, the one <see cref="QuantityFormat" /> prints for the quantity.
    /// </summary>
    public static string DisplayUnit(NormalRangeQuantity quantity)
    {
        return quantity switch
        {
            NormalRangeQuantity.Pressure => "kPa",
            NormalRangeQuantity.Temperature => "K",
            _ => "m/s",
        };
    }
}
