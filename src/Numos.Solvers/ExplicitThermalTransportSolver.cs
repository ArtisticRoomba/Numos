using Numos.API;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Runs the <c>explicit-thermal-transport</c> stage: heat conduction across every active link flagged
///     <see cref="ExplicitLinkFlags.ThermalTransport" />.
/// </summary>
/// <remarks>
///     The configured conductance holds for one run at the default thermal rate. A run after a longer or shorter gap
///     scales it by the number of default intervals in the gap.
/// </remarks>
[AtmosSolver(
    NumosStages.ExplicitThermalTransport,
    RunsPerSecond = NumosStages.ThermalRunsPerSecond,
    Configurations = [ThermalConfig.ConfigurationKey, GasTransportConfig.ConfigurationKey],
    Neighbors = AtmosSolverNeighbors.ExplicitLinks,
    Description = "Heat transport across portals, docks, and other explicit links.")]
internal sealed partial class ExplicitThermalTransportSolver : IAtmosWorldSolver
{
    private readonly ExplicitLinkTransport _transport = new(ExplicitLinkFlags.ThermalTransport);

    public void Solve(AtmosWorldSolverContext context)
    {
        _transport.Solve(context);
    }
}
