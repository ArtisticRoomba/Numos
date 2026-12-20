using Numos.CoreSim;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Stores the coefficients for one gas in reaction ID order.
/// </summary>
internal sealed class GasReactionData
{
    private readonly List<(int ReactionId, float Net)> _changes = [];

    // The limiter scales every reaction that lists the gas as an input, even if its coefficient is zero.
    // Counting the output here would hide an overdraw when the same gas appears on both sides.
    internal List<(int ReactionId, float Consumed)> ConsumingReactions { get; } = [];

    internal static bool AppendChanges(
        GasRegistrySnapshot registry, GasReactionData[] gasData, int reactionId,
        ReadOnlySpan<KeyValuePair<GasProperties, float>> input, ReadOnlySpan<KeyValuePair<GasProperties, float>> output)
    {
        bool consumesAnything = false;
        int i = 0;
        int j = 0;
        while (i < input.Length || j < output.Length)
        {
            int order = i == input.Length ? 1
                : j == output.Length ? -1
                : string.CompareOrdinal(input[i].Key.Name, output[j].Key.Name);
            string name = order <= 0 ? input[i].Key.Name : output[j].Key.Name;
            var gas = gasData[registry.GasIdToIndex(name)];
            float consumed = order <= 0 ? input[i++].Value : 0f;
            float produced = order >= 0 ? output[j++].Value : 0f;
            gas._changes.Add((reactionId, produced - consumed));
            if (order <= 0)
            {
                gas.ConsumingReactions.Add((reactionId, -consumed));
                consumesAnything |= consumed > 0f;
            }
        }

        return consumesAnything;
    }

    internal Mole ApplyChanges(Mole moles, ReadOnlySpan<Mole> extents)
    {
        // Round the product before adding it. Even a zero extent can multiply an infinite coefficient.
        foreach (var (reactionId, net) in _changes)
            moles = net * extents[reactionId] + moles;

        // Each omitted reaction adds +0 because its extent is finite and nonnegative. One such addition
        // rules out a final -0 under round-to-nearest, wherever it occurs in the sum.
        return _changes.Count < extents.Length ? moles + 0f : moles;
    }

    internal static void ValidateNames<TValue>(
        IEnumerable<KeyValuePair<GasProperties, TValue>> entries, IGasRegistry registry)
    {
        ValidateNames(entries.Select(static entry => entry.Key), registry);
    }

    /// <summary>
    ///     Copies <paramref name="entries" /> and sorts the copy by gas name, in ordinal order.
    /// </summary>
    /// <remarks>
    ///     A reaction sorts its constructor arguments with this method and enumerates the copy. After a restore, its
    ///     frozen collections can enumerate in a different order, so the reaction does not enumerate them.
    /// </remarks>
    internal static KeyValuePair<GasProperties, TValue>[] SortByName<TValue>(
        IEnumerable<KeyValuePair<GasProperties, TValue>> entries)
    {
        return [.. entries.OrderBy(static entry => entry.Key.Name, StringComparer.Ordinal)];
    }

    internal static void ValidateNames(IEnumerable<GasProperties> gases, IGasRegistry registry, bool unique = true)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gas in gases)
        {
            registry.GasIdToIndex(gas.Name);
            if (!names.Add(gas.Name) && unique)
                throw new ArgumentException($"Reaction contains duplicate definitions of gas '{gas.Name}'.");
        }
    }
}