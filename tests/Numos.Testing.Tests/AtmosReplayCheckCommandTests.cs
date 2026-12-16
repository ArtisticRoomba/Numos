using Numos.API;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Testing.Tests;

// The chunk field registry is process-wide, so the key is namespaced to this file.
internal static class ReplayCheckCommandData
{
    public static readonly ChunkField<float> Vented =
        ChunkField<float>.Register("tests/replay-check/vented", rollback: true);

    public static readonly ChunkField<float> Flared =
        ChunkField<float>.Register("tests/replay-check/flared", rollback: true);
}

/// <summary>
///     A solver whose only host input is a command, so the check covers commands from recording to a second world.
/// </summary>
internal sealed partial class VentCommandSolver : IAtmosWorldSolver
{
    [NumosSerialize]
    public int Vents;
    [NumosIgnore]
    public AtmosWorld? World;

    public void Solve(AtmosWorldSolverContext context)
    {
    }

    [SolverCommand]
    public partial void Vent(AtmosCellRef cell, float moles);

    private void ApplyVent(AtmosCellRef cell, float moles)
    {
        World!.TryGetSimulation(cell.Simulation, out var simulation);
        simulation!.AddGasToVoxel(cell.Chunk, cell.LocalVoxelIndex, 0, moles, 310f);
        float vented = simulation.TryGetChunkField(cell.Chunk, ReplayCheckCommandData.Vented, out var values)
            ? values.AsSpan()[cell.LocalVoxelIndex]
            : 0f;

        simulation.SetChunkData(cell.Chunk, ReplayCheckCommandData.Vented, cell.LocalVoxelIndex, vented + moles);
        Vents++;
    }
}

/// <summary>
///     Counts the flares in one simulation.
/// </summary>
[SimulationComponent("tests/replay-check/flare-tally")]
internal sealed partial class FlareTally
{
    [NumosSerialize]
    public int Count;
}

/// <summary>
///     A solver with a command that changes chunk data, a marked field, and a component, then throws on a large flare.
/// </summary>
internal sealed partial class FlareCommandSolver : IAtmosWorldSolver
{
    [NumosSerialize]
    public int Flares;
    [NumosIgnore]
    public AtmosWorld? World;

    public void Solve(AtmosWorldSolverContext context)
    {
    }

    [SolverCommand]
    public partial void Flare(AtmosCellRef cell, float moles);

    private void ApplyFlare(AtmosCellRef cell, float moles)
    {
        World!.TryGetSimulation(cell.Simulation, out var simulation);
        simulation!.AddGasToVoxel(cell.Chunk, cell.LocalVoxelIndex, 0, moles, 900f);
        simulation.SetChunkData(cell.Chunk, ReplayCheckCommandData.Flared, cell.LocalVoxelIndex, moles);
        Flares++;
        simulation.GetComponent<FlareTally>().Count++;
        ArgumentOutOfRangeException.ThrowIfGreaterThan(moles, 1f);
    }
}

/// <summary>
///     A solver with a command that throws on each call after the first call in the process. The command reads a static
///     field to get its result. No recording or checkpoint contains that field, so a replay of the first call throws
///     where the recorded call returned.
/// </summary>
internal sealed partial class PulseCommandSolver : IAtmosWorldSolver
{
    public const string Name = "tests/replay-check/pulse";

    public static bool Fired;

    [NumosSerialize]
    public int Pulses;
    [NumosIgnore]
    public AtmosWorld? World;

    public void Solve(AtmosWorldSolverContext context)
    {
    }

    [SolverCommand]
    public partial void Pulse(AtmosCellRef cell);

    // Each change occurs before the throw, so the two results give the same state. Only the result check finds the
    // difference.
    private void ApplyPulse(AtmosCellRef cell)
    {
        World!.TryGetSimulation(cell.Simulation, out var simulation);
        simulation!.AddGasToVoxel(cell.Chunk, cell.LocalVoxelIndex, 0, 0.5f, 310f);
        Pulses++;
        bool fired = Fired;
        Fired = true;
        if (fired)
            throw new NotSupportedException("The pulse already fired in this process.");
    }
}

