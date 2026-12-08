using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers;

/// <summary>
///     Runs the <c>vacuum-cleanup</c> stage: it empties near-vacuum air voxels and settles chunks that went to sleep.
/// </summary>
/// <remarks>
///     <para>
///         The stage empties an air voxel whose pressure is positive and below
///         <see cref="GasTransportConfig.VacuumThreshold" /> when no neighboring air voxel reaches the threshold.
///         A neighbor can be in an adjacent chunk of the same simulation. A neighbor behind a blocked face does not
///         count. The stage classifies every covered voxel before it empties any, so every test reads the same
///         pressure field, and the result does not depend on the chunk, tile, or worker order. It reads the pressure
///         cache, which every commit keeps current.
///     </para>
///     <para>
///         The stage covers every awake chunk and every sleeping chunk whose <see cref="AtmosSolverChunk.SleepStamp" />
///         differs from the stamp in its <see cref="VacuumCleanupCoverage" />. A transport stage decides to sleep a
///         chunk before this stage runs, so without the second group a chunk could fall asleep with gas this stage
///         would have removed. Heat that a sleeping chunk receives also advances the stamp, so the stage looks again
///         at a chunk that cooled. The stage leaves such a chunk asleep, stores its stamp, and sets its transport
///         sleep timer to zero.
///     </para>
///     <para>
///         A run that finds every chunk asleep and the same <see cref="AtmosWorldSolverContext.SleepRevision" /> as
///         the last such run has nothing to cover, so it returns after the count of awake chunks.
///     </para>
/// </remarks>
[AtmosSolver(
    NumosStages.VacuumCleanup,
    RunsPerSecond = NumosStages.GasRunsPerSecond,
    Configurations = [GasTransportConfig.ConfigurationKey],
    Description = "Empties voxels below the vacuum threshold when every air neighbor is below it too.")]
internal sealed partial class VacuumCleanupSolver : IAtmosWorldSolver
{
    // Scratch for one simulation at a time, kept between runs so a steady run allocates nothing. A run writes every
    // entry before it reads it, so a restore can keep the arrays.
    [NumosIgnore] private AtmosSolverChunk[] _covered = [];
    [NumosIgnore] private int[] _due = [];
    [NumosIgnore] private int[] _activeAirCounts = [];
    [NumosIgnore] private int[] _offsets = [];
    [NumosIgnore] private ushort[] _marked = [];
    [NumosIgnore] private int[] _markedCounts = [];

    // The sleep revision at the start of the last run that found every chunk asleep. That run covered every chunk
    // whose stamp had changed, so a later run with no awake chunk and the same revision has nothing to cover. A restore
    // can change the coverage component, so it must drop the revision.
    [NumosIgnore] private long _settledRevision;
    [NumosScratch] private bool _isSettled;

    public void Solve(AtmosWorldSolverContext context)
    {
        long revision = context.SleepRevision;
        int awake = context.AwakeChunkCount;
        if (awake == 0 && _isSettled && revision == _settledRevision)
            return;

        Pascal threshold = GasTransportConfig.Get(context.Config).VacuumThreshold;
        IReadOnlyList<AtmosSimulation> simulations = context.Simulations;
        int simulationCount = simulations.Count;
        for (int index = 0; index < simulationCount; index++)
            Clean(context.Chunks(simulations[index]), threshold);

        _settledRevision = revision;
        _isSettled = awake == 0;
    }

    /// <summary>
    ///     Runs the stage over the chunks of one simulation.
    /// </summary>
    private void Clean(AtmosSolverChunks chunks, Pascal threshold)
    {
        int chunkCount = chunks.Count;
        if (_due.Length < chunkCount)
            _due = new int[Math.Max(chunkCount, _due.Length * 2)];

        int dueCount = chunks.FindSleepStampChanged(VacuumCleanupCoverage.Fields.SleepStamp, _due, includeAwake: true);
        if (dueCount == 0)
            return;

        EnsureChunkCapacity(dueCount);
        int coveredCount = 0;
        int totalActiveAirCount = 0;
        foreach (int due in _due.AsSpan(0, dueCount))
        {
            AtmosSolverChunk chunk = chunks[due];
            int activeAirCount = chunk.ActiveAirIndices.Length;
            _covered[coveredCount] = chunk;
            _activeAirCounts[coveredCount] = activeAirCount;
            _offsets[coveredCount] = totalActiveAirCount;
            totalActiveAirCount = checked(totalActiveAirCount + activeAirCount);
            coveredCount++;
        }

        try
        {
            if (totalActiveAirCount > 0)
                Empty(chunks, coveredCount, totalActiveAirCount, threshold);

            for (int index = 0; index < coveredCount; index++)
            {
                AtmosSolverChunk chunk = _covered[index];
                if (chunk.IsAwake)
                    continue;

                // The search found the chunk because its stored stamp differs, so the store changes it.
                chunk.GetVacuumCleanupCoverage().SleepStamp[0] = chunk.SleepStamp;
                chunk.MarkChanged();
                SleepPolicy.ResetTimer(chunk);
            }
        }
        finally
        {
            Array.Clear(_covered, 0, coveredCount);
        }
    }

