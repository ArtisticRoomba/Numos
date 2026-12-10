using System.Numerics;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.SimDrawer;
using Numos.Viewer.Ui;
using Raylib_cs;

namespace Numos.Viewer.Rendering;

/// <summary>
///     Defines voxel overlays for a rendered slice.
/// </summary>
/// <param name="Highlights">Voxel highlights to draw when their addresses occur in this slice.</param>
/// <param name="MarkInvalidCells">
///     Whether to cross out cells whose value is <see cref="VisualizationValueState.Invalid" />. Pass
///     <see langword="true" /> only when the frame has invalid cells, because the pass reads every cell in view.
/// </param>
public readonly record struct SliceRenderOptions(
    IReadOnlyList<VoxelHighlight>? Highlights = null,
    bool MarkInvalidCells = false);

/// <summary>
///     Draws a simulation slice with raylib's two-dimensional camera. The cells come from one texture.
/// </summary>
/// <remarks>
///     <para>
///         A plane can hold millions of cells, so the renderer never draws one rectangle per cell. It uploads
///         <see cref="SimulationSliceDrawData.Pixels" /> into one point-filtered texture when
///         <see cref="SimulationSliceDrawData.RenderVersion" /> changes, and it draws that texture as a single quad.
///         Outlines, arrows, and highlights cover only the part of the plane in view.
///     </para>
///     <para>
///         The renderer owns a GPU texture. It must be used on the GL thread and disposed before the window closes.
///         The texture is limited to <see cref="MaxTextureSize" /> cells per side.
///     </para>
/// </remarks>
public sealed class SliceRenderer : IDisposable
{
    /// <summary>
    ///     Largest plane width or height the renderer uploads. Common GPUs accept at least this size.
    /// </summary>
    public const int MaxTextureSize = 16384;

    /// <summary>
    ///     Cell size in screen pixels from which cell outlines appear. Smaller cells would turn into a dark mesh.
    /// </summary>
    public const float MinOutlinePixels = 8f;

    /// <summary>
    ///     Most cells that get an outline in one frame.
    /// </summary>
    public const int MaxOutlinedCells = 40_000;

    /// <summary>
    ///     The maximum number of cells in view that the blocked-face and invalid-cell passes read in one frame. Each
    ///     pass reads every cell, not only the cells it marks, so the viewer skips it for a zoomed-out plane of millions
    ///     of cells.
    /// </summary>
    public const int MaxBlockedFaceCells = 250_000;

    private const byte TransparentAlpha = 89;
    private const float ArrowThickness = 0.06f;
    private const float BlockedEdgeThickness = 0.12f;
    private const float SliceAxisMarkRadius = 0.3f;
    private const float SliceAxisMarkDotRadius = 0.08f;
    private const float SliceAxisMarkMinLineThickness = 0.05f;
    private const float SliceAxisMarkMaxLineThickness = 0.08f;
    private const float InvalidCrossArm = 5f / 14f;
    private const float InvalidCrossMinLineThickness = 0.1f;
    private const float InvalidCrossMaxLineThickness = 0.2f;
    // Below this many screen pixels per cell the dot and the cross look the same, so the marks are skipped.
    private const float MinSliceAxisMarkZoom = 8f;
    private const int SliceAxisMarkSegments = 32;
    private readonly static Color CellBorder = new(0f, 0f, 0f, 0.5f);

    /// <summary>
    ///     Relative luminance of the drawn cell above which a blocked-face mark turns dark. At about 0.18 the light and
    ///     the dark mark have the same contrast ratio against the cell.
    /// </summary>
    internal const float LightCellLuminance = 0.18f;

    internal readonly static Color LightMark = SimulationRenderer.ToRaylibColor(BlockedFacePaneBuilder.Color);
    internal readonly static Color DarkMark = SimulationRenderer.ToRaylibColor(ViewerTheme.RecessedSurface);
    private readonly static float[] LinearChannel = CreateLinearChannelTable();

    private bool _disposed;
    private bool _hasTexture;
    private Texture2D _texture;
    private ulong _uploadedVersion;

    /// <summary>
    ///     Gets the number of texture uploads so far. Tests and the performance overlay use it to see whether a frame
    ///     reused the texture.
    /// </summary>
    public int UploadCount { get; private set; }

