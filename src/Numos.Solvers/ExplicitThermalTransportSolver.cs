using Numos.API;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Conducts heat across participating links with
///     <see cref="ExplicitLinkFlags.ThermalTransport" />.
/// </summary>
/// <remarks>
///     The configured conductance applies to one run at the default thermal rate. A run that comes after more or less
///     time scales it by the number of default intervals in that time.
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