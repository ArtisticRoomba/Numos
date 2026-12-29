using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.SimDrawer;
using Numos.Viewer.Rendering;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

/// <summary>
///     Draws face masks as an unfolded cube, both the face draft editors and read-only views of a voxel's faces. The net
///     is a cross with +Z in the middle, -X and +X to its sides, +Y above, -Y below and -Z at the far right. The default
///     slice looks down Z with X right and Y up, so the net matches it.
/// </summary>
internal static class VoxelFacePicker
{
    /// <summary>
    ///     How <see cref="DrawFaceState" /> shows one face.
    /// </summary>
    public enum FaceStateLook
    {
        /// <summary>
        ///     The face is open air, or its factor is not known.
        /// </summary>
        Open,

        /// <summary>
        ///     The factor is above 0 and below 1.
        /// </summary>
        PartOpen,

        /// <summary>
        ///     The voxel does not block the face, but the factor is 0. The neighbour blocks it or is not air.
        /// </summary>
        BlockedByNeighbour,

        /// <summary>
        ///     The voxel's own mask blocks the face.
        /// </summary>
        Blocked
    }

    /// <summary>
    ///     The net width in cells.
    /// </summary>
    public const int Columns = 4;

    /// <summary>
    ///     The net height in cells.
    /// </summary>
    public const int Rows = 3;

    // Tab order follows submission order, so the cells go in reading order. Arrow keys use cell positions.
    private readonly static int[] ReadingOrder;

    private static readonly Vector4 Pane = ToVector(BlockedFacePaneBuilder.Color);
    private static readonly Vector4 PaneHovered = new(Pane.X * 0.89f, Pane.Y * 0.89f, Pane.Z * 0.89f, Pane.W);
    private static readonly Vector4 NeighbourBlocked = new(138f / 255f, 147f / 255f, 156f / 255f, 1f);
    private static readonly Vector4 PartShut = new(92f / 255f, 101f / 255f, 110f / 255f, 1f);

    // The net that a mouse press started a drag on, and the value the drag paints. Only one drag runs at a time, so
    // one field serves every net.
    private static (uint NetId, bool Value)? s_drag;

    static VoxelFacePicker()
    {
        Net = BuildNet();
        ReadingOrder = BuildReadingOrder();
    }

    /// <summary>
    ///     The six faces in slot order (<see cref="VoxelFaceLabels.Faces" />), each with its cell in the net. Column and
    ///     row count from the top left, from 0.
    /// </summary>
    public static IReadOnlyList<(VoxelFaces Face, string Label, int Column, int Row)> Net { get; }

    /// <summary>
    ///     Returns the faces that <paramref name="faces" /> does not have, within <see cref="VoxelFaces.All" />.
    /// </summary>
    public static VoxelFaces Invert(VoxelFaces faces)
    {
        return ~faces & VoxelFaces.All;
    }

    /// <summary>
    ///     Formats the text after the swatch: the faces, after the mode word in Block and Unblock mode.
    /// </summary>
    public static string FormatSummary(VoxelFaces faces, BlockedFacesEditMode mode)
    {
        string list = VoxelFaceLabels.Format(faces, Locale.GetString("blocked-faces-none"));
        string modeKey = mode switch
        {
            BlockedFacesEditMode.Block => "block",
            BlockedFacesEditMode.Unblock => "unblock",
            _ => "set"
        };

        return Locale.GetString("blocked-faces-summary", ("mode", modeKey), ("faces", list));
    }

    public static float GetSwatchWidth()
    {
        float scale = Scale();
        return SmallNetSize(MathF.Round(4f * scale), SmallGap(scale)).X + 2f * MathF.Round(4f * scale);
    }

