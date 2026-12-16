using System.Buffers.Binary;
using System.Text;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Serialization.Tests;

[TestFixture]
public sealed class ReplaySimulationNamesSectionTests
{
    // The section count is after the magic (8), the container version (2), and the content kind (2).
    private const int SectionCountOffset = 12;
    // Section id (2), flags (2), and length (8) are before the name count (4) and the first entry.
    private const int FirstEntryOffset = 12 + 4;

    private static readonly AtmosSimulationId Deck = new(0, 1);
    private static readonly AtmosSimulationId DeckReused = new(0, 2);
    private static readonly AtmosSimulationId Cargo = new(3, 1);

    [Test]
    public void RoundTrip_PreservesNamesIncludingNonAsciiAndReusedIndexes()
    {
        var expected = new Dictionary<AtmosSimulationId, string>
        {
            [Deck] = "Deck",
            [DeckReused] = "Pont d'équipage 甲板",
            [Cargo] = "",
        };

        var restored =
            NumosWorldReplaySerializer.Deserialize(new MemoryStream(Serialize(Document() with { SimulationNames = expected })));

        Assert.That(restored.SimulationNames, Is.Not.Null);
        Assert.That(restored.SimulationNames, Has.Count.EqualTo(expected.Count));
        foreach (var (id, name) in expected)
            Assert.That(restored.SimulationNames![id], Is.EqualTo(name));
    }

    [Test]
    public void RoundTrip_ThroughANonSeekableDestination_MatchesTheSeekableBytes()
    {
        var document = Document() with
        {
            SimulationNames = new Dictionary<AtmosSimulationId, string> { [Deck] = "Deck", [Cargo] = "Cargo" }
        };

        using var inner = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(new NonSeekableStream(inner), document);

        Assert.That(inner.ToArray(), Is.EqualTo(Serialize(document)));
    }

