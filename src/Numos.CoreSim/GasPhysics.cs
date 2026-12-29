using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using Magnitudo;
using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.CoreSim;

/// <summary>
///     Gives the heat capacity and temperature rules that the chunk commits use.
/// </summary>
/// <remarks>
///     Each member is a pure function, and its operation order and rounding are part of its contract. Numos calculates
///     its cached values with these members. A custom stage that calculates a cached value must use these members. If
///     it does not, its own arithmetic can round differently from the chunk writer, and the caches do not agree.
/// </remarks>
public static class GasPhysics
{
    /// <summary>
    ///     Adds one gas channel's share to a voxel's heat capacity: <c>heatCapacity + max(moles, 0) · Cv</c>.
    /// </summary>
    /// <param name="heatCapacity">The sum of the previous channels, in joules per kelvin (J/K). Start at 0.</param>
    /// <param name="moles">The channel's amount of gas in the voxel, in moles (mol).</param>
    /// <param name="molarHeatCapacity">
    ///     The gas's molar heat capacity at constant volume, in joules per mole-kelvin (J/(mol·K)).
    /// </param>
    /// <returns>The new sum, in joules per kelvin (J/K).</returns>
    /// <remarks>
    ///     <para>
    ///         For a finite molar heat capacity, negative and NaN moles add nothing. The method rounds the
    ///         multiplication and the addition independently and does not fuse them.
    ///     </para>
    ///     <para>
    ///         Call it one time for each channel, in the channel order of the chunk. A different order rounds
    ///         differently, so the heat-capacity cache can be different from the cache of the chunk writer. The result
    ///         agrees bit for bit with the run form
    ///         <see cref="AddHeatCapacity(ReadOnlySpan{float}, float, Span{float}, Span{float})" />.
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
    ///     Work space that is not shorter than <paramref name="moles" />. The method overwrites it.
    /// </param>
    /// <param name="heatCapacity">
    ///     The sum of the previous channels for each voxel, in joules per kelvin (J/K). The method adds to it directly,
    ///     so clear it before the first channel. It must be as long as <paramref name="moles" />.
    /// </param>
    /// <remarks>
    ///     Each voxel gets the bits of <see cref="AddHeatCapacity(float, float, float)" />. Call it one time for each
    ///     channel, in the channel order of the chunk. The method vectorizes across voxels only, so each voxel adds its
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
    ///     The energy that the gas gets relative to <paramref name="temperature" />, in joules (J). It is the heat
    ///     added plus <c>Δn · Cv · (T_in − T)</c> for each amount of gas <c>Δn</c> that flows in at <c>T_in</c>. Gas
    ///     that flows out goes at <paramref name="temperature" />, so it adds nothing. A loss is negative.
    /// </param>
    /// <param name="fallbackTemperature">
    ///     The configuration's <see cref="AtmosConfigSnapshot.DefaultTemperatureFallback" />, in kelvins (K).
    ///     It must be finite and positive.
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
    ///         temperature from a total energy less than the kinetic energy gets the same value. The clamp adds
    ///         approximately <c>C · fallbackTemperature</c> of energy.
    ///     </para>
    ///     <para>
    ///         A result that is not finite gives <paramref name="temperature" />, so a NaN or infinite
    ///         <paramref name="heat" /> does not change the temperature.
    ///     </para>
    ///     <para>
    ///         When gas only flows out of a voxel, the gas gets a zero <paramref name="heat" /> and keeps its
    ///         temperature bit for bit, also when almost no gas stays. Do not calculate
    ///         <c>
    ///             (C_old · T + ΔU) /
    ///             C_new
    ///         </c>
    ///         . When almost all gas flows out of a voxel, that blend divides the rounding error of
    ///         <c>
    ///             C_old ·
    ///             T − Σ debits
    ///         </c>
    ///         by a heat capacity near zero. The temperature can then be incorrect by hundreds of
    ///         kelvins.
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

    /// <summary>
    ///     Gets the temperature of gas that changes its volume adiabatically: <c>T · (V_old / V_new)^(N·R/C)</c>, in
    ///     double.
    /// </summary>
    /// <remarks>
    ///     <c>N·R/C</c> is <c>γ − 1</c> of the mixture, because <c>C_p = C_v + R</c> for each ideal gas. Air at half the
    ///     volume goes from 300 K to about 396 K. A voxel without moles or heat capacity, and a result that is not
    ///     finite and positive, keep <paramref name="temperature" />.
    /// </remarks>
    [return: Quantity("temperature")]
    internal static Kelvin TemperatureAfterVolumeChange(
        [Quantity("temperature")] Kelvin temperature,
        [Quantity("amount")] Mole totalMoles,
        [Quantity("heatCapacity")] JoulePerKelvin heatCapacity,
        [Quantity("volume")] CubicMetre oldVolume,
        [Quantity("volume")] CubicMetre newVolume)
    {
        if (!(totalMoles > 0f) || !(heatCapacity > 0f))
            return temperature;

        Scalar64 exponent = (double)totalMoles * AtmosPhysicalConstants.MolarGasConstant / heatCapacity;
        Scalar64 volumeRatio = (double)oldVolume / newVolume;
        Kelvin result = (Kelvin)(temperature * SimMath.Pow(volumeRatio, exponent));
        return result > 0f && float.IsFinite(result) ? result : temperature;
    }

    /// <summary>
    ///     Gets the amount of one gas that no longer fits when a voxel shrinks at constant pressure and temperature:
    ///     <c>n · (1 − V_new / V_old)</c>, in double, rounded to float.
    /// </summary>
    /// <returns>The amount, in moles. It is 0 for a growth and for a channel without gas.</returns>
    /// <remarks>
    ///     A <see cref="GasVolumeMode.Displace" /> change pools this amount for the receivers and removes the same amount
    ///     from the voxel, so the two agree bit for bit.
    /// </remarks>
    [return: Quantity("amount")]
    internal static Mole MolesLeavingVolume(
        [Quantity("amount")] Mole moles,
        [Quantity("volume")] CubicMetre oldVolume,
        [Quantity("volume")] CubicMetre newVolume)
    {
        if (!(moles > 0f) || !(newVolume < oldVolume))
            return 0f;

        Scalar64 leavingFraction = 1d - (double)newVolume / oldVolume;
        return (Mole)(moles * leavingFraction);
    }
}