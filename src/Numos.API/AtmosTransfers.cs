using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using JetBrains.Annotations;
using Magnitudo;
using Numos.CoreSim;

namespace Numos.API;

/// <summary>
///     Tells what a transfer batch does when the sum of the debits of one cell and gas is more than the cell holds.
/// </summary>
/// <remarks>
///     The two values scale each debit of that cell and gas by <c>held / requested</c>, so the cell does not give more
///     than it holds and the mass stays the same. <see cref="AtmosCommitDiagnostics.DebitsScaled" /> counts the scaled
///     debits. The two values are different only in what checked mode
///     (<see cref="AtmosWorldSolverPipeline.CheckedCommits" />) does.
/// </remarks>
public enum AtmosOverdraw
{
    /// <summary>
    ///     The debits are amounts that the solver calculated from what the cell holds, so an overdraw is a bug. Checked
    ///     mode throws when the scale is less than <c>1 − 2⁻¹⁹</c>, which is more than float rounding can cause.
    /// </summary>
    Fail,

    /// <summary>
    ///     The debits divide what the cell holds, for example the debits of some faces that each remove the same gas.
    ///     Checked mode does not throw for an overdraw.
    /// </summary>
    Share,
}

/// <summary>
///     One end of a transfer: an air voxel of a grid chunk, or an allocated cell of a mixture page.
/// </summary>
/// <remarks>
///     <para>
    ///         A cell is applicable only to the tick that made it. A transfer batch throws
    ///         <see cref="ArgumentException" /> for a cell from a different tick or world, and for
    ///         <see langword="default" />(<see cref="AtmosTransferCell" />).
///     </para>
///     <para>
    ///         Two cells are equal when they identify the same voxel of the same chunk or page.
///     </para>
/// </remarks>
[PublicAPI]
public readonly struct AtmosTransferCell : IEquatable<AtmosTransferCell>
{
    private readonly AtmosSolverTickScope? _scope;
    private readonly AtmosChunk? _storage;
    private readonly float[]? _volumes;
    private readonly int _owner;
    private readonly ushort _index;

    /// <summary>
    ///     Makes the cell of one air voxel of a grid chunk.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <param name="voxel">The voxel index, in [0, <see cref="AtmosSolverChunk.VoxelCount" />).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxel" /> is not in the chunk.</exception>
    /// <exception cref="ArgumentException"><paramref name="voxel" /> is solid or void.</exception>
    /// <exception cref="InvalidOperationException">The chunk view is default, or its tick is closed.</exception>
    public AtmosTransferCell(AtmosSolverChunk chunk, ushort voxel)
    {
        AtmosChunk storage = chunk.GetChunk(out AtmosSolverTickScope scope, out int simulationIndex);
        if (voxel >= storage.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(voxel));

        if (!TransferEngine.IsAir(storage.VoxelRoomMap[voxel]))
            ThrowNotAir(voxel);

        _scope = scope;
        _storage = storage;
        _owner = simulationIndex;
        _index = voxel;
    }

    /// <summary>
    ///     Makes the cell of one allocated cell of a mixture page.
    /// </summary>
    /// <param name="page">The page.</param>
    /// <param name="cell">The cell index, in [0, <see cref="AtmosSolverGasMixturePage.CellCount" />).</param>
    /// <remarks>
    ///     The pressure a transfer stores for the cell uses the cell's own volume.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cell" /> is not in the page.</exception>
    /// <exception cref="ArgumentException"><paramref name="cell" /> holds no mixture.</exception>
    /// <exception cref="InvalidOperationException">The page view is default, or its tick is closed.</exception>
    public AtmosTransferCell(AtmosSolverGasMixturePage page, ushort cell)
    {
        if (!page.IsAllocated(cell))
            throw new ArgumentException($"Cell {cell} holds no mixture.", nameof(cell));

        _scope = page.Scope;
        _storage = page.Chunk;
        _volumes = page.Volumes;
        _owner = page.Index;
        _index = cell;
    }

    internal AtmosTransferCell(
        AtmosSolverTickScope scope, AtmosChunk storage, float[]? volumes, int owner, ushort index)
    {
        _scope = scope;
        _storage = storage;
        _volumes = volumes;
        _owner = owner;
        _index = index;
    }

    internal AtmosSolverTickScope? Scope => _scope;

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowNotAir(ushort voxel)
    {
        throw new ArgumentException($"Voxel {voxel} is solid or void.", nameof(voxel));
    }

    /// <summary>
    ///     The chunk, or the chunk storage of the page.
    /// </summary>
    internal AtmosChunk Storage => _storage!;

    /// <summary>
    ///     The voxel index, or the cell index on a page.
    /// </summary>
    internal ushort Index => _index;

    /// <summary>
    ///     The page's cell volumes, or <see langword="null" /> for a grid chunk.
    /// </summary>
    internal float[]? CellVolumes => _volumes;

    /// <summary>
    ///     The simulation's index in the tick for a grid chunk, or the page index.
    /// </summary>
    internal int Owner => _owner;

    /// <inheritdoc />
    public bool Equals(AtmosTransferCell other)
    {
        return ReferenceEquals(_storage, other._storage) && _index == other._index;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        return obj is AtmosTransferCell other && Equals(other);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return HashCode.Combine(_storage == null ? 0 : RuntimeHelpers.GetHashCode(_storage), _index);
    }

    /// <summary>
    ///     Tells if two cells identify the same voxel.
    /// </summary>
    /// <param name="left">The first cell.</param>
    /// <param name="right">The second cell.</param>
    /// <returns>
    ///     <see langword="true" /> if the two cells identify the same voxel of the same chunk or page.
    /// </returns>
    public static bool operator ==(AtmosTransferCell left, AtmosTransferCell right)
    {
        return left.Equals(right);
    }

    /// <summary>
    ///     Tells if two cells identify different voxels.
    /// </summary>
    /// <param name="left">The first cell.</param>
    /// <param name="right">The second cell.</param>
    /// <returns><see langword="true" /> if the cells identify different voxels.</returns>
    public static bool operator !=(AtmosTransferCell left, AtmosTransferCell right)
    {
        return !left.Equals(right);
    }
}

