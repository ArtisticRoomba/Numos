using Numos.API;
using Numos.CoreSim.State;

namespace FireMod;

/// <summary>
/// Per-chunk fire state that <see cref="FireSolver"/> keeps.
/// </summary>
[ChunkComponent("fire-mod/fire", ClearOnVacuum = true)]
public partial struct Fire
{
    /// <summary>
    /// Stores the time in seconds that the temperature stays higher than the ignition temperature and the pressure
    /// stays positive. A burn or a vacuum clear resets the time.
    /// The exposure pass also resets the time if the temperature is less than or equal to the threshold or the
    /// pressure is zero or less.
    /// </summary>
    [NumosSerialize]
    public float Exposure;

    /// <summary>
    /// Counts the burns in the chunk. A full chunk vacuum clear resets the count.
    /// </summary>
    [NumosSerialize, PerChunk]
    public int BurnCount;
}