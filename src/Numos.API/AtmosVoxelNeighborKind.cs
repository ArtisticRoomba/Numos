namespace Numos.API;

/// <summary>
///     How a neighbor direction of a voxel takes part in gas transfer.
/// </summary>
/// <remarks>
///     <see cref="AtmosSolverChunk.ResolveNeighbors" /> fills a span of these.
/// </remarks>
public enum AtmosVoxelNeighborKind : byte
{
    /// <summary>
    ///     No transfer. The neighbor is solid, a mask blocks the face between the voxels, or the direction leaves the
    ///     chunk.
    /// </summary>
    Blocked = 0,

    /// <summary>
    ///     The neighbor is an air voxel.
    /// </summary>
    Air = 1,

    /// <summary>
    ///     The neighbor is a void voxel, which absorbs gas.
    /// </summary>
    Void = 2
}
