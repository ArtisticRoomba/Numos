using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Numos.CoreSim.Solvers.Pipeline;

internal abstract class SolverArrayStorage(ChunkFieldDescriptor field)
{
    /// <summary>
    ///     Gets the descriptor that owns this storage.
    /// </summary>
    internal ChunkFieldDescriptor Field { get; } = field;

    /// <summary>
    ///     Copies the values into a new array of the element type.
    /// </summary>
    internal abstract Array CopyValues();

    /// <summary>
    ///     Resets one element to default. Indices past the end of a fixed-length array are ignored.
    /// </summary>
    internal abstract void ClearElement(int index);

    /// <summary>
    ///     Resets every element to default.
    /// </summary>
    internal abstract void ClearAll();
}

internal class SolverArrayStorage<T>(ChunkFieldDescriptor<T> field, T[] values) : SolverArrayStorage(field)
{
    internal T[] Values { get; } = values;

    internal override Array CopyValues()
    {
        // Captured elements contain no references, so an array copy makes a full detached copy of their state.
        return Values.AsSpan().ToArray();
    }

    internal override void ClearElement(int index)
    {
        if ((uint)index < (uint)Values.Length)
            Values[index] = default!;
    }

    internal override void ClearAll()
    {
        Array.Clear(Values);
    }

    internal static Span<byte> AsBytes(T[] values)
    {
        // Registration rejects managed references for captured fields, so the elements are plain bytes.
        return MemoryMarshal.CreateSpan(
            ref Unsafe.As<T, byte>(ref MemoryMarshal.GetArrayDataReference(values)),
            checked(values.Length * Unsafe.SizeOf<T>()));
    }
}

// Only a fixed one-int field can have a sleep stamp index. Exposure follows the array across grid reordering.
internal sealed class ScalarStorage<T>(ChunkFieldDescriptor<T> field, T[] values) : SolverArrayStorage<T>(field, values)
{
    internal volatile bool Exposed;
}