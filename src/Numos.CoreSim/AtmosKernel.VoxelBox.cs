using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     What a box edit did, counted over the chunks that exist.
/// </summary>
/// <param name="VoxelsEdited">Voxels of the box that lie inside an existing chunk. Solid voxels count.</param>
/// <param name="VoxelsSkipped">Voxels of the box that lie outside every chunk.</param>
/// <param name="ChunksTouched">Existing chunks that intersect the box.</param>
/// <param name="SolidOrVoidVoxelsSkipped">
///     The solid and void voxels that the blocked-faces part and the permeability part did not change. A voxel counts
///     one time when the edit selects the two parts. The value is zero when the edit selects none of these parts.
/// </param>
internal readonly record struct VoxelBoxEditCounts(
    long VoxelsEdited,
    long VoxelsSkipped,
    int ChunksTouched,
    long SolidOrVoidVoxelsSkipped);

internal sealed partial class AtmosKernel
{
    /// <summary>
    ///     Edits a box of voxels in global coordinates and records one operation.
    /// </summary>
    /// <param name="op">The edit. The kernel validates all of it before it changes any state.</param>
    /// <returns>The voxel and chunk counts of the edit.</returns>
    /// <remarks>
    ///     <para>
    ///         The kernel applies classification first in each existing chunk. It then applies the blocked-face masks
    ///         and permeability together. It then applies gas removal, temperature, and gas injection in that order.
    ///     </para>
    ///     <para>
    ///         When the box classifies a full chunk as solid or void, the kernel clears all clear-on-vacuum fields.
    ///         Individual voxel classification calls keep the values in fixed-length clear-on-vacuum fields.
    ///     </para>
    ///     <para>
    ///         Blocked faces, permeability, gas removal and gas injection do not change solid and void voxels. The
    ///         per-voxel blocked-faces, permeability and removal calls throw an exception for them.
    ///     </para>
    ///     <para>
    ///         For a solid classification with <see cref="GasDisplacement.Displace" />, the kernel collects the gas of
    ///         the full box before the first chunk changes. Thus no box voxel receives gas that a later chunk of the
    ///         box then deletes. The deposit runs after all parts of all chunks. The other parts write only box voxels,
    ///         and the receivers are not in the box. Thus the order has an effect only when a receiver chunk wakes and
    ///         increases its revision.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The box, a part flag, a gas, a temperature, the blocked-face mask, a selected permeability, or the
    ///     displacement is not correct.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid classification and
    ///     <see cref="GasDisplacement.Displace" />. Nothing changes, and the kernel records nothing.
    /// </exception>
    internal VoxelBoxEditCounts EditVoxelBox(EditVoxelBoxOperation op)
    {
        ArgumentNullException.ThrowIfNull(op);
        lock (StateGate)
        {
            ValidateVoxelBoxEdit(op);
            if (op.Parts.HasFlag(AtmosVoxelBoxParts.Classification))
                ThrowIfDisplacingDuringTick(op.Classification, op.Displacement);

            AtmosChunk[] chunks = CollectBoxChunks(op.Min, op.Max);
            var displaced = GatherBoxDisplacement(chunks, op);
            long edited = 0;
            long solidOrVoid = 0;
            foreach (var chunk in chunks)
                edited += ApplyVoxelBoxToChunk(chunk, op, ref solidOrVoid);

            displaced?.Deposit(_config);

            var total = (Int128)((long)op.Max.X - op.Min.X + 1) *
                        ((long)op.Max.Y - op.Min.Y + 1) *
                        ((long)op.Max.Z - op.Min.Z + 1);

            var skipped = total - edited;
            var counts = new VoxelBoxEditCounts(
                edited,
                skipped > long.MaxValue ? long.MaxValue : (long)skipped,
                chunks.Length,
                solidOrVoid);

            if (ShouldRecord) RecordOperation(op);
            return counts;
        }
    }

