using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const float ToolbarGroupSpacing = 12f;
    private const float BusyBarSpacing = 6f;

    /// <summary>
    ///     Space on each side of an icon in a square toolbar button. The 13 px icon cell plus this on both sides gives
    ///     an odd button size, so the icon lands on whole pixels.
    /// </summary>
    private const float ToolbarIconPadding = 5f;
    private readonly static Vector2 BusyBarSize = new(60f, 4f);

    private readonly static Vector2 ToolbarPadding = new(8f, 4f);

    /// <summary>
    ///     Draws the fixed toolbar under the main menu bar. Call it after the menu bar, because each side bar takes the
    ///     work area left by the ones before it.
    /// </summary>
    private void RenderToolbar()
    {
        var viewport = ImGui.GetMainViewport();
        float buttonSize = Icons.Advance + ToolbarIconPadding * 2f;
        var style = ImGui.GetStyle();
        float gap = style.ItemSpacing.X;
        float available = viewport.WorkSize.X - ToolbarPadding.X * 2f;
        string runText = $"{Icons.Play} {Locale.GetString("run")}";
        string pauseText = $"{Icons.Pause} {Locale.GetString("common-pause")}";
        string stepText = $"{Icons.StepForward} {Locale.GetString("step")}";
        float runWidth = Math.Max(ButtonWidth(runText), ButtonWidth(pauseText));
        float filesAndRunWidth = 3f * buttonSize + 3f * gap + ToolbarGroupSpacing + 1f + runWidth + ButtonWidth(stepText);
        string? nextStageText = _frame.HasProject ? Locale.GetString("toolbar-next-stage") : null;
        if (nextStageText != null)
            filesAndRunWidth += ToolbarGroupSpacing + ButtonWidth(nextStageText) + 1f + buttonSize;

        long tick = _frame.SolverPipeline is { IsInFlight: true } pipeline ? pipeline.Tick : _frame.TickCount;
        string tickText = _frame.HasProject ? tick.ToString(CultureInfo.InvariantCulture) : Locale.GetString("toolbar-no-value");
        string pausedStateText = GetToolbarPausedStateText();
        var readouts = MeasureToolbarReadouts(tickText, pausedStateText);
        float readoutWidth = ImGui.CalcTextSize(Locale.GetString("common-state-heading")).X +
                             ImGui.CalcTextSize(Locale.GetString("toolbar-tick")).X + readouts.Tick + readouts.Activity +
                             3f * gap + ToolbarGroupSpacing;
        string? unseenLabel = GetUnseenMessagesLabel(out bool unseenErrors);
        string? unseenText = unseenLabel == null ? null : $"{(unseenErrors ? Icons.CircleX : Icons.TriangleAlert)} {unseenLabel}";
        float rightWidth = 2f * buttonSize + gap + (unseenText == null ? 0f : ButtonWidth(unseenText) + gap);

        float toolsWidth = VoxelTools.All.Count * (buttonSize + gap) - gap;
        float fieldWidth = ImGui.CalcTextSize("000000.0").X + 2f * style.FramePadding.X;
        float optionsWidth = MeasureToolbarToolOptions(buttonSize, fieldWidth);
        float toolsAndOptionsWidth = toolsWidth + (optionsWidth > 0f ? gap + optionsWidth : 0f);
        float headWidth = filesAndRunWidth + ToolbarGroupSpacing + readoutWidth + ToolbarGroupSpacing + rightWidth;
        float toolsGroupWidth = ToolbarGroupSpacing + 1f + toolsAndOptionsWidth;
        bool separateReadouts = headWidth + readouts.MinState > available;
        bool separateRight = filesAndRunWidth + ToolbarGroupSpacing + rightWidth > available;
        bool separateTools = headWidth + readouts.MinState + toolsGroupWidth > available;
        bool separateOptions = separateTools && toolsAndOptionsWidth > available && optionsWidth > 0f;
        float stateSpace = available - (separateReadouts ? readoutWidth : headWidth);
        if (!separateTools)
            stateSpace -= toolsGroupWidth;

        float stateWidth = Math.Clamp(stateSpace, readouts.MinState, readouts.PreferredState);
        var readoutWidths = (stateWidth, readouts.Tick, readouts.Activity);
        int extraRows = (separateTools ? 1 : 0) + (separateReadouts ? 1 : 0) +
                        (separateOptions ? 1 : 0) + (separateRight ? 1 : 0);
        float height = buttonSize + ToolbarPadding.Y * 2f + extraRows * (buttonSize + style.ItemSpacing.Y);

        const ImGuiWindowFlags flags =
            ImGuiWindowFlags.NoScrollbar |
            ImGuiWindowFlags.NoScrollWithMouse |
            ImGuiWindowFlags.NoSavedSettings |
            ImGuiWindowFlags.NoCollapse;

        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, ToolbarPadding);
        bool open;
        unsafe
        {
            open = DockBuilderNative.BeginViewportSideBar(
                "###workspace-toolbar",
                viewport.NativePtr,
                ImGuiDir.Up,
                height,
                flags);
        }

        ImGui.PopStyleVar();

        if (open)
        {
            bool inspecting = IsInspecting;
            RenderToolbarFileActions(buttonSize);
            ToolbarSeparator(buttonSize);
            RenderToolbarRunControls(buttonSize, runText, pauseText, stepText, runWidth);

            if (nextStageText != null)
            {
                ImGui.SameLine(0f, ToolbarGroupSpacing);
                RenderToolbarStageControls(buttonSize, nextStageText);
            }

            if (!separateReadouts)
            {
                ImGui.SameLine(0f, ToolbarGroupSpacing);
                RenderToolbarReadouts(buttonSize, inspecting, tickText, pausedStateText, readoutWidths);
            }

            if (separateTools)
            {
                RenderToolbarRightGroup(buttonSize, rightWidth, unseenText, unseenErrors, separateRight);
                if (separateReadouts)
                {
                    ImGui.Dummy(new Vector2(0f, buttonSize));
                    ImGui.SameLine(0f, 0f);
                    RenderToolbarReadouts(buttonSize, inspecting, tickText, pausedStateText, readoutWidths);
                }
            }
            else
            {
                ToolbarSeparator(buttonSize);
            }

            RenderToolbarTools(buttonSize, fieldWidth, separateOptions);
            if (!separateTools)
                RenderToolbarRightGroup(buttonSize, rightWidth, unseenText, unseenErrors, false);
        }

        ImGui.End();
    }

    private void RenderToolbarFileActions(float buttonSize)
    {
        if (ToolbarIconButton(Icons.FilePlus, "toolbar-new", Locale.GetString("common-new-simulation"), buttonSize))
            RequestCreateProject();

        ImGui.SameLine();
        if (ToolbarIconButton(Icons.FolderOpen, "toolbar-open", Locale.GetString("open-replay"), buttonSize))
            RequestOpenReplay();

        ImGui.SameLine();
        ImGui.BeginDisabled(!_frame.HasProject || IsTimelineNavigationBlocked);
        if (ToolbarIconButton(Icons.Save, "toolbar-save", Locale.GetString("save-replay"), buttonSize))
            RequestSaveReplay();

        ImGui.EndDisabled();
    }

    private void RenderToolbarTools(float buttonSize, float fieldWidth, bool separateOptions)
    {
        bool hasSimulation = _simulation != null;
        bool editingBlocked = IsEditingBlocked;
        for (int index = 0; index < VoxelTools.All.Count; index++)
        {
            if (index > 0)
                ImGui.SameLine();

            var tool = VoxelTools.All[index];
            ImGui.BeginDisabled(!VoxelTools.IsEnabled(tool.Tool, hasSimulation, editingBlocked));
            ToolbarToolButton(tool.Icon, tool.LabelKey, tool.Tool, buttonSize);
            ImGui.EndDisabled();
        }

        ImGui.BeginDisabled(!VoxelTools.IsEnabled(_voxelEditTool, hasSimulation, editingBlocked));
        RenderToolbarToolOptions(buttonSize, fieldWidth, separateOptions);
        ImGui.EndDisabled();
    }

    private void RenderToolbarRunControls(float buttonSize, string runText, string pauseText, string stepText, float runWidth)
    {
        var state = _frame.RunState;
        bool advancing = state == WorkbenchRunState.Busy && _frame.BusyLabel == WorkbenchHost.AdvanceJobLabel;
        bool paused = state == WorkbenchRunState.Paused;
        bool canRun = paused ? CanStartPlayback : state == WorkbenchRunState.Running || advancing;
        ImGui.BeginDisabled(_simulation == null || !canRun);
        if (ImGui.Button($"{(paused ? runText : pauseText)}##toolbar-run", new Vector2(runWidth, buttonSize)))
        {
            if (paused)
                RunHost();
            else
                PauseHost();
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(!paused || IsInspecting || IsTimelineNavigationBlocked);
        if (ImGui.Button($"{stepText}##toolbar-step", new Vector2(0f, buttonSize)))
        {
            _host.Step(
                1,
                result =>
                {
                    if (result.Succeeded)
                        _document.SteppedToTick = result.Value;
                });

            RequestNextFrame();
        }

        ImGui.EndDisabled();
        ImGui.EndDisabled();
    }

    private (float MinState, float PreferredState, float Tick, float Activity) MeasureToolbarReadouts(
        string tickText, string pausedStateText)
    {
        float stateWidth = Math.Max(
            ImGui.CalcTextSize(Locale.GetString("common-inspecting-history")).X,
            Math.Max(ImGui.CalcTextSize(Locale.GetString("paused")).X, ImGui.CalcTextSize(Locale.GetString("running")).X));

        float jobWidth = HostJobLabels.LocaleKeys.Max(key => ImGui.CalcTextSize(Locale.GetString(key)).X);
        float preferredStateWidth = Math.Max(
            ImGui.CalcTextSize(pausedStateText).X, Math.Max(stateWidth, jobWidth + BusyBarSpacing + BusyBarSize.X));
        float minStateWidth = Math.Max(stateWidth, jobWidth);
        if (IsBusy && _frame.BusyProgress != null)
        {
            float activeJobWidth = ImGui.CalcTextSize(Locale.GetString(HostJobLabels.GetLocaleKey(_frame.BusyLabel))).X;
            minStateWidth = Math.Max(minStateWidth, activeJobWidth + BusyBarSpacing + BusyBarSize.X);
        }

        var style = ImGui.GetStyle();
        float tickWidth = Math.Max(ImGui.CalcTextSize("000000").X, ImGui.CalcTextSize(tickText).X);

        float factorWidth = ImGui.CalcTextSize("000.00x").X;
        if (_frame.RealtimeFactor >= 1000d)
            factorWidth = ImGui.CalcTextSize(FormatRealtimeFactor(_frame.RealtimeFactor, out _) + "x").X;

        float speedWidth = ImGui.CalcTextSize(Locale.GetString("toolbar-realtime")).X + style.ItemSpacing.X +
                           factorWidth + style.ItemInnerSpacing.X + ImGui.CalcTextSize(Icons.TriangleAlert).X;
        return (minStateWidth, preferredStateWidth, tickWidth, Math.Max(speedWidth, PipelineTrackWidth));
    }

    private void RenderToolbarReadouts(
        float buttonSize, bool inspecting, string tickText, string pausedStateText,
        (float State, float Tick, float Activity) widths)
    {
        string noValue = Locale.GetString("toolbar-no-value");
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("common-state-heading"));
        ImGui.SameLine();
        float stateX = ImGui.GetCursorPosX();
        if (!_frame.HasProject)
            ImGuiExtensions.TextDisabledUnformatted(noValue);
        else if (IsBusy)
            RenderToolbarBusyState();
        else if (inspecting)
            ImGui.TextUnformatted(Locale.GetString("common-inspecting-history"));
        else if (IsPaused)
        {
            string visible = ImGuiExtensions.Ellipsize(pausedStateText, widths.State);
            ImGui.TextUnformatted(visible);
            if (visible != pausedStateText)
                ImGuiExtensions.ItemTooltip(pausedStateText);
        }
        else
            ImGuiExtensions.TextColoredUnformatted(ViewerTheme.Running, Locale.GetString("running"));

        ImGui.SameLine(stateX + widths.State + ToolbarGroupSpacing);
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("toolbar-tick"));
        ImGui.SameLine();
        float tickX = ImGui.GetCursorPosX();
        if (_frame.HasProject)
            ImGui.TextUnformatted(tickText);
        else
            ImGuiExtensions.TextDisabledUnformatted(tickText);

        if (IsPipelineInFlight)
            ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-tick-in-flight", ("tick", _frame.TickCount)));

        ImGui.SameLine(tickX + widths.Tick + ImGui.GetStyle().ItemSpacing.X);

        // Speed and stage progress share a slot so the tools stay in place when the simulation pauses.
        float activityX = ImGui.GetCursorPosX();
        if (_frame.RunState == WorkbenchRunState.Running)
        {
            RenderToolbarRealtimeFactor(noValue);
            ImGui.SameLine(activityX + widths.Activity);
            ImGui.Dummy(Vector2.Zero);
        }
        else if (_frame.HasProject && _frame.RunState == WorkbenchRunState.Paused && !inspecting)
        {
            RenderToolbarPipelineTrack(buttonSize, widths.Activity);
        }
        else
        {
            ImGui.Dummy(new Vector2(widths.Activity, 0f));
        }
    }

    /// <summary>
    ///     Draws the measured simulated seconds per wall-clock second. The host needs about half a second to measure
    ///     it after Run, so the value starts empty.
    /// </summary>
    private void RenderToolbarRealtimeFactor(string noValue)
    {
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("toolbar-realtime"));
        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-realtime-tooltip"));
        ImGui.SameLine();
        double factor = _frame.RealtimeFactor;
        if (factor > 0d)
        {
            ImGui.TextUnformatted(FormatRealtimeFactor(factor, out bool slow) + "x");
            ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-realtime-tooltip"));
            if (slow)
            {
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGuiExtensions.TextColoredUnformatted(ViewerTheme.Caution, Icons.TriangleAlert);
            }
        }
        else
        {
            ImGuiExtensions.TextDisabledUnformatted(noValue);
            ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-realtime-tooltip"));
        }
    }

    /// <summary>
    ///     Formats a realtime factor to two decimals.
    /// </summary>
    /// <param name="factor">The simulated seconds per wall-clock second.</param>
    /// <param name="slow">
    ///     Whether the printed value is below 1. A factor such as 0.999 prints as "1.00" and does not count as slow.
    /// </param>
    private static string FormatRealtimeFactor(double factor, out bool slow)
    {
        string text = factor.ToString("0.00", CultureInfo.InvariantCulture);
        slow = double.Parse(text, CultureInfo.InvariantCulture) < 1d;
        return text;
    }

    /// <summary>
    ///     Draws the busy job's label and, when the job reports progress, a recessed bar filled to that fraction.
    /// </summary>
    private void RenderToolbarBusyState()
    {
        ImGui.TextUnformatted(Locale.GetString(HostJobLabels.GetLocaleKey(_frame.BusyLabel)));
        if (_frame.BusyProgress is not { } progress)
            return;

        ImGui.SameLine(0f, BusyBarSpacing);
        float lineHeight = ImGui.GetTextLineHeight();
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(BusyBarSize.X, lineHeight));

        var min = new Vector2(origin.X, MathF.Floor(origin.Y + (lineHeight - BusyBarSize.Y) * 0.5f));
        var max = min + BusyBarSize;
        float fill = Math.Clamp((float)progress, 0f, 1f);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, max, ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface));
        if (fill > 0f)
        {
            draw.AddRectFilled(
                min,
                new Vector2(MathF.Round(min.X + BusyBarSize.X * fill), max.Y),
                ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText));
        }

        draw.AddRect(min, max, ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));
    }

    private void RenderToolbarRightGroup(float buttonSize, float width, string? unseenText, bool unseenErrors, bool separate)
    {
        if (!separate)
            ImGui.SameLine(0f, ToolbarGroupSpacing);

        float cursorX = ImGui.GetCursorPosX();
        ImGui.SetCursorPosX(cursorX + MathF.Max(0f, ImGui.GetContentRegionAvail().X - width));

        if (unseenText != null)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, unseenErrors ? ViewerTheme.Error : ViewerTheme.Caution);
            bool clicked = ImGui.Button($"{unseenText}##toolbar-unseen-messages", new Vector2(0f, buttonSize));
            ImGui.PopStyleColor();
            ImGuiExtensions.ItemTooltip(Locale.GetString("open-messages-logs"));
            if (clicked)
                ShowMessagesPanel();

            ImGui.SameLine();
        }

        if (ToolbarIconButton(
                Icons.Terminal,
                "toolbar-messages",
                Locale.GetString("toolbar-messages-tooltip"),
                buttonSize,
                _messagesPanelVisible))
        {
            if (_messagesPanelVisible)
                _showMessagesPanel = false;
            else
                ShowMessagesPanel();
        }

        ImGui.SameLine();
        if (ToolbarIconButton(
                Icons.LayoutDashboard,
                "toolbar-reset-layout",
                Locale.GetString("layout-reset-menu"),
                buttonSize))
        {
            RequestLayoutReset();
        }
    }

    private float MeasureToolbarToolOptions(float buttonSize, float fieldWidth)
    {
        var style = ImGui.GetStyle();
        float gap = style.ItemSpacing.X;
        float innerGap = style.ItemInnerSpacing.X;
        return _voxelEditTool switch
        {
            VoxelEditTool.PaintClassification => ImGui.CalcTextSize(Locale.GetString("toolbar-room-id-label")).X +
                innerGap + fieldWidth + (_voxelClassificationDraft <= 0 ? innerGap + ImGui.CalcTextSize(FormatRoomId(_voxelClassificationDraft)).X : 0f) +
                gap + buttonSize + innerGap + ImGui.CalcTextSize(Locale.GetString("push-gas-out")).X,
            VoxelEditTool.PaintGas => (Gases.Count == 0 ? ImGui.CalcTextSize(Locale.GetString("no-gas-registered")).X : fieldWidth * 1.6f) +
                2f * (fieldWidth + gap + innerGap) + ImGui.CalcTextSize("molK").X,
            VoxelEditTool.PaintFaces => VoxelFacePicker.GetSwatchWidth() + gap +
                ImGui.CalcTextSize(VoxelFacePicker.FormatSummary(_voxelBlockedFacesDraft, _blockedFacesEditMode)).X,
            VoxelEditTool.PaintPermeability => 3.2f * fieldWidth + gap,
            VoxelEditTool.Ignite => 2f * fieldWidth + gap + 2f * innerGap + ImGui.CalcTextSize("Km³").X +
                ImGuiExtensions.QuestionTooltipWidth(),
            _ => 0f
        };
    }

    /// <summary>
    ///     Draws the fields of the active voxel tool after the tool buttons. Paint room has the classification and
    ///     "Push gas out". Paint gas has the gas, the quantity, and the temperature. Paint faces has the face picker
    ///     swatch, which edits the mode and the faces. Paint permeability has the value. Ignite has the temperature and the volume. Each field shows its
    ///     unit after it and its full name in a tooltip.
    /// </summary>
    /// <remarks>
    ///     The fields get the buttons' height, so the row keeps one baseline. The Selected voxels section in
    ///     Properties applies the same values.
    /// </remarks>
    private void RenderToolbarToolOptions(float buttonSize, float fieldWidth, bool separate)
    {
        if (_voxelEditTool is VoxelEditTool.Select or VoxelEditTool.EraseGas)
            return;

        var style = ImGui.GetStyle();
        if (!separate)
            ImGui.SameLine();
        ImGui.PushStyleVar(
            ImGuiStyleVar.FramePadding,
            new Vector2(style.FramePadding.X, (buttonSize - ImGui.GetFontSize()) * 0.5f));

        bool changed = false;
        switch (_voxelEditTool)
        {
            case VoxelEditTool.PaintClassification:
                ImGui.TextUnformatted(Locale.GetString("toolbar-room-id-label"));
                ImGui.SameLine(0f, style.ItemInnerSpacing.X);
                ImGui.SetNextItemWidth(fieldWidth);
                changed |= ImGui.InputInt("##voxel-edit-classification", ref _voxelClassificationDraft, 0, 0);
                ImGuiExtensions.ItemTooltip(
                    $"{Locale.GetString("classification-label")}\n{Locale.GetString("common-classification-values-description")}");

                // Positive values are room IDs and read as typed. The special values get their name.
                if (_voxelClassificationDraft <= 0)
                {
                    ImGui.SameLine(0f, style.ItemInnerSpacing.X);
                    ImGuiExtensions.TextDisabledUnformatted(FormatRoomId(_voxelClassificationDraft));
                }

                ImGui.SameLine();
                changed |= DrawPushGasOutCheckbox("toolbar");
                break;
            case VoxelEditTool.PaintGas:
                changed |= RenderToolbarGasCombo(fieldWidth * 1.6f);
                ImGui.SameLine();
                changed |= ToolbarFloatField("##voxel-edit-moles", ref _injectionMoles, "mol", "amount-mol-label", fieldWidth);
                ImGui.SameLine();
                changed |= ToolbarFloatField(
                    "##voxel-edit-temperature",
                    ref _injectionTemperature,
                    "K",
                    "temperature-k-label",
                    fieldWidth);

                break;
            case VoxelEditTool.PaintFaces:
                changed |= VoxelFacePicker.DrawSwatch(
                    "toolbar-faces",
                    ref _voxelBlockedFacesDraft,
                    ref _blockedFacesEditMode,
                    _selectedFaceSummarySource ??= GetSelectedFaceSummary);

                break;
            case VoxelEditTool.PaintPermeability:
                changed |= DrawPermeabilityDraft("toolbar-permeability", ref _voxelPermeabilityDraft, fieldWidth * 1.6f);
                break;
            case VoxelEditTool.Ignite:
                ToolbarFloatField("##ignite-temperature", ref _ignitionTemperature, "K", "temperature-k-label", fieldWidth);
                ImGui.SameLine();
                ToolbarFloatField("##ignite-volume", ref _ignitionVolume, "m³", "ignition-volume", fieldWidth, "%g");
                ImGui.PopStyleVar();
                ImGuiExtensions.QuestionTooltip(Locale.GetString("ignition-source-tooltip"));
                return;
        }

        ImGui.PopStyleVar();
        if (changed)
            _document.VoxelFeedback = null;
    }

    private bool RenderToolbarGasCombo(float width)
    {
        if (Gases.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("no-gas-registered"));
            return false;
        }

        bool changed = false;
        _injectionGasId = Math.Clamp(_injectionGasId, 0, Gases.Count - 1);
        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo("##voxel-edit-gas", FormatGas(_injectionGasId)))
        {
            for (int gasId = 0; gasId < Gases.Count; gasId++)
            {
                bool selected = gasId == _injectionGasId;
                if (ImGui.Selectable(FormatGas(gasId), selected))
                {
                    _injectionGasId = gasId;
                    changed = true;
                }

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGuiExtensions.ItemTooltip(Locale.GetString("common-gas"));
        return changed;
    }

    /// <summary>
    ///     Draws a compact number field with its unit after it.
    /// </summary>
    /// <param name="id">The field ID, starting with <c>##</c>.</param>
    /// <param name="value">The value to edit.</param>
    /// <param name="unit">The unit text drawn after the field.</param>
    /// <param name="nameKey">Locale key of the field's full name, shown as its tooltip.</param>
    /// <param name="width">The field width.</param>
    /// <param name="format">The ImGui number format.</param>
    /// <returns><see langword="true" /> when the value changed.</returns>
    private static bool ToolbarFloatField(
        string id,
        ref float value,
        string unit,
        string nameKey,
        float width,
        string format = "%.1f")
    {
        ImGui.SetNextItemWidth(width);
        bool changed = ImGui.InputFloat(id, ref value, 0f, 0f, format);
        ImGuiExtensions.ItemTooltip(Locale.GetString(nameKey));
        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
        ImGuiExtensions.TextDisabledUnformatted(unit);
        return changed;
    }

    private void ToolbarToolButton(string icon, string labelKey, VoxelEditTool tool, float buttonSize)
    {
        if (ToolbarIconButton(icon, $"toolbar-{labelKey}", Locale.GetString(labelKey), buttonSize, _voxelEditTool == tool))
            _voxelEditTool = tool;
    }

    /// <summary>
    ///     Draws a square icon-only button with a tooltip, which also shows while it is disabled.
    /// </summary>
    /// <param name="icon">The glyph from <see cref="Icons" />.</param>
    /// <param name="id">The button ID, unique within the toolbar.</param>
    /// <param name="tooltip">The localized action name.</param>
    /// <param name="size">The side length of the square button.</param>
    /// <param name="pressed">Draws the button in its pressed colour, for a mode or panel that is on.</param>
    private bool ToolbarIconButton(string icon, string id, string tooltip, float size, bool pressed = false)
    {
        if (pressed)
        {
            var active = ImGui.GetStyle().Colors[(int)ImGuiCol.ButtonActive];
            ImGui.PushStyleColor(ImGuiCol.Button, active);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, active);
        }

        // ImGui does not centre a label that is wider than the button minus its frame padding. The padding is set so
        // the icon cell fills that space exactly.
        float padding = (size - Icons.Advance) * 0.5f;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(padding, padding));
        bool clicked = ImGui.Button($"{icon}##{id}", new Vector2(size, size));
        ImGui.PopStyleVar();

        if (pressed)
            ImGui.PopStyleColor(2);

        ImGuiExtensions.ItemTooltip(tooltip);
        return clicked;
    }

    /// <summary>
    ///     Draws a vertical rule between toolbar groups on the current line.
    /// </summary>
    private static void ToolbarSeparator(float height)
    {
        float halfGap = ToolbarGroupSpacing * 0.5f;
        ImGui.SameLine(0f, halfGap);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(1f, height));
        ImGui.GetWindowDrawList().AddRectFilled(
            origin,
            origin + new Vector2(1f, height),
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));

        ImGui.SameLine(0f, halfGap);
    }
}
