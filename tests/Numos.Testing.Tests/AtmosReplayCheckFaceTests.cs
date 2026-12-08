using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Testing.Tests;

[TestFixture]
public sealed class AtmosReplayCheckFaceTests
{
    private const int Ticks = 120;

    // The built-in stages read the face edits, so this test covers the recording, the archive and the checkpoints with
    // faces in the state. A face edit that replayed differently, or a field the archive dropped, would fail one of the
    // checks.
    [Test]
    public void FaceEdits_PassEveryCheck()
    {
        var result = AtmosReplayCheck.Run(() => AtmosReplayCheckTests.CreateWorld(), ToggleFaces, Ticks);

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    private static void ToggleFaces(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var left = new AtmosChunkHandle(Int3.Zero);
        switch (tick)
        {
            case 10:
                simulation.SetVoxelBlockedFaces(left, 3, VoxelFaces.PosX);
                simulation.SetVoxelPermeability(AtmosReplayCheckTests.FedChunk, 4, 0.3f);
                break;
            case 40:
                simulation.EditVoxelBox(
                    new Int3(0, 1, 0),
                    new Int3(5, 1, 0),
                    new AtmosVoxelBoxEdit { BlockedFaces = VoxelFaces.NegY, Permeability = 0.6f });
                break;
            case 70:
                simulation.SetVoxelBlockedFaces(left, 3, VoxelFaces.None);
                simulation.SetVoxelPermeability(AtmosReplayCheckTests.FedChunk, 4, VoxelPermeability.Open);
                break;
        }
    }
}