/// <summary>
///     A set of gas and heat transfers between cells, which Numos puts in order, adds together for each cell, and
///     commits in one step.
/// </summary>
/// <remarks>
///     <para>
    ///         Open a batch with <see cref="AtmosWorldSolverContext.BeginTransfers" />. Append the records. Then call
    ///         <see cref="Apply" /> one time. A move record identifies the two cells, so the gas that one cell gives is
    ///         the gas that a different cell gets. As a result, a move keeps the total mass. Numos adds the heat of the
    ///         gas that moves, <c>n · Cv · (T_from − T_to)</c>, with <c>T_from</c> the validated temperature of the
    ///         source cell. The batch reads it when a record removes gas from the cell. A commit must not change a cell
    ///         with a debit before <see cref="Apply" />, so all records of the cell read the same value.
///     </para>
///     <para>
    ///         The result is the same for each order in which workers ran. <see cref="Apply" /> uses the direct records
    ///         first, in append order. Then it uses each lane in storage order: grid chunks by simulation and then by
    ///         chunk position (X, then Y, then Z), then mixture pages by index. In a lane, the order is append order.
///     </para>
///     <para>
    ///         Append direct records with <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />,
    ///         <see cref="Vent" />, and <see cref="Conduct" /> on the callback thread. For parallel work, open one
    ///         <see cref="Lane(AtmosSolverChunk)" /> for each source chunk on the callback thread. Then let workers
    ///         append to the lanes. A batch with a lane accepts no direct Move or <see cref="Vent" /> call, so all
    ///         debits of a cell are in one lane.
///     </para>
///     <para>
    ///         The batch reads the moles of each cell when <see cref="Apply" /> starts. Between
    ///         <see cref="AtmosWorldSolverContext.BeginTransfers" /> and <see cref="Apply" />, do not commit to a cell
    ///         with a debit in a record. If you do, the overdraw test reads amounts that are different from the amounts
    ///         that the solver used to calculate the records.
///     </para>
///     <para>
    ///         The batch is a handle. Each member, also on a copy, throws <see cref="InvalidOperationException" />
    ///         after <see cref="Apply" />, after the end of the tick, and on
    ///         <see langword="default" />(<see cref="AtmosTransferBatch" />). If a stage returns with a batch that it
    ///         did not apply, the pipeline throws after the stage returns. Numos does not record the transfers. Replay
    ///         runs the stage again, so the transfers must be deterministic.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     AtmosTransferBatch transfers = context.BeginTransfers();
