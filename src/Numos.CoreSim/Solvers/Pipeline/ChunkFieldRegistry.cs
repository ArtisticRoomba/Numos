using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     Describes one kind of per-chunk solver storage and the slot every chunk keeps it in.
/// </summary>
/// <remarks>
///     <para>
///         Descriptors are process-wide and never removed, and each one owns its <see cref="Key" />.
///     </para>
///     <para>
///         <see cref="Slot" /> is a process-local index assigned in registration order, which depends on static
///         initialization order. It must never reach checkpoints, hashes, snapshots, or any ordering that does. Those all
///         use <see cref="Key" />.
///     </para>
/// </remarks>
internal abstract class ChunkFieldDescriptor
{
    private byte[]? _checkpointHeader;
    private object? _publicHandle;

    private protected ChunkFieldDescriptor(
        string key, int slot, bool isPortable, bool captureForRollback, int? fixedLength, bool clearOnSleep,
        bool clearOnVacuum, bool clearOnWake)
    {
        Key = key;
        Slot = slot;
        IsPortable = isPortable;
        CaptureForRollback = captureForRollback;
        FixedLength = fixedLength;
        ClearOnSleep = clearOnSleep;
        ClearOnVacuum = clearOnVacuum;
        ClearOnWake = clearOnWake;
    }

    /// <summary>
    ///     Gets whether a rollback field of this element type can be written to a portable replay file.
    /// </summary>
    /// <remarks>
    ///     The writer accepts <see cref="bool" />, <see cref="float" />, <see cref="double" />, and
    ///     <see cref="Half" />. It also accepts signed and unsigned integers of 8, 16, 32, and 64 bits, and enums
    ///     with these integer types. They have no padding, so the writer can write each element in little-endian order.
    /// </remarks>
    internal bool IsPortable { get; }

    /// <summary>
    ///     Gets the ordinal key.
    /// </summary>
    internal string Key { get; }

    /// <summary>
    ///     Gets the index of this field's storage in each chunk.
    /// </summary>
    internal int Slot { get; }

    internal abstract Type ElementType { get; }

    internal abstract int ElementSize { get; }

    internal bool CaptureForRollback { get; }

    /// <summary>
    ///     Gets the array length, or null for one element per voxel.
    /// </summary>
    internal int? FixedLength { get; }

    /// <summary>
    ///     Gets whether <see cref="AtmosChunk.Sleep" /> resets this field's storage to default.
    /// </summary>
    internal bool ClearOnSleep { get; }

