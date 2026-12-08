using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CommunityToolkit.HighPerformance.Helpers;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.API;

/// <summary>
///     The engine behind <see cref="AtmosTransferBatch" />: the open batch of a world, its lanes, and the passes of
///     <see cref="Apply" />.
/// </summary>
/// <remarks>
///     <para>
///         A world keeps one engine for its lifetime, so all batches use the same buffers again. One batch is open at a
///         time. The generation increases when a batch starts, when the stage applies it, and at the end of its stage.
///         As a result, <see cref="ThrowIfStale" /> throws for a handle from a previous batch.
///     </para>
///     <para>
///         <see cref="Apply" /> runs these passes for a batch with a lane record:
///     </para>
///     <list type="number">
///         <item>
///             On the tick thread, the engine puts the lanes in order. Then it reserves the range of each lane in the
///             bucket of each storage that the lane touches, in lane order. The reserved position sets the position of
///             an entry in its bucket.
///         </item>
///         <item>
///             On the tick thread, the engine opens one internal writer for each bucket, so a different open writer
///             causes an exception before the engine writes.
///         </item>
///         <item>
///             In parallel for each lane, the engine scales the overdrawn debits and then writes the records into the
///             reserved ranges. This pass reads moles and does not write to a chunk, so a lane can read all storages.
///         </item>
///         <item>
///             In parallel for each bucket, the engine makes channels, adds the entries together in bucket order, and
///             commits them. Each item reads and writes only its own storage.
///         </item>
///         <item>
///             On the tick thread, the engine closes the writers in storage order. This calls MarkChanged on each
///             changed storage, wakes chunks, and adds the counts.
///         </item>
///     </list>
///     <para>
///         A batch of direct records only does not use entries. <see cref="DirectTransfers" /> scales the records and
///         adds them together on the tick thread, and the commits run in parallel for each storage. The result has the
///         same bits as the passes above.
///     </para>
///     <para>
///         Which worker runs which item has no effect on a pass, so the worker count has no effect on the bits.
///     </para>
/// </remarks>
internal sealed class TransferEngine
{
    /// <summary>
    ///     The gas ID of a heat record.
    /// </summary>
    internal const int HeatGas = -1;

    /// <summary>
    ///     The scale limit for an overdraw of an <see cref="AtmosOverdraw.Fail" /> batch. In checked mode, a smaller
    ///     scale causes an exception.
    /// </summary>
    private const double FailScale = 1.0 - ChunkCommit.RelativeTolerance;

    private readonly List<TransferBucket> _buckets = [];
    private readonly Comparison<int> _bucketOrder;
    private readonly Dictionary<AtmosChunk, int> _bucketByStorage = new(ReferenceEqualityComparer.Instance);
    private readonly TransferLane _direct = new();
    private readonly DirectTransfers _directs = new();
    private readonly List<TransferLane> _freeLanes = [];
    private readonly Dictionary<AtmosChunk, TransferLane> _laneBySource = new(ReferenceEqualityComparer.Instance);
    private readonly List<TransferLane> _lanes = [];
    private int _bucketCount;
    private int[] _closeOrder = [];
    private int _generation;
    private bool _hasDirectDebits;
    private bool _open;
    private TransferLane[] _ordered = [];
    private int _orderedCount;
    private AtmosSolverTickScope? _scope;

    internal TransferEngine()
    {
        // A span sort with an IComparer makes a delegate on each call, so the engine keeps one.
        _bucketOrder = CompareBuckets;
    }

    internal bool IsChecked { get; private set; }

    internal bool FailsOnOverdraw { get; private set; }

    internal string StageName { get; private set; } = "";

    internal AtmosConfigSnapshot Config { get; private set; } = null!;

    internal static bool IsAir(int classification)
    {
        return classification != VoxelClassification.RoomSolid && classification != VoxelClassification.RoomVoid;
    }

    /// <summary>
    ///     Opens a batch for the running stage.
    /// </summary>
    internal AtmosTransferBatch Begin(AtmosSolverTickScope scope, AtmosOverdraw overdraw)
    {
        if (_open)
        {
            throw new InvalidOperationException(
                "A transfer batch is already open in this stage. Apply it before you begin another.");
        }

        ClearBatch();
        _generation++;
        _open = true;
        _scope = scope;
        AtmosWorldSolverPipeline solvers = scope.World.Solvers;
        IsChecked = solvers.CheckedCommits;
        FailsOnOverdraw = overdraw == AtmosOverdraw.Fail;
        StageName = solvers.RunningStageName;
        Config = scope.Config;
        _direct.Open(null, null, 0, _generation);
        return new AtmosTransferBatch(this, _generation);
    }