    private void ValidateVoxelBoxEdit(EditVoxelBoxOperation op)
    {
        ArgumentNullException.ThrowIfNull(op.Gases);
        if ((op.Parts & ~EditVoxelBoxOperation.KnownParts) != 0)
            throw new ArgumentException("The voxel box selects an unknown part.", nameof(op));

        if (!VoxelFaceDirections.IsValid(op.BlockedFaces))
            throw new ArgumentException("The blocked-face mask sets a reserved bit.", nameof(op));

        if (op.Parts.HasFlag(AtmosVoxelBoxParts.Permeability) && !VoxelPermeability.IsValid(op.Permeability))
            throw new ArgumentException("The permeability must be a normal float greater than 0 and at most 1.", nameof(op));

        if (op.Displacement is not (GasDisplacement.Delete or GasDisplacement.Displace))
            throw new ArgumentException($"Unknown gas displacement {(byte)op.Displacement}.", nameof(op));

        if (op.Displacement != GasDisplacement.Delete && !op.Parts.HasFlag(AtmosVoxelBoxParts.Classification))
            throw new ArgumentException("A gas displacement needs the classification part.", nameof(op));

        if (op.Min.X > op.Max.X || op.Min.Y > op.Max.Y || op.Min.Z > op.Max.Z)
            throw new ArgumentException("The voxel box minimum must not exceed its maximum.", nameof(op));

        if (op.Parts.HasFlag(AtmosVoxelBoxParts.Temperature) &&
            (!float.IsFinite(op.VoxelTemperature) || op.VoxelTemperature < 0f))
        {
            throw new ArgumentException("The voxel temperature must be finite and at least 0 K.", nameof(op));
        }

        if (op.Gases.Count > 0 && (!float.IsFinite(op.GasTemperature) || op.GasTemperature < 0f))
            throw new ArgumentException("The gas temperature must be finite and at least 0 K.", nameof(op));

        foreach (var gas in op.Gases)
        {
            if ((uint)gas.GasId >= (uint)_config.GasRegistry.Count)
                throw new ArgumentException($"No gas is registered with ID {gas.GasId}.", nameof(op));

            if (!float.IsFinite(gas.Moles) || gas.Moles <= 0f)
                throw new ArgumentException($"Gas {gas.GasId} moles must be positive and finite.", nameof(op));
        }
    }

    private static int FloorDivide(int value, int divisor)
    {
        int quotient = value / divisor;
        return value % divisor < 0 ? quotient - 1 : quotient;
    }

    /// <summary>
    ///     Returns the existing chunks that intersect a global box, in z, y, x order of grid position.
    /// </summary>
    /// <remarks>
    ///     The method looks up each position of the box when that is cheaper than a scan of the chunk map. A huge
    ///     box over a small world scans the map instead.
    /// </remarks>
    private AtmosChunk[] CollectBoxChunks(Int3 min, Int3 max)
    {
        var minChunk = new Int3(
            FloorDivide(min.X, _dimensions.X),
            FloorDivide(min.Y, _dimensions.Y),
            FloorDivide(min.Z, _dimensions.Z));

        var maxChunk = new Int3(
            FloorDivide(max.X, _dimensions.X),
            FloorDivide(max.Y, _dimensions.Y),
            FloorDivide(max.Z, _dimensions.Z));

        var range = (Int128)((long)maxChunk.X - minChunk.X + 1) *
                    ((long)maxChunk.Y - minChunk.Y + 1) *
                    ((long)maxChunk.Z - minChunk.Z + 1);

        var found = new List<AtmosChunk>();
        if (range <= _chunkMap.Count)
        {
            for (long z = minChunk.Z; z <= maxChunk.Z; z++)
            for (long y = minChunk.Y; y <= maxChunk.Y; y++)
            for (long x = minChunk.X; x <= maxChunk.X; x++)
            {
                if (_chunkMap.TryGetValue(new Int3((int)x, (int)y, (int)z), out var chunk))
                    found.Add(chunk);
            }

            return found.ToArray();
        }

        foreach (var chunk in _chunkMap.Values)
        {
            var position = chunk.GridPosition;
            if (position.X >= minChunk.X &&
                position.X <= maxChunk.X &&
                position.Y >= minChunk.Y &&
                position.Y <= maxChunk.Y &&
                position.Z >= minChunk.Z &&
                position.Z <= maxChunk.Z)
            {
                found.Add(chunk);
            }
        }

        AtmosChunk[] chunks = found.ToArray();
        Array.Sort(
            chunks,
            static (first, second) =>
            {
                int order = first.GridPosition.Z.CompareTo(second.GridPosition.Z);
                if (order == 0)
                    order = first.GridPosition.Y.CompareTo(second.GridPosition.Y);

                return order != 0 ? order : first.GridPosition.X.CompareTo(second.GridPosition.X);
            });

        return chunks;
    }

