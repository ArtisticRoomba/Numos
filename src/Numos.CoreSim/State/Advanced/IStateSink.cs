using System.IO.Hashing;
using Numos.CoreSim.Replay;

namespace Numos.CoreSim.State.Advanced;

/// <summary>
///     Receives a serializable value as a stream of framed fields and primitives.
/// </summary>
/// <remarks>
///     <para>
///         Generated <see cref="INumosState{TSelf}.WriteState{TSink}" /> walkers drive a sink, and one walk serves
///         every consumer. <see cref="StateHashSink" /> hashes it, and a binary sink writes it. Hash and bytes come from
///         the same calls, so a field cannot reach one and miss the other.
///     </para>
///     <para>
///         The call shape is fixed. Each value is bracketed by <see cref="BeginObject" /> and <see cref="EndObject" />.
///         Inside it, each field is <see cref="BeginField" />, its payload, then <see cref="EndField" />, in ascending
///         id order. Collections write <see cref="WriteCount" /> followed by their elements. A nullable value
///         writes a <see cref="WriteBoolean" /> presence flag before the value. A binary sink can therefore
///         length-prefix each field and object, and a reader can skip ids it does not know.
///     </para>
///     <para>
///         Implement this on a struct and pass it by <see langword="ref" />. Walkers take
///         <c>where TSink : struct, IStateSink</c>, so calls are constrained and never box.
///     </para>
/// </remarks>
public interface IStateSink
{
    /// <summary>
    ///     Starts a serializable value, top-level or nested.
    /// </summary>
    void BeginObject();

    /// <summary>
    ///     Ends the value started by the matching <see cref="BeginObject" />.
    /// </summary>
    void EndObject();

    /// <summary>
    ///     Starts the payload of the field with <paramref name="id" />.
    /// </summary>
    /// <param name="id">The field id, from <see cref="NumosState.FieldId" />.</param>
    void BeginField(int id);

    /// <summary>
    ///     Ends the payload started by the matching <see cref="BeginField" />.
    /// </summary>
    void EndField();

    /// <summary>
    ///     Writes the element or entry count that precedes a collection's contents.
    /// </summary>
    /// <param name="count">The number of elements or entries that follow.</param>
    void WriteCount(int count);

    /// <summary>
    ///     Writes a <see langword="bool" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteBoolean(bool value);

    /// <summary>
    ///     Writes a <see langword="byte" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteByte(byte value);

    /// <summary>
    ///     Writes an <see langword="sbyte" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteSByte(sbyte value);

    /// <summary>
    ///     Writes a <see langword="short" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteInt16(short value);

    /// <summary>
    ///     Writes a <see langword="ushort" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteUInt16(ushort value);

    /// <summary>
    ///     Writes an <see langword="int" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteInt32(int value);

    /// <summary>
    ///     Writes a <see langword="uint" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteUInt32(uint value);

    /// <summary>
    ///     Writes a <see langword="long" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteInt64(long value);

    /// <summary>
    ///     Writes a <see langword="ulong" />.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteUInt64(ulong value);

    /// <summary>
    ///     Writes a <see langword="float" /> by its exact bits.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteSingle(float value);

    /// <summary>
    ///     Writes a <see langword="double" /> by its exact bits.
    /// </summary>
    /// <param name="value">The value.</param>
    void WriteDouble(double value);

    /// <summary>
    ///     Writes a non-null string.
    /// </summary>
    /// <param name="value">The value. Nullable strings are written as a presence flag followed by this call.</param>
    void WriteString(string value);

    /// <summary>
    ///     Writes a run of fixed-size elements in one call, each little-endian, with no count.
    /// </summary>
    /// <param name="elements">The elements' bytes in native byte order.</param>
    /// <param name="elementSize">The size of one element in bytes. <paramref name="elements" /> is a whole number of them.</param>
    /// <remarks>
    ///     This method is the bulk path for primitive arrays such as per-voxel chunk data. It gives the same bytes as a
    ///     write of each element on its own, so it is only a speedup. Sinks swap the bytes of each element on a
    ///     big-endian host. That is correct only for primitives and enums of primitives, and generated code gives no
    ///     other types here. Callers that write a collection write its count first.
    /// </remarks>
    void WriteElements(ReadOnlySpan<byte> elements, int elementSize);
}

