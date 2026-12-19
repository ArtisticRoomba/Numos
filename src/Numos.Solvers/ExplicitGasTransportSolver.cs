using Numos.API;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Moves gas and its heat by bulk flow and species diffusion across participating links with
///     <see cref="ExplicitLinkFlags.GasTransport" />.
/// </summary>
[AtmosSolver(
    NumosStages.ExplicitGasTransport,
    RunsPerSecond = NumosStages.GasRunsPerSecond,
    Configurations = [GasTransportConfig.ConfigurationKey],
    Neighbors = AtmosSolverNeighbors.ExplicitLinks,
    Description = "Gas transport across portals, docks, and other explicit links.")]
internal sealed partial class ExplicitGasTransportSolver : IAtmosWorldSolver
{
    private readonly ExplicitLinkTransport _transport = new(ExplicitLinkFlags.GasTransport);

    public void Solve(AtmosWorldSolverContext context)
    {
        _transport.Solve(context);
    }
}