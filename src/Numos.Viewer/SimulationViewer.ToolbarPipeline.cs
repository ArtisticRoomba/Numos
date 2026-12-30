using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private const float PipelineTrackWidth = 136f;
    private const float PipelineReadoutMaxWidth = 224f;
    private IReadOnlyList<AtmosWorldSolverStep>? _toolbarPipelineSteps;
    private IReadOnlyList<string> _toolbarPipelineStageNames = [];

    private readonly record struct ToolbarPipelineLayout(
        string Next,
        string Finish,
        string FullRound,
        string? Readout,
        float ButtonsWidth,
        float Width);

    private ToolbarPipelineLayout MeasureToolbarPipeline(float gap)
    {
        string next = Locale.GetString("toolbar-next-stage");
        string finish = Locale.GetString("toolbar-finish-pipeline");
        string fullRound = Locale.GetString("toolbar-full-round");
        var position = _frame.SolverPipeline;
        string? readout = position is { IsInFlight: true } &&
                          (uint)position.CompletedStageIndex < (uint)position.StageNames.Count
            ? Locale.GetString("toolbar-pipeline-position", ("tick", position.Tick),
                ("stage", position.StageNames[position.CompletedStageIndex]))
            : null;
        float buttonsWidth = ButtonWidth(next) + ButtonWidth(finish) + ButtonWidth(fullRound) + 2f * gap;
        float width = buttonsWidth + ToolbarGroupSpacing + PipelineTrackWidth + gap + PipelineReadoutMaxWidth;
        return new ToolbarPipelineLayout(next, finish, fullRound, readout, buttonsWidth, width);
    }

    private void RenderToolbarPipeline(float buttonSize, ToolbarPipelineLayout layout, float readoutWidth, bool separateTrack)
    {
        var position = _frame.SolverPipeline;
        var stages = position?.StageNames ?? GetToolbarPipelineStageNames();
        bool canStep = _frame.RunState == WorkbenchRunState.Paused && !IsInspecting && !_pipelineStepPending &&
                       (IsPipelineInFlight || stages.Count > 0);

        ImGui.BeginDisabled(!canStep);
        if (ImGui.Button(layout.Next + "##toolbar-next-stage", new Vector2(0f, buttonSize)))
            StepToolbarPipeline(WorkbenchSolverStepMode.NextStage);

        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-next-stage-tooltip"));
        ImGui.SameLine();
        if (ImGui.Button(layout.Finish + "##toolbar-finish-pipeline", new Vector2(0f, buttonSize)))
            StepToolbarPipeline(WorkbenchSolverStepMode.FinishPipeline);

        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-finish-pipeline-tooltip"));
        ImGui.SameLine();
        ImGui.BeginDisabled(!IsPipelineInFlight);
        if (ImGui.Button(layout.FullRound + "##toolbar-full-round", new Vector2(0f, buttonSize)))
            StepToolbarPipeline(WorkbenchSolverStepMode.FullRound);

        ImGui.EndDisabled();
        ImGui.EndDisabled();
        ImGuiExtensions.ItemTooltip(Locale.GetString("toolbar-full-round-tooltip"));

        if (!separateTrack)
            ImGui.SameLine(0f, ToolbarGroupSpacing);

        int caret = position switch
        {
            { IsInFlight: true } => position.CompletedStageIndex + 1,
            { IsInFlight: false } => stages.Count + 1,
            _ => 0
        };
        DrawToolbarPipelineTrack(buttonSize, stages, caret);

        if (readoutWidth <= 0f)
            return;

        ImGui.SameLine();
        if (layout.Readout == null)
        {
            ImGui.Dummy(new Vector2(readoutWidth, 0f));
            return;
        }

        ImGui.AlignTextToFramePadding();
        string visible = ImGuiExtensions.Ellipsize(layout.Readout, readoutWidth);
        ImGui.TextUnformatted(visible);
        if (visible != layout.Readout)
            ImGuiExtensions.ItemTooltip(layout.Readout);

        ImGui.SameLine(0f, 0f);
        ImGui.Dummy(new Vector2(MathF.Max(0f, readoutWidth - ImGui.CalcTextSize(visible).X), 0f));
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

    private static void DrawToolbarPipelineTrack(float buttonSize, IReadOnlyList<string> stages, int caret)
    {
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(PipelineTrackWidth, buttonSize));
        const float padding = 5f;
        float start = MathF.Floor(origin.X + padding) + 0.5f;
        float end = start + PipelineTrackWidth - 2f * padding;
        float y = MathF.Floor(origin.Y + buttonSize * 0.6f) + 0.5f;
        int endPosition = stages.Count + 1;
        float spacing = (end - start) / endPosition;
        var draw = ImGui.GetWindowDrawList();
        uint trackColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        uint caretColor = ImGui.ColorConvertFloat4ToU32(ViewerTheme.Focus);
        draw.AddLine(new Vector2(start, y), new Vector2(end, y), trackColor);
        for (int mark = 0; mark <= endPosition; mark++)
        {
            float x = MathF.Floor(start + mark * spacing) + 0.5f;
            draw.AddLine(new Vector2(x, y - 3f), new Vector2(x, y + 3f), trackColor);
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

        string tooltip = hovered == 0
            ? Locale.GetString("toolbar-pipeline-start")
            : hovered == endPosition
                ? Locale.GetString("toolbar-pipeline-end")
                : Locale.GetString("toolbar-pipeline-stage", ("stage", stages[hovered - 1]),
                    ("position", hovered), ("count", stages.Count));
        ImGuiExtensions.WrappedTooltip(tooltip);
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
