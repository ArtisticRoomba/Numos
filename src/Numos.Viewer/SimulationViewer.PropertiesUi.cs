using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    /// <summary>
    ///     How long the viewer keeps drawing after the simulations of a paused world change under the World overview.
    ///     The host waits 0.5 s between two gas sums, and this is longer, so the next sum gets to the screen.
    /// </summary>
    private readonly static TimeSpan GasTotalRefreshDuration = TimeSpan.FromSeconds(0.75);

    private readonly GasTotalBaselines _gasTotalBaselines = new();
    private readonly List<WorldSimulationRow> _worldSimulationRows = [];
    private bool _showPropertiesPanel = true;
    private TreeNodeId? _propertiesNode;

    /// <summary>
    ///     The simulation list of the frame that <see cref="DrawWorldSimulationsSection" /> last drew. The host keeps
    ///     the same list instance while no simulation changes.
    /// </summary>
    private IReadOnlyList<WorkbenchSimulationFrame>? _worldOverviewSimulations;

    /// <summary>
    ///     Draws the Properties pane for the selected tree node: a header, the inspection notice, then one section per
    ///     node kind.
    /// </summary>
    /// <remarks>
    ///     A section either calls the method that already edits that object or shows a read-only summary. Each
    ///     section runs under the node's key as an ID scope, so two sections never share widget IDs.
    /// </remarks>
    private void RenderPropertiesPanel()
    {
        if (!_showPropertiesPanel)
            return;

        // A context menu item such as "Add Chunk..." brings Properties to the front of its dock tabs.
        if (_document.FocusForm != PropertiesForm.None)
            ImGui.SetNextWindowFocus();

        using var window = BeginPane(
            WorkspacePanels.Properties,
            ref _showPropertiesPanel,
            new Vector2(10, 450),
            new Vector2(300, 440));

        if (!window.IsVisible || DrawPanePlaceholder())
            return;

        var selection = _document.Selection;
        if (_propertiesNode != selection.Current)
        {
            _propertiesNode = selection.Current;
            if (_document.FocusForm == PropertiesForm.None)
                ImGui.SetScrollY(0f);
        }

        if (selection.Current is not { } id)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("properties-none-selected"));
            _document.FocusForm = PropertiesForm.None;
            return;
        }

        bool present = _document.Tree.TryGetNode(id, out var node);
        DrawPropertiesHeader(id, present ? node : selection.Node);
        bool inspecting = DrawInspectionNotice();
        if (!present)
        {
            // A node that a command just created is missing for a frame or two. Only an inspected tick explains why.
            if (IsInspecting)
            {
                ImGuiExtensions.TextWrappedUnformatted(
                    Locale.GetString(
                        "properties-missing-at-tick",
                        ("tick", _frame.Timeline?.Position.Tick ?? (ulong)_frame.TickCount)));
            }

            _document.FocusForm = PropertiesForm.None;
            return;
        }

        var focus = _document.FocusForm;
        _document.FocusForm = PropertiesForm.None;
        ImGui.PushID(id.Key);
        DrawNodeProperties(node, inspecting, focus);
        ImGui.PopID();
    }

    private void DrawPropertiesHeader(TreeNodeId id, TreeNode? node)
    {
        var info = TreeNodeKinds.Info[id.Kind];
        string kind = Locale.GetString(info.LabelKey);
        if (node?.ReactionId is { } reactionId)
        {
            ImGui.TextUnformatted($"{info.Icon} {kind} {FormatReactionId(reactionId)}");
            ImGui.Separator();
            return;
        }

        string title = $"{info.Icon} {node?.Label ?? kind}";
        if (id.Kind == TreeNodeKind.SolverStage)
            title = WrapStageLabel(title, ImGui.GetContentRegionAvail().X);

        if (id.Kind == TreeNodeKind.SolverConfiguration)
        {
            ImGuiExtensions.TextWrappedUnformatted(title);
            ImGui.Separator();
            return;
        }

        ImGui.TextUnformatted(title);
        if (node != null && node.Mixture == null && !string.Equals(node.Label, kind, StringComparison.OrdinalIgnoreCase) &&
            !node.Label.StartsWith(kind + " ", StringComparison.OrdinalIgnoreCase) && FitsOnLine(ImGui.CalcTextSize(kind).X))
        {
            ImGui.SameLine();
            TextMuted(kind);
        }

        ImGui.Separator();
    }

    private void DrawNodeProperties(TreeNode node, bool inspecting, PropertiesForm focus)
    {
        switch (node.Id.Kind)
        {
            case TreeNodeKind.Project:
                DrawProjectSummary();
                break;
            case TreeNodeKind.World:
                DrawWorldOverview();
                DrawSimulationFeedback();
                RenderNewSimulationForm(inspecting, focus == PropertiesForm.NewSimulation);
                break;
            case TreeNodeKind.Simulation:
                DrawSimulationProperties(node, inspecting, focus);
                break;
            case TreeNodeKind.Chunk:
                DrawChunkProperties(node, inspecting);
                break;
            case TreeNodeKind.Topology:
                DrawTopologySummary();
                DrawTopologyFeedback();
                RenderNewConnectionForm(inspecting, focus);
                break;
            case TreeNodeKind.Portal:
            case TreeNodeKind.Dock:
            case TreeNodeKind.LinkSet:
                if (FindLinkSet(node.LinkSet) is { } set)
                    RenderSelectedLinkSet(set, inspecting);

                DrawTopologyFeedback();
                break;
            case TreeNodeKind.Solvers:
                RenderSolverPipelineSection(inspecting, focus == PropertiesForm.NewSolverStage);
                break;
            case TreeNodeKind.SolverStage:
                DrawSolverStageSummary(node);
                if (node.Stage != null)
                {
                    RenderSolverStageDetails(node.Stage, inspecting);
                    DrawSolverFeedback(node.Stage);
                }
                break;
            case TreeNodeKind.Gases:
                RenderProjectGasControls(inspecting, focus == PropertiesForm.NewGas);
                break;
            case TreeNodeKind.Gas:
                DrawGasProperties(node, inspecting);
                break;
            case TreeNodeKind.Reactions:
                DrawReactionsProperties(inspecting, focus == PropertiesForm.NewReaction);
                break;
            case TreeNodeKind.Reaction:
                DrawReactionProperties(node, inspecting);
                break;
            case TreeNodeKind.Mixtures:
                DrawMixturesProperties(inspecting, focus == PropertiesForm.NewMixture);
                break;
            case TreeNodeKind.Mixture:
                DrawMixtureProperties(node, inspecting);
                break;
            case TreeNodeKind.AtmosConfiguration:
            case TreeNodeKind.SolverConfiguration:
                if (_document.ConfigDraft.Value is { } config)
                {
                    if (IsInspecting)
                        ClearConfigurationDrafts();

                    if (node.Id.Kind == TreeNodeKind.AtmosConfiguration)
                        RenderAtmosConfigEditor(config, inspecting);
                    else
                        RenderSolverConfigurationEditor(config, node, inspecting);
                }

                break;
            case TreeNodeKind.Timeline:
                DrawTimelineSummary();
                break;
            case TreeNodeKind.Branch:
                DrawBranchProperties(node);
                break;
            case TreeNodeKind.Checkpoint:
                DrawCheckpointProperties(node);
                break;
            case TreeNodeKind.Visualization:
                RenderRenderingStyleTable();
                RenderNormalRangeControls();
                break;
            case TreeNodeKind.Views3D:
                RenderChunkFocusControls();
                break;
            case TreeNodeKind.MixtureView:
                DrawMixtureViewProperties();
                break;
            case TreeNodeKind.Slice2D:
                ImGui.Checkbox(Locale.GetString("show-slice-viewport"), ref _showSliceViewport);
                RenderSliceControls();
                break;
        }
    }

    /// <summary>
    ///     Draws one row per quantity to turn its normal range on and set its ends, in the unit the readouts print.
    ///     An edit that puts the minimum at or above the maximum does not apply.
    /// </summary>
    /// <remarks>
    ///     A pane too narrow for one line per quantity puts the fields on a second line under the checkbox label (see
    ///     <see cref="NormalRangeLayout" />).
    /// </remarks>
    private void RenderNormalRangeControls()
    {
        ImGui.SeparatorText(Locale.GetString("normal-ranges"));
        string pressure = Locale.GetString("pressure");
        string temperature = Locale.GetString("temperature");
        string speed = Locale.GetString("speed");
        string to = Locale.GetString("to-label");

        var style = ImGui.GetStyle();
        float indent = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X;
        float labelWidth = indent +
                           Math.Max(
                               ImGui.CalcTextSize(pressure).X,
                               Math.Max(ImGui.CalcTextSize(temperature).X, ImGui.CalcTextSize(speed).X));

        float toWidth = ImGui.CalcTextSize(to).X;
        float unitWidth = Math.Max(
            ImGui.CalcTextSize(NormalRanges.DisplayUnit(NormalRangeQuantity.Pressure)).X,
            Math.Max(
                ImGui.CalcTextSize(NormalRanges.DisplayUnit(NormalRangeQuantity.Temperature)).X,
                ImGui.CalcTextSize(NormalRanges.DisplayUnit(NormalRangeQuantity.Speed)).X));

        float available = ImGui.GetContentRegionAvail().X;
        float cellSpacing = style.CellPadding.X * 2f;
        if (!NormalRangeLayout.FitsOneLine(available, cellSpacing, labelWidth, NumericInputWidth, toWidth, unitWidth))
        {
            float fieldWidth = NormalRangeLayout.StackedFieldWidth(
                available,
                style.ItemSpacing.X,
                indent,
                toWidth,
                unitWidth,
                ImGui.CalcTextSize("000.00").X + style.FramePadding.X * 2f);

            // A pane narrower than the minimum field width clips the line instead of wrapping "to" and the unit.
            ImGui.PushTextWrapPos(-1f);
            RenderNormalRangeRow(NormalRangeQuantity.Pressure, pressure, to, fieldWidth, indent);
            RenderNormalRangeRow(NormalRangeQuantity.Temperature, temperature, to, fieldWidth, indent);
            RenderNormalRangeRow(NormalRangeQuantity.Speed, speed, to, fieldWidth, indent);
            ImGui.PopTextWrapPos();
            return;
        }

        using var table = ImGuiExtensions.BeginTable("normal-ranges", 5, ImGuiTableFlags.SizingFixedFit);
        if (!table.IsVisible)
            return;

        ImGui.TableSetupColumn("Quantity", ImGuiTableColumnFlags.WidthFixed, labelWidth);
        ImGui.TableSetupColumn("Minimum", ImGuiTableColumnFlags.WidthFixed, NumericInputWidth);
        ImGui.TableSetupColumn("To", ImGuiTableColumnFlags.WidthFixed, toWidth);
        ImGui.TableSetupColumn("Maximum", ImGuiTableColumnFlags.WidthFixed, NumericInputWidth);
        ImGui.TableSetupColumn("Unit", ImGuiTableColumnFlags.WidthFixed, unitWidth);

        RenderNormalRangeRow(NormalRangeQuantity.Pressure, pressure, to, NumericInputWidth, null);
        RenderNormalRangeRow(NormalRangeQuantity.Temperature, temperature, to, NumericInputWidth, null);
        RenderNormalRangeRow(NormalRangeQuantity.Speed, speed, to, NumericInputWidth, null);
    }

    /// <summary>
    ///     Draws one quantity's checkbox and fields. A null <paramref name="stackedIndent" /> fills the cells of the
    ///     one-line table. A value puts the fields on a second line at that indent.
    /// </summary>
    private void RenderNormalRangeRow(
        NormalRangeQuantity quantity,
        string label,
        string to,
        float fieldWidth,
        float? stackedIndent)
    {
        ImGui.PushID((int)quantity);
        var range = _normalRanges[quantity];
        float scale = NormalRanges.DisplayScale(quantity);

        if (stackedIndent == null)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
        }

        bool enabled = range.Enabled;
        if (ImGui.Checkbox(label + "##enabled", ref enabled))
            _normalRanges.SetEnabled(quantity, enabled);

        ImGui.BeginDisabled(!enabled);
        if (stackedIndent is { } indent)
            ImGui.Indent(indent);
        else
            ImGui.TableSetColumnIndex(1);

        ImGui.SetNextItemWidth(fieldWidth);
        float minimum = range.Minimum * scale;
        if (ImGui.InputFloat("##minimum", ref minimum, 0f, 0f, "%.2f"))
            _normalRanges.TrySetMinimum(quantity, minimum / scale);

        NextNormalRangePiece(stackedIndent, 2);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(to);

        NextNormalRangePiece(stackedIndent, 3);
        ImGui.SetNextItemWidth(fieldWidth);
        float maximum = range.Maximum * scale;
        if (ImGui.InputFloat("##maximum", ref maximum, 0f, 0f, "%.2f"))
            _normalRanges.TrySetMaximum(quantity, maximum / scale);

        NextNormalRangePiece(stackedIndent, 4);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(NormalRanges.DisplayUnit(quantity));
        if (stackedIndent is { } unindent)
            ImGui.Unindent(unindent);

        ImGui.EndDisabled();
        ImGui.PopID();
    }

    private static void NextNormalRangePiece(float? stackedIndent, int column)
    {
        if (stackedIndent == null)
            ImGui.TableSetColumnIndex(column);
        else
            ImGui.SameLine();
    }

    private void DrawProjectSummary()
    {
        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("project-summary");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-name"),
            _frame.ProjectName ?? Locale.GetString("common-untitled-simulation"));

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-state"), FormatRunState());
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-tick"), FormatCount(_frame.TickCount));
        if (_document.SteppedToTick is { } steppedTick)
        {
            ImGuiExtensions.DefinitionRow(
                Locale.GetString("properties-stepped-to"),
                FormatCount(steppedTick),
                ViewerTheme.SecondaryText);
        }

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-simulations"), FormatCount(_frame.Simulations.Count));
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-active-simulation"),
            _document.ActiveSimulationId is { } active ? GetSimulationName(active) : Locale.GetString("toolbar-no-value"));

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-gases"), FormatCount(Gases.Count));
    }

    /// <summary>
    ///     Clears <see cref="ProjectDocument.SteppedToTick" /> once the world on screen is no longer the paused state
    ///     that Step reached.
    /// </summary>
    /// <remarks>
    ///     The Step completion can arrive before the frame that shows the stepped tick. A frame that is still behind
    ///     that tick keeps the readout, and only a later tick clears it.
    /// </remarks>
    private void ForgetStaleSteppedTick()
    {
        if (IsInspecting || !IsPaused || _frame.TickCount > _document.SteppedToTick)
            _document.SteppedToTick = null;
    }

    /// <summary>
    ///     Draws the World overview: the run state, replay verification, one row per simulation, the stage warnings,
    ///     and the topology rows.
    /// </summary>
    /// <remarks>
    ///     Drawing it makes the next frame requests ask for gas totals. Until a simulation's first total arrives, its
    ///     row shows a placeholder and the viewer keeps drawing, because a paused viewer waits for window events. A
    ///     paused or inspecting viewer also keeps drawing until each total holds the shown tick, which the host's
    ///     sum interval bounds to about half a second.
    /// </remarks>
    private void DrawWorldOverview()
    {
        _worldOverviewDrawnFrame = ImGui.GetFrameCount();
        _gasTotalBaselines.Sync(_frame.ProjectEpoch, _frame.Timeline?.SelectedBranchId ?? -1);

        DrawWorldRunSection();
        DrawWorldReplaySection();
        DrawWorldSimulationsSection();
        DrawWorldStageWarnings();

        ImGui.SeparatorText(Locale.GetString("world-overview-topology"));
        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("world-topology");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-active-links"), FormatCount(_frame.ActiveLinkCount));
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-topology-version"),
            _frame.TopologyVersion.ToString(CultureInfo.InvariantCulture));
    }

    private void DrawWorldRunSection()
    {
        ImGui.SeparatorText(Locale.GetString("world-overview-run"));
        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("world-run");
        if (!table.IsVisible)
            return;

        string state = Locale.GetString("properties-state");
        if (IsBusy)
            ImGuiExtensions.DefinitionRow(state, Locale.GetString(HostJobLabels.GetLocaleKey(_frame.BusyLabel)));
        else if (!IsInspecting && !IsPaused)
            ImGuiExtensions.DefinitionRow(state, FormatRunState(), ViewerTheme.Running);
        else
            ImGuiExtensions.DefinitionRow(state, FormatRunState());

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("properties-speed"));
        ImGui.TableSetColumnIndex(1);
        double factor = _frame.RealtimeFactor;
        if (_frame.RunState == WorkbenchRunState.Running && factor > 0d)
        {
            ImGui.TextUnformatted(Locale.GetString("properties-speed-value", ("factor", FormatRealtimeFactor(factor, out bool slow))));

            ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-realtime-tooltip"));
            if (slow)
            {
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGuiExtensions.StateIcon(ValueState.Warning);
            }
        }
        else
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("toolbar-no-value"));
        }

        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-sim-time"),
            QuantityFormat.Format(_frame.SimulatedTime, "s"));

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-tick"), FormatCount(_frame.TickCount));
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-tick-rate"),
            string.Create(CultureInfo.InvariantCulture, $"{GetTickRate()} Hz"));

        ImGuiExtensions.QuestionTooltip(Locale.GetString("tick-rate-description"));
    }

    /// <summary>
    ///     Draws whether the last seek matched its reference hash, and the tick that seek reached.
    /// </summary>
    private void DrawWorldReplaySection()
    {
        if (_frame.Timeline is not { } timeline)
            return;

        ImGui.SeparatorText(Locale.GetString("world-overview-replay"));
        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("world-replay");
        if (!table.IsVisible)
            return;

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("properties-verification"));
        ImGui.TableSetColumnIndex(1);
        switch (timeline.IsVerified)
        {
            case true:
                ImGuiExtensions.TextColoredUnformatted(ViewerTheme.Running, Locale.GetString("timeline-verified"));
                break;
            case false:
                ImGuiExtensions.StateIcon(ValueState.Error);
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGui.TextUnformatted(Locale.GetString("timeline-divergent"));
                break;
            default:
                ImGuiExtensions.TextColoredUnformatted(ViewerTheme.SecondaryText, Locale.GetString("timeline-unverified"));
                break;
        }

        if (timeline.LastReplay is { } replay)
        {
            ImGui.SameLine();
            ImGui.TextUnformatted(Locale.GetString("properties-at-tick", ("tick", FormatTick(replay.Target.Tick))));
        }
    }

    /// <summary>
    ///     Draws one row per simulation with its awake chunks, total gas, the change since its baseline, and its
    ///     warning count. Clicking a row selects the simulation in the tree.
    /// </summary>
    /// <remarks>
    ///     A narrow pane drops the Change column first, then Awake chunks. Name keeps the width of its longest name, up
    ///     to <see cref="WorldSimulationColumns.MaxNameCharacters" />, so a pane too narrow for the kept columns clips
    ///     the table on the right.
    /// </remarks>
    private void DrawWorldSimulationsSection()
    {
        ImGui.SeparatorText(Locale.GetString("world-overview-simulations"));
        if (_frame.Simulations.Count == 0)
            return;

        string nameHeader = Locale.GetString("properties-name");
        string awakeHeader = Locale.GetString("world-overview-awake-chunks");
        string totalHeader = Locale.GetString("world-overview-total-gas");
        string changeHeader = Locale.GetString("world-overview-change");
        string warningsHeader = Locale.GetString("world-overview-warnings");

        float nameWidth = ImGui.CalcTextSize(nameHeader).X;
        float awakeWidth = ImGui.CalcTextSize(awakeHeader).X;
        float totalWidth = ImGui.CalcTextSize(totalHeader).X;
        float changeWidth = ImGui.CalcTextSize(changeHeader).X;
        float warningsWidth = ImGui.CalcTextSize(warningsHeader).X;
        float iconWidth = ImGui.CalcTextSize(Icons.TriangleAlert).X + ImGui.GetStyle().ItemInnerSpacing.X;

        // The rows are formatted before the table, because the column set depends on their widths.
        // A running world publishes frames on its own. A paused one needs more frames until the host sums the
        // shown tick, or else the rows keep the total from before the pause.
        bool settled = _frame.RunState == WorkbenchRunState.Paused || IsInspecting;

        // An edit to a paused world changes the gas and not the tick, so the tick test below does not see it. The host
        // sums again when its interval ends, so the viewer keeps drawing until then.
        if (settled &&
            _worldOverviewSimulations != null &&
            !ReferenceEquals(_worldOverviewSimulations, _frame.Simulations))
        {
            RequestRenderingFor(GasTotalRefreshDuration);
        }

        _worldOverviewSimulations = _frame.Simulations;
        bool totalPending = false;
        _worldSimulationRows.Clear();
        foreach (var simulation in _frame.Simulations)
        {
            string awake = string.Create(
                CultureInfo.InvariantCulture,
                $"{CountAwakeChunks(simulation)} / {simulation.ChunkHandles.Count}");

            string total = "…";
            string? change = null;
            if (simulation.GasTotal is { } gasTotal)
            {
                total = QuantityFormat.Amount(gasTotal.Moles);
                change = GasTotalBaselines.Describe(_gasTotalBaselines.Observe(simulation.Id, gasTotal), gasTotal);
                changeWidth = Math.Max(changeWidth, ImGui.CalcTextSize(change).X);
                totalPending |= settled && gasTotal.TickCount != simulation.SnapshotTickCount;
            }
            else
            {
                totalPending = true;
            }

            int warningCount = CountWarnings(simulation);
            string? warnings = warningCount > 0 ? FormatCount(warningCount) : null;
            if (warnings != null)
                warningsWidth = Math.Max(warningsWidth, iconWidth + ImGui.CalcTextSize(warnings).X);

            nameWidth = Math.Max(nameWidth, ImGui.CalcTextSize(simulation.Name).X);
            awakeWidth = Math.Max(awakeWidth, ImGui.CalcTextSize(awake).X);
            totalWidth = Math.Max(totalWidth, ImGui.CalcTextSize(total).X);
            _worldSimulationRows.Add(new WorldSimulationRow(simulation, awake, total, change, warnings));
        }

        nameWidth = Math.Min(
            nameWidth,
            ImGui.CalcTextSize(new string('M', WorldSimulationColumns.MaxNameCharacters)).X);

        float spacing = ImGui.GetStyle().CellPadding.X * 2f;
        float available = ImGui.GetContentRegionAvail().X;
        var (showAwake, showChange) = WorldSimulationColumns.Fit(
            available,
            spacing,
            nameWidth,
            awakeWidth,
            totalWidth,
            changeWidth,
            warningsWidth);

        int columns = 3 + (showAwake ? 1 : 0) + (showChange ? 1 : 0);
        float tableWidth = nameWidth +
                           (showAwake ? awakeWidth : 0f) +
                           totalWidth +
                           (showChange ? changeWidth : 0f) +
                           warningsWidth +
                           (columns - 1) * spacing;

        var outerSize = new Vector2(tableWidth > available ? tableWidth : 0f, 0f);
        using (var table = ImGuiExtensions.BeginTable(
                   "world-simulations",
                   columns,
                   ImGuiExtensions.ReadoutTableFlags,
                   outerSize))
        {
            if (table.IsVisible)
            {
                ImGui.TableSetupColumn(nameHeader, ImGuiTableColumnFlags.WidthStretch);
                if (showAwake)
                    ImGui.TableSetupColumn(awakeHeader, ImGuiTableColumnFlags.WidthFixed, awakeWidth);

                ImGui.TableSetupColumn(totalHeader, ImGuiTableColumnFlags.WidthFixed, totalWidth);
                if (showChange)
                    ImGui.TableSetupColumn(changeHeader, ImGuiTableColumnFlags.WidthFixed, changeWidth);

                ImGui.TableSetupColumn(warningsHeader, ImGuiTableColumnFlags.WidthFixed, warningsWidth);
                ImGui.TableHeadersRow();
                foreach (var row in _worldSimulationRows)
                    DrawWorldSimulationRow(row, showAwake, showChange);
            }
        }

        if (totalPending)
            RequestNextFrame();
    }

    private void DrawWorldSimulationRow(WorldSimulationRow row, bool showAwake, bool showChange)
    {
        var id = row.Simulation.Id;
        ImGui.PushID(id.Index);
        ImGui.PushID(unchecked((int)id.Generation));
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        bool active = id == _document.ActiveSimulationId;
        if (ImGui.Selectable(row.Simulation.Name, active, ImGuiSelectableFlags.SpanAllColumns))
            SelectTreeNode(TreeNodeId.ForSimulation(id));

        if (showAwake)
        {
            ImGui.TableNextColumn();
            ImGuiExtensions.TextRightAligned(row.AwakeChunks);
        }

        ImGui.TableNextColumn();
        if (row.Change == null)
            ImGui.PushStyleColor(ImGuiCol.Text, ViewerTheme.SecondaryText);

        ImGuiExtensions.TextRightAligned(row.TotalGas);
        if (row.Change == null)
            ImGui.PopStyleColor();

        if (showChange)
        {
            ImGui.TableNextColumn();
            if (row.Change != null)
                ImGuiExtensions.TextRightAligned(row.Change);
        }

        ImGui.TableNextColumn();
        if (row.Warnings != null)
        {
            ImGuiExtensions.StateIcon(ValueState.Warning);
            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.TextUnformatted(row.Warnings);
        }

        ImGui.PopID();
        ImGui.PopID();
    }

    /// <summary>
    ///     Draws every warning diagnostic of every simulation with its stage. It draws nothing when no stage warns.
    /// </summary>
    private void DrawWorldStageWarnings()
    {
        bool any = false;
        foreach (var simulation in _frame.Simulations)
            any |= CountWarnings(simulation) > 0;

        if (!any)
            return;

        ImGui.SeparatorText(Locale.GetString("world-overview-stage-warnings"));
        using var table = ImGuiExtensions.BeginTable("world-stage-warnings", 4, ImGuiExtensions.ReadoutTableFlags);
        if (!table.IsVisible)
            return;

        ImGui.TableSetupColumn("Simulation");
        ImGui.TableSetupColumn("Stage");
        ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Value");
        foreach (var simulation in _frame.Simulations)
        {
            if (CountWarnings(simulation) == 0)
                continue;

            var diagnostics = simulation.StageDiagnostics;
            var rows = StageDiagnosticsReadout.Describe(diagnostics);
            for (int index = 0; index < rows.Count; index++)
            {
                if (!rows[index].IsWarning)
                    continue;

                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGuiExtensions.StateIcon(ValueState.Warning);
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                ImGui.TextUnformatted(simulation.Name);
                ImGui.TableSetColumnIndex(1);
                ImGui.TextUnformatted(diagnostics[index].Stage);
                ImGui.TableSetColumnIndex(2);
                ImGui.TextUnformatted(rows[index].Label);
                ImGui.TableSetColumnIndex(3);
                ImGuiExtensions.TextRightAligned(rows[index].Value);
            }
        }
    }

    private static int CountWarnings(WorkbenchSimulationFrame simulation)
    {
        int count = 0;
        foreach (var diagnostic in simulation.StageDiagnostics)
        {
            if (diagnostic.IsWarning)
                count++;
        }

        return count;
    }

    /// <summary>
    ///     Draws a simulation's summary, its flow diagnostics, the new chunk form, and the remove button. Selecting the
    ///     node made the simulation active, and the diagnostics and chunk form act on the active simulation.
    /// </summary>
    private void DrawSimulationProperties(TreeNode node, bool inspecting, PropertiesForm focus)
    {
        if (node.Simulation is not { } id || GetSimulationFrame(id) is not { } simulation)
            return;

        using (var table = ImGuiExtensions.BeginWrappedDefinitionTable("simulation-summary"))
        {
            if (table.IsVisible)
            {
                var dimensions = simulation.ChunkDimensions;
                ImGuiExtensions.DefinitionRow(Locale.GetString("properties-name"), simulation.Name);
                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("properties-chunk-size"),
                    string.Create(CultureInfo.InvariantCulture, $"{dimensions.X} x {dimensions.Y} x {dimensions.Z}"));

                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("properties-chunks"),
                    FormatCount(simulation.ChunkHandles.Count));

                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("properties-awake-chunks"),
                    FormatCount(CountAwakeChunks(simulation)));

                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("properties-active"),
                    FormatYesNo(id == _document.ActiveSimulationId));
            }
        }

        DrawSimulationFeedback();
        if (_simulation?.Id != id)
            return;

        RenderStageDiagnostics();
        RenderNewChunkForm(inspecting, focus == PropertiesForm.NewChunk);

        ImGui.Spacing();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("remove-simulation-button") + "..."))
            RequestRemoveSimulation(id);

        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws a chunk's summary and actions, then its state, the voxel selection, and the inject-by-coordinates
    ///     form. The actions and forms act on the active simulation, which selecting the chunk made its own.
    /// </summary>
    private void DrawChunkProperties(TreeNode node, bool inspecting)
    {
        DrawChunkSummary(node);
        if (node.Simulation != _document.ActiveSimulationId || node.Chunk is not { } position)
            return;

        RenderSelectedChunkActions(inspecting);
        DrawFeedback(_document.ChunkFeedback);

        if (_simulation != null &&
            ImGui.CollapsingHeader(Locale.GetString("properties-chunk-state"), ImGuiTreeNodeFlags.DefaultOpen))
            DrawChunkState(_simulation, position);

        if (ImGui.CollapsingHeader(Locale.GetString("properties-selected-voxels"), ImGuiTreeNodeFlags.DefaultOpen))
            DrawSelectedVoxels(inspecting);

        if (ImGui.CollapsingHeader(Locale.GetString("properties-inject-by-coordinates")))
            RenderProjectInjectionControls(inspecting);
    }

    /// <summary>
    ///     Draws the voxel selection's details and the edits that apply to every selected voxel. The edits use the
    ///     values of the toolbar's paint tools, which the line beside each button repeats.
    /// </summary>
    private void DrawSelectedVoxels(bool inspecting)
    {
        if (!_selectedCell.HasValue)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("no-voxels-selected"));
            DrawFeedback(_document.VoxelFeedback);
            return;
        }

        ImGui.TextUnformatted(Locale.GetString("voxels-selected", ("count", _selectedCells.Count)));
        DrawCellSelectionDetails(_selectedCell.Value, wrapped: true);

        ImGui.Spacing();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("common-set-classification")))
            ApplyClassification(_selectedCells, _voxelClassificationDraft);

        ImGui.SameLine();
        TextMuted(FormatRoomId(_voxelClassificationDraft));
        if (DrawPushGasOutCheckboxSameLine("selected-voxels"))
            _document.VoxelFeedback = null;

        if (ImGui.Button(Locale.GetString("common-inject-gas") + "##selected-voxels"))
            ApplyGasInjection(_selectedCells);

        ImGui.SameLine();
        TextMuted(
            Gases.Count == 0
                ? Locale.GetString("no-gas-registered")
                : $"{FormatGas(Math.Clamp(_injectionGasId, 0, Gases.Count - 1))}, " +
                  $"{QuantityFormat.Amount(_injectionMoles)}, {QuantityFormat.Temperature(_injectionTemperature)}");

        RenderSelectedVoxelFaceActions();
        RenderSelectedVoxelGasVolumeActions();

        if (ImGui.Button(Locale.GetString("common-clear-gas")))
            ApplyClearGas(_selectedCells);

        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Locale.GetString("clear-selection-button")))
            ClearVoxelSelection();

        DrawFeedback(_document.VoxelFeedback);
    }

    private static int CountAwakeChunks(WorkbenchSimulationFrame simulation)
    {
        int awake = 0;
        foreach (var snapshot in simulation.Snapshots.Values)
        {
            if (snapshot.Dimensions.X > 0 && snapshot.IsAwake)
                awake++;
        }

        return awake;
    }

    private void DrawChunkSummary(TreeNode node)
    {
        if (node.Simulation is not { } id || node.Chunk is not { } position)
            return;

        string status = Locale.GetString("unknown");
        if (GetSimulationFrame(id)?.Snapshots.TryGetValue(position, out var snapshot) == true &&
            snapshot.Dimensions.X > 0)
            status = Locale.GetString(snapshot.IsAwake ? "awake" : "sleeping");

        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("chunk-summary");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-simulation"), GetSimulationName(id));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-position"), FormatChunkPosition(position));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-status"), status);
    }

    private void DrawTopologySummary()
    {
        int portals = 0;
        int docks = 0;
        foreach (var set in _frame.LinkSets)
        {
            if (set.Kind == ExplicitLinkSetKind.Portal)
                portals++;
            else if (set.Kind == ExplicitLinkSetKind.Dock)
                docks++;
        }

        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("topology-summary");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-portals"), FormatCount(portals));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-docks"), FormatCount(docks));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-active-links"), FormatCount(_frame.ActiveLinkCount));
    }

    private AtmosWorldLinkSetSnapshot? FindLinkSet(ExplicitLinkSetHandle? handle)
    {
        if (handle is not { } value)
            return null;

        foreach (var set in _frame.LinkSets)
        {
            if (set.Handle == value)
                return set;
        }

        return null;
    }

    private void DrawSolverStageSummary(TreeNode node)
    {
        AtmosWorldSolverStep? found = null;
        foreach (var step in _frame.SolverSteps)
        {
            if (step.Name == node.Stage)
                found = step;
        }

        if (found is not { } stage)
            return;

        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("stage-summary");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-type"),
            stage.Kind == AtmosWorldSolverKind.Catalog
                ? Locale.GetString("solver-kind-catalog")
                : Locale.GetString("solver-kind-host"));

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-enabled"), FormatYesNo(stage.IsEnabled));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-interval-ticks"), FormatCount(stage.Interval));
    }

    /// <summary>
    ///     Draws the summary of a gas, the editor of its components, and its remove button.
    /// </summary>
    private void DrawGasProperties(TreeNode node, bool inspecting)
    {
        if (node.GasId is not { } gasId || gasId < 0 || gasId >= Gases.Count)
            return;

        DrawGasSummary(gasId);
        DrawFeedback(_document.GasRegistryFeedback);
        if (_document.ConfigDraft.Value is { } config && gasId < config.GasRegistry.Count)
        {
            ImGui.SeparatorText(Locale.GetString("gas-components"));
            RenderGasComponents(gasId, AtmosConfigEditor.GetGasComponents(config, gasId), inspecting);
        }

        ImGui.Spacing();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("tree-menu-remove-gas")))
            RemoveGasNode(gasId);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("gas-removal-tooltip"));
    }

    /// <summary>
    ///     Selects Gases, then removes a gas. Gas nodes are keyed by registry index, so after a removal the old node
    ///     would show the gas that moved into its index. Gases also shows the removal's feedback.
    /// </summary>
    private void RemoveGasNode(int gasId)
    {
        SelectTreeNode(TreeNodeId.Gases);
        RemoveProjectGas(gasId);
    }

    private void DrawGasSummary(int gasId)
    {
        var gas = Gases[gasId];
        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("gas-summary");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-name"), gas.Name ?? string.Empty);
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-gas-id"), FormatCount(gasId));
        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-molar-cv"),
            QuantityFormat.Format(gas.MolarHeatCapacityAtConstantVolume, "J/(mol·K)"));

        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-liquid-id"),
            gas.LiquidId.ToString(CultureInfo.InvariantCulture));

        ImGuiExtensions.DefinitionRow(
            Locale.GetString("properties-molar-mass"),
            QuantityFormat.Format(gas.MolarMass, "kg/mol", 6));
    }

    private void DrawTimelineSummary()
    {
        if (_frame.Timeline is not { } timeline)
            return;

        using var table = ImGuiExtensions.BeginWrappedDefinitionTable("timeline-summary");
        if (!table.IsVisible)
            return;

        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-state"), FormatRunState());
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-branch"), GetSelectedBranch()?.Name ?? string.Empty);
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-tick"), FormatTick(timeline.Position.Tick));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-start"), FormatTick(timeline.Start.Tick));
        ImGuiExtensions.DefinitionRow(Locale.GetString("properties-head"), FormatTick(timeline.Head.Tick));
    }

    /// <summary>
    ///     Draws a branch's summary and an explicit switch button. Selecting the node never switches branches, because
    ///     a switch seeks the world.
    /// </summary>
    private void DrawBranchProperties(TreeNode node)
    {
        if (_frame.Timeline is not { } timeline || node.BranchId is not { } branchId)
            return;

        ReplayBranchInfo? found = null;
        foreach (var branch in timeline.Branches)
        {
            if (branch.Id == branchId)
                found = branch;
        }

        if (found is not { } info)
            return;

        bool current = branchId == timeline.SelectedBranchId;
        using (var table = ImGuiExtensions.BeginWrappedDefinitionTable("branch-summary"))
        {
            if (table.IsVisible)
            {
                ImGuiExtensions.DefinitionRow(Locale.GetString("properties-name"), info.Name);
                ImGuiExtensions.DefinitionRow(Locale.GetString("properties-fork"), FormatTick(info.Fork.Tick));
                ImGuiExtensions.DefinitionRow(Locale.GetString("properties-head"), FormatTick(info.Head.Tick));
                ImGuiExtensions.DefinitionRow(Locale.GetString("properties-current-branch"), FormatYesNo(current));
            }
        }

        DrawTimelineError();
        ImGui.BeginDisabled(IsTimelineNavigationBlocked || current);
        if (ImGui.Button(Locale.GetString("properties-switch-branch")))
            SelectTimelineBranch(branchId);

        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws a checkpoint's position and an explicit seek button. Selecting the node never seeks.
    /// </summary>
    private void DrawCheckpointProperties(TreeNode node)
    {
        if (node.Position is not { } position)
            return;

        using (var table = ImGuiExtensions.BeginWrappedDefinitionTable("checkpoint-summary"))
        {
            if (table.IsVisible)
            {
                ImGuiExtensions.DefinitionRow(Locale.GetString("properties-tick"), FormatTick(position.Tick));
                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("properties-operation-sequence"),
                    position.OperationSequence.ToString(CultureInfo.InvariantCulture));

                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("properties-branch"),
                    GetSelectedBranch()?.Name ?? string.Empty);
            }
        }

        DrawTimelineError();
        ImGui.BeginDisabled(IsTimelineNavigationBlocked);
        if (ImGui.Button(Locale.GetString("properties-seek-checkpoint")))
            SeekTimelinePosition(position);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("properties-seek-checkpoint-tooltip"));
    }

    private void DrawTimelineError()
    {
        if (_document.TimelineError != null)
            ImGuiExtensions.Feedback(_document.TimelineError, true);
    }

    private string FormatRunState()
    {
        if (IsInspecting)
            return Locale.GetString("common-inspecting-history");

        return Locale.GetString(IsPaused ? "paused" : "running");
    }

    private static string FormatYesNo(bool value)
    {
        return Locale.GetString(value ? "properties-yes" : "properties-no");
    }

    private static string FormatCount(long value)
    {
        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatTick(ulong tick)
    {
        return tick.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    ///     Scrolls to the next widget and gives it keyboard focus when <paramref name="focus" /> is set. Forms call it
    ///     right before their first field.
    /// </summary>
    private static void FocusFormHere(bool focus)
    {
        if (!focus)
            return;

        ImGui.SetScrollHereY(0f);
        ImGui.SetKeyboardFocusHere();
    }

    /// <summary>
    ///     One formatted row of the World overview's simulation table.
    /// </summary>
    /// <param name="Simulation">The simulation the row shows.</param>
    /// <param name="AwakeChunks">The awake and total chunk counts.</param>
    /// <param name="TotalGas">The total gas, or a placeholder while it is pending.</param>
    /// <param name="Change">The change since the baseline, or null while the total gas is pending.</param>
    /// <param name="Warnings">The warning count, or null when the simulation has no warnings.</param>
    private readonly record struct WorldSimulationRow(
        WorkbenchSimulationFrame Simulation,
        string AwakeChunks,
        string TotalGas,
        string? Change,
        string? Warnings);
}
