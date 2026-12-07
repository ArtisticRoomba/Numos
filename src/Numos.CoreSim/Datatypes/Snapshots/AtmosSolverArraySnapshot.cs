using System.Runtime.InteropServices;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     Holds a detached copy of one solver array opted into snapshot capture and rollback.
/// </summary>
/// <remarks>
///     Numos restores this data automatically with its owning chunk. Reading values returns another copy, so a caller
///     cannot mutate the saved state. Flat-array views use the dimensions of the owning chunk.
/// </remarks>
public sealed class AtmosSolverArraySnapshot
{
    private readonly ChunkFieldDescriptor _field;

    // Always a T[] of the field's element type, owned by this snapshot.
    private readonly Array _values;

    private AtmosSolverArraySnapshot(ChunkFieldDescriptor field, Array values)
    {
        _field = field;
        _values = values;
    }

    /// <summary>
    ///     Gets the registered key of the rollback <c>ChunkField&lt;T&gt;</c> this array was captured from.
    /// </summary>
    public string Key => _field.Key;

    /// <summary>
    ///     Gets the field's exact element type, required when reading this array.
    /// </summary>
    public Type ElementType => _field.ElementType;

    /// <summary>
    ///     Gets the number of stored elements, which may differ from the chunk's voxel count for regular arrays.
    /// </summary>
    public int Length => _values.Length;

    /// <summary>
    ///     Gets the bytes occupied by the copied values, excluding object headers and the field name.
    /// </summary>
    public long PayloadBytes => (long)_values.Length * _field.ElementSize;

    /// <summary>
    ///     Copies the saved values into a new regular array.
    /// </summary>
    /// <typeparam name="T">The exact captured element type.</typeparam>
    /// <returns>A detached array that can be changed without affecting this snapshot or the simulation.</returns>
    /// <exception cref="InvalidOperationException"><typeparamref name="T" /> is not the captured element type.</exception>
    /// <example>
    ///     <code>
    ///     int[] values = snapshot.SolverArrays.Single(array => array.Key == "fire/burn-count").CopyValues&lt;int&gt;();
    ///     </code>
    /// </example>
    public T[] CopyValues<T>()
    {
        if (_field is not ChunkFieldDescriptor<T>)
            throw new InvalidOperationException("The requested element type does not match the captured solver array.");

        return ((T[])_values).AsSpan().ToArray();
    }

    /// <summary>
    ///     Gets whether the element type can be written to a portable replay file.
    /// </summary>
    internal bool IsPortable => _field.IsPortable;

    internal int ElementSize => _field.ElementSize;

    internal ChunkFieldDescriptor Field => _field;

    // The values' bytes in native layout. Rollback elements hold no managed references, so they are plain bytes.
    private ReadOnlySpan<byte> Bytes => MemoryMarshal.CreateReadOnlySpan(
        ref MemoryMarshal.GetArrayDataReference(_values), checked(_values.Length * _field.ElementSize));

    // Takes ownership of values nobody else references, such as an array just decoded from a file.
    internal static AtmosSolverArraySnapshot Adopt(ChunkFieldDescriptor field, Array values)
    {
        return new AtmosSolverArraySnapshot(field, values);
    }

    // Copies live storage, which keeps changing after the capture.
    internal static AtmosSolverArraySnapshot Copy(SolverArrayStorage storage)
    {
        return new AtmosSolverArraySnapshot(storage.Field, storage.CopyValues());
    }

    // A sink swaps each element on a big-endian host, which is only right for portable element types. Struct elements
    // still hash this way, in their native layout, but can't be saved.
    internal void WriteValues<TSink>(ref TSink sink) where TSink : struct, IStateSink
    {
        sink.WriteElements(Bytes, _field.ElementSize);
    }

    internal int CompareValues(AtmosSolverArraySnapshot other)
    {
        return Bytes.SequenceCompareTo(other.Bytes);
    }

    // Copies the values into new live storage, so the snapshot stays unchanged.
    internal SolverArrayStorage Materialize()
    {
        return _field.CreateStorage(_values);
    }

}