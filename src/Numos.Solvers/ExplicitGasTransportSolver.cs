using Numos.API;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Runs the <c>explicit-gas-transport</c> stage: bulk flow and species diffusion across each active link that has
///     <see cref="ExplicitLinkFlags.GasTransport" />, with the heat in the moved gas.
/// </summary>
/// <remarks>
///     The stage runs one time for all of the world, after each simulation completes the stage before it. Thus, the
///     registration order cannot change if an endpoint sees the state before or after a movement of gas.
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
