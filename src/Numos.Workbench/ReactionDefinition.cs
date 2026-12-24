using System.Globalization;
using System.Text;
using Numos.CoreSim;

namespace Numos.Workbench;

/// <summary>
///     The rate law of a <see cref="ReactionDefinition" />.
/// </summary>
public enum ReactionKind
{
    /// <summary>
    ///     The rate is a straight line in temperature, scaled by gas speed factors.
    /// </summary>
    Linear,

    /// <summary>
    ///     The rate is an Arrhenius constant times a power of each gas
    ///     concentration.
    /// </summary>
    Standard
}

/// <summary>
///     A gas id paired with one number, such as a stoichiometric coefficient or a rate exponent.
/// </summary>
/// <param name="GasId">The registered gas id.</param>
/// <param name="Value">The number for that gas. Coefficients are in moles per mole of reaction.</param>
public readonly record struct ReactionGasAmount(int GasId, float Value);

/// <summary>
///     One speed factor of a linear reaction, keyed by gas id instead of <see cref="GasProperties" />.
/// </summary>
/// <param name="GasId">The registered gas id whose concentration drives the factor.</param>
/// <param name="LowBound">The concentration at the line's low endpoint, in mol/m³.</param>
/// <param name="HighBound">The concentration at the line's high endpoint, in mol/m³.</param>
/// <param name="LowFactor">The rate multiplier at <paramref name="LowBound" />.</param>
/// <param name="HighFactor">The rate multiplier at <paramref name="HighBound" />.</param>
/// <param name="LowStrict">Whether the factor is zero past the low endpoint, away from the high endpoint.</param>
/// <param name="HighStrict">Whether the factor is zero past the high endpoint, away from the low endpoint.</param>
public readonly record struct ReactionSpeedFactor(
    int GasId,
    float LowBound,
    float HighBound,
    float LowFactor,
    float HighFactor,
    bool LowStrict,
    bool HighStrict);

/// <summary>
///     An editable, gas-id-based copy of one linear or standard gas reaction.
/// </summary>
/// <remarks>
///     <para>
///         Solver reactions name their gases by <see cref="GasProperties" />. A definition uses registry ids, so a
///         front end can edit it without holding gas records.
///     </para>
///     <para>
///         <see cref="Kind" /> decides which members apply. Two definitions are equal when every member is equal.
///         Lists compare element by element.
///     </para>
/// </remarks>
public sealed record ReactionDefinition
{
    /// <summary>
    ///     The rate law.
    /// </summary>
    public ReactionKind Kind { get; init; }

    /// <summary>
    ///     Moles of each reactant consumed per mole of reaction. A valid definition has at least one.
    /// </summary>
    public IReadOnlyList<ReactionGasAmount> Inputs { get; init; } = [];

    /// <summary>
    ///     Moles of each product made per mole of reaction.
    /// </summary>
    public IReadOnlyList<ReactionGasAmount> Outputs { get; init; } = [];

    /// <summary>
    ///     Energy released (positive) or absorbed (negative) per mole of reaction, in J/mol.
    /// </summary>
    public float EnergyBalance { get; init; }

    /// <summary>
    ///     Controls whether the solver includes the reaction's energy in the flame model.
    ///     Without an ignition source, a flame can start if the ignition reactions release net energy and the
    ///     calculated flame speed reaches the minimum.
    /// </summary>
    public bool RequiresIgnition { get; init; }

    /// <summary>
    ///     The Arrhenius pre-exponential factor of a standard reaction. Its units depend on the rate law's order.
    /// </summary>
    public float ArrheniusFactor { get; init; }

    /// <summary>
    ///     The molar activation energy of a standard reaction, in J/mol.
    /// </summary>
    public float ActivationEnergy { get; init; }

    /// <summary>
    ///     The rate-equation exponent of each gas in a standard reaction.
    /// </summary>
    public IReadOnlyList<ReactionGasAmount> Exponents { get; init; } = [];

    /// <summary>
    ///     The temperature of a linear reaction's lower rate point, in kelvins (K).
    /// </summary>
    public float LowTemperature { get; init; }

    /// <summary>
    ///     The temperature of a linear reaction's upper rate point, in kelvins (K).
    /// </summary>
    public float HighTemperature { get; init; }

    /// <summary>
    ///     The rate at <see cref="LowTemperature" />, in mol/(m³·s).
    /// </summary>
    public float LowSpeed { get; init; }

    /// <summary>
    ///     The rate at <see cref="HighTemperature" />, in mol/(m³·s).
    /// </summary>
    public float HighSpeed { get; init; }

    /// <summary>
    ///     Whether the rate is zero past the low endpoint, away from the high endpoint.
    /// </summary>
    public bool LowStrict { get; init; }

    /// <summary>
    ///     Whether the rate is zero past the high endpoint, away from the low endpoint.
    /// </summary>
    public bool HighStrict { get; init; }

