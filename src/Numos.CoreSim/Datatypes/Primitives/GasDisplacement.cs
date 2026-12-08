namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     Selects what a classification edit does with the gas of an air voxel that turns solid.
/// </summary>
/// <remarks>
///     Only a change from air to solid can displace gas. A voxel that turns void always loses its gas, because void is
///     a sink. A solid voxel that turns air starts as vacuum, and the transport stages fill it from its neighbours.
/// </remarks>
public enum GasDisplacement : byte
{
    /// <summary>
    ///     Deletes the gas. The classification setters without a mode parameter use it, and a box edit uses it unless it
    ///     selects another mode. Use it for map loads and resets, where the edit must not push air into the
    ///     surroundings.
    /// </summary>
    Delete = 0,

    /// <summary>
    ///     Pushes the gas into the first ring of voxels around the edit.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The voxels that turn solid form connected regions, joined across every face with a factor above 0
    ///         before the edit. Each region pools its gas and its internal energy. Each voxel outside the edit that
    ///         touches the region through an open face receives a share of every gas. The share is the sum of the face
    ///         factors that join the voxel to the region, divided by the sum over all receivers. The gas arrives at the
    ///         pool's mean temperature, and each receiver mixes it in at constant volume.
    ///     </para>
    ///     <para>
    ///         A void receiver takes its share, and that share is lost. A region with no receiver loses its gas, as
    ///         with <see cref="Delete" />. This happens for a sealed pocket, a region that fills its whole room, and a
    ///         region whose only exit is a portal or a dock, because displacement does not cross explicit links.
    ///     </para>
    ///     <para>
    ///         The gas moves in one step, so a large region next to a small rim raises the rim pressure sharply. The
    ///         transport stages spread it on the following ticks. The voxels that turn solid reset their chunk fields
    ///         that clear on vacuum, such as stored momentum. The receivers keep theirs.
    ///     </para>
    /// </remarks>
    Displace = 1
}