    /// <summary>
    ///     Draws <paramref name="slice" /> in one-unit cells under <paramref name="camera" />, with V flipped so the
    ///     slice reads with its origin at the bottom left.
    /// </summary>
    /// <param name="slice">Slice to draw.</param>
    /// <param name="camera">2D camera for the slice. This method begins and ends its 2D mode.</param>
    /// <param name="viewportSize">Size in pixels of the render target, which decides the part in view.</param>
    /// <param name="options">Voxel highlights to outline.</param>
    /// <param name="style">Outline, transparency, velocity-arrow, and blocked-face treatments.</param>
    /// <exception cref="ArgumentNullException"><paramref name="slice" /> is <see langword="null" />.</exception>
    public void Draw(
        SimulationSliceDrawData slice,
        Camera2D camera,
        Vector2 viewportSize,
        SliceRenderOptions options = default,
        Render2DStyleOptions style = default)
    {
        ArgumentNullException.ThrowIfNull(slice);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (slice.Width <= 0 || slice.Height <= 0)
            return;

        bool textureReady = EnsureTexture(slice);
        var view = GetVisibleCells(slice, camera, viewportSize);

        Raylib.BeginMode2D(camera);
        try
        {
            if (textureReady)
                DrawTexture(slice, style);

            if (options.MarkInvalidCells)
                DrawInvalidCells(slice, camera.Zoom, view);

            if (style.ShowChunkOutlines)
                DrawChunkOutlines(slice, camera.Zoom, view);

            if (style.ShowVoxelOutlines)
                DrawVoxelOutlines(slice, camera.Zoom, view);

            if (style.ShowBlockedFaces)
                DrawBlockedFaces(slice, camera.Zoom, view, style.TransparentVoxels ? TransparentAlpha / 255f : 1f);

            if (style.ShowVelocityArrows)
                DrawVelocityArrows(slice, style.VelocityArrowScale, view);

            if (options.Highlights != null)
            {
                foreach (var highlight in options.Highlights)
                {
                    if (!slice.TryLocate(highlight.Address, out int u, out int v))
                        continue;

                    float thickness = Math.Max(ArrowThickness, 2f / camera.Zoom);
                    Raylib.DrawRectangleLinesEx(
                        GetCellRectangle(slice, u, v),
                        thickness,
                        SimulationRenderer.ToRaylibColor(highlight.Color));
                }
            }
        }
        finally
        {
            Raylib.EndMode2D();
        }
    }

