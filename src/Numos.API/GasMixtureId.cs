using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     Identifies one standalone <see cref="GasMixture" /> in a world.
/// </summary>
/// <param name="Slot">Part of the identifier. Save it and give it to Numos with no change.</param>
/// <param name="Generation">
///     Part of the identifier. Save it and give it to Numos with no change. It is not zero in an identifier that Numos
///     issued.
/// </param>
/// <remarks>
///     <para>
///         The value contains no object reference, so a host can save it with its own entity data. It continues to
///         identify the mixture across a restore, a load, and a replay, but only in the world, or the timeline of
///         worlds, that issued it. Give it to <see cref="AtmosWorld.TryGetGasMixture" /> to get a handle.
///     </para>
///     <para>
///         The identifier of a disposed mixture does not identify a different mixture. The default value identifies no
///         mixture.
///     </para>
/// </remarks>
[PublicAPI]
public readonly record struct GasMixtureId(int Slot, uint Generation) : IComparable<GasMixtureId>
{
    /// <summary>
    ///     Gets whether this value could have been issued by a mixture pool.
    /// </summary>
    public bool IsValid => Slot >= 0 && Generation != 0;

    /// <summary>
    ///     Compares slots first, then generations, so a sorted list follows the pool's slot order.
    /// </summary>
    /// <param name="other">The identifier to compare.</param>
    /// <returns>
    ///     A negative value when this identifier sorts first, zero when the identifiers match, or a positive value when
    ///     <paramref name="other" /> sorts first.
    /// </returns>
    public int CompareTo(GasMixtureId other)
    {
        int slot = Slot.CompareTo(other.Slot);
        return slot != 0 ? slot : Generation.CompareTo(other.Generation);
    }
}
