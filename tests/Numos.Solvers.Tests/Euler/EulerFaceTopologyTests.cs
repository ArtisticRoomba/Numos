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
    public void OpenFaceCache_TracksBothEndsAcrossEditsReuseAndRestore()
    {
        using var world = new EulerTestWorld(new AtmosConfig(), new Int3(2, 2, 1));
        var simulation = world.Simulation;
        var west = world.AddChunk(default);
        var east = world.AddChunk(Int3.PosX);
        var cache = new EulerOpenFaceCache();

        (int West, int East) Check(bool open)
        {
            (int West, int East) ids = default;
            world.Run(context =>
            {
                var left = EulerTestWorld.Chunk(context, default);
                var right = EulerTestWorld.Chunk(context, Int3.PosX);
                ids = (left.DenseId, right.DenseId);
                Assert.That(cache.HasOpenFace(right, NegX, left), Is.EqualTo(open));
                Assert.That(cache.HasOpenFace(left, PosX, right), Is.EqualTo(open));
                Assert.That(EulerFaceTopology.HasOpenFace(left, PosX, right), Is.EqualTo(open));
            });

            return ids;
        }

        var ids = Check(true);
        simulation.SetVoxelClassification(west, 1, 1, 0, VoxelClassification.RoomSolid);
        Check(true);
        simulation.SetVoxelBlockedFaces(east, 0, 0, 0, VoxelFaces.NegX);
        Check(false);
        simulation.SetVoxelBlockedFaces(east, 0, 0, 0, VoxelFaces.None);
        simulation.SetVoxelBlockedFaces(west, 1, 0, 0, VoxelFaces.PosX);
        Check(false);
        simulation.SetVoxelBlockedFaces(west, 1, 0, 0, VoxelFaces.None);
        simulation.SetVoxelClassification(east, 0, 0, 0, VoxelClassification.RoomVoid);
        Check(false);
        simulation.SetVoxelClassification(east, 0, 0, 0, new VoxelClassification(1));
        Check(true);
        var checkpoint = simulation.CaptureCheckpoint();

        simulation.UnregisterChunk(east);
        east = world.AddChunk(Int3.PosX, VoxelClassification.RoomSolid);
        Assert.That(Check(false), Is.EqualTo(ids));
        simulation.UnregisterChunk(west);
        world.AddChunk(default, VoxelClassification.RoomSolid);
        Assert.That(Check(false), Is.EqualTo(ids));

        simulation.RestoreCheckpoint(checkpoint);
        Check(true);
    }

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
            var chunk = EulerTestWorld.Chunk(context, default);
            byte[] open = new byte[chunk.VoxelCount];
            byte[] voids = new byte[chunk.VoxelCount];
            EulerFaceTopology.Build(chunk, new TransportChunk?[6], open, voids);

            foreach (ushort voxelIndex in chunk.Solver.ActiveAirIndices)
            {
                var position = chunk.GetXyzInt3(voxelIndex);
                for (int direction = 0; direction < FaceDirections.Count; direction++)
                {
                    if (!EulerFaceTopology.IsOpen(open[voxelIndex], direction))
                        continue;

                    int neighbor = chunk.GetIndexUnsafe(position + FaceDirections.Offsets[direction]);
                    Assert.That(
                        EulerFaceTopology.IsOpen(open[neighbor], direction ^ 1),
                        Is.True,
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

        // The +X neighbour has air at (0,0,0) and solid at (0,1,0). The -Y neighbour is void everywhere. The other
        // faces have no chunk.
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

    [Test]
    public void Masks_CloseAFaceThatEitherSideBlocks_InsideTheChunk()
    {
        var dimensions = new Int3(4, 1, 1);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var handle = world.AddChunk(default);

        // The face 0|1 is blocked from its lower side, the face 2|3 from its upper side, and 1|2 stays open.
        world.Simulation.SetVoxelBlockedFaces(handle, 0, 0, 0, VoxelFaces.PosX);
        world.Simulation.SetVoxelBlockedFaces(handle, 3, 0, 0, VoxelFaces.NegX);

        byte[] open = new byte[4];
        byte[] voids = new byte[4];
        bool restricted = false;
        world.Run(context =>
            restricted = EulerFaceTopology.Build(EulerTestWorld.Chunk(context, default), new TransportChunk?[6], open, voids));

        Assert.Multiple(() =>
        {
            Assert.That(restricted, Is.True);
            Assert.That(open[0], Is.Zero, "voxel 0 blocks its only face");
            Assert.That(Bits(open[1]), Is.EqualTo(new[] { PosX }), "voxel 1");
            Assert.That(Bits(open[2]), Is.EqualTo(new[] { NegX }), "voxel 2");
            Assert.That(open[3], Is.Zero, "voxel 3 blocks its only face");
            Assert.That(voids, Is.All.Zero);
        });
    }

    [Test]
    public void Masks_CloseAFaceThatEitherSideBlocks_AcrossAChunkFace()
    {
        var dimensions = new Int3(2, 3, 1);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var west = world.AddChunk(default);
        var east = world.AddChunk(new Int3(1, 0, 0));
        ushort row0 = Index(1, 0, 0, dimensions);
        ushort row1 = Index(1, 1, 0, dimensions);
        ushort row2 = Index(1, 2, 0, dimensions);

        // Only the east chunk is restricted, so the west chunk must read the east masks.
        world.Simulation.SetVoxelBlockedFaces(east, 0, 1, 0, VoxelFaces.NegX);
        (byte[] WestOpen, byte[] EastOpen) first = BuildPair(world);

        world.Simulation.SetVoxelBlockedFaces(west, 1, 0, 0, VoxelFaces.PosX);
        (byte[] WestOpen, byte[] EastOpen) second = BuildPair(world);

        Assert.Multiple(() =>
        {
            Assert.That(EulerFaceTopology.IsOpen(first.WestOpen[row0], PosX), Is.True, "row 0 before the west mask");
            Assert.That(EulerFaceTopology.IsOpen(first.WestOpen[row1], PosX), Is.False, "row 1, east mask, west side");
            Assert.That(EulerFaceTopology.IsOpen(first.EastOpen[Index(0, 1, 0, dimensions)], NegX), Is.False, "row 1, east side");

            Assert.That(EulerFaceTopology.IsOpen(second.WestOpen[row0], PosX), Is.False, "row 0, west mask, west side");
            Assert.That(EulerFaceTopology.IsOpen(second.EastOpen[Index(0, 0, 0, dimensions)], NegX), Is.False, "row 0, east side");
            Assert.That(EulerFaceTopology.IsOpen(second.WestOpen[row2], PosX), Is.True, "row 2 stays open");
            Assert.That(EulerFaceTopology.IsOpen(second.EastOpen[Index(0, 2, 0, dimensions)], NegX), Is.True, "row 2, east side");
        });
    }

    [Test]
    public void Masks_ABlockedFaceTowardVoid_IsAWall()
    {
        var dimensions = new Int3(3, 1, 1);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var handle = world.AddChunk(default);
        world.AddChunk(new Int3(0, -1, 0), VoxelClassification.RoomVoid);
        world.Simulation.SetVoxelClassification(handle, Index(2, 0, 0, dimensions), VoxelClassification.RoomVoid);
        world.Simulation.SetVoxelBlockedFaces(handle, 1, 0, 0, VoxelFaces.PosX | VoxelFaces.NegY);

        byte[] open = new byte[3];
        byte[] voids = new byte[3];
        world.Run(context =>
        {
            var neighbors = new TransportChunk?[6];
            neighbors[NegY] = EulerTestWorld.Chunk(context, new Int3(0, -1, 0));
            EulerFaceTopology.Build(EulerTestWorld.Chunk(context, default), neighbors, open, voids);
        });

        Assert.Multiple(() =>
        {
            Assert.That(Bits(open[1]), Is.EqualTo(new[] { NegX }), "voxel 1 open faces");
            Assert.That(voids[1], Is.Zero, "the blocked faces toward void are walls");
            Assert.That(Bits(voids[0]), Is.EqualTo(new[] { NegY }), "voxel 0 still drains into the void chunk");
        });
    }

    [Test]
    public void HasOpenFace_IsFalseAcrossAFullyBlockedPlane_AndTrueWithOneOpenVoxel()
    {
        var dimensions = new Int3(2, 2, 2);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var west = world.AddChunk(default);
        world.AddChunk(new Int3(1, 0, 0));
        for (int z = 0; z < 2; z++)
        for (int y = 0; y < 2; y++)
            world.Simulation.SetVoxelBlockedFaces(west, 1, y, z, VoxelFaces.PosX);

        var sealedPlane = OpenFacePair(world);
        world.Simulation.SetVoxelBlockedFaces(west, 1, 1, 1, VoxelFaces.None);
        var oneOpen = OpenFacePair(world);

        Assert.Multiple(() =>
        {
            Assert.That(sealedPlane.FromWest, Is.False, "sealed, seen from the west chunk");
            Assert.That(sealedPlane.FromEast, Is.False, "sealed, seen from the east chunk");
            Assert.That(oneOpen.FromWest, Is.True, "one open voxel, seen from the west chunk");
            Assert.That(oneOpen.FromEast, Is.True, "one open voxel, seen from the east chunk");
        });
    }

    [Test]
    public void FaceFactors_EqualGetFaceFactorOnEveryMarkedFace()
    {
        var dimensions = new Int3(3, 3, 2);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        var handle = world.AddChunk(default);
        var east = world.AddChunk(new Int3(1, 0, 0));
        world.AddChunk(new Int3(0, 0, -1), VoxelClassification.RoomVoid);
        world.Simulation.SetVoxelClassification(handle, Index(0, 1, 0, dimensions), VoxelClassification.RoomSolid);
        world.Simulation.SetVoxelClassification(handle, Index(1, 2, 1, dimensions), VoxelClassification.RoomVoid);
        world.Simulation.SetVoxelPermeability(handle, 1, 1, 0, 0.25f);
        world.Simulation.SetVoxelPermeability(handle, 2, 0, 1, 0.5f);
        world.Simulation.SetVoxelBlockedFaces(handle, 1, 1, 1, VoxelFaces.NegX | VoxelFaces.PosY);
        world.Simulation.SetVoxelPermeability(east, 0, 2, 0, 0.1f);
        world.Simulation.SetVoxelBlockedFaces(east, 0, 1, 1, VoxelFaces.NegX);

        var workspace = new EulerChunkWorkspace();
        int marked = 0;
        int partial = 0;
        var failures = new List<string>();
        world.Run(context =>
        {
            var chunk = EulerTestWorld.Chunk(context, default);
            workspace.Bind(chunk, context.TickConfig);
            workspace.NeighborChunks[PosX] = EulerTestWorld.Chunk(context, new Int3(1, 0, 0));
            workspace.NeighborChunks[NegZ] = EulerTestWorld.Chunk(context, new Int3(0, 0, -1));
            workspace.BuildGeometry();

            var last = dimensions - new Int3(1, 1, 1);
            var view = chunk.Solver;
            foreach (ushort voxelIndex in view.ActiveAirIndices)
            {
                var position = chunk.GetXyzInt3(voxelIndex);
                int faces = workspace.OpenMask[voxelIndex] | workspace.VoidMask[voxelIndex];
                for (int direction = 0; direction < FaceDirections.Count; direction++)
                {
                    float cached = workspace.FaceFactors[voxelIndex * FaceDirections.Count + direction];
                    if ((faces & 1 << direction) == 0)
                    {
                        if (cached != 0f)
                            failures.Add($"voxel {voxelIndex} slot {direction}: unmarked face holds {cached}");

                        continue;
                    }

                    float expected = EulerFaceTopology.IsOnEdge(position, last, direction)
                        ? view.GetFaceFactor(
                            voxelIndex,
                            direction,
                            workspace.NeighborChunks[direction]!.Solver,
                            EulerFaceTopology.NeighborIndexAcrossFace(chunk, voxelIndex, direction))
                        : view.GetFaceFactor(voxelIndex, direction);

                    marked++;
                    if (expected < 1f)
                        partial++;

                    if (BitConverter.SingleToInt32Bits(cached) != BitConverter.SingleToInt32Bits(expected) || !(expected > 0f))
                        failures.Add($"voxel {voxelIndex} slot {direction}: cached {cached}, rule {expected}");
                }
            }
        });

        Assert.Multiple(() =>
        {
            Assert.That(workspace.RestrictedFaces, Is.True);
            Assert.That(failures, Is.Empty);
            Assert.That(marked, Is.GreaterThan(0));
            Assert.That(partial, Is.GreaterThan(0), "no face had a factor below 1");
        });
    }

    [Test]
    public void FaceFactors_StayEmptyForOpenGeometry()
    {
        var dimensions = new Int3(2, 2, 2);
        using var world = new EulerTestWorld(new AtmosConfig(), dimensions);
        world.AddChunk(default);
        world.AddChunk(new Int3(1, 0, 0));
        var workspace = new EulerChunkWorkspace();
        world.Run(context =>
        {
            workspace.Bind(EulerTestWorld.Chunk(context, default), context.TickConfig);
            workspace.NeighborChunks[PosX] = EulerTestWorld.Chunk(context, new Int3(1, 0, 0));
            workspace.BuildGeometry();
        });

        Assert.Multiple(() =>
        {
            Assert.That(workspace.RestrictedFaces, Is.False);
            Assert.That(workspace.FaceFactors, Is.Empty);
        });
    }

    private static (byte[] WestOpen, byte[] EastOpen) BuildPair(EulerTestWorld world)
    {
        byte[] westOpen = new byte[6];
        byte[] eastOpen = new byte[6];
        world.Run(context =>
        {
            var west = EulerTestWorld.Chunk(context, default);
            var east = EulerTestWorld.Chunk(context, new Int3(1, 0, 0));
            var westNeighbors = new TransportChunk?[6];
            westNeighbors[PosX] = east;
            var eastNeighbors = new TransportChunk?[6];
            eastNeighbors[NegX] = west;
            EulerFaceTopology.Build(west, westNeighbors, westOpen, new byte[6]);
            EulerFaceTopology.Build(east, eastNeighbors, eastOpen, new byte[6]);
        });

        return (westOpen, eastOpen);
    }

    private static (bool FromWest, bool FromEast) OpenFacePair(EulerTestWorld world)
    {
        bool fromWest = false;
        bool fromEast = false;
        world.Run(context =>
        {
            var west = EulerTestWorld.Chunk(context, default);
            var east = EulerTestWorld.Chunk(context, new Int3(1, 0, 0));
            fromWest = EulerFaceTopology.HasOpenFace(west, PosX, east);
            fromEast = EulerFaceTopology.HasOpenFace(east, NegX, west);
        });

        return (fromWest, fromEast);
    }

    private static ushort Index(int x, int y, int z, Int3 dimensions)
    {
        return (ushort)(x + dimensions.X * (y + dimensions.Y * z));
    }

    private static int[] Bits(byte mask)
    {
        return Enumerable.Range(0, 6).Where(bit => (mask & 1 << bit) != 0).ToArray();
    }
}