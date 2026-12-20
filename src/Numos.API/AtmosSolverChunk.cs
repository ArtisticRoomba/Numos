using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JetBrains.Annotations;
using Magnitudo;
using Numos.Collections;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.API;

/// <summary>
///     A tick-scoped view of one chunk. A world solver callback uses it to read the gas and temperature, and to read
///     and write custom <see cref="ChunkField{T}" /> storage.
/// </summary>
/// <remarks>
///     <para>
///         Obtain views from <see cref="AtmosWorldSolverContext.Chunks" /> or
///         <see cref="AtmosWorldSolverContext.TryGetChunk" />. A view is valid only until the tick that made it
///         ends. After that, each member throws <see cref="InvalidOperationException" />, and each member of
///         <see langword="default" />(<see cref="AtmosSolverChunk" />) also throws. You must not keep views between
///         ticks. Get a new view from the context on the next callback.
///     </para>
///     <para>
///         Unlike the <see cref="AtmosSimulation" /> facade, a view does not take the state lock of the simulation, so
///         <c>Parallel.For</c> workers that start in a callback can use it. A view makes a field at its first use,
///         and when several workers use a field for the first time together, they get one shared array. The solver
///         must synchronize its writes to the array.
///     </para>
///     <para>
///         A stage writes the gas and temperature through <see cref="BeginWrite" />, which keeps the pressure and heat
///         capacity caches correct.
///     </para>
///     <para>
///         Numos does not record field writes and writer writes, so they must be deterministic. Field writes do not
///         wake chunks, and they do not increase the revision of the chunk until you call <see cref="MarkChanged" />.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     world.Solvers.Register("my-mod/decay", context =>
///     {
///         var chunks = context.Chunks(simulation);
///         Parallel.For(0, chunks.Count, index =>
///         {
///             Span&lt;float&gt; exposure = chunks[index].Get(FireData.Exposure).AsSpan();
///             for (int voxel = 0; voxel &lt; exposure.Length; voxel++)
///                 exposure[voxel] *= 0.9f;
///
///             chunks[index].MarkChanged();
///         });
///     });
///     </code>
/// </example>
[PublicAPI]
public readonly struct AtmosSolverChunk
{
    private readonly AtmosSolverTickScope? _scope;
    private readonly AtmosChunk? _chunk;
    private readonly int _simulationIndex;

    internal AtmosSolverChunk(AtmosSolverTickScope scope, int simulationIndex, AtmosChunk chunk)
    {
        _scope = scope;
        _simulationIndex = simulationIndex;
        _chunk = chunk;
    }

    /// <summary>
    ///     Gets the simulation that owns the chunk.
    /// </summary>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public AtmosSimulation Simulation => OpenScope.Simulations[_simulationIndex];

    /// <summary>
    ///     Gets the handle that addresses the chunk through <see cref="Simulation" />.
    /// </summary>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public AtmosChunkHandle Handle => new(Chunk.GridPosition);

    /// <summary>
    ///     Gets the chunk's position in the chunk grid.
    /// </summary>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public Int3 Position => Chunk.GridPosition;

    /// <summary>
    ///     Gets the chunk's width, height, and depth in voxels.
    /// </summary>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public Int3 Dimensions => Chunk.Dimensions;

    /// <summary>
    ///     Gets the number of voxels, which is also the length of every per-voxel field.
    /// </summary>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int VoxelCount => Chunk.VoxelCount;

    /// <summary>
    ///     Gets <see langword="true" /> if the stages that skip sleeping chunks process this chunk at this time.
    /// </summary>
    /// <remarks>
    ///     Stages change this value during the tick, so the value that a stage reads changes with the position of the
    ///     stage in the pipeline.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public bool IsAwake => Chunk.IsAwake;

    /// <summary>
    ///     Gets a stamp that advances to the next even value when the chunk goes to sleep, and to the next odd value
    ///     when a write changes the chunk while it sleeps and does not wake it.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The chunk goes to sleep through a stage's <see cref="RequestSleep" /> or through
    ///         <see cref="AtmosSimulation.SleepChunk" />. A heat-only write (<see cref="AtmosChunkWriter.ApplyHeat" />
    ///         or a heat-only <see cref="AtmosTransferBatch.Conduct" /> commit) lets the chunk sleep. If it writes a
    ///         voxel and the chunk stays asleep, the writer or batch increases the stamp one time. The stamp keeps
    ///         its value on a wake or when a writer only clears voxels with
    ///         <see cref="AtmosChunkWriter.ClearToVacuum" />.
    ///     </para>
    ///     <para>
    ///         The stamp does not reset. It is checkpointed, and its parity stays the same when it overflows, so
    ///         compare it only for equality and parity.
    ///     </para>
    ///     <para>
    ///         Use <see cref="AtmosSolverChunks.FindSleepStampChanged" /> to find chunks with a changed stamp.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int SleepStamp => Chunk.SleepStamp;

    /// <summary>
    ///     Stores the current <see cref="SleepStamp" /> after a stage finishes work on this sleeping chunk.
    /// </summary>
    /// <param name="seen">The stage's fixed field of one integer.</param>
    /// <remarks>
    ///     This marks the chunk changed and leaves it asleep.
    ///     A <see cref="AtmosSolverChunks.FindSleepStampChanged" /> query using <paramref name="seen" /> skips
    ///     the sleeping chunk while the stamps match.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="seen" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="seen" /> does not have a fixed length of one.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The view is default or expired, the chunk is awake, or the caller is outside the callback thread or in an
    ///     <see cref="AtmosParallel.Run{TAction}" /> phase.
    /// </exception>
    public void AcknowledgeSleepStamp(ChunkField<int> seen)
    {
        ArgumentNullException.ThrowIfNull(seen);
        if (seen.Length != 1)
            throw new ArgumentException("The stamp field must hold one integer per chunk.", nameof(seen));

        if (!OpenScope.IsSerialTickThread)
            throw new InvalidOperationException("Acknowledge a stamp on the callback thread outside a parallel phase.");

        if (_chunk!.IsAwake)
            throw new InvalidOperationException("Only a sleeping chunk can acknowledge a sleep stamp.");

        _chunk.AcknowledgeSleepStamp(seen.Descriptor);
    }

    /// <summary>
    ///     Tells Numos to put the chunk to sleep when the stage that runs returns.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The chunk stays awake until the stage returns. Numos then applies sleep requests in simulation tick
    ///         order and chunk grid order. Going to sleep clears each chunk field registered with <c>clearOnSleep</c>.
    ///     </para>
    ///     <para>
    ///         A request on a sleeping chunk does nothing. <see cref="Wake" /> or <see cref="QueueWake" /> on the same
    ///         chunk later in the stage cancels the request. So does a writer opened after the request that changes a
    ///         stored amount or temperature (see <see cref="AtmosChunkWriter.Complete" />), and a transfer batch that
    ///         does.
    ///     </para>
    ///     <para>
    ///         All threads can call it, and workers can tell different chunks to sleep at the same time.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public void RequestSleep()
    {
        var scope = OpenScope;
        scope.RequestSleep(_chunk!);
    }

    /// <summary>
    ///     Wakes the chunk now, so the rest of the stage sees it awake.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A wake rebuilds the active-air list of the chunk and resets its clear-on-wake fields
    ///         (<see cref="ChunkField{T}.ClearOnWake" />). Call it after <see cref="AtmosChunkWriter.Complete" /> or a
    ///         transfer batch's <c>Apply</c> when the stage must read the chunk as awake in the same stage. A commit
    ///         only queues its wake (see <see cref="QueueWake" />).
    ///     </para>
    ///     <para>
    ///         An awake chunk stays as it is, and a queued wake of the chunk then does nothing. The call cancels a
    ///         sleep that <see cref="RequestSleep" /> requested in this stage.
    ///     </para>
    ///     <para>
    ///         Numos sees only its own phases. An item of <c>Parallel.For</c> or another scheduler that runs on the
    ///         callback thread passes the check, and its wake then depends on the worker count. Call
    ///         <see cref="QueueWake" /> in every parallel item.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The view is default or its tick has ended. Or the caller is not the solver callback thread, or the stage
    ///     opened an <see cref="AtmosParallel.Run{TAction}" /> phase on it. A wake there would rebuild the active-air
    ///     list while a worker reads the chunk.
    /// </exception>
    public void Wake()
    {
        var scope = OpenScope;
        scope.Wake(_chunk!);
    }

    /// <summary>
    ///     Tells Numos to wake the chunk when the stage returns.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The chunk stays asleep until the stage returns or calls
    ///         <see cref="AtmosWorldSolverContext.RunQueuedWakes" />. Then the queued wakes run in chunk grid order, so
    ///         the result does not change with the worker count. Writer and transfer commits use the same queue when
    ///         they request a wake. If the chunk must wake immediately, call <see cref="Wake" /> on the callback thread
    ///         when no parallel phase is active.
    ///     </para>
    ///     <para>
    ///         All threads can call it. An awake chunk stays as it is, and the call cancels a sleep that
    ///         <see cref="RequestSleep" /> requested in this stage.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public void QueueWake()
    {
        var scope = OpenScope;
        scope.QueueWake(_simulationIndex, _chunk!);
    }

    /// <summary>
    ///     Gets the temperature of each voxel, in kelvins.
    /// </summary>
    /// <remarks>
    ///     The span is live, one entry per voxel, indexed like every per-voxel field. A vacuum voxel keeps whatever
    ///     temperature it last had, so check <see cref="Pressure" /> before you trust it.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [ElementQuantity("temperature")]
    public ReadOnlySpan<float> Temperature => Chunk.Temperature.AsSpan();

    /// <summary>
    ///     Gets the cached pressure of each voxel, in pascals.
    /// </summary>
    /// <remarks>
    ///     Solid and void voxels read zero. Each commit keeps the cache up to date.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [ElementQuantity("pressure")]
    public ReadOnlySpan<float> Pressure => Chunk.TotalPressure.AsSpan();

    /// <summary>
    ///     Gets the cached total heat capacity of each voxel, in joules per kelvin.
    /// </summary>
    /// <remarks>
    ///     The value is the sum, for all gases of the voxel in column order, of the moles times the molar heat
    ///     capacity at constant volume. Each commit keeps the cache up to date.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [ElementQuantity("heatCapacity")]
    public ReadOnlySpan<float> HeatCapacity => Chunk.TotalHeatCapacity.AsSpan();

    /// <summary>
    ///     Gets the room classification of each voxel.
    /// </summary>
    /// <remarks>
    ///     Each value is a room ID or one of the reserved values <see cref="VoxelClassification.RoomSolid" />,
    ///     <see cref="VoxelClassification.RoomVoid" />, and <see cref="VoxelClassification.RoomUnassigned" />. Solid and
    ///     void voxels hold no gas. A solver cannot change the classification.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public ReadOnlySpan<int> Classification => Chunk.VoxelRoomMap.AsSpan();

    /// <summary>
    ///     Gets the blocked faces that each voxel stores.
    /// </summary>
    /// <remarks>
    ///     Each entry is the mask of the voxel. A face is blocked when one of its two voxels blocks its side, so use
    ///     <see cref="GetFaceFactor(int, int)" /> to get the factor of a face. A solid or void voxel holds
    ///     <see cref="VoxelFaces.None" />. Read <see cref="HasRestrictedFaces" /> first: when it is
    ///     <see langword="false" />, each entry is <see cref="VoxelFaces.None" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public ReadOnlySpan<VoxelFaces> BlockedFaces => Chunk.BlockedFaces.AsSpan();

    /// <summary>
    ///     Gets the permeability that each voxel stores, in (0, 1].
    /// </summary>
    /// <remarks>
    ///     A solid or void voxel holds <see cref="VoxelPermeability.Open" />. Read <see cref="HasRestrictedFaces" />
    ///     first: when it is <see langword="false" />, each entry is <see cref="VoxelPermeability.Open" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public ReadOnlySpan<float> Permeability => Chunk.Permeability.AsSpan();

    /// <summary>
    ///     Gets <see langword="true" /> if a voxel of the chunk has a blocked face or a permeability less than
    ///     <see cref="VoxelPermeability.Open" />.
    /// </summary>
    /// <remarks>
    ///     When it is <see langword="false" />, each face between two air voxels of the chunk is fully open, so a
    ///     stage does not have to read <see cref="BlockedFaces" />, <see cref="Permeability" /> and
    ///     <see cref="GetFaceFactor(int, int)" />. A face on the chunk edge also uses the face data of the neighbor
    ///     chunk.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public bool HasRestrictedFaces => Chunk.HasRestrictedFaces;

    /// <summary>
    ///     Gets the volume that gas fills in each voxel, in cubic metres (m³).
    /// </summary>
    /// <remarks>
    ///     Each entry is the voxel volume less the volume that the host and stages occupy, and no less than
    ///     <see cref="AtmosConfigSnapshot.VoxelVolume" /> times <see cref="AtmosConfigSnapshot.MinimumGasVolumeFraction" />.
    ///     A solid or void voxel holds the voxel volume, so its <see cref="PressurePerMoleKelvin" /> entry stays finite.
    ///     Stages do not read the entries of solid or void voxels.
    ///     <see cref="AtmosSimulation.GetVoxelGasVolume(AtmosChunkHandle, ushort)" /> reads 0 for a solid voxel. Read
    ///     <see cref="HasOccupiedVolume" /> first: when it is <see langword="false" />, each entry is
    ///     <see cref="AtmosConfigSnapshot.VoxelVolume" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [ElementQuantity("volume")]
    public ReadOnlySpan<float> GasVolume
    {
        get
        {
            var chunk = Chunk;
            return chunk.HasOccupiedVolume
                ? chunk.GasVolumes!
                : OpenScope.Config.GetUniformGasVolumes(chunk.VoxelCount);
        }
    }

    /// <summary>
    ///     Gets the ideal-gas pressure coefficient <c>R/V_i</c> of each voxel, in pascals per mole-kelvin
    ///     (Pa/(mol·K)), from <see cref="GasVolume" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Pass a voxel's entry to <see cref="AtmosConfigSnapshot.CalculatePressure(float, float, float)" /> to get
    ///         the pressure that Numos stores for the voxel. An entry of a voxel without occupied volume has the bits of
    ///         <see cref="AtmosConfigSnapshot.PressurePerMoleKelvin" />. A solid or void voxel has that value too, and
    ///         stages do not read it.
    ///     </para>
    ///     <para>
    ///         Read <see cref="HasOccupiedVolume" /> first: when it is <see langword="false" />, each entry is
    ///         <see cref="AtmosConfigSnapshot.PressurePerMoleKelvin" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [ElementQuantity("pressurePerMoleKelvin")]
    public ReadOnlySpan<float> PressurePerMoleKelvin
    {
        get
        {
            var chunk = Chunk;
            return chunk.HasOccupiedVolume
                ? chunk.PressurePerMoleKelvin!
                : OpenScope.Config.GetUniformPressurePerMoleKelvin(chunk.VoxelCount);
        }
    }

    /// <summary>
    ///     Gets <see langword="true" /> if the host or a stage occupies part of a voxel of the chunk.
    /// </summary>
    /// <remarks>
    ///     When it is <see langword="false" />, each voxel of the chunk has the voxel volume of gas, so a stage can use
    ///     <see cref="AtmosConfigSnapshot.VoxelVolume" /> and <see cref="AtmosConfigSnapshot.PressurePerMoleKelvin" />
    ///     and skip <see cref="GasVolume" /> and <see cref="PressurePerMoleKelvin" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public bool HasOccupiedVolume => Chunk.HasOccupiedVolume;

    /// <summary>
    ///     Gets the internal chunk after it makes sure that the view is valid.
    /// </summary>
    internal AtmosChunk Chunk
    {
        get
        {
            _ = OpenScope;
            return _chunk!;
        }
    }

    /// <summary>
    ///     Gets the internal chunk, its tick scope, and its simulation index with one test that the view is valid.
    /// </summary>
    internal AtmosChunk GetChunk(out AtmosSolverTickScope scope, out int simulationIndex)
    {
        scope = OpenScope;
        simulationIndex = _simulationIndex;
        return _chunk!;
    }

    private AtmosSolverTickScope OpenScope
    {
        get
        {
            var scope = _scope ?? throw AtmosSolverTickScope.DefaultViewException();
            scope.ThrowIfClosed();
            return scope;
        }
    }

    /// <summary>
    ///     Gets the tick scope after it makes sure that the view is valid.
    /// </summary>
    internal AtmosSolverTickScope Scope => OpenScope;

    /// <summary>
    ///     Gets the index of the chunk's simulation in the tick after it makes sure that the view is valid.
    /// </summary>
    internal int SimulationIndex
    {
        get
        {
            _ = OpenScope;
            return _simulationIndex;
        }
    }

    /// <summary>
    ///     Creates a world cell reference for one of the chunk's voxels.
    /// </summary>
    /// <param name="localVoxelIndex">The flat local voxel index, in [0, <see cref="VoxelCount" />).</param>
    /// <returns>A value-only reference that stays meaningful after the tick, unlike this view.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is outside the chunk.
    /// </exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public AtmosCellRef GetCellRef(ushort localVoxelIndex)
    {
        var chunk = Chunk;
        if (localVoxelIndex >= chunk.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(localVoxelIndex));

        return new AtmosCellRef(Simulation.Id, new AtmosChunkHandle(chunk.GridPosition), localVoxelIndex);
    }

    /// <summary>
    ///     Converts local voxel coordinates to the flat voxel index that every per-voxel span and field uses.
    /// </summary>
    /// <param name="position">
    ///     The local coordinates. Each component is at least zero and less than the matching
    ///     <see cref="Dimensions" /> component.
    /// </param>
    /// <returns>The flat index <c>x + y * Dimensions.X + z * Dimensions.X * Dimensions.Y</c>.</returns>
    /// <remarks>
    ///     <see cref="GetCellRef" /> and <see cref="AtmosCellRef.LocalVoxelIndex" /> use the same index.
    ///     <see cref="GetVoxelPosition" /> is the inverse.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="position" /> is outside <see cref="Dimensions" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     Int3 above = chunk.GetVoxelPosition(voxel) + Int3.PosZ;
    ///     if (above.IsWithin(chunk.Dimensions))
    ///         exposure[chunk.GetVoxelIndex(above)] += 0.5f;
    ///     </code>
    /// </example>
    public int GetVoxelIndex(Int3 position)
    {
        var chunk = Chunk;
        if (!position.IsWithin(chunk.Dimensions))
            throw new ArgumentOutOfRangeException(nameof(position), position, "The position is outside the chunk.");

        return chunk.GetIndexUnsafe(position);
    }

    /// <summary>
    ///     Converts a flat voxel index to local voxel coordinates.
    /// </summary>
    /// <param name="voxelIndex">The flat local voxel index, in [0, <see cref="VoxelCount" />).</param>
    /// <returns>The local coordinates. <see cref="GetVoxelIndex" /> maps them back to the same index.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxelIndex" /> is outside the chunk.</exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public Int3 GetVoxelPosition(int voxelIndex)
    {
        var chunk = Chunk;
        if ((uint)voxelIndex >= (uint)chunk.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(voxelIndex), voxelIndex, "The index is outside the chunk.");

        return chunk.GetXyzInt3((ushort)voxelIndex);
    }

    /// <summary>
    ///     Gets this chunk's storage for a field, creating it on first use.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="field">The field to read.</param>
    /// <returns>
    ///     A live view of the chunk's array. Per-voxel fields use the chunk's <see cref="Dimensions" />, so they can be
    ///     indexed by local coordinate; fixed-length fields are one-dimensional, <see cref="ChunkField{T}.Length" />
    ///     elements long.
    /// </returns>
    /// <remarks>
    ///     Every call for the same chunk and field returns a view over the same array until the chunk is unregistered
    ///     or a checkpoint is restored. Rollback fields are restored to their saved values; transient fields start
    ///     empty again. Use <see cref="FlatArray{T}.AsSpan" /> for the cheapest sweep over the whole field. If a solver
    ///     only reads the field, call <see cref="TryGet{T}" />. It does not make storage.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="field" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     chunk.Get(FireData.Exposure)[new Int3(1, 0, 2)] += 0.5f;
    ///     </code>
    /// </example>
    public FlatArray<T> Get<T>(ChunkField<T> field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.View(Chunk);
    }

    /// <summary>
    ///     Gets this chunk's storage for a field if the chunk already has it. Never creates storage.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="field">The field to read.</param>
    /// <param name="values">
    ///     A live view of the chunk's array, shaped as <see cref="Get{T}" /> shapes it, or <see langword="default" />
    ///     when the chunk has no storage for the field.
    /// </param>
    /// <returns><see langword="true" /> when the chunk has storage for <paramref name="field" />.</returns>
    /// <remarks>
    ///     The view uses the same array as <see cref="Get{T}" />. This call leaves the checkpoint and state hash
    ///     unchanged.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="field" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     if (chunk.TryGet(FireData.Exposure, out var exposure))
    ///         exposure.AsSpan().Clear();
    ///     </code>
    /// </example>
    public bool TryGet<T>(ChunkField<T> field, out FlatArray<T> values)
    {
        ArgumentNullException.ThrowIfNull(field);
        return field.TryView(Chunk, out values);
    }

    /// <summary>
    ///     Tells whether this chunk already has storage for a field. Never creates storage.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="field">The field to look for.</param>
    /// <returns>The same answer that <see cref="TryGet{T}" /> gives.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="field" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public bool Has<T>(ChunkField<T> field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return Chunk.TryGetField(field.Descriptor, out _, writable: false);
    }

    /// <summary>
    ///     Gets the moles of one gas in each voxel.
    /// </summary>
    /// <param name="gasId">The registered gas ID.</param>
    /// <returns>
    ///     A live span with one entry per voxel, or an empty span when the chunk has no channel for the gas. An unknown
    ///     ID also gives an empty span.
    /// </returns>
    /// <remarks>
    ///     The chunk keeps the channel even when every voxel holds zero moles of the gas.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     ReadOnlySpan&lt;float&gt; oxygen = chunk.Moles(oxygenId);
    ///     for (int voxel = 0; voxel &lt; oxygen.Length; voxel++)
    ///         total += oxygen[voxel];
    ///     </code>
    /// </example>
    [return: ElementQuantity("amount")]
    public ReadOnlySpan<float> Moles(int gasId)
    {
        return SolverGasChannels.Read(Chunk, gasId);
    }

    /// <summary>
    ///     Tells whether the chunk has a channel for a gas.
    /// </summary>
    /// <param name="gasId">The registered gas ID.</param>
    /// <returns><see langword="true" /> when <see cref="Moles" /> returns a non-empty span for the gas.</returns>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public bool HasGas(int gasId)
    {
        return Chunk.FindGasChannel(gasId) >= 0;
    }

    /// <summary>
    ///     Gets the chunk's active-air list: the voxel index at each active-air position.
    /// </summary>
    /// <remarks>
    ///     The list holds each voxel that is not solid and not void, in increasing voxel order. The range methods of
    ///     <see cref="AtmosChunkWriter" /> use positions in this list. A wake rebuilds the list, so read it again
    ///     after <see cref="Wake" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public ReadOnlySpan<ushort> ActiveAirIndices
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var chunk = Chunk;
            return chunk.ActiveAirIndices.AsSpan(0, chunk.ActiveAirCount);
        }
    }

    /// <summary>
    ///     Gets the vacuum flag of each voxel.
    /// </summary>
    /// <remarks>
    ///     A flag is <see langword="true" /> for a voxel that holds no gas. Each commit keeps the flags up to date.
    ///     Read the flag, not the temperature of a vacuum voxel, because that temperature keeps its last value.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public ReadOnlySpan<bool> IsVacuum => Chunk.IsVacuum.AsSpan();

    /// <summary>
    ///     Gets the number of gas columns: the gas channels of the chunk, in the order that the chunk made them.
    /// </summary>
    /// <remarks>
    ///     Column order is not gas ID order, and the same column can hold different gases in different chunks. Map a
    ///     gas to its column with <see cref="ColumnOf" />. The chunk writer sums the columns in column order, so add
    ///     them in that order to get the same rounding. <see cref="BeginWrite" /> can add columns at the end.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int ColumnCount
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Chunk.ActiveGasCount;
    }

    /// <summary>
    ///     Returns the column of a gas.
    /// </summary>
    /// <param name="gasId">The registered gas ID.</param>
    /// <returns>
    ///     The column in [0, <see cref="ColumnCount" />), or -1 when the chunk has no channel for the gas.
    /// </returns>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int ColumnOf(int gasId)
    {
        return Chunk.FindGasChannel(gasId);
    }

    /// <summary>
    ///     Returns the gas ID that a column holds.
    /// </summary>
    /// <param name="column">The column, in [0, <see cref="ColumnCount" />).</param>
    /// <returns>The registered gas ID.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="column" /> is not a valid column.</exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetColumnGasId(int column)
    {
        var chunk = Chunk;
        if ((uint)column >= (uint)chunk.ActiveGasCount)
            ThrowColumnOutOfRange(column);

        return chunk.ActiveGases[column].GasId;
    }

    /// <summary>
    ///     Gets the moles of the gas in one column, in each voxel.
    /// </summary>
    /// <param name="column">The column, in [0, <see cref="ColumnCount" />).</param>
    /// <returns>A live span with one entry per voxel, in moles (mol).</returns>
    /// <remarks>
    ///     Each call checks the view, so get the span once per column before the voxel loop.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="column" /> is not a valid column.</exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: ElementQuantity("amount")]
    public ReadOnlySpan<float> ColumnMoles(int column)
    {
        var chunk = Chunk;
        if ((uint)column >= (uint)chunk.ActiveGasCount)
            ThrowColumnOutOfRange(column);

        return SolverGasChannels.Column(chunk.ActiveGases[column]);
    }

    /// <summary>
    ///     Gets a process-local index of the chunk. No other chunk that is registered in its simulation has the same
    ///     index.
    /// </summary>
    /// <remarks>
    ///     Use it to index a solver's own per-chunk table. It is not simulation state: a checkpoint does not keep it,
    ///     and Numos gives a freed index to the next chunk that registers. A table that uses it as a key must record
    ///     which chunk owns each slot, for example by <see cref="AtmosChunkVersion.Generation" />. The table must
    ///     examine that value before it uses the slot.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int DenseId => Chunk.DenseId;

    /// <summary>
    ///     Gets this chunk's zero-based index in its simulation's <see cref="AtmosSolverChunks" /> for this tick.
    /// </summary>
    /// <remarks>
    ///     Use this index for grid order (X, then Y, then Z). Adding or removing another chunk can change it.
    ///     <see cref="DenseId" /> stays with the chunk until removal or restore.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int GridIndex => Chunk.GridIndex;

    /// <summary>
    ///     Gets the chunk's incarnation and revision.
    /// </summary>
    /// <remarks>
    ///     The generation changes when Numos makes, resets, or restores the chunk. The revision changes when the gas or
    ///     temperature of the chunk changes, on each <see cref="AtmosSimulation.WriteChunkData{T}" /> or equivalent
    ///     host field write, and on each <see cref="MarkChanged" />. Thus, a solver can use the version as the key of a
    ///     cache of that state. A stage that writes its rollback chunk fields must call <see cref="MarkChanged" />. If
    ///     it does not, a cache with the version as its key does not see those writes.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public AtmosChunkVersion Version => Chunk.Version;

    /// <summary>
    ///     Advances the chunk's revision after a write to its rollback chunk fields.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Call it one time for each chunk and run after you change a rollback field in place. You do not have to
    ///         call it if a writer on the chunk wrote a voxel in the same run, because the
    ///         <see cref="AtmosChunkWriter.Complete" /> of that writer advances the revision. A host that has a
    ///         snapshot at the previous version gets a new snapshot only after the revision changes. If you do not
    ///         call this method, the host keeps solver arrays that are not up to date.
    ///     </para>
    ///     <para>
    ///         <see cref="Get{T}" /> and the generated component accessors do not call it, because a read through them
    ///         then copies the chunk again at each snapshot. When Numos makes the storage of a rollback field, it
    ///         advances the revision.
    ///     </para>
    ///     <para>
    ///         The call only advances the revision. It does not wake the chunk, change its
    ///         <see cref="SleepStamp" />, or cancel a <see cref="RequestSleep" />. All workers can call it.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public void MarkChanged()
    {
        Chunk.MarkChanged();
    }

    /// <summary>
    ///     Gets a counter that advances when the room classification, the active-air list, or the face data of the
    ///     chunk changes. The face data is the blocked faces and the permeability.
    /// </summary>
    /// <remarks>
    ///     The counter only increases, so two equal reads show that the classification and the face data did not
    ///     change between them. Geometry built from <see cref="Classification" /> and the face data can use it as a
    ///     key. A restore replaces the chunk, so such a key must also include <see cref="Version" />.
    ///     <see cref="AtmosChunkVersion.Generation" />.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public long AirTopologyVersion => Chunk.AirTopologyVersion;

    /// <summary>
    ///     The number of directions in <see cref="NeighborDirections" />, and the minimum length of the spans that
    ///     <see cref="ResolveNeighbors" /> fills.
    /// </summary>
    public const int NeighborDirectionCount = 6;

    /// <summary>
    ///     Gets the six in-chunk neighbor offsets, in the slot order of <see cref="ResolveNeighbors" />.
    /// </summary>
    /// <remarks>
    ///     The order is -X, +X, -Y, +Y, -Z, +Z. Two stages that add per-direction results in this order get the same
    ///     float rounding. This is not the order of <see cref="Int3.CardinalOffsets" />.
    /// </remarks>
    public static ReadOnlySpan<Int3> NeighborDirections => NeighborResolution.NeighborDirections;

    /// <summary>
    ///     Finds the non-solid in-chunk neighbors of a voxel and classifies each direction.
    /// </summary>
    /// <param name="position">The voxel's local position, inside <see cref="Dimensions" />.</param>
    /// <param name="neighborIndices">
    ///     Receives the flat voxel index of each non-solid neighbor, in the slot order of
    ///     <see cref="NeighborDirections" />. It must have at least <see cref="NeighborDirectionCount" /> entries. A
    ///     slot of kind <see cref="AtmosVoxelNeighborKind.Blocked" /> keeps its previous value.
    /// </param>
    /// <param name="neighborKinds">
    ///     Receives the classification of each slot. At least <see cref="NeighborDirectionCount" /> entries. The
    ///     method does not write the slots after the first six.
    /// </param>
    /// <returns>The number of non-solid neighbors, void neighbors included.</returns>
    /// <remarks>
    ///     The method resolves only neighbors in this chunk. A direction that goes out of the chunk gives
    ///     <see cref="AtmosVoxelNeighborKind.Blocked" />, and so does a face that the mask of one of the two voxels
    ///     blocks (<see cref="BlockedFaces" />). Permeability does not change the result. Use
    ///     <see cref="IsBoundary" /> to find the voxels that can have neighbors in another chunk. The method reads
    ///     <see cref="Classification" /> and <see cref="BlockedFaces" />, and writes only the two spans.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     A span is shorter than <see cref="NeighborDirectionCount" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public int ResolveNeighbors(
        Int3 position, Span<ushort> neighborIndices, Span<AtmosVoxelNeighborKind> neighborKinds)
    {
        if (neighborIndices.Length < NeighborDirectionCount)
            throw new ArgumentException("The span must hold one entry per neighbor direction.", nameof(neighborIndices));

        if (neighborKinds.Length < NeighborDirectionCount)
            throw new ArgumentException("The span must hold one entry per neighbor direction.", nameof(neighborKinds));

        // The public enum repeats the internal enum's byte values, which a test checks, so the cast is a no-op.
        return NeighborResolution.ResolveNeighbors(
            Chunk,
            position,
            neighborIndices,
            MemoryMarshal.Cast<AtmosVoxelNeighborKind, NeighborKind>(neighborKinds),
            0);
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a voxel is on a face of the chunk.
    /// </summary>
    /// <param name="position">The voxel's local position, inside <see cref="Dimensions" />.</param>
    /// <returns>
    ///     <see langword="true" /> when a coordinate is zero or the last index of its axis. Such a voxel can have a
    ///     neighbor in another chunk.
    /// </returns>
    /// <remarks>
    ///     A chunk that is one voxel thick on an axis puts each voxel on the two faces of that axis.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public bool IsBoundary(Int3 position)
    {
        return NeighborResolution.IsBoundary(Chunk, position);
    }

    /// <summary>
    ///     Gets how much gas the face between a voxel and its in-chunk neighbor lets through, relative to an open
    ///     face.
    /// </summary>
    /// <param name="voxelIndex">The voxel's flat local index, in [0, <see cref="VoxelCount" />).</param>
    /// <param name="slot">The direction slot of <see cref="NeighborDirections" />, from 0 to 5.</param>
    /// <returns>
    ///     A factor in [0, 1]. It is 0 when one of the voxels is solid, when the two voxels are void, or when the mask
    ///     of one of the voxels blocks the face. In all other conditions, it is
    ///     <see cref="VoxelPermeability.FaceFactor" /> of the two permeabilities.
    /// </returns>
    /// <remarks>
    ///     The result is the same float from the two sides of the face. For a face on the chunk edge, call
    ///     <see cref="GetFaceFactor(int, int, AtmosSolverChunk, int)" /> with the neighbor chunk.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="voxelIndex" /> is not in the chunk, <paramref name="slot" /> is not from 0 to 5, or the
    ///     neighbor in <paramref name="slot" /> is in another chunk.
    /// </exception>
    /// <exception cref="InvalidOperationException">The view is default or its tick has ended.</exception>
    public float GetFaceFactor(int voxelIndex, int slot)
    {
        var chunk = Chunk;
        ThrowIfInvalidFace(chunk, voxelIndex, slot);
        if (!VoxelFaceRule.TryGetInChunkNeighbor(chunk, voxelIndex, slot, out ushort neighborIndex))
        {
            throw new ArgumentOutOfRangeException(
                nameof(slot),
                slot,
                "The neighbour lies in another chunk. Pass that chunk to the other overload.");
        }

        return VoxelFaceRule.GetFaceFactor(chunk, voxelIndex, chunk, neighborIndex, slot);
    }

    /// <summary>
    ///     Gets how much gas the face between a voxel and a neighbor in another chunk lets through, relative to an open
    ///     face.
    /// </summary>
    /// <param name="voxelIndex">The voxel's flat local index, in [0, <see cref="VoxelCount" />).</param>
    /// <param name="slot">The direction slot from the voxel to the neighbour, from 0 to 5.</param>
    /// <param name="neighborChunk">The chunk that holds the neighbor. It can be this chunk.</param>
    /// <param name="neighborIndex">The neighbor's flat local index in <paramref name="neighborChunk" />.</param>
    /// <returns>The factor that <see cref="GetFaceFactor(int, int)" /> describes.</returns>
    /// <remarks>
    ///     The method does not make sure that the two voxels touch. If they do not touch, the result has no meaning.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="voxelIndex" /> or <paramref name="neighborIndex" /> is not in its chunk, or
    ///     <paramref name="slot" /> is not from 0 to 5.
    /// </exception>
    /// <exception cref="InvalidOperationException">Either view is default or its tick has ended.</exception>
    public float GetFaceFactor(int voxelIndex, int slot, AtmosSolverChunk neighborChunk, int neighborIndex)
    {
        var chunk = Chunk;
        var neighbor = neighborChunk.Chunk;
        ThrowIfInvalidFace(chunk, voxelIndex, slot);
        if ((uint)neighborIndex >= (uint)neighbor.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(neighborIndex));

        return VoxelFaceRule.GetFaceFactor(chunk, voxelIndex, neighbor, neighborIndex, slot);
    }

    private static void ThrowIfInvalidFace(AtmosChunk chunk, int voxelIndex, int slot)
    {
        if ((uint)voxelIndex >= (uint)chunk.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(voxelIndex));

        if ((uint)slot >= NeighborDirectionCount)
            throw new ArgumentOutOfRangeException(nameof(slot), slot, "A direction slot must be from 0 to 5.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowColumnOutOfRange(int column)
    {
        throw new ArgumentOutOfRangeException(nameof(column), column, "The column is outside the chunk's columns.");
    }

    /// <summary>
    ///     Opens a writer that commits gas and temperature changes to this chunk.
    /// </summary>
    /// <param name="gasIdsNeedingChannels">
    ///     The gases that the commits add to voxels where the chunk has no channel for them. The call makes each
    ///     missing channel, in list order, at the end of the channel list. Give an empty span when each gas that you
    ///     write has a channel. The call accepts a gas ID that the registry does not know, because a restored
    ///     checkpoint can contain one. Its heat capacity is the configured default.
    /// </param>
    /// <returns>The writer. Call <see cref="AtmosChunkWriter.Complete" /> on it before the stage returns.</returns>
    /// <remarks>
    ///     <para>
    ///         A chunk has one writer at a time. All threads can open it, and workers can then share it (see
    ///         <see cref="AtmosChunkWriter" />). After the first writer of the chunk, BeginWrite allocates no memory.
    ///     </para>
    ///     <para>
    ///         List the gases in a fixed order. The channel order sets the summation order, and the summation order
    ///         sets the result bits.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A gas ID is negative.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The view is default or its tick has ended, or the chunk has an open writer.
    /// </exception>
    /// <example>
    ///     <code>
    ///     AtmosChunkWriter writer = chunk.BeginWrite([]);
    ///     writer.Apply(
    ///         0, chunk.ActiveAirIndices.Length, GasRows.Interleaved(deltas, chunk.ColumnCount, GasKey.Column),
    ///         energy);
    ///     writer.Complete();
    ///     </code>
    /// </example>
    public AtmosChunkWriter BeginWrite(ReadOnlySpan<int> gasIdsNeedingChannels)
    {
        return AtmosChunkWriter.Begin(OpenScope, _simulationIndex, _chunk!, null, gasIdsNeedingChannels);
    }

    /// <summary>
    ///     Returns the chunk position, or a placeholder when the view is no longer usable.
    /// </summary>
    public override string ToString()
    {
        if (_scope == null)
            return "AtmosSolverChunk (default)";

        return _scope.IsClosed
            ? "AtmosSolverChunk (expired)"
            : $"AtmosSolverChunk {_chunk!.GridPosition}";
    }
}

/// <summary>
///     The chunks one simulation had when the current tick began, in chunk grid order (X, then Y, then Z).
/// </summary>
/// <remarks>
///     <para>
///         The list is fixed for the tick, since chunks can't be registered or unregistered from a solver callback. The
///         order matches <see cref="AtmosSimulation.GetChunkHandles" />, which makes it a deterministic iteration order.
///     </para>
///     <para>
///         Like <see cref="AtmosSolverChunk" />, the list is only valid until its tick ends, never takes the
///         simulation's state lock, and throws <see cref="InvalidOperationException" /> when used after the tick or as
///         <see langword="default" />.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     foreach (AtmosSolverChunk chunk in context.Chunks(simulation))
///         chunk.Get(FireData.Exposure).Clear();
///     </code>
/// </example>
[PublicAPI]
public readonly struct AtmosSolverChunks : IReadOnlyList<AtmosSolverChunk>
{
    private readonly AtmosSolverTickScope? _scope;
    private readonly int _simulationIndex;

    internal AtmosSolverChunks(AtmosSolverTickScope scope, int simulationIndex)
    {
        _scope = scope;
        _simulationIndex = simulationIndex;
    }

    /// <summary>
    ///     Gets the simulation that owns these chunks.
    /// </summary>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    public AtmosSimulation Simulation
    {
        get
        {
            var scope = Scope;
            scope.ThrowIfClosed();
            return scope.Simulations[_simulationIndex];
        }
    }

    /// <summary>
    ///     Gets the number of chunks.
    /// </summary>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    public int Count => Context.Chunks.Length;

    /// <summary>
    ///     Gets the number of awake chunks in this simulation. A queued wake or sleep counts only when it runs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    public int AwakeCount => Context.AwakeCount;

    /// <summary>
    ///     Copies the <see cref="AtmosSolverChunk.GridIndex" /> of each awake chunk in ascending order.
    /// </summary>
    /// <param name="indices">Space for at least <see cref="AwakeCount" /> indices.</param>
    /// <returns>The number of indices written.</returns>
    /// <remarks>
    ///     Call again after <see cref="AtmosWorldSolverContext.RunQueuedWakes" /> to include those wakes.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="indices" /> is too short.</exception>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    public int CopyAwakeIndices(Span<int> indices)
    {
        ReadOnlySpan<int> awake = Context.AwakeIndices;
        if (!awake.TryCopyTo(indices))
            throw new ArgumentException("The span is shorter than the awake chunk count.", nameof(indices));

        return awake.Length;
    }

    /// <summary>
    ///     Gets the chunk at a position in grid order.
    /// </summary>
    /// <param name="index">The zero-based index, in [0, <see cref="Count" />).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index" /> is outside the list.</exception>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    public AtmosSolverChunk this[int index]
    {
        get
        {
            AtmosChunk[] chunks = Context.Chunks;
            if ((uint)index >= (uint)chunks.Length)
                throw new ArgumentOutOfRangeException(nameof(index));

            return new AtmosSolverChunk(_scope!, _simulationIndex, chunks[index]);
        }
    }

    /// <summary>
    ///     Writes grid indices in ascending order for sleeping chunks whose <see cref="AtmosSolverChunk.SleepStamp" />
    ///     differs from the stored stamp, and optionally for awake chunks.
    /// </summary>
    /// <param name="seen">
    ///     A chunk field whose first element holds the last stamp seen by the stage.
    ///     A chunk without storage reads zero.
    /// </param>
    /// <param name="indices">
    ///     Receives the indices, in [0, <see cref="Count" />). It must have space for each chunk.
    /// </param>
    /// <param name="includeAwake"><see langword="true" /> to also write each awake chunk.</param>
    /// <returns>The number of indices written.</returns>
    /// <remarks>
    ///     <para>
    ///         This call leaves the field unchanged. For a field of one integer, use
    ///         <see cref="AtmosSolverChunk.AcknowledgeSleepStamp" /> when the stage finishes work on a sleeping chunk.
    ///         For a longer field, store the stamp in its first element. Then call
    ///         <see cref="AtmosSolverChunk.MarkChanged" />.
    ///     </para>
    ///     <para>
    ///         Workers can read the same field during the query. Finish writes to the field and changes to the
    ///         chunks' sleep stamps before the query starts. A sparse query on the callback thread can use an index
    ///         for a field of one integer that does not clear on sleep, wake, or vacuum. This call does not allocate
    ///         chunk field storage.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="seen" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="seen" /> holds one element per voxel or has no element, or <paramref name="indices" /> is
    ///     shorter than <see cref="Count" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    /// <example>
    ///     <code>
    ///     int count = chunks.FindSleepStampChanged(Coverage.Fields.SleepStamp, indices, includeAwake: true);
    ///     foreach (int index in indices[..count])
    ///     {
    ///         AtmosSolverChunk chunk = chunks[index];
    ///         // ... cover the chunk ...
    ///         if (!chunk.IsAwake)
    ///             chunk.AcknowledgeSleepStamp(Coverage.Fields.SleepStamp);
    ///     }
    ///     </code>
    /// </example>
    public int FindSleepStampChanged(ChunkField<int> seen, Span<int> indices, bool includeAwake)
    {
        ArgumentNullException.ThrowIfNull(seen);
        if (seen.Length is not > 0)
            throw new ArgumentException("The field must hold a fixed number of elements, at least one.", nameof(seen));

        var context = Context;
        AtmosChunk[] chunks = context.Chunks;
        if (indices.Length < chunks.Length)
            throw new ArgumentException("The span is shorter than the chunk count.", nameof(indices));

        const int directScanLimit = 32;
        bool canIndex = chunks.Length > directScanLimit && Scope.IsSerialTickThread &&
                        seen.Length == 1 && !seen.ClearOnSleep && !seen.ClearOnWake && !seen.ClearOnVacuum;
        return context.Activity.FindSleepStampChanged(seen.Descriptor.Slot, indices, includeAwake, canIndex);
    }

    private AtmosSolverTickScope Scope => _scope ?? throw AtmosSolverTickScope.DefaultViewException();

    private AtmosSolverExecutionContext Context
    {
        get
        {
            var scope = Scope;
            scope.ThrowIfClosed();
            return scope.Contexts[_simulationIndex];
        }
    }

    /// <summary>
    ///     Looks up a chunk by handle.
    /// </summary>
    /// <param name="handle">The chunk's handle in <see cref="Simulation" />.</param>
    /// <param name="chunk">The chunk view when found; otherwise <see langword="default" />.</param>
    /// <returns><see langword="true" /> when the simulation has a chunk at the handle's position.</returns>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    public bool TryGet(AtmosChunkHandle handle, out AtmosSolverChunk chunk)
    {
        if (Context.TryGetChunk(handle.Position, out var found))
        {
            chunk = new AtmosSolverChunk(_scope!, _simulationIndex, found);
            return true;
        }

        chunk = default;
        return false;
    }

    /// <summary>
    ///     Returns an allocation-free enumerator over the chunks in grid order.
    /// </summary>
    /// <remarks>
    ///     This call examines the tick, and <see cref="Enumerator.MoveNext" /> does not examine it again. A tick cannot
    ///     end during its solver callback, so one test is sufficient for a loop on the list.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The list is default or its tick has ended.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Enumerator GetEnumerator()
    {
        return new Enumerator(Scope, _simulationIndex, Context.Chunks);
    }

    IEnumerator<AtmosSolverChunk> IEnumerable<AtmosSolverChunk>.GetEnumerator()
    {
        return GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    /// <summary>
    ///     Enumerates <see cref="AtmosSolverChunks" /> without allocating.
    /// </summary>
    public struct Enumerator : IEnumerator<AtmosSolverChunk>
    {
        private readonly AtmosSolverTickScope _scope;
        private readonly int _simulationIndex;
        private readonly AtmosChunk[] _chunks;

        // The length of _chunks, and zero for a default enumerator, so MoveNext has no null test.
        private readonly int _count;
        private int _index;

        internal Enumerator(AtmosSolverTickScope scope, int simulationIndex, AtmosChunk[] chunks)
        {
            _scope = scope;
            _simulationIndex = simulationIndex;
            _chunks = chunks;
            _count = chunks.Length;
            _index = -1;
        }

        /// <summary>
        ///     Gets the chunk at the enumerator's position.
        /// </summary>
        public readonly AtmosSolverChunk Current => new(_scope, _simulationIndex, _chunks[_index]);

        readonly object IEnumerator.Current => Current;

        /// <summary>
        ///     Advances to the next chunk.
        /// </summary>
        /// <returns>
        ///     <see langword="false" /> after the last chunk. A <see langword="default" /> enumerator has no chunks.
        /// </returns>
        /// <remarks>
        ///     The step does not examine the tick, because <see cref="AtmosSolverChunks.GetEnumerator" /> examined it.
        ///     Each view that <see cref="Current" /> returns examines the tick when you use it. Thus, a view from an
        ///     enumerator that you keep after its tick throws <see cref="InvalidOperationException" />.
        /// </remarks>
        public bool MoveNext()
        {
            return ++_index < _count;
        }

        /// <summary>
        ///     Moves back to before the first chunk.
        /// </summary>
        public void Reset()
        {
            _index = -1;
        }

        /// <inheritdoc />
        public readonly void Dispose()
        {
        }
    }
}

/// <summary>
///     The state of one world tick while it runs: what stages read, and what the solver chunk views belong to.
/// </summary>
/// <remarks>
///     The views hold raw chunk references taken from each kernel's execution context on the tick thread. Those
///     references are only safe while the tick holds every simulation's state lock and the chunk set is frozen, so
///     the world closes the scope before it releases either.
/// </remarks>
internal sealed class AtmosSolverTickScope
{
    /// <summary>
    ///     The bit of the pending set that shows that the stage queued the wake of a chunk.
    /// </summary>
    private const int QueuedWakes = 1;

    /// <summary>
    ///     The bit of the pending set that shows that a stage told a chunk to sleep.
    /// </summary>
    private const int SleepRequests = 2;

    // Tick index for each simulation slot index, or -1; lookups still compare the full id to reject stale generations.
    private readonly int[] _indexBySlot;
    private volatile bool _closed;

    // This field holds the QueuedWakes and SleepRequests bits. Writers and requests set them from all workers. The
    // tick thread clears them between stages.
    private int _pending;

    internal AtmosSolverTickScope(
        AtmosWorld world,
        AtmosSimulation[] simulations,
        IReadOnlyList<AtmosSimulation> publicSimulations,
        AtmosSolverExecutionContext[] contexts,
        AtmosConfigSnapshot config,
        long tick)
    {
        World = world;
        Config = config;
        Tick = tick;
        Simulations = simulations;
        PublicSimulations = publicSimulations;
        Contexts = contexts;

        int slotCount = 0;
        foreach (var simulation in simulations)
            slotCount = Math.Max(slotCount, simulation.Id.Index + 1);

        _indexBySlot = new int[slotCount];
        Array.Fill(_indexBySlot, -1);
        for (int index = 0; index < simulations.Length; index++)
            _indexBySlot[simulations[index].Id.Index] = index;
    }

    internal AtmosWorld World { get; }

    /// <summary>
    ///     Gets the configuration captured when the tick began.
    /// </summary>
    internal AtmosConfigSnapshot Config { get; }

    /// <summary>
    ///     Gets the one-based tick that this scope runs.
    /// </summary>
    internal long Tick { get; }

    internal AtmosSimulation[] Simulations { get; }

    internal IReadOnlyList<AtmosSimulation> PublicSimulations { get; }

    internal AtmosSolverExecutionContext[] Contexts { get; }

    internal bool IsClosed => _closed;

    /// <summary>
    ///     Gets the managed thread that runs the tick. The world creates the scope on that thread.
    /// </summary>
    internal int ThreadId { get; } = Environment.CurrentManagedThreadId;

    /// <summary>
    ///     Gets <see cref="AtmosParallel.PhaseDepth" /> of the tick thread when the tick began. A host can tick a world
    ///     from a phase item, so the depth can be above zero.
    /// </summary>
    internal int BasePhaseDepth { get; } = AtmosParallel.PhaseDepth;

    /// <summary>
    ///     Gets <see langword="true" /> if the caller is the tick thread and the tick opened no
    ///     <see cref="AtmosParallel.Run{TAction}" /> phase on it that is still open.
    /// </summary>
    internal bool IsSerialTickThread =>
        Environment.CurrentManagedThreadId == ThreadId && AtmosParallel.PhaseDepth == BasePhaseDepth;

    /// <summary>
    ///     Gets the interval of the running stage, in ticks.
    /// </summary>
    internal int Interval { get; private set; } = 1;

    /// <summary>
    ///     Gets the gas time the running stage advances, in seconds.
    /// </summary>
    internal float DeltaTime { get; private set; }

    /// <summary>
    ///     Gets the number of ticks after the last run of the stage that runs. The value is 0 until
    ///     <see cref="BeginStage" /> runs.
    /// </summary>
    internal long ElapsedTicks { get; private set; }

    /// <summary>
    ///     Gets <see cref="AtmosRandom.HashStageName" /> of the running stage's name.
    /// </summary>
    internal ulong StageNameHash { get; private set; }

    /// <summary>
    ///     Prepares this scope and each kernel context for the next stage of the tick.
    /// </summary>
    internal void BeginStage(int interval, long elapsedTicks, float deltaTime, ulong stageNameHash, string stageName)
    {
        Interval = interval;
        ElapsedTicks = elapsedTicks;
        DeltaTime = deltaTime;
        StageNameHash = stageNameHash;
        World.Solvers.RunningStageName = stageName;
        World.Solvers.StageCommits = default;
        foreach (var context in Contexts)
            context.BeginStage(elapsedTicks, deltaTime);
    }

    /// <summary>
    ///     Counts a writer that opened in the running stage.
    /// </summary>
    internal void WriterOpened()
    {
        Interlocked.Increment(ref World.Solvers.OpenWriters);
    }

    /// <summary>
    ///     Records a closed writer's totals and queues its chunk's wake if needed.
    /// </summary>
    /// <param name="owner">The simulation's index in the tick, or the page index for a mixture writer.</param>
    /// <param name="chunk">The writer's chunk.</param>
    /// <param name="totals">The writer's totals.</param>
    /// <param name="wake"><see langword="true" /> if the chunk must wake.</param>
    /// <param name="writtenAsleep">
    ///     <see langword="true" /> if the writer opened on a sleeping chunk and wrote a voxel without a cleared voxel
    ///     or a wake.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The wake waits for <see cref="RunQueuedWakes" /> on every thread.
    ///     </para>
    ///     <para>
    ///         A write to a chunk with a queued wake still counts as a write to a sleeping chunk. Another thread can
    ///         queue a wake at any time. Basing the stamp on the queue would make it depend on which worker finished
    ///         first. A stage that compares the stamp may rescan the chunk once more.
    ///     </para>
    /// </remarks>
    internal void WriterClosed(int owner, AtmosChunk chunk, in CommitCounts totals, bool wake, bool writtenAsleep)
    {
        var solvers = World.Solvers;
        Interlocked.Decrement(ref solvers.OpenWriters);
        CommitCounts.AddInterlocked(ref solvers.StageCommits, in totals);
        if (writtenAsleep && !chunk.IsAwake)
            chunk.StampWrittenAsleep();

        if (!wake)
            return;

        QueueWake(owner, chunk);
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a writer that closes wrote a sleeping chunk and did not wake it. Such a
    ///     write advances the sleep stamp of the chunk.
    /// </summary>
    /// <param name="openedAsleep"><see langword="true" /> if the chunk slept when the writer opened.</param>
    /// <param name="changed">
    ///     <see langword="true" /> if a gas commit changed a stored amount or temperature, which wakes the chunk.
    /// </param>
    /// <param name="totals">The writer's totals.</param>
    /// <remarks>
    ///     A cleared voxel counts one time in each of the two totals, so a writer that only cleared voxels does not
    ///     count. A stage that only clears voxels on a sleeping chunk thus does not change the stamp. As a result, a
    ///     stage that compares the stamp does not see the chunk again on its next run.
    /// </remarks>
    internal static bool IsWrittenAsleep(bool openedAsleep, bool changed, in CommitCounts totals)
    {
        return openedAsleep && !changed && totals.VoxelsWritten > totals.VoxelsVacuumed;
    }

    internal static ulong GridKey(int simulationIndex, AtmosChunk chunk)
    {
        return GridKey(simulationIndex, chunk.GridIndex);
    }

    internal static ulong GridKey(int simulationIndex, int index)
    {
        return ((ulong)simulationIndex << 32) | (uint)index;
    }

    /// <summary>
    ///     Cancels a sleep request on the chunk, and queues its wake for <see cref="RunQueuedWakes" /> when it sleeps.
    /// </summary>
    /// <remarks>
    ///     All threads queue, also a phase item or a <c>Parallel.For</c> item that runs on the tick thread. If such an
    ///     item woke the chunk at once, the item would see a different awake state with each worker count. The wake
    ///     would also rebuild the active-air list while a worker reads the chunk as a neighbour. The queue runs only
    ///     when the stage returns or asks for it, so a serial loop and a phase leave the same chunks awake.
    /// </remarks>
    internal void QueueWake(int simulationIndex, AtmosChunk chunk)
    {
        Volatile.Write(ref chunk.PendingSleep, 0);
        if (chunk.IsAwake || !chunk.Activity!.QueueWake(chunk.GridIndex, out int word))
            return;

        var wakes = World.Solvers.QueuedWakes;
        lock (wakes)
        {
            wakes.Add((simulationIndex, word));
            if (wakes.Count == 1)
                Interlocked.Or(ref _pending, QueuedWakes);
        }
    }

    /// <summary>
    ///     Cancels a sleep request on the chunk and wakes it now when it sleeps.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     The caller is not the tick thread, or the tick opened an <c>AtmosParallel.Run</c> phase on it.
    /// </exception>
    internal void Wake(AtmosChunk chunk)
    {
        if (!IsSerialTickThread)
        {
            throw new InvalidOperationException(
                "Wake a chunk now only on the solver callback thread, outside a parallel phase. Use QueueWake in a " +
                "parallel item.");
        }

        Volatile.Write(ref chunk.PendingSleep, 0);
        if (!chunk.IsAwake)
            chunk.Wake();
    }

    /// <summary>
    ///     Records that a stage told an awake chunk to sleep. <see cref="EndStageWrites" /> applies the request.
    /// </summary>
    /// <remarks>
    ///     Parallel workers can call it, each on its own chunks.
    /// </remarks>
    internal void RequestSleep(AtmosChunk chunk)
    {
        if (!chunk.IsAwake)
            return;

        Volatile.Write(ref chunk.PendingSleep, 1);
        if ((Volatile.Read(ref _pending) & SleepRequests) == 0)
            Interlocked.Or(ref _pending, SleepRequests);
    }

    /// <summary>
    ///     Runs the wakes that the stage queued, then the sleeps that the stage requested. Then it closes the writers
    ///     that the stage did not complete and returns the commit totals of the stage.
    /// </summary>
    /// <param name="leftOpen">The number of writers the stage did not complete.</param>
    /// <remarks>
    ///     The pipeline calls this method on the tick thread after each stage, also when the stage throws. This method
    ///     closes each writer that the stage did not complete, on a chunk or a mixture page, without its mark or wake.
    ///     Then the next stage can open it again.
    /// </remarks>
    internal CommitCounts EndStageWrites(out int leftOpen)
    {
        var solvers = World.Solvers;
        leftOpen = Volatile.Read(ref solvers.OpenWriters);
        if ((Volatile.Read(ref _pending) & (QueuedWakes | SleepRequests)) != 0)
        {
            RunQueuedWakes();
            ApplySleepRequests();
        }

        if (leftOpen != 0)
        {
            Volatile.Write(ref solvers.OpenWriters, 0);
            foreach (var context in Contexts)
            {
                foreach (var chunk in context.Chunks)
                    CloseLeftOpen(chunk);
            }

            var pool = World.GasMixtures;
            for (int index = 0; index < pool.PageCount; index++)
                CloseLeftOpen(pool.GetPage(index));
        }

        return solvers.StageCommits;
    }

    /// <summary>
    ///     Runs queued wakes in simulation tick order and chunk grid order.
    /// </summary>
    /// <remarks>
    ///     Call it on the tick thread, after each worker that can complete a writer returns.
    /// </remarks>
    internal void RunQueuedWakes()
    {
        if ((Volatile.Read(ref _pending) & QueuedWakes) == 0)
            return;

        var wakes = World.Solvers.QueuedWakes;
        lock (wakes)
        {
            try
            {
                foreach (int index in World.Solvers.OrderQueuedWakes())
                {
                    var (simulation, word) = wakes[index];
                    Contexts[simulation].Activity.RunWakeWord(word);
                }
            }
            finally
            {
                foreach (var (simulation, word) in wakes)
                    Contexts[simulation].Activity.ClearWakeWord(word);

                wakes.Clear();
                Interlocked.And(ref _pending, ~QueuedWakes);
            }
        }
    }

    /// <summary>
    ///     Applies sleep requests in simulation tick order and chunk grid order.
    /// </summary>
    private void ApplySleepRequests()
    {
        if ((Volatile.Read(ref _pending) & SleepRequests) == 0)
            return;

        Interlocked.And(ref _pending, ~SleepRequests);
        foreach (var context in Contexts)
        {
            foreach (var chunk in context.Chunks)
            {
                if (chunk.PendingSleep == 0)
                    continue;

                chunk.PendingSleep = 0;
                chunk.Sleep();
            }
        }
    }

    private void CloseLeftOpen(AtmosChunk chunk)
    {
        var commit = chunk.OpenWriter;
        if (commit == null)
            return;

        commit.Close();
        chunk.OpenWriter = null;
        World.CommitPool.Return(commit);
    }

    internal static InvalidOperationException DefaultViewException()
    {
        return new InvalidOperationException(
            "This solver view is uninitialized. Obtain views from AtmosWorldSolverContext.Chunks, TryGetChunk, or GasMixtures.");
    }

    internal void Close()
    {
        _closed = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ThrowIfClosed()
    {
        if (_closed)
            ThrowClosed();
    }

    // Out of line, so each view member that examines the scope inlines the test.
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowClosed()
    {
        throw new InvalidOperationException(
            "This solver view belongs to a tick that has ended. Request a new view from the solver context " +
            "on each callback, or use AtmosSimulation.TryGetChunkField outside a tick.");
    }

    // The id of a simulation does not change, so the reference test also covers the id test of the overload below.
    internal int IndexOf(AtmosSimulation simulation)
    {
        int slot = simulation.Id.Index;
        if ((uint)slot >= (uint)_indexBySlot.Length)
            return -1;

        int index = _indexBySlot[slot];
        return index >= 0 && ReferenceEquals(Simulations[index], simulation) ? index : -1;
    }

    internal int IndexOf(AtmosSimulationId id)
    {
        if ((uint)id.Index >= (uint)_indexBySlot.Length)
            return -1;

        int index = _indexBySlot[id.Index];
        return index >= 0 && Simulations[index].Id == id ? index : -1;
    }
}