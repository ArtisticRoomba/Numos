using System.Globalization;
using Numos.CoreSim;

namespace Numos.Workbench;

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Lists the configured gas reactions.
    /// </summary>
    /// <returns>One definition per reaction. A definition's index is its reaction id.</returns>
    /// <remarks>
    ///     A project must be open. The timeline can inspect history.
    /// </remarks>
    public IReadOnlyList<ReactionDefinition> GetReactions()
    {
        return ReactionDefinitions.FromConfig(RequireConfig());
    }

    /// <summary>
    ///     Adds a gas reaction and applies the configuration as one operation.
    /// </summary>
    /// <param name="definition">The reaction.</param>
    /// <returns>
    ///     The new reaction id. A linear reaction goes after the other linear reactions, so the standard reactions
    ///     after it move up by one.
    /// </returns>
    /// <exception cref="ArgumentException">The definition fails <see cref="ReactionDefinitions.Validate" />.</exception>
    /// <exception cref="InvalidOperationException">No project is open or the timeline inspects history.</exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new reactions.</exception>
    public int AddReaction(ReactionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        int reactionId = EditReactions(
            "add the reaction",
            definition,
            reactions =>
            {
                reactions.Add(definition);
                return definition;
            });

        Info($"Added {definition.Kind.ToString().ToLowerInvariant()} reaction {reactionId} " +
             $"({ReactionDefinitions.FormatEquation(definition, RequireConfig().GasRegistry.ToArray())}).");
        return reactionId;
    }

    /// <summary>
    ///     Replaces a gas reaction and applies the configuration as one operation.
    /// </summary>
    /// <param name="reactionId">The id of the reaction to replace.</param>
    /// <param name="definition">The new definition.</param>
    /// <returns>
    ///     The reaction ID after the edit. It can change when the kind changes, because linear reactions come before
    ///     standard reactions.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reactionId" /> names no reaction.</exception>
    /// <exception cref="ArgumentException">The definition fails <see cref="ReactionDefinitions.Validate" />.</exception>
    /// <exception cref="InvalidOperationException">No project is open or the timeline inspects history.</exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new reactions.</exception>
    public int SetReaction(int reactionId, ReactionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ReactionDefinition before = null!;
        int newId = EditReactions(
            $"update reaction {reactionId}",
            definition,
            reactions =>
            {
                RequireReactionId(reactionId, reactions.Count);
                before = reactions[reactionId];
                reactions[reactionId] = definition;
                return definition;
            });

        var gases = RequireConfig().GasRegistry.ToArray();
        var after = GetReactions()[newId];
        string changes = DescribeReactionChanges(before, after, gases, gases);
        string identity = newId == reactionId ? $"Reaction {reactionId}" : $"Reaction {reactionId} (now {newId})";
        Info(changes.Length == 0 ? $"{identity} already matches the requested definition." : $"{identity}. {changes}");

        return newId;
    }

    /// <summary>
    ///     Removes a gas reaction and applies the configuration as one operation.
    /// </summary>
    /// <param name="reactionId">The id of the reaction to remove. Every later reaction id moves down by one.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="reactionId" /> names no reaction.</exception>
    /// <exception cref="InvalidOperationException">No project is open or the timeline inspects history.</exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new reactions.</exception>
    public void RemoveReaction(int reactionId)
    {
        ReactionDefinition removed = null!;
        EditReactions(
            $"remove reaction {reactionId}",
            null,
            reactions =>
            {
                RequireReactionId(reactionId, reactions.Count);
                removed = reactions[reactionId];
                reactions.RemoveAt(reactionId);
                return null;
            });

        Info($"Removed reaction {reactionId} ({ReactionDefinitions.FormatEquation(removed, RequireConfig().GasRegistry.ToArray())}).");
    }

    private static string DescribeReactionChanges(
        ReactionDefinition before, ReactionDefinition after,
        IReadOnlyList<GasProperties> oldGases, IReadOnlyList<GasProperties> newGases)
    {
        var changes = new List<string>();
        AddChange("Equation", ReactionDefinitions.FormatEquation(before, oldGases), ReactionDefinitions.FormatEquation(after, newGases));
        AddChange("Energy balance", Number(before.EnergyBalance, " J/mol"), Number(after.EnergyBalance, " J/mol"));
        if (before.RequiresIgnition != after.RequiresIgnition)
            changes.Add(after.RequiresIgnition ? "Enabled the ignition requirement." : "Removed the ignition requirement.");

        if (before.Kind != after.Kind)
            changes.Add($"Rate law changed from {before.Kind.ToString().ToLowerInvariant()} to {after.Kind.ToString().ToLowerInvariant()}.");

        if (after.Kind == ReactionKind.Standard)
        {
            bool hadStandardRate = before.Kind == ReactionKind.Standard;
            AddChange("Arrhenius factor", hadStandardRate ? Number(before.ArrheniusFactor) : null, Number(after.ArrheniusFactor));
            AddChange("Activation energy", hadStandardRate ? Number(before.ActivationEnergy, " J/mol") : null,
                Number(after.ActivationEnergy, " J/mol"));
            AddChange("Rate exponents", hadStandardRate ? Exponents(before.Exponents, oldGases) : null,
                Exponents(after.Exponents, newGases));
        }
        else
        {
            bool hadLinearRate = before.Kind == ReactionKind.Linear;
            AddChange("Low temperature rate", hadLinearRate ? RatePoint(before.LowTemperature, before.LowSpeed, before.LowStrict) : null,
                RatePoint(after.LowTemperature, after.LowSpeed, after.LowStrict));
            AddChange("High temperature rate", hadLinearRate ? RatePoint(before.HighTemperature, before.HighSpeed, before.HighStrict) : null,
                RatePoint(after.HighTemperature, after.HighSpeed, after.HighStrict));
            AddChange("Speed factors", hadLinearRate ? SpeedFactors(before.SpeedFactors, oldGases) : null,
                SpeedFactors(after.SpeedFactors, newGases));
        }

        return string.Join(" ", changes);

        void AddChange(string label, string? oldValue, string newValue)
        {
            if (oldValue == null)
                changes.Add($"{label} set to {newValue}.");
            else if (oldValue != newValue)
                changes.Add($"{label} changed from {oldValue} to {newValue}.");
        }

        static string Exponents(IReadOnlyList<ReactionGasAmount> exponents, IReadOnlyList<GasProperties> gases) => exponents.Count == 0
            ? "none"
            : string.Join(", ", exponents.Select(exponent => $"{gases[exponent.GasId].Name} {Number(exponent.Value)}"));

        static string SpeedFactors(IReadOnlyList<ReactionSpeedFactor> factors, IReadOnlyList<GasProperties> gases) => factors.Count == 0
            ? "none"
            : string.Join(", ", factors.Select(factor =>
                $"{gases[factor.GasId].Name} ({FactorPoint(factor.LowBound, factor.LowFactor, factor.LowStrict)} to " +
                $"{FactorPoint(factor.HighBound, factor.HighFactor, factor.HighStrict)})"));

        static string RatePoint(float temperature, float rate, bool strict) =>
            $"{Number(rate, " mol/(m³·s)")} at {Number(temperature, " K")}{(strict ? " (strict)" : "")}";

        static string FactorPoint(float bound, float factor, bool strict) =>
            $"{Number(factor)} at {Number(bound, " mol/m³")}{(strict ? " (strict)" : "")}";

        static string Number(float value, string unit = "") => value.ToString("G", CultureInfo.InvariantCulture) + unit;
    }

    /// <summary>
    ///     Validates, edits the reaction list, and applies it through <see cref="ApplyConfigChange" />.
    /// </summary>
    /// <returns>The id of the definition <paramref name="edit" /> returns, or -1 when it returns none.</returns>
    private int EditReactions(
        string action, ReactionDefinition? definition, Func<List<ReactionDefinition>, ReactionDefinition?> edit)
    {
        var config = RequireConfig();
        try
        {
            ThrowIfInspecting();
            if (definition != null &&
                ReactionDefinitions.Validate(definition, config.GasRegistry.Count) is { } error)
            {
                throw new ArgumentException(error, nameof(definition));
            }

            var reactions = ReactionDefinitions.FromConfig(config).ToList();
            var target = edit(reactions);

            // Ids are positions with linear reactions first, so order by kind the way GasReactionConfig does.
            var ordered = reactions.Where(static reaction => reaction.Kind == ReactionKind.Linear)
                .Concat(reactions.Where(static reaction => reaction.Kind != ReactionKind.Linear))
                .ToArray();

            ApplyConfigChange(
                c => NumosToolDefaults.SetReactions(ordered, c),
                action);

            return target == null ? -1 : Array.FindIndex(ordered, reaction => ReferenceEquals(reaction, target));
        }
        catch (Exception exception) when (exception is not ConfigurationRejectedException)
        {
            Failed($"Could not {action}", exception);
            throw;
        }
    }

    private static void RequireReactionId(int reactionId, int count)
    {
        if (reactionId < 0 || reactionId >= count)
            throw new ArgumentOutOfRangeException(nameof(reactionId), $"Reaction id {reactionId} does not exist.");
    }
}
