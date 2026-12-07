using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

public class FaceGasChannelsTests
{
    [Test]
    public void Maps_FollowGasIdsAcrossDifferentChannelOrders()
    {
        using var world = new EulerTestWorld(new AtmosConfig(), new Int3(2, 2, 2));
        world.AddChannels(world.AddChunk(new Int3(0, 0, 0)), 1, 2, 3);
        world.AddChannels(world.AddChunk(new Int3(0, 1, 0)), 3, 1, 4, 5);

        int[] ownToNeighbor = [];
        int[] neighborToOwn = [];
        world.Run(context =>
        {
            AtmosSolverChunk own = EulerTestWorld.Chunk(context, new Int3(0, 0, 0)).Solver;
            AtmosSolverChunk across = EulerTestWorld.Chunk(context, new Int3(0, 1, 0)).Solver;
            int stride = Math.Max(own.ColumnCount, across.ColumnCount);
            Span<int> scratch = stackalloc int[FaceGasChannels.GetScratchLength(stride)];
            var channels = new FaceGasChannels(own, stride, scratch);
            ownToNeighbor = channels.OwnToNeighbor(3, in across).ToArray();
            neighborToOwn = channels.NeighborToOwn(3, in across).ToArray();
        });

        Assert.Multiple(() =>
        {
            Assert.That(ownToNeighbor, Is.EqualTo(new[] { 1, -1, 0 }));
            Assert.That(neighborToOwn, Is.EqualTo(new[] { 2, 0, -1, -1 }));
        });
    }

    [Test]
    public void Maps_KeepEveryDirectionApart()
    {
        using var world = new EulerTestWorld(new AtmosConfig(), new Int3(2, 2, 2));
        world.AddChannels(world.AddChunk(new Int3(0, 0, 0)), 1, 2);
        world.AddChannels(world.AddChunk(new Int3(1, 0, 0)), 2);
        world.AddChannels(world.AddChunk(new Int3(-1, 0, 0)), 1, 2);

        int[] eastOut = [];
        int[] westOut = [];
        int[] eastOutAgain = [];
        int[] eastIn = [];
        int[] westIn = [];
        world.Run(context =>
        {
            AtmosSolverChunk own = EulerTestWorld.Chunk(context, new Int3(0, 0, 0)).Solver;
            AtmosSolverChunk eastView = EulerTestWorld.Chunk(context, new Int3(1, 0, 0)).Solver;
            AtmosSolverChunk westView = EulerTestWorld.Chunk(context, new Int3(-1, 0, 0)).Solver;
            Span<int> scratch = stackalloc int[FaceGasChannels.GetScratchLength(2)];
            var channels = new FaceGasChannels(own, 2, scratch);
            eastOut = channels.OwnToNeighbor(1, in eastView).ToArray();
            westOut = channels.OwnToNeighbor(0, in westView).ToArray();
            eastOutAgain = channels.OwnToNeighbor(1, in eastView).ToArray();
            eastIn = channels.NeighborToOwn(1, in eastView).ToArray();
            westIn = channels.NeighborToOwn(0, in westView).ToArray();
        });

        Assert.Multiple(() =>
        {
            Assert.That(eastOut, Is.EqualTo(new[] { -1, 0 }));
            Assert.That(westOut, Is.EqualTo(new[] { 0, 1 }));
            Assert.That(eastOutAgain, Is.EqualTo(eastOut));
            Assert.That(eastIn, Is.EqualTo(new[] { 1 }));
            Assert.That(westIn, Is.EqualTo(new[] { 0, 1 }));
        });
    }
}
