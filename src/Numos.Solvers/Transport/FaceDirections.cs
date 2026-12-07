using Numos.API;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     The six face directions in the slot order of <see cref="AtmosSolverChunk.NeighborDirections" />: -X, +X, -Y,
///     +Y, -Z, +Z.
/// </summary>
/// <remarks>
///     Slot <c>d</c> and slot <c>d ^ 1</c> are opposite, and <c>d &gt;&gt; 1</c> is the axis. Every per-direction sum
///     of the transport stages runs in this order.
/// </remarks>
internal static class FaceDirections
{
    /// <summary>
    ///     The number of directions.
    /// </summary>
    internal const int Count = AtmosSolverChunk.NeighborDirectionCount;

    /// <summary>
    ///     Marks the destination voxel itself in <see cref="AscendingSourceSlots" />.
    /// </summary>
    internal const int SelfSourceSlot = -1;

    /// <summary>
    ///     The unit offset of each direction slot.
    /// </summary>
    internal static ReadOnlySpan<Int3> Offsets => AtmosSolverChunk.NeighborDirections;

    /// <summary>
    ///     Orders the seven voxels that can feed a destination by ascending voxel index: the three negative-offset
    ///     slots, the destination itself, then the three positive-offset slots.
    /// </summary>
    /// <remarks>
    ///     A voxel index is <c>x + y*W + z*W*H</c>, so the offsets sort as -W*H (-Z) &lt; -W (-Y) &lt; -1 (-X) &lt; 0
    ///     &lt; +1 (+X) &lt; +W (+Y) &lt; +W*H (+Z). A diffusion gather sums its sources in this order.
    /// </remarks>
    internal static ReadOnlySpan<int> AscendingSourceSlots => [4, 2, 0, SelfSourceSlot, 1, 3, 5];
}
