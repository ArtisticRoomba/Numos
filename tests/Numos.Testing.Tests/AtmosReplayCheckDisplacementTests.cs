using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Testing.Tests;

[TestFixture]
public sealed class AtmosReplayCheckDisplacementTests
{
    private const int Ticks = 120;

    // The box crosses the edge between the two chunks, so the displaced gas lands on both sides. The run passes only
    // when replay, the .numos archive and the checkpoints all rerun the deposit from the recorded mode.
    [Test]
    public void BoxDisplacement_PassesEveryCheck()
    {
        var result = AtmosReplayCheck.Run(() => AtmosReplayCheckTests.CreateWorld(), ToggleWall, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    // The same wall as a voxel set, listed out of canonical order. Replay and the archive rerun one pooled deposit
    // from the recorded set.
    [Test]
    public void VoxelSetDisplacement_PassesEveryCheck()
    {
        var result = AtmosReplayCheck.Run(() => AtmosReplayCheckTests.CreateWorld(), ToggleWallVoxels, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    private static void ToggleWallVoxels(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var left = new AtmosChunkHandle(Int3.Zero);
        var right = new AtmosChunkHandle(Int3.PosX);
        AtmosCellRef[] wall =
        [
            simulation.GetCellRef(right, 8),
            simulation.GetCellRef(left, 7),
            simulation.GetCellRef(right, 4),
            simulation.GetCellRef(left, 11)
        ];

        switch (tick)
        {
            case 20:
            case 80:
                simulation.SetVoxelClassification(wall, VoxelClassification.RoomSolid, GasDisplacement.Displace);
                break;
            case 50:
                simulation.SetVoxelClassification(wall, new VoxelClassification(1), GasDisplacement.Delete);
                break;
        }
    }

    private static void ToggleWall(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var min = new Int3(3, 1, 0);
        var max = new Int3(4, 2, 0);
        switch (tick)
        {
            case 20:
            case 80:
                simulation.EditVoxelBox(
                    min,
                    max,
                    new AtmosVoxelBoxEdit
                    {
                        Classification = VoxelClassification.RoomSolid,
                        Displacement = GasDisplacement.Displace
                    });
                break;
            case 50:
                simulation.EditVoxelBox(min, max, new AtmosVoxelBoxEdit { Classification = new VoxelClassification(1) });
                break;
        }
    }
}
