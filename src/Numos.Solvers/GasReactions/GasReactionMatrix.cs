using CommunityToolkit.HighPerformance;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     The dense stoichiometric matrix S of a configuration's reactions. The change of the mixture in unit time is
///     <c>S &#183; reactionSpeeds</c>.
/// </summary>
/// <remarks>
///     The storage is reaction-major, so <see cref="GetReactionRow" /> returns the column of S for one reaction as a
///     continuous span. Numos builds the matrix one time for each configuration, and after that it is read-only, so all
///     workers can read it.
/// </remarks>
internal sealed class GasReactionMatrix
{
    private readonly Mole[] _changesByReaction;

    internal GasReactionMatrix(GasReactionData[] gasReactionData, int reactionCount)
    {
        GasCount = gasReactionData.Length;
        ReactionCount = reactionCount;
        _changesByReaction = new Mole[reactionCount * GasCount];

        // Span2D makes the [reaction, gas] shape explicit while building.
        // The hot path below reads contiguous rows straight from the reaction-major backing array.
        Span2D<Mole> changes = _changesByReaction.AsSpan().AsSpan2D(reactionCount, GasCount);
        for (int gasId = 0; gasId < GasCount; gasId++)
        {
            Mole[] gasChanges = gasReactionData[gasId].Changes;
            for (int reactionId = 0; reactionId < reactionCount; reactionId++)
                changes[reactionId, gasId] = gasChanges[reactionId];
        }
    }

    internal int GasCount { get; }
    internal int ReactionCount { get; }

    /// <summary>
    ///     Every gas's mole change for one reaction, in gas-ID order.
    /// </summary>
    internal ReadOnlySpan<Mole> GetReactionRow(int reactionId)
    {
        return _changesByReaction.AsSpan(reactionId * GasCount, GasCount);
    }
}