using System.Runtime.CompilerServices;
namespace Numos.Solvers.Transport;

/// <summary>
///     Column reads for the hot gas loops, kept out of line.
/// </summary>
/// <remarks>
///     A column read does a check of the view, and the inlined check uses registers that a hot loop through the
///     voxels needs. The loops that read a column one time for each block of voxels call these methods, and use
///     <see cref="Gather" /> to copy the values that they read many times.
/// </remarks>
internal static class ColumnReads
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static ReadOnlySpan<Mole> Moles(TransportChunk chunk, int column)
    {
        return chunk.Solver.ColumnMoles(column);
    }

    /// <summary>
    ///     Copies the moles of each voxel in the list into a voxel-indexed copy of the column.
    /// </summary>
    /// <remarks>
    ///     The method copies a list of voxels that come one after the other as one span. Each block of a chunk
    ///     without solid or void voxels is such a list.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Gather(ReadOnlySpan<Mole> moles, ReadOnlySpan<ushort> voxels, Span<Mole> copy)
    {
        if (voxels.IsEmpty)
            return;

        int first = voxels[0];
        if (voxels[^1] - first == voxels.Length - 1)
        {
            moles.Slice(first, voxels.Length).CopyTo(copy[first..]);
            return;
        }

        foreach (ushort voxel in voxels)
            copy[voxel] = moles[voxel];
    }
}
