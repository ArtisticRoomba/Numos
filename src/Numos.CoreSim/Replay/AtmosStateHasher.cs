using System.Buffers.Binary;
using System.IO.Hashing;

namespace Numos.CoreSim.Replay;

// This struct is the XxHash3 (64-bit, seed 0) core of StateHashSink. State hashes must go through StateHashSink, so
// they see the wire bytes. Integers are little-endian, and floats are their raw IEEE bits. Do not hash CLR identities
// or pool capacity. The struct holds a reference to the current hash, so each copy of it writes to the same hash.
internal readonly struct AtmosStateHasher
{
    private readonly XxHash3 _hash;

    public AtmosStateHasher()
    {
        _hash = new XxHash3();
    }

    // This constructor continues from the state of the hash. To start an empty hash, reset the hash first.
    internal AtmosStateHasher(XxHash3 hash)
    {
        _hash = hash;
    }

    internal XxHash3 Hash => _hash;

    internal ulong Value => _hash.GetCurrentHashAsUInt64();

    internal void AddByte(byte value)
    {
        _hash.Append([value]);
    }

    internal void AddBytes(ReadOnlySpan<byte> bytes)
    {
        _hash.Append(bytes);
    }

    internal void Add(bool value)
    {
        AddByte(value ? (byte)1 : (byte)0);
    }

    internal void Add(float value)
    {
        Add(BitConverter.SingleToInt32Bits(value));
    }

    internal void Add(int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        _hash.Append(bytes);
    }

    internal void Add(ulong value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
        _hash.Append(bytes);
    }
}
