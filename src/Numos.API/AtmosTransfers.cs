using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using JetBrains.Annotations;
using Magnitudo;
using Numos.CoreSim;

namespace Numos.API;

/// <summary>
///     Says what a transfer batch does when the debits of one cell and gas add up to more than the cell holds.
/// </summary>
/// <remarks>
///     Both values scale every debit of that cell and gas by <c>held / requested</c>, so the cell never gives more than
///     it holds and mass stays conserved. <see cref="AtmosCommitDiagnostics.DebitsScaled" /> counts the scaled debits.
///     The two values differ only in what checked mode (<see cref="AtmosWorldSolverPipeline.CheckedCommits" />) does.
/// </remarks>
public enum AtmosOverdraw
{
    /// <summary>
    ///     The debits are amounts the solver computed from what the cell holds, so an overdraw is a bug. Checked mode
    ///     throws when the scale is below <c>1 − 2⁻¹⁹</c>, which is more than float rounding explains.
    /// </summary>
    Fail,

    /// <summary>
    ///     The debits are requests that share what the cell holds, such as several faces that each ask for the same
    ///     gas. Checked mode never throws for an overdraw.
    /// </summary>
    Share,
}

/// <summary>
///     One end of a transfer: an air voxel of a grid chunk, or an allocated cell of a mixture page.
/// </summary>
/// <remarks>
///     <para>
///         A cell is valid for the tick that made it. A transfer batch throws <see cref="ArgumentException" /> for a
///         cell from another tick or world, and for <see langword="default" />(<see cref="AtmosTransferCell" />).
///     </para>
///     <para>
///         Two cells are equal when they name the same voxel of the same chunk or page.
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
    ///     Creates the cell of one air voxel of a grid chunk.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <param name="voxel">The voxel index, in [0, <see cref="AtmosSolverChunk.VoxelCount" />).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxel" /> is outside the chunk.</exception>
    /// <exception cref="ArgumentException"><paramref name="voxel" /> is solid or void.</exception>
    /// <exception cref="InvalidOperationException">The chunk view is default or its tick has ended.</exception>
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
    ///     Creates the cell of one allocated cell of a mixture page.
    /// </summary>
    /// <param name="page">The page.</param>
    /// <param name="cell">The cell index, in [0, <see cref="AtmosSolverGasMixturePage.CellCount" />).</param>
    /// <remarks>
    ///     The pressure a transfer stores for the cell uses the cell's own volume.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="cell" /> is outside the page.</exception>
    /// <exception cref="ArgumentException"><paramref name="cell" /> holds no mixture.</exception>
    /// <exception cref="InvalidOperationException">The page view is default or its tick has ended.</exception>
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
    ///     Tells whether two cells name the same voxel.
    /// </summary>
    /// <param name="left">The first cell.</param>
    /// <param name="right">The second cell.</param>
    /// <returns><see langword="true" /> when both name the same voxel of the same chunk or page.</returns>
    public static bool operator ==(AtmosTransferCell left, AtmosTransferCell right)
    {
        return left.Equals(right);
    }

    /// <summary>
    ///     Tells whether two cells name different voxels.
    /// </summary>
    /// <param name="left">The first cell.</param>
    /// <param name="right">The second cell.</param>
    /// <returns><see langword="true" /> when the cells name different voxels.</returns>
    public static bool operator !=(AtmosTransferCell left, AtmosTransferCell right)
    {
        return !left.Equals(right);
    }
}

