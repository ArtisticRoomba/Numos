using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Euler;

/// <summary>
///     Holds the acoustic scaling factor that the <c>euler-flow</c> stage last wrote a chunk's momentum with.
/// </summary>
/// <remarks>
///     <para>
///         Stored momentum is always real momentum. The stage needs the factor to decide how much of a scaled velocity
///         to carry when the factor changes between calls (see <see cref="EulerFlowConfig.MaxSoundSpeedReduction" />).
///         Waking, sleeping, injecting gas, and vacuuming leave it alone, because the carried velocity is still there.
///     </para>
///     <para>
///         Read and write the factor through <see cref="GetScale" /> and <see cref="SetScale" />. A chunk without
///         storage, or with a stored value below 1 or NaN, has a factor of 1, which means real momentum.
///     </para>
/// </remarks>
[ChunkComponent("numos/euler-flow/acoustic")]
public partial struct EulerAcoustic
{
    /// <summary>
    ///     The stored factor α. Use <see cref="GetScale" /> to read it.
    /// </summary>
    [NumosSerialize, PerChunk] public float Scale;

    /// <summary>
    ///     Gets the acoustic scaling factor of a chunk.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <returns>The stored factor, or 1 when the chunk has no storage or the stored value is below 1 or NaN.</returns>
    /// <remarks>The call never creates storage.</remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public static float GetScale(AtmosSolverChunk chunk)
    {
        if (!chunk.TryGet(Fields.Scale, out var scale))
            return 1f;

        float value = scale[0];
        return value >= 1f ? value : 1f;
    }

    /// <summary>
    ///     Sets the acoustic scaling factor of a chunk.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <param name="scale">The factor, at least 1.</param>
    /// <remarks>
    ///     A factor of 1 on a chunk without storage creates none, because the chunk already reads as 1. Any other value
    ///     creates the storage on first use. A stored value with different bits marks the chunk changed
    ///     (<see cref="AtmosSolverChunk.MarkChanged" />). The write is not recorded, so call it only from a
    ///     deterministic stage.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public static void SetScale(AtmosSolverChunk chunk, float scale)
    {
        if (chunk.TryGet(Fields.Scale, out var stored))
        {
            if (BitConverter.SingleToInt32Bits(stored[0]) == BitConverter.SingleToInt32Bits(scale))
                return;

            stored[0] = scale;
            chunk.MarkChanged();
            return;
        }

        if (scale != 1f)
            chunk.Get(Fields.Scale)[0] = scale;
    }
}
