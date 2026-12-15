namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     Selects what a change of a voxel's gas volume does with the gas in the voxel.
/// </summary>
/// <remarks>
///     A shrink is a change that leaves less volume for the gas, and a growth gives the gas more volume. Under all
///     three modes, the voxel stores its new pressure from its moles, its temperature and its new gas volume.
/// </remarks>
public enum GasVolumeMode : byte
{
    /// <summary>
    ///     Keeps the gas in the voxel and changes its temperature adiabatically. Use it for pistons and pressure waves.
    /// </summary>
    /// <remarks>
    ///     The moles and the momentum do not change. The temperature becomes <c>T · (V_old / V_new)^(N·R/C)</c>, with
    ///     the total moles <c>N</c> and the total heat capacity <c>C</c> of the voxel. A shrink heats the gas and a
    ///     growth cools it.
    /// </remarks>
    Compress = 0,

    /// <summary>
    ///     Pushes the gas that no longer fits into the first ring of voxels around the voxel, on a shrink, and pulls gas
    ///     from that ring on a growth. Use it for furniture and moving objects.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The voxel keeps its pressure and temperature. The receivers get the gas that the smaller gas volume
    ///         cannot contain at that pressure, in proportion to the face factor, as with
    ///         <see cref="GasDisplacement.Displace" />. A void receiver discards its share. When the voxel has no
    ///         receiver, its gas stays and compresses as with <see cref="Compress" />.
    ///     </para>
    ///     <para>
    ///         The target is the quantity of gas that keeps the pressure the same if the temperature stays the same.
    ///         Only air neighbors with gas and at least <c>1 − 10⁻⁵</c> times the voxel's pressure before expansion
    ///         can supply gas. Each supplier gives at most a quarter of its gas at its own composition and temperature.
    ///         The suppliers keep their temperatures. The moles and temperature of the mixture set the pressure
    ///         after expansion.
    ///     </para>
    ///     <para>
    ///         Only the host can use this mode.
    ///     </para>
    /// </remarks>
    Displace = 1,

    /// <summary>
    ///     Deletes the gas that no longer fits, on a shrink. Use it for map loads, where a change must not push gas
    ///     into the surroundings.
    /// </summary>
    /// <remarks>
    ///     A shrink removes <c>n · (1 − V_new / V_old)</c> of each gas, so the voxel keeps its pressure and temperature.
    ///     A growth keeps the moles and the temperature, so the pressure decreases.
    /// </remarks>
    Delete = 2
}