    /// <summary>
    ///     Draws a swatch button with a miniature of the net, then the summary text. The swatch opens a popup with the
    ///     mode buttons, the net and the All, None and Invert buttons.
    /// </summary>
    /// <param name="id">The ImGui id prefix.</param>
    /// <param name="faces">The draft to edit.</param>
    /// <param name="mode">The mode to edit. It decides how the cells and the swatch show the draft.</param>
    /// <param name="selection">
    ///     Gets the faces of the selected air voxels. The popup calls it each frame that it is open and shows the
    ///     result beside the net, with a button that marks <see cref="FaceSelectionSummary.Every" />. A
    ///     <see langword="null" /> source or result, or a count of 0, hides that column.
    /// </param>
    /// <returns><see langword="true" /> when the draft or the mode changed.</returns>
    public static bool DrawSwatch(
        string id,
        ref VoxelFaces faces,
        ref BlockedFacesEditMode mode,
        Func<FaceSelectionSummary?>? selection = null)
    {
        ImGui.PushID(id);
        const string popupId = "faces-popup";
        bool open = ImGui.IsPopupOpen(popupId);
        float scale = Scale();
        float cell = MathF.Round(4f * scale);
        float gap = SmallGap(scale);
        var mini = SmallNetSize(cell, gap);
        var size = new Vector2(GetSwatchWidth(), ImGui.GetFrameHeight());

        if (open)
            ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));

        if (ImGui.Button("##swatch", size))
            ImGui.OpenPopup(popupId);

        if (open)
            ImGui.PopStyleColor();

        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        bool unblock = mode == BlockedFacesEditMode.Unblock;
        DrawSmallNet(
            min + ((max - min) - mini) * 0.5f,
            cell,
            gap,
            unblock ? VoxelFaces.None : faces,
            outlined: unblock ? faces : VoxelFaces.None,
            borders: false);

        ImGuiExtensions.ItemTooltip(Locale.GetString("blocked-faces"));

        ImGui.SameLine();
        ImGui.TextUnformatted(FormatSummary(faces, mode));

        bool changed = false;
        ImGui.SetNextWindowPos(new Vector2(min.X, max.Y + ImGui.GetStyle().ItemSpacing.Y), ImGuiCond.Appearing);
        if (ImGui.BeginPopup(popupId))
        {
            // The toolbar draws the swatch with taller frame padding. The popup contents use the theme padding.
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, ViewerTheme.FramePadding);
            changed |= DrawModeButtons(ref mode);
            changed |= DrawNet("net", ref faces, mode);
            if (selection?.Invoke() is { Count: > 0 } summary)
                changed |= DrawSelectionColumn(summary, ref faces);

            changed |= DrawQuickButtons("quick", ref faces, vertical: false);
            ImGui.PopStyleVar();
            ImGui.EndPopup();
        }

        ImGui.PopID();
        return changed;
    }

    /// <summary>
    ///     Draws the net as six toggle cells. A press toggles a cell, and dragging over other cells while the button is
    ///     held sets them to the same new value.
    /// </summary>
    /// <param name="id">The ImGui id prefix.</param>
    /// <param name="faces">The draft to edit.</param>
    /// <param name="mode">
    ///     The mode that the draft is for. <see langword="null" /> draws the Set look, for a draft that replaces the
    ///     mask.
    /// </param>
    /// <returns><see langword="true" /> when the draft changed.</returns>
    public static bool DrawNet(string id, ref VoxelFaces faces, BlockedFacesEditMode? mode)
    {
        if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            s_drag = null;

        uint netId = ImGui.GetID(id);
        ImGui.PushID(id);
        float scale = Scale();
        float gap = CellGap(scale);
        var cellSize = new Vector2(CellSize());
        var origin = ImGui.GetCursorScreenPos();
        bool changed = false;

        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 0f);
        foreach (int slot in ReadingOrder)
        {
            var (face, label, column, row) = Net[slot];
            bool marked = (faces & face) != 0;
            var look = GetLook(marked, mode ?? BlockedFacesEditMode.Set);
            var position = origin + new Vector2(column, row) * (cellSize.X + gap);

            ImGui.SetCursorScreenPos(position);
            PushCellColors(look);
            ImGui.Button($"##{slot}", cellSize);
            ImGui.PopStyleColor(3);

            bool? paint = null;
            if (ImGui.IsItemActivated())
            {
                paint = !marked;
                if (ImGui.IsMouseDown(ImGuiMouseButton.Left))
                    s_drag = (netId, !marked);
            }
            else if (s_drag is { } drag &&
                     drag.NetId == netId &&
                     drag.Value != marked &&
                     ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenBlockedByActiveItem))
            {
                paint = drag.Value;
            }

            if (paint is { } value)
            {
                faces = value ? faces | face : faces & ~face;
                changed = true;
            }

            DrawCellDecoration(position, cellSize, label, slot, look, scale);
        }

        ImGui.PopStyleVar();
        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(Columns, Rows) * (cellSize.X + gap) - new Vector2(gap));
        ImGui.PopID();
        return changed;
    }

    /// <summary>
    ///     Draws the All, None and Invert buttons.
    /// </summary>
    /// <param name="id">The ImGui id prefix.</param>
    /// <param name="faces">The draft to edit.</param>
    /// <param name="vertical">
    ///     Stacks the buttons in a column of equal widths, to stand beside the net. Otherwise they stand in a row.
    /// </param>
    /// <returns><see langword="true" /> when the draft changed.</returns>
    public static bool DrawQuickButtons(string id, ref VoxelFaces faces, bool vertical)
    {
        string all = Locale.GetString("faces-all");
        string none = Locale.GetString("faces-none");
        string invert = Locale.GetString("faces-invert");
        var size = Vector2.Zero;
        if (vertical)
        {
            float widest = MathF.Max(
                ImGui.CalcTextSize(all).X,
                MathF.Max(ImGui.CalcTextSize(none).X, ImGui.CalcTextSize(invert).X));

            size.X = widest + 2f * ImGui.GetStyle().FramePadding.X;
        }

        var result = faces;
        if (ImGui.Button($"{all}##{id}-all", size))
            result = VoxelFaces.All;

        if (!vertical)
            ImGui.SameLine();

        if (ImGui.Button($"{none}##{id}-none", size))
            result = VoxelFaces.None;

        if (!vertical)
            ImGui.SameLine();

        if (ImGui.Button($"{invert}##{id}-invert", size))
            result = Invert(faces);

        bool changed = result != faces;
        faces = result;
        return changed;
    }

    /// <summary>
    ///     Draws a voxel's faces as a read-only net with the cell size of <see cref="DrawNet" />, shrunk to fit the
    ///     available width. Each cell shows its label, its face factor and the look from <see cref="GetStateLook" />.
    ///     A part-open cell fills from the bottom to the shut part of the face.
    /// </summary>
    /// <remarks>
    ///     A cell too short for two lines above the axis stripe drops the factor, and a cell shorter than a frame drops
    ///     the label too. The colours still show the state.
    /// </remarks>
    /// <param name="own">The voxel's own mask.</param>
    /// <param name="factors">
    ///     The six face factors in slot order, as <see cref="VoxelFaceState.FaceFactors" /> gives them.
    ///     <see langword="null" /> draws only the own mask, with no numbers, while the factors are not known.
    /// </param>
    public static void DrawFaceState(VoxelFaces own, IReadOnlyList<float>? factors)
    {
        float scale = Scale();
        float gap = CellGap(scale);
        float fit = MathF.Floor((ImGui.GetContentRegionAvail().X - (Columns - 1) * gap) / Columns);
        var cellSize = new Vector2(MathF.Max(1f, MathF.Min(CellSize(), fit)));
        float lineGap = LineGap(scale);
        float twoLines = 2f * ImGui.GetFontSize() + lineGap + StripeInset(scale) + StripeHeight(scale);
        int lines = cellSize.Y >= twoLines ? 2 : cellSize.Y >= ImGui.GetFrameHeight() ? 1 : 0;
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(Columns, Rows) * (cellSize.X + gap) - new Vector2(gap));

        var draw = ImGui.GetWindowDrawList();
        for (int slot = 0; slot < Net.Count; slot++)
        {
            var (face, label, column, row) = Net[slot];
            float? factor = factors != null && slot < factors.Count ? factors[slot] : null;
            var look = GetStateLook((own & face) != 0, factor);
            var min = origin + new Vector2(column, row) * (cellSize.X + gap);
            DrawStateCell(draw, min, cellSize, label, slot, look, factor, lines, scale);
        }
    }

    /// <summary>
    ///     Draws a voxel's own mask as a small read-only net with no labels, for tooltips. A blocked face is light and
    ///     an open face is dark.
    /// </summary>
    /// <param name="own">The voxel's own mask.</param>
    public static void DrawCompactFaceState(VoxelFaces own)
    {
        SmallNetItem(MathF.Round(0.5f * ImGui.GetFrameHeight()), SmallGap(Scale()), own);
    }

    /// <summary>
    ///     Draws what Paint Faces would do to a voxel: a small net of the mask now, an arrow, a small net of the mask
    ///     after, and a text line with both masks. The faces that change have a dashed focus outline in the second net.
    /// </summary>
    /// <param name="now">The voxel's own mask.</param>
    /// <param name="draft">The tool's faces.</param>
    /// <param name="mode">How the draft changes the mask.</param>
    public static void DrawPaintPreview(VoxelFaces now, VoxelFaces draft, BlockedFacesEditMode mode)
    {
        float scale = Scale();
        float cell = MathF.Round(11f * scale);
        float gap = SmallGap(scale);
        var after = VoxelFaceEdits.Combine(now, draft, mode);

        SmallNetItem(cell, gap, now);
        ImGui.SameLine();
        DrawArrow(new Vector2(MathF.Round(12f * scale), SmallNetSize(cell, gap).Y), scale);
        ImGui.SameLine();
        SmallNetItem(cell, gap, after, changed: GetPreviewChanges(now, draft, mode));

        string none = Locale.GetString("blocked-faces-none");
        ImGuiExtensions.TextColoredUnformatted(
            ViewerTheme.SecondaryText,
            $"{VoxelFaceLabels.Format(now, none)} -> {VoxelFaceLabels.Format(after, none)}");
    }

    /// <summary>
    ///     Returns the faces whose bit Paint Faces would flip on a voxel.
    /// </summary>
    /// <param name="now">The voxel's own mask.</param>
    /// <param name="draft">The tool's faces.</param>
    /// <param name="mode">How the draft changes the mask.</param>
    public static VoxelFaces GetPreviewChanges(VoxelFaces now, VoxelFaces draft, BlockedFacesEditMode mode)
    {
        return (now ^ VoxelFaceEdits.Combine(now, draft, mode)) & VoxelFaces.All;
    }

    /// <summary>
    ///     Classifies one face for <see cref="DrawFaceState" />.
    /// </summary>
    /// <param name="ownBlocked">Whether the voxel's own mask blocks the face.</param>
    /// <param name="factor">The face factor in [0, 1], or <see langword="null" /> when it is not known.</param>
    public static FaceStateLook GetStateLook(bool ownBlocked, float? factor)
    {
        if (ownBlocked)
            return FaceStateLook.Blocked;

        return factor switch
        {
            null => FaceStateLook.Open,
            <= 0f => FaceStateLook.BlockedByNeighbour,
            < 1f => FaceStateLook.PartOpen,
            _ => FaceStateLook.Open
        };
    }

    private static bool DrawSelectionColumn(FaceSelectionSummary summary, ref VoxelFaces faces)
    {
        float scale = Scale();
        float netHeight = ImGui.GetItemRectSize().Y;
        float spacing = MathF.Round(10f * scale);
        ImGui.SameLine(0f, spacing);
        var top = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(
            top + new Vector2(0.5f, 0f),
            top + new Vector2(0.5f, netHeight),
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));

        ImGui.SetCursorScreenPos(top + new Vector2(spacing, 0f));
        ImGui.BeginGroup();
        ImGuiExtensions.TextColoredUnformatted(ViewerTheme.SecondaryText, Locale.GetString("faces-selection"));
        SmallNetItem(MathF.Round(15f * scale), SmallGap(scale), summary.Every, summary.Any & ~summary.Every);
        ImGui.TextUnformatted(Locale.GetString("faces-selection-count", ("count", summary.Count)));

        bool changed = false;
        if (ImGui.Button($"{Locale.GetString("faces-use-selection")}##use-selection") && faces != summary.Every)
        {
            faces = summary.Every;
            changed = true;
        }

        ImGuiExtensions.ItemTooltip(Locale.GetString("faces-use-selection-tooltip"));
        ImGui.EndGroup();
        return changed;
    }

    private static void DrawStateCell(
        ImDrawListPtr draw,
        Vector2 min,
        Vector2 size,
        string label,
        int slot,
        FaceStateLook look,
        float? factor,
        int lines,
        float scale)
    {
        var max = min + size;
        Vector4 fill;
        Vector4 border;
        Vector4 text;
        Vector4 valueText;
        switch (look)
        {
            case FaceStateLook.Blocked:
                fill = border = Pane;
                text = valueText = ViewerTheme.RecessedSurface;
                break;
            case FaceStateLook.BlockedByNeighbour:
                fill = border = NeighbourBlocked;
                text = valueText = ViewerTheme.RecessedSurface;
                break;
            default:
                fill = ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBg];
                border = ViewerTheme.ControlOutline;
                text = ViewerTheme.PrimaryText;
                valueText = ViewerTheme.SecondaryText;
                break;
        }

        draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(fill));
        if (look == FaceStateLook.PartOpen && factor is { } open)
        {
            float shut = MathF.Round((1f - open) * size.Y);
            draw.AddRectFilled(new Vector2(min.X, max.Y - shut), max, ImGui.ColorConvertFloat4ToU32(PartShut));
        }

        draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(border));

        var labelSize = ImGui.CalcTextSize(label);
        if (lines == 1 || (lines == 2 && factor == null))
        {
            draw.AddText(min + (size - labelSize) * 0.5f, ImGui.ColorConvertFloat4ToU32(text), label);
        }
        else if (lines == 2 && factor is { } value)
        {
            // The two lines share the space above the axis stripe.
            string number = value.ToString("F2", CultureInfo.InvariantCulture);
            var numberSize = ImGui.CalcTextSize(number);
            float lineGap = LineGap(scale);
            float bottom = max.Y - StripeInset(scale) - StripeHeight(scale);
            float y = min.Y + MathF.Round((bottom - min.Y - labelSize.Y - lineGap - numberSize.Y) * 0.5f);
            draw.AddText(
                new Vector2(min.X + MathF.Round((size.X - labelSize.X) * 0.5f), y),
                ImGui.ColorConvertFloat4ToU32(text),
                label);

            draw.AddText(
                new Vector2(min.X + MathF.Round((size.X - numberSize.X) * 0.5f), y + labelSize.Y + lineGap),
                ImGui.ColorConvertFloat4ToU32(valueText),
                number);
        }

        DrawAxisStripe(draw, min, max, slot, scale);
    }

    private static void DrawArrow(Vector2 size, float scale)
    {
        var min = ImGui.GetCursorScreenPos();
        ImGui.Dummy(size);
        var draw = ImGui.GetWindowDrawList();
        uint color = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        float y = min.Y + MathF.Floor(size.Y * 0.5f) + 0.5f;
        float head = MathF.Max(2f, MathF.Round(3f * scale));
        float left = min.X + 1f;
        float right = min.X + size.X - 1f;
        draw.AddLine(new Vector2(left, y), new Vector2(right - head, y), color);
        draw.AddTriangleFilled(
            new Vector2(right, y),
            new Vector2(right - head, y - head),
            new Vector2(right - head, y + head),
            color);
    }

    private static bool DrawModeButtons(ref BlockedFacesEditMode mode)
    {
        BlockedFacesEditMode[] modes =
            [BlockedFacesEditMode.Set, BlockedFacesEditMode.Block, BlockedFacesEditMode.Unblock];

        float padding = ImGui.GetStyle().FramePadding.X;
        float netWidth = Columns * CellSize() + (Columns - 1) * CellGap(Scale());

        float width = netWidth / modes.Length;
        foreach (var each in modes)
            width = MathF.Max(width, ImGui.CalcTextSize(GetModeLabel(each)).X + 2f * padding);

        bool changed = false;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, ImGui.GetStyle().ItemSpacing with { X = 0f });
        for (int index = 0; index < modes.Length; index++)
        {
            if (index > 0)
                ImGui.SameLine();

            bool active = modes[index] == mode;
            if (active)
                ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));

            if (ImGui.Button($"{GetModeLabel(modes[index])}##mode-{index}", new Vector2(width, 0f)) && !active)
            {
                mode = modes[index];
                changed = true;
            }

            if (active)
                ImGui.PopStyleColor();

            ImGuiExtensions.ItemTooltip(GetModeTooltip(modes[index]));
        }

        ImGui.PopStyleVar();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("blocked-faces-mode-tooltip"));
        return changed;
    }

    private static string GetModeLabel(BlockedFacesEditMode mode)
    {
        return mode switch
        {
            BlockedFacesEditMode.Block => Locale.GetString("faces-mode-block"),
            BlockedFacesEditMode.Unblock => Locale.GetString("faces-mode-unblock"),
            _ => Locale.GetString("faces-mode-set")
        };
    }

    private static string GetModeTooltip(BlockedFacesEditMode mode)
    {
        return mode switch
        {
            BlockedFacesEditMode.Block => Locale.GetString("faces-mode-block-tooltip"),
            BlockedFacesEditMode.Unblock => Locale.GetString("faces-mode-unblock-tooltip"),
            _ => Locale.GetString("faces-mode-set-tooltip")
        };
    }

    private static CellLook GetLook(bool marked, BlockedFacesEditMode mode)
    {
        return (marked, mode) switch
        {
            (true, BlockedFacesEditMode.Unblock) => CellLook.Cleared,
            (true, _) => CellLook.Blocked,
            (false, BlockedFacesEditMode.Set) => CellLook.Open,
            _ => CellLook.LeftAsIs
        };
    }

    private static void PushCellColors(CellLook look)
    {
        if (look == CellLook.Blocked)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, Pane);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, PaneHovered);
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, PaneHovered);
            return;
        }

        ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.FrameBg));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ImGui.GetColorU32(ImGuiCol.FrameBgHovered));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, ImGui.GetColorU32(ImGuiCol.FrameBgActive));
    }

    /// <summary>
    ///     Draws the border, the hatch, the label and the axis stripe over a cell button. The button has no label, so
    ///     the hatch stays under the text.
    /// </summary>
    private static void DrawCellDecoration(Vector2 min, Vector2 size, string label, int slot, CellLook look, float scale)
    {
        var draw = ImGui.GetWindowDrawList();
        var max = min + size;
        uint pane = ImGui.ColorConvertFloat4ToU32(Pane);
        Vector4 text;
        switch (look)
        {
            case CellLook.Blocked:
                draw.AddRect(min, max, pane);
                text = ViewerTheme.RecessedSurface;
                break;
            case CellLook.Cleared:
                DrawHatch(draw, min, max, MathF.Max(1f, MathF.Round(5f * scale)));
                draw.AddRect(min + new Vector2(0.5f), max - new Vector2(0.5f), pane, 0f, ImDrawFlags.None, 2f);
                text = ViewerTheme.PrimaryText;
                break;
            case CellLook.LeftAsIs:
                DrawDashedRect(
                    draw,
                    min,
                    max,
                    ImGui.GetColorU32(ImGuiCol.Border),
                    MathF.Round(3f * scale),
                    MathF.Max(1f, MathF.Round(2f * scale)));

                text = ViewerTheme.SecondaryText;
                break;
            default:
                draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(ViewerTheme.ControlOutline));
                text = ViewerTheme.PrimaryText;
                break;
        }

        var labelSize = ImGui.CalcTextSize(label);
        draw.AddText(min + (size - labelSize) * 0.5f, ImGui.ColorConvertFloat4ToU32(text), label);

        DrawAxisStripe(draw, min, max, slot, scale);
    }

    private static void DrawAxisStripe(ImDrawListPtr draw, Vector2 min, Vector2 max, int slot, float scale)
    {
        float inset = StripeInset(scale);
        float stripe = StripeHeight(scale);
        draw.AddRectFilled(
            new Vector2(min.X + inset, max.Y - inset - stripe),
            new Vector2(max.X - inset, max.Y - inset),
            ImGui.ColorConvertFloat4ToU32(GetAxisColor(slot)));
    }

    private static float StripeInset(float scale)
    {
        return MathF.Round(3f * scale);
    }

    private static float StripeHeight(float scale)
    {
        return MathF.Max(1f, MathF.Round(2f * scale));
    }

    private static float LineGap(float scale)
    {
        return MathF.Max(1f, MathF.Round(scale));
    }

    /// <summary>
    ///     Draws lines from bottom left to top right, <paramref name="spacing" /> apart, clipped to the cell.
    /// </summary>
    private static void DrawHatch(ImDrawListPtr draw, Vector2 min, Vector2 max, float spacing)
    {
        uint color = ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine);
        float height = max.Y - min.Y;
        draw.PushClipRect(min, max, true);
        for (float x = min.X; x < max.X + height; x += spacing)
            draw.AddLine(new Vector2(x - height, max.Y), new Vector2(x, min.Y), color);

        draw.PopClipRect();
    }

    private static void DrawDashedRect(ImDrawListPtr draw, Vector2 min, Vector2 max, uint color, float dash, float gap)
    {
        // Lines sit on pixel centres, as ImDrawList.AddRect places a 1 px border.
        float left = min.X + 0.5f;
        float top = min.Y + 0.5f;
        float right = max.X - 0.5f;
        float bottom = max.Y - 0.5f;
        for (float x = left; x < right; x += dash + gap)
        {
            float end = MathF.Min(x + dash, right);
            draw.AddLine(new Vector2(x, top), new Vector2(end, top), color);
            draw.AddLine(new Vector2(x, bottom), new Vector2(end, bottom), color);
        }

        for (float y = top; y < bottom; y += dash + gap)
        {
            float end = MathF.Min(y + dash, bottom);
            draw.AddLine(new Vector2(left, y), new Vector2(left, end), color);
            draw.AddLine(new Vector2(right, y), new Vector2(right, end), color);
        }
    }

    /// <summary>
    ///     Draws a small net with no labels. A cell in <paramref name="full" /> has the pane colour. A cell in
    ///     <paramref name="half" /> only has it in its lower-right half. A cell in <paramref name="changed" /> gets a
    ///     dashed focus outline, and a cell in <paramref name="outlined" /> a pane-colour outline. With
    ///     <paramref name="borders" />, the other cells that are not full get a control outline.
    /// </summary>
    private static void DrawSmallNet(
        Vector2 origin,
        float cell,
        float gap,
        VoxelFaces full,
        VoxelFaces half = VoxelFaces.None,
        VoxelFaces outlined = VoxelFaces.None,
        VoxelFaces changed = VoxelFaces.None,
        bool borders = true)
    {
        var draw = ImGui.GetWindowDrawList();
        uint pane = ImGui.ColorConvertFloat4ToU32(Pane);
        uint open = ImGui.GetColorU32(ImGuiCol.FrameBg);
        uint outline = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ControlOutline);
        uint focus = ImGui.ColorConvertFloat4ToU32(ViewerTheme.Focus);
        foreach (var (face, _, column, row) in Net)
        {
            var min = origin + new Vector2(column, row) * (cell + gap);
            var max = min + new Vector2(cell);
            bool filled = (full & face) != 0;
            draw.AddRectFilled(min, max, filled ? pane : open);
            if (!filled && (half & face) != 0)
                draw.AddTriangleFilled(new Vector2(max.X, min.Y), max, new Vector2(min.X, max.Y), pane);

            if ((changed & face) != 0)
                DrawDashedRect(draw, min, max, focus, 2f, 2f);
            else if ((outlined & face) != 0)
                draw.AddRect(min, max, pane);
            else if (borders && !filled)
                draw.AddRect(min, max, outline);
        }
    }

    private static void SmallNetItem(
        float cell,
        float gap,
        VoxelFaces full,
        VoxelFaces half = VoxelFaces.None,
        VoxelFaces changed = VoxelFaces.None)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(SmallNetSize(cell, gap));
        DrawSmallNet(origin, cell, gap, full, half, changed: changed);
    }

    private static Vector2 SmallNetSize(float cell, float gap)
    {
        return new Vector2(Columns * cell + (Columns - 1) * gap, Rows * cell + (Rows - 1) * gap);
    }

    private static float SmallGap(float scale)
    {
        return MathF.Max(1f, MathF.Round(scale));
    }

    private static float CellSize()
    {
        return MathF.Round(1.6f * ImGui.GetFrameHeight());
    }

    private static float CellGap(float scale)
    {
        return MathF.Max(1f, MathF.Round(2f * scale));
    }

    private static Vector4 GetAxisColor(int slot)
    {
        return (slot / 2) switch
        {
            0 => ViewerTheme.AxisX,
            1 => ViewerTheme.AxisY,
            _ => ViewerTheme.AxisZ
        };
    }

    /// <summary>
    ///     Returns the frame height over its value at the default font, so pixel sizes follow the UI font size.
    /// </summary>
    private static float Scale()
    {
        return ImGui.GetFrameHeight() / 21f;
    }

    private static Vector4 ToVector(ColorRgba color)
    {
        return new Vector4(color.R, color.G, color.B, color.A);
    }

    private static (VoxelFaces Face, string Label, int Column, int Row)[] BuildNet()
    {
        var faces = VoxelFaceLabels.Faces;
        var net = new (VoxelFaces, string, int, int)[faces.Count];
        for (int slot = 0; slot < faces.Count; slot++)
        {
            var (face, label) = faces[slot];
            var (column, row) = face switch
            {
                VoxelFaces.NegX => (0, 1),
                VoxelFaces.PosX => (2, 1),
                VoxelFaces.NegY => (1, 2),
                VoxelFaces.PosY => (1, 0),
                VoxelFaces.NegZ => (3, 1),
                VoxelFaces.PosZ => (1, 1),
                _ => throw new InvalidOperationException($"No net cell for face {face}.")
            };

            net[slot] = (face, label, column, row);
        }

        return net;
    }

    private static int[] BuildReadingOrder()
    {
        return Enumerable.Range(0, Net.Count)
            .OrderBy(slot => Net[slot].Row)
            .ThenBy(slot => Net[slot].Column)
            .ToArray();
    }

    private enum CellLook
    {
        Open,
        Blocked,
        LeftAsIs,
        Cleared
    }
}
