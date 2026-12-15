namespace Numos.CoreSim;

/// <summary>
///     Fixed scheduling limits of the world tick.
/// </summary>
internal static class AtmosSolverConstants
{
    /// <summary>
    ///     Longest backlog, in seconds, that one elapsed-time update keeps. Older time is discarded.
    /// </summary>
    internal const double MaximumUpdateBacklog = 0.25;
}
