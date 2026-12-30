using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Replay;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const ImGuiTableFlags ReplayRecordTableFlags =
        ImGuiTableFlags.Borders |
        ImGuiTableFlags.RowBg |
        ImGuiTableFlags.SizingFixedFit |
        ImGuiTableFlags.NoSavedSettings;

    private readonly static (TimelineLegendMarker Marker, string LabelKey)[] TimelineLegendEntries =
    [
        (TimelineLegendMarker.Checkpoint, "replay-legend-checkpoint"),
        (TimelineLegendMarker.Operation, "replay-legend-operation"),
        (TimelineLegendMarker.Restorable, "replay-legend-restorable"),
        (TimelineLegendMarker.Playhead, "replay-legend-selected"),
        (TimelineLegendMarker.Divergence, "replay-legend-divergent")
    ];

    /// <summary>
    ///     How long the viewer keeps drawing after a scrub seek. A longer seek shows up as busy before then, and the
    ///     busy state keeps the viewer drawing.
    /// </summary>
    private readonly static TimeSpan ScrubSeekRenderDuration = TimeSpan.FromSeconds(1);

    private readonly TimelineOperationIndex _operationIndex = new();

    private bool _keepTimelinePlayheadCentered = true;
    private bool _showBranchHistory;
    private bool _showTimelinePanel = true;
    private bool _simulateWhileScrubbing = true;
    private int _timelineStepMilliseconds = TimelineTiming.DefaultStepMilliseconds;
    private float _timelineVisibleSeconds = TimelineTiming.DefaultVisibleSeconds;
    private long _timelineVisibleTicks = TimelineTiming.MinimumVisibleTicks;

    private void RenderTimelinePanel()
    {
        if (!_showTimelinePanel)
            return;

        var viewport = ImGui.GetMainViewport();
        PrepareTimelineTabSelection();
        using var window = BeginPane(
            WorkspacePanels.Timeline,
            ref _showTimelinePanel,
            viewport.WorkPos + new Vector2(320, Math.Max(0, viewport.WorkSize.Y - 430)),
            new Vector2(900, 420));

        FinishTimelineTabSelection(window.IsVisible);
        if (!window.IsVisible || DrawPanePlaceholder() || _frame.Timeline is not { } timeline)
            return;

        _timelineVisibleSeconds = Math.Clamp(_timelineVisibleSeconds,
            TimelineTiming.MinimumVisibleSeconds(GetTickRate()), MaximumTimelineSeconds(timeline));
        UpdateTimelineWindow();
        if (_operationIndex.Update(timeline.Operations) && _document.TimelineOperation is { } operation &&
            _operationIndex.GetOrder(operation) == 0)
            _document.TimelineOperation = null;

        // Recentring after each seek would move the tick under a stationary pointer during a drag.
        if (_keepTimelinePlayheadCentered && _document.PendingScrubTick == null)
            CenterTimelinePlayhead(timeline);
        else
            _document.TimelineFirstTick = Math.Clamp(_document.TimelineFirstTick,
                checked((long)timeline.Start.Tick), checked((long)timeline.MaximumHeadTick));

        DrawTimelineError();
        var available = ImGui.GetContentRegionAvail();
        float font = ImGui.GetFontSize();
        float inspectorWidth = Math.Clamp(available.X * 0.24f, 26f * font, 32f * font);
        float trackWidth = available.X - inspectorWidth - ImGui.GetStyle().ItemSpacing.X;
        bool inspectorOpen = _document.TimelineInspectorOpen;
        bool beside = inspectorOpen && trackWidth >= 56f * font;
        if (beside)
        {
            if (ImGui.BeginChild("##timeline-controls", new Vector2(trackWidth, 0f)))
                DrawTimelineControls(timeline);

            ImGui.EndChild();
            ImGui.SameLine();
            if (ImGui.BeginChild("##timeline-inspector", Vector2.Zero, ImGuiChildFlags.Borders))
                DrawTimelineOperations(timeline);

            ImGui.EndChild();
        }
        else
        {
            DrawTimelineControls(timeline);
            if (inspectorOpen)
                DrawTimelineOperations(timeline);
        }

        if (inspectorOpen != _document.TimelineInspectorOpen)
            RequestNextFrame();
    }

    private float MaximumTimelineSeconds(WorkbenchTimelineFrame timeline)
    {
        return MathF.Max(TimelineTiming.DefaultVisibleSeconds, (float)GetTimelineTime(timeline.MaximumHeadTick));
    }

    private void DrawTimelineControls(WorkbenchTimelineFrame timeline)
    {
        DrawTimelineNavigation(timeline);
        DrawTimelineOverview(timeline);
        if (_showBranchHistory)
            DrawBranchHistoryTrack(timeline);
        else
            DrawTimelineTrack(timeline);

        if (_document.PendingScrubTick.HasValue && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            if (!_simulateWhileScrubbing)
                SeekTimelineTick((ulong)_document.PendingScrubTick.Value);

            _document.PendingScrubTick = null;
        }

        DrawTimelineOptions(timeline);
        DrawReplayDetails(timeline);
    }

    // Reserve the same digit width for the tick field, the head label and the end of the overview.
    private static (float Input, float Label) TimelineTickWidths(string label, long tick)
    {
        float measured = ButtonWidth(tick.ToString(CultureInfo.InvariantCulture));
        float input = Math.Max(6f * ImGui.GetFontSize(), measured);
        return (input, ImGui.CalcTextSize(label).X + input - measured);
    }

    private void DrawTimelineNavigation(WorkbenchTimelineFrame timeline)
    {
        var style = ImGui.GetStyle();
        float width = ImGui.GetContentRegionAvail().X;
        float gap = style.ItemSpacing.X;
        float frame = ImGui.GetFrameHeight();
        string tick = Locale.GetString("timeline-selected-tick");
        string head = Locale.GetString("timeline-head-tick", ("tick", timeline.Head.Tick));
        string branch = $"{Icons.GitBranch} {Locale.GetString("properties-branch")}";
        string readOnly = $"{Icons.Lock} {Locale.GetString("timeline-read-only")}";
        string live = Locale.GetString("timeline-live-recording");
        string mode = timeline.IsInspecting ? readOnly : live;
        float modeWidth = Math.Max(ImGui.CalcTextSize(readOnly).X, ImGui.CalcTextSize(live).X);
        var (tickWidth, headWidth) = TimelineTickWidths(head, checked((long)timeline.Head.Tick));
        float branchWidth = 7f * ImGui.GetFontSize();
        float branchGroup = ImGui.CalcTextSize(branch).X + branchWidth + modeWidth + gap * 2f;
        float positionGroup = ImGui.CalcTextSize(tick).X + tickWidth + headWidth + gap * 2f;
        float playWidth = Math.Max(ButtonWidth($"{Icons.Play} {Locale.GetString("timeline-play-button")}"),
            ButtonWidth($"{Icons.Pause} {Locale.GetString("common-pause")}"));
        float transport = frame * 4f + playWidth + gap * 4f;
        bool stacked = width < transport + gap * 2f + positionGroup + branchGroup;

        if (stacked)
            DrawBranchSelector(timeline, branch, branchWidth, mode);

        float space = width;
        if (!stacked)
            space -= branchGroup + gap;
        if (space >= transport + gap + positionGroup)
            space -= positionGroup + gap;

        DrawTimelineTransport(timeline, space, playWidth);
        if (FitsOnLine(positionGroup))
            ImGui.SameLine();

        ImGui.AlignTextToFramePadding();
        ImGuiExtensions.TextDisabledUnformatted(tick);
        if (FitsOnLine(tickWidth))
            ImGui.SameLine();

        long selectedTick = checked((long)timeline.Position.Tick);
        ImGui.SetNextItemWidth(tickWidth);
        ImGui.BeginDisabled(IsTimelineNavigationBlocked);
        if (InputTick("##timeline-selected-tick", ref selectedTick))
            SeekTimelineTick((ulong)Math.Clamp(
                selectedTick, checked((long)timeline.Start.Tick), checked((long)timeline.Head.Tick)));

        ImGui.EndDisabled();
        if (FitsOnLine(headWidth))
            ImGui.SameLine();

        ImGuiExtensions.TextDisabledUnformatted(head);
        if (!stacked)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + width - branchGroup);
            DrawBranchSelector(timeline, branch, branchWidth, mode);
        }
    }

    private void DrawBranchSelector(WorkbenchTimelineFrame timeline, string label, float width, string mode)
    {
        ImGui.AlignTextToFramePadding();
        ImGuiExtensions.TextDisabledUnformatted(label);
        if (FitsOnLine(width))
            ImGui.SameLine();

        string selectedName = GetSelectedBranch()?.Name ?? string.Empty;
        ImGui.BeginDisabled(IsTimelineNavigationBlocked);
        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo("##timeline-branch", selectedName))
        {
            IReadOnlyList<ReplayBranchInfo> branchList = timeline.Branches;
            float nameWidth = 0f;
            float forkWidth = 0f;
            foreach (var branch in branchList)
            {
                nameWidth = MathF.Max(nameWidth, ImGui.CalcTextSize(branch.Name).X);
                forkWidth = MathF.Max(forkWidth, ImGui.CalcTextSize(FormatForkTick(branch)).X);
            }

            float columnGap = ImGui.GetStyle().ItemSpacing.X * 3f;
            foreach (var branch in branchList)
            {
                float rowStartX = ImGui.GetCursorPosX();
                bool clicked = ImGui.Selectable($"{branch.Name}##branch-{branch.Id}", branch.IsSelected);

                if (branch.IsSelected)
                    ImGui.SetItemDefaultFocus();

                float forkX = rowStartX + nameWidth + columnGap;
                ImGui.SameLine(forkX);
                ImGuiExtensions.TextDisabledUnformatted(FormatForkTick(branch));
                ImGui.SameLine(forkX + forkWidth + columnGap);
                ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("timeline-head-tick", ("tick", branch.Head.Tick)));

                if (clicked)
                    SelectTimelineBranch(branch.Id);
            }

            ImGui.EndCombo();
        }

        ImGui.EndDisabled();
        if (ImGui.CalcTextSize(selectedName).X > width - ImGui.GetFrameHeight() - ImGui.GetStyle().FramePadding.X * 2f)
            ImGuiExtensions.ItemTooltip(selectedName);

        if (FitsOnLine(ImGui.CalcTextSize(mode).X))
            ImGui.SameLine();

        ImGuiExtensions.TextColoredUnformatted(timeline.IsInspecting ? ViewerTheme.PrimaryText : ViewerTheme.Running, mode);
    }

    private static string FormatForkTick(ReplayBranchInfo branch)
    {
        return Locale.GetString("timeline-fork-tick", ("tick", branch.Fork.Tick));
    }

    private void DrawTimelineTransport(WorkbenchTimelineFrame timeline, float space, float playWidth)
    {
        string start = Locale.GetString("timeline-start-button");
        string back = Locale.GetString("timeline-back-button");
        string forward = Locale.GetString("timeline-forward-button");
        string head = Locale.GetString("timeline-return-to-head-button");
        float size = ImGui.GetFrameHeight();
        float gap = ImGui.GetStyle().ItemSpacing.X;
        bool labels = ButtonWidth(start) + ButtonWidth(back) + ButtonWidth(forward) + ButtonWidth(head) +
                      4f * (Icons.Advance + ImGui.CalcTextSize(" ").X + gap) + playWidth <= space;

        bool TransportButton(string glyph, string text, string id)
        {
            return labels
                ? ImGui.Button($"{glyph} {text}##{id}")
                : ToolbarIconButton(glyph, id, text, size);
        }

        bool blocked = IsTimelineNavigationBlocked;
        ImGui.BeginDisabled(blocked || timeline.Position.Tick <= timeline.Start.Tick);
        if (TransportButton(Icons.SkipBack, start, "timeline-start"))
            SeekTimelineTick(timeline.Start.Tick);

        ImGui.SameLine();
        if (TransportButton(Icons.StepBack, back, "timeline-back"))
        {
            ulong step = (ulong)GetTimelineStepTicks();
            SeekTimelineTick(timeline.Position.Tick - Math.Min(step, timeline.Position.Tick - timeline.Start.Tick));
        }

        ImGui.EndDisabled();
        // A busy host shows Pause, so a long step can be stopped from here.
        bool paused = _frame.RunState == WorkbenchRunState.Paused;
        string play = paused
            ? $"{Icons.Play} {Locale.GetString("timeline-play-button")}"
            : $"{Icons.Pause} {Locale.GetString("common-pause")}";
        ImGui.SameLine();
        ImGui.BeginDisabled(paused && !CanStartPlayback);
        if (ImGui.Button($"{play}###timeline-play", new Vector2(playWidth, size)))
        {
            if (paused)
                RunHost();
            else
                PauseHost();
        }

        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(blocked || !timeline.IsInspecting && !IsPaused);
        if (TransportButton(Icons.StepForward, forward, "timeline-forward"))
            StepTimelineForward(GetTimelineStepTicks());

        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(blocked || !timeline.IsInspecting || timeline.IsImported && timeline.Position == timeline.Head);
        if (TransportButton(Icons.SkipForward, head, "timeline-head"))
            ReturnTimelineToHead();

        ImGui.EndDisabled();
    }

    private void DrawTimelineOptions(WorkbenchTimelineFrame timeline)
    {
        float font = ImGui.GetFontSize();
        float width = ImGui.GetContentRegionAvail().X;
        var style = ImGui.GetStyle();
        float gap = style.ItemSpacing.X;
        string center = Locale.GetString("timeline-keep-playhead-centered");
        string simulate = Locale.GetString("timeline-simulate-while-scrubbing");
        string history = Locale.GetString("timeline-show-branch-history");
        string view = $"{Icons.SlidersHorizontal} {Locale.GetString("view")}";
        string branch = Locale.GetString("timeline-branch-from-tick");
        string branches = Locale.GetString("timeline-branches");
        string window = Locale.GetString("timeline-visible-window");

        ImGui.SetNextItemWidth(font * 4f);
        ImGui.InputInt(Locale.GetString("timeline-step-milliseconds") + "##timeline-step", ref _timelineStepMilliseconds, 0, 0);
        _timelineStepMilliseconds = Math.Max(1, _timelineStepMilliseconds);
        ImGuiExtensions.QuestionTooltip(
            Locale.GetString("timeline-step-description", ("ticks", QuantityFormat.Ticks(GetTimelineStepTicks()))));

        float secondsWidth = font * 6.5f;
        if (FitsOnLine(ImGui.CalcTextSize(window).X + gap + secondsWidth))
            ImGui.SameLine();

        ImGui.AlignTextToFramePadding();
        ImGuiExtensions.TextDisabledUnformatted(window);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(secondsWidth);
        ImGui.SliderFloat("##timeline-visible-seconds", ref _timelineVisibleSeconds, TimelineTiming.MinimumVisibleSeconds(GetTickRate()),
            MaximumTimelineSeconds(timeline), "%.2f s", ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);

        float CheckWidth(string text) => ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize(text).X;
        int group = _operationIndex.FindGroup(timeline.Position.Tick);
        int count = group < 0 ? 0 : _operationIndex.GetCount(group);
        string operations = Locale.GetString("timeline-operations", ("count", count));
        float endWidth = _document.TimelineInspectorOpen ? 0f : ButtonWidth(operations) + gap;
        float branchWidth = ButtonWidth(branch) + ImGuiExtensions.QuestionTooltipWidth() + gap;
        if (timeline.CanContinueSelectedBranch)
            branchWidth += ButtonWidth(Locale.GetString("timeline-continue-branch")) + ImGuiExtensions.QuestionTooltipWidth() + gap;

        bool expanded = FitsOnLine(CheckWidth(center) + CheckWidth(simulate) + CheckWidth(history) +
            ImGuiExtensions.QuestionTooltipWidth() + gap * 3f + branchWidth + endWidth + ButtonWidth(view) + gap);

        bool column = width < font * 45f;
        bool inlineCenter = column || FitsOnLine(CheckWidth(center) + gap + ButtonWidth(view) + gap +
            ButtonWidth(branches) + gap + endWidth);
        if (inlineCenter)
        {
            if (FitsOnLine(CheckWidth(center)))
                ImGui.SameLine();

            ImGui.Checkbox(center, ref _keepTimelinePlayheadCentered);
        }

        if (expanded)
        {
            ImGui.SameLine();
            DrawScrubOptions(simulate, history);
        }

        bool inlineBranch = expanded || column || FitsOnLine(ButtonWidth(view) + gap + branchWidth + endWidth);
        if (!expanded || !_keepTimelinePlayheadCentered)
        {
            SameLineOrWrap(view, style);
            if (ImGui.Button(view))
                ImGui.OpenPopup("timeline-view");

            if (ImGui.BeginPopup("timeline-view"))
            {
                if (!inlineCenter)
                    ImGui.Checkbox(center, ref _keepTimelinePlayheadCentered);

                if (!_keepTimelinePlayheadCentered)
                {
                    ImGui.SetNextItemWidth(font * 9f);
                    if (InputTick(Locale.GetString("timeline-first-visible-tick"), ref _document.TimelineFirstTick))
                        _document.TimelineFirstTick = Math.Clamp(_document.TimelineFirstTick,
                            checked((long)timeline.Start.Tick), checked((long)timeline.MaximumHeadTick));
                }

                if (!expanded)
                    DrawScrubOptions(simulate, history, false);

                ImGui.EndPopup();
            }
        }

        if (inlineBranch)
        {
            if (FitsOnLine(branchWidth - gap))
                ImGui.SameLine();

            DrawTimelineBranchActions(timeline);
        }
        else
        {
            SameLineOrWrap(branches, style);
            if (ImGui.Button(branches))
                ImGui.OpenPopup("timeline-branches");

            if (ImGui.BeginPopup("timeline-branches"))
            {
                DrawTimelineBranchActions(timeline);
                ImGui.EndPopup();
            }
        }

        if (!_document.TimelineInspectorOpen)
        {
            SameLineOrWrap(operations, style);
            if (ImGui.Button(operations + "###timeline-operations"))
                _document.TimelineInspectorOpen = true;
        }
    }

    private void DrawScrubOptions(string simulate, string history, bool inline = true)
    {
        if (ImGui.Checkbox(simulate, ref _simulateWhileScrubbing))
            _document.PendingScrubTick = null;

        if (inline)
            ImGui.SameLine();

        ImGui.Checkbox(history, ref _showBranchHistory);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("timeline-show-branch-history-tooltip"));
    }

    private void DrawTimelineBranchActions(WorkbenchTimelineFrame timeline)
    {
        ImGui.BeginDisabled(IsTimelineNavigationBlocked);
        if (timeline.CanContinueSelectedBranch)
        {
            if (ImGui.Button(Locale.GetString("timeline-continue-branch")))
                ContinueTimelineBranch();

            ImGuiExtensions.QuestionTooltip(Locale.GetString("timeline-continue-branch-effect"));
            SameLineOrWrap(Locale.GetString("timeline-branch-from-tick"), ImGui.GetStyle());
        }

        if (ImGui.Button(Locale.GetString("timeline-branch-from-tick")))
            CreateTimelineBranch();

        ImGuiExtensions.QuestionTooltip(Locale.GetString("timeline-branch-from-tick-tooltip"));
        ImGui.EndDisabled();
    }

    private void DrawReplayDetails(WorkbenchTimelineFrame timeline)
    {
        string details = Locale.GetString("timeline-replay-details");
        float statusOffset = ImGui.GetTreeNodeToLabelSpacing() + ButtonWidth(details) + ImGui.GetStyle().ItemSpacing.X;
        float width = ImGui.GetContentRegionAvail().X;
        bool open = ImGui.CollapsingHeader(details + "###timeline-replay-details");
        string verification = timeline.IsVerified switch
        {
            true => Locale.GetString(open ? "timeline-replay-matches-reference-hash" : "timeline-verified"),
            false => $"{Icons.CircleX} {Locale.GetString("timeline-divergent")}",
            null => Locale.GetString(open ? "timeline-no-reference-hash-available" : "timeline-unverified")
        };
        if (statusOffset + ImGui.CalcTextSize(verification).X + ImGui.GetStyle().FramePadding.X <= width)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + statusOffset);
            ImGui.TextUnformatted(verification);
        }
        else
        {
            ImGui.Indent();
            ImGuiExtensions.TextWrappedUnformatted(verification);
            ImGui.Unindent();
        }

        if (timeline.IsVerified == false)
            ImGuiExtensions.Feedback(Locale.GetString("timeline-replay-does-not-match-reference-hash"), true);

        if (!open)
            return;

        ImGui.Indent();
        using (var table = ImGuiExtensions.BeginWrappedDefinitionTable("##timeline-positions"))
        {
            if (table.IsVisible)
            {
                if (GetSelectedBranch() is { } branch)
                    DrawTimelinePositionField(Locale.GetString("properties-fork"), branch.Fork);

                DrawTimelinePositionField(Locale.GetString("timeline-start"), timeline.Start);
                DrawTimelinePositionField(Locale.GetString("timeline-head"), timeline.Head);
                DrawTimelinePositionField(Locale.GetString("timeline-selected"), timeline.Position);
                if (timeline.LastReplay is { } replay)
                {
                    DrawTimelinePositionField(Locale.GetString("timeline-checkpoint"), replay.Checkpoint);
                    ImGuiExtensions.DefinitionRow(Locale.GetString("timeline-re-simulated"), QuantityFormat.Ticks(checked((long)replay.SimulatedTicks)));
                    ImGuiExtensions.DefinitionRow(Locale.GetString("timeline-elapsed"), QuantityFormat.Format(replay.Elapsed.TotalMilliseconds, "ms"));
                }
            }
        }

        DrawInitialSolverStages(timeline);
        ImGui.Unindent();
    }

    private static void DrawTimelinePositionField(string label, AtmosTimelinePosition position)
    {
        ImGuiExtensions.DefinitionRow(label, Locale.GetString("timeline-tick", ("tick", position.Tick)));
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("timeline-through-operation", ("sequence", position.OperationSequence)));
    }

    private void SelectTimelineOperation(AtmosWorldRecordedOperation operation)
    {
        _document.TimelineOperation = operation;
        _document.TimelineInspectorOpen = true;
    }

    private void DrawTimelineOperations(WorkbenchTimelineFrame timeline)
    {
        ulong tick = _document.TimelineOperation?.AfterTick ?? timeline.Position.Tick;
        int group = _operationIndex.FindGroup(tick);
        int count = group < 0 ? 0 : _operationIndex.GetCount(group);
        string heading = Locale.GetString("timeline-done-in-tick", ("tick", tick), ("count", count));
        ImGui.SetNextItemOpen(true);
        if (!ImGui.TreeNodeEx(heading + "###timeline-inspector-heading", ImGuiTreeNodeFlags.NoTreePushOnOpen))
        {
            _document.TimelineInspectorOpen = false;
            _document.TimelineOperation = null;
            return;
        }

        if (count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("timeline-no-external-operations-recorded"));
            return;
        }

        DrawTickOperationList(group, count);
        if (_document.TimelineOperation is not { } selected)
            return;

        ImGui.BeginDisabled(IsTimelineNavigationBlocked);
        if (ImGui.Button(Locale.GetString("timeline-inspect-after-operation")))
            SeekTimelinePosition(selected.Position);

        ImGui.EndDisabled();
        string recordedData = Locale.GetString("timeline-recorded-data");
        if (FitsOnLine(ButtonWidth(recordedData) + ImGui.GetTreeNodeToLabelSpacing()))
            ImGui.SameLine();

        if (ImGui.TreeNodeEx(recordedData, ImGuiTreeNodeFlags.NoTreePushOnOpen | ImGuiTreeNodeFlags.FramePadding))
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("timeline-operation-sequence", ("sequence", selected.Sequence)));
            ImGuiExtensions.TextWrappedUnformatted(selected.Operation.ToString());
        }

        if (selected.Operation is AtmosWorldSimulationOperation { Operation: SetVoxelMixtureOperation mixture })
            DrawRecordedMixture(mixture.Gases);

        if (selected.Operation is SetGasMixtureOperation pooled)
            DrawRecordedMixture(pooled.Gases);

        if (selected.Operation is SetAtmosWorldConfigOperation config)
            DrawRecordedConfiguration(config.Config);

        if (selected.Operation is SetAtmosWorldSolverLayoutOperation layout)
            DrawRecordedSolverLayout(layout.Stages);
    }

    /// <summary>
    ///     Draws the operations of one tick in a scrolling child that submits only the visible rows.
    /// </summary>
    /// <remarks>
    ///     Every row is one <see cref="ImGui.Selectable(string, bool)" /> line, so the row height is the text line
    ///     height plus the item spacing. The loop skips the hidden rows with a cursor jump and extends the scroll
    ///     extent with an empty item. The per-frame cost is the visible row count, not the operation count.
    /// </remarks>
    private void DrawTickOperationList(int group, int count)
    {
        const int maxVisibleRows = 8;
        float rowHeight = ImGui.GetTextLineHeightWithSpacing();
        var style = ImGui.GetStyle();
        float headerHeight = rowHeight + style.ItemSpacing.Y + 1f;
        float listHeight = headerHeight + Math.Min(count, maxVisibleRows) * rowHeight + 2f * style.ItemSpacing.Y;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(style.WindowPadding.X, style.ItemSpacing.Y));
        bool visibleList = ImGui.BeginChild("TickOperations##replay", new Vector2(0f, listHeight), ImGuiChildFlags.Borders);
        ImGui.PopStyleVar();
        if (!visibleList)
        {
            ImGui.EndChild();
            return;
        }

        string order = Locale.GetString("timeline-order");
        float operationColumn = ImGui.GetCursorPosX() + Math.Max(ImGui.CalcTextSize(order).X,
            ImGui.CalcTextSize(count.ToString(CultureInfo.InvariantCulture)).X) + 2f * style.ItemSpacing.X;
        ImGuiExtensions.TextDisabledUnformatted(order);
        ImGui.SameLine(operationColumn);
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("timeline-operation"));
        ImGui.Separator();
        float firstRowY = ImGui.GetCursorPosY();

        float scroll = ImGui.GetScrollY();
        float viewport = ImGui.GetWindowHeight();
        int first = Math.Clamp((int)MathF.Floor(scroll / rowHeight), 0, count - 1);
        int last = Math.Min(count, first + (int)MathF.Ceiling(viewport / rowHeight) + 2);
        ImGui.SetCursorPosY(firstRowY + first * rowHeight);
        for (int index = first; index < last; index++)
        {
            var operation = _operationIndex.GetOperation(group, index);
            ImGuiExtensions.TextDisabledUnformatted($"{index + 1}");
            ImGui.SameLine(operationColumn);
            string name = DescribeOperation(operation);
            string visible = ImGuiExtensions.Ellipsize(name, ImGui.GetContentRegionAvail().X);
            if (ImGui.Selectable(
                    $"{visible}##operation-{operation.Sequence}",
                    _document.TimelineOperation is { } current && current.Sequence == operation.Sequence))
            {
                SelectTimelineOperation(operation);
            }

            if (visible != name)
                ImGuiExtensions.ItemTooltip(name);
        }

        ImGui.SetCursorPosY(firstRowY + count * rowHeight);
        ImGui.Dummy(Vector2.Zero);
        ImGui.EndChild();
    }

    /// <summary>
    ///     Lists the recorded amount of each gas. A mixture operation records every channel of its pool page, so the
    ///     list skips zero amounts.
    /// </summary>
    private void DrawRecordedMixture(IReadOnlyList<AtmosGasAmount> gases)
    {
        if (!gases.Any(static gas => gas.Moles != 0f))
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("timeline-recorded-mixture-empty"));
            return;
        }

        using var table = ImGuiExtensions.BeginTable("RecordedMixture##replay", 2,
            ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchSame | ImGuiTableFlags.NoSavedSettings);
        if (!table.IsVisible)
            return;

        ImGui.TableSetupColumn(Locale.GetString("common-gas"));
        ImGui.TableSetupColumn(Locale.GetString("common-amount"));
        ImGui.TableHeadersRow();
        foreach (var gas in gases)
        {
            if (gas.Moles == 0f)
                continue;

            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.TextUnformatted(FormatGas(gas.GasId));
            ImGui.TableSetColumnIndex(1);
            ImGuiExtensions.TextRightAligned(QuantityFormat.Amount(gas.Moles));

            // The cell is rounded for reading; replay compares the exact recorded value.
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
                ImGuiExtensions.TooltipUnformatted(
                    Locale.GetString("timeline-recorded-amount", ("amount", FormatRecordedFloat(gas.Moles))));
        }
    }

    private static string DescribeOperation(AtmosWorldRecordedOperation operation)
    {
        return operation.Operation switch
        {
            SetAtmosWorldSolverLayoutOperation layout =>
                Locale.GetString("timeline-set-solver-layout", ("count", layout.Stages.Count)),
            CreateGasMixtureOperation create => Locale.GetString(
                "timeline-create-mixture",
                ("number", create.Slot + 1),
                ("volume", QuantityFormat.Format(create.Volume, "m³", 3)),
                ("temperature", QuantityFormat.Temperature(create.Temperature))),
            ReleaseGasMixtureOperation release =>
                Locale.GetString("timeline-release-mixture", ("number", release.Slot + 1)),
            SetGasMixtureVolumeOperation volume => Locale.GetString(
                "timeline-set-mixture-volume",
                ("number", volume.Slot + 1),
                ("volume", QuantityFormat.Format(volume.Volume, "m³", 3))),
            SetGasMixtureOperation set => Locale.GetString(
                "timeline-set-mixture",
                ("number", set.Slot + 1),
                ("amount", QuantityFormat.Amount(SumRecordedMoles(set.Gases))),
                ("temperature", QuantityFormat.Temperature(set.Temperature))),
            AtmosWorldSimulationOperation { Simulation.IsGasMixturePool: true, Operation: WriteChunkFieldOperation write } =>
                Locale.GetString("timeline-write-mixture-field", ("field", write.Key)),
            AtmosWorldSimulationOperation { Operation: CreateChunkOperation create } =>
                Locale.GetString("timeline-create-chunk", ("position", FormatChunkPosition(create.Position))),
            AtmosWorldSimulationOperation { Operation: RemoveChunkOperation remove } =>
                Locale.GetString("timeline-remove-chunk", ("position", FormatChunkPosition(remove.Position))),
            AtmosWorldSimulationOperation { Operation: SetChunkClassificationOperation set } =>
                Locale.GetString("timeline-classify-chunk", ("position", FormatChunkPosition(set.Position)),
                    ("classification", FormatRoomId(set.Classification))),
            AtmosWorldSimulationOperation nested => ConfigLabels.Humanize(nested.Operation.Code.ToString()),
            _ => ConfigLabels.Humanize(operation.Code.ToString())
        };
    }

    private static double SumRecordedMoles(IReadOnlyList<AtmosGasAmount> gases)
    {
        double total = 0d;
        foreach (var gas in gases)
            total += gas.Moles;

        return total;
    }

    /// <summary>
    ///     Lists the solver stages that the timeline started with, from its first checkpoint.
    /// </summary>
    private static void DrawInitialSolverStages(WorkbenchTimelineFrame timeline)
    {
        if (timeline.Checkpoints.Count == 0 || !ImGui.TreeNode(Locale.GetString("timeline-initial-solver-stages") + "##replay"))
            return;

        var rows = timeline.Checkpoints[0].Checkpoint.Solvers
            .Select(static solver => new SolverStageRow(
                solver.Name,
                solver.Enabled,
                solver.Kind == AtmosWorldSolverKind.Catalog
                    ? Locale.GetString("solver-kind-catalog")
                    : Locale.GetString("solver-kind-host")))
            .ToArray();

        DrawSolverStageTable("InitialSolvers##replay", rows);
        ImGui.TreePop();
    }

    /// <summary>
    ///     Lists the stage order that one recorded layout operation requested.
    /// </summary>
    private static void DrawRecordedSolverLayout(IReadOnlyList<AtmosWorldSolverLayoutEntry> stages)
    {
        if (!ImGui.TreeNode(Locale.GetString("timeline-requested-solver-layout") + "##replay"))
            return;

        var rows = stages.Select(static stage => new SolverStageRow(stage.Name, stage.Enabled)).ToArray();
        DrawSolverStageTable("RecordedLayout##replay", rows);
        ImGui.TreePop();
    }

    /// <summary>
    ///     Draws the numbered stage table. The Kind column appears when any row has a kind.
    /// </summary>
    private static void DrawSolverStageTable(string tableId, SolverStageRow[] rows)
    {
        bool showKind = rows.Any(static row => row.Kind != null);
        int enabledColumn = showKind ? 3 : 2;
        using var table = ImGuiExtensions.BeginTable(tableId, enabledColumn + 1, ReplayRecordTableFlags);
        if (!table.IsVisible)
            return;

        ImGui.TableSetupColumn(Locale.GetString("replay-stage-table-column-index"));
        ImGui.TableSetupColumn(Locale.GetString("replay-stage-table-column-stage"));
        if (showKind)
            ImGui.TableSetupColumn(Locale.GetString("replay-stage-table-column-kind"));

        ImGui.TableSetupColumn(Locale.GetString("replay-stage-table-column-enabled"));
        ImGui.TableHeadersRow();
        for (int i = 0; i < rows.Length; i++)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGuiExtensions.TextDisabledUnformatted((i + 1).ToString(CultureInfo.InvariantCulture));
            ImGui.TableSetColumnIndex(1);
            ImGui.TextUnformatted(rows[i].Name);
            if (showKind)
            {
                ImGui.TableSetColumnIndex(2);
                ImGui.TextUnformatted(rows[i].Kind ?? string.Empty);
            }

            ImGui.TableSetColumnIndex(enabledColumn);
            ImGui.TextUnformatted(rows[i].Enabled ? Locale.GetString("common-yes") : Locale.GetString("common-no"));
        }
    }

    private static void DrawRecordedConfiguration(AtmosConfigSnapshot snapshot)
    {
        if (!ImGui.TreeNode(Locale.GetString("replay-applied-configuration"))) return;

        var config = new AtmosConfig(snapshot);
        using (var configTable = ImGuiExtensions.BeginTable("RecordedConfig##replay", 3, ReplayRecordTableFlags))
        {
            if (configTable.IsVisible)
            {
                ImGui.TableSetupColumn(Locale.GetString("replay-configuration-column-setting"));
                ImGui.TableSetupColumn(Locale.GetString("replay-configuration-column-value"));
                ImGui.TableSetupColumn(Locale.GetString("replay-configuration-column-unit"));
                ImGui.TableHeadersRow();
                DrawRecordedMembers(ConfigLabels.AtmosKey, AtmosConfigEditor.GetAtmosConfigMembers(config));
                foreach (var configuration in AtmosConfigEditor.GetSolverConfigurations(config))
                    DrawRecordedMembers(configuration.Key, configuration.Members);
            }
        }

        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("replay-gas-registry"));
        if (config.GasRegistry.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("replay-no-gases-registered"));
        }
        else
        {
            DrawRecordedGases(config.GasRegistry);
            DrawRecordedGasComponents(config);
        }

        using (var solverTable = ImGuiExtensions.BeginDefinitionTable("RecordedSolvers##replay"))
        {
            if (solverTable.IsVisible)
            {
                if (snapshot.SolverConfigurations.Count == 0)
                    ImGuiExtensions.DefinitionRow(Locale.GetString("replay-solver-configurations"), Locale.GetString("common-none"));

                foreach (var solverConfiguration in snapshot.SolverConfigurations)
                    ImGuiExtensions.DefinitionRow(Locale.GetString("replay-solver-configuration"), solverConfiguration.Key);
            }
        }

        ImGui.TreePop();
    }

    /// <summary>
    ///     Draws one row for each member in the Setting, Value, and Unit columns. The Setting text is the section title
    ///     and the member label.
    /// </summary>
    private static void DrawRecordedMembers(string key, IReadOnlyList<WorkbenchStateMember> members)
    {
        string title = ConfigLabels.GetSectionTitle(ConfigLabelKind.Config, key);
        foreach (var member in members)
        {
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGui.TextUnformatted(title + ": " + ConfigLabels.GetLabel(ConfigLabelKind.Config, key, member));
            ImGui.TableSetColumnIndex(1);
            ImGuiExtensions.TextRightAligned(FormatRecordedMember(member));
            ImGui.TableSetColumnIndex(2);
            ImGuiExtensions.TextDisabledUnformatted(ConfigLabels.GetUnit(member) ?? string.Empty);
        }
    }

    private static void DrawRecordedGases(GasRegistry registry)
    {
        using var registryTable = ImGuiExtensions.BeginTable("RecordedGasRegistry##replay", 4, ReplayRecordTableFlags);
        if (!registryTable.IsVisible)
            return;

        ImGui.TableSetupColumn(Locale.GetString("replay-gas-column-id"));
        ImGui.TableSetupColumn(Locale.GetString("replay-gas-column-name"));
        ImGui.TableSetupColumn(Locale.GetString("replay-gas-column-heat-capacity"));
        ImGui.TableSetupColumn(Locale.GetString("replay-gas-column-liquid-id"));
        ImGui.TableHeadersRow();
        for (int id = 0; id < registry.Count; id++)
        {
            var gas = registry[id];
            ImGui.TableNextRow();
            ImGui.TableSetColumnIndex(0);
            ImGuiExtensions.TextRightAligned(id.ToString(CultureInfo.InvariantCulture));
            ImGui.TableSetColumnIndex(1);
            ImGui.TextUnformatted(gas.Name);
            ImGui.TableSetColumnIndex(2);
            ImGuiExtensions.TextRightAligned(FormatRecordedFloat(gas.MolarHeatCapacityAtConstantVolume));
            ImGui.TableSetColumnIndex(3);
            ImGuiExtensions.TextRightAligned(gas.LiquidId.ToString(CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    ///     Draws one row for each member of each component of each gas.
    /// </summary>
    private static void DrawRecordedGasComponents(AtmosConfig config)
    {
        using var componentTable = ImGuiExtensions.BeginTable("RecordedGasComponents##replay", 4, ReplayRecordTableFlags);
        if (!componentTable.IsVisible)
            return;

        ImGui.TableSetupColumn(Locale.GetString("replay-gas-column-id"));
        ImGui.TableSetupColumn(Locale.GetString("replay-configuration-column-setting"));
        ImGui.TableSetupColumn(Locale.GetString("replay-configuration-column-value"));
        ImGui.TableSetupColumn(Locale.GetString("replay-configuration-column-unit"));
        ImGui.TableHeadersRow();
        bool any = false;
        for (int id = 0; id < config.GasRegistry.Count; id++)
        {
            foreach (var component in AtmosConfigEditor.GetGasComponents(config, id))
            {
                string title = ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, component.Key);
                foreach (var member in component.Members)
                {
                    any = true;
                    ImGui.TableNextRow();
                    ImGui.TableSetColumnIndex(0);
                    ImGuiExtensions.TextRightAligned(id.ToString(CultureInfo.InvariantCulture));
                    ImGui.TableSetColumnIndex(1);
                    ImGui.TextUnformatted(title + ": " + ConfigLabels.GetLabel(ConfigLabelKind.GasComponent, component.Key, member));
                    ImGui.TableSetColumnIndex(2);
                    ImGuiExtensions.TextRightAligned(FormatRecordedMember(member));
                    ImGui.TableSetColumnIndex(3);
                    ImGuiExtensions.TextDisabledUnformatted(ConfigLabels.GetUnit(member) ?? string.Empty);
                }
            }
        }

        if (any)
            return;

        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(1);
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("replay-no-gas-components"));
    }

    // The member text is invariant and round-trips a float, so the text shows each mismatch.
    private static string FormatRecordedMember(WorkbenchStateMember member)
    {
        return member.ItemCount is { } count ? Locale.GetString("config-item-count", ("count", count)) : member.Text;
    }

    /// <summary>
    ///     Shortest text that parses back to the same float, for views of recorded state where rounding could hide a
    ///     mismatch.
    /// </summary>
    private static string FormatRecordedFloat(float value)
    {
        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private bool _timelineTrackDragStartedOnMarker;
    private readonly TimelineLegendEntry[] _timelineLegend = new TimelineLegendEntry[TimelineLegendEntries.Length];

    // A thick ImGui line can shift by one pixel as its length changes. A filled rectangle keeps the same pixel rows.
    private static void DrawTimelineBar(ImDrawListPtr draw, float left, float right, float centerY, float height, uint color)
    {
        float rows = Math.Max(1f, MathF.Round(height));
        float top = MathF.Round(centerY) - MathF.Floor(rows * 0.5f);
        draw.AddRectFilled(new Vector2(left, top), new Vector2(right, top + rows), color);
    }

    private void DrawTimelineTrack(WorkbenchTimelineFrame timeline)
    {
        var origin = ImGui.GetCursorScreenPos();
        var available = ImGui.GetContentRegionAvail();
        float width = Math.Max(1f, available.X);
        float left = origin.X + 8f;
        float right = MathF.Max(left + 1f, origin.X + width - 8f);
        float plotWidth = right - left;
        float lineHeight = ImGui.GetTextLineHeight();
        string title = Locale.GetString("replay-timeline-axis-title");
        var legend = GetTimelineLegend(true, timeline.IsVerified == false);
        float headerHeight = GetTimelineHeaderHeight(title, legend, plotWidth, lineHeight);
        float axisHeight = lineHeight * 2f + 8f;
        float bodyAvailable = available.Y - headerHeight - axisHeight - 2f * ImGui.GetFrameHeightWithSpacing();
        float plotHeight = Math.Clamp(bodyAvailable, 22f, 36f);
        float markerTop = origin.Y + headerHeight;
        float plotBottom = markerTop + plotHeight;
        float height = headerHeight + plotHeight + axisHeight;
        var draw = ImGui.GetWindowDrawList();
        uint recessedSurface = ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface);
        uint structuralLine = ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine);
        uint secondaryText = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        uint primaryText = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        uint checkpointColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayCheckpoint);
        uint divergenceColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayDivergence);
        ImGui.InvisibleButton("##timeline-track", new Vector2(width, height));
        bool hovered = ImGui.IsItemHovered();
        var mouse = ImGui.GetMousePos();
        bool clicked = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        draw.PushClipRect(origin, origin + new Vector2(width, height), true);
        draw.AddRectFilled(origin, origin + new Vector2(width, height), recessedSurface);
        draw.AddRect(origin, origin + new Vector2(width, height), structuralLine);

        float Map(double tick)
        {
            return left + (float)((tick - _document.TimelineFirstTick) / _timelineVisibleTicks * plotWidth);
        }

        DrawTimelineHeader(draw, title, legend, left, right, origin.Y + 4f, lineHeight, secondaryText);
        DrawTimelineAxis(draw, left, plotWidth, markerTop, plotBottom, lineHeight, structuralLine, secondaryText);
        double lastVisibleTick = (double)_document.TimelineFirstTick + _timelineVisibleTicks;

        draw.AddLine(new Vector2(left, plotBottom), new Vector2(right, plotBottom), structuralLine);

        if (timeline.Head.Tick >= (double)_document.TimelineFirstTick && timeline.Start.Tick <= lastVisibleTick)
        {
            float restorableStart = Math.Clamp(Map(timeline.Start.Tick), left, right);
            float restorableEnd = Math.Clamp(Map(timeline.Head.Tick), left, right);
            if (restorableEnd - restorableStart < 4f)
            {
                float center = (restorableStart + restorableEnd) * 0.5f;
                restorableStart = Math.Max(left, center - 2f);
                restorableEnd = Math.Min(right, center + 2f);
            }

            DrawTimelineBar(draw, restorableStart, restorableEnd, plotBottom, 4f, checkpointColor);

            if (hovered &&
                mouse.X >= restorableStart &&
                mouse.X <= restorableEnd &&
                MathF.Abs(mouse.Y - plotBottom) <= 3f)
            {
                ImGuiExtensions.TooltipUnformatted(
                    Locale.GetString(
                        "replay-restorable-tick-range-tooltip",
                        ("startTick", timeline.Start.Tick),
                        ("endTick", timeline.Head.Tick)));
            }
        }

        float checkpointHeight = MathF.Min(12f, plotHeight * 0.4f);
        float operationTop = markerTop + MathF.Min(12f, checkpointHeight + 2f);
        float cursor = Map(_document.PendingScrubTick ?? (double)timeline.Position.Tick);
        if (cursor >= left && cursor <= right)
        {
            draw.AddLine(new Vector2(cursor, markerTop), new Vector2(cursor, plotBottom), primaryText, 2f);
        }

        int hoveredOperationGroup = DrawTimelineOperationMarkers(
            draw, left, plotWidth, operationTop, plotBottom - 3f, hovered);

        AtmosWorldReplayVerificationPoint? hoveredCheckpoint = null;
        float checkpointDistance = float.PositiveInfinity;
        foreach (var point in timeline.Checkpoints)
        {
            float x = Map(point.Checkpoint.Position.Tick);
            if (x < left || x > right) continue;

            bool divergent = timeline.Position == point.Hash.Position && timeline.IsVerified == false;
            float halfWidth = divergent ? checkpointHeight * 0.5f : 5f;
            if (divergent)
            {
                DrawDivergenceMarker(draw, new Vector2(x, markerTop + halfWidth), halfWidth, divergenceColor);
            }
            else
            {
                draw.AddTriangleFilled(
                    new Vector2(x - halfWidth, markerTop),
                    new Vector2(x + halfWidth, markerTop),
                    new Vector2(x, markerTop + checkpointHeight),
                    checkpointColor);
            }

            float distance = MathF.Abs(mouse.X - x);
            if (hovered && distance <= halfWidth && distance < checkpointDistance &&
                mouse.Y >= markerTop && mouse.Y < operationTop)
            {
                hoveredCheckpoint = point;
                checkpointDistance = distance;
            }
        }

        if (clicked)
            _timelineTrackDragStartedOnMarker = hoveredCheckpoint != null || hoveredOperationGroup >= 0;

        if (hoveredCheckpoint is { } checkpoint)
        {
            string tooltip = Locale.GetString(
                "replay-checkpoint-tooltip",
                ("tick", checkpoint.Hash.Position.Tick),
                ("operationSequence", checkpoint.Hash.Position.OperationSequence),
                ("digest", checkpoint.Hash.Digest.ToString("x16", CultureInfo.InvariantCulture)));

            if (timeline.Position == checkpoint.Hash.Position && timeline.IsVerified == false)
                tooltip += "\n" + Locale.GetString("replay-divergent-checkpoint-tooltip");

            ImGuiExtensions.TooltipUnformatted(tooltip);
            if (clicked && !IsTimelineNavigationBlocked)
                SeekTimelinePosition(checkpoint.Hash.Position);
        }
        else if (hoveredOperationGroup >= 0)
        {
            InspectTimelineOperationMarker(hoveredOperationGroup, clicked);
        }

        if (!_timelineTrackDragStartedOnMarker && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            // Pause once when the drag starts, so playback does not move the playhead under the pointer.
            if (_document.PendingScrubTick == null && !IsPaused)
                PauseHost();

            ScrubTimelineTo(GetScrubTick(timeline, left, plotWidth));
        }
        else if (clicked && !_timelineTrackDragStartedOnMarker && mouse.Y >= markerTop)
        {
            ScrubTimelineTo(GetScrubTick(timeline, left, plotWidth));
        }

        draw.PopClipRect();
    }

    private void DrawBranchHistoryTrack(WorkbenchTimelineFrame timeline)
    {
        IReadOnlyList<ReplayBranchInfo> branches = timeline.Branches;
        float lineHeight = ImGui.GetTextLineHeight();
        float rowHeight = MathF.Max(28f, lineHeight + 12f);
        float axisHeight = lineHeight * 2f + 8f;
        var available = ImGui.GetContentRegionAvail();
        var style = ImGui.GetStyle();
        string title = Locale.GetString("replay-timeline-axis-title");
        var legend = GetTimelineLegend(false, timeline.IsVerified == false);
        float labelWidth = MathF.Min(Math.Clamp(available.X * 0.22f, 76f, 170f), available.X * 0.4f);
        float estimatedGraphWidth = available.X - labelWidth - 2f * style.WindowPadding.X - style.ScrollbarSize - 8f;
        float headerHeight = GetTimelineHeaderHeight(title, legend, estimatedGraphWidth, lineHeight);
        float contentHeight = headerHeight + branches.Count * rowHeight + axisHeight;
        float childChrome = 2f * style.WindowPadding.Y + 2f;
        float childHeight = MathF.Min(contentHeight + childChrome, MathF.Max(
            headerHeight + Math.Min(branches.Count, 2) * rowHeight + childChrome,
            MathF.Min(230f, available.Y - 2f * ImGui.GetFrameHeightWithSpacing())));
        ImGui.BeginChild(
            "BranchHistoryScroll##replay",
            new Vector2(0f, childHeight),
            ImGuiChildFlags.Borders);

        var origin = ImGui.GetCursorScreenPos();
        float width = Math.Max(1f, ImGui.GetContentRegionAvail().X);
        float graphLeft = origin.X + labelWidth;
        float graphWidth = Math.Max(1f, width - labelWidth - 6f);
        var draw = ImGui.GetWindowDrawList();
        uint recessedSurface = ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface);
        uint structuralLine = ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine);
        uint secondaryText = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        uint primaryText = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        uint selectionHighlight = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SelectionHighlight);
        uint checkpointColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayCheckpoint);
        uint divergenceColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayDivergence);
        headerHeight = GetTimelineHeaderHeight(title, legend, graphWidth, lineHeight);
        contentHeight = headerHeight + branches.Count * rowHeight + axisHeight;
        ImGui.InvisibleButton("##branch-history-track", new Vector2(width, contentHeight));
        bool hovered = ImGui.IsItemHovered();
        draw.AddRectFilled(origin, origin + new Vector2(width, contentHeight), recessedSurface);

        float Map(double tick)
        {
            return graphLeft + (float)((tick - _document.TimelineFirstTick) / _timelineVisibleTicks * graphWidth);
        }

        draw.PushClipRect(origin, new Vector2(graphLeft - 4f, origin.Y + headerHeight), true);
        draw.AddText(origin + new Vector2(6f, 4f), secondaryText, Locale.GetString("replay-session-branches-title"));
        draw.PopClipRect();
        DrawTimelineHeader(draw, title, legend, graphLeft, graphLeft + graphWidth, origin.Y + 4f, lineHeight, secondaryText);

        double lastVisibleTick = (double)_document.TimelineFirstTick + _timelineVisibleTicks;
        float graphBottom = origin.Y + headerHeight + branches.Count * rowHeight;
        DrawTimelineAxis(draw, graphLeft, graphWidth, origin.Y + headerHeight, graphBottom, lineHeight, structuralLine, secondaryText);
        draw.AddLine(new Vector2(graphLeft, graphBottom), new Vector2(graphLeft + graphWidth, graphBottom), structuralLine);

        var rowById = new Dictionary<int, int>();
        for (int index = 0; index < branches.Count; index++)
            rowById.Add(branches[index].Id, index);

        float selectedY = 0f;
        for (int index = 0; index < branches.Count; index++)
        {
            var branch = branches[index];
            float y = origin.Y + headerHeight + rowHeight * index + rowHeight * 0.5f;

            // The selected label sits on the recessed surface, so it uses primary text and leaves the selection
            // colour to the lane.
            uint labelColor = branch.IsSelected ? primaryText : secondaryText;
            uint laneColor = branch.IsSelected ? selectionHighlight : secondaryText;
            string branchLabel = branch.IsSelected ? $"> {branch.Name}" : $"  {branch.Name}";
            draw.PushClipRect(origin, new Vector2(graphLeft - 4f, graphBottom), true);
            draw.AddText(new Vector2(origin.X + 6f, y - lineHeight * 0.5f), labelColor, branchLabel);
            draw.PopClipRect();

            float startX = Math.Clamp(Map(branch.Fork.Tick), graphLeft, graphLeft + graphWidth);
            float headX = Math.Clamp(Map(branch.Head.Tick), graphLeft, graphLeft + graphWidth);
            if (branch.Head.Tick >= (ulong)_document.TimelineFirstTick && branch.Fork.Tick <= lastVisibleTick)
                DrawTimelineBar(draw, startX, headX, y, branch.IsSelected ? 4f : 2f, laneColor);

            bool forkVisible = branch.Fork.Tick >= (ulong)_document.TimelineFirstTick && branch.Fork.Tick <= lastVisibleTick;
            if (forkVisible &&
                branch.ParentId is { } parentId &&
                rowById.TryGetValue(parentId, out int parentIndex))
            {
                float parentY = origin.Y + headerHeight + rowHeight * parentIndex + rowHeight * 0.5f;
                draw.AddLine(new Vector2(startX, parentY), new Vector2(startX, y), laneColor, 1.5f);
                draw.AddCircleFilled(new Vector2(startX, y), 4f, laneColor);
            }

            if (branch.Head.Tick >= (ulong)_document.TimelineFirstTick && branch.Head.Tick <= lastVisibleTick)
            {
                draw.AddRectFilled(
                    new Vector2(headX - 4f, y - 4f),
                    new Vector2(headX + 4f, y + 4f),
                    laneColor);
            }

            if (branch.IsSelected)
                selectedY = y;
        }

        foreach (var point in timeline.Checkpoints)
        {
            float x = Map(point.Checkpoint.Position.Tick);
            if (x < graphLeft || x > graphLeft + graphWidth)
                continue;

            if (timeline.Position == point.Hash.Position && timeline.IsVerified == false)
            {
                DrawDivergenceMarker(draw, new Vector2(x, selectedY - 6f), 5f, divergenceColor);
                continue;
            }

            draw.AddTriangleFilled(
                new Vector2(x - 4f, selectedY - 10f),
                new Vector2(x + 4f, selectedY - 10f),
                new Vector2(x, selectedY - 2f),
                checkpointColor);
        }

        float playheadX = Map(_document.PendingScrubTick ?? (double)timeline.Position.Tick);
        if (playheadX >= graphLeft && playheadX <= graphLeft + graphWidth)
        {
            draw.AddLine(
                new Vector2(playheadX, selectedY - rowHeight * 0.45f),
                new Vector2(playheadX, selectedY + rowHeight * 0.45f),
                primaryText,
                2f);
        }

        int hoveredOperationGroup = DrawTimelineOperationMarkers(
            draw, graphLeft, graphWidth, selectedY, selectedY + 10f, hovered);
        bool clicked = hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        if (clicked)
            _timelineTrackDragStartedOnMarker = hoveredOperationGroup >= 0;

        if (hoveredOperationGroup >= 0)
        {
            InspectTimelineOperationMarker(hoveredOperationGroup, clicked);
        }
        else if (hovered)
        {
            var mouse = ImGui.GetMousePos();
            int hoveredRow = (int)((mouse.Y - origin.Y - headerHeight) / rowHeight);
            if (mouse.Y >= origin.Y + headerHeight && (uint)hoveredRow < (uint)branches.Count)
            {
                var hoveredBranch = branches[hoveredRow];
                ImGuiExtensions.TooltipUnformatted(
                    Locale.GetString(
                        "replay-branch-history-tooltip",
                        ("name", hoveredBranch.Name),
                        ("forkTick", hoveredBranch.Fork.Tick),
                        ("headTick", hoveredBranch.Head.Tick)) +
                    (hoveredBranch.IsSelected
                        ? string.Empty
                        : "\n" + Locale.GetString("replay-inspect-branch-tooltip")));

                if (!IsPipelineInteractionBlocked && mouse.X >= graphLeft && clicked)
                {
                    long tick = GetBranchHistoryTick(hoveredBranch, mouse.X, graphLeft, graphWidth);
                    if (hoveredBranch.IsSelected)
                        ScrubTimelineTo(tick);
                    else
                        SelectTimelineBranch(hoveredBranch.Id, (ulong)tick);
                }
                else if (hoveredBranch.IsSelected &&
                         !_timelineTrackDragStartedOnMarker &&
                         mouse.X >= graphLeft &&
                         ImGui.IsItemActive() &&
                         ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                {
                    ScrubTimelineTo(GetBranchHistoryTick(hoveredBranch, mouse.X, graphLeft, graphWidth));
                }
            }
        }

        ImGui.EndChild();
    }

    private int DrawTimelineOperationMarkers(
        ImDrawListPtr draw,
        float left,
        float width,
        float top,
        float bottom,
        bool hovered)
    {
        uint color = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayOperation);
        var mouse = ImGui.GetMousePos();
        bool pointerInBand = hovered && mouse.Y >= top && mouse.Y <= bottom;
        int hoveredGroup = -1;
        float nearestDistance = 4f;
        float? selectedX = null;
        ulong? selectedTick = _document.TimelineOperation?.AfterTick;
        ulong firstTick = (ulong)_document.TimelineFirstTick;
        ulong endTick = firstTick + (ulong)_timelineVisibleTicks;
        int lastColumn = int.MinValue;
        for (int group = _operationIndex.LowerBound(firstTick); group < _operationIndex.TickCount; group++)
        {
            ulong tick = _operationIndex.GetTick(group);
            if (tick >= endTick)
                break;

            float x = left + (float)((tick - firstTick + 0.5d) / _timelineVisibleTicks * width);
            bool selected = selectedTick == tick;
            if (selected)
                selectedX = x;

            int column = (int)MathF.Floor(x);
            if (column == lastColumn && !selected)
                continue;

            lastColumn = column;
            draw.AddLine(new Vector2(x, top), new Vector2(x, bottom), color, _operationIndex.GetCount(group) > 1 ? 3f : 2f);

            float distance = MathF.Abs(mouse.X - x);
            if (pointerInBand && (distance < nearestDistance || selected && distance == nearestDistance))
            {
                hoveredGroup = group;
                nearestDistance = distance;
            }
        }

        if (selectedX is { } markerX)
        {
            uint selection = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SelectionHighlight);
            draw.AddRectFilled(new Vector2(markerX - 4f, top), new Vector2(markerX + 4f, bottom), selection);
            draw.AddLine(new Vector2(markerX, top), new Vector2(markerX, bottom), color, 3f);
        }

        return hoveredGroup;
    }

    private void InspectTimelineOperationMarker(int group, bool clicked)
    {
        var first = _operationIndex.GetFirstOperation(group);
        int count = _operationIndex.GetCount(group);
        ImGuiExtensions.TooltipUnformatted(
            count == 1
                ? Locale.GetString("replay-single-operation-tooltip", ("code", first.Code), ("tick", first.AfterTick))
                : Locale.GetString("replay-multiple-operations-tooltip", ("count", count), ("tick", first.AfterTick)));

        if (clicked)
            SelectTimelineOperation(first);
    }

    private void DrawTimelineAxis(
        ImDrawListPtr draw,
        float left,
        float width,
        float top,
        float bottom,
        float lineHeight,
        uint gridColor,
        uint labelColor)
    {
        ulong firstVisibleTick = (ulong)_document.TimelineFirstTick;
        ulong lastVisibleTick = firstVisibleTick + (ulong)_timelineVisibleTicks;
        int tickRate = GetTickRate();
        float sampleWidth = MathF.Max(
            ImGui.CalcTextSize(lastVisibleTick.ToString(CultureInfo.InvariantCulture)).X,
            ImGui.CalcTextSize(QuantityFormat.Format(lastVisibleTick / (double)tickRate, "s")).X);
        float labelGap = lineHeight;
        float majorSpacing = MathF.Max(sampleWidth + labelGap, lineHeight * 6f);
        ulong majorStep = (ulong)TimelineTiming.MajorTickStep(_timelineVisibleTicks, width, majorSpacing, tickRate);
        ulong minorStep = majorStep % 5 == 0 ? majorStep / 5 : majorStep % 2 == 0 ? majorStep / 2 : majorStep;
        float minimumMinorSpacing = lineHeight * 0.6f;
        if (minorStep != majorStep && minorStep / (double)_timelineVisibleTicks * width >= minimumMinorSpacing)
        {
            ulong minorStart = firstVisibleTick + (minorStep - firstVisibleTick % minorStep) % minorStep;
            for (ulong tick = minorStart; tick <= lastVisibleTick; tick += minorStep)
            {
                if (tick % majorStep == 0)
                    continue;

                float x = left + (float)((tick - firstVisibleTick) / (double)_timelineVisibleTicks * width);
                draw.AddLine(new Vector2(x, bottom - 4f), new Vector2(x, bottom), gridColor);
            }
        }

        int decimals = Math.Max(2, (int)Math.Ceiling(Math.Log10(tickRate / (double)majorStep)));
        ulong majorStart = firstVisibleTick + (majorStep - firstVisibleTick % majorStep) % majorStep;
        if (majorStart > lastVisibleTick)
            majorStart = firstVisibleTick + (ulong)_timelineVisibleTicks / 2;

        float previousLabelRight = left - labelGap;
        for (ulong tick = majorStart; tick <= lastVisibleTick; tick += majorStep)
        {
            float x = left + (float)((tick - firstVisibleTick) / (double)_timelineVisibleTicks * width);
            draw.AddLine(new Vector2(x, top), new Vector2(x, bottom), gridColor);
            string tickLabel = tick.ToString(CultureInfo.InvariantCulture);
            string timeLabel = QuantityFormat.Format(tick / (double)tickRate, "s", decimals);
            float timeWidth = ImGui.CalcTextSize(timeLabel).X;
            float tickWidth = ImGui.CalcTextSize(tickLabel).X;
            float labelWidth = MathF.Max(timeWidth, tickWidth);
            if (labelWidth > width)
                continue;

            float labelLeft = Math.Clamp(x - labelWidth * 0.5f, left, left + width - labelWidth);
            if (labelLeft < previousLabelRight + labelGap)
                continue;

            float center = labelLeft + labelWidth * 0.5f;
            draw.AddText(new Vector2(center - timeWidth * 0.5f, bottom + 4f), labelColor, timeLabel);
            draw.AddText(new Vector2(center - tickWidth * 0.5f, bottom + 4f + lineHeight), labelColor, tickLabel);
            previousLabelRight = labelLeft + labelWidth;
        }
    }

    private const float TimelineLegendSwatchWidth = 12f;
    private const float TimelineLegendSwatchGap = 4f;
    private const float TimelineLegendEntryGap = 12f;

    private readonly record struct TimelineLegendEntry(TimelineLegendMarker Marker, string Label, float Width);

    private ReadOnlySpan<TimelineLegendEntry> GetTimelineLegend(bool showRestorable, bool showDivergence)
    {
        int count = 0;
        foreach (var (marker, labelKey) in TimelineLegendEntries)
        {
            if (marker == TimelineLegendMarker.Restorable && !showRestorable ||
                marker == TimelineLegendMarker.Divergence && !showDivergence)
            {
                continue;
            }

            string label = Locale.GetString(labelKey);
            float width = TimelineLegendSwatchWidth + TimelineLegendSwatchGap + ImGui.CalcTextSize(label).X;
            _timelineLegend[count++] = new TimelineLegendEntry(marker, label, width);
        }

        return _timelineLegend.AsSpan(0, count);
    }

    private static float GetTimelineLegendWidth(ReadOnlySpan<TimelineLegendEntry> legend)
    {
        float width = (legend.Length - 1) * TimelineLegendEntryGap;
        foreach (var entry in legend)
            width += entry.Width;

        return width;
    }

    private static int GetTimelineLegendColumns(ReadOnlySpan<TimelineLegendEntry> legend, float width)
    {
        float maxWidth = 0f;
        foreach (var entry in legend)
            maxWidth = MathF.Max(maxWidth, entry.Width);

        float columnWidth = maxWidth + TimelineLegendEntryGap;
        return Math.Clamp((int)((width + TimelineLegendEntryGap) / columnWidth), 1, legend.Length);
    }

    private static float GetTimelineHeaderHeight(
        string title,
        ReadOnlySpan<TimelineLegendEntry> legend,
        float width,
        float lineHeight)
    {
        if (ImGui.CalcTextSize(title).X + TimelineLegendEntryGap + GetTimelineLegendWidth(legend) <= width)
            return lineHeight + 8f;

        int columns = GetTimelineLegendColumns(legend, width);
        int rows = (legend.Length + columns - 1) / columns;
        return lineHeight + 8f + rows * (lineHeight + 3f);
    }

    private static void DrawTimelineHeader(
        ImDrawListPtr draw,
        string title,
        ReadOnlySpan<TimelineLegendEntry> legend,
        float left,
        float right,
        float top,
        float lineHeight,
        uint labelColor)
    {
        float available = right - left;
        draw.AddText(new Vector2(left, top), labelColor, title);
        float legendWidth = GetTimelineLegendWidth(legend);
        bool inline = ImGui.CalcTextSize(title).X + TimelineLegendEntryGap + legendWidth <= available;
        int columns = inline ? legend.Length : GetTimelineLegendColumns(legend, available);
        var swatchSize = new Vector2(TimelineLegendSwatchWidth, lineHeight);
        float x = inline ? right - legendWidth : left;
        float y = inline ? top : top + lineHeight + 3f;
        for (int index = 0; index < legend.Length; index++)
        {
            if (!inline)
            {
                x = left + index % columns * (available + TimelineLegendEntryGap) / columns;
                y = top + (index / columns + 1) * (lineHeight + 3f);
            }

            var entry = legend[index];
            DrawTimelineLegendSwatch(draw, entry.Marker, new Vector2(x, y), swatchSize);
            draw.AddText(new Vector2(x + TimelineLegendSwatchWidth + TimelineLegendSwatchGap, y), labelColor, entry.Label);
            x += entry.Width + TimelineLegendEntryGap;
        }
    }

    private static void DrawTimelineLegendSwatch(
        ImDrawListPtr draw,
        TimelineLegendMarker marker,
        Vector2 min,
        Vector2 size)
    {
        var center = min + size * 0.5f;
        float halfHeight = size.Y * 0.45f;
        switch (marker)
        {
            case TimelineLegendMarker.Checkpoint:
                draw.AddTriangleFilled(
                    new Vector2(center.X - 5f, center.Y - halfHeight),
                    new Vector2(center.X + 5f, center.Y - halfHeight),
                    new Vector2(center.X, center.Y + halfHeight),
                    ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayCheckpoint));

                break;
            case TimelineLegendMarker.Operation:
                draw.AddLine(
                    new Vector2(center.X, center.Y - halfHeight),
                    new Vector2(center.X, center.Y + halfHeight),
                    ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayOperation),
                    2f);

                break;
            case TimelineLegendMarker.Restorable:
                draw.AddRectFilled(
                    new Vector2(min.X, center.Y - 2f),
                    new Vector2(min.X + size.X, center.Y + 2f),
                    ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayCheckpoint));

                break;
            case TimelineLegendMarker.Playhead:
                draw.AddLine(
                    new Vector2(center.X, min.Y),
                    new Vector2(center.X, min.Y + size.Y),
                    ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText),
                    2f);

                break;
            case TimelineLegendMarker.Divergence:
                DrawDivergenceMarker(
                    draw,
                    center,
                    MathF.Min(6f, halfHeight),
                    ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayDivergence));

                break;
        }
    }

    /// <summary>
    ///     Outlined diamond drawn in place of the checkpoint triangle when the replay fails that checkpoint's reference
    ///     hash, so divergence reads by shape as well as colour.
    /// </summary>
    private static void DrawDivergenceMarker(ImDrawListPtr draw, Vector2 center, float radius, uint color)
    {
        draw.AddQuad(
            new Vector2(center.X, center.Y - radius),
            new Vector2(center.X + radius, center.Y),
            new Vector2(center.X, center.Y + radius),
            new Vector2(center.X - radius, center.Y),
            color,
            2f);
    }

    private long GetBranchHistoryTick(
        ReplayBranchInfo branch,
        float mouseX,
        float graphLeft,
        float graphWidth)
    {
        return Math.Clamp(
            (long)Math.Round(
                _document.TimelineFirstTick +
                (mouseX - graphLeft) / (double)graphWidth * _timelineVisibleTicks),
            checked((long)branch.Fork.Tick),
            checked((long)branch.Head.Tick));
    }

    private long GetScrubTick(WorkbenchTimelineFrame timeline, float trackOriginX, float trackWidth)
    {
        return Math.Clamp(
            (long)Math.Round(
                _document.TimelineFirstTick +
                (ImGui.GetMousePos().X - trackOriginX) / (double)trackWidth * _timelineVisibleTicks),
            checked((long)timeline.Start.Tick),
            checked((long)timeline.Head.Tick));
    }

    private void CenterTimelinePlayhead(WorkbenchTimelineFrame timeline)
    {
        long playheadTick = checked((long)timeline.Position.Tick);
        _document.TimelineFirstTick = Math.Max(
            checked((long)timeline.Start.Tick),
            playheadTick - _timelineVisibleTicks / 2);
    }

    private void ScrubTimelineTo(long tick)
    {
        if (IsPipelineInteractionBlocked)
            return;

        bool changed = _document.PendingScrubTick != tick;
        _document.PendingScrubTick = tick;

        if (_simulateWhileScrubbing && changed)
        {
            // Only the newest target survives while a seek runs, so a slow seek never queues up behind the pointer.
            // The host cannot wake the window, so keep drawing until the seek has had time to show up as busy.
            _host.SeekLatest((ulong)tick);
            RequestRenderingFor(ScrubSeekRenderDuration);
        }
    }

    private static bool InputTick(string label, ref long tick)
    {
        string text = tick.ToString(CultureInfo.InvariantCulture);
        if (!ImGui.InputText(label, ref text, 20, ImGuiInputTextFlags.CharsDecimal |
            ImGuiInputTextFlags.AutoSelectAll | ImGuiInputTextFlags.EnterReturnsTrue) ||
            !long.TryParse(text, CultureInfo.InvariantCulture, out long value))
            return false;

        tick = value;
        return true;
    }

    private void CreateTimelineBranch()
    {
        RunTimelineJob(
            HostJobLabels.Branch,
            static session => session.CreateBranch(),
            Locale.GetString("timeline-error-create-branch"),
            clearOperation: true);
    }

    private void SelectTimelineBranch(int branchId, ulong? tick = null)
    {
        _document.PendingScrubTick = null;
        RunTimelineJob(
            HostJobLabels.Branch,
            session =>
            {
                session.SelectBranch(branchId, tick);
                return true;
            },
            Locale.GetString("timeline-error-select-branch"),
            clearOperation: true);
    }

    private void ContinueTimelineBranch()
    {
        RunTimelineJob(
            HostJobLabels.Branch,
            static session =>
            {
                session.ContinueBranch();
                return true;
            },
            Locale.GetString("timeline-error-continue-branch"));
    }

    private void SeekTimelineTick(ulong tick)
    {
        RunTimelineJob(
            WorkbenchHost.SeekJobLabel,
            session =>
            {
                session.SeekTick(tick);
                return true;
            },
            Locale.GetString("timeline-error-seek-tick", ("tick", tick)));
    }

    private void SeekTimelinePosition(AtmosTimelinePosition position)
    {
        RunTimelineJob(
            WorkbenchHost.SeekJobLabel,
            session =>
            {
                session.SeekPosition(position);
                return true;
            },
            Locale.GetString("timeline-error-seek-position"));
    }

    private void ReturnTimelineToHead()
    {
        RunTimelineJob(
            WorkbenchHost.SeekJobLabel,
            static session =>
            {
                session.ReturnToHead();
                return true;
            },
            Locale.GetString("timeline-error-return-to-head"));
    }

    /// <summary>
    ///     Pauses the host and sends a seek or branch operation as one busy job.
    /// </summary>
    /// <param name="label">The busy label the toolbar shows.</param>
    /// <param name="work">Runs on the host thread. It must capture only copied values.</param>
    /// <param name="action">The localized action for the error line.</param>
    /// <param name="clearOperation">Whether success clears the selected operation, which the new branch lacks.</param>
    private void RunTimelineJob<T>(
        string label,
        Func<WorkbenchSession, T> work,
        string action,
        bool clearOperation = false)
    {
        if (IsPipelineInteractionBlocked)
            return;

        PauseHost();
        SendJob(
            label,
            (session, _) => work(session),
            result =>
            {
                if (result.Exception is { } exception)
                {
                    SetTimelineError(action, exception);
                    return;
                }

                _document.TimelineError = null;
                if (clearOperation)
                    _document.TimelineOperation = null;
            });
    }

    /// <summary>
    ///     Records a failed timeline action for the Timeline panel. The session already logged it. The panel keeps
    ///     showing it until the next successful timeline action clears it.
    /// </summary>
    private void SetTimelineError(string action, Exception exception)
    {
        _document.TimelineError = $"{action}. {DescribeFailure(exception)}";
    }

    /// <summary>
    ///     Moves forward by up to <paramref name="count" /> ticks. The host seeks forward while the timeline inspects
    ///     history and ticks the live head otherwise. It stops at the head and pauses.
    /// </summary>
    private void StepTimelineForward(int count = 1)
    {
        if (!_frame.HasProject || IsTimelineNavigationBlocked || count < 1)
            return;

        ulong target = (_frame.Timeline?.Position.Tick ?? 0) + (ulong)count;
        _host.Step(
            count,
            result =>
            {
                if (result.Exception is { } exception and not ObjectDisposedException)
                    SetTimelineError(Locale.GetString("timeline-error-seek-tick", ("tick", target)), exception);
            });

        RequestNextFrame();
    }

    /// <summary>
    ///     Refreshes the tick count of the visible time window from the current world's tick rate.
    /// </summary>
    private void UpdateTimelineWindow()
    {
        _timelineVisibleTicks = TimelineTiming.VisibleTicks(
            _timelineVisibleSeconds,
            GetTickRate());
    }

    private int GetTimelineStepTicks()
    {
        return TimelineTiming.StepTicks(
            _timelineStepMilliseconds,
            GetTickRate());
    }

    /// <summary>
    ///     Returns the simulated time at a tick. The tick rate is fixed for the whole timeline.
    /// </summary>
    private double GetTimelineTime(ulong tick)
    {
        return tick / (double)GetTickRate();
    }

    /// <summary>
    ///     One line of a solver stage table. A null <paramref name="Kind" /> means the source does not record the kind.
    /// </summary>
    private readonly record struct SolverStageRow(string Name, bool Enabled, string? Kind = null);

    private enum TimelineLegendMarker
    {
        Checkpoint,
        Operation,
        Restorable,
        Playhead,
        Divergence
    }
}
