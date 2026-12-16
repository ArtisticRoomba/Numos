using Numos.Maths;

namespace Numos.API.Tests;

/// <summary>
///     Whole-world properties of a custom stage that writes through chunk writers: worker scheduling, read-only
///     stages, and replay.
/// </summary>
[TestFixture]
public sealed class AtmosChunkWriterStageTests
{
    private const string StageName = "tests/chunk-writer-stage";

    [Test]
    public void ParallelWriters_GiveTheSerialStateHash()
    {
        using var serial = CreateRowWorld(false);
        using var parallel = CreateRowWorld(true);
        using var unwritten = CreateRowWorld(false, false);

        serial.Tick(60);
        parallel.Tick(60);
        unwritten.Tick(60);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parallel.ComputeStateHash(), Is.EqualTo(serial.ComputeStateHash()));
            Assert.That(parallel.ComputeStateHash(), Is.Not.EqualTo(unwritten.ComputeStateHash()), "the stage wrote");
        }
    }

    [Test]
    public void StageThatOnlyReads_LeavesTheStateHashUnchanged()
    {
        using var reading = CreateRowWorld(false, false);
        using var idle = CreateRowWorld(false, false, false);

        reading.Tick(60);
        idle.Tick(60);

        Assert.That(reading.ComputeStateHash(), Is.EqualTo(idle.ComputeStateHash()));
    }

    [Test]
    public void RecordedRunWithAWritingStage_ReplaysToTheSameHash()
    {
        using var world = CreateRowWorld(true);
        var simulation = world.Simulations[0];
        var checkpoint = world.CaptureCheckpoint();
        world.StartRecording();
        for (int tick = 1; tick <= 50; tick++)
        {
            if (tick == 20)
                simulation.AddGasToVoxel(new AtmosChunkHandle(Int3.PosX), 2, 0, 4f, 500f);

            world.Tick();
        }

        var recording = world.StopRecording();
        var expected = world.ComputeStateHash();

        world.ReplayTo(checkpoint, recording.Operations, recording.Head);

        Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
    }

    private static AtmosWorld CreateRowWorld(bool parallel, bool write = true, bool read = true)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(4, 4, 1);
        for (int x = 0; x < 4; x++)
        {
            var handle = SimSetup.CreateOpenChunk(simulation, new Int3(x, 0, 0));
            for (ushort voxel = 0; voxel < 16; voxel++)
                simulation.AddGasToVoxel(handle, voxel, 0, 1f + x, 290f + voxel);
        }

        world.Solvers.Register(
            StageName,
            context =>
            {
                if (!read)
                    return;

                var chunks = context.Chunks(simulation);
                if (!write)
                {
                    foreach (var chunk in chunks)
                    {
                        _ = chunk.Temperature[0] +
                            chunk.Pressure[0] +
                            chunk.HeatCapacity[0] +
                            chunk.Moles(0)[0] +
                            chunk.Classification[0] +
                            chunk.ColumnMoles(0)[0] +
                            chunk.ActiveAirIndices.Length;

                        _ = chunk.IsVacuum[0];
                    }

                    return;
                }

                if (context.TickCount % 5 != 0)
                    return;

                if (parallel)
                    Parallel.For(0, chunks.Count, index => Heat(chunks[index], index));
                else
                {
                    for (int index = 0; index < chunks.Count; index++)
                        Heat(chunks[index], index);
                }
            });

        return world;

        static void Heat(AtmosSolverChunk chunk, int index)
        {
            double[] heat = new double[chunk.VoxelCount];
            for (int voxel = 0; voxel < heat.Length; voxel++)
                heat[voxel] = (index + 1) * 10.0 + voxel;

            var writer = chunk.BeginWrite([0]);
            writer.ApplyHeat(0, chunk.ActiveAirIndices.Length, heat);
            writer.ApplyVoxel((ushort)index, 0, 0.125f, 0d);
            writer.Complete();
        }
    }
}