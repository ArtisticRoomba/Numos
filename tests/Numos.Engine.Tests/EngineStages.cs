using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Engine.Tests;

/// <summary>
///     Moves gas from voxel 0 to voxel 1 of each chunk through a chunk writer.
/// </summary>
[AtmosSolver(Name, Interval = 1)]
internal sealed partial class GasShiftSolver : IAtmosWorldSolver
{
    internal const string Name = "numos-engine-tests/gas-shift";

    [NumosSerialize]
    public float MolesPerRun = 0.1f;

    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (var simulation in context.Simulations)
        foreach (var chunk in context.Chunks(simulation))
        {
            float moles = MathF.Min(MolesPerRun, chunk.Moles(0)[0]);
            if (moles <= 0f)
                continue;

            AtmosChunkWriter writer = chunk.BeginWrite([0]);
            writer.ApplyVoxel(0, 0, -moles, 0d);
            writer.ApplyVoxel(1, 0, moles, 0d);
            writer.Complete();
        }
    }
}

/// <summary>
///     Counts its runs in state that Numos serializes.
/// </summary>
[AtmosSolver(Name, Interval = 1)]
internal sealed partial class RunCounterSolver : IAtmosWorldSolver
{
    internal const string Name = "numos-engine-tests/run-counter";
    [NumosSerialize]
    public double Elapsed;

    [NumosSerialize]
    public int Runs;

    public void Solve(AtmosWorldSolverContext context)
    {
        Runs++;
        Elapsed += context.DeltaTime;
    }
}

/// <summary>
///     The layout of the two stages above.
/// </summary>
internal static class EngineLayout
{
    internal static readonly AtmosSolverLayout Layout = new(
        "numos-engine-tests/layout",
        [GasShiftSolver.Name, RunCounterSolver.Name]);
}

/// <summary>
///     A gas component that this assembly declares and attaches.
/// </summary>
[GasComponent("numos-engine-tests/radiation")]
public partial record struct TestRadiationGas
{
    [NumosSerialize]
    public float Absorption;
}