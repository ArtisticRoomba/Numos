using System.Numerics;
using System.Text;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    /// <summary>
    ///     Draws the stage table, its warnings, the add-stage form, and the transport presets. A row click selects
    ///     the stage node, whose properties show the stage's details.
    /// </summary>
    /// <param name="inspecting">Whether editing is blocked.</param>
    /// <param name="focusAddStage">Whether to scroll to the add-stage form and focus it.</param>
    private void RenderSolverPipelineSection(bool inspecting, bool focusAddStage = false)
    {
        IReadOnlyList<AtmosWorldSolverStep> steps = _frame.SolverSteps;
        string? selectedStage = GetSelectedSolverStage();
        DrawSolverFeedback();

        IReadOnlyList<AtmosWorldSolverLayoutEntry>? pendingLayout = null;
        (string Name, bool Enabled)? pendingToggle = null;
        (string Name, int Interval)? pendingInterval = null;

        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(3f, ImGui.GetStyle().CellPadding.Y));
        var style = ImGui.GetStyle();
        const float buttonGap = 2f;
        const float intervalWidth = 48f;
        float buttonSize = ImGui.GetFrameHeight();
        var buttonBox = new Vector2(buttonSize, buttonSize);
        float actionsWidth = buttonSize * 3f + buttonGap * 2f;
        float minimumWideWidth = buttonSize + intervalWidth + actionsWidth + 8f * style.CellPadding.X +
                                 ImGui.CalcTextSize("00000000000000").X;
        bool compact = ImGui.GetContentRegionAvail().X < minimumWideWidth;
        using (var table = ImGuiExtensions.BeginTable(
                   "SolverPipeline##solver-pipeline",
                   compact ? 2 : 4,
                   ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings))
        {
            if (table.IsVisible)
            {
                ImGui.TableSetupColumn("##enabled", ImGuiTableColumnFlags.WidthFixed, buttonSize);
                ImGui.TableSetupColumn("##stage", ImGuiTableColumnFlags.WidthStretch);
                if (!compact)
                {
                    ImGui.TableSetupColumn("##interval", ImGuiTableColumnFlags.WidthFixed, intervalWidth);
                    ImGui.TableSetupColumn("##actions", ImGuiTableColumnFlags.WidthFixed, actionsWidth);
                }

                for (int index = 0; index < steps.Count; index++)
                {
                    var step = steps[index];
                    bool catalog = SolverPipelineEditor.IsCatalogStage(step);
                    ImGui.PushID(step.Name);
                    ImGui.TableNextRow();

                    ImGui.TableSetColumnIndex(0);
                    bool enabled = step.IsEnabled;
                    ImGui.BeginDisabled(inspecting);
                    if (ImGui.Checkbox("##enabled", ref enabled))
                        pendingToggle = (step.Name, enabled);

                    ImGui.EndDisabled();

                    ImGui.TableSetColumnIndex(1);
                    string label = catalog ? step.Name : $"{step.Name} ({Locale.GetString("solver-kind-host")})";
                    string wrapped = WrapStageLabel(label, ImGui.GetContentRegionAvail().X);
                    if (ImGuiExtensions.SelectableText(wrapped, step.Name == selectedStage, !step.IsEnabled))
                        SelectTreeNode(TreeNodeId.ForSolverStage(step.Name));

                    if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
                        ImGuiExtensions.WrappedTooltip(SolverPipelineEditor.Describe(step.Name), step.Name);

                    if (!compact)
                        ImGui.TableSetColumnIndex(2);

                    int interval = step.Interval;
                    ImGui.BeginDisabled(inspecting);
                    ImGui.SetNextItemWidth(compact ? Math.Min(intervalWidth, ImGui.GetContentRegionAvail().X) : -1f);
                    ImGui.InputInt("##interval", ref interval, 0, 0);
                    if (!inspecting && ImGui.IsItemDeactivatedAfterEdit() && interval >= 1 && interval != step.Interval)
                        pendingInterval = (step.Name, interval);

                    ImGui.EndDisabled();
                    ImGuiExtensions.ItemTooltip(Locale.GetString("properties-interval-ticks"));

                    if (compact)
                        SameLineIf(FitsOnLine(actionsWidth));
                    else
                        ImGui.TableSetColumnIndex(3);

                    ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(buttonGap, style.ItemSpacing.Y));
                    ImGui.BeginDisabled(inspecting || index == 0);
                    if (ImGui.ArrowButton("##up", ImGuiDir.Up))
                        pendingLayout = SolverPipelineEditor.MoveUp(steps, index);

                    ImGui.EndDisabled();
                    ImGuiExtensions.ItemTooltip(Locale.GetString("move-up"));
                    ImGui.SameLine();
                    ImGui.BeginDisabled(inspecting || index == steps.Count - 1);
                    if (ImGui.ArrowButton("##down", ImGuiDir.Down))
                        pendingLayout = SolverPipelineEditor.MoveDown(steps, index);

                    ImGui.EndDisabled();
                    ImGuiExtensions.ItemTooltip(Locale.GetString("move-down"));
                    ImGui.SameLine();
                    ImGui.BeginDisabled(inspecting || !catalog);
                    if (ImGui.Button("x", buttonBox))
                        pendingLayout = SolverPipelineEditor.Remove(steps, index);

                    ImGui.EndDisabled();
                    ImGuiExtensions.ItemTooltip(
                        catalog
                            ? Locale.GetString("remove-stage")
                            : Locale.GetString("host-stage-removal-unavailable"));

                    ImGui.PopStyleVar();

                    ImGui.PopID();
                }
            }
        }

        ImGui.PopStyleVar();

        if (pendingInterval is { } change)
            RunSolverEdit(session => session.SetSolverInterval(change.Name, change.Interval));
        else if (pendingToggle is { } toggle)
            RunSolverEdit(session => session.SetSolverEnabled(toggle.Name, toggle.Enabled));
        else if (pendingLayout is { } layoutChange)
            RunSolverEdit(session => session.SetSolverLayout(layoutChange));

        foreach (string warning in SolverPipelineEditor.GetWarnings(steps))
            DrawSolverNotice(warning, ValueState.Warning);

        ImGui.Separator();
        RenderSolverAddStage(steps, inspecting, focusAddStage);
        RenderCatalogSolvers(steps, inspecting);
        RenderSolverPresets(steps, inspecting);
    }

    private static string WrapStageLabel(string label, float width)
    {
        StringBuilder? wrapped = null;
        int start = 0;
        while (ImGui.CalcTextSize(label[start..]).X > width)
        {
            int split = label.LastIndexOf('-');
            while (split > start && ImGui.CalcTextSize(label[start..(split + 1)]).X > width)
                split = label.LastIndexOf('-', split - 1);

            if (split <= start)
                break;

            wrapped ??= new StringBuilder(label.Length + 2);
            wrapped.Append(label, start, split + 1 - start).Append('\n');
            start = split + 1;
        }

        return wrapped?.Append(label.AsSpan(start)).ToString() ?? label;
    }

    private void RenderSolverStageDetails(string name, bool inspecting)
    {
        ImGui.Separator();
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGuiExtensions.TextWrappedUnformatted(SolverPipelineEditor.Describe(name));
        ImGui.PopStyleColor();

        // A host stage with a catalog name runs host code, so the panel shows only the state of that stage.
        bool host = _frame.SolverSteps.Any(step => step.Name == name && !SolverPipelineEditor.IsCatalogStage(step));
        IReadOnlyList<string> configurations = !host && AtmosSolverCatalog.TryGet(name, out var descriptor)
            ? descriptor.Configurations
            : [];

        RenderSolverConfigurationLinks(configurations);
        RenderSolverState(name, inspecting, configurations.Count == 0);
    }

    private void RenderSolverConfigurationLinks(IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
            return;

        ImGui.SeparatorText(Locale.GetString("tree-kind-atmos-configuration"));
        foreach (string key in keys)
        {
            var id = TreeNodeId.ForSolverConfiguration(key);
            if (!_document.Tree.TryGetNode(id, out var node))
            {
                ImGuiExtensions.TextWrappedUnformatted(Locale.GetString("config-section-no-members", ("key", key)));
                continue;
            }

            ImGui.PushID(key);
            if (ImGuiExtensions.SelectableText($"{Icons.ChevronRight} {node.Label}"))
                SelectTreeNode(id);

            ImGui.PopID();
        }
    }

    /// <summary>
    ///     Lists the catalog solvers that the pipeline does not hold, each with an add button, and the button that
    ///     loads more.
    /// </summary>
    private void RenderCatalogSolvers(IReadOnlyList<AtmosWorldSolverStep> steps, bool inspecting)
    {
        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("catalog-solvers"));
        SameLineIf(FitsOnLine(ButtonWidth(Locale.GetString("load-solvers-menu"))));
        RenderLoadSolversButton();

        IReadOnlyList<string> addable = SolverPipelineEditor.GetAddableCatalogSolvers(steps);
        if (addable.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(
                SolverPipelineEditor.GetAddableCatalogSolvers([]).Count == 0
                    ? Locale.GetString("catalog-solvers-empty")
                    : Locale.GetString("catalog-solvers-all-added"));

            return;
        }

        string? pendingAdd = null;
        float addWidth = ImGui.CalcTextSize(Locale.GetString("common-add")).X + ImGui.GetStyle().FramePadding.X * 2f;
        ImGui.BeginDisabled(inspecting);
        foreach (string name in addable)
        {
            ImGui.PushID(name);
            float rowEnd = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;
            ImGui.AlignTextToFramePadding();
            ImGuiExtensions.TextWrappedUnformatted(WrapStageLabel(name, ImGui.GetContentRegionAvail().X));
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip) && AtmosSolverCatalog.TryGet(name, out var descriptor))
                ImGuiExtensions.WrappedTooltip(DescribeCatalogPlacement(descriptor), name);

            if (FitsOnLine(addWidth))
            {
                ImGui.SameLine();
                ImGui.SetCursorPosX(rowEnd - addWidth);
            }
            if (ImGui.Button(Locale.GetString("common-add")))
                pendingAdd = name;

            ImGui.PopID();
        }

        ImGui.EndDisabled();
        if (pendingAdd is { } added)
            RunSolverEdit(session => session.AddSolver(added));
    }

    private static string DescribeCatalogPlacement(AtmosSolverDescriptor descriptor)
    {
        string placement = descriptor switch
        {
            { Before: { } before } => Locale.GetString("catalog-solver-before", ("stage", before)),
            { After: { } after } => Locale.GetString("catalog-solver-after", ("stage", after)),
            _ => Locale.GetString("catalog-solver-last")
        };

        string rate = descriptor switch
        {
            { RunsPerSecond: > 0 } => Locale.GetString(
                "catalog-solver-runs-per-second",
                ("rate", descriptor.RunsPerSecond)),
            { Interval: > 0 } => Locale.GetString("catalog-solver-interval", ("interval", descriptor.Interval)),
            _ => Locale.GetString("catalog-solver-every-tick")
        };

        return $"{placement} {rate}";
    }

    /// <summary>
    ///     Draws the "Solver state" section: the stage's <c>[NumosSerialize]</c> members, with an editor for each one
    ///     that a tool can write. If <c>always</c> is true, the section shows while the state loads and for a stage
    ///     without state. If <c>always</c> is false, the section shows only when the stage has members.
    /// </summary>
    private void RenderSolverState(string stage, bool inspecting, bool always)
    {
        if (IsPipelineInteractionBlocked)
            return;

        var draft = _document.SolverState;
        if (draft.TryBeginRefresh(stage, SolverStateVersion.From(_frame), ImGui.GetTime(), out int request))
        {
            Send(
                session => (session.TryGetSolverState(stage, out IReadOnlyList<WorkbenchStateMember> members), members),
                result =>
                {
                    if (result.Exception is { } exception)
                        draft.Fail(request, DescribeFailure(exception));
                    else
                        draft.Complete(request, result.Value.Item1, result.Value.Item2);
                });
        }

        if (!always && (!draft.IsLoaded || !draft.HasState || draft.Members.Count == 0))
            return;

        ImGui.Separator();
        ImGui.TextUnformatted(Locale.GetString("solver-state"));
        DrawFeedback(draft.Feedback);
        if (!draft.IsLoaded)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("solver-state-loading"));
            return;
        }

        if (!draft.HasState || draft.Members.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("solver-state-none"));
            return;
        }

        using var table = ImGuiExtensions.BeginTable(
            "SolverState##solver-state",
            2,
            ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.NoSavedSettings);

        if (!table.IsVisible)
            return;

        ImGui.TableSetupColumn("##member", ImGuiTableColumnFlags.WidthFixed);
        ImGui.TableSetupColumn("##value", ImGuiTableColumnFlags.WidthStretch);
        (string Member, string? Value)? pendingEdit = null;
        foreach (var member in draft.Members)
        {
            ImGui.PushID(member.Name);
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(member.Name);
            ImGuiExtensions.ItemTooltip(member.Unit is { } unit ? $"{member.TypeName} ({unit})" : member.TypeName);

            ImGui.TableSetColumnIndex(1);
            ImGui.SetNextItemWidth(-1f);
            if (RenderStateMemberEditor(member, draft.TextDrafts, member.Name, inspecting, false, out string? value, out _))
                pendingEdit = (member.Name, value);

            ImGui.PopID();
        }

        if (pendingEdit is { } edit)
            SetSolverStateMember(stage, edit.Member, edit.Value);
    }

    private void SetSolverStateMember(string stage, string member, string? value)
    {
        var draft = _document.SolverState;
        Send(
            session => session.SetSolverState(stage, member, value),
            result =>
            {
                if (result.Exception is { } exception)
                {
                    draft.FailEdit(stage, DescribeFailure(exception));
                    return;
                }

                draft.ApplyEdit(stage, result.Value!);
            });
    }

    private void RenderSolverAddStage(IReadOnlyList<AtmosWorldSolverStep> steps, bool inspecting, bool focus)
    {
        IReadOnlyList<string> addable = SolverPipelineEditor.GetAddableStages(steps);
        if (_document.SolverAdd.StageName != null && !addable.Contains(_document.SolverAdd.StageName))
            _document.SolverAdd.StageName = null;

        if (addable.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("every-stage-in-pipeline"));
            return;
        }

        var style = ImGui.GetStyle();
        float addWidth = ImGui.CalcTextSize(Locale.GetString("common-add")).X + style.FramePadding.X * 2f;
        float comboWidth = MathF.Max(
            80f,
            ImGui.GetContentRegionAvail().X - addWidth - style.ItemSpacing.X);

        ImGui.BeginDisabled(inspecting);
        FocusFormHere(focus);
        ImGui.SetNextItemWidth(comboWidth);
        if (ImGui.BeginCombo("##solver-add-stage", _document.SolverAdd.StageName ?? Locale.GetString("add-stage-placeholder")))
        {
            foreach (string name in addable)
            {
                if (ImGui.Selectable($"{name}##add-{name}", name == _document.SolverAdd.StageName))
                    _document.SolverAdd.StageName = name;

                if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
                    ImGuiExtensions.TooltipUnformatted(SolverPipelineEditor.Describe(name));
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.BeginDisabled(_document.SolverAdd.StageName == null);
        if (ImGui.Button(Locale.GetString("common-add")) && _document.SolverAdd.StageName != null)
        {
            string stage = _document.SolverAdd.StageName;
            _document.SolverAdd.StageName = null;
            RunSolverEdit(session =>
                SolverPipelineEditor.Add(session.GetSolverSteps(), stage, session.LayoutName) is { } layout
                    ? session.SetSolverLayout(layout)
                    : session.AddSolver(stage));
        }

        ImGui.EndDisabled();
        ImGui.EndDisabled();
    }

    private void RenderSolverPresets(IReadOnlyList<AtmosWorldSolverStep> steps, bool inspecting)
    {
        string? current = NumosToolDefaults.DetectLayout(steps)?.Name;
        var style = ImGui.GetStyle();
        ImGui.Spacing();
        ImGui.AlignTextToFramePadding();
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("transport"));

        ImGui.BeginDisabled(inspecting);
        foreach (string layout in NumosToolDefaults.TransportPresetLayouts)
        {
            string label = ConfigLabels.GetLayoutLabel(layout);
            SameLineOrWrap(label, style);
            if (RenderPresetButton($"{label}##solver-preset-{layout}", layout == current))
            {
                RunSolverEdit(session => session.TryApplyTransportPreset(layout, out var result)
                    ? result
                    : new SolverEditResult(false, $"No transport preset is named {layout}.", WorkbenchLogLevel.Warn));
            }

            if (Locale.TryGetString(ConfigLabels.GetLayoutKey(layout) + "-tooltip", out string? tooltip))
                ImGuiExtensions.ItemTooltip(tooltip!);
        }

        SameLineOrWrap(Locale.GetString("common-reset-to-defaults"), style);
        if (ImGui.Button(Locale.GetString("common-reset-to-defaults")))
            RunSolverEdit(static session => session.ResetSolvers());

        ImGuiExtensions.ItemTooltip(Locale.GetString(
            steps.Any(static step => step.Kind != AtmosWorldSolverKind.Catalog)
                ? "solver-reset-host-tooltip"
                : "solver-reset-tooltip"));
        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Continues the current line when a button with the given label still fits, and wraps to a new line otherwise.
    /// </summary>
    private static void SameLineOrWrap(string label, ImGuiStylePtr style)
    {
        float buttonWidth = ImGui.CalcTextSize(label).X + style.FramePadding.X * 2f;
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < buttonWidth)
            ImGui.NewLine();
    }

    private static bool RenderPresetButton(string label, bool highlighted)
    {
        if (highlighted)
            ImGui.PushStyleColor(ImGuiCol.Button, ViewerTheme.Selection);

        bool pressed = ImGui.Button(label);
        if (highlighted)
            ImGui.PopStyleColor();

        return pressed;
    }

    private void RunSolverEdit(Func<WorkbenchSession, SolverEditResult> edit, string? stage = null)
    {
        Send(
            edit,
            result => _document.SolverFeedback = result switch
            {
                { Exception: { } exception } => (stage, DescribeFailure(exception), ValueState.Error),
                { Value.Level: WorkbenchLogLevel.Warn } => (stage, result.Value.Message, ValueState.Warning),
                { Value.Level: >= WorkbenchLogLevel.Error } => (stage, result.Value.Message, ValueState.Error),
                _ => null
            });
    }

    private void DrawSolverFeedback(string? stage = null)
    {
        if (_document.SolverFeedback is { } feedback && (stage == null || stage == feedback.Stage))
            DrawSolverNotice(feedback.Message, feedback.State);
    }

    private static void DrawSolverNotice(string message, ValueState state)
    {
        ImGuiExtensions.StateIcon(state);
        ImGui.SameLine();
        ImGuiExtensions.TextWrappedUnformatted(message);
    }
}
