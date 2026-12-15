using Numos.API;
using Numos.Maths;
using Numos.Tests;

namespace Numos.CoreSim.IntegrationTests;

[TestFixture]
public sealed class BoundaryFlowParallelDeterminismTests
{
    /// <summary>
    ///     Requires four runs of this scenario to produce one digest, then checks it against the baseline.
    /// </summary>
    /// <remarks>
    ///     The baseline is a grid-only <see cref="Numos.CoreSim.Replay.AtmosSimulationCheckpoint" /> digest. It is the
    ///     same at 1, 2, and 32 workers, so the worker count does not change the boundary-flow result.
    /// </remarks>
    [Test]
    public void BoundaryFlow_ParallelPhasesMatchGoldenHash()
    {
        ulong? firstDigest = null;
        for (int run = 0; run < 4; run++)
        {
            using var simulation = CreateSimulation();

            for (int tick = 0; tick < 3; tick++)
                simulation.Tick();

            ulong digest = simulation.CaptureCheckpoint().ComputeStateHash();
            firstDigest ??= digest;

            Assert.That(
                digest,
                Is.EqualTo(firstDigest.Value),
                $"Run {run}; DOTNET_PROCESSOR_COUNT={Environment.ProcessorCount}");
        }

        Baseline.Verify(new BaselineValues().Digest("stateHash", firstDigest!.Value));
    }

    [Test]
    public void BoundaryFlow_ParallelPhasesMatchGoldenHashAt960Hz()
    {
        ulong? firstDigest = null;
        for (int run = 0; run < 4; run++)
        {
            using var simulation = CreateSimulation(960);

            TickHelpers.TickFor(simulation, 0.15);

            ulong digest = simulation.CaptureCheckpoint().ComputeStateHash();
            firstDigest ??= digest;

            Assert.That(
                digest,
                Is.EqualTo(firstDigest.Value),
                $"Run {run}; DOTNET_PROCESSOR_COUNT={Environment.ProcessorCount}");
        }

        Baseline.Verify(new BaselineValues().Digest("stateHash", firstDigest!.Value));
    }

    private static AtmosSimulation CreateSimulation(int tickRate = SimTestHelpers.PinnedTickRate)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        string[] gasNames = DeterminismScenarios.AddSteppedGases(config, 4, "BoundaryGas", 0.003f, 12f);

        // A 3x3x3 chunk grid gives enough source-chunk batches to exceed the parallel-dispatch threshold on realistic worker
        // counts. Every chunk touches at least one face neighbor, so boundary flow has cross-chunk work on every tick.
        const int gridSize = 3;
        const int chunkExtent = 4;
        var simulation = SimTestHelpers.CreateLegacySimulation(config, chunkExtent, chunkExtent, chunkExtent, tickRate);

        for (int cz = 0; cz < gridSize; cz++)
        for (int cy = 0; cy < gridSize; cy++)
        for (int cx = 0; cx < gridSize; cx++)
        {
            int chunkOrdinal = cx + cy * gridSize + cz * gridSize * gridSize;
            var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(cx, cy, cz));

            for (int z = 0; z < chunkExtent; z++)
            for (int y = 0; y < chunkExtent; y++)
            for (int x = 0; x < chunkExtent; x++)
            {
                int voxelIndex = SimTestHelpers.Index(x, y, z, chunkExtent, chunkExtent);
                for (int gas = 0; gas < gasNames.Length; gas++)
                {
                    float moles = 0.05f * (1 + (voxelIndex * 17 + gas * 7 + chunkOrdinal * 5) % 13);
                    simulation.AddGasToVoxel(chunk, x, y, z, gasNames[gas], moles, 300f);
                }

                simulation.SetVoxelTemperature(
                    chunk,
                    x,
                    y,
                    z,
                    230f + (voxelIndex * 11 + chunkOrdinal * 23) % 141);
            }

            // Sleep every third chunk so some ticks exercise the deferred neighbor-wake merge path.
            if (chunkOrdinal % 3 == 0)
                simulation.SleepChunk(chunk);
        }

        return simulation;
    }
}