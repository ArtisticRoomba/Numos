using System.Numerics;
using ImGuiNET;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private TimelineOverviewDrag? _timelineOverviewDrag;

    private void DrawTimelineOverview(WorkbenchTimelineFrame timeline)
    {
        var origin = ImGui.GetCursorScreenPos();
        float width = Math.Max(1f, ImGui.GetContentRegionAvail().X);
        float textHeight = ImGui.GetTextLineHeight();
        float scale = textHeight / 13f;
        float height = 34f * scale;
        long startTick = checked((long)timeline.Start.Tick);
        long headTick = checked((long)timeline.Head.Tick);
        long lastHeadTick = Math.Max(startTick, checked((long)timeline.MaximumHeadTick));
        var window = new TimelineOverviewWindow(_document.TimelineFirstTick, _timelineVisibleTicks);

        ImGui.InvisibleButton("##timeline-overview", new Vector2(width, height));
        bool activated = ImGui.IsItemActivated();
        if (!ImGui.IsItemActive() || activated || (_timelineOverviewDrag is { } pastDrag &&
            (pastDrag.Document != _document || pastDrag.BranchId != timeline.SelectedBranchId)))
            _timelineOverviewDrag = null;

        float mouseX = ImGui.GetMousePos().X;
        if (_timelineOverviewDrag is { } drag && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 0f))
            window = ApplyTimelineOverviewDrag(timeline, drag, mouseX, startTick, lastHeadTick);

        // Keep the original axis extent during a drag so a shrinking window can move away from the right edge.
        long minimumAxisEnd = Math.Max(lastHeadTick, _timelineOverviewDrag?.Axis.EndTick ?? startTick);
        long axisEnd = Math.Max(minimumAxisEnd, window.EndTick);
        string startLabel = Locale.GetString("timeline-tick", ("tick", startTick));
        string endLabel = Locale.GetString("timeline-tick", ("tick", axisEnd));
        float startLabelWidth = ImGui.CalcTextSize(startLabel).X;
        float endLabelWidth = TimelineTickWidths(endLabel, axisEnd).Label;
        float padding = Math.Min(8f * scale, width * 0.25f);
        const float labelGap = 12f;
        float labelBudget = width - 2f * padding - 36f * scale;
        bool showStart = startLabelWidth + labelGap * scale <= labelBudget;
        bool showEnd = endLabelWidth + labelGap * scale <=
                       labelBudget - (showStart ? startLabelWidth + labelGap * scale : 0f);
        float left = MathF.Round(origin.X + padding + (showStart ? startLabelWidth + labelGap * scale : 0f));
        float right = Math.Max(left + 1f, MathF.Round(origin.X + width - padding - (showEnd ? endLabelWidth + labelGap * scale : 0f)));
        var axis = TimelineOverview.Create(startTick, minimumAxisEnd, window, left, right - left);
        var (windowLeft, windowRight) = axis.WindowBounds(window, 10f * scale);
        windowLeft = MathF.Round(windowLeft);
        windowRight = MathF.Round(windowRight);

        var handle = _timelineOverviewDrag?.Handle ?? (ImGui.IsItemHovered()
            ? TimelineOverview.HitTest(mouseX, windowLeft, windowRight, 5f * scale)
            : TimelineOverviewHandle.None);

        if (handle != TimelineOverviewHandle.None && activated)
            _timelineOverviewDrag = new TimelineOverviewDrag(
                _document, timeline.SelectedBranchId, axis, window, handle, mouseX);

        if (handle != TimelineOverviewHandle.None)
            ImGui.SetMouseCursor(
                handle == TimelineOverviewHandle.Pan ? ImGuiMouseCursor.Hand : ImGuiMouseCursor.ResizeEW);

        var draw = ImGui.GetWindowDrawList();
        var corner = origin + new Vector2(width, height);
        uint recessed = ImGui.ColorConvertFloat4ToU32(ViewerTheme.RecessedSurface);
        uint structure = ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine);
        uint secondary = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText);
        uint primary = ImGui.ColorConvertFloat4ToU32(ViewerTheme.PrimaryText);
        uint selection = ImGui.ColorConvertFloat4ToU32(ViewerTheme.Selection);
        uint restorable = ImGui.ColorConvertFloat4ToU32(ViewerTheme.ReplayCheckpoint);
        draw.PushClipRect(origin, corner, true);
        draw.AddRectFilled(origin, corner, recessed);
        draw.AddRect(origin, corner, structure);

        float top = origin.Y + 4f * scale;
        float bottom = corner.Y - 4f * scale;
        var windowTopLeft = new Vector2(windowLeft, top);
        var windowBottomRight = new Vector2(windowRight, bottom);
        draw.AddRectFilled(windowTopLeft, windowBottomRight, selection);

        float labelY = origin.Y + (height - textHeight) * 0.5f;
        if (showStart)
            draw.AddText(new Vector2(origin.X + padding, labelY), secondary, startLabel);
        if (showEnd)
            draw.AddText(new Vector2(corner.X - padding - endLabelWidth, labelY), secondary, endLabel);

        float baseline = MathF.Round(origin.Y + 22f * scale);
        float lastHeadX = MathF.Round(axis.Map(lastHeadTick));
        draw.AddLine(new Vector2(left, baseline), new Vector2(right, baseline), structure);
        int divisions = Math.Clamp((int)(axis.Width / (8f * scale)), 1, 20);
        for (int index = 1; index < divisions; index++)
        {
            float x = left + MathF.Round(axis.Width * index / divisions);
            draw.AddLine(new Vector2(x, baseline - 11f * scale), new Vector2(x, baseline - 4f * scale), secondary);
        }

        float headX = MathF.Round(axis.Map(headTick));
        DrawTimelineBar(draw, left, headX, baseline, 2f * scale, restorable);
        float capTop = baseline - 4f * scale;
        float capBottom = baseline + 4f * scale;
        draw.AddLine(new Vector2(left, capTop), new Vector2(left, capBottom), restorable);
        if (headX > left)
            draw.AddLine(new Vector2(headX, capTop), new Vector2(headX, capBottom), restorable);
        if (lastHeadX > headX)
            draw.AddLine(new Vector2(lastHeadX, capTop), new Vector2(lastHeadX, capBottom), secondary);

        draw.AddRect(windowTopLeft, windowBottomRight, primary);
        draw.AddLine(windowTopLeft, new Vector2(windowLeft, bottom), primary, 2f * scale);
        draw.AddLine(new Vector2(windowRight, top), windowBottomRight, primary, 2f * scale);
        float playheadX = MathF.Round(axis.Map(_document.PendingScrubTick ?? checked((long)timeline.Position.Tick)));
        draw.AddLine(new Vector2(playheadX, top + 2f * scale), new Vector2(playheadX, bottom - 2f * scale),
            primary, 1.5f * scale);
        draw.PopClipRect();
    }

    private TimelineOverviewWindow ApplyTimelineOverviewDrag(
        WorkbenchTimelineFrame timeline,
        TimelineOverviewDrag drag,
        float mouseX,
        long startTick,
        long lastHeadTick)
    {
        int tickRate = GetTickRate();
        float minimumSeconds = TimelineTiming.MinimumVisibleSeconds(tickRate);
        float maximumSeconds = MaximumTimelineSeconds(timeline);
        long minimumTicks = TimelineTiming.VisibleTicks(minimumSeconds, tickRate);
        long maximumTicks = TimelineTiming.VisibleTicks(maximumSeconds, tickRate);
        var window = drag.Axis.Drag(
            drag.Window, drag.Handle, mouseX - drag.MouseX, lastHeadTick, minimumTicks, maximumTicks);
        var currentWindow = new TimelineOverviewWindow(_document.TimelineFirstTick, _timelineVisibleTicks);
        if (window == currentWindow || (_keepTimelinePlayheadCentered && window == drag.Window))
            return currentWindow;

        _keepTimelinePlayheadCentered = false;
        if (drag.Handle == TimelineOverviewHandle.Pan)
        {
            _document.TimelineFirstTick = window.FirstTick;
        }
        else
        {
            _timelineVisibleSeconds = Math.Clamp(
                (float)(window.VisibleTicks / (double)tickRate), minimumSeconds, maximumSeconds);
            UpdateTimelineWindow();
            _document.TimelineFirstTick = drag.Handle == TimelineOverviewHandle.LeftEdge
                ? Math.Clamp(window.EndTick - _timelineVisibleTicks, startTick, lastHeadTick)
                : window.FirstTick;
        }

        return new TimelineOverviewWindow(_document.TimelineFirstTick, _timelineVisibleTicks);
    }

    private readonly record struct TimelineOverviewDrag(
        ProjectDocument Document,
        int BranchId,
        TimelineOverview Axis,
        TimelineOverviewWindow Window,
        TimelineOverviewHandle Handle,
        float MouseX);
}
