using System.Collections.Frozen;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     A gas reaction whose speed comes from piecewise-linear functions of temperature and gas amount instead of a
///     standard rate equation.
/// </summary>
/// <remarks>
///     Cheaper to evaluate and easier to set up than <see cref="StandardGasReaction" />, at the cost of realism.
/// </remarks>
public readonly partial record struct LinearGasReaction
{
    /// <summary>
    ///     Creates a linear reaction. The rate constant is a straight line through
    ///     (<paramref name="lowTemperatureBound" />, <paramref name="lowTempSpeed" />) and
    ///     (<paramref name="highTemperatureBound" />, <paramref name="highTempSpeed" />).
    /// </summary>
    /// <param name="input">Moles of each reactant consumed per reaction.</param>
    /// <param name="output">Moles of each product produced per reaction.</param>
    /// <param name="energyBalance">
    ///     Joules released (positive) or absorbed (negative) per mole of reaction, i.e. per mole of whichever
    ///     reactant has a coefficient of one.
    /// </param>
    /// <param name="lowTemperatureBound">Temperature of the line's lower point, in kelvins (K).</param>
    /// <param name="highTemperatureBound">Temperature of the line's upper point, in kelvins (K).</param>
    /// <param name="lowTempSpeed">Rate in mol/(m³·s) at <paramref name="lowTemperatureBound" />.</param>
    /// <param name="highTempSpeed">Rate in mol/(m³·s) at <paramref name="highTemperatureBound" />.</param>
    /// <param name="lowStrict">
    ///     When <see langword="true" />, the reaction stops below <paramref name="lowTemperatureBound" />.
    ///     When <see langword="false" />, the line is extrapolated.
    /// </param>
    /// <param name="highStrict">
    ///     When <see langword="true" />, the reaction stops above <paramref name="highTemperatureBound" />.
    ///     When <see langword="false" />, the line is extrapolated.
    /// </param>
    /// <param name="speedFactors">Multipliers on the rate constant that depend on the amount of specific gases.</param>
    /// <param name="requiresIgnition">
    ///     <see langword="true" /> if the reaction's heat can start or increase a flame. For an active flame, the
    ///     solver calculates the rate at the flame temperature and multiplies it by the mean flame fraction for the
    ///     step. The solver uses the larger of that rate and the bulk rate at the voxel temperature. A mixture with
    ///     sufficient heat can react and start a flame without an ignition source.
    /// </param>
    public LinearGasReaction(
        IDictionary<GasProperties, float> input, IDictionary<GasProperties, float> output,
        [Quantity("molarEnergy")] JoulePerMole energyBalance,
        [Quantity("temperature")] Kelvin lowTemperatureBound,
        [Quantity("temperature")] Kelvin highTemperatureBound,
        [Quantity("concentrationPerSecond")] ConcentrationPerSecond lowTempSpeed,
        [Quantity("concentrationPerSecond")] ConcentrationPerSecond highTempSpeed,
        bool lowStrict, bool highStrict, ISet<LinearSpeedFactor> speedFactors,
        bool requiresIgnition = false)
    {
        Input = input.ToFrozenDictionary();
        Output = output.ToFrozenDictionary();
        EnergyBalance = energyBalance;
        LowTemperatureBound = lowTemperatureBound;
        HighTemperatureBound = highTemperatureBound;
        LowTempSpeed = lowTempSpeed;
        HighTempSpeed = highTempSpeed;
        LowStrict = lowStrict;
        HighStrict = highStrict;
        SpeedFactors = speedFactors.ToFrozenSet();
        RequiresIgnition = requiresIgnition;
        BoundaryRange = HighTemperatureBound - LowTemperatureBound;
        SpeedRange = HighTempSpeed - LowTempSpeed;
        InputByName = GasReactionData.SortByName(input);
        OutputByName = GasReactionData.SortByName(output);
        OrderedSpeedFactors =
        [
            .. speedFactors.OrderBy(static factor => factor.Gas.Name, StringComparer.Ordinal)
                .ThenBy(static factor => factor.OrderKey),
        ];
    }

    /// <summary>
    ///     Moles of each reactant consumed per reaction.
    /// </summary>
    [NumosSerialize]
    private FrozenDictionary<GasProperties, float> Input { get; }

    /// <summary>
    ///     Moles of each product produced per reaction.
    /// </summary>
    [NumosSerialize]
    private FrozenDictionary<GasProperties, float> Output { get; }

    /// <summary>
    ///     Joules released (positive) or absorbed (negative) per mole of reaction.
    /// </summary>
    /// <remarks>
    ///     Per mole of whichever reactant has a coefficient of one, so for 2H₂ + O₂ -> 2H₂O it is the energy released
    ///     per mole of oxygen consumed.
    /// </remarks>
    [NumosSerialize]
    internal JoulePerMole EnergyBalance { get; }

    [NumosSerialize]
    private Kelvin LowTemperatureBound { get; }
    [NumosSerialize]
    private Kelvin HighTemperatureBound { get; }

    [NumosSerialize]
    private ConcentrationPerSecond LowTempSpeed { get; }
    [NumosSerialize]
    private ConcentrationPerSecond HighTempSpeed { get; }

    private Kelvin BoundaryRange { get; }

    private ConcentrationPerSecond SpeedRange { get; }

    /// <summary>
    ///     The entries of <see cref="Input" />, sorted by <see cref="GasReactionData.SortByName{TValue}" />.
    /// </summary>
    private KeyValuePair<GasProperties, float>[] InputByName { get; }

    /// <summary>
    ///     The entries of <see cref="Output" />, sorted by gas name as for <see cref="InputByName" />.
    /// </summary>
    private KeyValuePair<GasProperties, float>[] OutputByName { get; }

    /// <summary>
    ///     The entries of <see cref="SpeedFactors" />, sorted by gas name and then by
    ///     <see cref="LinearSpeedFactor.OrderKey" />, as for <see cref="InputByName" />.
    /// </summary>
    private LinearSpeedFactor[] OrderedSpeedFactors { get; }

    /// <summary>
    ///     Whether the rate is zero below <see cref="LowTemperatureBound" /> instead of extrapolated.
    /// </summary>
    [NumosSerialize]
    private bool LowStrict { get; }

    /// <summary>
    ///     Whether the rate is zero above <see cref="HighTemperatureBound" /> instead of extrapolated.
    /// </summary>
    [NumosSerialize]
    private bool HighStrict { get; }

    [NumosSerialize]
    private FrozenSet<LinearSpeedFactor> SpeedFactors { get; }

    /// <summary>
    ///     Whether the reaction should use the ignition system.
    /// </summary>
    [NumosSerialize]
    internal bool RequiresIgnition { get; }

    private static float EvalLinear(
        float value, float boundaryRange, float lowBound, bool lowStrict, bool highStrict,
        float valAtLow, float speedRange)
    {
        // t is 0 at the low bound and 1 at the high bound; outside [0, 1] the line is extrapolated unless strict.
        float t = (value - lowBound) / boundaryRange;
        if (float.IsNaN(t)) return 0;

        if (t < 0f)
        {
            if (lowStrict)
                return 0;
        }
        else if (t > 1f)
        {
            if (highStrict)
                return 0;
        }

        return valAtLow + speedRange * t;
    }

    /// <summary>
    ///     Evaluates the temperature line at <paramref name="temperatureKelvin" />, before any speed factors.
    /// </summary>
    /// <param name="temperatureKelvin">Mixture temperature, in kelvins (K).</param>
    /// <returns>
    ///     Rate in mol/(m³·s), or zero outside a strict bound. Can be negative if the line is extrapolated past
    ///     zero. The reaction solver treats nonpositive rates as no reaction.
    /// </returns>
    internal ConcentrationPerSecond GetRateConstantForTemperature(Kelvin temperatureKelvin)
    {
        return EvalLinear(
            temperatureKelvin,
            BoundaryRange,
            LowTemperatureBound,
            LowStrict,
            HighStrict,
            LowTempSpeed,
            SpeedRange);
    }

    /// <summary>
    ///     Computes the reaction speed for a mixture: the temperature rate constant multiplied by every speed factor.
    /// </summary>
    /// <param name="gasMolarities">Concentration of each gas, in mol/m³, matching the speed factors' bounds.</param>
    /// <param name="temperature">Mixture temperature, in kelvins (K).</param>
    /// <returns>
    ///     Reaction rate in mol/(m³·s), or zero when the rate constant or any speed factor is zero, negative, or not
    ///     a normal float.
    /// </returns>
    [return: Quantity("concentrationPerSecond")]
    public ConcentrationPerSecond GetReactionSpeed(
        IDictionary<GasProperties, float> gasMolarities,
        [Quantity("temperature")] Kelvin temperature)
    {
        ConcentrationPerSecond rateConstant = GetRateConstantForTemperature(temperature);
        if (!float.IsNormal(rateConstant) || rateConstant <= 0f)
            return 0;

        // Uses the solver's per-factor math, so passing the solver's concentrations reproduces its rate exactly.
        ConcentrationPerSecond64 result = rateConstant;
        foreach (var factor in OrderedSpeedFactors)
        {
            gasMolarities.TryGetValue(factor.Gas, out float molarity);
            result = ApplyFactor(result, factor.GetFactor(molarity));
            if (result == 0)
                return 0;
        }

        return (ConcentrationPerSecond)result;
    }

    /// <summary>
    ///     Multiplies <paramref name="speed" /> by one speed factor, or returns zero when the factor is zero,
    ///     negative, or not a normal float.
    /// </summary>
    internal static ConcentrationPerSecond64 ApplyFactor(ConcentrationPerSecond64 speed, float factor)
    {
        return float.IsNormal(factor) && factor > 0f ? speed * factor : 0;
    }
}