namespace Numos.Viewer.Ui;

internal enum TimelineOverviewHandle
{
    None,
    Pan,
    LeftEdge,
    RightEdge
}

internal readonly record struct TimelineOverviewWindow(long FirstTick, long VisibleTicks)
{
    internal long EndTick => FirstTick + Math.Min(VisibleTicks, long.MaxValue - FirstTick);
}

internal readonly record struct TimelineOverview(long StartTick, long EndTick, float Left, float Width)
{
    internal static TimelineOverview Create(
        long startTick,
        long minimumEndTick,
        TimelineOverviewWindow window,
        float left,
        float width)
    {
        return new TimelineOverview(startTick, Math.Max(minimumEndTick, window.EndTick), left, width);
    }

    internal float Map(long tick)
    {
        long offset = Math.Clamp(tick, StartTick, EndTick) - StartTick;
        return Left + (float)(offset / (double)Math.Max(1L, EndTick - StartTick) * Width);
    }

    internal (float Left, float Right) WindowBounds(TimelineOverviewWindow window, float minimumWidth)
    {
        float left = Map(window.FirstTick);
        float right = Map(window.EndTick);
        minimumWidth = Math.Min(minimumWidth, Width);
        if (right - left >= minimumWidth)
            return (left, right);

        left = Math.Clamp((left + right - minimumWidth) * 0.5f, Left, Left + Width - minimumWidth);
        return (left, left + minimumWidth);
    }

    internal static TimelineOverviewHandle HitTest(float mouseX, float left, float right, float edgeWidth)
    {
        if (mouseX < left || mouseX > right)
            return TimelineOverviewHandle.None;

        edgeWidth = Math.Min(edgeWidth, (right - left) * 0.25f);
        if (mouseX <= left + edgeWidth)
            return TimelineOverviewHandle.LeftEdge;
        if (mouseX >= right - edgeWidth)
            return TimelineOverviewHandle.RightEdge;

        return TimelineOverviewHandle.Pan;
    }

    internal TimelineOverviewWindow Drag(
        TimelineOverviewWindow window,
        TimelineOverviewHandle handle,
        float pixelDelta,
        long lastHeadTick,
        long minimumTicks,
        long maximumTicks)
    {
        long delta = long.CreateSaturating(Math.Round(pixelDelta / (double)Width * (EndTick - StartTick)));
        return handle switch
        {
            TimelineOverviewHandle.Pan => window with
            {
                FirstTick = window.FirstTick + Math.Clamp(
                    delta, StartTick - window.FirstTick, lastHeadTick - window.FirstTick)
            },
            TimelineOverviewHandle.LeftEdge => ResizeLeft(window, delta, lastHeadTick, minimumTicks, maximumTicks),
            TimelineOverviewHandle.RightEdge => window with
            {
                VisibleTicks = window.VisibleTicks + Math.Clamp(
                    delta, minimumTicks - window.VisibleTicks, maximumTicks - window.VisibleTicks)
            },
            _ => window
        };
    }

    private TimelineOverviewWindow ResizeLeft(
        TimelineOverviewWindow window,
        long delta,
        long lastHeadTick,
        long minimumTicks,
        long maximumTicks)
    {
        long minimumDelta = Math.Max(StartTick - window.FirstTick, window.VisibleTicks - maximumTicks);
        long maximumDelta = Math.Min(lastHeadTick - window.FirstTick, window.VisibleTicks - minimumTicks);
        delta = Math.Clamp(delta, minimumDelta, maximumDelta);
        return new TimelineOverviewWindow(window.FirstTick + delta, window.VisibleTicks - delta);
    }
}
