using System.Globalization;
using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.Workbench;

/// <summary>
///     Short labels for voxel faces, in the <c>-X</c>/<c>+X</c> notation. The labels are axis names, so they are the
///     same in all cultures.
/// </summary>
public static class VoxelFaceLabels
{
    /// <summary>
    ///     The six faces in slot order, each with its label.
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
    /// <param name="faces">The mask. The method ignores bits outside <see cref="VoxelFaces.All" />.</param>
    /// <param name="none">The text for an empty mask. A localized caller gives its own word.</param>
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
    /// <param name="factors">The factors in slot order. The method ignores entries after the sixth.</param>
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
    ///     Formats a permeability with at most three decimals, in the invariant culture.
    /// </summary>
    public static string FormatPermeability(float permeability)
    {
        return permeability.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
