using Numos.SimDrawer;

namespace Numos.Viewer.Rendering;

/// <summary>
///     Optional visual treatments for the 3D simulation view.
/// </summary>
/// <param name="ShowChunkOutlines">Outline each chunk's bounds.</param>
/// <param name="ShowVoxelOutlines">
///     The view outlines the voxels if it has a focused chunk or the count is no more than
///     <see cref="SimulationRenderer.MaxOutlinedVoxels" />.
/// </param>
/// <param name="TransparentVoxels">Draw voxels at partial alpha.</param>
/// <param name="ShowVelocityArrows">Draw bulk-velocity arrows from the centers of sampled voxels.</param>
/// <param name="VelocityArrowScale">
///     The time in seconds for the arrow length. The view multiplies speed by this value and applies the limits in
///     <see cref="VelocityArrows" />.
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
/// <param name="ShowVoxelOutlines">
///     The view uses <see cref="SliceRenderer.MinOutlinePixels" /> for the minimum zoom and
///     <see cref="SliceRenderer.MaxOutlinedCells" /> for the cell count limit.
/// </param>
/// <param name="TransparentVoxels">Draw cells at partial alpha.</param>
/// <param name="ShowVelocityArrows">Draw in-plane bulk-velocity arrows from the centers of sampled cells.</param>
/// <param name="VelocityArrowScale">
///     The time in seconds for the arrow length. The view multiplies in-plane speed by this value and applies the
///     limits in <see cref="VelocityArrows" />.
/// </param>
/// <param name="ShowBlockedFaces">
///     The view marks blocked in-plane faces with thick cell edges. At 8 pixels per cell or more, circles mark
///     blocked faces along the slice axis. The view shows face marks only if the cell count in view is no more than
///     <see cref="SliceRenderer.MaxBlockedFaceCells" />.
///     Without <see cref="VisualizationDataRequirements.BlockedFaces" /> data, the slice has no face marks.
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