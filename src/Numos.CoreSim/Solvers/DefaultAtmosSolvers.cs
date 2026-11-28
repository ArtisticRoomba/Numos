using Numos.CoreSim.EulerFlow;
using Numos.CoreSim.Solvers.Euler;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Owns and composes the built-in solver stages for one simulation.
/// </summary>
internal sealed class DefaultAtmosSolvers : IDisposable
{
    private readonly AdvectionSolver _advection;
    private readonly BoundaryFlowSolver _boundaryFlow;
    private readonly EulerFlowSolver _eulerFlow;
    private readonly ReactionSolver _reactions;
    private readonly ThermalBoundarySolver _thermalBoundary;
    private readonly ThermodynamicsSolver _thermodynamics;

    internal DefaultAtmosSolvers(int chunkWidth, int chunkHeight, int chunkDepth)
    {
        int maximumBoundaryEvents = GetBoundaryVoxelCount(chunkWidth, chunkHeight, chunkDepth);
        _boundaryFlow = new BoundaryFlowSolver();
        _thermalBoundary = new ThermalBoundarySolver();
        _advection = new AdvectionSolver(maximumBoundaryEvents);
        _eulerFlow = new EulerFlowSolver(chunkWidth, chunkHeight, chunkDepth);
        _thermodynamics = new ThermodynamicsSolver(maximumBoundaryEvents);
        _reactions = new ReactionSolver();
    }

    public void Dispose()
    {
        _thermodynamics.Dispose();
    }

    internal void ClearTransientState()
    {
        _boundaryFlow.ClearTransientState();
        _thermalBoundary.ClearTransientState();
        _eulerFlow.ClearTransientState();
    }

    /// <summary>
    ///     Resets the cross-call caches of the built-in stages after a configuration change.
    /// </summary>
    /// <remarks>
    ///     The <c>euler-flow</c> static passes read no configuration. Clearing them costs one rescan, and no cache
    ///     then outlives a configuration change.
    /// </remarks>
    internal void OnConfigChanged()
    {
        _eulerFlow.ForgetStaticPasses();
    }

    internal static void SolveDerivedRefresh(AtmosSolverExecutionContext context)
    {
        DerivedStateRefresh.Apply(context);
    }

    internal void SolveAdvection(AtmosSolverExecutionContext context)
    {
        _advection.Solve(context);
    }

    /// <summary>
    ///     Runs the <c>euler-flow</c> stage and returns what it did this tick.
    /// </summary>
    internal AtmosFlowDiagnostics SolveEulerFlow(AtmosSolverExecutionContext context)
    {
        _eulerFlow.Solve(context);
        return _eulerFlow.LastDiagnostics;
    }

    internal static void SolveVacuumCleanup(AtmosSolverExecutionContext context)
    {
        VacuumCleanup.Apply(context);
    }

    internal void SolveBoundaryFlow(AtmosSolverExecutionContext context)
    {
        _boundaryFlow.Solve(context);
    }

    internal void SolveThermodynamics(AtmosSolverExecutionContext context)
    {
        _thermodynamics.Solve(context);
    }

    internal void SolveThermalBoundary(AtmosSolverExecutionContext context)
    {
        _thermalBoundary.Solve(context);
    }

    internal void SolveGasReactions(AtmosSolverExecutionContext context)
    {
        _reactions.Solve(context);
    }

    internal void SetIgnitionSource(AtmosChunk chunk, ushort voxelIndex, Kelvin temperature, CubicMetre volume)
    {
        _reactions.SetIgnitionSource(chunk, voxelIndex, temperature, volume);
    }


    private static int GetBoundaryVoxelCount(int width, int height, int depth)
    {
        int voxelCount = checked(width * height * depth);
        int interiorWidth = Math.Max(0, width - 2);
        int interiorHeight = Math.Max(0, height - 2);
        int interiorDepth = Math.Max(0, depth - 2);
        int interiorVoxelCount = checked(interiorWidth * interiorHeight * interiorDepth);
        return voxelCount - interiorVoxelCount;
    }
}