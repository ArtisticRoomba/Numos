using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using Magnitudo;

namespace Numos.CoreSim;

/// <summary>
///     Gives the heat capacity and temperature rules that the chunk commits use.
/// </summary>
/// <remarks>
///     Every member is pure. The exact arithmetic, including operation order and rounding, is part of each contract.
///     Numos calculates its cached values with these members. A custom stage that calculates a cached value with them
///     gets the same bits, so the caches agree and replay stays deterministic.
/// </remarks>
public static class GasPhysics
{
    /// <summary>
    ///     Adds one gas channel's share to a voxel's heat capacity: <c>heatCapacity + max(moles, 0) · Cv</c>.
    /// </summary>
    /// <param name="heatCapacity">The sum of the earlier channels, in joules per kelvin (J/K). Start at 0.</param>
    /// <param name="moles">The channel's amount of gas in the voxel, in moles (mol).</param>
    /// <param name="molarHeatCapacity">
    ///     The gas's molar heat capacity at constant volume, in joules per mole-kelvin (J/(mol·K)).
    /// </param>
    /// <returns>The new sum, in joules per kelvin (J/K).</returns>
    /// <remarks>
    ///     <para>
    ///         For a finite molar heat capacity, negative and NaN moles add nothing. The method rounds the multiply and
    ///         the add separately and does not fuse them.
    ///     </para>
    ///     <para>
    ///         Call it once per channel, in the chunk's channel order. Another order rounds differently, so the
    ///         heat-capacity cache can be different from that of the chunk writer. The result matches the run form
    ///         <see cref="AddHeatCapacity(ReadOnlySpan{float}, float, Span{float}, Span{float})" /> bit for bit.
    ///     </para>
    /// </remarks>
    [return: Quantity("heatCapacity")]
    public static JoulePerKelvin AddHeatCapacity(
        [Quantity("heatCapacity")] JoulePerKelvin heatCapacity,
        [Quantity("amount")] Mole moles,
        [Quantity("molarHeatCapacity")] JoulePerMoleKelvin molarHeatCapacity)
    {
        Mole countedMoles = float.MaxNumber(moles, 0f);
        return heatCapacity + countedMoles * molarHeatCapacity;
    }

    /// <summary>
    ///     Adds one gas channel's share to the heat capacity of a run of voxels:
    ///     <c>heatCapacity[i] + max(moles[i], 0) · Cv</c> for each voxel.
    /// </summary>
    /// <param name="moles">The channel's amount of gas in each voxel of the run, in moles (mol).</param>
    /// <param name="molarHeatCapacity">
    ///     The gas's molar heat capacity at constant volume, in joules per mole-kelvin (J/(mol·K)).
    /// </param>
    /// <param name="scratch">
    ///     Work space at least as long as <paramref name="moles" />. The method overwrites it.
    /// </param>
    /// <param name="heatCapacity">
    ///     The sum of the earlier channels for each voxel, in joules per kelvin (J/K). The method adds to it in place,
    ///     so clear it before the first channel. It must be as long as <paramref name="moles" />.
    /// </param>
    /// <remarks>
    ///     Each voxel gets the bits of <see cref="AddHeatCapacity(float, float, float)" />. Call it once per channel,
    ///     in the chunk's channel order. The method vectorizes across voxels only, so each voxel still adds its
    ///     channels in sequence.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     <paramref name="scratch" /> is too short, or <paramref name="heatCapacity" /> is not as long as
    ///     <paramref name="moles" />.
    /// </exception>
    public static void AddHeatCapacity(
        [ElementQuantity("amount")] ReadOnlySpan<Mole> moles,
        [Quantity("molarHeatCapacity")] JoulePerMoleKelvin molarHeatCapacity,
        [ElementQuantity("amount")] Span<Mole> scratch,
        [ElementQuantity("heatCapacity")] Span<JoulePerKelvin> heatCapacity)
    {
        Span<Mole> countedMoles = scratch[..moles.Length];
        TensorPrimitives.MaxNumber(moles, 0f, countedMoles);
        TensorPrimitives.MultiplyAdd<float>(countedMoles, molarHeatCapacity, heatCapacity, heatCapacity);
    }

    /// <summary>
    ///     Returns the temperature of a gas after a heat or gas exchange, <c>T + ΔE / C</c>.
    /// </summary>
    /// <param name="temperature">
    ///     The gas's validated temperature before the exchange, in kelvins (K). It must be finite and positive.
    /// </param>
    /// <param name="heatCapacity">
    ///     The gas's heat capacity after the exchange, in joules per kelvin (J/K). It must be positive.
    /// </param>
    /// <param name="heat">
    ///     The energy the gas gains relative to <paramref name="temperature" />, in joules (J). It is the heat added
    ///     plus <c>Δn · Cv · (T_in − T)</c> for each amount of gas <c>Δn</c> that arrives at <c>T_in</c>. Gas that
    ///     leaves goes at <paramref name="temperature" />, so it adds nothing. A loss is negative.
    /// </param>
    /// <param name="fallbackTemperature">
    ///     The configuration's <see cref="AtmosConfigSnapshot.DefaultTemperatureFallback" />, in kelvins (K). It must be
    ///     finite and positive.
    /// </param>
    /// <returns>
    ///     The temperature, in kelvins (K). It is always finite and positive, so you can store it as it is.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The method divides in double precision, rounds the temperature change to float, and adds it to
    ///         <paramref name="temperature" /> in float.
    ///     </para>
    ///     <para>
    ///         A result at or below 0 K gives <paramref name="fallbackTemperature" />, which is what
    ///         <see cref="AtmosConfigSnapshot.GetValidatedTemp" /> reads for it. A stage that stores a
    ///         temperature from a total energy less than the kinetic energy gets the same value. The clamp creates
    ///         about <c>C · fallbackTemperature</c> of energy.
    ///     </para>
    ///     <para>
    ///         A result that is not finite gives <paramref name="temperature" />, so a NaN or infinite
    ///         <paramref name="heat" /> leaves the temperature as it was.
    ///     </para>
    ///     <para>
    ///         A gas that only loses moles gets a zero <paramref name="heat" /> and keeps its temperature bit for bit,
    ///         however little of it remains. Do not compute <c>(C_old · T + ΔU) / C_new</c> instead. When a voxel is
    ///         almost drained, that blend divides the rounding error of <c>C_old · T − Σ debits</c> by a near-zero
    ///         heat capacity, so the temperature can be off by hundreds of kelvins.
    ///     </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Quantity("temperature")]
    public static Kelvin TemperatureAfterHeat(
        [Quantity("temperature")] Kelvin temperature,
        [Quantity("heatCapacity")] JoulePerKelvin heatCapacity,
        [Quantity("energy64")] Joule64 heat,
        [Quantity("temperature")] Kelvin fallbackTemperature)
    {
        Kelvin result = temperature + (Kelvin)(heat / heatCapacity);
        if (!float.IsFinite(result))
            return temperature;

        return result > 0f ? result : fallbackTemperature;
    }
}
