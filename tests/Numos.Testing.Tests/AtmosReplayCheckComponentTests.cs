using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Tests;

namespace Numos.Testing.Tests;

/// <summary>
///     Per-simulation state that grows every tick.
/// </summary>
[SimulationComponent("tests/replay-check/ledger")]
internal sealed partial class LedgerComponent
{
    [NumosSerialize] public float Scale = 1f;
    [NumosSerialize(HostEditable = false)] public readonly List<float> Entries = [];
}

/// <summary>
///     Appends a reading to each simulation's ledger, scaled by a setting the host changes between ticks.
/// </summary>
internal sealed class LedgerSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (var simulation in context.Simulations)
        {
            var ledger = context.Get<LedgerComponent>(simulation);
            ledger.Entries.Add(ledger.Scale * (ledger.Entries.Count + 1));
        }
    }
}

/// <summary>
///     A chunk component with only scratch fields, so only a saved presence marker shows that a chunk has it.
/// </summary>
[ChunkComponent("tests/replay-check/spark")]
internal partial struct Spark
{
    [NumosScratch] public float Flicker;
}

internal static class SparkData
{
    public static readonly ChunkField<int> Count =
        ChunkField<int>.Register("tests/replay-check/spark-count", rollback: true, length: 1);
}

/// <summary>
///     Adds a spark to the first chunk on tick 5, then counts each tick in each chunk that has a spark.
/// </summary>
internal sealed class SparkSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (var simulation in context.Simulations)
        {
            var chunks = context.Chunks(simulation);
            if (context.TickCount == 5)
                chunks[0].GetSpark();

            foreach (var (chunk, spark) in chunks.WithSpark())
            {
                spark.Flicker[0] += 1f;
                chunk.Get(SparkData.Count)[0]++;
            }
        }
    }
}

[TestFixture]
public sealed class AtmosReplayCheckComponentTests
{
    [Test]
    public void SolverThatGrowsAListInAComponent_PassesEveryCheck()
    {
        var result = AtmosReplayCheck.Run(
            static () =>
            {
                var world = new AtmosWorld(new TestAtmosConfig());
                var simulation = world.CreateSimulation(2, 2, 1);
                SimSetup.CreateOpenChunk(simulation, Int3.Zero);
                world.CreateSimulation(1, 1, 1);
                world.Solvers.Register("tests/replay-check/ledger", new LedgerSolver());
                return world;
            },
            static (world, tick) =>
            {
                if (tick % 11 == 0)
                    world.Simulations[(int)(tick % 2)].GetComponent<LedgerComponent>().Scale = 1f + tick % 3;
            },
            90);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => string.Join("\n", result.Failures));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    [Test]
    public void SolverThatWalksAnAllScratchComponent_PassesEveryCheck()
    {
        // Each restore in the sync test discards the scratch storage, so only the saved presence marker can show that
        // a chunk has the component.
        var result = AtmosReplayCheck.Run(
            static () =>
            {
                var world = new AtmosWorld(new TestAtmosConfig());
                var simulation = world.CreateSimulation(2, 2, 1);
                SimSetup.CreateOpenChunk(simulation, Int3.Zero);
                SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
                world.Solvers.Register("tests/replay-check/spark", new SparkSolver());
                return world;
            },
            ticks: 90);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => string.Join("\n", result.Failures));
            Assert.That(result.Skipped, Is.Empty);
        });
    }
}