    /// <summary>
    ///     Classifies the active voxels of every covered chunk, then empties the ones the classification marked.
    /// </summary>
    private void Empty(AtmosSolverChunks chunks, int coveredCount, int totalActiveAirCount, Pascal threshold)
    {
        VoxelWorkItem[] items = VoxelTiling.Rent(
            new CoveredActiveAirCounts(_activeAirCounts),
            coveredCount,
            VoxelTiling.GetTileSize(totalActiveAirCount, AtmosParallel.WorkerCount),
            out int itemCount);

        try
        {
            EnsureMarkCapacity(totalActiveAirCount, itemCount);
            AtmosParallel.Run(
                itemCount,
                new ClassifyAction(chunks, _covered, _offsets, items, _marked, _markedCounts, threshold));

            // A chunk's tiles are adjacent, so each chunk gets at most one writer.
            int item = 0;
            while (item < itemCount)
            {
                int index = items[item].WorkspaceIndex;
                int end = item;
                int markedCount = 0;
                while (end < itemCount && items[end].WorkspaceIndex == index)
                    markedCount += _markedCounts[end++];

                if (markedCount > 0)
                {
                    AtmosChunkWriter writer = _covered[index].BeginWrite([]);
                    for (int tile = item; tile < end; tile++)
                    {
                        int first = _offsets[index] + items[tile].Start;
                        foreach (ushort voxel in _marked.AsSpan(first, _markedCounts[tile]))
                            writer.ClearToVacuum(voxel);
                    }

                    writer.Complete();
                }

                item = end;
            }
        }
        finally
        {
            VoxelTiling.Return(items);
        }
    }

    /// <summary>
    ///     Writes the voxels of one tile that the stage empties into <paramref name="marked" />.
    /// </summary>
    /// <returns>The number of voxels written.</returns>
    /// <remarks>
    ///     The pressure scan only collects candidates, and a second loop tests their neighbors and compacts the list in
    ///     place. A neighbor call inside the scan keeps so many values live that the JIT spills the scan's counters to
    ///     the stack. That cost about 7 cycles per voxel in a station of resting air, where no voxel is a candidate.
    /// </remarks>
    private static int ClassifyTile(
        AtmosSolverChunks chunks, AtmosSolverChunk chunk, VoxelWorkItem item, Span<ushort> marked, Pascal threshold)
    {
        ReadOnlySpan<float> pressures = chunk.Pressure;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices.Slice(item.Start, item.Length);
        int candidateCount = 0;
        foreach (ushort voxel in activeAir)
        {
            Pascal pressure = pressures[voxel];
            if (pressure > 0f && pressure < threshold)
                marked[candidateCount++] = voxel;
        }

        if (candidateCount == 0)
            return 0;

        ReadOnlySpan<int> rooms = chunk.Classification;
        Int3 dimensions = chunk.Dimensions;
        int count = 0;
        for (int index = 0; index < candidateCount; index++)
        {
            ushort voxel = marked[index];
            if (!HasNeighborAtOrAboveThreshold(chunks, chunk, pressures, rooms, dimensions, voxel, threshold))
                marked[count++] = voxel;
        }

        return count;
    }

