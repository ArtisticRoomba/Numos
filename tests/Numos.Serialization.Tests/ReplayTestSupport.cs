using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Serialization.Tests;

internal static class ReplayTestSupport
{
    internal static NumosWorldReplayDocument RecordDocument(string title, int hashInterval)
    {
        var config = new AtmosConfig { GasRegistry = [new GasProperties { Name = "Air" }] }.WithTransport(0, 0.02f);
        using var world = new AtmosWorld(config);
        var simulation = world.CreateSimulation(2, 2, 1);
        var chunk = simulation.CreateAndRegisterChunk(Int3.Zero);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.AddGasToVoxel(chunk, 0, 0, 2f, 300f);

        var timeline = new AtmosWorldReplayTimeline(world, 0.005, new AtmosRecordingOptions { HashInterval = hashInterval });
        for (int tick = 1; tick <= 13; tick++)
        {
            world.Tick();
            timeline.ObserveLiveState();
            if (tick is 2 or 7)
                simulation.AddGasToVoxel(chunk, 3, 0, 0.5f, 295f);
        }

        return new NumosWorldReplayDocument(
            new NumosReplayMetadata(title, DateTimeOffset.UnixEpoch, "tests", "1", "1"),
            timeline.CaptureReplay());
    }

    internal static byte[] Serialize(NumosWorldReplayDocument document)
    {
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, document);
        return stream.ToArray();
    }

    internal static byte[] SerializeNonSeekable(NumosWorldReplayDocument document)
    {
        using var inner = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(new NonSeekableStream(inner), document);
        return inner.ToArray();
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