    /// <summary>
    ///     Frees the texture. The renderer cannot draw afterwards.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ReleaseTexture();
    }

    /// <summary>
    ///     Frees the texture and keeps the renderer usable. The next draw uploads again.
    /// </summary>
    public void ReleaseTexture()
    {
        if (_hasTexture)
        {
            Raylib.UnloadTexture(_texture);
            _texture = default;
            _hasTexture = false;
        }

        _uploadedVersion = 0;
    }

    /// <summary>
    ///     Gets the cells in view, clipped to the plane.
    /// </summary>
    /// <param name="slice">Slice that is drawn.</param>
    /// <param name="camera">Camera that draws it.</param>
    /// <param name="viewportSize">Size in pixels of the render target.</param>
    /// <returns>The first cell and the number of cells on each axis. The range can be empty.</returns>
    internal static (int U, int V, int Columns, int Rows) GetVisibleCells(
        SimulationSliceDrawData slice,
        Camera2D camera,
        Vector2 viewportSize)
    {
        var topLeft = Raylib.GetScreenToWorld2D(Vector2.Zero, camera);
        var bottomRight = Raylib.GetScreenToWorld2D(viewportSize, camera);
        int firstU = Math.Clamp((int)MathF.Floor(topLeft.X), 0, slice.Width);
        int lastU = Math.Clamp((int)MathF.Ceiling(bottomRight.X), 0, slice.Width);

        // World Y is flipped against V: world Y = Height - V.
        int firstV = Math.Clamp((int)MathF.Floor(slice.Height - bottomRight.Y), 0, slice.Height);
        int lastV = Math.Clamp((int)MathF.Ceiling(slice.Height - topLeft.Y), 0, slice.Height);
        return (firstU, firstV, Math.Max(lastU - firstU, 0), Math.Max(lastV - firstV, 0));
    }

    private bool EnsureTexture(SimulationSliceDrawData slice)
    {
        if (slice.Width > MaxTextureSize || slice.Height > MaxTextureSize)
            return false;

        if (_hasTexture && (_texture.Width != slice.Width || _texture.Height != slice.Height))
            ReleaseTexture();

        if (!_hasTexture)
        {
            var image = Raylib.GenImageColor(slice.Width, slice.Height, Color.Blank);
            _texture = Raylib.LoadTextureFromImage(image);
            Raylib.UnloadImage(image);
            if (!Raylib.IsTextureValid(_texture))
            {
                _texture = default;
                return false;
            }

            Raylib.SetTextureFilter(_texture, TextureFilter.Point);
            Raylib.SetTextureWrap(_texture, TextureWrap.Clamp);
            _hasTexture = true;
            _uploadedVersion = 0;
        }

        if (_uploadedVersion != slice.RenderVersion)
        {
            Raylib.UpdateTexture(_texture, slice.Pixels);
            _uploadedVersion = slice.RenderVersion;
            UploadCount++;
        }

        return true;
    }

    private void DrawTexture(SimulationSliceDrawData slice, Render2DStyleOptions style)
    {
        // A negative source height flips the image, so row V = 0 lands at the bottom of the screen.
        var tint = style.TransparentVoxels ? new Color(255, 255, 255, (int)TransparentAlpha) : Color.White;
        Raylib.DrawTexturePro(
            _texture,
            new Rectangle(0f, 0f, slice.Width, -slice.Height),
            new Rectangle(0f, 0f, slice.Width, slice.Height),
            Vector2.Zero,
            0f,
            tint);
    }

    private static void DrawChunkOutlines(
        SimulationSliceDrawData slice,
        float zoom,
        (int U, int V, int Columns, int Rows) view)
    {
        float thickness = Math.Max(0.08f, 1.5f / zoom);
        foreach (var rect in slice.ChunkRects)
        {
            if (rect.U >= view.U + view.Columns ||
                rect.U + rect.Width <= view.U ||
                rect.V >= view.V + view.Rows ||
                rect.V + rect.Height <= view.V)
            {
                continue;
            }

            Raylib.DrawRectangleLinesEx(
                new Rectangle(rect.U, slice.Height - rect.V - rect.Height, rect.Width, rect.Height),
                thickness,
                Color.White);
        }
    }

    /// <summary>
    ///     Outlines each visible cell in view. It skips the work when cells are small or the view holds too many.
    /// </summary>
    private static void DrawVoxelOutlines(
        SimulationSliceDrawData slice,
        float zoom,
        (int U, int V, int Columns, int Rows) view)
    {
        if (zoom < MinOutlinePixels || (long)view.Columns * view.Rows > MaxOutlinedCells)
            return;

        float thickness = Math.Max(0.025f, 1f / zoom);
        ReadOnlySpan<byte> pixels = slice.Pixels;
        for (int v = view.V; v < view.V + view.Rows; v++)
        {
            for (int u = view.U; u < view.U + view.Columns; u++)
            {
                if (pixels[4 * (u + slice.Width * v) + 3] != 0)
                    Raylib.DrawRectangleLinesEx(GetCellRectangle(slice, u, v), thickness, CellBorder);
            }
        }
    }

    /// <summary>
    ///     Draws the in-plane velocity of visible cells in view as arrows from the cell centre. The slice-normal
    ///     component is dropped, so a cell moving straight through the plane shows no arrow. A view with more than
    ///     <see cref="VelocityArrows.MaxArrows" /> cells keeps every n-th cell on both axes.
    /// </summary>
    private static void DrawVelocityArrows(
        SimulationSliceDrawData slice,
        float scaleSeconds,
        (int U, int V, int Columns, int Rows) view)
    {
        if (view.Columns == 0 || view.Rows == 0)
            return;

        var color = SimulationRenderer.ToRaylibColor(ViewerTheme.FlowArrow);
        int step = VelocityArrows.GetViewStep(view.Columns, view.Rows);
        int offset = step / 2;
        ReadOnlySpan<byte> pixels = slice.Pixels;

        // Align to multiples of the step in plane coordinates, so panning does not make arrows jump between cells.
        int startV = FirstAligned(view.V, step, offset);
        int startU = FirstAligned(view.U, step, offset);
        for (int v = startV; v < view.V + view.Rows; v += step)
        {
            for (int u = startU; u < view.U + view.Columns; u += step)
            {
                if (pixels[4 * (u + slice.Width * v) + 3] == 0 || !slice.TryGetCell(u, v, out var cell))
                    continue;

                (float velocityU, float velocityV) = slice.GetInPlaneVelocity(cell);
                if (!VelocityArrows.TryGetShaft(new Vector2(velocityU, velocityV), scaleSeconds, out var shaft))
                    continue;

                // Same V flip as the cells: screen Y grows downward, slice V grows upward.
                var screenShaft = new Vector2(shaft.X, -shaft.Y);
                var start = new Vector2(u + 0.5f, slice.Height - v - 0.5f);
                var tip = start + screenShaft;
                (Vector2 left, Vector2 right) = VelocityArrows.GetHead(tip, screenShaft);
                Raylib.DrawLineEx(start, tip, ArrowThickness, color);
                Raylib.DrawLineEx(tip, left, ArrowThickness, color);
                Raylib.DrawLineEx(tip, right, ArrowThickness, color);
            }
        }
    }

    /// <summary>
    ///     Draws the blocked faces of each cell in view, filtered or not, so a wall shows adjacent to air that the
    ///     filter does not show. When you zoom out, the edges stay at least 2 px thick, but not more than half a cell.
    ///     Each cell gets the mark colour that contrasts with the colour drawn under it, and <c>opacity</c> is the
    ///     opacity the cell texture is drawn with.
    /// </summary>
    private static void DrawBlockedFaces(
        SimulationSliceDrawData slice,
        float zoom,
        (int U, int V, int Columns, int Rows) view,
        float opacity)
    {
        if ((long)view.Columns * view.Rows > MaxBlockedFaceCells)
            return;

        ReadOnlySpan<byte> pixels = slice.Pixels;
        var background = SimulationRenderer.ToRaylibColor(ViewerTheme.ViewportBackground);
        float thickness = Math.Clamp(2f / zoom, BlockedEdgeThickness, 0.5f);
        float lineThickness = Math.Clamp(1f / zoom, SliceAxisMarkMinLineThickness, SliceAxisMarkMaxLineThickness);
        bool drawSliceAxisMarks = zoom >= MinSliceAxisMarkZoom;
        for (int v = view.V; v < view.V + view.Rows; v++)
        {
            for (int u = view.U; u < view.U + view.Columns; u++)
            {
                if (!slice.TryGetCell(u, v, out var cell) || cell.Voxel.BlockedFaces == VoxelFaces.None)
                    continue;

                var sides = SimulationFrameBuilder.ProjectFacesOntoSlice(slice.Axis, cell.Voxel.BlockedFaces);
                if (!drawSliceAxisMarks)
                    sides &= ~(SliceCellSides.OutOfPage | SliceCellSides.IntoPage);

                int pixel = 4 * (u + slice.Width * v);
                var drawn = new Color(pixels[pixel], pixels[pixel + 1], pixels[pixel + 2], pixels[pixel + 3]);
                var color = GetBlockedFaceMarkColor(drawn, opacity, background);
                DrawBlockedSides(GetCellRectangle(slice, u, v), sides, thickness, lineThickness, color);
            }
        }
    }

    private static void DrawInvalidCells(
        SimulationSliceDrawData slice,
        float zoom,
        (int U, int V, int Columns, int Rows) view)
    {
        if ((long)view.Columns * view.Rows > MaxBlockedFaceCells)
            return;

        float lineThickness = Math.Clamp(1f / zoom, InvalidCrossMinLineThickness, InvalidCrossMaxLineThickness);
        for (int v = view.V; v < view.V + view.Rows; v++)
        {
            for (int u = view.U; u < view.U + view.Columns; u++)
            {
                if (!slice.TryGetCell(u, v, out var cell) || cell.Voxel.ValueState != VisualizationValueState.Invalid)
                    continue;

                var rectangle = GetCellRectangle(slice, u, v);
                var centre = new Vector2(rectangle.X + rectangle.Width * 0.5f, rectangle.Y + rectangle.Height * 0.5f);
                DrawCross(centre, InvalidCrossArm, lineThickness, DarkMark);
            }
        }
    }

    private static void DrawBlockedSides(
        Rectangle cell,
        SliceCellSides sides,
        float thickness,
        float lineThickness,
        Color color)
    {
        // GetCellRectangle reverses V, so the +V edge is the top of the rectangle and the -V edge is its bottom.
        if ((sides & SliceCellSides.NegativeU) != 0)
            Raylib.DrawRectangleRec(new Rectangle(cell.X, cell.Y, thickness, cell.Height), color);

        if ((sides & SliceCellSides.PositiveU) != 0)
            Raylib.DrawRectangleRec(new Rectangle(cell.X + cell.Width - thickness, cell.Y, thickness, cell.Height), color);

        if ((sides & SliceCellSides.PositiveV) != 0)
            Raylib.DrawRectangleRec(new Rectangle(cell.X, cell.Y, cell.Width, thickness), color);

        if ((sides & SliceCellSides.NegativeV) != 0)
            Raylib.DrawRectangleRec(new Rectangle(cell.X, cell.Y + cell.Height - thickness, cell.Width, thickness), color);

        // A face on the slice axis has no edge to draw. A circle with a dot marks the face toward the viewer, a circle
        // with a cross the face away from the viewer, and a filled circle both.
        const SliceCellSides sliceAxisSides = SliceCellSides.OutOfPage | SliceCellSides.IntoPage;
        if ((sides & sliceAxisSides) == 0)
            return;

        var centre = new Vector2(cell.X + cell.Width * 0.5f, cell.Y + cell.Height * 0.5f);
        if ((sides & sliceAxisSides) == sliceAxisSides)
        {
            Raylib.DrawCircleV(centre, SliceAxisMarkRadius, color);
            return;
        }

        Raylib.DrawRing(
            centre,
            SliceAxisMarkRadius - lineThickness,
            SliceAxisMarkRadius,
            0f,
            360f,
            SliceAxisMarkSegments,
            color);

        if ((sides & SliceCellSides.IntoPage) != 0)
        {
            float arm = (SliceAxisMarkRadius - lineThickness) * MathF.Sqrt(0.5f);
            DrawCross(centre, arm, lineThickness, color);
        }

        if ((sides & SliceCellSides.OutOfPage) != 0)
            Raylib.DrawCircleV(centre, SliceAxisMarkDotRadius, color);
    }

    private static void DrawCross(Vector2 centre, float arm, float lineThickness, Color color)
    {
        Raylib.DrawLineEx(centre + new Vector2(-arm, -arm), centre + new Vector2(arm, arm), lineThickness, color);
        Raylib.DrawLineEx(centre + new Vector2(-arm, arm), centre + new Vector2(arm, -arm), lineThickness, color);
    }

    /// <summary>
    ///     Picks <see cref="DarkMark" /> or <see cref="LightMark" /> for a blocked-face mark, whichever contrasts with
    ///     the colour on screen under it.
    /// </summary>
    /// <param name="cell">The cell colour in the slice texture. Alpha 0 is a transparent cell.</param>
    /// <param name="opacity">The opacity the texture is drawn with, from 0 to 1.</param>
    /// <param name="background">The colour behind the texture.</param>
    internal static Color GetBlockedFaceMarkColor(Color cell, float opacity, Color background)
    {
        // The framebuffer blends the sRGB bytes, so blend them here too before taking the luminance.
        float alpha = cell.A / 255f * opacity;
        var onScreen = new Color(
            Blend(cell.R, background.R, alpha),
            Blend(cell.G, background.G, alpha),
            Blend(cell.B, background.B, alpha),
            (byte)255);
        return GetLuminance(onScreen) > LightCellLuminance ? DarkMark : LightMark;
    }

    private static byte Blend(byte over, byte under, float alpha)
    {
        return (byte)MathF.Round(alpha * over + (1f - alpha) * under);
    }

    private static float GetLuminance(Color color)
    {
        return 0.2126f * LinearChannel[color.R] + 0.7152f * LinearChannel[color.G] + 0.0722f * LinearChannel[color.B];
    }

    private static float[] CreateLinearChannelTable()
    {
        float[] table = new float[256];
        for (int i = 0; i < table.Length; i++)
        {
            float c = i / 255f;
            table[i] = c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        return table;
    }

    private static int FirstAligned(int first, int step, int offset)
    {
        int aligned = first - first % step + offset;
        return aligned < first ? aligned + step : aligned;
    }

    private static Rectangle GetCellRectangle(SimulationSliceDrawData slice, int u, int v)
    {
        // Raylib's 2D screen coordinates grow downward. Flip V so the slice keeps a
        // bottom-left origin when ImGui shows its render texture.
        return new Rectangle(u, slice.Height - v - 1, 1f, 1f);
    }
}