/// <summary>
///     A set of gas and heat transfers between cells, which Numos orders, nets per cell, and commits in one step.
/// </summary>
/// <remarks>
///     <para>
///         Open a batch with <see cref="AtmosWorldSolverContext.BeginTransfers" />, append records, then call
///         <see cref="Apply" /> once. A record names both ends, so the gas a cell gives is the gas another cell gets,
///         and mass is conserved by construction. Numos adds the heat that moving gas carries,
///         <c>n · Cv · (T_from − T_to)</c>, with <c>T_from</c> the source cell's validated temperature. The batch
///         reads it when a record takes from the cell. No commit may change a debited cell before
///         <see cref="Apply" />, so every record of the cell reads the same value.
///     </para>
///     <para>
///         The result does not depend on the order in which workers ran. <see cref="Apply" /> takes the direct
///         records first, in append order, then each lane in storage order: grid chunks by simulation and then by
///         chunk position (X, then Y, then Z), then mixture pages by index. Inside a lane the order is append order.
///     </para>
///     <para>
///         Append direct records with <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />,
///         <see cref="Vent" />, and <see cref="Conduct" /> on the callback thread. For parallel work, open one
///         <see cref="Lane(AtmosSolverChunk)" /> per source chunk on the callback thread, then let workers append to
///         the lanes. A batch with a lane takes no direct move or <see cref="Vent" />, so every debit of a cell is in
///         one lane.
///     </para>
///     <para>
///         The batch reads each cell's moles when <see cref="Apply" /> starts. Do not commit to a cell that a record
///         debits between <see cref="AtmosWorldSolverContext.BeginTransfers" /> and <see cref="Apply" />, or else the
///         overdraw test sees amounts the records were not computed from.
///     </para>
///     <para>
///         The batch is a handle. Every member, also on a copy, throws <see cref="InvalidOperationException" /> after
///         <see cref="Apply" />, after the tick ends, and on <see langword="default" />(<see cref="AtmosTransferBatch" />).
///         A stage that returns with a batch not applied throws after it returns. Transfers are not recorded. Replay
///         runs the stage again, so they must be deterministic.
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
    ///     Moves gas from one cell to another.
    /// </summary>
    /// <param name="from">The cell that gives the gas.</param>
    /// <param name="to">The cell that gets the gas. It can be in another chunk, simulation, or mixture page.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">
    ///     The amount, in moles (mol). Zero appends nothing. A negative or non-finite amount throws in checked mode and
    ///     appends nothing otherwise.
    /// </param>
    /// <remarks>
    ///     The gas arrives at the temperature <paramref name="from" /> has now. A gas <paramref name="to" /> has no
    ///     channel for gets one when <see cref="Apply" /> runs.
    /// </remarks>
    /// <exception cref="ArgumentException">A cell is default or from another tick or world.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is negative.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied, default, or its tick has ended, the call is not on the callback thread, or the batch
    ///     has a lane. In checked mode, also a negative or non-finite amount.
    /// </exception>
    public void Move(AtmosTransferCell from, AtmosTransferCell to, int gasId, [Quantity("amount")] float moles)
    {
        Engine.AppendDirect(in from, in to, gasId, moles, isVent: false);
    }

    /// <summary>
    ///     Moves an amount of each gas from one cell to another.
    /// </summary>
    /// <param name="from">The cell that gives the gas.</param>
    /// <param name="to">The cell that gets the gas. It can be in another chunk, simulation, or mixture page.</param>
    /// <param name="moles">
    ///     The amount of each gas, in moles (mol), indexed by gas ID. Each amount follows the rules of
    ///     <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />.
    /// </param>
    /// <remarks>
    ///     The call appends what one <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" /> per gas
    ///     appends, in gas ID order, but checks the batch and the cells once. Use it in a hot loop that moves many
    ///     gases between the same two cells.
    /// </remarks>
    /// <exception cref="ArgumentException">A cell is default or from another tick or world.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The conditions of <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />. In checked mode,
    ///     the gases before the bad amount are appended.
    /// </exception>
    public void Move(
        AtmosTransferCell from, AtmosTransferCell to, [ElementQuantity("amount")] ReadOnlySpan<float> moles)
    {
        Engine.AppendDirect(in from, in to, moles);
    }

    /// <summary>
    ///     Removes gas from a cell into a sink outside the world, such as space.
    /// </summary>
    /// <param name="from">The cell that loses the gas.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">
    ///     The amount, in moles (mol), with the rules of
    ///     <see cref="Move(AtmosTransferCell, AtmosTransferCell, int, float)" />.
    /// </param>
    /// <remarks>
    ///     The gas leaves at the cell's temperature, so the temperature stays. The mass leaves the world.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="from" /> is default or from another tick or world.</exception>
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
    /// <param name="from">The cell that loses <paramref name="heat" />.</param>
    /// <param name="to">The cell that gains it.</param>
    /// <param name="heat">
    ///     The heat, in joules (J). A negative value moves heat from <paramref name="to" /> to
    ///     <paramref name="from" />. Zero appends nothing. A non-finite value throws in checked mode and appends nothing
    ///     otherwise.
    /// </param>
    /// <remarks>
    ///     A cell that only conducts in the batch keeps its moles, and its new temperature uses its cached heat
    ///     capacity. A cell with no heat capacity drops the heat, which counts as
    ///     <see cref="AtmosCommitRepairs.HeatDropped" />.
    /// </remarks>
    /// <exception cref="ArgumentException">A cell is default or from another tick or world.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied, default, or its tick has ended, or the call is not on the callback thread. In checked
    ///     mode, also a non-finite heat.
    /// </exception>
    public void Conduct(AtmosTransferCell from, AtmosTransferCell to, [Quantity("energy64")] double heat)
    {
        Engine.AppendDirectHeat(in from, in to, heat);
    }

    /// <summary>
    ///     Opens the lane of a source chunk, which a worker thread can append to.
    /// </summary>
    /// <param name="source">The chunk every record of the lane takes from.</param>
    /// <returns>The lane.</returns>
    /// <remarks>
    ///     Open every lane on the callback thread before the parallel work starts. One thread at a time may append to
    ///     a lane, and different lanes can take appends at the same time.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied, default, or its tick has ended, the call is not on the callback thread, the chunk
    ///     already has a lane, or the batch has a direct move or <see cref="Vent" />.
    /// </exception>
    public AtmosTransferLane Lane(AtmosSolverChunk source)
    {
        AtmosChunk chunk = source.Chunk;
        return Engine.OpenLane(chunk, null, source.SimulationIndex, source.Scope);
    }

    /// <summary>
    ///     Opens the lane of a source mixture page, which a worker thread can append to.
    /// </summary>
    /// <param name="source">The page every record of the lane takes from.</param>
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
    ///     Orders, scales, nets, and commits every record of the batch, then closes it.
    /// </summary>
    /// <returns>
    ///     The totals of the batch's commits over every chunk and page it changed, with
    ///     <see cref="AtmosCommitDiagnostics.DebitsScaled" /> and <see cref="AtmosCommitDiagnostics.SmallestScale" /> of
    ///     the overdraw policy. To learn whether the batch wrote a chunk, compare its
    ///     <see cref="AtmosSolverChunk.Version" /> before and after this call.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The steps, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             For each cell and gas, the debits are summed in double, in batch order. When the sum is more than
    ///             the cell holds, each debit <c>n</c> becomes <c>(float)(n · held / requested)</c>, one float step
    ///             lower when that rounded up. The debits then never add up to more than the cell holds.
    ///         </item>
    ///         <item>
    ///             Each cell sums its mole changes per gas in double, in batch order. A credit also adds
    ///             <c>n · Cv · (T_from − T_to)</c>, and a <see cref="Conduct" /> adds its heat. A credit creates a
    ///             missing channel, in batch order.
    ///         </item>
    ///         <item>
    ///             Each chunk or page commits its cells on its own worker. A cell that moves gas stores
    ///             <c>(float)(n + Δn)</c> on each gas whose net is not zero, and gets its heat capacity, temperature,
    ///             pressure, and vacuum flag rebuilt as
    ///             <see cref="AtmosChunkWriter.Apply" /> rebuilds them. A cell
    ///             that only conducts gets the arithmetic of <see cref="AtmosChunkWriter.ApplyHeat" />.
    ///         </item>
    ///         <item>
    ///             Each changed chunk or page advances its revision once. A sleeping chunk wakes when a cell that
    ///             moves gas changed a stored amount or temperature, in chunk grid order, before the call returns. A
    ///             cell that only conducts never wakes its chunk. A changed chunk that stays asleep advances
    ///             <see cref="AtmosSolverChunk.SleepStamp" /> once. An awake chunk keeps its clear-on-wake
    ///             fields. The same test cancels a sleep request of the running stage on the chunk.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         A checked-mode throw during the commit closes the batch and its writers. A chunk or page that committed
    ///         before the throw keeps its changes, without a revision advance or a wake.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The batch is applied, default, or its tick has ended, the call is not on the callback thread, or a chunk
    ///     writer is open on a chunk or page the batch changes. In checked mode, also a repair beyond rounding, or an
    ///     overdraw beyond rounding in an <see cref="AtmosOverdraw.Fail" /> batch.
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
///         Every record of a lane takes from the lane's source, so a lane names its source voxel by index. Appends
///         check the cells and the amount, but not the tick, so a hot loop stays cheap. The lane throws
///         <see cref="InvalidOperationException" /> after its batch is applied.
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
    ///     Moves gas from a voxel of the lane's source to another cell.
    /// </summary>
    /// <param name="fromVoxel">The source voxel or page cell. It must be air, or an allocated cell.</param>
    /// <param name="to">The cell that gets the gas.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">The amount, in moles (mol).</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="fromVoxel" /> is solid, void, or a free cell, or <paramref name="to" /> is default or from
    ///     another tick or world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="fromVoxel" /> is outside the source, or <paramref name="gasId" /> is negative.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The lane's batch is applied or the lane is default. In checked mode, also a negative or non-finite amount.
    /// </exception>
    public void Move(ushort fromVoxel, AtmosTransferCell to, int gasId, [Quantity("amount")] float moles)
    {
        Lane.AppendMove(_engine!, fromVoxel, in to, gasId, moles);
    }

    /// <summary>
    ///     Removes gas from a voxel of the lane's source into a sink outside the world.
    /// </summary>
    /// <param name="fromVoxel">The source voxel or page cell.</param>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">The amount, in moles (mol).</param>
    /// <exception cref="ArgumentException"><paramref name="fromVoxel" /> is solid, void, or a free cell.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="fromVoxel" /> is outside the source, or <paramref name="gasId" /> is negative.
    /// </exception>
    /// <exception cref="InvalidOperationException">The same conditions as <see cref="Move" />.</exception>
    public void Vent(ushort fromVoxel, int gasId, [Quantity("amount")] float moles)
    {
        Lane.AppendVent(_engine!, fromVoxel, gasId, moles);
    }

    /// <summary>
    ///     Moves heat from a voxel of the lane's source to another cell.
    /// </summary>
    /// <param name="fromVoxel">The source voxel or page cell.</param>
    /// <param name="to">The cell that gains the heat.</param>
    /// <param name="heat">The heat, in joules (J). A negative value moves heat toward the source.</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="fromVoxel" /> is solid, void, or a free cell, or <paramref name="to" /> is default or from
    ///     another tick or world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fromVoxel" /> is outside the source.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The lane's batch is applied or the lane is default. In checked mode, also a non-finite heat.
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
