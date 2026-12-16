using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Testing.Tests;

[TestFixture]
public sealed class AtmosReplayCheckGasVolumeTests
{
    private const int Ticks = 120;

    // Each call runs in each mode between ticks, while flow moves the gas. Replay reruns the floor clamp and gathers
    // the Displace receivers from the replayed state, so a difference in either fails one of the checks.
    [Test]
    public void GasVolumeCalls_InEveryMode_PassEveryCheck()
    {
        var result = AtmosReplayCheck.Run(() => AtmosReplayCheckTests.CreateWorld(), ChangeGasVolumes, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    // A tank moves along a row and across the chunk face between ticks, while flow moves the gas. Replay reruns both
    // clamps of each move, and the last request asks for more than the voxel holds.
    [Test]
    public void MoveCalls_PassEveryCheck()
    {
        var result = AtmosReplayCheck.Run(() => AtmosReplayCheckTests.CreateWorld(), MoveTank, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    // The stage takes room on some ticks and gives it back on others, while host calls change the host share of the
    // same voxels. Replay reruns the stage, so its floor clamp must see the replayed host share.
    [Test]
    public void StageGasVolumeChanges_WithHostCalls_PassEveryCheck()
    {
        var result = AtmosReplayCheck.Run(CreateStageWorld, ChangeHostShares, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    [Test]
    public void CheckpointWithAStageShare_ContinuesToTheUninterruptedHash()
    {
        const int split = 50;
        using var straight = CreateStageWorld();
        using var first = CreateStageWorld();
        using var resumed = CreateStageWorld();
        for (int tick = 1; tick <= Ticks; tick++)
        {
            ChangeHostShares(straight, tick);
            straight.Tick();
        }

        for (int tick = 1; tick <= split; tick++)
        {
            ChangeHostShares(first, tick);
            first.Tick();
        }

        // The stage took 0.3 m³ at tick 45 and the host 0.4 m³ at tick 20, so the checkpoint carries both fields.
        float voxelVolume = first.Config.VoxelVolume;
        Assert.That(
            first.Simulations[0].GetVoxelGasVolume(new AtmosChunkHandle(Int3.Zero), 5),
            Is.EqualTo(voxelVolume - 0.4f - 0.3f).Within(1e-5));

        resumed.RestoreCheckpoint(first.CaptureCheckpoint());
        for (int tick = split + 1; tick <= Ticks; tick++)
        {
            ChangeHostShares(resumed, tick);
            resumed.Tick();
        }

        Assert.That(resumed.ComputeStateHash(), Is.EqualTo(straight.ComputeStateHash()));
    }

    private static AtmosWorld CreateStageWorld()
    {
        var world = AtmosReplayCheckTests.CreateWorld();
        var simulation = world.Simulations[0];
        var left = new AtmosChunkHandle(Int3.Zero);
        var right = AtmosReplayCheckTests.FedChunk;
        world.Solvers.Register(
            "tests/replay-check/stage-gas-volume",
            context =>
            {
                float sign = (context.TickCount % 40) switch
                {
                    5 => -1f,
                    25 => 1f,
                    _ => 0f
                };

                if (sign == 0f)
                    return;

                foreach ((var handle, ushort voxel, float volume) in new[] { (left, (ushort)5, 0.3f), (right, (ushort)6, 0.2f) })
                {
                    if (!context.Chunks(simulation).TryGet(handle, out var chunk))
                        continue;

                    var writer = chunk.BeginWrite([]);
                    writer.ChangeGasVolume(voxel, sign * volume);
                    writer.ApplyVoxel(voxel, 0, 0.01f, 0d);
                    writer.Complete();
                }
            });

        return world;
    }

    private static void ChangeHostShares(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var left = new AtmosChunkHandle(Int3.Zero);
        var right = AtmosReplayCheckTests.FedChunk;
        switch (tick)
        {
            case 20:
                simulation.ChangeVoxelGasVolume(left, 5, -0.4f, GasVolumeMode.Displace);
                simulation.SetVoxelGasVolume(right, 6, 0.5f, GasVolumeMode.Compress);
                break;
            case 55:
                simulation.ResetVoxelGasVolume(left, 5, GasVolumeMode.Compress);
                simulation.ChangeVoxelGasVolume(right, 6, 0.2f, GasVolumeMode.Delete);
                break;
            case 90:
                simulation.ResetVoxelGasVolume(right, 6, GasVolumeMode.Displace);
                break;
        }
    }

    private static void MoveTank(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var left = new AtmosChunkHandle(Int3.Zero);
        var right = AtmosReplayCheckTests.FedChunk;
        switch (tick)
        {
            case 10:
                simulation.ChangeVoxelGasVolume(left, 2, 1, 0, -0.5f, GasVolumeMode.Displace);
                break;
            case 30:
                simulation.MoveVoxelOccupiedVolume(left, 6, left, 7, 0.5f);
                break;
            case 50:
                simulation.MoveVoxelOccupiedVolume(left, 3, 1, 0, right, 0, 1, 0, 0.5f);
                break;
            case 80:
                simulation.MoveVoxelOccupiedVolume(right, 4, right, 5, 1f);
                break;
        }
    }

    private static void ChangeGasVolumes(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var left = new AtmosChunkHandle(Int3.Zero);
        var right = AtmosReplayCheckTests.FedChunk;
        switch (tick)
        {
            case 10:
                simulation.SetVoxelGasVolume(left, 5, 0.4f, GasVolumeMode.Compress);
                simulation.ChangeVoxelGasVolume(right, 6, -0.5f, GasVolumeMode.Displace);
                simulation.SetVoxelGasVolume(left, 3, 0f, GasVolumeMode.Delete);
                break;
            case 40:
                simulation.ChangeVoxelGasVolume(left, 1, 1, 0, 0.2f, GasVolumeMode.Compress);
                simulation.SetVoxelGasVolume(right, 3, 0, 0, 0.3f, GasVolumeMode.Displace);
                simulation.ChangeVoxelGasVolume(left, 7, -0.25f, GasVolumeMode.Delete);
                break;
            case 70:
                simulation.ResetVoxelGasVolume(left, 5, GasVolumeMode.Compress);
                simulation.ResetVoxelGasVolume(right, 6, GasVolumeMode.Displace);
                simulation.ResetVoxelGasVolume(left, 3, 0, 0, GasVolumeMode.Delete);
                // The voxel that the reset freed takes part of the push, as a moving displacer does.
                simulation.ChangeVoxelGasVolume(right, 2, -0.6f, GasVolumeMode.Displace);
                break;
        }
    }
}