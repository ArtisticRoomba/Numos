using System.Globalization;
using Numos.API;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

/// <summary>
///     Keeps the first gas total the viewer saw for each simulation, so the World overview can show the change since
///     that total.
/// </summary>
/// <remarks>
///     A new project or another timeline branch clears every baseline. A total summed at an earlier tick than its
///     baseline replaces the baseline, because the world went back in time.
/// </remarks>
internal sealed class GasTotalBaselines
{
    private readonly Dictionary<AtmosSimulationId, WorkbenchGasTotal> _baselines = [];
    private long _projectEpoch = long.MinValue;
    private int _branchId = int.MinValue;

    /// <summary>
    ///     Clears every baseline when the project or the selected branch is not the one of the last call.
    /// </summary>
    /// <param name="projectEpoch">The frame's <see cref="WorkbenchFrame.ProjectEpoch" />.</param>
    /// <param name="branchId">The selected branch, or any fixed value when the project has no timeline.</param>
    public void Sync(long projectEpoch, int branchId)
    {
        if (projectEpoch == _projectEpoch && branchId == _branchId)
            return;

        _projectEpoch = projectEpoch;
        _branchId = branchId;
        _baselines.Clear();
    }

    /// <summary>
    ///     Returns the baseline of <paramref name="simulation" />. The first total becomes the baseline, and so does a
    ///     total from an earlier tick than the baseline.
    /// </summary>
    public WorkbenchGasTotal Observe(AtmosSimulationId simulation, WorkbenchGasTotal total)
    {
        if (!_baselines.TryGetValue(simulation, out var baseline) || total.TickCount < baseline.TickCount)
        {
            baseline = total;
            _baselines[simulation] = baseline;
        }

        return baseline;
    }

    /// <summary>
    ///     Returns the change from <paramref name="baseline" /> to <paramref name="total" /> as a fraction of the
    ///     baseline, or <see langword="null" /> when the baseline is empty and the total is not.
    /// </summary>
    public static double? GetChange(WorkbenchGasTotal baseline, WorkbenchGasTotal total)
    {
        if (baseline.Moles > 0d)
            return (total.Moles - baseline.Moles) / baseline.Moles;

        return total.Moles == baseline.Moles ? 0d : null;
    }

    /// <summary>
    ///     Formats the change since <paramref name="baseline" /> as a percentage with the baseline's tick, such as
    ///     <c>-0.4 % since tick 0</c>. A change that rounds to zero prints without a sign. An empty baseline prints
    ///     only the tick.
    /// </summary>
    public static string Describe(WorkbenchGasTotal baseline, WorkbenchGasTotal total)
    {
        string tick = baseline.TickCount.ToString(CultureInfo.InvariantCulture);
        if (GetChange(baseline, total) is not { } change)
            return Locale.GetString("world-gas-since-tick", ("tick", tick));

        // Round first, so a tiny loss does not print as -0.0 %.
        double percent = Math.Round(change * 100d, 1);
        if (percent == 0d)
            percent = 0d;

        return Locale.GetString(
            "world-gas-change",
            ("change", QuantityFormat.Format(percent, "%", 1)),
            ("tick", tick));
    }
}
