using JetBrains.Annotations;

namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     Validates <see cref="VoxelFaces" /> masks, converts between faces and direction slots, and finds if the face
///     between two voxels is blocked.
/// </summary>
/// <remarks>
///     A direction slot is an index from 0 to 5 in the order -X, +X, -Y, +Y, -Z, +Z. It is the bit index of the face
///     in <see cref="VoxelFaces" />.
/// </remarks>
[PublicAPI]
public static class VoxelFaceDirections
{
    private const int SlotCount = 6;

    /// <summary>
    ///     Returns <see langword="true" /> if a mask has no reserved bit set.
    /// </summary>
    /// <param name="faces">The mask to check.</param>
    /// <returns><see langword="true" /> if each set bit is in <see cref="VoxelFaces.All" />.</returns>
    public static bool IsValid(VoxelFaces faces)
    {
        return (faces & ~VoxelFaces.All) == 0;
    }

    /// <summary>
    ///     Returns the face that points along a direction slot.
    /// </summary>
    /// <param name="slot">The direction slot, from 0 to 5.</param>
    /// <returns>The single face for <paramref name="slot" />.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot" /> is not in the range 0 to 5.</exception>
    public static VoxelFaces FromSlot(int slot)
    {
        ThrowIfInvalidSlot(slot);
        return (VoxelFaces)(1 << slot);
    }

    /// <summary>
    ///     Returns the direction slot of one face.
    /// </summary>
    /// <param name="face">Exactly one face.</param>
    /// <returns>The direction slot, from 0 to 5.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="face" /> is <see cref="VoxelFaces.None" />, has more than one face, or has a reserved bit
    ///     set.
    /// </exception>
    public static int ToSlot(this VoxelFaces face)
    {
        return face switch
        {
            VoxelFaces.NegX => 0,
            VoxelFaces.PosX => 1,
            VoxelFaces.NegY => 2,
            VoxelFaces.PosY => 3,
            VoxelFaces.NegZ => 4,
            VoxelFaces.PosZ => 5,
            _ => throw new ArgumentOutOfRangeException(nameof(face), face, "Exactly one face must be set.")
        };
    }

    /// <summary>
    ///     Finds if the face between a voxel and its neighbour in one direction slot is blocked.
    /// </summary>
    /// <param name="voxel">The mask stored on the voxel.</param>
    /// <param name="neighbor">The mask stored on the neighbour.</param>
    /// <param name="slot">The direction slot from <paramref name="voxel" /> to <paramref name="neighbor" />.</param>
    /// <returns>
    ///     <see langword="true" /> if <paramref name="voxel" /> has a blocked face in the direction of
    ///     <paramref name="slot" />, or <paramref name="neighbor" /> has a blocked opposite face.
    /// </returns>
    /// <remarks>
    ///     The rule is symmetric, so the two sides calculate the same result. To get the same result from the
    ///     neighbour, interchange the masks and give <c>slot ^ 1</c>. Reserved bits do not change the result.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="slot" /> is not in the range 0 to 5.</exception>
    /// <example>
    ///     A window voxel with a blocked +X face seals that face against the voxel at <c>x + 1</c>, which stores no
    ///     mask:
    ///     <code>
    ///     bool blocked = VoxelFaceDirections.IsFaceBlocked(VoxelFaces.PosX, VoxelFaces.None, 1); // true
    ///     </code>
    /// </example>
    public static bool IsFaceBlocked(VoxelFaces voxel, VoxelFaces neighbor, int slot)
    {
        ThrowIfInvalidSlot(slot);
        return (((int)voxel >> slot) & 1) != 0 || (((int)neighbor >> (slot ^ 1)) & 1) != 0;
    }

    internal static void ThrowIfInvalid(VoxelFaces faces, string parameterName)
    {
        if (!IsValid(faces))
            throw new ArgumentOutOfRangeException(parameterName, faces, "Bits 6 and 7 of a face mask are reserved.");
    }

    private static void ThrowIfInvalidSlot(int slot)
    {
        if ((uint)slot >= SlotCount)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "A direction slot must be from 0 to 5.");
    }
}
