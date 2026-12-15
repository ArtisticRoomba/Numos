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
    /// Stores how long, in seconds, the temperature has stayed above the ignition threshold while pressure remained
    /// positive. A burn, vacuum clear, or exposure pass that finds either condition unmet resets the time.
    /// </summary>
    [NumosSerialize]
    public float Exposure;

    /// <summary>
    /// Counts the burns in the chunk. A full chunk vacuum clear resets the count.
    /// </summary>
    [NumosSerialize, PerChunk]
    public int BurnCount;
}