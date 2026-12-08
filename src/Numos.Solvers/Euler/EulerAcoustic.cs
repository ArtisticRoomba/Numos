using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Solvers.Euler;

/// <summary>
///     Holds the acoustic scaling factor that the <c>euler-flow</c> stage last wrote a chunk's momentum with.
/// </summary>
/// <remarks>
///     <para>
///         Stored momentum is always real momentum. The stage uses the factor to find how much of a scaled velocity to
///         keep when the factor changes between calls (see <see cref="EulerFlowConfig.MaxSoundSpeedReduction" />). The
///         factor does not change when the chunk wakes, sleeps, gets gas, or becomes a vacuum, because the momentum
///         continues to hold the velocity that the stage keeps.
///     </para>
///     <para>
///         <see cref="GetScale" /> and <see cref="SetScale" /> read and write the factor. A chunk without storage, or
///         with a stored value less than 1 or NaN, has a factor of 1, so its momentum is real momentum.
///     </para>
/// </remarks>
[ChunkComponent("numos/euler-flow/acoustic")]
public partial struct EulerAcoustic
{
    /// <summary>
    ///     The stored factor α. You must read it through <see cref="GetScale" />, because the stored value can be less
    ///     than 1 or NaN.
    /// </summary>
    [NumosSerialize, PerChunk] public float Scale;

    /// <summary>
    ///     Gets the acoustic scaling factor of a chunk.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <returns>
    ///     The stored factor, or 1 when the chunk has no storage or the stored value is less than 1 or NaN.
    /// </returns>
    /// <remarks>The call does not make storage.</remarks>
    /// <exception cref="InvalidOperationException">The view is a default view, or its tick is completed.</exception>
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
    /// <param name="scale">The factor, 1 or more.</param>
    /// <remarks>
    ///     A factor of 1 on a chunk without storage makes no storage, because <see cref="GetScale" /> gives 1 for that
    ///     chunk. A different value makes the storage on the first write. If the stored value has different bits, the
    ///     call writes it and calls <see cref="AtmosSolverChunk.MarkChanged" />. Numos does not record the write, so
    ///     you must call it only from a deterministic stage.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is a default view, or its tick is completed.</exception>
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