    /// <summary>
    ///     Gets whether clearing a voxel or chunk to vacuum resets this field's storage to default.
    /// </summary>
    internal bool ClearOnVacuum { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if <see cref="AtmosChunk.Wake" /> and <see cref="AtmosChunk.KeepAwake" /> reset
    ///     the storage of this field to default.
    /// </summary>
    internal bool ClearOnWake { get; }

    /// <summary>
    ///     Gets the public wrapper published for this descriptor, if any.
    /// </summary>
    internal object? PublicHandle => Volatile.Read(ref _publicHandle);

    /// <summary>
    ///     Gets the bytes a checkpoint writes for this field before its length: the key, the full name of the element
    ///     type, and the element size.
    /// </summary>
    /// <remarks>
    ///     Each string is its UTF-8 byte count followed by the bytes, and each integer is little-endian. These are the
    ///     bytes that <see cref="StateBinarySink" /> writes and <see cref="StateHashSink" /> hashes for the same
    ///     <see cref="IStateSink.WriteString" /> and <see cref="IStateSink.WriteInt32" /> calls.
    /// </remarks>
    internal ReadOnlySpan<byte> CheckpointHeader => Volatile.Read(ref _checkpointHeader) ?? CreateCheckpointHeader();

    /// <summary>
    ///     Publishes a public wrapper unless another thread published one first.
    /// </summary>
    /// <returns>The wrapper every caller should use, which may not be <paramref name="handle" />.</returns>
    internal object GetOrSetPublicHandle(object handle)
    {
        return Interlocked.CompareExchange(ref _publicHandle, handle, null) ?? handle;
    }

    /// <summary>
    ///     Reads <paramref name="length" /> little-endian elements in the encoding of a checkpoint's chunk-field
    ///     arrays.
    /// </summary>
    /// <remarks>The method is valid only for portable element types.</remarks>
    /// <returns>A new array of the element type.</returns>
    /// <exception cref="InvalidDataException">The data holds fewer elements.</exception>
    internal abstract Array Read(ref StateReader reader, int length);

    /// <summary>
    ///     Makes storage that holds a copy of <paramref name="values" />.
    /// </summary>
    /// <param name="values">An array of the element type.</param>
    internal abstract SolverArrayStorage CreateStorage(Array values);

    /// <summary>
    ///     Gets a chunk's storage for this field as bytes in native layout, creating the storage on first use.
    /// </summary>
    /// <remarks>
    ///     Recorded writes copy into this span without knowing the element type. Only valid for rollback fields, whose
    ///     elements hold no managed references.
    /// </remarks>
    internal abstract Span<byte> GetOrCreateBytes(AtmosChunk chunk);

    internal int GetLength(int voxelCount)
    {
        return FixedLength ?? voxelCount;
    }

    private byte[] CreateCheckpointHeader()
    {
        string typeName = ElementType.FullName!;
        int keyLength = AtmosReplayCodec.Utf8.GetByteCount(Key);
        int typeLength = AtmosReplayCodec.Utf8.GetByteCount(typeName);
        var header = new byte[sizeof(int) + keyLength + sizeof(int) + typeLength + sizeof(int)];
        Span<byte> span = header;
        BinaryPrimitives.WriteInt32LittleEndian(span, keyLength);
        span = span[sizeof(int)..];
        AtmosReplayCodec.Utf8.GetBytes(Key, span[..keyLength]);
        span = span[keyLength..];
        BinaryPrimitives.WriteInt32LittleEndian(span, typeLength);
        span = span[sizeof(int)..];
        AtmosReplayCodec.Utf8.GetBytes(typeName, span[..typeLength]);
        span = span[typeLength..];
        BinaryPrimitives.WriteInt32LittleEndian(span, ElementSize);
        return Interlocked.CompareExchange(ref _checkpointHeader, header, null) ?? header;
    }

    internal string Describe()
    {
        return Describe(ElementType, CaptureForRollback, FixedLength, ClearOnSleep, ClearOnVacuum, ClearOnWake);
    }

    internal static bool IsPortableElementType(Type type)
    {
        if (type.IsEnum)
            type = Enum.GetUnderlyingType(type);

        return type == typeof(bool) ||
               type == typeof(byte) ||
               type == typeof(sbyte) ||
               type == typeof(short) ||
               type == typeof(ushort) ||
               type == typeof(int) ||
               type == typeof(uint) ||
               type == typeof(long) ||
               type == typeof(ulong) ||
               type == typeof(Half) ||
               type == typeof(float) ||
               type == typeof(double);
    }

    internal static string Describe(
        Type elementType, bool captureForRollback, int? fixedLength, bool clearOnSleep, bool clearOnVacuum,
        bool clearOnWake)
    {
        string length = fixedLength is { } count ? $"{count} elements" : "one element per voxel";
        string policy = captureForRollback ? "captured for rollback" : "transient";
        string sleep = clearOnSleep ? "cleared on sleep" : "kept on sleep";
        string vacuum = clearOnVacuum ? "cleared on vacuum" : "kept on vacuum";
        string wake = clearOnWake ? "cleared on wake" : "kept on wake";
        return $"{elementType.FullName} ({length}, {policy}, {sleep}, {vacuum}, {wake})";
    }
}

/// <inheritdoc />
internal sealed class ChunkFieldDescriptor<T> : ChunkFieldDescriptor
{
    internal ChunkFieldDescriptor(
        string key, int slot, bool captureForRollback, int? fixedLength, bool clearOnSleep, bool clearOnVacuum,
        bool clearOnWake)
        : base(
            key,
            slot,
            IsPortableElementType(typeof(T)),
            captureForRollback,
            fixedLength,
            clearOnSleep,
            clearOnVacuum,
            clearOnWake)
    {
    }

    internal override Type ElementType => typeof(T);

    internal override int ElementSize => Unsafe.SizeOf<T>();

    internal SolverArrayStorage<T> Allocate(int voxelCount)
    {
        return MakeStorage(new T[GetLength(voxelCount)]);
    }

    internal override Array Read(ref StateReader reader, int length)
    {
        // Checked before allocating, so a corrupt length can't ask for more than the data holds.
        if ((long)length * Unsafe.SizeOf<T>() > reader.Remaining)
            throw new InvalidDataException($"Chunk field '{Key}' is truncated.");

        var values = new T[length];
        reader.ReadElements(SolverArrayStorage<T>.AsBytes(values), Unsafe.SizeOf<T>());
        return values;
    }

    internal override SolverArrayStorage CreateStorage(Array values)
    {
        return MakeStorage(((T[])values).AsSpan().ToArray());
    }

    private SolverArrayStorage<T> MakeStorage(T[] values)
    {
        return typeof(T) == typeof(int) && FixedLength == 1
            ? new ScalarStorage<T>(this, values)
            : new SolverArrayStorage<T>(this, values);
    }

    internal override Span<byte> GetOrCreateBytes(AtmosChunk chunk)
    {
        return chunk.GetFieldForRecordedWrite(this);
    }

    /// <summary>
    ///     Copies <paramref name="values" /> into a new array in the encoding of the checkpoint's chunk-field arrays,
    ///     each element little-endian.
    /// </summary>
    /// <remarks>
    ///     Only valid for rollback fields, whose elements hold no managed references. A struct element is reversed as a
    ///     whole on a big-endian host, as the state hash does. That is wrong for a file but harmless in memory, because
    ///     replay reverses it back.
    /// </remarks>
    internal byte[] Encode(ReadOnlySpan<T> values)
    {
        byte[] bytes = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<T, byte>(ref MemoryMarshal.GetReference(values)),
            checked(values.Length * Unsafe.SizeOf<T>())).ToArray();

