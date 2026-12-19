using System.Collections.Concurrent;
using System.Diagnostics;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.CoreSim;

internal sealed partial class AtmosKernel
{
    private readonly Int3 _dimensions;
    [NumosIgnore]
    private Action<AtmosOperation>? _externalOperationSink;
    [NumosIgnore]
    private bool _isApplyingOperation;

    private bool ShouldRecord =>
        _externalOperationSink != null &&
        !_isTickExecuting &&
        !_isApplyingOperation;

    /// <summary>
    ///     The voxel dimensions every chunk of this grid has.
    /// </summary>
    [NumosSerialize]
    public Int3 Dimensions => _dimensions;

    /// <summary>
    ///     Gets whether the world skips this grid when it runs the solvers.
    /// </summary>
    [NumosSerialize]
    public bool IsSuspended { get; internal set; }

    /// <summary>
    ///     Every chunk's continuation data, in lexicographic chunk-position order.
    /// </summary>
    [NumosSerialize("Chunks")]
    public AtmosChunk[] CheckpointChunks => OrderedChunks();

    private void RecordOperation(AtmosOperation operation)
    {
        _externalOperationSink!(operation);
    }

    /// <summary>
    ///     Sets the callback that receives each external operation. A <see langword="null" /> sink stops the recording.
    /// </summary>
    internal void SetExternalOperationSink(Action<AtmosOperation>? sink)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("change the external operation recorder");
            _externalOperationSink = sink;
        }
    }

    private void RecordVoxelMixture(AtmosChunk chunk, ushort index)
    {
        if (ShouldRecord)
            RecordOperation(new SetVoxelMixtureOperation(chunk, index));
    }

    internal AtmosSimulationCheckpoint CaptureCheckpoint()
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("capture a checkpoint during a tick");
            return AtmosSimulationCheckpoint.Capture(this);
        }
    }

    /// <summary>
    ///     Restores the grid's chunks and suspension state at the owning world's tick.
    /// </summary>
    /// <param name="checkpoint">Grid state to install.</param>
    /// <param name="tickCount">The world's completed-tick count once the restore finishes.</param>
    /// <remarks>
    ///     Configuration and solver enablement belong to the world, which applies its own before or after this call.
    ///     Transient solver data is discarded either way. A failure before the swap leaves the grid as it was.
    /// </remarks>
    internal void RestoreCheckpoint(AtmosSimulationCheckpoint checkpoint, long tickCount)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("restore a checkpoint during a tick");
            ValidateCheckpoint(checkpoint, _dimensions);
            InstallPreparedCheckpoint(PrepareCheckpoint(checkpoint), tickCount);
        }
    }

    /// <summary>
    ///     Checks that a checkpoint can be installed in a simulation whose chunks have <paramref name="dimensions" />,
    ///     without needing a live kernel.
    /// </summary>
    /// <remarks>
    ///     The format and compatibility versions need no check here. A checkpoint always holds the current ones,
    ///     because <see cref="AtmosSimulationCheckpoint" /> rejects any other while decoding.
    /// </remarks>
    internal static void ValidateCheckpoint(AtmosSimulationCheckpoint checkpoint, Int3 dimensions)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (checkpoint.Dimensions != dimensions ||
            dimensions.X <= 0 ||
            dimensions.Y <= 0 ||
            dimensions.Z <= 0 ||
            (long)dimensions.X * dimensions.Y * dimensions.Z > AtmosChunkConstants.MaximumVoxelCount)
        {
            throw new ArgumentException(
                "The checkpoint dimensions are incompatible with this simulation.",
                nameof(checkpoint));
        }

        var positions = new HashSet<Int3>();
        foreach (var chunk in checkpoint.Chunks)
        {
            if (chunk.Dimensions != dimensions || !positions.Add(chunk.Position))
                throw new ArgumentException("The checkpoint contains incompatible or duplicate chunks.", nameof(checkpoint));
        }
    }

    /// <summary>
    ///     Materializes a validated checkpoint's chunks without touching any kernel.
    /// </summary>
    /// <param name="checkpoint">Grid state that already passed <see cref="ValidateCheckpoint" />.</param>
    /// <returns>
    ///     The chunks, ready for <see cref="InstallPreparedCheckpoint" />. Call <see cref="PreparedCheckpoint.Release" />
    ///     if they are never installed.
    /// </returns>
    /// <remarks>
    ///     A world restore prepares every grid first, so an allocation failure leaves the world as it was.
    /// </remarks>
    internal static PreparedCheckpoint PrepareCheckpoint(AtmosSimulationCheckpoint checkpoint)
    {
        var replacement = new ConcurrentDictionary<Int3, AtmosChunk>();
        try
        {
            int denseId = 0;
            foreach (var chunk in checkpoint.Chunks)
            {
                var materialized = chunk.Materialize();
                // This bypasses RegisterChunk, which normally assigns DenseId, so it must be assigned here too.
                materialized.DenseId = denseId++;
                replacement[chunk.Position] = materialized;
            }
        }
        catch
        {
            foreach (var chunk in replacement.Values)
                chunk.Release();

            throw;
        }

        return new PreparedCheckpoint(checkpoint, replacement);
    }

    /// <summary>
    ///     Installs the prepared chunks and suspension state at the owning world's tick.
    /// </summary>
    /// <param name="prepared">Chunks from <see cref="PrepareCheckpoint" /> for a checkpoint of this kernel's dimensions.</param>
    /// <param name="tickCount">The world's completed-tick count once the restore finishes.</param>
    /// <remarks>
    ///     The kernel takes ownership of the prepared chunks. Call <see cref="SetAtmosConfig" /> first, because the
    ///     swap captures the configuration for the next tick and gives each chunk its gas volume inputs.
    /// </remarks>
    internal void InstallPreparedCheckpoint(PreparedCheckpoint prepared, long tickCount)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("restore a checkpoint during a tick");
            Debug.Assert(prepared.Source.Dimensions == _dimensions);

            var replacement = prepared.TakeChunks();
            ConcurrentDictionary<Int3, AtmosChunk> previous = _chunkMap;
            _chunkMap = replacement;
            // The next DenseId starts at the restored chunk count, so lookup tables indexed by DenseId stay small after
            // many restores.
            // Ids are reassigned densely as 0..replacement.Count in PrepareCheckpoint, so none are free.
            _nextChunkDenseId = replacement.Count;
            _freeChunkDenseIds.Clear();
            CurrentTickConfig.Capture(_config);
            ClearSolverData();
            IsSuspended = prepared.Source.IsSuspended;
            TickCount = tickCount;
            _chunkCollectionRevision++;
            foreach (var chunk in replacement.Values)
            {
                chunk.LifecycleClock = LifecycleClock;
                SetGasVolumeInputs(chunk, _config);
            }

            LifecycleClock.Advance();
            foreach (var chunk in previous.Values)
            {
                chunk.Release();
                chunk.LifecycleClock = null;
            }
        }
    }

    internal void ApplyRecordedOperation(AtmosOperation operation)
    {
        _isApplyingOperation = true;
        try
        {
            operation.Apply(this);
        }
        finally
        {
            _isApplyingOperation = false;
        }
    }

    internal void Apply(CreateChunkOperation op)
    {
        CreateAndRegisterChunk(op.Position, _dimensions.X, _dimensions.Y, _dimensions.Z);
    }

    internal void Apply(RemoveChunkOperation op)
    {
        UnregisterChunk(op.Position);
    }

    internal void Apply(SetChunkClassificationOperation op)
    {
        SetChunkClassification(op.Position, op.Classification, op.Displacement);
    }

    internal void Apply(SetChunkBoundaryClassificationOperation op)
    {
        SetChunkBoundaryClassification(op.Position, op.Classification, op.Displacement);
    }

    internal void Apply(SetVoxelClassificationOperation op)
    {
        SetVoxelClassification(op.Position, op.LocalVoxelIndex, op.Classification, op.Displacement);
    }

    internal void Apply(SetVoxelSetClassificationOperation op)
    {
        SetVoxelSetClassification(op.Voxels, op.Classification, op.Displacement);
    }

    internal void Apply(SetVoxelBlockedFacesOperation op)
    {
        SetVoxelBlockedFaces(op.Position, op.LocalVoxelIndex, op.Faces);
    }

    internal void Apply(SetVoxelPermeabilityOperation op)
    {
        SetVoxelPermeability(op.Position, op.LocalVoxelIndex, op.Permeability);
    }

    internal void Apply(SetVoxelOccupiedVolumeOperation op)
    {
        SetVoxelHostOccupiedVolume(op.Position, op.LocalVoxelIndex, op.HostOccupiedVolume, op.Mode);
    }

    internal void Apply(MoveVoxelOccupiedVolumeOperation op)
    {
        MoveVoxelOccupiedVolume(op.FromPosition, op.FromVoxel, op.ToPosition, op.ToVoxel, op.Volume);
    }

    internal void Apply(SetVoxelTemperatureOperation op)
    {
        SetVoxelTemperature(op.Position, op.LocalVoxelIndex, op.Temperature);
    }

    internal void Apply(AddGasToVoxelOperation op)
    {
        AddGasToVoxel(op.Position, op.LocalVoxelIndex, op.GasId, op.Moles, op.Temperature);
    }

    internal void Apply(VentGasToVoxelOperation op)
    {
        VentGasToVoxel(op.Position, op.LocalVoxelIndex, op.GasId, op.Moles, op.Temperature);
    }

    internal void Apply(WakeChunkOperation op)
    {
        WakeChunk(op.Position);
    }

    internal void Apply(SleepChunkOperation op)
    {
        SleepChunk(op.Position);
    }

    internal void Apply(EditVoxelBoxOperation op)
    {
        EditVoxelBox(op);
    }

    internal void Apply(WriteChunkFieldOperation op)
    {
        WriteChunkField(op);
    }

    internal void Apply(FillChunkFieldBoxOperation op)
    {
        FillChunkFieldBox(op);
    }

    /// <remarks>
    ///     The operation has no chunk fields. A recorded voxel without gas resets its vacuum-cleared fields, as
    ///     <see cref="GasMixtureCells.ClearIfEmpty" /> does after a live mixture write.
    /// </remarks>
    internal void Apply(SetVoxelMixtureOperation op)
    {
        var chunk = GetChunk(op.Position);
        ValidateVoxelIndex(chunk, op.LocalVoxelIndex);
        chunk.WakeForStateWrite();
        foreach (var gas in op.Gases)
            chunk.ActiveGases[chunk.GetOrCreateGasChannel(gas.GasId)].Moles[op.LocalVoxelIndex] = gas.Moles;

        chunk.Temperature[op.LocalVoxelIndex] = op.Temperature;
        chunk.TotalPressure[op.LocalVoxelIndex] = op.Pressure;
        chunk.TotalHeatCapacity[op.LocalVoxelIndex] = op.HeatCapacity;
        chunk.IsVacuum[op.LocalVoxelIndex] = op.Pressure <= 0f;
        if (!GasMixtureCells.HoldsGas(chunk, op.LocalVoxelIndex))
            chunk.ClearVacuumFields(op.LocalVoxelIndex);

        chunk.MarkChanged();
    }

    private AtmosChunk[] OrderedChunks()
    {
        // Every add, remove and restore bumps the revision, so the cached order is valid while it matches. The array is
        // shared between ticks, so callers must not write to it.
        long revision = _chunkCollectionRevision;
        var cached = _orderedChunks;
        if (cached != null && cached.Revision == revision)
            return cached.Chunks;

        // Positions are the map's keys, so this order is total and doesn't depend on sort stability.
        AtmosChunk[] chunks = _chunkMap.Values.ToArray();
        Array.Sort(
            chunks,
            static (first, second) => Int3.CompareXYZ(first.GridPosition, second.GridPosition));

        _orderedChunks = new OrderedChunkCache(revision, chunks);
        return chunks;
    }

    /// <summary>
    ///     A checkpoint's chunks, materialized and not yet owned by any kernel.
    /// </summary>
    internal sealed class PreparedCheckpoint
    {
        private ConcurrentDictionary<Int3, AtmosChunk>? _chunks;

        internal PreparedCheckpoint(AtmosSimulationCheckpoint source, ConcurrentDictionary<Int3, AtmosChunk> chunks)
        {
            Source = source;
            _chunks = chunks;
        }

        /// <summary>
        ///     The checkpoint the chunks came from.
        /// </summary>
        internal AtmosSimulationCheckpoint Source { get; }

        /// <summary>
        ///     Hands the chunks to the installing kernel.
        /// </summary>
        /// <exception cref="InvalidOperationException">The chunks were already installed or released.</exception>
        internal ConcurrentDictionary<Int3, AtmosChunk> TakeChunks()
        {
            var chunks = _chunks ?? throw new InvalidOperationException("The prepared checkpoint was already used.");
            _chunks = null;
            return chunks;
        }

        /// <summary>
        ///     Releases the chunks of a checkpoint that was never installed. Does nothing after installation.
        /// </summary>
        internal void Release()
        {
            var chunks = _chunks;
            _chunks = null;
            if (chunks == null)
                return;

            foreach (var chunk in chunks.Values)
                chunk.Release();
        }
    }
}