    /// <summary>
    ///     Returns whether an orthogonally adjacent air voxel keeps a voxel from being emptied.
    /// </summary>
    /// <remarks>
    ///     A neighbour behind a blocked face does not count, like a solid neighbour. A face with a permeability below 1
    ///     counts.
    /// </remarks>
    private static bool HasNeighborAtOrAboveThreshold(
        AtmosSolverChunks chunks, AtmosSolverChunk chunk, ReadOnlySpan<float> pressures, ReadOnlySpan<int> rooms,
        Int3 dimensions, ushort voxel, Pascal threshold)
    {
        int row = voxel / dimensions.X;
        var position = new Int3(voxel % dimensions.X, row % dimensions.Y, row / dimensions.Y);
        bool restricted = chunk.HasRestrictedFaces;
        ReadOnlySpan<VoxelFaces> blockedFaces = restricted ? chunk.BlockedFaces : default;
        ReadOnlySpan<Int3> directions = AtmosSolverChunk.NeighborDirections;
        for (int slot = 0; slot < directions.Length; slot++)
        {
            Int3 direction = directions[slot];
            if (dimensions.Z == 1 && direction.Z != 0)
                continue;

            Int3 neighbor = position + direction;
            if (neighbor.IsWithin(dimensions))
            {
                int neighborIndex = IndexOf(neighbor, dimensions);
                if (TransportChunk.IsAirRoom(rooms[neighborIndex]) && pressures[neighborIndex] >= threshold &&
                    (!restricted ||
                     !VoxelFaceDirections.IsFaceBlocked(blockedFaces[voxel], blockedFaces[neighborIndex], slot)))
                    return true;

                continue;
            }

            if (!chunks.TryGet(new AtmosChunkHandle(chunk.Position + direction), out AtmosSolverChunk other))
                continue;

            Int3 otherDimensions = other.Dimensions;
            int otherIndex = IndexOf((neighbor + otherDimensions) % otherDimensions, otherDimensions);
            if (TransportChunk.IsAirRoom(other.Classification[otherIndex]) && other.Pressure[otherIndex] >= threshold &&
                ((!restricted && !other.HasRestrictedFaces) ||
                 !VoxelFaceDirections.IsFaceBlocked(chunk.BlockedFaces[voxel], other.BlockedFaces[otherIndex], slot)))
                return true;
        }

        return false;
    }

    private static int IndexOf(Int3 position, Int3 dimensions)
    {
        return position.X + position.Y * dimensions.X + position.Z * dimensions.X * dimensions.Y;
    }

    private void EnsureChunkCapacity(int chunkCount)
    {
        if (_covered.Length >= chunkCount)
            return;

        int length = Math.Max(chunkCount, _covered.Length * 2);
        _covered = new AtmosSolverChunk[length];
        _activeAirCounts = new int[length];
        _offsets = new int[length];
    }

    private void EnsureMarkCapacity(int totalActiveAirCount, int itemCount)
    {
        if (_marked.Length < totalActiveAirCount)
            _marked = new ushort[Math.Max(totalActiveAirCount, _marked.Length * 2)];

        if (_markedCounts.Length < itemCount)
            _markedCounts = new int[Math.Max(itemCount, _markedCounts.Length * 2)];
    }

    private readonly struct CoveredActiveAirCounts(int[] counts) : IActiveAirCounts
    {
        public int GetActiveAirCount(int index)
        {
            return counts[index];
        }
    }

    /// <summary>
    ///     Classifies one tile. Each tile writes its marks at its own offset, the active-air position of its first
    ///     voxel across the covered chunks, so tiles never share a slot.
    /// </summary>
    private readonly struct ClassifyAction(
        AtmosSolverChunks chunks,
        AtmosSolverChunk[] covered,
        int[] offsets,
        VoxelWorkItem[] items,
        ushort[] marked,
        int[] markedCounts,
        Pascal threshold) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            VoxelWorkItem item = items[index];
            Span<ushort> slots = marked.AsSpan(offsets[item.WorkspaceIndex] + item.Start, item.Length);
            markedCounts[index] = ClassifyTile(chunks, covered[item.WorkspaceIndex], item, slots, threshold);
        }
    }
}

/// <summary>
///     Holds the sleep stamp of a chunk when <c>vacuum-cleanup</c> last covered it while it slept.
/// </summary>
/// <remarks>
///     The stage covers a sleeping chunk once each time its stamp advances. It compares
///     <see cref="AtmosSolverChunk.SleepStamp" /> with <see cref="SleepStamp" />, covers the chunk when the two differ,
///     and then stores the chunk's stamp. A chunk without the storage reads zero. The stage creates the storage the
///     first time it covers a sleeping chunk.
/// </remarks>
[ChunkComponent("numos/vacuum-cleanup/coverage")]
public partial struct VacuumCleanupCoverage
{
    /// <summary>
    ///     The chunk's <see cref="AtmosSolverChunk.SleepStamp" /> when the stage last covered it while it slept.
    /// </summary>
    [NumosSerialize, PerChunk] public int SleepStamp;
}
