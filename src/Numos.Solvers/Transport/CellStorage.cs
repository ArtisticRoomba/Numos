using Numos.API;

namespace Numos.Solvers.Transport;

/// <summary>
///     Reads the gas and temperature of a grid chunk or of a mixture page through one type, so the stages that handle
///     both share their per-voxel code.
/// </summary>
/// <remarks>
///     Every member reads through the view it wraps, which checks the tick on each call. Take spans once per run of
///     voxels, outside the voxel loop.
/// </remarks>
internal readonly ref struct CellStorage
{
    private readonly AtmosSolverChunk _chunk;
    private readonly AtmosSolverGasMixturePage _page;
    private readonly bool _isPage;

    internal CellStorage(AtmosSolverChunk chunk)
    {
        _chunk = chunk;
    }

    internal CellStorage(AtmosSolverGasMixturePage page)
    {
        _page = page;
        _isPage = true;
    }

    internal ReadOnlySpan<ushort> ActiveAirIndices => _isPage ? _page.ActiveAirIndices : _chunk.ActiveAirIndices;

    internal ReadOnlySpan<Kelvin> Temperature => _isPage ? _page.Temperature : _chunk.Temperature;

    /// <summary>
    ///     Gets whether the chunk is awake. A page never sleeps.
    /// </summary>
    internal bool IsAwake => _isPage || _chunk.IsAwake;

    internal int ColumnCount => _isPage ? _page.ColumnCount : _chunk.ColumnCount;

    internal int GetColumnGasId(int column)
    {
        return _isPage ? _page.GetColumnGasId(column) : _chunk.GetColumnGasId(column);
    }

    internal ReadOnlySpan<Mole> ColumnMoles(int column)
    {
        return _isPage ? _page.ColumnMoles(column) : _chunk.ColumnMoles(column);
    }

    /// <summary>
    ///     Tells whether a voxel can hold gas: an air voxel of a chunk, or an allocated cell of a page. A page marks
    ///     its free cells solid, so the allocation test gives the answer its classification would.
    /// </summary>
    internal bool IsAir(ushort voxel)
    {
        return _isPage ? _page.IsAllocated(voxel) : TransportChunk.IsAirRoom(_chunk.Classification[voxel]);
    }
}
