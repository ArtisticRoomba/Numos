using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

public class EulerSpeciesDiffusionTests
{
    [TestCase(4, 3, 2, 1, false)]
    [TestCase(4, 3, 2, 2, true)]
    [TestCase(5, 4, 3, 3, false)]
    [TestCase(5, 4, 3, 4, true)]
    [TestCase(1, 5, 3, 5, true)]
    [TestCase(3, 1, 4, 6, true)]
    [TestCase(3, 3, 1, 7, true)]
    [TestCase(1, 1, 1, 8, true)]
    [TestCase(2, 2, 2, 9, true)]
    public void ClassifyNeighbors_MatchesTheRoomMapResolution(
        int width, int height, int depth, int seed, bool withNeighborChunks)
    {
        var random = new Random(seed);
        using var world = new EulerTestWorld(new AtmosConfig(), new Int3(width, height, depth));
        RandomizeRooms(world.Host(world.AddChunk(default)), random);
        if (withNeighborChunks)
        {
            for (int direction = 0; direction < FaceDirections.Count; direction++)
                RandomizeRooms(world.Host(world.AddChunk(FaceDirections.Offsets[direction])), random);
        }

        world.Run(context => AssertClassification(context, withNeighborChunks));
    }

    private static void AssertClassification(EulerStageContext context, bool withNeighborChunks)
    {
        var chunk = EulerTestWorld.Chunk(context, default);
        var neighbors = new TransportChunk?[FaceDirections.Count];
        if (withNeighborChunks)
        {
            for (int direction = 0; direction < neighbors.Length; direction++)
                neighbors[direction] = EulerTestWorld.Chunk(context, FaceDirections.Offsets[direction]);
        }

        byte[] open = new byte[chunk.VoxelCount];
        byte[] voids = new byte[chunk.VoxelCount];
        EulerFaceTopology.Build(chunk, neighbors, open, voids);

        var actual = new DiffusionWorkspace();
        actual.InitializeRetained(chunk);
        var view = chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        EulerSpeciesDiffusion.ClassifyNeighbors(chunk, open, voids, ref actual, 0, activeAir.Length);

        Span<ushort> expectedIndices = stackalloc ushort[AtmosSolverChunk.NeighborDirectionCount];
        Span<AtmosVoxelNeighborKind> expectedKinds = stackalloc AtmosVoxelNeighborKind[AtmosSolverChunk.NeighborDirectionCount];
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int expectedCount = view.ResolveNeighbors(chunk.GetXyzInt3(voxelIndex), expectedIndices, expectedKinds);
            int slotBase = activeIndex * FaceDirections.Count;
            Assert.That(actual.NeighborCounts[voxelIndex], Is.EqualTo(expectedCount), $"count of voxel {voxelIndex}");
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                int slot = slotBase + direction;
                Assert.That(
                    actual.NeighborKinds[slot],
                    Is.EqualTo(expectedKinds[direction]),
                    $"kind of voxel {voxelIndex}, direction {direction}");

                if (expectedKinds[direction] != AtmosVoxelNeighborKind.Blocked)
                {
                    Assert.That(
                        actual.NeighborIndices[slot],
                        Is.EqualTo(expectedIndices[direction]),
                        $"index of voxel {voxelIndex}, direction {direction}");
                }
            }
        }
    }

    private static void RandomizeRooms(HostChunk chunk, Random random)
    {
        int[] rooms = chunk.VoxelRoomMap;
        for (int index = 0; index < chunk.VoxelCount; index++)
        {
            int roll = random.Next(10);
            if (roll < 2)
                rooms[index] = VoxelClassification.RoomSolid;
            else if (roll < 4)
                rooms[index] = VoxelClassification.RoomVoid;
        }

        chunk.RebuildActiveAirIndices();
    }
}