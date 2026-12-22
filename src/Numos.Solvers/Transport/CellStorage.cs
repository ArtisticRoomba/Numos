using Numos.API;

namespace Numos.Solvers.Transport;

/// <summary>
///     Reads the gas and temperature of a grid chunk or of a mixture page through one type. The stages that use
///     chunks and pages can thus use the same per-voxel code.
/// </summary>
/// <remarks>
///     Each member reads through the view that it wraps, and the view does a check of the tick at each call. Get the
///     spans one time for each run of voxels, before the voxel loop.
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

    // A grid with no occupied volume uses the configured volume for every voxel.
    internal static CellStorage Open(AtmosSolverChunk chunk, out ReadOnlySpan<CubicMetre> cellVolumes)
    {
        cellVolumes = chunk.HasOccupiedVolume ? chunk.GasVolume : default;
        return new CellStorage(chunk);
    }

    internal static CellStorage Open(AtmosSolverGasMixturePage page, out ReadOnlySpan<CubicMetre> cellVolumes)
    {
        cellVolumes = page.CellVolumes;
        return new CellStorage(page);
    }

    internal ReadOnlySpan<ushort> ActiveAirIndices => _isPage ? _page.ActiveAirIndices : _chunk.ActiveAirIndices;

    internal ReadOnlySpan<Kelvin> Temperature => _isPage ? _page.Temperature : _chunk.Temperature;

    /// <summary>
    ///     Gets <see langword="true" /> if the chunk is awake. A page is always awake.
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
    ///     Returns <see langword="true" /> if a voxel can hold gas: an air voxel of a chunk, or an allocated cell of a
    ///     page. A page marks each cell that it did not allocate as solid, so the allocation test gives the same answer
    ///     as the classification.
    /// </summary>
    internal bool IsAir(ushort voxel)
    {
        return _isPage ? _page.IsAllocated(voxel) : TransportChunk.IsAirRoom(_chunk.Classification[voxel]);
    }
}