    [Test]
    public void NullAndEmptyNames_WriteTheSameNamelessBytes()
    {
        var document = Document();
        byte[] withNull = Serialize(document with { SimulationNames = null });
        byte[] withEmpty = Serialize(document with { SimulationNames = new Dictionary<AtmosSimulationId, string>() });

        Assert.Multiple(() =>
        {
            Assert.That(withEmpty, Is.EqualTo(withNull));
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(withNull.AsSpan(SectionCountOffset)), Is.EqualTo(3u));
            Assert.That(NumosWorldReplaySerializer.Deserialize(new MemoryStream(withNull)).SimulationNames, Is.Null);
        });
    }

    [Test]
    public void Names_AreAnOptionalSectionAfterTheUnchangedPayload()
    {
        var document = Document();
        byte[] plain = Serialize(document);
        byte[] named = Serialize(document with { SimulationNames = Names() });
        byte[] prefix = named[..plain.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(SectionCountOffset), 3u);

        Assert.Multiple(() =>
        {
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(named.AsSpan(SectionCountOffset)), Is.EqualTo(4u));
            Assert.That(prefix, Is.EqualTo(plain));
            // A reader that does not know section 5 ignores it, because the serializer does not set the required flag.
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(named.AsSpan(plain.Length)), Is.EqualTo((ushort)5));
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(named.AsSpan(plain.Length + 2)), Is.Zero);
            Assert.That(
                BinaryPrimitives.ReadUInt64LittleEndian(named.AsSpan(plain.Length + 4)),
                Is.EqualTo((ulong)(named.Length - plain.Length - 12)));
        });
    }

    [Test]
    public void Entries_AreWrittenInAscendingIdOrderWhateverTheEnumerationOrder()
    {
        var document = Document();
        byte[] ascending = Serialize(
            document with
            {
                SimulationNames = new Dictionary<AtmosSimulationId, string> { [Deck] = "a", [DeckReused] = "b", [Cargo] = "c" },
            });

        byte[] descending = Serialize(
            document with
            {
                SimulationNames = new Dictionary<AtmosSimulationId, string> { [Cargo] = "c", [DeckReused] = "b", [Deck] = "a" },
            });

        Assert.That(descending, Is.EqualTo(ascending));
    }

    [Test]
    public void Names_AfterAHashTrail_RoundTripAsTheLastSection()
    {
        var document = Document(hashInterval: 3);
        int trailLength = Serialize(document).Length;
        int plainLength = Serialize(Document()).Length;
        byte[] named = Serialize(document with { SimulationNames = Names() });
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(named));

        Assert.Multiple(() =>
        {
            Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(named.AsSpan(SectionCountOffset)), Is.EqualTo(5u));
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(named.AsSpan(plainLength)), Is.EqualTo((ushort)4));
            Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(named.AsSpan(trailLength)), Is.EqualTo((ushort)5));
            Assert.That(document.Replay.Recording.Hashes, Has.Count.EqualTo(4));
            Assert.That(restored.Replay.Recording.Hashes, Is.EqualTo(document.Replay.Recording.Hashes));
            Assert.That(restored.SimulationNames, Has.Count.EqualTo(2));
            Assert.That(restored.SimulationNames![Deck], Is.EqualTo("Deck"));
            Assert.That(restored.SimulationNames[DeckReused], Is.EqualTo("Deck 2"));
        });
    }

    [Test]
    public void Deserialize_RejectsKeysThatAreNotStrictlyAscendingOrValid()
    {
        byte[] named = Serialize(Document() with { SimulationNames = Names() });
        int entry0 = Serialize(Document()).Length + FirstEntryOffset;
        int generation0 = entry0 + sizeof(int);
        int entry1 = entry0 + 12 + Encoding.UTF8.GetByteCount("Deck");
        int generation1 = entry1 + sizeof(int);

        byte[] unsorted = named.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(unsorted.AsSpan(generation0), 3u);

        byte[] duplicate = named.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(duplicate.AsSpan(generation1), 1u);

        byte[] generationZero = named.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(generationZero.AsSpan(generation0), 0u);

        byte[] negativeIndex = named.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(negativeIndex.AsSpan(entry0), -1);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(unsorted)),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("ascending"));

            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(duplicate)),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("ascending"));

            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(generationZero)),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("invalid simulation id"));

            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(negativeIndex)),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("invalid simulation id"));
        });
    }

    [Test]
    public void Deserialize_RejectsACountThatDoesNotMatchTheSection()
    {
        byte[] named = Serialize(Document() with { SimulationNames = Names() });
        int count = Serialize(Document()).Length + 12;

        byte[] tooMany = named.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(tooMany.AsSpan(count), uint.MaxValue);

        byte[] tooFew = named.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(tooFew.AsSpan(count), 1u);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(tooMany)),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("simulation name count"));

            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(tooFew)),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("trailing data"));
        });
    }

    [Test]
    public void Deserialize_RejectsANameLongerThanTheStringLimit()
    {
        var options = new NumosReplayReadOptions { MaxStringBytes = 64 };
        byte[] plain = Serialize(Document());
        byte[] named = Serialize(
            Document() with { SimulationNames = new Dictionary<AtmosSimulationId, string> { [Deck] = new string('x', 100) } });

        Assert.Multiple(() =>
        {
            Assert.That(() => NumosWorldReplaySerializer.Deserialize(new MemoryStream(plain), options), Throws.Nothing);
            Assert.That(
                () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(named), options),
                Throws.TypeOf<InvalidDataException>().With.Message.Contains("string byte"));
        });
    }

    [Test]
    public void Deserialize_RejectsADuplicateNamesSection()
    {
        byte[] plain = Serialize(Document());
        byte[] named = Serialize(Document() with { SimulationNames = Names() });
        byte[] twice = [.. named, .. named[plain.Length..]];
        BinaryPrimitives.WriteUInt32LittleEndian(twice.AsSpan(SectionCountOffset), 5u);

        Assert.That(
            () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(twice)),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("duplicate simulation names"));
    }

    [Test]
    public void Serialize_RejectsAnInvalidKeyBeforeWritingAnything()
    {
        var document = Document();
        var cases = new[]
        {
            default(AtmosSimulationId),
            new AtmosSimulationId(-1, 5),
            new AtmosSimulationId(2, 0),
        };

        foreach (var key in cases)
        {
            using var stream = new MemoryStream();
            var named = document with
            {
                SimulationNames = new Dictionary<AtmosSimulationId, string> { [Deck] = "Deck", [key] = "Bad" }
            };

            Assert.That(() => NumosWorldReplaySerializer.Serialize(stream, named), Throws.ArgumentException, key.ToString());
            Assert.That(stream.Length, Is.Zero, key.ToString());
        }
    }

    [Test]
    public void Serialize_RejectsANullNameBeforeWritingAnything()
    {
        using var stream = new MemoryStream();
        var named = Document() with { SimulationNames = new Dictionary<AtmosSimulationId, string> { [Deck] = null! } };

        Assert.That(() => NumosWorldReplaySerializer.Serialize(stream, named), Throws.ArgumentException);
        Assert.That(stream.Length, Is.Zero);
    }

    private static Dictionary<AtmosSimulationId, string> Names()
    {
        return new Dictionary<AtmosSimulationId, string> { [Deck] = "Deck", [DeckReused] = "Deck 2" };
    }

    private static NumosWorldReplayDocument Document(int hashInterval = 0)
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
            new NumosReplayMetadata("Simulation names", DateTimeOffset.UnixEpoch, "tests", "1", "1"),
            timeline.CaptureReplay());
    }

    private static byte[] Serialize(NumosWorldReplayDocument document)
    {
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, document);
        return stream.ToArray();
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