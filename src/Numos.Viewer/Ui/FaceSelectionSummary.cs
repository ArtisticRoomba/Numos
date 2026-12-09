using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.Viewer.Ui;

/// <summary>
///     The blocked faces of a set of air voxels, for the selection column of the face picker.
/// </summary>
/// <param name="Every">The faces that every voxel blocks.</param>
/// <param name="Any">The faces that one or more voxels block. It contains <paramref name="Every" />.</param>
/// <param name="Count">The number of voxels.</param>
internal readonly record struct FaceSelectionSummary(VoxelFaces Every, VoxelFaces Any, int Count)
{
    /// <summary>
    ///     Builds the summary of the own masks of a set of voxels.
    /// </summary>
    /// <param name="masks">
    ///     One mask for each air voxel. Leave out solid and void voxels. Their mask is always
    ///     <see cref="VoxelFaces.None" />, so they would empty <see cref="Every" />.
    /// </param>
    /// <returns>The summary. With no masks, both face sets are <see cref="VoxelFaces.None" />.</returns>
    public static FaceSelectionSummary From(IEnumerable<VoxelFaces> masks)
    {
        var every = VoxelFaces.All;
        var any = VoxelFaces.None;
        int count = 0;
        foreach (var mask in masks)
        {
            every &= mask;
            any |= mask & VoxelFaces.All;
            count++;
        }

        return new FaceSelectionSummary(count > 0 ? every : VoxelFaces.None, any, count);
    }
}
