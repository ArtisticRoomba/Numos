using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.Headless.Protocol;

/// <summary>
///     The wire names of the six voxel faces, in slot order.
/// </summary>
internal static class VoxelFaceNames
{
    public static readonly string[] Names = ["NegX", "PosX", "NegY", "PosY", "NegZ", "PosZ"];

    /// <summary>
    ///     Lists the faces of a mask by name, in slot order.
    /// </summary>
    public static string[] Format(VoxelFaces faces)
    {
        var names = new List<string>(Names.Length);
        for (int slot = 0; slot < Names.Length; slot++)
        {
            if ((faces & VoxelFaceDirections.FromSlot(slot)) != 0)
                names.Add(Names[slot]);
        }

        return names.ToArray();
    }
}
