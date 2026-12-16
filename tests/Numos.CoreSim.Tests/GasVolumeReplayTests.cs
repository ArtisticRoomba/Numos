using System.Text;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class GasVolumeReplayTests
{
    private static byte[] Write(AtmosOperation operation)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            AtmosReplayCodec.WriteOperation(writer, operation);
        }

        return stream.ToArray();
    }

    private static AtmosOperation Read(byte[] bytes, AtmosOperationCode code)
    {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        return AtmosReplayCodec.ReadOperation(reader, (ushort)code, 1024);
    }

    [Test]
    public void Codec_RoundTripsOpcode22InEachMode()
    {
        foreach (var mode in new[] { GasVolumeMode.Compress, GasVolumeMode.Displace, GasVolumeMode.Delete })
        {
            var operation = new SetVoxelOccupiedVolumeOperation(new Int3(1, -2, 3), 7, -0.375f, mode);

            Assert.That(Read(Write(operation), operation.Code), Is.EqualTo(operation));
        }
    }

    [Test]
    public void Codec_RoundTripsOpcode23()
    {
        var operation = new MoveVoxelOccupiedVolumeOperation(new Int3(1, -2, 3), 7, new Int3(-4, 5, 0), 63, 0.375f);

        Assert.That(Read(Write(operation), operation.Code), Is.EqualTo(operation));
    }

    // The mode is the last byte of the payload.
    [Test]
    public void Codec_RejectsAnUndefinedMode()
    {
        var operation = new SetVoxelOccupiedVolumeOperation(Int3.Zero, 7, 0.5f, GasVolumeMode.Delete);
        byte[] bytes = Write(operation);
        bytes[^1] = 3;

        Assert.Throws<InvalidDataException>(() => Read(bytes, operation.Code));
    }
}