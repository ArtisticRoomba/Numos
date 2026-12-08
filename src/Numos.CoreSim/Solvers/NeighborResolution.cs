using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Describes how a resolved neighbor participates in gas transfer.
/// </summary>
internal enum NeighborKind : byte
{
    Blocked,
    Air,
    Void
}

/// <summary>
///     The fixed neighbor-direction tables and in-chunk neighbor resolution shared by the voxel transport solvers.
/// </summary>
/// <remarks>
///     The tables are plain arrays so the hot loops that index them stay cheap.
///     Code must not write to them.
///     Each per-direction sum uses the order below.
///     A different order changes floating-point rounding, and thus recorded replays.
/// </remarks>
internal static class NeighborResolution
{
    /// <summary>
    ///     Neighbor offsets indexed by direction slot.
    /// </summary>
    /// <remarks>
    ///     Each per-direction sum uses this order.
    ///     The solvers keep their own copy and do not use <see cref="Int3.CardinalOffsets" />.
    ///     That span uses a different order.
    /// </remarks>
    internal readonly static Int3[] NeighborDirections =
    [
        Int3.NegX,
        Int3.PosX,
        Int3.NegY,
        Int3.PosY,
        Int3.NegZ,
        Int3.PosZ
    ];

    /// <summary>
    ///     Maps each direction slot to the slot holding its inverse.
    /// </summary>
    internal readonly static int[] OppositeNeighborDirections = CreateOppositeNeighborDirections();

    /// <summary>
    ///     Resolves the non-solid neighbors described by the solver's direction table.
    /// </summary>
    /// <param name="chunk">The chunk that contains the voxel.</param>
    /// <param name="position">The voxel's local position.</param>
    /// <param name="neighborIndices">The destination buffer indexed by active voxel and direction.</param>
    /// <param name="neighborKinds">The destination buffer that classifies air, void, and blocked directions.</param>
    /// <param name="slotBase">The first direction slot owned by the active voxel.</param>
    /// <returns>The number of non-solid neighbors. This number includes void neighbors.</returns>
    /// <remarks>
    ///     The method takes spans so that a caller with a small stack buffer can use it. Give
    ///     <paramref name="slotBase" /> the value zero for a buffer of one voxel. The method does not change the index
    ///     entry of a direction that is solid, out of the chunk, or across a face that one of the two masks has
    ///     blocked. That direction gets <see cref="NeighborKind.Blocked" />. Only a chunk with
    ///     <see cref="AtmosChunk.HasRestrictedFaces" /> reads the masks.
    /// </remarks>
    internal static int ResolveNeighbors(
        AtmosChunk chunk,
        Int3 position,
        Span<ushort> neighborIndices,
        Span<NeighborKind> neighborKinds,
        int slotBase)
    {
        neighborKinds.Slice(slotBase, NeighborDirections.Length).Clear();
        int count = 0;
        var dimensions = chunk.Dimensions;
        bool restricted = chunk.HasRestrictedFaces;
        var faces = restricted ? chunk.BlockedFaces[chunk.GetIndexUnsafe(position)] : VoxelFaces.None;
        for (int direction = 0; direction < NeighborDirections.Length; direction++)
        {
            var neighborPosition = position + NeighborDirections[direction];
            if (neighborPosition.IsWithin(dimensions))
            {
                if (restricted && IsMaskBlocked(chunk, faces, neighborPosition, direction))
                    continue;

                ResolveNeighbor(
                    chunk,
                    neighborPosition,
                    direction,
                    neighborIndices,
                    neighborKinds,
                    slotBase,
                    ref count);
            }
        }

        return count;
    }

    /// <summary>
    ///     Determines whether a local voxel touches a face that may connect to another chunk.
    /// </summary>
    /// <param name="chunk">The chunk defining the local bounds.</param>
    /// <param name="position">The voxel's local position.</param>
    /// <returns><see langword="true" /> when the voxel lies on a relevant chunk face.</returns>
    internal static bool IsBoundary(AtmosChunk chunk, Int3 position)
    {
        return position.X == 0 ||
               position.X == chunk.Width - 1 ||
               position.Y == 0 ||
               position.Y == chunk.Height - 1 ||
               position.Z == 0 || position.Z == chunk.Depth - 1;
    }

    /// <summary>
    ///     Classifies and stores one in-bounds neighbor, excluding solid walls from transfer.
    /// </summary>
    /// <param name="chunk">The chunk containing the neighbor.</param>
    /// <param name="neighborPosition">The neighbor's local position.</param>
    /// <param name="direction">The fixed direction slot assigned by <see cref="ResolveNeighbors" />.</param>
    /// <param name="neighborIndices">The destination buffer for resolved voxel indices.</param>
    /// <param name="neighborKinds">The destination buffer for neighbor classifications.</param>
    /// <param name="slotBase">The first direction slot owned by the source voxel.</param>
    /// <param name="count">The number of resolved neighbors, incremented when this neighbor is transferable.</param>
    private static void ResolveNeighbor(
        AtmosChunk chunk,
        Int3 neighborPosition,
        int direction,
        Span<ushort> neighborIndices,
        Span<NeighborKind> neighborKinds,
        int slotBase,
        ref int count)
    {
        ushort neighborIndex = chunk.GetIndexUnsafe(neighborPosition);
        int room = chunk.VoxelRoomMap[neighborIndex];
        if (room == VoxelClassification.RoomSolid)
            return;

        neighborIndices[slotBase + direction] = neighborIndex;
        neighborKinds[slotBase + direction] =
            room == VoxelClassification.RoomVoid ? NeighborKind.Void : NeighborKind.Air;

        count++;
    }

    // Permeability is always more than zero, so only a mask can close the face of an air or void neighbour.
    private static bool IsMaskBlocked(AtmosChunk chunk, VoxelFaces faces, Int3 neighborPosition, int direction)
    {
        var neighborFaces = chunk.BlockedFaces[chunk.GetIndexUnsafe(neighborPosition)];
        return VoxelFaceDirections.IsFaceBlocked(faces, neighborFaces, direction);
    }

    /// <summary>
    ///     Resolves reverse-edge slots from the current neighbor direction table.
    /// </summary>
    /// <returns>An array mapping each direction slot to the slot containing its inverse.</returns>
    /// <exception cref="InvalidOperationException">A direction has no inverse in the table.</exception>
    private static int[] CreateOppositeNeighborDirections()
    {
        int[] opposites = new int[NeighborDirections.Length];
        for (int direction = 0; direction < NeighborDirections.Length; direction++)
        {
            var opposite = -NeighborDirections[direction];
            int oppositeDirection = Array.IndexOf(NeighborDirections, opposite);
            if (oppositeDirection < 0)
                throw new InvalidOperationException($"Neighbor direction {NeighborDirections[direction]} has no inverse.");

            opposites[direction] = oppositeDirection;
        }

        return opposites;
    }
}