///     if (context.TryGetTransferCell(pump.Inlet, out AtmosTransferCell inlet) &amp;&amp;
///         context.TryGetTransferCell(pump.Outlet, out AtmosTransferCell outlet))
///     {
///         transfers.Move(inlet, outlet, oxygenId, 0.5f);
///     }
///
///     AtmosCommitDiagnostics result = transfers.Apply();
///     </code>
/// </example>
[PublicAPI]
public readonly struct AtmosTransferBatch
{
    private readonly TransferEngine? _engine;
    private readonly int _generation;

    internal AtmosTransferBatch(TransferEngine engine, int generation)
    {
        _engine = engine;
        _generation = generation;
    }

    /// <summary>
    ///     Moves gas from one cell to a different cell.
    /// </summary>
    /// <param name="from">The cell that gives the gas.</param>
    /// <param name="to">
    ///     The cell that gets the gas. It can be in a different chunk, simulation, or mixture page.
    /// </param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">
    ///     The amount, in moles (mol). An amount of zero appends no record. For a negative or non-finite amount, the
    ///     batch throws in checked mode. When checked mode is off, the batch appends no record.
    /// </param>
    /// <remarks>
    ///     The gas goes into <paramref name="to" /> at the temperature that <paramref name="from" /> has at this time.
    ///     If <paramref name="to" /> has no channel for the gas, <paramref name="to" /> gets a channel when
    ///     <see cref="Apply" /> runs.
    /// </remarks>
    /// <exception cref="ArgumentException">A cell is default or from a different tick or world.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied or default, its tick is closed, the call is not on the callback thread or is in an
    ///     <see cref="AtmosParallel.Run{TAction}" /> item, or the batch has a lane. In checked mode, a negative or
    ///     non-finite amount also causes this exception.
    /// </exception>
    public void Move(AtmosTransferCell from, AtmosTransferCell to, int gasId, [Quantity("amount")] float moles)
    {
        Engine.AppendDirect(in from, in to, gasId, moles, isVent: false);
    }

    /// <summary>
    ///     Moves an amount of each gas from one cell to a different cell.
    /// </summary>
    /// <param name="from">The cell that gives the gas.</param>
    /// <param name="to">
    ///     The cell that gets the gas. It can be in a different chunk, simulation, or mixture page.
    /// </param>
    /// <param name="moles">
    ///     The amount of each gas, in moles (mol), indexed by gas ID. Each amount obeys the rules of
    ///     <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />.
    /// </param>
    /// <remarks>
    ///     The call appends what one <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" /> for each gas
    ///     appends, in gas ID order, but examines the batch and the cells one time. Use it in a hot loop that moves
    ///     many gases between the same two cells.
    /// </remarks>
    /// <exception cref="ArgumentException">A cell is default or from a different tick or world.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The same conditions as <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />. In checked
    ///     mode, the call appends the gases before the bad amount.
    /// </exception>
    public void Move(
        AtmosTransferCell from, AtmosTransferCell to, [ElementQuantity("amount")] ReadOnlySpan<float> moles)
    {
        Engine.AppendDirect(in from, in to, moles);
    }

    /// <summary>
    ///     Removes gas from a cell into a sink that is not in the world, for example space.
    /// </summary>
    /// <param name="from">The cell that gives the gas.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">
    ///     The amount, in moles (mol), with the rules of
    ///     <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />.
    /// </param>
    /// <remarks>
    ///     The gas goes out at the temperature of the cell, so the temperature does not change. The mass goes out of
    ///     the world.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     <paramref name="from" /> is default or from a different tick or world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The same conditions as <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />.
    /// </exception>
    public void Vent(AtmosTransferCell from, int gasId, [Quantity("amount")] float moles)
    {
        Engine.AppendDirect(in from, in from, gasId, moles, isVent: true);
    }

    /// <summary>
    ///     Moves heat from one cell to another.
    /// </summary>
    /// <param name="from">The cell that gives <paramref name="heat" />.</param>
    /// <param name="to">The cell that gets the heat.</param>
    /// <param name="heat">
    ///     The heat, in joules (J). A negative value moves heat from <paramref name="to" /> to
    ///     <paramref name="from" />. An amount of zero appends no record. For a non-finite value, the batch throws in
    ///     checked mode. When checked mode is off, the batch appends no record.
    /// </param>
    /// <remarks>
    ///     A cell that only conducts in the batch keeps its moles, and its new temperature uses its cached heat
    ///     capacity. A cell with no heat capacity discards the heat, which counts as
    ///     <see cref="AtmosCommitRepairs.HeatDropped" />.
    /// </remarks>
    /// <exception cref="ArgumentException">A cell is default or from a different tick or world.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied or default, its tick is closed, or the call is not on the callback thread or is in an
    ///     <see cref="AtmosParallel.Run{TAction}" /> item. In checked mode, a non-finite heat also causes this
    ///     exception.
    /// </exception>
    public void Conduct(AtmosTransferCell from, AtmosTransferCell to, [Quantity("energy64")] double heat)
    {
        Engine.AppendDirectHeat(in from, in to, heat);
    }

    /// <summary>
    ///     Opens the lane of a source chunk, which a worker thread can append to.
    /// </summary>
    /// <param name="source">The chunk that is the source of all records of the lane.</param>
    /// <returns>The lane.</returns>
    /// <remarks>
    ///     Open all lanes on the callback thread before the parallel work starts. One thread at a time can append to a
    ///     lane, and threads can append to different lanes at the same time.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied or default, or its tick is closed. The call is not on the callback thread or is in an
    ///     <see cref="AtmosParallel.Run{TAction}" /> item, the chunk has a lane, or the batch has a direct Move or
    ///     <see cref="Vent" />.
    /// </exception>
    public AtmosTransferLane Lane(AtmosSolverChunk source)
    {
        AtmosChunk chunk = source.Chunk;
        return Engine.OpenLane(chunk, null, source.SimulationIndex, source.Scope);
    }

    /// <summary>
    ///     Opens the lane of a source mixture page, which a worker thread can append to.
    /// </summary>
    /// <param name="source">The page that is the source of all records of the lane.</param>
    /// <returns>The lane.</returns>
    /// <remarks>
    ///     The rules of <see cref="Lane(AtmosSolverChunk)" /> apply.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The same conditions as <see cref="Lane(AtmosSolverChunk)" />.
    /// </exception>
    public AtmosTransferLane Lane(AtmosSolverGasMixturePage source)
    {
        AtmosChunk page = source.Chunk;
        return Engine.OpenLane(page, source.Volumes, source.Index, source.Scope);
    }

    /// <summary>
    ///     Puts all records of the batch in order, scales them, adds them together for each cell, commits them, and
    ///     then closes the batch.
    /// </summary>
    /// <returns>
    ///     The totals of the commits of the batch for all chunks and pages that it changed, with
    ///     <see cref="AtmosCommitDiagnostics.DebitsScaled" /> and <see cref="AtmosCommitDiagnostics.SmallestScale" />
    ///     of the overdraw policy. To find if the batch wrote a chunk, compare the
    ///     <see cref="AtmosSolverChunk.Version" /> of the chunk before and after this call.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The steps, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             For each cell and gas, the batch calculates the sum of the debits in double, in batch order. When
    ///             the sum is more than the cell holds, each debit <c>n</c> becomes
    ///             <c>(float)(n · held / requested)</c>, one float step lower when that rounded up. Then the sum of the
    ///             debits is not more than the cell holds.
    ///         </item>
    ///         <item>
    ///             Each cell calculates the sum of its mole changes for each gas in double, in batch order. A credit
    ///             also adds <c>n · Cv · (T_from − T_to)</c>, and a <see cref="Conduct" /> adds its heat. A credit
    ///             makes a missing channel, in batch order.
    ///         </item>
    ///         <item>
    ///             Each chunk or page commits its cells on its own worker. A cell that moves gas stores
    ///             <c>(float)(n + Δn)</c> for each gas with a net that is not zero. Then the commit calculates its heat
    ///             capacity, temperature, pressure, and vacuum flag again, as <see cref="AtmosChunkWriter.Apply" />
    ///             does. A cell that only conducts gets the arithmetic of <see cref="AtmosChunkWriter.ApplyHeat" />.
    ///         </item>
    ///         <item>
    ///             The revision of each changed chunk or page increases one time. A sleeping chunk queues its wake when
    ///             a cell that moves gas changed a stored amount or temperature. The wake runs when the stage returns
    ///             or calls <see cref="AtmosWorldSolverContext.RunQueuedWakes" />.
    ///             A cell that only conducts does not wake its chunk. If a changed chunk stays asleep, it increases
    ///             <see cref="AtmosSolverChunk.SleepStamp" /> one time. An awake chunk keeps its clear-on-wake fields.
    ///             The same test cancels a sleep request of the running stage on the chunk.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         If checked mode throws during the commit, the batch and its writers close. A chunk or page that
    ///         committed before the exception keeps its changes, without an increase of its revision or a wake.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied or default, its tick is closed, the call is not on the callback thread or is in an
    ///     <see cref="AtmosParallel.Run{TAction}" /> item, or a chunk writer is open on a chunk or page that the batch
    ///     changes. In checked mode, a repair that is more than rounding also causes this exception, and so does an
    ///     overdraw that is more than rounding in an <see cref="AtmosOverdraw.Fail" /> batch.
    /// </exception>
    public AtmosCommitDiagnostics Apply()
    {
        return Engine.Apply(_generation);
    }

    private TransferEngine Engine
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            TransferEngine engine = _engine ??
                                    throw new InvalidOperationException(
                                        "This transfer batch is uninitialized. Open one with BeginTransfers.");
            engine.ThrowIfStale(_generation);
            return engine;
        }
    }
}