        StateBinarySink.ReverseElements(bytes, Unsafe.SizeOf<T>());
        return bytes;
    }

    internal bool Matches(
        bool captureForRollback, int? fixedLength, bool clearOnSleep, bool clearOnVacuum, bool clearOnWake)
    {
        return CaptureForRollback == captureForRollback &&
               FixedLength == fixedLength &&
               ClearOnSleep == clearOnSleep &&
               ClearOnVacuum == clearOnVacuum &&
               ClearOnWake == clearOnWake;
    }
}

/// <summary>
///     Assigns chunk storage slots to field descriptors.
/// </summary>
/// <remarks>
///     The registry is process-wide, so keys are shared by every simulation and every assembly loaded into the process.
///     Namespace them. Slots are never reclaimed.
/// </remarks>
internal static class ChunkFieldRegistry
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<string, ChunkFieldDescriptor> ByKey = new(StringComparer.Ordinal);
    private static ChunkFieldDescriptor[] _rollbackFieldsByKey = [];
    private static int _slotCount;

    /// <summary>
    ///     Gets the number of slots assigned so far.
    /// </summary>
    internal static int SlotCount => Volatile.Read(ref _slotCount);

    /// <summary>
    ///     Gets all rollback descriptors in ordinal key order, the order in which a checkpoint writes chunk fields.
    /// </summary>
    /// <remarks>
    ///     Registration publishes a new array, so a caller can read the array that it got without a lock.
    /// </remarks>
    internal static ChunkFieldDescriptor[] RollbackFieldsByKey => Volatile.Read(ref _rollbackFieldsByKey);

    /// <summary>
    ///     Gets the descriptor for a key. The first registration makes the descriptor.
    /// </summary>
    /// <param name="key">The ordinal key. Captured fields keep it in checkpoints, so it must stay stable.</param>
    /// <param name="captureForRollback">Whether chunks capture and restore the field.</param>
    /// <param name="length">The array length, or null for one element per voxel.</param>
    /// <param name="clearOnSleep">
    ///     <see langword="true" /> if a chunk resets the array to default when it sleeps.
    /// </param>
    /// <param name="clearOnVacuum">
    ///     <see langword="true" /> if a chunk resets the array to default when a voxel becomes a vacuum.
    /// </param>
    /// <param name="clearOnWake">
    ///     <see langword="true" /> if a chunk resets the array to default when the chunk wakes.
    /// </param>
    /// <returns>The descriptor shared by every registration of the same definition.</returns>
    /// <exception cref="ArgumentException">
    ///     <paramref name="key" /> is blank, or a captured <typeparamref name="T" /> contains managed references.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">The key is registered with a different definition.</exception>
    internal static ChunkFieldDescriptor<T> Register<T>(
        string key, bool captureForRollback = false, int? length = null, bool clearOnSleep = false,
        bool clearOnVacuum = false, bool clearOnWake = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (length is { } count)
            ArgumentOutOfRangeException.ThrowIfNegative(count, nameof(length));

        if (captureForRollback && RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            throw new ArgumentException(
                $"Chunk field '{key}' is captured for rollback, so {typeof(T).FullName} cannot contain managed references.",
                nameof(captureForRollback));
        }

        lock (Gate)
        {
            if (ByKey.TryGetValue(key, out var existing))
            {
                if (existing is ChunkFieldDescriptor<T> typed &&
                    typed.Matches(captureForRollback, length, clearOnSleep, clearOnVacuum, clearOnWake))
                    return typed;

                throw new InvalidOperationException(
                    $"Chunk field '{key}' is already registered as {existing.Describe()} and cannot be registered " +
                    $"again as {ChunkFieldDescriptor.Describe(typeof(T), captureForRollback, length, clearOnSleep, clearOnVacuum, clearOnWake)}.");
            }

            int slot = _slotCount;
            Volatile.Write(ref _slotCount, slot + 1);
            var descriptor = new ChunkFieldDescriptor<T>(
                key,
                slot,
                captureForRollback,
                length,
                clearOnSleep,
                clearOnVacuum,
                clearOnWake);

            ByKey.Add(key, descriptor);
            if (captureForRollback)
                AddRollbackField(descriptor);

            return descriptor;
        }
    }

    // The caller holds Gate.
    private static void AddRollbackField(ChunkFieldDescriptor descriptor)
    {
        ChunkFieldDescriptor[] current = _rollbackFieldsByKey;
        int index = 0;
        while (index < current.Length && string.CompareOrdinal(current[index].Key, descriptor.Key) < 0)
            index++;

        var grown = new ChunkFieldDescriptor[current.Length + 1];
        current.AsSpan(0, index).CopyTo(grown);
        grown[index] = descriptor;
        current.AsSpan(index).CopyTo(grown.AsSpan(index + 1));
        Volatile.Write(ref _rollbackFieldsByKey, grown);
    }

    /// <summary>
    ///     Finds the descriptor registered under <paramref name="key" />, if any.
    /// </summary>
    internal static bool TryGet(string key, [NotNullWhen(true)] out ChunkFieldDescriptor? descriptor)
    {
        lock (Gate)
            return ByKey.TryGetValue(key, out descriptor);
    }
}