    /// <summary>
    ///     The rate multipliers of a linear reaction. One gas can have several distinct factors.
    /// </summary>
    public IReadOnlyList<ReactionSpeedFactor> SpeedFactors { get; init; } = [];

    /// <inheritdoc />
    public bool Equals(ReactionDefinition? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        return other != null &&
               Kind == other.Kind &&
               Inputs.SequenceEqual(other.Inputs) &&
               Outputs.SequenceEqual(other.Outputs) &&
               EnergyBalance.Equals(other.EnergyBalance) &&
               RequiresIgnition == other.RequiresIgnition &&
               ArrheniusFactor.Equals(other.ArrheniusFactor) &&
               ActivationEnergy.Equals(other.ActivationEnergy) &&
               Exponents.SequenceEqual(other.Exponents) &&
               LowTemperature.Equals(other.LowTemperature) &&
               HighTemperature.Equals(other.HighTemperature) &&
               LowSpeed.Equals(other.LowSpeed) &&
               HighSpeed.Equals(other.HighSpeed) &&
               LowStrict == other.LowStrict &&
               HighStrict == other.HighStrict &&
               SpeedFactors.SequenceEqual(other.SpeedFactors);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Kind);
        hash.Add(Inputs.Count);
        hash.Add(Outputs.Count);
        hash.Add(EnergyBalance);
        hash.Add(RequiresIgnition);
        hash.Add(ArrheniusFactor);
        hash.Add(ActivationEnergy);
        hash.Add(Exponents.Count);
        hash.Add(LowTemperature);
        hash.Add(HighTemperature);
        hash.Add(LowSpeed);
        hash.Add(HighSpeed);
        hash.Add(LowStrict);
        hash.Add(HighStrict);
        hash.Add(SpeedFactors.Count);
        return hash.ToHashCode();
    }
}

/// <summary>
///     Reads and validates gas reaction definitions.
/// </summary>
/// <remarks>
///     A reaction id is a position in the list that <see cref="FromConfig" /> returns. Linear reactions come first,
///     then standard reactions, the same order the reaction solver uses.
/// </remarks>
public static class ReactionDefinitions
{
    /// <summary>
    ///     Gives the key for the solver configuration that contains the reaction list.
    /// </summary>
    public const string ConfigurationKey = NumosToolDefaults.ReactionConfigurationKey;

    /// <summary>
    ///     Reads the reactions of a configuration.
    /// </summary>
    /// <param name="config">The configuration that contains the reactions.</param>
    /// <returns>
    ///     One definition per reaction in reaction-id order, or an empty list when the configuration has no reactions.
    ///     The gas lists in each definition are sorted by gas id.
    /// </returns>
    /// <exception cref="KeyNotFoundException">A reaction names a gas that the registry does not hold.</exception>
    public static IReadOnlyList<ReactionDefinition> FromConfig(AtmosConfig config)
    {
        return NumosToolDefaults.ReadReactions(config);
    }

    internal static IOrderedEnumerable<ReactionSpeedFactor> OrderSpeedFactors(IEnumerable<ReactionSpeedFactor> factors)
    {
        return factors
            .OrderBy(static factor => factor.GasId)
            .ThenBy(static factor => factor.LowBound)
            .ThenBy(static factor => factor.HighBound)
            .ThenBy(static factor => factor.LowFactor)
            .ThenBy(static factor => factor.HighFactor)
            .ThenBy(static factor => factor.LowStrict)
            .ThenBy(static factor => factor.HighStrict);
    }

    internal static bool IsRegisteredGas(int gasId, int gasCount) => gasId >= 0 && gasId < gasCount;

    internal static bool HasFiniteLine(float lowBound, float highBound, float lowValue, float highValue)
    {
        return float.IsFinite(lowBound) && float.IsFinite(highBound) && float.IsFinite(lowValue) && float.IsFinite(highValue);
    }

    internal static bool HasFiniteStandardParameters(float arrheniusFactor, float activationEnergy)
    {
        return float.IsFinite(arrheniusFactor) && float.IsFinite(activationEnergy);
    }

    internal static ReactionAmountError CheckAmount(float value, bool positive)
    {
        if (!float.IsFinite(value))
            return ReactionAmountError.NonFinite;

        return positive && value <= 0f ? ReactionAmountError.NonPositive : ReactionAmountError.None;
    }

