using Numos.API;
using System.Diagnostics;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Makes the channel maps from the gas channels of one chunk to the channels of its face neighbours, and the
///     reverse maps, one direction at a time.
/// </summary>
/// <remarks>
///     <para>
///         A chunk adds channels in the order that gases first get to it. Thus, the same gas can be in different
///         channels of two chunks, and a lookup by gas id is a linear search. Without the maps, a boundary voxel does
///         that search again for each gas on each open face.
///     </para>
///     <para>
///         This type does the search one time for each direction, and gives the result for each later voxel from a
///         table. The tables are correct while no chunk adds or removes a channel. This is true for all of the
///         read-only phase that uses them. The caller owns the scratch data, and <see cref="GetScratchLength" /> gives
///         its size, so the lookup allocates no memory. The maps keep the channel count that each chunk had when this
///         type filled them.
///     </para>
///     <para>
///         All calls for one direction must give the same neighbour.
///     </para>
/// </remarks>
internal ref struct FaceGasChannels
{
    private readonly AtmosSolverChunk _chunk;
    private readonly Span<int> _scratch;
    private readonly int _stride;
    private readonly int _ownCount;
    private int _resolved;

    /// <summary>
    ///     Creates the maps for one chunk. Nothing is searched until a map is requested.
    /// </summary>
    /// <param name="chunk">The chunk whose channels are the "own" side of every map.</param>
    /// <param name="stride">The largest channel count among <paramref name="chunk" /> and its neighbours.</param>
    /// <param name="scratch">At least <see cref="GetScratchLength" /> ints that the maps may overwrite.</param>
    internal FaceGasChannels(AtmosSolverChunk chunk, int stride, Span<int> scratch)
    {
        Debug.Assert(scratch.Length >= GetScratchLength(stride));
        _chunk = chunk;
        _stride = stride;
        _scratch = scratch;
        _ownCount = chunk.ColumnCount;
        _resolved = 0;
    }

    /// <summary>
    ///     Returns the scratch length that covers both maps of all six directions.
    /// </summary>
    /// <param name="stride">The largest channel count among the chunk and its neighbours.</param>
    internal static int GetScratchLength(int stride)
    {
        // One more int for each direction holds the neighbour's channel count.
        return checked((stride * 2 + 1) * FaceDirections.Count);
    }

    /// <summary>
    ///     Returns, for each channel of the chunk, the channel of the neighbour that holds the same gas, or -1.
    /// </summary>
    /// <param name="direction">The direction slot of the neighbour.</param>
    /// <param name="neighbor">The chunk across that face.</param>
    internal ReadOnlySpan<int> OwnToNeighbor(int direction, scoped in AtmosSolverChunk neighbor)
    {
        Resolve(direction, in neighbor);
        return _scratch.Slice(direction * 2 * _stride, _ownCount);
    }

    /// <summary>
    ///     Returns, for each channel of the neighbour, the channel of the chunk that holds the same gas, or -1.
    /// </summary>
    /// <param name="direction">The direction slot of the neighbour.</param>
    /// <param name="neighbor">The chunk across that face.</param>
    internal ReadOnlySpan<int> NeighborToOwn(int direction, scoped in AtmosSolverChunk neighbor)
    {
        Resolve(direction, in neighbor);
        return _scratch.Slice((direction * 2 + 1) * _stride, _scratch[CountSlot(direction)]);
    }

    private int CountSlot(int direction)
    {
        return _stride * 2 * FaceDirections.Count + direction;
    }

    private void Resolve(int direction, scoped in AtmosSolverChunk neighbor)
    {
        if ((_resolved & (1 << direction)) != 0)
            return;

        int neighborCount = neighbor.ColumnCount;
        Debug.Assert(neighborCount <= _stride && _ownCount <= _stride);
        int ownBase = direction * 2 * _stride;
        int neighborBase = ownBase + _stride;
        for (int gas = 0; gas < _ownCount; gas++)
            _scratch[ownBase + gas] = neighbor.ColumnOf(_chunk.GetColumnGasId(gas));

        for (int gas = 0; gas < neighborCount; gas++)
            _scratch[neighborBase + gas] = _chunk.ColumnOf(neighbor.GetColumnGasId(gas));

        _scratch[CountSlot(direction)] = neighborCount;
        _resolved |= 1 << direction;
    }
}