    /// <summary>
    ///     Collects the gas that a solid classification with <see cref="GasDisplacement.Displace" /> moves out of the
    ///     box, or returns <see langword="null" /> when the edit deletes the gas.
    /// </summary>
    private ClassificationDisplacement? GatherBoxDisplacement(AtmosChunk[] chunks, EditVoxelBoxOperation op)
    {
        if (!op.Parts.HasFlag(AtmosVoxelBoxParts.Classification) ||
            op.Displacement != GasDisplacement.Displace ||
            !op.Classification.IsSolid)
        {
            return null;
        }

        var displaced = BeginDisplacement();
        foreach (var chunk in chunks)
        {
            var dimensions = chunk.Dimensions;
            GetLocalBox(chunk, op, out int x0, out int x1, out int y0, out int y1, out int z0, out int z1);
            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = x0; x <= x1; x++)
                    displaced.AddEditedVoxel(chunk, (ushort)(row + x));
            }
        }

        displaced.Gather(_chunkMap, _config);
        return displaced;
    }

    private static void GetLocalBox(
        AtmosChunk chunk,
        EditVoxelBoxOperation op,
        out int x0,
        out int x1,
        out int y0,
        out int y1,
        out int z0,
        out int z1)
    {
        var dimensions = chunk.Dimensions;
        long originX = (long)chunk.GridPosition.X * dimensions.X;
        long originY = (long)chunk.GridPosition.Y * dimensions.Y;
        long originZ = (long)chunk.GridPosition.Z * dimensions.Z;
        x0 = (int)(Math.Max(op.Min.X, originX) - originX);
        x1 = (int)(Math.Min(op.Max.X, originX + dimensions.X - 1) - originX);
        y0 = (int)(Math.Max(op.Min.Y, originY) - originY);
        y1 = (int)(Math.Min(op.Max.Y, originY + dimensions.Y - 1) - originY);
        z0 = (int)(Math.Max(op.Min.Z, originZ) - originZ);
        z1 = (int)(Math.Min(op.Max.Z, originZ + dimensions.Z - 1) - originZ);
    }

    private long ApplyVoxelBoxToChunk(AtmosChunk chunk, EditVoxelBoxOperation op, ref long solidOrVoidSkipped)
    {
        var dimensions = chunk.Dimensions;
        GetLocalBox(chunk, op, out int x0, out int x1, out int y0, out int y1, out int z0, out int z1);
        long voxels = (long)(x1 - x0 + 1) * (y1 - y0 + 1) * (z1 - z0 + 1);
        bool awake = false;

        if (op.Parts.HasFlag(AtmosVoxelBoxParts.Classification))
        {
            bool wholeChunk = x0 == 0 &&
                              x1 == dimensions.X - 1 &&
                              y0 == 0 &&
                              y1 == dimensions.Y - 1 &&
                              z0 == 0 &&
                              z1 == dimensions.Z - 1;

            awake = ApplyClassification(
                chunk,
                wholeChunk ? ClassificationShape.Chunk : ClassificationShape.Box,
                new Int3(x0, y0, z0),
                new Int3(x1, y1, z1),
                op.Classification,
                GasDisplacement.Delete);
        }

        bool setFaces = op.Parts.HasFlag(AtmosVoxelBoxParts.BlockedFaces);
        bool setPermeability = op.Parts.HasFlag(AtmosVoxelBoxParts.Permeability);
        if (setFaces || setPermeability)
        {
            var edgeFaces = ChunkFaces.None;
            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = x0; x <= x1; x++)
                {
                    ushort index = (ushort)(row + x);
                    if (IsSolidOrVoid(chunk, index))
                    {
                        solidOrVoidSkipped++;
                        continue;
                    }

                    if (setFaces && ApplyBlockedFaces(chunk, index, op.BlockedFaces, out var changedEdges))
                    {
                        WakeOnce(chunk, ref awake);
                        edgeFaces |= changedEdges;
                    }

                    if (setPermeability && ApplyPermeability(chunk, index, op.Permeability, out changedEdges))
                    {
                        WakeOnce(chunk, ref awake);
                        edgeFaces |= changedEdges;
                    }
                }
            }

            WakeSleepingNeighbors(chunk.GridPosition, edgeFaces);
        }

        if (op.Parts.HasFlag(AtmosVoxelBoxParts.ClearGas))
        {
            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = x0; x <= x1; x++)
                {
                    ushort index = (ushort)(row + x);
                    if (IsSolidOrVoid(chunk, index))
                        continue;

                    WakeOnce(chunk, ref awake);
                    for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
                        chunk.ActiveGases[gas].Moles[index] = 0f;

                    GasMixtureCells.ApplyTotals(chunk, index, default);
                }
            }
        }

        if (op.Parts.HasFlag(AtmosVoxelBoxParts.Temperature))
        {
            WakeOnce(chunk, ref awake);
            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = x0; x <= x1; x++)
                {
                    ushort index = (ushort)(row + x);
                    chunk.Temperature[index] = op.VoxelTemperature;
                    chunk.TotalPressure[index] = AtmosSolverMath.CalculatePressureAtVoxel(_config, chunk, index);
                }
            }

            chunk.MarkChanged();
        }

        foreach (var gas in op.Gases)
        {
            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = x0; x <= x1; x++)
                {
                    ushort index = (ushort)(row + x);
                    if (IsSolidOrVoid(chunk, index))
                        continue;

                    WakeOnce(chunk, ref awake);
                    HostGasInjection.Inject(chunk, index, gas.GasId, gas.Moles, op.GasTemperature, _config);
                }
            }
        }

        chunk.MarkChanged();
        return voxels;
    }

    private static bool IsSolidOrVoid(AtmosChunk chunk, ushort index)
    {
        int classification = chunk.VoxelRoomMap[index];
        return !VoxelClassification.IsAirRoom(classification);
    }

    private static void WakeOnce(AtmosChunk chunk, ref bool awake)
    {
        if (awake)
            return;

        chunk.Wake();
        awake = true;
    }
}
