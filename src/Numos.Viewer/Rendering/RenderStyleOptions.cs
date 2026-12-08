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
///     Draw a thin pane on each blocked face. The frame must carry
///     <see cref="VisualizationDataRequirements.BlockedFaces" />, or no pane is drawn.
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
///     Draw each blocked in-plane face as a thick cell edge, and mark a blocked face along the slice axis with an inset
///     square. The frame must carry <see cref="VisualizationDataRequirements.BlockedFaces" />, or nothing is drawn.
/// </param>
public readonly record struct Render2DStyleOptions(
    bool ShowChunkOutlines = false,
    bool ShowVoxelOutlines = true,
    bool TransparentVoxels = false,
    bool ShowVelocityArrows = false,
    float VelocityArrowScale = VelocityArrows.DefaultScaleSeconds,
    bool ShowBlockedFaces = false);

/// <summary>
///     The frame data the viewport overlays read on top of the visualization.
/// </summary>
internal static class RenderOverlayData
{
    /// <summary>
    ///     Returns the extra data to pass as <c>additionalData</c> to the frame builder for the two viewports' styles.
    /// </summary>
    /// <remarks>
    ///     The builder copies face masks only on request, so a face overlay that is off costs nothing. Turning one on
    ///     widens the snapshot fields, and the frames after the host captures them carry the masks.
    /// </remarks>
    public static VisualizationDataRequirements Get(Render3DStyleOptions view3D, Render2DStyleOptions view2D)
    {
        return view3D.ShowBlockedFaces || view2D.ShowBlockedFaces
            ? VisualizationDataRequirements.BlockedFaces
            : VisualizationDataRequirements.None;
    }
}