/// <summary>
///     An <see cref="IStateSink" /> that folds everything it receives into a 64-bit XxHash3 state hash with seed 0.
/// </summary>
/// <remarks>
///     <para>
///         The hash sees exactly the bytes <see cref="StateBinarySink" /> writes, minus the field and object lengths.
///         Thus it sees the same field ids, counts, and presence flags. Primitives are little-endian at their own
///         width, floats are their raw bits, and strings are UTF-8 with a byte length. The lengths come from the
///         content, so the hash loses no information without them. Also, the sink does not keep a field to find its
///         length.
///     </para>
///     <para>
///         The sink holds a reference to its current hash, so a copy of the sink writes into the same hash. A copy of
///         the sink does not make a separate hash. Make the sink with <c>new StateHashSink()</c>. A
///         <see langword="default" /> sink has no hash, so a write or a read of <see cref="Value" /> throws
///         <see cref="NullReferenceException" />.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     var sink = new StateHashSink();
///     sink.WriteString(settings.Key);
///     NumosState.Write(ref sink, settings);
///     ulong hash = sink.Value;
///     </code>
/// </example>
public struct StateHashSink : IStateSink
{
    [ThreadStatic]
    private static XxHash3? t_spareHash;

    private AtmosStateHasher _hasher;

    /// <summary>
    ///     Makes a sink with an empty hash.
    /// </summary>
    public StateHashSink()
    {
        _hasher = new AtmosStateHasher();
    }

    private StateHashSink(XxHash3 hash)
    {
        _hasher = new AtmosStateHasher(hash);
    }

    /// <summary>
    ///     Makes a sink with an empty hash that this thread uses again, for a hash on each tick. Call
    ///     <see cref="Return" /> after you read <see cref="Value" />.
    /// </summary>
    /// <remarks>
    ///     If a different rented sink is not returned yet, a new rented sink gets a new hash, so the two stay
    ///     independent.
    /// </remarks>
    internal static StateHashSink Rent()
    {
        XxHash3? hash = t_spareHash;
        if (hash == null)
            return new StateHashSink();

        t_spareHash = null;
        hash.Reset();
        return new StateHashSink(hash);
    }

    /// <summary>
    ///     Keeps the hash for the next <see cref="Rent" /> on this thread. After this call, do not use the sink or its
    ///     copies.
    /// </summary>
    internal readonly void Return()
    {
        t_spareHash = _hasher.Hash;
    }


    /// <summary>
    ///     Gets the hash of everything written so far.
    /// </summary>
    public readonly ulong Value => _hasher.Value;

    /// <inheritdoc />
    public readonly void BeginObject()
    {
    }

    /// <inheritdoc />
    public readonly void EndObject()
    {
    }

    /// <inheritdoc />
    public void BeginField(int id) => _hasher.Add(id);

    /// <inheritdoc />
    public readonly void EndField()
    {
    }

    /// <inheritdoc />
    public void WriteCount(int count) => _hasher.Add(count);

    /// <inheritdoc />
    public void WriteBoolean(bool value) => _hasher.Add(value);

    /// <inheritdoc />
    public void WriteByte(byte value) => _hasher.AddByte(value);

    /// <inheritdoc />
    public void WriteSByte(sbyte value) => _hasher.AddByte(unchecked((byte)value));

    /// <inheritdoc />
    public void WriteInt16(short value) => WriteUInt16(unchecked((ushort)value));

    /// <inheritdoc />
    public void WriteUInt16(ushort value)
    {
        _hasher.AddByte((byte)value);
        _hasher.AddByte((byte)(value >> 8));
    }

    /// <inheritdoc />
    public void WriteInt32(int value) => _hasher.Add(value);

    /// <inheritdoc />
    public void WriteUInt32(uint value) => _hasher.Add(unchecked((int)value));

    /// <inheritdoc />
    public void WriteInt64(long value) => _hasher.Add(unchecked((ulong)value));

    /// <inheritdoc />
    public void WriteUInt64(ulong value) => _hasher.Add(value);

    /// <inheritdoc />
    public void WriteSingle(float value) => _hasher.Add(value);

    /// <inheritdoc />
    public void WriteDouble(double value) => _hasher.Add(BitConverter.DoubleToUInt64Bits(value));

    /// <inheritdoc />
    /// <remarks>Hashed exactly as <see cref="StateBinarySink" /> writes it: the UTF-8 byte length, then the bytes.</remarks>
    public void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int length = AtmosReplayCodec.Utf8.GetByteCount(value);
        WriteInt32(length);
        if (length <= 256)
        {
            Span<byte> bytes = stackalloc byte[length];
            AtmosReplayCodec.Utf8.GetBytes(value, bytes);
            _hasher.AddBytes(bytes);
            return;
        }

        _hasher.AddBytes(AtmosReplayCodec.Utf8.GetBytes(value));
    }

    /// <inheritdoc />
    public void WriteElements(ReadOnlySpan<byte> elements, int elementSize)
    {
        if (BitConverter.IsLittleEndian)
        {
            _hasher.AddBytes(elements);
            return;
        }

        Span<byte> swapped = stackalloc byte[elementSize];
        for (int offset = 0; offset < elements.Length; offset += elementSize)
        {
            elements.Slice(offset, elementSize).CopyTo(swapped);
            swapped.Reverse();
            _hasher.AddBytes(swapped);
        }
    }
}
