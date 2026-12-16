using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

/// <summary>
///     The gas volume edits of the Selected voxels section.
/// </summary>
internal enum GasVolumeEditKind
{
    /// <summary>
    ///     Adds a signed amount to the gas volume.
    /// </summary>
    Change,

    /// <summary>
    ///     Sets the gas volume.
    /// </summary>
    Set,

    /// <summary>
    ///     Gives the gas the voxel volume back, less the volume that stages occupy.
    /// </summary>
    Reset
}

/// <summary>
///     Applies the gas volume edits to voxel sets through the session. <see cref="Apply" /> runs on the host thread.
/// </summary>
internal static class VoxelGasVolumeEdits
{
    /// <summary>
    ///     Applies one gas volume edit to the air voxels of <paramref name="cells" />.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="cells">The voxels. The method edits each distinct voxel one time.</param>
    /// <param name="kind">The edit.</param>
    /// <param name="volume">
    ///     The change for <see cref="GasVolumeEditKind.Change" /> or the gas volume for
    ///     <see cref="GasVolumeEditKind.Set" />, in m³. <see cref="GasVolumeEditKind.Reset" /> ignores it.
    /// </param>
    /// <param name="mode">What the edit does with the gas of each voxel.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>The edited air voxels, and the solid and void voxels that the edit skipped.</returns>
    /// <remarks>
    ///     The session's gas volume calls stop at the first solid or void voxel, so the method sends them only the air
    ///     voxels.
    /// </remarks>
    public static VoxelFaceEditResult Apply(
        WorkbenchSession session,
        IEnumerable<VoxelCell> cells,
        GasVolumeEditKind kind,
        float volume,
        GasVolumeMode mode,
        AtmosSimulationId? simulation)
    {
        VoxelCell[] distinct = cells.Distinct().ToArray();
        VoxelFaceData[] data = session.GetVoxelFaceData(distinct, simulation);
        var air = new List<VoxelCell>(distinct.Length);
        for (int index = 0; index < distinct.Length; index++)
        {
            if (data[index].IsAir)
                air.Add(distinct[index]);
        }

        int edited = air.Count == 0
            ? 0
            : kind switch
            {
                GasVolumeEditKind.Change => session.ChangeVoxelGasVolume(air, volume, mode, simulation),
                GasVolumeEditKind.Set => session.SetVoxelGasVolume(air, volume, mode, simulation),
                _ => session.ResetVoxelGasVolume(air, mode, simulation)
            };

        return new VoxelFaceEditResult(edited, distinct.Length - air.Count);
    }
}