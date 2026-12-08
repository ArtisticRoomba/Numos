using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Calculates how much gas the face between two voxels permits, from their classifications, blocked faces and
///     permeabilities. Each stage and query that uses a face factor calls this rule.
/// </summary>
internal static class VoxelFaceRule
{
    /// <summary>
    ///     Returns the factor of the face between a voxel and its neighbour across one direction slot.
    /// </summary>
    /// <param name="chunk">The chunk that holds the voxel.</param>
    /// <param name="index">The voxel's flat index in <paramref name="chunk" />.</param>
    /// <param name="neighborChunk">
    ///     The chunk that holds the neighbour. It is <paramref name="chunk" /> for a face in one chunk.
    /// </param>
    /// <param name="neighborIndex">The neighbour's flat index in <paramref name="neighborChunk" />.</param>
    /// <param name="slot">The direction slot from the voxel to the neighbour, from 0 to 5.</param>
    /// <returns>
    ///     0 if one of the voxels is solid, if the two voxels are void, or if one of the masks has the face blocked. If
    ///     not, <see cref="VoxelPermeability.FaceFactor" /> of the two permeabilities, in (0, 1].
    /// </returns>
    /// <remarks>
    ///     A void voxel needs no other condition, because only air voxels have a mask or a permeability of less than 1.
    ///     The rule is symmetric: interchange the voxels and give <c>slot ^ 1</c> to get the same float.
    /// </remarks>
    internal static float GetFaceFactor(
        AtmosChunk chunk,
        int index,
        AtmosChunk neighborChunk,
        int neighborIndex,
        int slot)
    {
        int room = chunk.VoxelRoomMap[index];
        int neighborRoom = neighborChunk.VoxelRoomMap[neighborIndex];
        if (room == VoxelClassification.RoomSolid || neighborRoom == VoxelClassification.RoomSolid)
            return 0f;

        if (room == VoxelClassification.RoomVoid && neighborRoom == VoxelClassification.RoomVoid)
            return 0f;

        if (!chunk.HasRestrictedFaces && !neighborChunk.HasRestrictedFaces)
            return VoxelPermeability.Open;

        if (VoxelFaceDirections.IsFaceBlocked(chunk.BlockedFaces[index], neighborChunk.BlockedFaces[neighborIndex], slot))
            return 0f;

        return VoxelPermeability.FaceFactor(chunk.Permeability[index], neighborChunk.Permeability[neighborIndex]);
    }

    /// <summary>
    ///     Finds the neighbour of a voxel across one direction slot when it is in the same chunk.
    /// </summary>
    /// <param name="chunk">The chunk that holds the voxel.</param>
    /// <param name="index">The voxel's flat index.</param>
    /// <param name="slot">The direction slot, from 0 to 5.</param>
    /// <param name="neighborIndex">
    ///     The neighbour's flat index, or 0 when the method returns <see langword="false" />.
    /// </param>
    /// <returns><see langword="false" /> when the neighbour is across the chunk edge.</returns>
    internal static bool TryGetInChunkNeighbor(AtmosChunk chunk, int index, int slot, out ushort neighborIndex)
    {
        var neighbor = chunk.GetXyzInt3((ushort)index) + NeighborResolution.NeighborDirections[slot];
        if (!neighbor.IsWithin(chunk.Dimensions))
        {
            neighborIndex = 0;
            return false;
        }

        neighborIndex = chunk.GetIndexUnsafe(neighbor);
        return true;
    }
}
