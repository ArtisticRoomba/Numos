namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     Selects what a classification edit does with the gas of an air voxel that changes to solid.
/// </summary>
/// <remarks>
///     Only a change from air to solid can move gas into other voxels. A voxel that changes to void always discards its
///     gas, because void is a sink. A solid voxel that changes to air starts as vacuum, and the transport stages fill
///     it from its neighbours.
/// </remarks>
public enum GasDisplacement : byte
{
    /// <summary>
    ///     Deletes the gas. The classification setters without a mode parameter use it, and a box edit uses it if it
    ///     does not select a different mode. Use it for map loads and resets, where the edit must not push air into the
    ///     surroundings.
    /// </summary>
    Delete = 0,

    /// <summary>
    ///     Pushes the gas into the first ring of voxels around the edit.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The voxels that change to solid make connected regions. Two of them connect across each face that has a
    ///         factor of more than 0 before the edit. Each region adds its gas and its internal energy into one pool.
    ///         Each voxel that is not in the edit and that touches the region through an open face receives a share of
    ///         each gas. The share is the sum of the face factors that connect the voxel to the region, divided by the
    ///         sum for all receivers. The gas gets to each receiver at the mean temperature of the pool, and each
    ///         receiver mixes it in at constant volume.
    ///     </para>
    ///     <para>
    ///         A void receiver gets its share, and the kernel discards that share. The kernel deletes the gas of a
    ///         region with no receiver, as with <see cref="Delete" />. This occurs for a sealed pocket and for a region
    ///         that fills all of its room. It also occurs for a region that has only a portal or a dock as its exit,
    ///         because displacement does not go across explicit links.
    ///     </para>
    ///     <para>
    ///         The gas moves in one step, so a large region adjacent to a small rim quickly increases the rim pressure.
    ///         The transport stages move it into more voxels during the next ticks. The voxels that change to solid
    ///         reset their chunk fields that clear on vacuum, such as stored momentum. The receivers keep theirs.
    ///     </para>
    /// </remarks>
    Displace = 1
}