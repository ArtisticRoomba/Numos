namespace Numos.CoreSim;

/// <summary>
///     Fixed scheduling limits of the world tick.
/// </summary>
/// <remarks>
///     These values are intentionally separate from <see cref="AtmosConfigDefaults" /> because they are not
///     currently user-tunable configuration. Promote a value to <see cref="AtmosConfig" /> before exposing it as
///     a runtime option.
/// </remarks>
internal static class AtmosSolverConstants
{
    /// <summary>
    ///     Longest backlog, in seconds, that one elapsed-time update keeps. Older time is discarded.
    /// </summary>
    internal const double MaximumUpdateBacklog = 0.25;
}
