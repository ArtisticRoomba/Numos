using System.Buffers;
using System.Numerics.Tensors;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Rebuilds <see cref="AtmosChunk.TotalPressure" />, <see cref="AtmosChunk.TotalHeatCapacity" />, and
///     <see cref="AtmosChunk.IsVacuum" /> from the gas moles and temperatures, for host writes.
/// </summary>
/// <remarks>
///     The refresh empties a voxel with a mole sum of zero or less through <see cref="AtmosChunk.SetVoxelToVacuum" />.
///     It clears the vacuum flag of each other active-air voxel. Each chunk writer, transfer batch, and host write sets
///     the caches to the bits that this class calculates, so no stage calculates them again.
/// </remarks>
internal static class DerivedStateRefresh
{
    /// <summary>
    ///     Clears the pressure and heat capacity caches of one chunk, then recomputes them for every active-air
    ///     voxel.
    /// </summary>
    /// <param name="chunk">The chunk to refresh.</param>
    /// <param name="config">The configuration snapshot that supplies gas properties and the pressure law.</param>
    /// <remarks>
    ///     The clear covers the whole chunk, so a solid or void voxel reads zero pressure and heat capacity.
    /// </remarks>
    internal static void RefreshChunk(AtmosChunk chunk, AtmosConfigSnapshot config)
    {
        if (chunk.ActiveAirCount == 0)
        {
            ClearCaches(chunk);
            return;
        }

        Mole[] totals = ArrayPool<Mole>.Shared.Rent(chunk.VoxelCount);
        try
        {
            RefreshChunkInto(chunk, config, totals);
        }
        finally
        {
            ArrayPool<Mole>.Shared.Return(totals);
        }
    }

