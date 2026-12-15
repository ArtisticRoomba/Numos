using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.Replay;

/// <summary>
///     The <see cref="NumosSerializeAttribute.Codec" /> for <see cref="AtmosChunkCheckpoint.SolverArrays" />, the chunk's
///     rollback <c>ChunkField&lt;T&gt;</c> arrays.
/// </summary>
/// <remarks>
///     <para>
///         The payload is a count, then one entry for each array in ordinal key order. Each entry holds the key and the
///         full name of the element type. It also holds the element size and count as <c>int32</c>, and then the
///         elements as one little-endian block. The state hash sees the same bytes for portable element types.
///         The state hash and <see cref="StateTraceSink" /> also accept bytes from a nonportable array.
///         The binary writer throws for a nonportable array.
///     </para>
///     <para>
///         The reader maps each key to its registered field. Here, the reader compares the length only with the data.
///         The reader does not know the chunk dimensions at this point, so
///         <see cref="AtmosChunkCheckpoint.OnDecoded" /> compares the length with the registration later.
///     </para>
/// </remarks>
internal readonly struct SolverArraysCodec : IStateCodec<IReadOnlyList<AtmosSolverArraySnapshot>>
{
    public static void Write<TSink>(ref TSink sink, IReadOnlyList<AtmosSolverArraySnapshot> value)
        where TSink : struct, IStateSink
    {
        if (value is StateArray<AtmosSolverArraySnapshot> owned)
        {
            ReadOnlySpan<AtmosSolverArraySnapshot> arrays = owned.Span;
            sink.WriteCount(arrays.Length);
            foreach (var array in arrays)
                WriteArray(ref sink, array);

            return;
        }

        sink.WriteCount(value.Count);
        for (int index = 0; index < value.Count; index++)
            WriteArray(ref sink, value[index]);
    }

    private static void WriteArray<TSink>(ref TSink sink, AtmosSolverArraySnapshot array)
        where TSink : struct, IStateSink
    {
        var field = array.Field;
        if (typeof(TSink) != typeof(StateHashSink) && typeof(TSink) != typeof(StateTraceSink) && !field.IsPortable)
        {
            throw new NotSupportedException(
                $"Chunk field '{field.Key}' holds {field.ElementType.FullName}, which can't be saved. " +
                "Only primitives and enums over them can.");
        }

        if (typeof(TSink) == typeof(StateHashSink) || typeof(TSink) == typeof(StateBinarySink))
        {
            // A sink does not reverse the bytes of one-byte elements, so these sinks get the cached header as the bytes
            // of the two strings and the size.
            sink.WriteElements(field.CheckpointHeader, 1);
        }
        else
        {
            sink.WriteString(field.Key);
            sink.WriteString(field.ElementType.FullName!);
            sink.WriteInt32(field.ElementSize);
        }

        sink.WriteInt32(array.Length);
        array.WriteValues(ref sink);
    }

    public static bool StateEquals(IReadOnlyList<AtmosSolverArraySnapshot> left, IReadOnlyList<AtmosSolverArraySnapshot> right) =>
        Compare(left, right) == 0;

    public static int Compare(IReadOnlyList<AtmosSolverArraySnapshot> left, IReadOnlyList<AtmosSolverArraySnapshot> right)
    {
        int result = left.Count.CompareTo(right.Count);
        for (int i = 0; result == 0 && i < left.Count; i++)
        {
            result = string.CompareOrdinal(left[i].Key, right[i].Key);
            if (result == 0)
                result = string.CompareOrdinal(left[i].ElementType.FullName, right[i].ElementType.FullName);

            if (result == 0)
                result = left[i].CompareValues(right[i]);
        }

        return result;
    }

    /// <exception cref="InvalidDataException">An array doesn't match its registered field, or the data is malformed.</exception>
    /// <exception cref="NotSupportedException">A key has no registered field.</exception>
    public static IReadOnlyList<AtmosSolverArraySnapshot> Read(ref StateReader reader, IGasRegistry? gases)
    {
        int count = reader.ReadCount();
        if (count == 0)
            return StateArray<AtmosSolverArraySnapshot>.Empty;

        var arrays = new List<AtmosSolverArraySnapshot>(Math.Min(count, 64));
        string? previousKey = null;
        for (int index = 0; index < count; index++)
        {
            string key = reader.ReadString();
            AtmosReplayCodec.RequireAscendingKey(previousKey, key, "Chunk field arrays");
            previousKey = key;
            string typeName = reader.ReadString();
            int size = reader.ReadInt32();
            int length = reader.ReadInt32();
            if (!ChunkFieldRegistry.TryGet(key, out var field))
            {
                throw new NotSupportedException(
                    $"The file contains chunk field '{key}', but no field is registered under that key. [ChunkComponent] " +
                    "fields register once their assembly has run; call ChunkField<T>.Register for other fields before loading. " +
                    "If the assembly that declares the key has not run yet or is not referenced, calling its generated " +
                    "<assembly name>.NumosModule.EnsureRegistered() before loading fixes the first case.");
            }

            if (!field.CaptureForRollback)
                throw new InvalidDataException($"Chunk field '{key}' is saved in the file but registered without rollback.");

            if (field.ElementType.FullName != typeName || field.ElementSize != size)
            {
                throw new InvalidDataException(
                    $"Chunk field '{key}' was saved as {typeName} ({size} bytes) but is registered as " +
                    $"{field.ElementType.FullName} ({field.ElementSize} bytes).");
            }

            if (!field.IsPortable)
                throw new InvalidDataException(
                    $"Chunk field '{key}' is registered as {typeName}, which isn't a portable element type.");

            if (length < 0)
                throw new InvalidDataException($"Chunk field '{key}' has a negative length.");

            arrays.Add(AtmosSolverArraySnapshot.Adopt(field, field.Read(ref reader, length)));
        }

        return new StateArray<AtmosSolverArraySnapshot>(arrays.ToArray());
    }

    public static IReadOnlyList<AtmosSolverArraySnapshot> Default => StateArray<AtmosSolverArraySnapshot>.Empty;
}