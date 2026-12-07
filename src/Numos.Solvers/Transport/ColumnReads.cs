using System.Runtime.CompilerServices;
namespace Numos.Solvers.Transport;

/// <summary>
///     Column reads for the hot gas loops, kept out of line.
/// </summary>
/// <remarks>
///     A column read checks the view, and the inlined check takes registers that a hot loop over voxels needs. The
///     loops that read a column once per block of voxels call these instead, and copy the values they read many
///     times with <see cref="Gather" />.
/// </remarks>
internal static class ColumnReads
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static ReadOnlySpan<Mole> Moles(TransportChunk chunk, int column)
    {
        return chunk.Solver.ColumnMoles(column);
    }

    /// <summary>
    ///     Copies the moles of each listed voxel into a voxel-indexed copy of the column.
    /// </summary>
    /// <remarks>
    ///     A list of consecutive voxels, which every block of a chunk without solid or void voxels is, copies as one
    ///     span.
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
