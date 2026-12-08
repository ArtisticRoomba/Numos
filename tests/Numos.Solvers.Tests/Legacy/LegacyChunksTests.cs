using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Tests;

namespace Numos.Solvers.Tests.Legacy;

/// <summary>
///     <c>advection</c> and <c>boundary-flow</c> keep their chunk instances across restores and move each one to the
///     next incarnation of its chunk. A restore that puts another chunk at a dense id must get a new instance. Without
///     a new instance, boundary flow reaches the chunk that sat there before. A simulation that leaves the world loses
///     its instances.
/// </summary>
[TestFixture]
public sealed class LegacyChunksTests
{
    private const int ChunkSize = 4;
    private const int PinnedTickRate = 20;
    private const int Ticks = 6;

    [Test]
    public void Restore_AfterTicksOnAnotherChunkSet_MatchesAWorldThatNeverTicked()
    {
        using var ticked = new Scene();
        using var untouched = new Scene();

        // These ticks bind every stage instance to the chunk set of the first checkpoint.
        ticked.Simulation.World.RestoreCheckpoint(ticked.First);
        for (int tick = 0; tick < Ticks; tick++)
            ticked.Simulation.Tick();

        ticked.Simulation.World.RestoreCheckpoint(ticked.Second);
        untouched.Simulation.World.RestoreCheckpoint(untouched.Second);
        AssertSameTicks(ticked, untouched, "second chunk set");

        // The same chunk set again reuses the instances of the first restore.
        ticked.Simulation.World.RestoreCheckpoint(ticked.First);
        untouched.Simulation.World.RestoreCheckpoint(untouched.First);
        AssertSameTicks(ticked, untouched, "first chunk set");
    }

    [Test]
    public void DisposeSimulation_AfterTicks_MatchesADisposeBeforeAnyTick()
    {
        using var world = CreateTwoSimulationWorld(out AtmosSimulation removedLater);
        using var reference = CreateTwoSimulationWorld(out AtmosSimulation removedFirst);
        removedFirst.Dispose();

        // These ticks give both stages an instance for the simulation that the world drops next.
        for (int tick = 0; tick < 2; tick++)
            world.Tick();

        removedLater.Dispose();
        for (int tick = 0; tick < Ticks - 2; tick++)
            world.Tick();

        for (int tick = 0; tick < Ticks; tick++)
            reference.Tick();

        Assert.That(world.ComputeStateHash(), Is.EqualTo(reference.ComputeStateHash()));
    }

    private static AtmosWorld CreateTwoSimulationWorld(out AtmosSimulation second)
    {
        var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Legacy, PinnedTickRate);
        AddTwoChunks(world.CreateSimulation(ChunkSize, ChunkSize, ChunkSize));
        second = world.CreateSimulation(ChunkSize, ChunkSize, ChunkSize);
        AddTwoChunks(second);
        return world;
    }

    private static void AddTwoChunks(AtmosSimulation simulation)
    {
        Fill(simulation, SimSetup.CreateOpenChunk(simulation, default), 60f);
        Fill(simulation, SimSetup.CreateOpenChunk(simulation, Int3.PosX), 10f);
    }

    private static void Fill(AtmosSimulation simulation, AtmosChunkHandle chunk, float moles)
    {
        for (int z = 0; z < ChunkSize; z++)
        for (int y = 0; y < ChunkSize; y++)
        for (int x = 0; x < ChunkSize; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, 0, moles * (1f + 0.1f * x), 280f + 10f * y);
    }

    private static void AssertSameTicks(Scene ticked, Scene untouched, string label)
    {
        for (int tick = 1; tick <= Ticks; tick++)
        {
            ticked.Simulation.Tick();
            untouched.Simulation.Tick();
            Assert.That(
                ticked.Simulation.World.ComputeStateHash(),
                Is.EqualTo(untouched.Simulation.World.ComputeStateHash()),
                $"{label}, tick {tick}");
        }
    }

    /// <summary>
    ///     A legacy world with two checkpoints. The first holds chunks at (0, 0, 0) and (1, 0, 0). The second holds
    ///     chunks at (1, 0, 0) and (1, 1, 0), so a restore gives each dense id a chunk at another position.
    /// </summary>
    private sealed class Scene : IDisposable
    {
        internal Scene()
        {
            var config = new TestAtmosConfig();
            Simulation = new AtmosSimulation(
                config, ChunkSize, ChunkSize, ChunkSize, NumosLayouts.Legacy, PinnedTickRate);

            var origin = SimSetup.CreateOpenChunk(Simulation, default);
            var east = SimSetup.CreateOpenChunk(Simulation, Int3.PosX);
            Fill(Simulation, origin, 60f);
            Fill(Simulation, east, 10f);
            First = Simulation.World.CaptureCheckpoint();

            Simulation.UnregisterChunk(origin);
            var northEast = SimSetup.CreateOpenChunk(Simulation, Int3.PosX + Int3.PosY);
            Fill(Simulation, northEast, 90f);
            Second = Simulation.World.CaptureCheckpoint();
        }

        internal AtmosSimulation Simulation { get; }

        internal AtmosWorldCheckpoint First { get; }

        internal AtmosWorldCheckpoint Second { get; }

        public void Dispose()
        {
            Simulation.Dispose();
        }

    }
}
