using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const float PipelineTrackWidth = 112f;
    private IReadOnlyList<AtmosWorldSolverStep>? _toolbarPipelineSteps;
    private IReadOnlyList<string> _toolbarPipelineStageNames = [];

    private void RenderToolbarStageControls(float buttonSize, string nextStageText)
    {
        bool canStep = _frame.RunState == WorkbenchRunState.Paused && !IsInspecting && !_pipelineStepPending &&
                       (IsPipelineInFlight || GetToolbarPipelineStageNames().Count > 0);

        ImGui.BeginDisabled(!canStep);
        if (ImGui.Button(nextStageText + "##toolbar-next-stage", new Vector2(0f, buttonSize)))
            StepToolbarPipeline(WorkbenchSolverStepMode.NextStage);

        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-next-stage-tooltip"));
        ImGui.SameLine(0f, 1f);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,
            new Vector2(ImGui.GetStyle().FramePadding.X, (buttonSize - ImGui.GetFontSize()) * 0.5f));
        bool open = ImGui.ArrowButton("##toolbar-stage-steps", ImGuiDir.Down);
        ImGui.PopStyleVar();
        ImGui.EndDisabled();
        if (open)
            ImGui.OpenPopup("##stage-steps");

        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-stage-steps"));
        if (!ImGui.BeginPopup("##stage-steps"))
            return;

        if (ImGui.MenuItem(Locale.GetString("toolbar-finish-pipeline"), null, false, canStep))
            StepToolbarPipeline(WorkbenchSolverStepMode.FinishPipeline);

        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-finish-pipeline-tooltip"));
        if (ImGui.MenuItem(Locale.GetString("toolbar-full-round"), null, false, canStep && IsPipelineInFlight))
            StepToolbarPipeline(WorkbenchSolverStepMode.FullRound);

        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-full-round-tooltip"));
        ImGui.EndPopup();
    }

    private string GetToolbarPausedStateText()
    {
        var position = _frame.SolverPipeline;
        if (position is not { IsInFlight: true } ||
            (uint)position.CompletedStageIndex >= (uint)position.StageNames.Count)
            return Locale.GetString("paused");

        string stage = position.StageNames[position.CompletedStageIndex];
        return Locale.GetString("toolbar-paused-after-stage", ("stage", stage));
    }

    private void RenderToolbarPipelineTrack(float buttonSize, float width)
    {
        var position = _frame.SolverPipeline;
        var stages = position?.StageNames ?? GetToolbarPipelineStageNames();
        var scheduled = position?.StageScheduled;
        if (scheduled?.Count != stages.Count)
            scheduled = null;

        int caret = position switch
        {
            { IsInFlight: true } => position.CompletedStageIndex + 1,
            { IsInFlight: false } => stages.Count + 1,
            _ => 0
        };

        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(width, buttonSize));
        const float padding = 5f;
        float start = MathF.Floor(origin.X + padding) + 0.5f;
        float end = start + width - 2f * padding;
        float y = MathF.Floor(origin.Y + buttonSize * 0.6f) + 0.5f;
        int endPosition = stages.Count + 1;
        float spacing = (end - start) / endPosition;
        var draw = ImGui.GetWindowDrawList();
        uint trackColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        uint completedColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        uint caretColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.Focus);
        draw.AddLine(new Vector2(start, y), new Vector2(end, y), trackColor);
        for (int mark = 0; mark <= endPosition; mark++)
        {
            float x = MathF.Floor(start + mark * spacing) + 0.5f;
            bool stage = mark > 0 && mark < endPosition;
            if (stage && scheduled != null && !scheduled[mark - 1])
            {
                draw.AddLine(new Vector2(x - 2f, y + 2f), new Vector2(x + 2f, y - 2f), trackColor);
                continue;
            }

            bool completed = stage && scheduled != null && mark <= caret;
            float extent = completed ? 4f : 3f;
            draw.AddLine(new Vector2(x, y - extent), new Vector2(x, y + extent), completed ? completedColor : trackColor);
        }

        float caretX = MathF.Floor(start + Math.Clamp(caret, 0, endPosition) * spacing) + 0.5f;
        var tip = new Vector2(caretX, y - 4f);
        draw.AddLine(tip - new Vector2(4f, 4f), tip, caretColor, 1.5f);
        draw.AddLine(tip + new Vector2(4f, -4f), tip, caretColor, 1.5f);

        if (!ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
            return;

        float mouseX = ImGui.GetMousePos().X;
        int hovered = Math.Clamp((int)MathF.Round((mouseX - start) / spacing), 0, endPosition);
        if (MathF.Abs(mouseX - (start + hovered * spacing)) > 7f)
        {
            if (stages.Count == 0)
                ImGuiExtensions.WrappedTooltip(Locale.GetString("toolbar-pipeline-empty"));

            return;
        }

        if (hovered == 0)
            ImGuiExtensions.WrappedTooltip(Locale.GetString("toolbar-pipeline-start"));
        else if (hovered == endPosition)
            ImGuiExtensions.WrappedTooltip(Locale.GetString("toolbar-pipeline-end"));
        else
            ShowToolbarStageTooltip(stages, hovered - 1, position, scheduled);
    }

    private void ShowToolbarStageTooltip(
        IReadOnlyList<string> stages, int index, WorkbenchSolverPipelinePosition? position, IReadOnlyList<bool>? scheduled)
    {
        string stage = stages[index];
        string title = Locale.GetString("toolbar-pipeline-stage", ("stage", stage),
            ("position", index + 1), ("count", stages.Count));
        int interval = _frame.SolverSteps.FirstOrDefault(step => step.Name == stage).Interval;
        string details = interval switch
        {
            0 => string.Empty,
            1 => Locale.GetString("catalog-solver-every-tick"),
            _ => Locale.GetString("catalog-solver-interval", ("interval", interval))
        };

        if (position != null && scheduled != null)
        {
            string status = scheduled[index] switch
            {
                false => Locale.GetString("toolbar-stage-skipped", ("tick", position.Tick)),
                true when index <= position.CompletedStageIndex =>
                    Locale.GetString("toolbar-stage-completed", ("tick", position.Tick)),
                _ => Locale.GetString("toolbar-stage-scheduled", ("tick", position.Tick))
            };
            details = details.Length > 0 ? $"{status}\n{details}" : status;
        }

        if (details.Length > 0)
            ImGuiExtensions.WrappedTooltip(details, title);
        else
            ImGuiExtensions.WrappedTooltip(title);
    }

    private IReadOnlyList<string> GetToolbarPipelineStageNames()
    {
        if (!ReferenceEquals(_toolbarPipelineSteps, _frame.SolverSteps))
        {
            _toolbarPipelineSteps = _frame.SolverSteps;
            _toolbarPipelineStageNames = _toolbarPipelineSteps.Where(static step => step.IsEnabled)
                .Select(static step => step.Name)
                .ToArray();
        }

        return _toolbarPipelineStageNames;
    }

    private void StepToolbarPipeline(WorkbenchSolverStepMode mode)
    {
        _pipelineStepPending = true;
        _outstandingCommands++;
        _host.StepSolverPipeline(mode, result => CompleteCommand(result, completed =>
        {
            _pipelineStepPending = false;
            if (completed.Succeeded && completed.Value != null)
                _document.SteppedToTick = _host.Frame.TickCount;
        }));
        RequestNextFrame();
    }
}
