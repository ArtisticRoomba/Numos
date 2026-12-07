using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

public class EulerFaceTopologyTests
{
    private const int NegX = 0;
    private const int PosX = 1;
    private const int NegY = 2;
    private const int PosY = 3;
    private const int NegZ = 4;
    private const int PosZ = 5;

    [Test]
    public void Masks_ClassifySolidVoidAndChunkEdgeFaces()
    {
        var dimensions = new Int3(3, 3, 3);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var handle = world.AddChunk(default);
        ushort solid = Index(0, 1, 1, dimensions);
        ushort sink = Index(2, 1, 1, dimensions);
        world.Simulation.SetVoxelClassification(handle, solid, VoxelClassification.RoomSolid);
        world.Simulation.SetVoxelClassification(handle, sink, VoxelClassification.RoomVoid);

        byte[] open = new byte[27];
        byte[] voids = new byte[27];
        world.Run(context =>
            EulerFaceTopology.Build(EulerTestWorld.Chunk(context, default), new TransportChunk?[6], open, voids));

        ushort centre = Index(1, 1, 1, dimensions);
        ushort corner = Index(0, 0, 0, dimensions);
        Assert.Multiple(() =>
        {
            Assert.That(Bits(open[centre]), Is.EqualTo(new[] { NegY, PosY, NegZ, PosZ }), "centre open faces");
            Assert.That(Bits(voids[centre]), Is.EqualTo(new[] { PosX }), "centre void faces");

            Assert.That(Bits(open[corner]), Is.EqualTo(new[] { PosX, PosY, PosZ }), "corner open faces");
            Assert.That(voids[corner], Is.Zero, "corner void faces");

            Assert.That(open[solid], Is.Zero);
            Assert.That(voids[solid], Is.Zero);
            Assert.That(open[sink], Is.Zero);
            Assert.That(voids[sink], Is.Zero);

            // The air voxel below the solid one sees a wall above it, not an open or void face.
            ushort belowSolid = Index(0, 0, 1, dimensions);
            Assert.That(EulerFaceTopology.IsOpen(open[belowSolid], PosY), Is.False);
            Assert.That(EulerFaceTopology.IsVoid(voids[belowSolid], PosY), Is.False);
            Assert.That(EulerFaceTopology.IsOpen(open[belowSolid], PosX), Is.True);
        });
    }

    [Test]
    public void Masks_AgreeAcrossEverySharedFace()
    {
        var dimensions = new Int3(4, 3, 2);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var handle = world.AddChunk(default);
        world.Simulation.SetVoxelClassification(handle, Index(1, 1, 0, dimensions), VoxelClassification.RoomSolid);
        world.Simulation.SetVoxelClassification(handle, Index(2, 2, 1, dimensions), VoxelClassification.RoomVoid);

        world.Run(context =>
        {
            TransportChunk chunk = EulerTestWorld.Chunk(context, default);
            byte[] open = new byte[chunk.VoxelCount];
            byte[] voids = new byte[chunk.VoxelCount];
            EulerFaceTopology.Build(chunk, new TransportChunk?[6], open, voids);

            foreach (ushort voxelIndex in chunk.Solver.ActiveAirIndices)
            {
                Int3 position = chunk.GetXyzInt3(voxelIndex);
                for (int direction = 0; direction < FaceDirections.Count; direction++)
                {
                    if (!EulerFaceTopology.IsOpen(open[voxelIndex], direction))
                        continue;

                    int neighbor = chunk.GetIndexUnsafe(position + FaceDirections.Offsets[direction]);
                    Assert.That(
                        EulerFaceTopology.IsOpen(open[neighbor], direction ^ 1), Is.True,
                        $"voxel {voxelIndex} sees {neighbor} open in slot {direction}, but not the reverse");
                }
            }
        });
    }

    [Test]
    public void Masks_ClassifyFacesIntoNeighbouringChunks()
    {
        var dimensions = new Int3(2, 2, 2);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        world.AddChunk(default);

        // +X neighbour: air at (0,0,0), solid at (0,1,0). -Y neighbour: void everywhere. No chunk on the other faces.
        var east = world.AddChunk(new Int3(1, 0, 0));
        world.Simulation.SetVoxelClassification(east, Index(0, 1, 0, dimensions), VoxelClassification.RoomSolid);
        world.AddChunk(new Int3(0, -1, 0), VoxelClassification.RoomVoid);

        byte[] open = new byte[8];
        byte[] voids = new byte[8];
        TransportChunk chunk = null!;
        world.Run(context =>
        {
            chunk = EulerTestWorld.Chunk(context, default);
            var neighbors = new TransportChunk?[6];
            neighbors[PosX] = EulerTestWorld.Chunk(context, new Int3(1, 0, 0));
            neighbors[NegY] = EulerTestWorld.Chunk(context, new Int3(0, -1, 0));
            EulerFaceTopology.Build(chunk, neighbors, open, voids);
        });

        ushort lowEast = Index(1, 0, 0, dimensions);
        ushort highEast = Index(1, 1, 0, dimensions);
        Assert.Multiple(() =>
        {
            Assert.That(EulerFaceTopology.IsOpen(open[lowEast], PosX), Is.True, "air across the +X face");
            Assert.That(EulerFaceTopology.IsOpen(open[highEast], PosX), Is.False, "solid across the +X face");
            Assert.That(EulerFaceTopology.IsVoid(voids[highEast], PosX), Is.False, "solid across the +X face");
            Assert.That(EulerFaceTopology.IsVoid(voids[lowEast], NegY), Is.True, "void across the -Y face");
            Assert.That(EulerFaceTopology.IsOpen(open[lowEast], NegX), Is.True, "interior face");
            Assert.That(EulerFaceTopology.IsOpen(open[lowEast], NegZ), Is.False, "no chunk across the -Z face");
            Assert.That(EulerFaceTopology.IsOpen(open[lowEast], PosZ), Is.True, "interior face");

            Assert.That(
                EulerFaceTopology.NeighborIndexAcrossFace(chunk, lowEast, PosX),
                Is.EqualTo(Index(0, 0, 0, dimensions)));

            Assert.That(
                EulerFaceTopology.NeighborIndexAcrossFace(chunk, Index(0, 0, 1, dimensions), NegX),
                Is.EqualTo(Index(1, 0, 1, dimensions)));

            Assert.That(
                EulerFaceTopology.NeighborIndexAcrossFace(chunk, lowEast, NegY),
                Is.EqualTo(Index(1, 1, 0, dimensions)));

            Assert.That(
                EulerFaceTopology.NeighborIndexAcrossFace(chunk, Index(0, 1, 1, dimensions), PosZ),
                Is.EqualTo(Index(0, 1, 0, dimensions)));
        });
    }

    private static ushort Index(int x, int y, int z, Int3 dimensions)
    {
        return (ushort)(x + dimensions.X * (y + dimensions.Y * z));
    }

    private static int[] Bits(byte mask)
    {
        return Enumerable.Range(0, 6).Where(bit => (mask & (1 << bit)) != 0).ToArray();
    }
}