    /// <summary>
    ///     Recomputes the pressure, heat capacity, and vacuum flag of one active-air voxel, with the bits that
    ///     <see cref="RefreshChunk" /> gives it.
    /// </summary>
    /// <param name="chunk">The chunk that owns the voxel.</param>
    /// <param name="config">The configuration that supplies gas properties and the pressure law.</param>
    /// <param name="voxelIndex">The voxel. It must be active air.</param>
    /// <remarks>
    ///     The method empties the voxel through <see cref="AtmosChunk.SetVoxelToVacuum" /> if its mole sum is zero or
    ///     less.
    ///     The chunk revision does not change.
    /// </remarks>
    internal static void RefreshVoxel(AtmosChunk chunk, AtmosConfigSnapshot config, ushort voxelIndex)
    {
        Mole totalMoles = AtmosSolverMath.GetTotalMoles(chunk, voxelIndex);
        chunk.TotalPressure[voxelIndex] = AtmosSolverMath.CalculatePressureAtVoxel(config, chunk, voxelIndex, totalMoles);
        chunk.TotalHeatCapacity[voxelIndex] = AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, chunk, voxelIndex);
    }

    /// <summary>
    ///     Refreshes one chunk like <see cref="RefreshChunk" /> and keeps the voxel mole totals.
    /// </summary>
    /// <param name="chunk">The chunk to refresh.</param>
    /// <param name="config">The configuration snapshot that supplies gas properties and the pressure law.</param>
    /// <param name="totals">
    ///     Voxel-indexed output at least <see cref="AtmosChunk.VoxelCount" /> long. See
    ///     <see cref="RefreshActiveRange" /> for what it holds.
    /// </param>
    private static void RefreshChunkInto(AtmosChunk chunk, AtmosConfigSnapshot config, Mole[] totals)
    {
        ClearCaches(chunk);
        if (chunk.ActiveAirCount == 0)
            return;

        Mole[] scratch = ArrayPool<Mole>.Shared.Rent(chunk.VoxelCount);
        try
        {
            RefreshActiveRange(chunk, config, 0, chunk.ActiveAirCount, totals, scratch);
        }
        finally
        {
            ArrayPool<Mole>.Shared.Return(scratch);
        }
    }

    /// <summary>
    ///     Zeroes the pressure and heat capacity caches of one chunk.
    /// </summary>
    /// <param name="chunk">The chunk to clear.</param>
    private static void ClearCaches(AtmosChunk chunk)
    {
        chunk.TotalPressure.Clear();
        chunk.TotalHeatCapacity.Clear();
    }

    /// <summary>
    ///     Recomputes pressure and heat capacity for a range of active-air voxels.
    /// </summary>
    /// <param name="chunk">The chunk that owns the voxels.</param>
    /// <param name="config">The configuration snapshot that supplies gas properties and the pressure law.</param>
    /// <param name="start">The first index into <see cref="AtmosChunk.ActiveAirIndices" />.</param>
    /// <param name="length">The number of active-air voxels to refresh.</param>
    /// <param name="totals">
    ///     Voxel-indexed output. Each refreshed voxel receives its mole total, or zero when the refresh emptied it.
    ///     Zero is what a new sum over the emptied channels gives, so a reader cannot tell the two apart.
    /// </param>
    /// <param name="scratch">Scratch storage at least as long as the longest contiguous voxel run.</param>
    /// <remarks>
    ///     <para>
    ///         The heat capacity cache must be zero for the range on entry, because the gas loop adds into it.
    ///         <see cref="RefreshChunk" /> clears it first.
    ///     </para>
    ///     <para>
    ///         The two sums go through the gas channels in channel order, and each voxel adds its channels in that
    ///         order. A horizontal reduction or a different channel order changes the rounding, and thus the replay
    ///         state. The heat capacity obeys the rule of
    ///         <see cref="GasPhysics.AddHeatCapacity(ReadOnlySpan{float}, float, Span{float}, Span{float})" />.
    ///     </para>
    ///     <para>
    ///         Each run calculates pressure before heat capacity. An emptied voxel then adds no heat capacity, because
    ///         <see cref="AtmosChunk.SetVoxelToVacuum" /> set its moles to zero first.
    ///     </para>
    /// </remarks>
    internal static void RefreshActiveRange(
        AtmosChunk chunk,
        AtmosConfigSnapshot config,
        int start,
        int length,
        Span<Mole> totals,
        Span<Mole> scratch)
    {
        int end = start + length;
        int activeIndex = start;
        while (activeIndex < end)
        {
            int runStart = chunk.ActiveAirIndices[activeIndex++];
            int runLength = 1;
            while (activeIndex < end && chunk.ActiveAirIndices[activeIndex] == runStart + runLength)
            {
                activeIndex++;
                runLength++;
            }

            Span<Mole> totalMoles = totals.Slice(runStart, runLength);
            totalMoles.Clear();
            for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
                TensorPrimitives.Add<float>(totalMoles, chunk.ActiveGases[gas].Moles.AsSpan(runStart, runLength), totalMoles);

            for (int index = 0; index < runLength; index++)
            {
                ushort voxelIndex = (ushort)(runStart + index);
                chunk.TotalPressure[voxelIndex] =
                    AtmosSolverMath.CalculatePressureAtVoxel(config, chunk, voxelIndex, totalMoles[index]);

                // CalculatePressureAtVoxel empties a voxel whose sum is zero or less.
                if (totalMoles[index] <= 0f)
                    totalMoles[index] = 0f;
            }

            Span<JoulePerKelvin> heatCapacity = chunk.TotalHeatCapacity.AsSpan().Slice(runStart, runLength);
            Span<Mole> heatScratch = scratch[..runLength];
            for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
            {
                JoulePerMoleKelvin molarHeatCapacity =
                    config.GetMolarHeatCapacityAtConstantVolume(chunk.ActiveGases[gas].GasId);

                GasPhysics.AddHeatCapacity(
                    chunk.ActiveGases[gas].Moles.AsSpan(runStart, runLength), molarHeatCapacity, heatScratch,
                    heatCapacity);
            }
        }
    }
}
