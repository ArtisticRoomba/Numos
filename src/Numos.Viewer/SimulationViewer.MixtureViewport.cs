using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private bool _showMixtureViewport = true;
    private bool _focusMixtureViewport;
    private bool _mixtureViewportVisible;

    private void OpenMixtureViewport(bool detailed)
    {
        _document.MixtureView.Detailed = detailed;
        _showMixtureViewport = true;
        _focusMixtureViewport = true;
        RequestNextFrame();
    }

    private void DrawMixtureViewProperties()
    {
        if (ImGui.Button(Locale.GetString("mixture-show-chunks")))
            OpenMixtureViewport(false);

        ImGui.BeginDisabled(IsEditingBlocked);
        if (ImGui.Button(Locale.GetString("tree-menu-add-mixture")))
            FocusPropertiesForm(TreeNodeId.Mixtures, PropertiesForm.NewMixture);
        ImGui.EndDisabled();
    }

    private void RenderMixtureViewport()
    {
        _mixtureViewportVisible = false;
        if (!_showMixtureViewport || !_frame.HasProject)
            return;

        DockNextWindowInCentralNode();
        if (_focusMixtureViewport)
        {
            ImGui.SetNextWindowFocus();
            _focusMixtureViewport = false;
        }

        var pane = WorkspacePanels.Mixtures;
        using var window = ImGuiExtensions.BeginWindow(
            pane.WindowName(Locale.GetString(pane.TitleKey)),
            ref _showMixtureViewport,
            new Vector2(320, 40),
            new Vector2(820, 560),
            ImGuiWindowFlags.NoFocusOnAppearing);
        if (!window.IsVisible)
            return;

        _mixtureViewportVisible = true;
        var view = _document.MixtureView;
        var mixtures = _frame.Mixtures;
        var selected = _document.Selection.Node?.Mixture;
        int index = view.Sync(mixtures, selected, _frame.MixturePageSize, _frame.MixturePageCount);
        bool missing = _document.Selection.IsMissing && _document.Selection.Current?.Kind == TreeNodeKind.Mixture;
        DrawMixtureFieldPicker();
        if (ImGui.GetContentRegionAvail().X >= 465f)
            ImGui.SameLine();

        DrawMixtureChooser(index);
        ImGui.Separator();
        if (missing)
            ImGuiExtensions.ReadOnlyNotice(Locale.GetString("mixture-unavailable"));

        if (mixtures.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("mixtures-none"));
            ImGui.BeginDisabled(IsEditingBlocked);
            if (ImGui.Button(Locale.GetString("tree-menu-add-mixture")))
                FocusPropertiesForm(TreeNodeId.Mixtures, PropertiesForm.NewMixture);

            ImGui.EndDisabled();
            if (_frame.MixturePageCount == 0)
                return;
        }

        bool detailed = view.Detailed && index >= 0;
        float width = Math.Max(1f, ImGui.GetContentRegionAvail().X);
        float gap = ImGui.GetStyle().ItemSpacing.X;
        float height = Math.Max(320f, ImGui.GetContentRegionAvail().Y);
        bool rail = !detailed && width >= 750f && _frame.MixturePageCount > 1;
        if (rail)
        {
            DrawMixturePageRail(height);
            ImGui.SameLine();
            width = ImGui.GetContentRegionAvail().X;
        }

        bool beside = width >= 465f;
        float detailsWidth = beside ? Math.Clamp(width * 0.48f, 264f + ImGui.GetStyle().ScrollbarSize, 380f) : width;
        float mapWidth = beside ? width - detailsWidth - gap : width;
        var current = index >= 0 ? mixtures[index] : null;
        ImGui.BeginGroup();
        if (detailed)
            DrawSingleMixture(current!, mapWidth, height);
        else
            DrawMixturePage(mapWidth, height, current, rail);

        ImGui.EndGroup();
        if (beside)
            ImGui.SameLine();

        float detailsHeight = beside ? height : Math.Max(280f, ImGui.GetContentRegionAvail().Y);
        if (ImGui.BeginChild("mixture-details", new Vector2(detailsWidth, detailsHeight), ImGuiChildFlags.Borders))
        {
            if (current != null)
                DrawMixtureDetails(current);
            else if (!missing)
                ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("mixture-no-selection"));
        }
        ImGui.EndChild();
    }

    private void DrawMixtureChooser(int index)
    {
        var mixtures = _frame.Mixtures;
        bool selected = index >= 0;
        ImGui.BeginDisabled(mixtures.Count == 0);
        ImGui.SetNextItemWidth(Math.Min(116f, Math.Max(90f, ImGui.GetContentRegionAvail().X - 68f)));
        if (ImGui.BeginCombo("##mixture-pick", selected ? FormatMixtureName(mixtures[index].Id) : Locale.GetString("tree-kind-mixture")))
        {
            for (int i = 0; i < mixtures.Count; i++)
            {
                var id = mixtures[i].Id;
                if (ImGui.Selectable(FormatMixtureName(id), i == index))
                    SelectTreeNode(TreeNodeId.ForMixture(id));

                if (i == index)
                    ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }

        ImGui.SameLine();
        if (ImGui.ArrowButton("##previous-mixture", ImGuiDir.Left) && mixtures.Count > 0)
            SelectTreeNode(TreeNodeId.ForMixture(mixtures[index <= 0 ? mixtures.Count - 1 : index - 1].Id));
        ImGuiExtensions.ItemTooltip(Locale.GetString("mixture-previous"));

        ImGui.SameLine();
        if (ImGui.ArrowButton("##next-mixture", ImGuiDir.Right) && mixtures.Count > 0)
            SelectTreeNode(TreeNodeId.ForMixture(mixtures[(index + 1) % mixtures.Count].Id));
        ImGuiExtensions.ItemTooltip(Locale.GetString("mixture-next"));
        ImGui.EndDisabled();

        var view = _document.MixtureView;
        string action = Locale.GetString(view.Detailed && selected ? "mixture-show-in-chunk" : "mixture-inspect");
        if (ImGui.GetItemRectMax().X + ImGui.CalcTextSize(action).X + 24f <
            ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X)
            ImGui.SameLine();

        ImGui.BeginDisabled(!selected);
        if (ImGui.Button(action))
            view.Detailed = !view.Detailed;
        ImGui.EndDisabled();
    }

    private void SelectMixturePage(int page)
    {
        var view = _document.MixtureView;
        view.Page = page;
        var mixtures = _frame.Mixtures;
        int first = MixtureViewportState.LowerBound(mixtures, page * _frame.MixturePageSize);
        bool occupied = first < mixtures.Count && mixtures[first].Id.Slot / _frame.MixturePageSize == page;
        SelectTreeNode(occupied ? TreeNodeId.ForMixture(mixtures[first].Id) : TreeNodeId.Mixtures);
    }

    private string MixturePageCounts(int page)
    {
        int size = _frame.MixturePageSize;
        int first = MixtureViewportState.LowerBound(_frame.Mixtures, page * size);
        int count = MixtureViewportState.LowerBound(_frame.Mixtures, (page + 1) * size) - first;
        return Locale.GetString("mixture-counts", ("live", count), ("free", size - count));
    }

    private void DrawMixturePageRail(float height)
    {
        if (ImGui.BeginChild("mixture-chunks", new Vector2(174f, height), ImGuiChildFlags.Borders))
        {
            ImGui.TextUnformatted(Locale.GetString("mixture-chunks"));
            float row = 72f + 2 * ImGui.GetTextLineHeightWithSpacing();
            for (int page = 0; page < _frame.MixturePageCount; page++)
            {
                ImGui.PushID(page);
                var pos = ImGui.GetCursorScreenPos();
                bool selected = page == _document.MixtureView.Page;
                if (ImGui.Selectable("##chunk", selected, ImGuiSelectableFlags.None, new Vector2(0, row)))
                    SelectMixturePage(page);

                if (ImGui.IsItemVisible())
                {
                    var draw = ImGui.GetWindowDrawList();
                    uint text = ImGui.GetColorU32(ImGuiCol.Text);
                    draw.AddText(pos, text, Locale.GetString("mixture-chunk", ("page", page)));
                    DrawMixtureGrid(pos + new Vector2(4f, ImGui.GetTextLineHeightWithSpacing()), 64f, page, null, true);
                    draw.AddText(pos + new Vector2(0f, row - ImGui.GetTextLineHeightWithSpacing()), text, MixturePageCounts(page));
                }
                ImGui.PopID();
            }
        }
        ImGui.EndChild();
    }

    private void DrawMixturePage(float width, float height, WorkbenchMixtureFrame? current, bool rail)
    {
        int page = _document.MixtureView.Page;
        string title = Locale.GetString("mixture-chunk", ("page", page));
        if (!rail && _frame.MixturePageCount > 1)
        {
            ImGui.SetNextItemWidth(Math.Min(width, 138f));
            if (ImGui.BeginCombo("##chunk", title))
            {
                for (int i = 0; i < _frame.MixturePageCount; i++)
                {
                    if (ImGui.Selectable(Locale.GetString("mixture-chunk", ("page", i)), page == i))
                        SelectMixturePage(i);
                    if (page == i)
                        ImGui.SetItemDefaultFocus();
                }
                ImGui.EndCombo();
            }
        }
        else
            ImGui.TextUnformatted(title);

        string count = MixturePageCounts(page);
        if (ImGui.GetItemRectSize().X + ImGui.CalcTextSize(count).X + 12f < width)
            ImGui.SameLine();

        TextMuted(count);
        float side = MathF.Floor(Math.Min(width, height - 72f));
        var pos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##slots", new Vector2(side));
        DrawMixtureGrid(pos, side, page, current, false);
    }

    private void DrawMixtureGrid(Vector2 pos, float side, int page, WorkbenchMixtureFrame? current, bool thumbnail)
    {
        int size = _frame.MixturePageSize;
        int columns = (int)Math.Ceiling(Math.Sqrt(size));
        float pitch = side / columns;
        var draw = ImGui.GetWindowDrawList();
        var delta = ImGui.GetMousePos() - pos;
        int hovered = !thumbnail && ImGui.IsItemHovered()
            ? MixtureViewportState.HitCell(delta.X, delta.Y, pitch, columns, size)
            : -1;
        int start = page * size;
        var mixtures = _frame.Mixtures;
        int index = MixtureViewportState.LowerBound(mixtures, start);
        uint free = ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface);
        uint outline = ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine);
        for (int cell = 0; cell < size; cell++)
        {
            int slot = start + cell;
            var mixture = index < mixtures.Count && mixtures[index].Id.Slot == slot ? mixtures[index++] : null;
            var min = pos + new Vector2(cell % columns, cell / columns) * pitch;
            var max = min + new Vector2(Math.Max(1f, pitch - (pitch >= 16 ? 2f : 1f)));
            draw.AddRectFilled(min, max, mixture == null ? free : MixtureCellColor(mixture));
            if (thumbnail)
                continue;

            if (mixture == null)
                draw.AddRect(min, max, outline);
            else if (mixture.TotalMoles == 0f)
                draw.AddCircle((min + max) / 2f, pitch * 0.25f, ImGui.GetColorU32(ImGuiCol.Text));

            if (mixture != null && current?.Id == mixture.Id)
            {
                draw.AddRect(min, max, ImGui.GetColorU32(ImGuiCol.Text), 0f, ImDrawFlags.None, 2f);
                draw.AddRect(min + new Vector2(2f), max - new Vector2(2f), ImGui.GetColorU32(ImGuiCol.WindowBg));
            }

            if (hovered != cell)
                continue;

            draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(ViewerTheme.Focus));
            if (mixture == null)
            {
                if (ImGui.BeginTooltip())
                {
                    ImGui.TextUnformatted(Locale.GetString("mixture-free-slot"));
                    ImGui.EndTooltip();
                }
                continue;
            }

            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                SelectTreeNode(TreeNodeId.ForMixture(mixture.Id));
                if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                    _document.MixtureView.Detailed = true;
            }

            if (!ImGui.IsMouseDown(ImGuiMouseButton.Left))
            {
                ImGui.SetNextWindowSize(new Vector2(310f, 0f));
                if (ImGui.BeginTooltip())
                {
                    DrawMixtureDetails(mixture, preview: true);
                    ImGui.EndTooltip();
                }
            }
        }
    }

    private void DrawSingleMixture(WorkbenchMixtureFrame mixture, float width, float height)
    {
        float side = MathF.Floor(Math.Min(width, height - 28f));
        var min = ImGui.GetCursorScreenPos();
        var max = min + new Vector2(side);
        ImGui.Dummy(new Vector2(side));
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, MixtureCellColor(mixture));
        draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(ViewerTheme.Focus), 0f, ImDrawFlags.None, 2f);
        string label = MixtureFieldLabel();
        string value = MixtureFieldValue(mixture);
        float textWidth = Math.Max(ImGui.CalcTextSize(label).X, ImGui.CalcTextSize(value).X);
        float line = ImGui.GetTextLineHeightWithSpacing();
        var inset = new Vector2(Math.Min(width, textWidth + 16f), 2 * line + 10f) / 2;
        var center = (min + max) / 2f;
        draw.PushClipRect(min, max, true);
        draw.AddRectFilled(center - inset, center + inset, ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface));
        draw.AddText(center - inset + new Vector2(8f, 5f), ImGui.GetColorU32(ImGuiCol.TextDisabled), label);
        draw.AddText(center - inset + new Vector2(8f, 5f + line), ImGui.GetColorU32(ImGuiCol.Text), value);
        draw.PopClipRect();
        if (textWidth + 16f > side)
            ImGuiExtensions.ItemTooltip(value);
    }
}