[TestFixture]
public sealed class AtmosReplayCheckCommandTests
{
    [Test]
    public void SolverDrivenThroughCommands_PassesEveryCheck()
    {
        var result = AtmosReplayCheck.Run(
            static () =>
            {
                var world = new AtmosWorld(new TestAtmosConfig());
                var simulation = world.CreateSimulation(4, 4, 1);
                SimSetup.CreateOpenChunk(simulation, Int3.Zero);
                var solver = new VentCommandSolver { World = world };
                world.Solvers.Register("tests/replay-check/vent", solver);
                world.Services.Register(solver);
                return world;
            },
            static (world, tick) =>
            {
                if (tick % 9 != 0)
                    return;

                var simulation = world.Simulations[0];
                var cell = simulation.GetCellRef(new AtmosChunkHandle(Int3.Zero), (ushort)(tick % 16));
                world.Services.Get<VentCommandSolver>().Vent(cell, 0.25f * (tick % 5 + 1));
            },
            120);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => string.Join("\n", result.Failures));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    [Test]
    public void CommandThatThrowsAfterChangingTheWorld_PassesEveryCheck()
    {
        var result = AtmosReplayCheck.Run(
            static () =>
            {
                var world = new AtmosWorld(new TestAtmosConfig());
                var simulation = world.CreateSimulation(4, 4, 1);
                SimSetup.CreateOpenChunk(simulation, Int3.Zero);
                var solver = new FlareCommandSolver { World = world };
                world.Solvers.Register("tests/replay-check/flare", solver);
                world.Services.Register(solver);
                return world;
            },
            static (world, tick) =>
            {
                if (tick % 7 != 0)
                    return;

                var cell = world.Simulations[0].GetCellRef(new AtmosChunkHandle(Int3.Zero), (ushort)(tick % 16));
                try
                {
                    // Each second flare is too large. It throws after it changes the world, the same as for a host.
                    world.Services.Get<FlareCommandSolver>().Flare(cell, tick % 14 == 0 ? 2f : 0.5f);
                }
                catch (ArgumentOutOfRangeException)
                {
                }
            },
            120);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => string.Join("\n", result.Failures));
            Assert.That(result.Skipped, Is.Empty);
            Assert.That(
                result.Archive!.Recording.Operations.Select(static op => op.Code).Distinct(),
                Is.EquivalentTo(
                    new[] { AtmosWorldOperationCode.InvokeSolverCommand, AtmosWorldOperationCode.InvokeSolverCommandThrown }));
        });
    }

    [Test]
    public void CommandWhoseThrowReadsUnrecordedState_IsReportedAsAFailure()
    {
        PulseCommandSolver.Fired = false;
        AtmosReplayCheckResult result;
        try
        {
            result = AtmosReplayCheck.Run(
                static () =>
                {
                    var world = new AtmosWorld(new TestAtmosConfig());
                    var simulation = world.CreateSimulation(4, 4, 1);
                    SimSetup.CreateOpenChunk(simulation, Int3.Zero);
                    var solver = new PulseCommandSolver { World = world };
                    world.Solvers.Register(PulseCommandSolver.Name, solver);
                    world.Services.Register(solver);
                    return world;
                },
                static (world, tick) =>
                {
                    if (tick != 10)
                        return;

                    var cell = world.Simulations[0].GetCellRef(new AtmosChunkHandle(Int3.Zero), 3);
                    try
                    {
                        world.Services.Get<PulseCommandSolver>().Pulse(cell);
                    }
                    catch (NotSupportedException)
                    {
                    }
                },
                30);
        }
        finally
        {
            PulseCommandSolver.Fired = false;
        }

        // Only the first recorded call returned, and each replay runs after it.
        var pulse = result.Archive!.Recording.Operations.Single();
        Assert.Multiple(() =>
        {
            Assert.That(pulse.Code, Is.EqualTo(AtmosWorldOperationCode.InvokeSolverCommand));
            Assert.That(
                result.Failures.Select(static failure => failure.Check),
                Is.EqualTo(new[] { AtmosReplayCheckKind.RecordReplay, AtmosReplayCheckKind.SaveLoad }));

            foreach (var failure in result.Failures)
            {
                Assert.That(failure.Position, Is.EqualTo(pulse.Position));
                Assert.That(failure.Differences, Is.Empty);
                Assert.That(
                    failure.Message,
                    Does.Contain(PulseCommandSolver.Name)
                        .And.Contain(nameof(PulseCommandSolver.Pulse))
                        .And.Contain("returned when it was recorded")
                        .And.Contain(typeof(NotSupportedException).FullName!));
            }
        });
    }
}