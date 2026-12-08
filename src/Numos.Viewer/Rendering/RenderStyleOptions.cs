using Numos.SimDrawer;

namespace Numos.Viewer.Rendering;

/// <summary>
///     Optional visual treatments for the 3D simulation view.
/// </summary>
/// <param name="ShowChunkOutlines">Outline each chunk's bounds.</param>
/// <param name="ShowVoxelOutlines">Outline each drawn voxel.</param>
/// <param name="TransparentVoxels">Draw voxels at partial alpha.</param>
/// <param name="ShowVelocityArrows">Draw a bulk-velocity arrow from the centre of each drawn voxel.</param>
/// <param name="VelocityArrowScale">
///     Seconds of travel one arrow represents, so an arrow's length in voxels is speed times this value. See
///     <see cref="VelocityArrows" /> for the clamps applied to it.
/// </param>
/// <param name="ShowBlockedFaces">
///     If true, the view draws a thin slab on each blocked face. The frame must contain
///     <see cref="VisualizationDataRequirements.BlockedFaces" />, or the view draws no slabs.
/// </param>
public readonly record struct Render3DStyleOptions(
    bool ShowChunkOutlines = false,
    bool ShowVoxelOutlines = true,
    bool TransparentVoxels = false,
    bool ShowVelocityArrows = false,
    float VelocityArrowScale = VelocityArrows.DefaultScaleSeconds,
    bool ShowBlockedFaces = false);

/// <summary>
///     Optional visual treatments for the 2D simulation view.
/// </summary>
/// <param name="ShowChunkOutlines">Outline the slice's chunk bounds.</param>
/// <param name="ShowVoxelOutlines">Outline each drawn cell.</param>
/// <param name="TransparentVoxels">Draw cells at partial alpha.</param>
/// <param name="ShowVelocityArrows">Draw the in-plane bulk velocity as an arrow from the centre of each cell.</param>
/// <param name="VelocityArrowScale">
///     Seconds of travel one arrow represents, so an arrow's length in cells is in-plane speed times this value.
/// </param>
/// <param name="ShowBlockedFaces">
///     If true, the view draws each blocked in-plane face as a thick cell edge, and an inset square for a blocked face
///     on the slice axis. The frame must contain <see cref="VisualizationDataRequirements.BlockedFaces" />, or the view
///     draws nothing.
/// </param>
public readonly record struct Render2DStyleOptions(
    bool ShowChunkOutlines = false,
    bool ShowVoxelOutlines = true,
    bool TransparentVoxels = false,
    bool ShowVelocityArrows = false,
    float VelocityArrowScale = VelocityArrows.DefaultScaleSeconds,
    bool ShowBlockedFaces = false);

/// <summary>
///     The frame data that the viewport overlays read in addition to the visualization data.
/// </summary>
internal static class RenderOverlayData
{
    /// <summary>
    ///     Returns the additional data to give as <c>additionalData</c> to the frame builder for the styles of the two
    ///     viewports.
    /// </summary>
    /// <remarks>
    ///     The builder copies face masks only if <c>additionalData</c> includes them, so a face overlay that is off has
    ///     no cost. When an overlay is on, the snapshot fields include the masks, and the frames after the next host
    ///     capture contain them.
    /// </remarks>
    public static VisualizationDataRequirements Get(Render3DStyleOptions view3D, Render2DStyleOptions view2D)
    {
        return view3D.ShowBlockedFaces || view2D.ShowBlockedFaces
            ? VisualizationDataRequirements.BlockedFaces
            : VisualizationDataRequirements.None;
    }
}
