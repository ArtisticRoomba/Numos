using Numos.API;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Runs the <c>explicit-gas-transport</c> stage: bulk flow and species diffusion across every active link flagged
///     <see cref="ExplicitLinkFlags.GasTransport" />, with the heat that the moved gas carries.
/// </summary>
/// <remarks>
///     The stage runs once for the whole world, after every simulation finishes the stage before it. Registration order
///     thus cannot decide whether an endpoint sees the state before or after a transfer.
/// </remarks>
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