    /// <summary>
    ///     Checks a definition against the rules the reaction solver needs.
    /// </summary>
    /// <param name="definition">The definition to check.</param>
    /// <param name="gasCount">The number of registered gases. Valid gas ids are 0 through this minus 1.</param>
    /// <returns>Why the definition is invalid, or <see langword="null" /> when it is valid.</returns>
    /// <remarks>
    ///     <para>
    ///         A valid definition has at least one input, finite numbers, registered gas ids, and positive input and
    ///         output amounts. A gas appears at most once in the inputs, once in the outputs, and once in the
    ///         exponents.
    ///     </para>
    ///     <para>
    ///         A linear reaction needs different low and high temperatures, and each speed factor needs different
    ///         low and high bounds, because the rate line divides by that difference. Only the members of
    ///         <see cref="ReactionDefinition.Kind" /> are checked.
    ///     </para>
    /// </remarks>
    public static string? Validate(ReactionDefinition definition, int gasCount)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Kind is not (ReactionKind.Linear or ReactionKind.Standard))
            return $"the kind {definition.Kind} is unknown.";

        if (definition.Inputs.Count == 0)
            return "a reaction needs at least one input gas.";

        if (CheckAmounts(definition.Inputs, "input", gasCount, true) is { } inputError)
            return inputError;

        if (CheckAmounts(definition.Outputs, "output", gasCount, true) is { } outputError)
            return outputError;

        if (!float.IsFinite(definition.EnergyBalance))
            return "the energy balance must be finite.";

        if (definition.Kind == ReactionKind.Standard)
        {
            if (!HasFiniteStandardParameters(definition.ArrheniusFactor, definition.ActivationEnergy))
                return "the Arrhenius factor and activation energy must be finite.";

            return CheckAmounts(definition.Exponents, "exponent", gasCount, false);
        }

        if (!HasFiniteLine(definition.LowTemperature, definition.HighTemperature, definition.LowSpeed, definition.HighSpeed))
        {
            return "the temperature bounds and speeds must be finite.";
        }

        if (definition.LowTemperature == definition.HighTemperature)
            return "the low and high temperatures must differ.";

        var seenFactors = new HashSet<ReactionSpeedFactor>();
        foreach (var factor in definition.SpeedFactors)
        {
            if (!seenFactors.Add(factor))
                return $"the same speed factor appears more than once for gas id {factor.GasId}.";

            if (!IsRegisteredGas(factor.GasId, gasCount))
                return $"speed factor gas id {factor.GasId} is not registered.";

            if (!HasFiniteLine(factor.LowBound, factor.HighBound, factor.LowFactor, factor.HighFactor))
            {
                return $"the speed factor for gas id {factor.GasId} must have finite bounds and factors.";
            }

            if (factor.LowBound == factor.HighBound)
                return $"the speed factor for gas id {factor.GasId} needs different low and high bounds.";
        }

        return null;
    }

    /// <summary>
    ///     Writes a definition as a chemical equation, such as <c>2 Hydrogen + Oxygen -> 2 Water Vapour</c>.
    /// </summary>
    /// <param name="definition">The definition.</param>
    /// <param name="gases">The registered gases, indexed by gas id.</param>
    /// <returns>
    ///     The equation. A coefficient of 1 is left out. An unregistered gas id shows as <c>#id</c>, and an empty
    ///     side shows as <c>nothing</c>.
    /// </returns>
    public static string FormatEquation(ReactionDefinition definition, IReadOnlyList<GasProperties> gases)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(gases);
        var builder = new StringBuilder();
        AppendSide(builder, definition.Inputs, gases);
        builder.Append(" -> ");
        AppendSide(builder, definition.Outputs, gases);
        return builder.ToString();
    }

    private static void AppendSide(StringBuilder builder, IReadOnlyList<ReactionGasAmount> amounts, IReadOnlyList<GasProperties> gases)
    {
        if (amounts.Count == 0)
        {
            builder.Append("nothing");
            return;
        }

        for (int i = 0; i < amounts.Count; i++)
        {
            if (i > 0)
                builder.Append(" + ");

            var amount = amounts[i];
            if (amount.Value != 1f)
                builder.Append(amount.Value.ToString("G", CultureInfo.InvariantCulture)).Append(' ');

            if (amount.GasId >= 0 && amount.GasId < gases.Count)
                builder.Append(gases[amount.GasId].Name);
            else
                builder.Append('#').Append(amount.GasId.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static string? CheckAmounts(
        IReadOnlyList<ReactionGasAmount> amounts, string label, int gasCount, bool positive)
    {
        var seen = new HashSet<int>();
        foreach (var amount in amounts)
        {
            if (!IsRegisteredGas(amount.GasId, gasCount))
                return $"{label} gas id {amount.GasId} is not registered.";

            if (!seen.Add(amount.GasId))
                return $"gas id {amount.GasId} appears more than once as an {label}.";

            switch (CheckAmount(amount.Value, positive))
            {
                case ReactionAmountError.NonFinite:
                    return $"the {label} for gas id {amount.GasId} must be finite.";
                case ReactionAmountError.NonPositive:
                    return $"the {label} for gas id {amount.GasId} must be above 0.";
            }
        }

        return null;
    }
}

internal enum ReactionAmountError
{
    None,
    NonFinite,
    NonPositive
}