/// <summary>
///     The records of one source chunk or mixture page in a transfer batch, which one worker thread at a time appends.
/// </summary>
/// <remarks>
///     <para>
    ///         All records of a lane start at the source of the lane, so a lane identifies its source voxel by index.
    ///         The append methods examine the cells and the amount, but not the tick, so a hot loop uses little time.
    ///         The lane throws <see cref="InvalidOperationException" /> after its batch is applied.
///     </para>
///     <para>
///         The amount rules are those of
///         <see cref="AtmosTransferBatch.Move(AtmosTransferCell, AtmosTransferCell, int, float)" /> and
///         <see cref="AtmosTransferBatch.Conduct" />.
///     </para>
/// </remarks>
[PublicAPI]
public readonly struct AtmosTransferLane
{
    private readonly TransferEngine? _engine;
    private readonly TransferLane? _lane;
    private readonly int _generation;

    internal AtmosTransferLane(TransferEngine engine, TransferLane lane, int generation)
    {
        _engine = engine;
        _lane = lane;
        _generation = generation;
    }

    /// <summary>
    ///     Moves gas from a voxel of the source of the lane to a different cell.
    /// </summary>
    /// <param name="fromVoxel">The source voxel or page cell. It must be air, or an allocated cell.</param>
    /// <param name="to">The cell that gets the gas.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">The amount, in moles (mol).</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="fromVoxel" /> is solid, void, or a free cell, or <paramref name="to" /> is default or from a
    ///     different tick or world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="fromVoxel" /> is not in the source, or <paramref name="gasId" /> is negative.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The batch of the lane is applied, or the lane is default. In checked mode, a negative or non-finite amount
    ///     also causes this exception.
    /// </exception>
    public void Move(ushort fromVoxel, AtmosTransferCell to, int gasId, [Quantity("amount")] float moles)
    {
        Lane.AppendMove(_engine!, fromVoxel, in to, gasId, moles);
    }

    /// <summary>
    ///     Removes gas from a voxel of the source of the lane into a sink that is not in the world.
    /// </summary>
    /// <param name="fromVoxel">The source voxel or page cell.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">The amount, in moles (mol).</param>
    /// <exception cref="ArgumentException"><paramref name="fromVoxel" /> is solid, void, or a free cell.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="fromVoxel" /> is not in the source, or <paramref name="gasId" /> is negative.
    /// </exception>
    /// <exception cref="InvalidOperationException">The same conditions as <see cref="Move" />.</exception>
    public void Vent(ushort fromVoxel, int gasId, [Quantity("amount")] float moles)
    {
        Lane.AppendVent(_engine!, fromVoxel, gasId, moles);
    }

    /// <summary>
    ///     Moves heat from a voxel of the source of the lane to a different cell.
    /// </summary>
    /// <param name="fromVoxel">The source voxel or page cell.</param>
    /// <param name="to">The cell that gets the heat.</param>
    /// <param name="heat">The heat, in joules (J). A negative value moves heat to the source.</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="fromVoxel" /> is solid, void, or a free cell, or <paramref name="to" /> is default or from a
    ///     different tick or world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromVoxel" /> is not in the source.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The batch of the lane is applied, or the lane is default. In checked mode, a non-finite heat also causes
    ///     this exception.
    /// </exception>
    public void Conduct(ushort fromVoxel, AtmosTransferCell to, [Quantity("energy64")] double heat)
    {
        Lane.AppendHeat(_engine!, fromVoxel, in to, heat);
    }

    private TransferLane Lane
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            TransferLane lane = _lane ?? throw new InvalidOperationException("This transfer lane is uninitialized.");
            if (lane.Generation != _generation)
                TransferEngine.ThrowApplied();

            return lane;
        }
    }
}
