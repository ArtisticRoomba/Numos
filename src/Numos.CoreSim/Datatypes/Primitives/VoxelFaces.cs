using JetBrains.Annotations;

namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     The six faces of a voxel, as bit flags. An air voxel stores one of these masks to show which of its faces stop
///     the flow of gas.
/// </summary>
/// <remarks>
///     <para>
///         Bit <c>i</c> is the face in the direction of the neighbour in direction slot <c>i</c>, in the order -X, +X,
///         -Y, +Y, -Z, +Z. The opposite of slot <c>i</c> is slot <c>i ^ 1</c>.
///     </para>
///     <para>
///         The face between two voxels is blocked if one of the two voxels has a blocked face on its side. A bit that
///         you set does not change the neighbour, so a thin window is part of the voxel that it is in.
///         <see cref="VoxelFaceDirections.IsFaceBlocked" /> implements the rule.
///     </para>
///     <para>
///         Only air voxels have a mask. A solid or void voxel always has <see cref="None" />. Bits 6 and 7 are
///         reserved, and each API that stores a mask rejects them.
///     </para>
///     <para>
///         Space Station 14's <c>AtmosDirection</c> is a 2D compass with different bit values. Map its N, S, E and W
///         to <see cref="PosY" />, <see cref="NegY" />, <see cref="PosX" /> and <see cref="NegX" />. Do not cast.
///     </para>
/// </remarks>
[Flags]
[PublicAPI]
public enum VoxelFaces : byte
{
    /// <summary>
    ///     No face is blocked. This is the default of each voxel.
    /// </summary>
    None = 0,

    /// <summary>
    ///     The face in the direction of the neighbour at <c>x - 1</c>.
    /// </summary>
    NegX = 1 << 0,

    /// <summary>
    ///     The face in the direction of the neighbour at <c>x + 1</c>.
    /// </summary>
    PosX = 1 << 1,

    /// <summary>
    ///     The face in the direction of the neighbour at <c>y - 1</c>.
    /// </summary>
    NegY = 1 << 2,

    /// <summary>
    ///     The face in the direction of the neighbour at <c>y + 1</c>.
    /// </summary>
    PosY = 1 << 3,

    /// <summary>
    ///     The face in the direction of the neighbour at <c>z - 1</c>.
    /// </summary>
    NegZ = 1 << 4,

    /// <summary>
    ///     The face in the direction of the neighbour at <c>z + 1</c>.
    /// </summary>
    PosZ = 1 << 5,

    /// <summary>
    ///     All six faces. An air voxel with this mask is a sealed pocket that keeps its gas.
    /// </summary>
    All = NegX | PosX | NegY | PosY | NegZ | PosZ
}
