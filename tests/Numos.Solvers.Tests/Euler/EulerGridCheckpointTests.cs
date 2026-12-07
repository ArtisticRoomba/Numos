using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     The <c>euler-flow</c> counters are a simulation component, so a grid checkpoint has to carry them for a grid
///     restore to continue on the same settle schedule and sweep order.
/// </summary>
[TestFixture]
public sealed class EulerGridCheckpointTests
{
    private const int ChunkSize = 4;
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;

    [Test]
    public void GridRestore_ContinuesLikeAnUnbrokenRun()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var restored = CreateRow(config);
        using var unbroken = CreateRow(config);
        Tick(restored, 5);
        Tick(unbroken, 5);

        var checkpoint = restored.CaptureCheckpoint();
        var counters = SimTestHelpers.Counters(restored);

        // A grid restore keeps the world's tick and stage schedules, so the detour has to be whole periods of every
        // stage interval. Otherwise the restored grid would meet a different schedule than the unbroken one.
        Tick(restored, 5 * Period(restored.World));
        Assert.That(SimTestHelpers.Counters(restored), Is.Not.EqualTo(counters));
        restored.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(
                checkpoint.SimulationComponents.Select(static entry => entry.Key),
                Does.Contain("numos/euler-flow/counters"));
            Assert.That(SimTestHelpers.Counters(restored), Is.EqualTo(counters));
            Assert.That(restored.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        });

        for (int tick = 1; tick <= 12; tick++)
        {
            restored.World.Tick();
            unbroken.World.Tick();
            Assert.That(
                restored.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(unbroken.CaptureCheckpoint().ComputeStateHash()), $"grid state hash, tick {tick}");
        }
    }

    private static void Tick(AtmosSimulation simulation, int ticks)
    {
        for (int tick = 0; tick < ticks; tick++)
            simulation.World.Tick();
    }

    private static int Period(AtmosWorld world)
    {
        int period = 1;
        foreach (var step in world.Solvers.Steps)
            period = period / Gcd(period, step.Interval) * step.Interval;

        return period;
    }

    private static int Gcd(int left, int right)
    {
        while (right != 0)
            (left, right) = (right, left % right);

        return left;
    }

    /// <summary>
    ///     Three chunks along +X with a pressure step between each, so the gas keeps moving for many ticks.
    /// </summary>
    private static AtmosSimulation CreateRow(AtmosConfig config)
    {
        var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, ChunkSize, out var first);
        AtmosChunkHandle[] chunks =
        [
            first,
            SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX),
            SimTestHelpers.CreateOpenChunk(simulation, 2 * Int3.PosX)
        ];
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        Fill(simulation, chunks[0], 2f * moles);
        Fill(simulation, chunks[1], moles);
        Fill(simulation, chunks[2], 0.5f * moles);
        return simulation;
    }

    private static void Fill(AtmosSimulation simulation, AtmosChunkHandle chunk, float moles)
    {
        for (int z = 0; z < ChunkSize; z++)
        for (int y = 0; y < ChunkSize; y++)
        for (int x = 0; x < ChunkSize; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, SimTestHelpers.EulerAirGasName, moles, Temperature);
    }
}