    /// <summary>
    ///     Closes an open batch at the end of its stage and releases all chunk references.
    /// </summary>
    /// <returns><see langword="true" /> if the stage did not apply its open batch.</returns>
    /// <remarks>
    ///     The pipeline calls this on the tick thread after each stage, also when the stage throws, so this method does
    ///     not throw.
    /// </remarks>
    internal bool EndStage()
    {
        bool leftOpen = _open;
        _open = false;
        _generation++;
        ClearBatch();
        _scope = null;
        return leftOpen;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfStale(int generation)
    {
        if (generation != _generation || !_open)
            ThrowApplied();

        _scope!.ThrowIfClosed();
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void ThrowApplied()
    {
        throw new InvalidOperationException(
            "This transfer batch is applied or its stage has returned. Begin a new batch with BeginTransfers.");
    }

    internal void AppendDirect(in AtmosTransferCell from, in AtmosTransferCell to, int gasId, float moles, bool isVent)
    {
        ThrowIfOffTickThread();
        if (_lanes.Count != 0)
        {
            throw new InvalidOperationException(
                "A transfer batch with a lane takes no direct Move or Vent. Append the debits to the lanes.");
        }

        CheckCell(in from);
        if (!isVent)
            CheckCell(in to);

        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        if (!KeepAmount(moles))
            return;

        DirectTransfers directs = _directs;
        int source = directs.CellOf(in from);
        directs.CaptureSourceTemperature(source, in from, Config);
        int target = isVent ? -1 : directs.CellOf(in to);
        directs.AddMove(source, target, gasId, moles);
        _hasDirectDebits = true;
    }

    internal void AppendDirect(in AtmosTransferCell from, in AtmosTransferCell to, ReadOnlySpan<float> moles)
    {
        ThrowIfOffTickThread();
        if (_lanes.Count != 0)
        {
            throw new InvalidOperationException(
                "A transfer batch with a lane takes no direct Move or Vent. Append the debits to the lanes.");
        }

        CheckCell(in from);
        CheckCell(in to);
        for (int gasId = 0; gasId < moles.Length; gasId++)
        {
            if (!KeepAmount(moles[gasId]))
                continue;

            DirectTransfers directs = _directs;
            int source = directs.CellOf(in from);
            directs.CaptureSourceTemperature(source, in from, Config);
            int target = directs.CellOf(in to);
            _hasDirectDebits = true;
            directs.AddMoves(this, source, target, gasId, moles);
            return;
        }
    }

    internal void AppendDirectHeat(in AtmosTransferCell from, in AtmosTransferCell to, double heat)
    {
        ThrowIfOffTickThread();
        CheckCell(in from);
        CheckCell(in to);
        if (!KeepHeat(heat))
            return;

        DirectTransfers directs = _directs;
        int source = directs.CellOf(in from);
        int target = directs.CellOf(in to);
        directs.AddHeat(source, target, heat);
    }

    internal AtmosTransferLane OpenLane(
        AtmosChunk source, float[]? volumes, int owner, AtmosSolverTickScope sourceScope)
    {
        ThrowIfOffTickThread();
        if (!ReferenceEquals(sourceScope, _scope))
            throw new ArgumentException("The source belongs to another tick or world.", nameof(source));

        if (_hasDirectDebits)
        {
            throw new InvalidOperationException(
                "A transfer batch with a direct Move or Vent takes no lane, so every debit of a cell is in one place.");
        }

        if (_laneBySource.ContainsKey(source))
            throw new InvalidOperationException("The source already has a lane in this transfer batch.");

        TransferLane lane;
        if (_freeLanes.Count > 0)
        {
            lane = _freeLanes[^1];
            _freeLanes.RemoveAt(_freeLanes.Count - 1);
        }
        else
        {
            lane = new TransferLane();
        }

        lane.Open(source, volumes, owner, _generation);
        _lanes.Add(lane);
        _laneBySource.Add(source, lane);
        return new AtmosTransferLane(this, lane, _generation);
    }

    /// <summary>
    ///     Throws when a cell is default or from a different tick or world.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckCell(in AtmosTransferCell cell)
    {
        if (!ReferenceEquals(cell.Scope, _scope))
            ThrowForeignCell();
    }

    /// <summary>
    ///     Returns true if a mole amount goes into the batch: a positive, finite amount does. The batch discards zero.
    ///     It also discards all other amounts when checked mode is off, and throws for them when checked mode is on.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool KeepAmount(float moles)
    {
        if (moles > 0f && moles < float.PositiveInfinity)
            return true;

        if (moles != 0f && IsChecked)
            ThrowBadMoles(moles);

        return false;
    }

    /// <summary>
    ///     Returns true if a heat goes into the batch: a finite heat other than zero does. In checked mode, the batch
    ///     throws for a non-finite heat. When checked mode is off, the batch discards it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool KeepHeat(double heat)
    {
        if (double.IsFinite(heat))
            return heat != 0d;

        if (IsChecked)
            ThrowBadHeat(heat);

        return false;
    }

    internal bool IsAllocated(int pageIndex, ushort cell)
    {
        return cell < AtmosGasMixturePool.PageSize &&
               _scope!.World.GasMixtures.IsAllocatedUnlocked(pageIndex * AtmosGasMixturePool.PageSize + cell);
    }

    internal AtmosCommitDiagnostics Apply(int generation)
    {
        ThrowIfStale(generation);
        ThrowIfOffTickThread();
        AtmosSolverTickScope scope = _scope!;
        int debitsScaled = 0;
        double smallestScale = 1d;
        CommitCounts totals = default;
        try
        {
            if (LanesHaveRecords())
            {
                // The lane passes use the direct records first, because the batch order makes this necessary.
                _directs.CopyTo(_direct);
                ApplyLanes(scope, ref totals, ref debitsScaled, ref smallestScale);
            }
            else if (_directs.Count != 0)
            {
                ApplyDirect(scope, ref totals);
                debitsScaled = _directs.DebitsScaled;
                smallestScale = _directs.SmallestScale;
            }
        }
        finally
        {
            _open = false;
            _generation++;
            foreach (TransferLane lane in _lanes)
                lane.Generation = -1;
        }

        return AtmosCommitDiagnostics.From(in totals, debitsScaled, smallestScale);
    }

    private bool LanesHaveRecords()
    {
        foreach (TransferLane lane in _lanes)
        {
            if (lane.Count > 0)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Applies a batch with one or more lane records through the lane passes in the remarks of the class.
    /// </summary>
    private void ApplyLanes(
        AtmosSolverTickScope scope, ref CommitCounts totals, ref int debitsScaled, ref double smallestScale)
    {
        OrderLanes();
        for (int index = 0; index < _orderedCount; index++)
            Reserve(_ordered[index]);

        // A later reservation can make the array of a bucket larger, so the lanes get the arrays after the last
        // reservation.
        for (int index = 0; index < _orderedCount; index++)
        {
            TransferLane lane = _ordered[index];
            for (int slot = 0; slot < lane.StorageCount; slot++)
            {
                if (lane.EntryCounts[slot] != 0)
                    lane.SlotEntries[slot] = _buckets[lane.SlotBuckets[slot]].Entries;
            }
        }

        OpenWriters(scope);
        try
        {
            ParallelPhase.Run(_orderedCount, new ScatterLaneAction(this));
            ParallelPhase.Run(_bucketCount, new CommitBucketAction(this));
        }
        catch
        {
            // If checked mode throws, the writers stay open. This code closes them, so the stage can open a writer or
            // start a batch on the same chunks after the stage gets the exception.
            for (int index = 0; index < _bucketCount; index++)
                CloseUnwritten(scope, _buckets[index]);

            throw;
        }

        CloseWriters(scope, ref totals);
        for (int index = 0; index < _orderedCount; index++)
        {
            TransferLane lane = _ordered[index];
            debitsScaled += lane.DebitsScaled;
            smallestScale = Math.Min(smallestScale, lane.SmallestScale);
        }
    }

    /// <summary>
    ///     Applies a batch of direct records only, with the arithmetic of the lane passes but without entries.
    /// </summary>
    /// <remarks>
    ///     On the tick thread, the pass opens one writer for each storage. Then it scales the records and adds them
    ///     together in append order into rows of <see cref="DirectTransfers" />. The commits then run in parallel for
    ///     each storage.
    /// </remarks>
    private void ApplyDirect(AtmosSolverTickScope scope, ref CommitCounts totals)
    {
        DirectTransfers directs = _directs;
        for (int storage = 0; storage < directs.StorageCount; storage++)
        {
            AtmosChunk chunk = directs.Storages[storage]!;
            int bucket = CreateBucket(chunk, directs.Volumes[storage], directs.Owners[storage]);
            _bucketByStorage.Add(chunk, bucket);
        }

        OpenWriters(scope);
        try
        {
            directs.Net(this);
            ParallelPhase.Run(_bucketCount, new CommitDirectAction(this));
        }
        catch
        {
            for (int index = 0; index < _bucketCount; index++)
                CloseUnwritten(scope, _buckets[index]);

            throw;
        }

        CloseWriters(scope, ref totals);
    }

    /// <summary>
    ///     Scales one lane's overdrawn debits, then writes its entries into the reserved bucket ranges.
    /// </summary>
    private void ScatterLane(int index)
    {
        TransferLane lane = _ordered[index];
        lane.ScaleDebits(this);
        lane.Scatter();
    }

    private void CommitBucket(int index)
    {
        _buckets[index].Commit(Config);
    }

    private void CommitDirect(int index)
    {
        // ApplyDirect makes bucket i for storage i of the direct records.
        _directs.Commit(index, _buckets[index]);
    }

    /// <summary>
    ///     Puts the direct records first, then the lanes in storage order. The method removes lanes without records.
    /// </summary>
    private void OrderLanes()
    {
        _lanes.Sort(static (left, right) => CompareStorages(
            left.IsPageSource, left.SourceOwner, left.Source!.GridPosition,
            right.IsPageSource, right.SourceOwner, right.Source!.GridPosition));

        if (_ordered.Length < _lanes.Count + 1)
            _ordered = new TransferLane[Math.Max(_lanes.Count + 1, _ordered.Length * 2)];

        _orderedCount = 0;
        if (_direct.Count > 0)
            _ordered[_orderedCount++] = _direct;

        foreach (TransferLane lane in _lanes)
        {
            if (lane.Count > 0)
                _ordered[_orderedCount++] = lane;
        }
    }

    /// <summary>
    ///     Reserves the range of a lane in the bucket of each storage that the lane touches. This method runs on the
    ///     tick thread, lane by lane in batch order, so each range is at the position that a sequential append gives
    ///     it.
    /// </summary>
    private void Reserve(TransferLane lane)
    {
        for (int slot = 0; slot < lane.StorageCount; slot++)
        {
            int count = lane.EntryCounts[slot];
            if (count == 0)
                continue;

            AtmosChunk storage = lane.Storages[slot]!;
            ref int bucketIndex = ref CollectionsMarshal.GetValueRefOrAddDefault(_bucketByStorage, storage, out bool exists);
            if (!exists)
                bucketIndex = CreateBucket(storage, lane.StorageVolumes[slot], lane.StorageOwners[slot]);

            TransferBucket bucket = _buckets[bucketIndex];
            lane.Cursors[slot] = bucket.Reserve(count);
            lane.SlotBuckets[slot] = bucketIndex;
            bucket.HasGas |= lane.MaxGasId >= 0;
        }
    }

    private int CreateBucket(AtmosChunk storage, float[]? volumes, int owner)
    {
        if (_bucketCount == _buckets.Count)
            _buckets.Add(new TransferBucket());

        _buckets[_bucketCount].Open(storage, volumes, owner);
        return _bucketCount++;
    }

    /// <summary>
    ///     Opens the internal writer of each bucket. When one storage has a writer, this method closes the writers that
    ///     it opened and throws, before it writes.
    /// </summary>
    private void OpenWriters(AtmosSolverTickScope scope)
    {
        ChunkCommitPool pool = scope.World.CommitPool;
        for (int index = 0; index < _bucketCount; index++)
        {
            TransferBucket bucket = _buckets[index];
            ChunkCommit commit = pool.Rent();
            if (Interlocked.CompareExchange(ref bucket.Storage.OpenWriter, commit, null) != null)
            {
                pool.Return(commit);
                for (int opened = 0; opened < index; opened++)
                    CloseUnwritten(scope, _buckets[opened]);

                throw new InvalidOperationException(
                    "A chunk writer is open on a chunk or page that the transfer batch changes. Complete it before " +
                    "you apply the batch.");
            }

            scope.WriterOpened();
            commit.Open(bucket.Storage, bucket.Volumes, Config, StageName, IsChecked);
            bucket.Writer = commit;
        }
    }

    private static void CloseUnwritten(AtmosSolverTickScope scope, TransferBucket bucket)
    {
        ChunkCommit? commit = bucket.Writer;
        if (commit == null)
            return;

        commit.Close();
        bucket.Writer = null;
        Volatile.Write(ref bucket.Storage.OpenWriter, null);
        scope.World.CommitPool.Return(commit);
        scope.WriterClosed(bucket.Storage, default, false, false);
    }

    /// <summary>
    ///     Closes the writer of each bucket in storage order. For each changed storage, it calls MarkChanged one time
    ///     and adds the counts. It also wakes a sleeping chunk if the gas cells of the chunk changed a stored value.
    /// </summary>
    /// <remarks>
    ///     The writers close on the tick thread, so each wake runs immediately, in grid order.
    /// </remarks>
    private void CloseWriters(AtmosSolverTickScope scope, ref CommitCounts totals)
    {
        if (_closeOrder.Length < _bucketCount)
            _closeOrder = new int[Math.Max(_bucketCount, _closeOrder.Length * 2)];

        Span<int> order = _closeOrder.AsSpan(0, _bucketCount);
        for (int index = 0; index < order.Length; index++)
            order[index] = index;

        List<TransferBucket> buckets = _buckets;
        order.Sort(_bucketOrder);

        ChunkCommitPool pool = scope.World.CommitPool;
        foreach (int index in order)
        {
            TransferBucket bucket = buckets[index];
            ChunkCommit commit = bucket.Writer!;
            AtmosChunk storage = bucket.Storage;
            bool changed = commit.BitsChanged;
            bool openedAsleep = commit.OpenedAsleep;
            bool wake = openedAsleep && changed;
            if (commit.OpenedWithSleepRequest && changed)
                Volatile.Write(ref storage.PendingSleep, 0);

            CommitCounts counts = commit.Close();
            bucket.Writer = null;
            Volatile.Write(ref storage.OpenWriter, null);
            pool.Return(commit);

            bucket.VoxelsWritten = counts.VoxelsWritten;
            if (counts.VoxelsWritten != 0)
                storage.MarkChanged();

            scope.WriterClosed(
                storage, in counts, wake && !storage.IsAwake,
                AtmosSolverTickScope.IsWrittenAsleep(openedAsleep, changed, in counts));
            CommitCounts.AddInterlocked(ref totals, in counts);
        }
    }

    /// <summary>
    ///     Puts storages in the order of the batch: grid chunks by simulation, then by position (X, then Y, then Z),
    ///     then mixture pages by index.
    /// </summary>
    private static int CompareStorages(
        bool leftIsPage, int leftOwner, Int3 leftPosition, bool rightIsPage, int rightOwner, Int3 rightPosition)
    {
        if (leftIsPage != rightIsPage)
            return leftIsPage ? 1 : -1;

        int comparison = leftOwner.CompareTo(rightOwner);
        if (comparison != 0 || leftIsPage)
            return comparison;

        return Int3.CompareXYZ(leftPosition, rightPosition);
    }

    /// <summary>
    ///     Returns the lanes to the free list and releases all chunk references of the last batch.
    /// </summary>
    private void ClearBatch()
    {
        foreach (TransferLane lane in _lanes)
        {
            lane.Clear();
            _freeLanes.Add(lane);
        }

        _lanes.Clear();
        _laneBySource.Clear();
        _direct.Clear();
        _directs.Clear();
        for (int index = 0; index < _bucketCount; index++)
            _buckets[index].Clear();

        _bucketCount = 0;
        _bucketByStorage.Clear();
        _orderedCount = 0;
        Array.Clear(_ordered);
        _hasDirectDebits = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfOffTickThread()
    {
        if (Environment.CurrentManagedThreadId != _scope!.ThreadId)
            ThrowOffTickThread();
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowOffTickThread()
    {
        throw new InvalidOperationException("Call this on the solver callback thread.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowForeignCell()
    {
        throw new ArgumentException("The transfer cell is default or belongs to another tick or world.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void ThrowBadMoles(float moles)
    {
        ThrowBadAmount($"{moles} mol");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowBadHeat(double heat)
    {
        ThrowBadAmount($"{heat} J");
    }

    [DoesNotReturn]
    private void ThrowBadAmount(string amount)
    {
        throw new InvalidOperationException(
            $"Checked transfer: stage '{StageName}' appended {amount}. An amount must be finite, and moles must not " +
            "be negative.");
    }

    /// <summary>
    ///     Throws in checked mode for an overdraw of an <see cref="AtmosOverdraw.Fail" /> batch that is more than
    ///     rounding.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void ReportOverdraw(AtmosChunk storage, ushort voxel, int gasId, float held, double requested)
    {
        double scale = held / requested;
        if (!IsChecked || !FailsOnOverdraw || scale >= FailScale)
            return;

        throw new InvalidOperationException(
            $"Checked transfer: stage '{StageName}' debits {requested} mol of gas {gasId} from voxel {voxel} of " +
            $"{storage.GridPosition}, which holds {held} mol. Open the batch with AtmosOverdraw.Share when the debits " +
            "are requests.");
    }

    private int CompareBuckets(int left, int right)
    {
        TransferBucket first = _buckets[left];
        TransferBucket second = _buckets[right];
        return CompareStorages(
            first.Volumes != null, first.Owner, first.Storage.GridPosition,
            second.Volumes != null, second.Owner, second.Storage.GridPosition);
    }

    private readonly struct ScatterLaneAction(TransferEngine engine) : IAction
    {
        public void Invoke(int index)
        {
            engine.ScatterLane(index);
        }
    }

    private readonly struct CommitBucketAction(TransferEngine engine) : IAction
    {
        public void Invoke(int index)
        {
            engine.CommitBucket(index);
        }
    }

    private readonly struct CommitDirectAction(TransferEngine engine) : IAction
    {
        public void Invoke(int index)
        {
            engine.CommitDirect(index);
        }
    }
}

/// <summary>
///     One record of a transfer batch.
/// </summary>
/// <param name="SourceSlot">The lane slot of the storage that gives the gas or the heat.</param>
/// <param name="TargetSlot">The lane slot of the storage that gets it, or -1 for a vent.</param>
/// <param name="From">The source voxel.</param>
/// <param name="To">The target voxel.</param>
/// <param name="GasId">The gas, or <see cref="TransferEngine.HeatGas" /> for heat.</param>
/// <param name="Amount">The moles, which an overdraw scales in the record, or the heat in joules.</param>
/// <param name="FromTemperature">
///     The validated temperature of the source voxel, which the lane read when it appended the record.
/// </param>
internal record struct TransferRecord(
    int SourceSlot, int TargetSlot, ushort From, ushort To, int GasId, double Amount, float FromTemperature);

/// <summary>
///     One entry of a bucket: a change to one voxel of the bucket's storage.
/// </summary>
/// <param name="Voxel">The voxel.</param>
/// <param name="Kind">What the entry does.</param>
/// <param name="GasId">The gas, or <see cref="TransferEngine.HeatGas" /> for heat.</param>
/// <param name="Amount">The moles of a debit or a credit, or the heat in joules.</param>
/// <param name="FromTemperature">The temperature at which the gas of a credit goes into the voxel.</param>
internal readonly record struct TransferEntry(
    ushort Voxel, TransferEntryKind Kind, int GasId, double Amount, float FromTemperature);

internal enum TransferEntryKind : byte
{
    Debit,
    Credit,
    Heat,
}

/// <summary>
///     The records that one source storage, or the direct append calls, give a batch, and the storages that they touch.
/// </summary>
/// <remarks>
///     A lane keeps a slot for each storage that it touches, so a record holds two small slot numbers and not two
///     references.
///     Each slot counts the entries the lane gives its storage. The reservation gives each slot a write cursor in the
///     storage's bucket. One thread at a time appends, and the scatter pass of the same lane is the only reader.
/// </remarks>
internal sealed class TransferLane
{
    /// <summary>
    ///     When the storage count is more than this limit, <see cref="SlotOf" /> finds slots in a dictionary.
    /// </summary>
    private const int LinearSlotLimit = 8;

    private AtmosChunk? _lastStorage;
    private int _lastSlot;
    private AtmosChunk? _previousStorage;
    private int _previousSlot;
    private Dictionary<AtmosChunk, int>? _slotByStorage;

    // These fields keep the last source voxel that CheckSourceVoxel accepted, and its validated temperature. Records
    // usually repeat a voxel for each gas and face, so most append calls do not do the check and the read again.
    private int _checkedVoxel;
    private float _checkedTemperature;

    // These fields are overdraw scratch data. The index of _sums is the gas ID, and _sums is zero between runs. _seen
    // holds the epoch of the lane that last started a run at each source voxel. NoteRun sets _voxelsComeBack when a
    // voxel starts a second run.
    private double[] _sums = [];
    private int[] _seen = [];
    private int _seenEpoch;
    private int _runVoxel;
    private bool _voxelsComeBack;
    private int[] _sourceColumns = [];

    // These fields are the overdraw scratch data of ScaleByTable. Each (slot, source voxel) pair with a debit in a
    // record gets a cell. _cellSums holds the sum of each cell and gas at cell · (MaxGasId + 1) + gas, and _recordCells
    // holds the cell of each record.
    private Dictionary<long, int>? _cellByKey;
    private int[] _recordCells = [];
    private double[] _cellSums = [];
    private int[] _slotColumns = [];

    internal TransferRecord[] Records = new TransferRecord[16];
    internal int Count;
    internal int MaxGasId = -1;

    /// <summary>
    ///     The generation of the batch of the lane, or -1 after the stage applied its batch.
    /// </summary>
    internal int Generation = -1;

    internal AtmosChunk? Source;
    internal float[]? SourceVolumes;
    internal int SourceOwner;

    internal AtmosChunk?[] Storages = new AtmosChunk?[4];
    internal float[]?[] StorageVolumes = new float[]?[4];
    internal int[] StorageOwners = new int[4];

    /// <summary>
    ///     The number of entries the lane gives each slot's storage.
    /// </summary>
    internal int[] EntryCounts = new int[4];

    /// <summary>
    ///     The next write position of each slot in its bucket, from the reservation.
    /// </summary>
    internal int[] Cursors = new int[4];
    internal int[] SlotBuckets = new int[4];
    internal TransferEntry[]?[] SlotEntries = new TransferEntry[]?[4];
    internal int StorageCount;

    internal int DebitsScaled;
    internal double SmallestScale = 1d;

    internal bool IsPageSource => SourceVolumes != null;

    /// <summary>
    ///     Starts the lane. A lane with a source gives the source slot 0.
    /// </summary>
    internal void Open(AtmosChunk? source, float[]? sourceVolumes, int owner, int generation)
    {
        Generation = generation;
        Source = source;
        SourceVolumes = sourceVolumes;
        SourceOwner = owner;
        _runVoxel = -1;
        _checkedVoxel = -1;
        _voxelsComeBack = false;
        if (source == null)
            return;

        SlotOf(source, sourceVolumes, owner);
        if (_seen.Length < source.VoxelCount)
        {
            _seen = new int[source.VoxelCount];
            _seenEpoch = 0;
        }

        // A wrapped epoch can be equal to a previous stamp, so the table starts again.
        if (++_seenEpoch == int.MaxValue)
        {
            Array.Clear(_seen);
            _seenEpoch = 1;
        }
    }

    internal void Clear()
    {
        Array.Clear(Storages, 0, StorageCount);
        Array.Clear(StorageVolumes, 0, StorageCount);
        Array.Clear(SlotEntries, 0, StorageCount);
        Array.Clear(EntryCounts, 0, StorageCount);
        _slotByStorage?.Clear();
        _lastStorage = null;
        _previousStorage = null;
        StorageCount = 0;
        Count = 0;
        MaxGasId = -1;
        Source = null;
        SourceVolumes = null;
        Generation = -1;
        DebitsScaled = 0;
        SmallestScale = 1d;
    }

    /// <summary>
    ///     Returns the slot of a storage, and adds a slot for a storage that has no slot.
    /// </summary>
    /// <remarks>
    ///     Records usually repeat a target for each gas, and a direct record finds its source and then its target. A
    ///     two-entry cache of the last two storages gives the result for most calls with a reference compare. With more
    ///     than <see cref="LinearSlotLimit" /> storages, a miss causes a dictionary lookup.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int SlotOf(AtmosChunk storage, float[]? volumes, int owner)
    {
        if (ReferenceEquals(storage, _lastStorage))
            return _lastSlot;

        if (ReferenceEquals(storage, _previousStorage))
        {
            (_previousStorage, _lastStorage) = (_lastStorage, storage);
            (_previousSlot, _lastSlot) = (_lastSlot, _previousSlot);
            return _lastSlot;
        }

        return FindOrAddSlot(storage, volumes, owner);
    }

    private int FindOrAddSlot(AtmosChunk storage, float[]? volumes, int owner)
    {
        int slot = -1;
        if (_slotByStorage is { Count: > 0 })
        {
            if (!_slotByStorage.TryGetValue(storage, out slot))
                slot = -1;
        }
        else
        {
            for (int index = 0; index < StorageCount; index++)
            {
                if (ReferenceEquals(Storages[index], storage))
                {
                    slot = index;
                    break;
                }
            }
        }

        if (slot < 0)
            slot = AddSlot(storage, volumes, owner);

        _previousStorage = _lastStorage;
        _previousSlot = _lastSlot;
        _lastStorage = storage;
        _lastSlot = slot;
        return slot;
    }

    private int AddSlot(AtmosChunk storage, float[]? volumes, int owner)
    {
        if (StorageCount == Storages.Length)
        {
            int length = StorageCount * 2;
            Array.Resize(ref Storages, length);
            Array.Resize(ref StorageVolumes, length);
            Array.Resize(ref StorageOwners, length);
            Array.Resize(ref EntryCounts, length);
            Array.Resize(ref Cursors, length);
            Array.Resize(ref SlotBuckets, length);
            Array.Resize(ref SlotEntries, length);
        }

        int slot = StorageCount++;
        Storages[slot] = storage;
        StorageVolumes[slot] = volumes;
        StorageOwners[slot] = owner;
        EntryCounts[slot] = 0;
        if (StorageCount > LinearSlotLimit)
        {
            _slotByStorage ??= new Dictionary<AtmosChunk, int>(ReferenceEqualityComparer.Instance);
            if (_slotByStorage.Count == 0)
            {
                for (int index = 0; index < StorageCount; index++)
                    _slotByStorage.Add(Storages[index]!, index);
            }
            else
            {
                _slotByStorage.Add(storage, slot);
            }
        }

        return slot;
    }

    /// <summary>
    ///     Appends a record and counts its entries for its slots. The source gets a debit or a heat loss, and the
    ///     target gets a credit or a heat increase.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(
        int sourceSlot, int targetSlot, ushort from, ushort to, int gasId, double amount, float fromTemperature)
    {
        if (Count == Records.Length)
            Array.Resize(ref Records, Count * 2);

        Records[Count++] = new TransferRecord(sourceSlot, targetSlot, from, to, gasId, amount, fromTemperature);
        EntryCounts[sourceSlot]++;
        if (targetSlot >= 0)
            EntryCounts[targetSlot]++;

        if (gasId > MaxGasId)
            MaxGasId = gasId;
    }

    internal void AppendMove(TransferEngine engine, ushort fromVoxel, in AtmosTransferCell to, int gasId, float moles)
    {
        float fromTemperature = CheckSourceVoxel(engine, fromVoxel);
        engine.CheckCell(in to);
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        if (!engine.KeepAmount(moles))
            return;

        NoteRun(fromVoxel);
        Add(0, SlotOf(to.Storage, to.CellVolumes, to.Owner), fromVoxel, to.Index, gasId, moles, fromTemperature);
    }

    internal void AppendVent(TransferEngine engine, ushort fromVoxel, int gasId, float moles)
    {
        CheckSourceVoxel(engine, fromVoxel);
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        if (!engine.KeepAmount(moles))
            return;

        NoteRun(fromVoxel);
        Add(0, -1, fromVoxel, 0, gasId, moles, 0f);
    }

    internal void AppendHeat(TransferEngine engine, ushort fromVoxel, in AtmosTransferCell to, double heat)
    {
        CheckSourceVoxel(engine, fromVoxel);
        engine.CheckCell(in to);
        if (!engine.KeepHeat(heat))
            return;

        NoteRun(fromVoxel);
        Add(0, SlotOf(to.Storage, to.CellVolumes, to.Owner), fromVoxel, to.Index, TransferEngine.HeatGas, heat, 0f);
    }

    /// <summary>
    ///     Throws when a source voxel cannot give gas, and returns its validated temperature.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float CheckSourceVoxel(TransferEngine engine, ushort voxel)
    {
        if (voxel != _checkedVoxel)
            CheckNewSourceVoxel(engine, voxel);

        return _checkedTemperature;
    }

    /// <summary>
    ///     Identifies the start of a run when the source voxel of a kept record is different from the last one.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void NoteRun(ushort voxel)
    {
        if (voxel == _runVoxel)
            return;

        if (_seen[voxel] == _seenEpoch)
            _voxelsComeBack = true;

        _seen[voxel] = _seenEpoch;
        _runVoxel = voxel;
    }

    private void CheckNewSourceVoxel(TransferEngine engine, ushort voxel)
    {
        AtmosChunk source = Source!;
        if (voxel >= source.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(voxel));

        bool usable = SourceVolumes == null
            ? TransferEngine.IsAir(source.VoxelRoomMap[voxel])
            : engine.IsAllocated(SourceOwner, voxel);

        if (!usable)
            throw new ArgumentException($"Voxel {voxel} of the lane's source is solid, void, or a free cell.");

        _checkedTemperature = engine.Config.GetValidatedTemp(source.Temperature[voxel]);
        _checkedVoxel = voxel;
    }

    /// <summary>
    ///     Scales each debit of a cell and gas when the sum of the debits is more than the cell holds.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>requested</c> is the double sum of the cell's debits of the gas in lane order, and <c>held</c> is
    ///         the stored amount. When <c>requested &gt; held</c>, each debit <c>n</c> becomes
    ///         <c>(float)(n · held / requested)</c>, one float step lower when that rounded up. Each scaled debit is
    ///         then not more than its accurate share, so the sum of the debits is not more than <c>held</c>.
    ///     </para>
    ///     <para>
    ///         A source lane usually appends all records of a voxel together. The pass then calculates the sum of each
    ///         run of records with the same source voxel in a table with the gas ID as index. It scales the run in one
    ///         step. In a lane where a voxel occurs again after a different voxel, and in the direct records, which
    ///         have many sources, the pass calculates the sums for each cell for the full lane.
    ///     </para>
    /// </remarks>
    internal void ScaleDebits(TransferEngine engine)
    {
        DebitsScaled = 0;
        SmallestScale = 1d;
        if (MaxGasId < 0)
            return;

        if (Source != null && !_voxelsComeBack)
            ScaleRuns(engine);
        else
            ScaleByTable(engine);
    }

    private void ScaleRuns(TransferEngine engine)
    {
        // This code sets the sums to zero on entry, because an exception in a previous batch can let the sums of a run
        // stay.
        if (_sums.Length <= MaxGasId)
            _sums = new double[MaxGasId + 1];
        else
            Array.Clear(_sums, 0, MaxGasId + 1);

        MapSourceColumns();
        AtmosChunk source = Source!;
        GasChannel[] channels = source.ActiveGases;
        Span<TransferRecord> records = Records.AsSpan(0, Count);
        int start = 0;
        while (start < records.Length)
        {
            ushort voxel = records[start].From;
            int end = start + 1;
            while (end < records.Length && records[end].From == voxel)
                end++;

            Span<TransferRecord> run = records[start..end];
            foreach (ref readonly TransferRecord record in run)
            {
                if (record.GasId >= 0)
                    _sums[record.GasId] += record.Amount;
            }

            foreach (ref TransferRecord record in run)
            {
                if (record.GasId < 0)
                    continue;

                int column = _sourceColumns[record.GasId];
                float held = column >= 0 ? channels[column].Moles[voxel] : 0f;
                Scale(engine, ref record, source, held, _sums[record.GasId]);
            }

            foreach (ref readonly TransferRecord record in run)
            {
                if (record.GasId >= 0)
                    _sums[record.GasId] = 0d;
            }

            start = end;
        }
    }

    /// <summary>
    ///     Calculates the sum of the debits of each source cell and gas for the full lane, then scales each debit of an
    ///     overdrawn cell and gas.
    /// </summary>
    /// <remarks>
    ///     Records usually change between a small number of cells, so a two-entry cache gives the result of most cell
    ///     lookups before the method uses the map.
    /// </remarks>
    private void ScaleByTable(TransferEngine engine)
    {
        int stride = MaxGasId + 1;
        Span<TransferRecord> records = Records.AsSpan(0, Count);
        if (_recordCells.Length < records.Length)
            _recordCells = new int[Math.Max(records.Length, _recordCells.Length * 2)];

        _cellByKey ??= [];
        _cellByKey.Clear();
        long lastKey = -1;
        long previousKey = -1;
        int lastCell = 0;
        int previousCell = 0;
        int cellCount = 0;
        int sourceSlots = 0;
        for (int index = 0; index < records.Length; index++)
        {
            ref readonly TransferRecord record = ref records[index];
            if (record.GasId < 0)
                continue;

            long key = ((long)record.SourceSlot << 16) | record.From;
            int cell;
            if (key == lastKey)
            {
                cell = lastCell;
            }
            else
            {
                if (key == previousKey)
                {
                    cell = previousCell;
                }
                else
                {
                    ref int found = ref CollectionsMarshal.GetValueRefOrAddDefault(_cellByKey, key, out bool exists);
                    if (!exists)
                    {
                        found = AddCell(cellCount++, stride);
                        sourceSlots = Math.Max(sourceSlots, record.SourceSlot + 1);
                    }

                    cell = found;
                }

                (previousKey, previousCell) = (lastKey, lastCell);
                (lastKey, lastCell) = (key, cell);
            }

            _recordCells[index] = cell;
            _cellSums[cell * stride + record.GasId] += record.Amount;
        }

        MapSlotColumns(sourceSlots, stride);
        for (int index = 0; index < records.Length; index++)
        {
            ref TransferRecord record = ref records[index];
            if (record.GasId < 0)
                continue;

            AtmosChunk storage = Storages[record.SourceSlot]!;
            int column = _slotColumns[record.SourceSlot * stride + record.GasId];
            float held = column >= 0 ? storage.ActiveGases[column].Moles[record.From] : 0f;
            Scale(engine, ref record, storage, held, _cellSums[_recordCells[index] * stride + record.GasId]);
        }
    }

    /// <summary>
    ///     Sets the sums of a new cell of <see cref="ScaleByTable" /> to zero and returns the cell.
    /// </summary>
    private int AddCell(int cell, int stride)
    {
        int end = (cell + 1) * stride;
        if (_cellSums.Length < end)
            Array.Resize(ref _cellSums, Math.Max(end, _cellSums.Length * 2));

        _cellSums.AsSpan(cell * stride, stride).Clear();
        return cell;
    }

    /// <summary>
    ///     Fills <see cref="_slotColumns" /> with the first channel of each gas to <see cref="MaxGasId" />, as
    ///     <see cref="AtmosChunk.FindGasChannel" /> finds it, or -1. It does this for the storage of each of the first
    ///     <paramref name="slots" /> slots.
    /// </summary>
    private void MapSlotColumns(int slots, int stride)
    {
        int length = slots * stride;
        if (_slotColumns.Length < length)
            _slotColumns = new int[Math.Max(length, _slotColumns.Length * 2)];

        Array.Fill(_slotColumns, -1, 0, length);
        for (int slot = 0; slot < slots; slot++)
        {
            AtmosChunk storage = Storages[slot]!;
            for (int column = 0; column < storage.ActiveGasCount; column++)
            {
                int gasId = storage.ActiveGases[column].GasId;
                if (gasId <= MaxGasId && _slotColumns[slot * stride + gasId] < 0)
                    _slotColumns[slot * stride + gasId] = column;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Scale(TransferEngine engine, ref TransferRecord record, AtmosChunk storage, float held, double requested)
    {
        // A negative stored amount holds nothing to give. If held is negative, the share changes the debit into a
        // credit.
        if (held < 0f)
            held = 0f;

        if (!(requested > held))
            return;

        double share = record.Amount * held / requested;
        float scaled = (float)share;
        record.Amount = scaled > share ? MathF.BitDecrement(scaled) : scaled;
        DebitsScaled++;
        SmallestScale = Math.Min(SmallestScale, held / requested);
        engine.ReportOverdraw(storage, record.From, record.GasId, held, requested);
    }

    /// <summary>
    ///     Fills <see cref="_sourceColumns" />, with an index from 0 to <see cref="MaxGasId" />, with the channel of
    ///     each gas in the source, or -1.
    /// </summary>
    private void MapSourceColumns()
    {
        if (_sourceColumns.Length <= MaxGasId)
            _sourceColumns = new int[MaxGasId + 1];

        Array.Fill(_sourceColumns, -1, 0, MaxGasId + 1);
        AtmosChunk source = Source!;
        for (int column = 0; column < source.ActiveGasCount; column++)
        {
            int gasId = source.ActiveGases[column].GasId;
            if (gasId <= MaxGasId)
                _sourceColumns[gasId] = column;
        }
    }

    /// <summary>
    ///     Writes each record's entries at the cursors of their slots, in record order: the debit or heat loss, then
    ///     the credit or heat increase.
    /// </summary>
    internal void Scatter()
    {
        ReadOnlySpan<TransferRecord> records = Records.AsSpan(0, Count);
        foreach (ref readonly TransferRecord record in records)
        {
            if (record.GasId >= 0)
            {
                Write(record.SourceSlot, new TransferEntry(record.From, TransferEntryKind.Debit, record.GasId, record.Amount, 0f));
                if (record.TargetSlot >= 0)
                {
                    Write(
                        record.TargetSlot,
                        new TransferEntry(
                            record.To, TransferEntryKind.Credit, record.GasId, record.Amount, record.FromTemperature));
                }
            }
            else
            {
                Write(record.SourceSlot, new TransferEntry(record.From, TransferEntryKind.Heat, TransferEngine.HeatGas, -record.Amount, 0f));
                Write(record.TargetSlot, new TransferEntry(record.To, TransferEntryKind.Heat, TransferEngine.HeatGas, record.Amount, 0f));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Write(int slot, TransferEntry entry)
    {
        SlotEntries[slot]![Cursors[slot]++] = entry;
    }
}

/// <summary>
///     The entries of one storage that the batch changes, in batch order, and the scratch data that its commit uses to
///     calculate their nets.
/// </summary>
internal sealed class TransferBucket
{
    private int[] _columnByGasId = [];
    private int[] _gasByColumn = [];
    private double[] _deltas = [];
    private double[] _energy = [];
    private float[] _heatCapacities = [];
    private bool[] _movesGas = [];

    /// <summary>
    ///     The slot of each voxel of the storage, or -1. Each entry is -1 when <see cref="Commit" /> does not run.
    /// </summary>
    private int[] _slotByVoxel = [];

    private float[] _temperatures = [];
    private ushort[] _voxels = [];

    /// <summary>
    ///     The number of slots that the commit uses, so a commit that throws can reset <see cref="_slotByVoxel" />.
    /// </summary>
    private int _slotCount;

    internal AtmosChunk Storage = null!;
    internal float[]? Volumes;
    internal int Owner;
    internal TransferEntry[] Entries = [];
    internal int Count;
    internal ChunkCommit? Writer;
    internal int VoxelsWritten;

    /// <summary>
    ///     <see langword="true" /> if a lane with a gas record reserved entries here. A bucket without such a lane
    ///     holds only heat entries, so its commit does not prepare channels and mole nets.
    /// </summary>
    internal bool HasGas;

    internal void Open(AtmosChunk storage, float[]? volumes, int owner)
    {
        Storage = storage;
        Volumes = volumes;
        Owner = owner;
        Count = 0;
        VoxelsWritten = 0;
        HasGas = false;
    }

    internal void Clear()
    {
        Storage = null!;
        Volumes = null;
        Writer = null;
        Count = 0;
    }

    /// <summary>
    ///     Reserves <paramref name="count" /> entries at the end of the bucket and returns where they start.
    /// </summary>
    internal int Reserve(int count)
    {
        int start = Count;
        Count += count;
        if (Count > Entries.Length)
            Array.Resize(ref Entries, Math.Max(Count, Entries.Length * 2));

        return start;
    }

    /// <summary>
    ///     Makes the channels that are necessary for the credits, adds the entries together for each voxel, and commits
    ///     them through the writer of the bucket.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         In entry order, the first pass makes a channel for each gas that a credit of more than zero moves into
    ///         the storage, if the storage has no channel for it. That order sets the channel order of the storage.
    ///     </para>
    ///     <para>
    ///         The second pass gives each voxel that has entries a slot and calculates the sum of its entries in entry
    ///         order, in double. A credit also adds <c>n · Cv · (T_from − T_to)</c>, with <c>T_to</c> the validated
    ///         temperature of the voxel before the commit. The pass ignores an entry of zero, for example a debit that
    ///         an overdraw scaled to zero.
    ///     </para>
    /// </remarks>
    internal void Commit(AtmosConfigSnapshot config)
    {
        AtmosChunk storage = Storage;
        ChunkCommit writer = Writer!;
        ReadOnlySpan<TransferEntry> entries = Entries.AsSpan(0, Count);
        if (HasGas)
            CreateChannels(storage, entries);

        writer.CaptureColumns();
        int columns = writer.ColumnCount;
        if (HasGas)
        {
            if (_heatCapacities.Length < columns)
                _heatCapacities = new float[Math.Max(columns, _heatCapacities.Length * 2)];

            for (int column = 0; column < columns; column++)
                _heatCapacities[column] = config.GetMolarHeatCapacityAtConstantVolume(storage.ActiveGases[column].GasId);
        }

        if (_slotByVoxel.Length < storage.VoxelCount)
        {
            _slotByVoxel = new int[storage.VoxelCount];
            Array.Fill(_slotByVoxel, -1);
        }

        try
        {
            NetAndCommit(storage, writer, entries, columns, config);
        }
        finally
        {
            // If checked mode throws in the commit, no slot that the next batch on this bucket uses again can stay set.
            for (int slot = 0; slot < _slotCount; slot++)
                _slotByVoxel[_voxels[slot]] = -1;

            _slotCount = 0;
        }
    }

    /// <summary>
    ///     Copies the nets of the direct rows of this storage into the channel order of the storage. Then it commits
    ///     them through the open writer, after the caller called CaptureColumns.
    /// </summary>
    /// <param name="rows">The rows of this storage, in first-append order.</param>
    /// <param name="rowVoxels">The voxel of each row of the batch.</param>
    /// <param name="rowMovesGas">Whether each row of the batch moves gas.</param>
    /// <param name="rowEnergy">The energy or heat of each row of the batch.</param>
    /// <param name="rowDeltas">The mole net of each row and gas of the batch, at <c>row · stride + gas</c>.</param>
    /// <param name="stride">The number of gases in a row of <paramref name="rowDeltas" />.</param>
    /// <remarks>
    ///     The net of a gas with more than one channel goes into its last channel, as <see cref="NetAndCommit" /> does.
    /// </remarks>
    internal void CommitRows(
        ReadOnlySpan<int> rows, ushort[] rowVoxels, bool[] rowMovesGas, double[] rowEnergy, double[] rowDeltas,
        int stride)
    {
        AtmosChunk storage = Storage;
        ChunkCommit writer = Writer!;
        int columns = writer.ColumnCount;
        if (_gasByColumn.Length < columns)
            _gasByColumn = new int[Math.Max(columns, _gasByColumn.Length * 2)];

        MapColumns(storage);
        for (int column = 0; column < columns; column++)
        {
            int gasId = storage.ActiveGases[column].GasId;
            _gasByColumn[column] = gasId < stride && _columnByGasId[gasId] == column ? gasId : -1;
        }

        int count = rows.Length;
        if (_voxels.Length < count)
            GrowSlots(Math.Max(count, _voxels.Length * 2));

        if (_deltas.Length < count * columns)
            _deltas = new double[Math.Max(count * columns, _deltas.Length * 2)];

        ReadOnlySpan<int> gasByColumn = _gasByColumn.AsSpan(0, columns);
        for (int slot = 0; slot < count; slot++)
        {
            int row = rows[slot];
            bool movesGas = rowMovesGas[row];
            _voxels[slot] = rowVoxels[row];
            _movesGas[slot] = movesGas;
            _energy[slot] = rowEnergy[row];
            if (!movesGas)
                continue;

            ReadOnlySpan<double> rowGases = rowDeltas.AsSpan(row * stride, stride);
            Span<double> slotDeltas = _deltas.AsSpan(slot * columns, columns);
            for (int column = 0; column < slotDeltas.Length; column++)
            {
                int gasId = gasByColumn[column];
                slotDeltas[column] = gasId >= 0 ? rowGases[gasId] : 0d;
            }
        }

        writer.CommitTransfers(
            _voxels.AsSpan(0, count), _movesGas.AsSpan(0, count), _deltas.AsSpan(0, count * columns), columns,
            _energy.AsSpan(0, count), out _);
    }

    /// <summary>
    ///     Runs the first pass of <see cref="Commit" />.
    /// </summary>
    private void CreateChannels(AtmosChunk storage, ReadOnlySpan<TransferEntry> entries)
    {
        MapColumns(storage);
        foreach (ref readonly TransferEntry entry in entries)
        {
            if (entry.Kind != TransferEntryKind.Credit || !(entry.Amount > 0d))
                continue;

            EnsureGasId(entry.GasId);
            if (_columnByGasId[entry.GasId] < 0)
                _columnByGasId[entry.GasId] = storage.GetOrCreateGasChannel(entry.GasId);
        }
    }

    /// <summary>
    ///     Gives each voxel that has entries a slot, adds the entries into the slots, and commits them.
    /// </summary>
    private void NetAndCommit(
        AtmosChunk storage, ChunkCommit writer, ReadOnlySpan<TransferEntry> entries, int columns,
        AtmosConfigSnapshot config)
    {
        int slotCount = 0;
        bool hasGas = HasGas;
        foreach (ref readonly TransferEntry entry in entries)
        {
            if (entry.Amount == 0d)
                continue;

            ushort voxel = entry.Voxel;
            int slot = _slotByVoxel[voxel];
            if (slot < 0)
            {
                slot = slotCount++;
                AddSlot(slot, voxel, columns);
                if (hasGas)
                    StartGas(slot, voxel, columns, storage, config);

                _slotByVoxel[voxel] = slot;
                _slotCount = slotCount;
            }

            switch (entry.Kind)
            {
                case TransferEntryKind.Debit:
                {
                    int column = entry.GasId < _columnByGasId.Length ? _columnByGasId[entry.GasId] : -1;
                    if (column < 0)
                        continue;

                    _deltas[slot * columns + column] -= entry.Amount;
                    _movesGas[slot] = true;
                    break;
                }
                case TransferEntryKind.Credit:
                {
                    int column = _columnByGasId[entry.GasId];
                    _deltas[slot * columns + column] += entry.Amount;
                    double temperatureDifference = (double)entry.FromTemperature - _temperatures[slot];
                    _energy[slot] += entry.Amount * _heatCapacities[column] * temperatureDifference;
                    _movesGas[slot] = true;
                    break;
                }
                default:
                    _energy[slot] += entry.Amount;
                    break;
            }
        }

        if (slotCount != 0)
        {
            writer.CommitTransfers(
                _voxels.AsSpan(0, slotCount), _movesGas.AsSpan(0, slotCount), _deltas.AsSpan(0, slotCount * columns),
                columns, _energy.AsSpan(0, slotCount), out _);
        }
    }

    private void AddSlot(int slot, ushort voxel, int columns)
    {
        if (slot == _voxels.Length)
            GrowSlots(Math.Max(16, slot * 2));

        int deltaEnd = (slot + 1) * columns;
        if (deltaEnd > _deltas.Length)
            Array.Resize(ref _deltas, Math.Max(deltaEnd, _deltas.Length * 2));

        _voxels[slot] = voxel;
        _movesGas[slot] = false;
        _energy[slot] = 0d;
    }

    /// <summary>
    ///     Makes the slot tables larger together. <see cref="AddSlot" /> examines only the length of
    ///     <see cref="_voxels" />, so if one table became larger alone, the other tables can be too short.
    /// </summary>
    private void GrowSlots(int length)
    {
        Array.Resize(ref _voxels, length);
        Array.Resize(ref _movesGas, length);
        Array.Resize(ref _temperatures, length);
        Array.Resize(ref _energy, length);
    }

    /// <summary>
    ///     Sets the mole nets of a slot to zero and reads the validated temperature of the voxel, which is necessary
    ///     for the heat that the gas of a credit moves.
    /// </summary>
    private void StartGas(int slot, ushort voxel, int columns, AtmosChunk storage, AtmosConfigSnapshot config)
    {
        _temperatures[slot] = config.GetValidatedTemp(storage.Temperature[voxel]);
        _deltas.AsSpan(slot * columns, columns).Clear();
    }

    /// <summary>
    ///     Sets <see cref="_columnByGasId" /> to the channel of the storage for each gas ID that it has, and -1 for all
    ///     other gas IDs.
    /// </summary>
    private void MapColumns(AtmosChunk storage)
    {
        Array.Fill(_columnByGasId, -1);
        for (int column = 0; column < storage.ActiveGasCount; column++)
        {
            int gasId = storage.ActiveGases[column].GasId;
            EnsureGasId(gasId);
            _columnByGasId[gasId] = column;
        }
    }

    private void EnsureGasId(int gasId)
    {
        if (gasId < _columnByGasId.Length)
            return;

        int oldLength = _columnByGasId.Length;
        Array.Resize(ref _columnByGasId, Math.Max(gasId + 1, oldLength * 2));
        Array.Fill(_columnByGasId, -1, oldLength, _columnByGasId.Length - oldLength);
    }
}


/// <summary>
///     One direct record of a transfer batch: a run of movements between two cells, one for each gas, or a heat record.
/// </summary>
/// <param name="From">The row of the cell that gives the gas or the heat.</param>
/// <param name="To">The row of the cell that gets it, or -1 for a vent.</param>
/// <param name="GasId">The first gas of the run, or <see cref="TransferEngine.HeatGas" /> for heat.</param>
/// <param name="Length">The number of gases in the run, starting at <paramref name="GasId" />.</param>
/// <param name="Offset">Where the run's amounts start in the amount table of <see cref="DirectTransfers" />.</param>
/// <param name="Heat">The heat, in joules.</param>
/// <remarks>
///     A run is equal to one movement for each gas, in gas order. An amount of zero in a run appends no record.
/// </remarks>
internal readonly record struct DirectRecord(int From, int To, int GasId, int Length, int Offset, double Heat);

/// <summary>
///     The temperatures of one row of <see cref="DirectTransfers" />.
/// </summary>
internal struct DirectRowTemperatures
{
    /// <summary>
    ///     The validated temperature when a gas record first removed gas from the row, or NaN.
    /// </summary>
    internal float Source;

    /// <summary>
    ///     The validated temperature at <see cref="AtmosTransferBatch.Apply" />.
    /// </summary>
    internal float Target;
}

/// <summary>
///     The debits of one row and gas of <see cref="DirectTransfers" />, and what the row holds.
/// </summary>
internal struct DirectDebits
{
    internal double Requested;

    /// <summary>
    ///     What the row holds of the gas at <see cref="AtmosTransferBatch.Apply" />, and 0 for a negative amount.
    /// </summary>
    internal float Held;
}

/// <summary>
///     The direct records of a transfer batch, and a table that gives one row to each different cell that the records
///     use.
/// </summary>
/// <remarks>
///     <para>
///         A record identifies its cells by row, and the sums of <see cref="Net" /> are at
///         <c>row · (MaxGasId + 1) + gas</c>, so the passes on the records do no lookups. A link appends a run of each
///         gas in each direction, so one record is equal to many movements of one cell pair.
///     </para>
///     <para>
///         Each storage then commits its rows in first-append order through <see cref="Commit" />.
///     </para>
/// </remarks>
internal sealed class DirectTransfers
{
    /// <summary>
    ///     When the storage count is more than this limit, <c>CellOf</c> finds a storage that is not one of the two
    ///     cached storages in a dictionary.
    /// </summary>
    private const int LinearStorageLimit = 8;

    // These fields keep the last two storages that CellOf found. A link appends its two cells in turn, so the two stay
    // in the cache. A miss replaces the entries in turn.
    private AtmosChunk? _cachedStorage0;
    private AtmosChunk? _cachedStorage1;
    private int[] _cachedRows0 = [];
    private int[] _cachedRows1 = [];
    private int _cachedIndex0;
    private int _cachedIndex1;
    private bool _replaceSecond;
    private Dictionary<AtmosChunk, int>? _indexByStorage;

    /// <summary>
    ///     The row of each voxel of each storage, or -1. Each entry is -1 when no batch is open.
    /// </summary>
    private int[][] _rowByVoxel = new int[4][];

    private int[][] _storageRows = new int[4][];
    private int[] _storageRowCounts = new int[4];

    private int[] _rowStorage = new int[16];
    private ushort[] _rowVoxel = new ushort[16];

    /// <summary>
    ///     The validated temperature of each row when a gas record first removed gas from it, or NaN for a row that
    ///     gives no gas.
    /// </summary>
    private float[] _sourceTemperatures = new float[16];
    private int _rowCount;

    private DirectRecord[] _records = new DirectRecord[16];

    /// <summary>
    ///     The moles of each gas run, which an overdraw scales where they are.
    /// </summary>
    private float[] _amounts = new float[64];
    private int _amountCount;

    // These fields are the scratch data of Net, by row: the energy, if the row moves gas, and the temperatures. For a
    // row that moves gas, the energy is relative to its previous temperature. For one that only conducts, it is the
    // heat.
    private double[] _energy = [];
    private bool[] _movesGas = [];
    private DirectRowTemperatures[] _temperatures = [];
    private int[] _sourceRows = [];

    // These fields are the scratch data of Net, by row and gas at row · (MaxGasId + 1) + gas: the mole nets and the
    // debits.
    private double[] _deltas = [];
    private DirectDebits[] _debits = [];

    // These fields are the scratch data of Net: if each storage has a channel of each gas, and the heat capacity of
    // each gas.
    private bool[] _hasChannel = [];
    private float[] _heatCapacities = [];

    internal AtmosChunk?[] Storages = new AtmosChunk?[4];
    internal float[]?[] Volumes = new float[]?[4];
    internal int[] Owners = new int[4];
    internal int StorageCount;
    internal int Count;
    internal int MaxGasId = -1;
    internal int DebitsScaled;
    internal double SmallestScale = 1d;

    /// <summary>
    ///     Returns the row of a cell, and adds a row for a cell that has no row.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int CellOf(in AtmosTransferCell cell)
    {
        AtmosChunk storage = cell.Storage;
        int[] rows;
        int index;
        if (ReferenceEquals(storage, _cachedStorage0))
        {
            rows = _cachedRows0;
            index = _cachedIndex0;
        }
        else if (ReferenceEquals(storage, _cachedStorage1))
        {
            rows = _cachedRows1;
            index = _cachedIndex1;
        }
        else
        {
            return CellOfUncached(in cell);
        }

        int row = rows[cell.Index];
        return row >= 0 ? row : AddRow(index, rows, cell.Index);
    }

    private int CellOfUncached(in AtmosTransferCell cell)
    {
        AtmosChunk storage = cell.Storage;
        int index = FindOrAddStorage(storage, cell.CellVolumes, cell.Owner);
        int[] rows = _rowByVoxel[index];
        if (_replaceSecond)
            (_cachedStorage1, _cachedRows1, _cachedIndex1) = (storage, rows, index);
        else
            (_cachedStorage0, _cachedRows0, _cachedIndex0) = (storage, rows, index);

        _replaceSecond = !_replaceSecond;
        int row = rows[cell.Index];
        return row >= 0 ? row : AddRow(index, rows, cell.Index);
    }

    private int FindOrAddStorage(AtmosChunk storage, float[]? volumes, int owner)
    {
        if (_indexByStorage is { Count: > 0 })
        {
            if (_indexByStorage.TryGetValue(storage, out int found))
                return found;
        }
        else
        {
            for (int index = 0; index < StorageCount; index++)
            {
                if (ReferenceEquals(Storages[index], storage))
                    return index;
            }
        }

        return AddStorage(storage, volumes, owner);
    }

    private int AddStorage(AtmosChunk storage, float[]? volumes, int owner)
    {
        if (StorageCount == Storages.Length)
        {
            int length = StorageCount * 2;
            Array.Resize(ref Storages, length);
            Array.Resize(ref Volumes, length);
            Array.Resize(ref Owners, length);
            Array.Resize(ref _rowByVoxel, length);
            Array.Resize(ref _storageRows, length);
            Array.Resize(ref _storageRowCounts, length);
        }

        int index = StorageCount++;
        Storages[index] = storage;
        Volumes[index] = volumes;
        Owners[index] = owner;
        _storageRowCounts[index] = 0;
        _storageRows[index] ??= new int[16];
        int[]? rows = _rowByVoxel[index];
        if (rows == null || rows.Length < storage.VoxelCount)
        {
            rows = new int[storage.VoxelCount];
            Array.Fill(rows, -1);
            _rowByVoxel[index] = rows;
        }

        if (StorageCount > LinearStorageLimit)
        {
            _indexByStorage ??= new Dictionary<AtmosChunk, int>(ReferenceEqualityComparer.Instance);
            if (_indexByStorage.Count == 0)
            {
                for (int existing = 0; existing < StorageCount; existing++)
                    _indexByStorage.Add(Storages[existing]!, existing);
            }
            else
            {
                _indexByStorage.Add(storage, index);
            }
        }

        return index;
    }

    private int AddRow(int storage, int[] rowByVoxel, ushort voxel)
    {
        int row = _rowCount;
        if (row == _rowStorage.Length)
        {
            int length = row * 2;
            Array.Resize(ref _rowStorage, length);
            Array.Resize(ref _rowVoxel, length);
            Array.Resize(ref _sourceTemperatures, length);
        }

        int[] storageRows = _storageRows[storage];
        int storageRowCount = _storageRowCounts[storage];
        if (storageRowCount == storageRows.Length)
        {
            Array.Resize(ref storageRows, storageRowCount * 2);
            _storageRows[storage] = storageRows;
        }

        storageRows[storageRowCount] = row;
        _storageRowCounts[storage] = storageRowCount + 1;
        _rowStorage[row] = storage;
        _rowVoxel[row] = voxel;
        _sourceTemperatures[row] = float.NaN;
        rowByVoxel[voxel] = row;
        _rowCount = row + 1;
        return row;
    }

    /// <summary>
    ///     Reads the validated temperature of a row the first time that a gas record removes gas from it.
    /// </summary>
    /// <remarks>
    ///     Before <see cref="AtmosTransferBatch.Apply" />, a stage must not commit to a cell with a debit in a record.
    ///     Thus, the first read is correct for all later records of the row.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CaptureSourceTemperature(int row, in AtmosTransferCell cell, AtmosConfigSnapshot config)
    {
        ref float temperature = ref _sourceTemperatures[row];
        if (float.IsNaN(temperature))
            temperature = config.GetValidatedTemp(cell.Storage.Temperature[cell.Index]);
    }

    internal void AddMove(int from, int to, int gasId, float moles)
    {
        int offset = ReserveAmounts(1);
        _amounts[offset] = moles;
        AddRecord(new DirectRecord(from, to, gasId, 1, offset, 0d));
        MaxGasId = Math.Max(MaxGasId, gasId);
    }

    internal void AddHeat(int from, int to, double heat)
    {
        AddRecord(new DirectRecord(from, to, TransferEngine.HeatGas, 0, 0, heat));
    }

    /// <summary>
    ///     Appends a run of movements from <paramref name="firstGasId" /> to the last gas with an amount that the batch
    ///     keeps, with the amount rules of <see cref="TransferEngine.KeepAmount" />. The method stores a discarded
    ///     amount in the run as zero.
    /// </summary>
    /// <remarks>
    ///     The caller kept the amount at <paramref name="firstGasId" />. If checked mode throws, the run keeps the
    ///     movements before the bad amount.
    /// </remarks>
    internal void AddMoves(TransferEngine engine, int from, int to, int firstGasId, ReadOnlySpan<float> moles)
    {
        ReadOnlySpan<float> run = moles[firstGasId..];
        int offset = ReserveAmounts(run.Length);
        Span<float> amounts = _amounts.AsSpan(offset, run.Length);
        int length = 0;
        for (int index = 0; index < run.Length; index++)
        {
            float amount = run[index];
            if (amount > 0f && amount < float.PositiveInfinity)
            {
                amounts[index] = amount;
                length = index + 1;
                continue;
            }

            amounts[index] = 0f;
            if (amount != 0f && engine.IsChecked)
            {
                EndRun(from, to, firstGasId, length, offset);
                engine.ThrowBadMoles(amount);
            }
        }

        EndRun(from, to, firstGasId, length, offset);
    }

    private void EndRun(int from, int to, int firstGasId, int length, int offset)
    {
        _amountCount = offset + length;
        AddRecord(new DirectRecord(from, to, firstGasId, length, offset, 0d));
        MaxGasId = Math.Max(MaxGasId, firstGasId + length - 1);
    }

    private int ReserveAmounts(int count)
    {
        int offset = _amountCount;
        int end = offset + count;
        if (end > _amounts.Length)
            Array.Resize(ref _amounts, Math.Max(end, _amounts.Length * 2));

        _amountCount = end;
        return offset;
    }

    private void AddRecord(in DirectRecord record)
    {
        if (Count == _records.Length)
            Array.Resize(ref _records, Count * 2);

        _records[Count++] = record;
    }

    /// <summary>
    ///     Appends each record to a lane, in append order, one for each gas of a run.
    /// </summary>
    internal void CopyTo(TransferLane lane)
    {
        foreach (ref readonly DirectRecord record in _records.AsSpan(0, Count))
        {
            int from = record.From;
            int fromStorage = _rowStorage[from];
            int sourceSlot = lane.SlotOf(Storages[fromStorage]!, Volumes[fromStorage], Owners[fromStorage]);
            int targetSlot = -1;
            ushort to = 0;
            if (record.To >= 0)
            {
                int toStorage = _rowStorage[record.To];
                targetSlot = lane.SlotOf(Storages[toStorage]!, Volumes[toStorage], Owners[toStorage]);
                to = _rowVoxel[record.To];
            }

            if (record.GasId < 0)
            {
                lane.Add(sourceSlot, targetSlot, _rowVoxel[from], to, TransferEngine.HeatGas, record.Heat, 0f);
                continue;
            }

            for (int index = 0; index < record.Length; index++)
            {
                float amount = _amounts[record.Offset + index];
                if (amount != 0f)
                {
                    lane.Add(
                        sourceSlot, targetSlot, _rowVoxel[from], to, record.GasId + index, amount,
                        _sourceTemperatures[from]);
                }
            }
        }
    }

    internal void Clear()
    {
        for (int row = 0; row < _rowCount; row++)
            _rowByVoxel[_rowStorage[row]][_rowVoxel[row]] = -1;

        Array.Clear(Storages, 0, StorageCount);
        Array.Clear(Volumes, 0, StorageCount);
        _indexByStorage?.Clear();
        _cachedStorage0 = null;
        _cachedStorage1 = null;
        _cachedRows0 = [];
        _cachedRows1 = [];
        _replaceSecond = false;
        StorageCount = 0;
        _rowCount = 0;
        _amountCount = 0;
        Count = 0;
        MaxGasId = -1;
        DebitsScaled = 0;
        SmallestScale = 1d;
    }

    /// <summary>
    ///     Scales the overdrawn debits, makes the channels that are necessary for the credits, and adds the records
    ///     together into the rows.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The arithmetic is that of <see cref="TransferLane.ScaleDebits" /> and
    ///         <see cref="TransferBucket.Commit" /> on the records in append order. The debits of a row and gas go into
    ///         one sum in double, and an overdraw scales each of them. Then a row adds its debits, credits, and heat
    ///         together in append order. A credit of more than zero makes a missing channel in append order.
    ///     </para>
    ///     <para>
    ///         <see cref="ReadRows" /> tells if a row and gas has an overdraw, so a batch without an overdraw does not
    ///         do the scale pass. The scale pass runs before the net pass makes a channel. Thus, in checked mode, an
    ///         overdraw of an <see cref="AtmosOverdraw.Fail" /> batch throws before the batch changes a storage.
    ///     </para>
    /// </remarks>
    internal void Net(TransferEngine engine)
    {
        int rowCount = _rowCount;
        if (_energy.Length < rowCount)
        {
            int capacity = Math.Max(rowCount, _energy.Length * 2);
            _energy = new double[capacity];
            _movesGas = new bool[capacity];
            _temperatures = new DirectRowTemperatures[capacity];
        }
        else
        {
            Array.Clear(_energy, 0, rowCount);
            Array.Clear(_movesGas, 0, rowCount);
        }

        Span<DirectRecord> records = _records.AsSpan(0, Count);
        if (MaxGasId < 0)
        {
            double[] energy = _energy;
            foreach (ref readonly DirectRecord record in records)
            {
                energy[record.From] += -record.Heat;
                energy[record.To] += record.Heat;
            }

            return;
        }

        int stride = MaxGasId + 1;
        int length = rowCount * stride;
        if (_deltas.Length < length)
        {
            int capacity = Math.Max(length, _deltas.Length * 2);
            _deltas = new double[capacity];
            _debits = new DirectDebits[capacity];
        }
        else
        {
            Array.Clear(_deltas, 0, length);
            Array.Clear(_debits, 0, length);
        }

        Span<DirectDebits> debits = _debits.AsSpan(0, length);
        float[] amounts = _amounts;
        foreach (ref readonly DirectRecord record in records)
        {
            if (record.GasId < 0)
                continue;

            // A discarded amount adds zero, which does not change the sum.
            Span<DirectDebits> sources = debits.Slice(record.From * stride + record.GasId, record.Length);
            ReadOnlySpan<float> run = amounts.AsSpan(record.Offset, record.Length);
            for (int index = 0; index < sources.Length; index++)
                sources[index].Requested += run[index];
        }

        AtmosConfigSnapshot config = engine.Config;
        bool createsChannels = MapChannels(stride, config);
        if (ReadRows(debits, stride, config))
            ScaleRecords(engine, records, debits, stride);

        if (createsChannels)
            NetRecords<CreatesChannels>(records, stride);
        else
            NetRecords<HasChannels>(records, stride);
    }

    /// <summary>
    ///     Fills <see cref="_hasChannel" /> and the heat capacity of each gas from 0 to <see cref="MaxGasId" />.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> if a storage has no channel for a gas from 0 to <see cref="MaxGasId" />.
    /// </returns>
    private bool MapChannels(int stride, AtmosConfigSnapshot config)
    {
        int length = StorageCount * stride;
        if (_hasChannel.Length < length)
            _hasChannel = new bool[Math.Max(length, _hasChannel.Length * 2)];

        Array.Clear(_hasChannel, 0, length);
        int present = 0;
        for (int storage = 0; storage < StorageCount; storage++)
        {
            AtmosChunk chunk = Storages[storage]!;
            Span<bool> hasChannel = _hasChannel.AsSpan(storage * stride, stride);
            for (int column = 0; column < chunk.ActiveGasCount; column++)
            {
                int gasId = chunk.ActiveGases[column].GasId;
                if ((uint)gasId < (uint)stride && !hasChannel[gasId])
                {
                    hasChannel[gasId] = true;
                    present++;
                }
            }
        }

        if (_heatCapacities.Length < stride)
            _heatCapacities = new float[Math.Max(stride, _heatCapacities.Length * 2)];

        for (int gasId = 0; gasId < stride; gasId++)
            _heatCapacities[gasId] = config.GetMolarHeatCapacityAtConstantVolume(gasId);

        return present != length;
    }

    /// <summary>
    ///     Reads the validated temperature of each row. It also reads the quantity of each gas, in the first channel of
    ///     the gas, for each row that gives gas.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> if the sum of the debits of a row and gas can be more than the row holds.
    /// </returns>
    /// <remarks>
    ///     A negative stored amount holds nothing to give, so the method reads it as 0. If held is negative, the share
    ///     changes the debit into a credit. A gas that the storage does not have has no channel, so it holds 0.
    /// </remarks>
    private bool ReadRows(Span<DirectDebits> debits, int stride, AtmosConfigSnapshot config)
    {
        if (_sourceRows.Length < _rowCount)
            _sourceRows = new int[Math.Max(_rowCount, _sourceRows.Length * 2)];

        bool overdrawn = false;
        for (int storage = 0; storage < StorageCount; storage++)
        {
            AtmosChunk chunk = Storages[storage]!;
            ReadOnlySpan<float> temperatures = chunk.Temperature.AsSpan();
            int sourceCount = 0;
            foreach (int row in _storageRows[storage].AsSpan(0, _storageRowCounts[storage]))
            {
                ref DirectRowTemperatures rowTemperatures = ref _temperatures[row];
                rowTemperatures.Target = config.GetValidatedTemp(temperatures[_rowVoxel[row]]);
                rowTemperatures.Source = _sourceTemperatures[row];
                if (!float.IsNaN(rowTemperatures.Source))
                    _sourceRows[sourceCount++] = row;
            }

            // The loop goes through the columns from last to first, so the first channel of a gas writes last. A later
            // channel of the same gas can find an overdraw that the first channel does not find. This causes only one
            // ScaleRecords pass that scales nothing.
            ReadOnlySpan<int> sourceRows = _sourceRows.AsSpan(0, sourceCount);
            for (int column = chunk.ActiveGasCount - 1; column >= 0; column--)
            {
                GasChannel channel = chunk.ActiveGases[column];
                int gasId = channel.GasId;
                if ((uint)gasId >= (uint)stride)
                    continue;

                float[] moles = channel.Moles;
                foreach (int row in sourceRows)
                {
                    float held = moles[_rowVoxel[row]];
                    ref DirectDebits debit = ref debits[row * stride + gasId];
                    debit.Held = held < 0f ? 0f : held;
                    overdrawn |= debit.Requested > debit.Held;
                }
            }

            ReadOnlySpan<bool> hasChannel = _hasChannel.AsSpan(storage * stride, stride);
            for (int gasId = 0; gasId < stride; gasId++)
            {
                if (hasChannel[gasId])
                    continue;

                foreach (int row in sourceRows)
                    overdrawn |= debits[row * stride + gasId].Requested > 0d;
            }
        }

        return overdrawn;
    }

    /// <summary>
    ///     Scales the debits of each row and gas when the sum of its debits is more than the row holds.
    /// </summary>
    private void ScaleRecords(
        TransferEngine engine, Span<DirectRecord> records, Span<DirectDebits> debits, int stride)
    {
        foreach (ref readonly DirectRecord record in records)
        {
            if (record.GasId < 0)
                continue;

            ReadOnlySpan<DirectDebits> sources = debits.Slice(record.From * stride + record.GasId, record.Length);
            Span<float> run = _amounts.AsSpan(record.Offset, record.Length);
            for (int index = 0; index < run.Length; index++)
            {
                ref readonly DirectDebits source = ref sources[index];
                if (run[index] != 0f && source.Requested > source.Held)
                    Scale(engine, ref run[index], record.From, record.GasId + index, source.Held, source.Requested);
            }
        }
    }

    private void NetRecords<TChannels>(Span<DirectRecord> records, int stride)
        where TChannels : struct, IChannelPolicy
    {
        float[] amounts = _amounts;
        float[] heatCapacities = _heatCapacities;
        double[] deltas = _deltas;
        double[] energy = _energy;
        bool[] movesGas = _movesGas;
        DirectRowTemperatures[] temperatures = _temperatures;
        foreach (ref readonly DirectRecord record in records)
        {
            int firstGasId = record.GasId;
            int from = record.From;
            int to = record.To;
            if (firstGasId < 0)
            {
                energy[from] += -record.Heat;
                energy[to] += record.Heat;
                continue;
            }

            ReadOnlySpan<float> run = amounts.AsSpan(record.Offset, record.Length);
            Span<double> sources = deltas.AsSpan(from * stride + firstGasId, run.Length);
            ref bool sourceMovesGas = ref movesGas[from];
            if (to < 0)
            {
                // A debit of more than zero shows that the source holds the gas, so it has the channel.
                for (int index = 0; index < run.Length; index++)
                {
                    double amount = run[index];
                    if (amount == 0d)
                        continue;

                    sources[index] -= amount;
                    sourceMovesGas = true;
                }

                continue;
            }

            ReadOnlySpan<float> runHeatCapacities = heatCapacities.AsSpan(firstGasId, run.Length);
            Span<double> targets = deltas.AsSpan(to * stride + firstGasId, run.Length);
            ref double targetEnergy = ref energy[to];
            ref bool targetMovesGas = ref movesGas[to];
            double temperatureDifference = (double)temperatures[from].Source - temperatures[to].Target;
            for (int index = 0; index < run.Length; index++)
            {
                double amount = run[index];
                if (amount == 0d)
                    continue;

                sources[index] -= amount;
                sourceMovesGas = true;
                if (TChannels.MayCreate)
                    EnsureChannel(to, firstGasId + index, stride);

                targets[index] += amount;
                targetEnergy += amount * runHeatCapacities[index] * temperatureDifference;
                targetMovesGas = true;
            }
        }
    }

    private void EnsureChannel(int row, int gasId, int stride)
    {
        int storage = _rowStorage[row];
        ref bool hasChannel = ref _hasChannel[storage * stride + gasId];
        if (hasChannel)
            return;

        Storages[storage]!.GetOrCreateGasChannel(gasId);
        hasChannel = true;
    }

    /// <summary>
    ///     Scales one debit as <see cref="TransferLane.ScaleDebits" /> does.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Scale(TransferEngine engine, ref float amount, int row, int gasId, float held, double requested)
    {
        double share = (double)amount * held / requested;
        float scaled = (float)share;
        amount = scaled > share ? MathF.BitDecrement(scaled) : scaled;
        DebitsScaled++;
        SmallestScale = Math.Min(SmallestScale, held / requested);
        engine.ReportOverdraw(Storages[_rowStorage[row]]!, _rowVoxel[row], gasId, held, requested);
    }

    /// <summary>
    ///     Commits the rows of one storage through its bucket's writer.
    /// </summary>
    /// <remarks>
    ///     When each channel <c>c</c> of the storage holds gas <c>c</c>, the nets of a row are in channel order. Then
    ///     the writer reads the tables where they are. For a batch with only heat records, the writer reads no nets. In
    ///     all other cases, <see cref="TransferBucket.CommitRows" /> copies the nets into channel order first.
    /// </remarks>
    internal void Commit(int storage, TransferBucket bucket)
    {
        ReadOnlySpan<int> rows = _storageRows[storage].AsSpan(0, _storageRowCounts[storage]);
        int stride = MaxGasId + 1;
        ChunkCommit writer = bucket.Writer!;
        writer.CaptureColumns();
        if (stride > 0 && !ChannelsInGasOrder(Storages[storage]!, writer.ColumnCount, stride))
        {
            bucket.CommitRows(rows, _rowVoxel, _movesGas, _energy, _deltas, stride);
            return;
        }

        writer.CommitTransferRows(
            rows, _rowVoxel.AsSpan(0, _rowCount), _movesGas.AsSpan(0, _rowCount),
            _deltas.AsSpan(0, _rowCount * stride), stride, _energy.AsSpan(0, _rowCount), out _);
    }

    private static bool ChannelsInGasOrder(AtmosChunk storage, int columns, int stride)
    {
        if (columns > stride)
            return false;

        for (int column = 0; column < columns; column++)
        {
            if (storage.ActiveGases[column].GasId != column)
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Tells if <see cref="NetRecords{TChannels}" /> can make channels, so a batch in which each storage has each
    ///     gas does not do the test.
    /// </summary>
    private interface IChannelPolicy
    {
        static abstract bool MayCreate { get; }
    }

    private readonly struct CreatesChannels : IChannelPolicy
    {
        public static bool MayCreate => true;
    }

    private readonly struct HasChannels : IChannelPolicy
    {
        public static bool MayCreate => false;
    }
}
