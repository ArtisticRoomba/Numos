using System.Globalization;
using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.Workbench;

/// <summary>
///     Short labels for voxel faces, in the <c>-X</c>/<c>+X</c> notation. The labels are axis names, so no culture
///     translates them.
/// </summary>
public static class VoxelFaceLabels
{
    /// <summary>
    ///     The six faces in slot order, paired with their labels.
    /// </summary>
    public static IReadOnlyList<(VoxelFaces Face, string Label)> Faces { get; } =
    [
        (VoxelFaces.NegX, "-X"),
        (VoxelFaces.PosX, "+X"),
        (VoxelFaces.NegY, "-Y"),
        (VoxelFaces.PosY, "+Y"),
        (VoxelFaces.NegZ, "-Z"),
        (VoxelFaces.PosZ, "+Z")
    ];

    /// <summary>
    ///     Formats a face mask for readouts and feedback.
    /// </summary>
    /// <param name="faces">The mask. Bits outside <see cref="VoxelFaces.All" /> are ignored.</param>
    /// <param name="none">The text for an empty mask. A localized caller passes its own word.</param>
    /// <returns>The set faces in slot order separated by commas, such as <c>-X, +Z</c>.</returns>
    public static string Format(VoxelFaces faces, string none = "none")
    {
        faces &= VoxelFaces.All;
        if (faces == VoxelFaces.None)
            return none;

        var labels = new List<string>(Faces.Count);
        foreach (var (face, label) in Faces)
        {
            if ((faces & face) != 0)
                labels.Add(label);
        }

        return string.Join(", ", labels);
    }

    /// <summary>
    ///     Formats the six face factors of <see cref="VoxelFaceState.FaceFactors" />.
    /// </summary>
    /// <param name="factors">The factors in slot order. Entries past the sixth are ignored.</param>
    /// <returns>Each face label with its factor to two decimals, such as <c>-X 1.00, +X 0.18</c>.</returns>
    public static string FormatFactors(IReadOnlyList<float> factors)
    {
        int count = Math.Min(factors.Count, Faces.Count);
        var parts = new string[count];
        for (int slot = 0; slot < count; slot++)
            parts[slot] = string.Create(CultureInfo.InvariantCulture, $"{Faces[slot].Label} {factors[slot]:F2}");

        return string.Join(", ", parts);
    }

    /// <summary>
    ///     Formats a permeability to three decimals with the invariant culture, the precision of the cracked-window preset.
    /// </summary>
    public static string FormatPermeability(float permeability)
    {
        return permeability.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
