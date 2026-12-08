namespace Numos.API;

/// <summary>
///     How gas transfer occurs in one neighbor direction of a voxel.
/// </summary>
/// <remarks>
///     <see cref="AtmosSolverChunk.ResolveNeighbors" /> fills a span of these.
/// </remarks>
public enum AtmosVoxelNeighborKind : byte
{
    /// <summary>
    ///     Gas does not move in this direction. The neighbor is solid, a mask closes the face between the voxels, or
    ///     the direction goes out of the chunk.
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
