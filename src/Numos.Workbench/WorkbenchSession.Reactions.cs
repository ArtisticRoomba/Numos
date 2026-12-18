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

        Info($"Added {definition.Kind.ToString().ToLowerInvariant()} reaction {reactionId}.");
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
        int newId = EditReactions(
            $"update reaction {reactionId}",
            definition,
            reactions =>
            {
                RequireReactionId(reactionId, reactions.Count);
                reactions[reactionId] = definition;
                return definition;
            });

        Info(newId == reactionId
            ? $"Updated reaction {reactionId}."
            : $"Updated reaction {reactionId}. Its id is now {newId}.");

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
        EditReactions(
            $"remove reaction {reactionId}",
            null,
            reactions =>
            {
                RequireReactionId(reactionId, reactions.Count);
                reactions.RemoveAt(reactionId);
                return null;
            });

        Info($"Removed reaction {reactionId}.");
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
                throw new ArgumentException($"Could not {action}: {error}", nameof(definition));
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
            Failed("Could not edit the reactions", exception);
            throw;
        }
    }

    private static void RequireReactionId(int reactionId, int count)
    {
        if (reactionId < 0 || reactionId >= count)
            throw new ArgumentOutOfRangeException(nameof(reactionId), $"Reaction id {reactionId} does not exist.");
    }
}
