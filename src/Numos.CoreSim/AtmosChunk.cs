using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JetBrains.Annotations;
using Magnitudo;
using Numos.Collections;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     Represents the simulation state for a fixed-size voxel chunk.
/// </summary>
/// <remarks>
///     <para>
///         Chunk-owned per-voxel data supports both flat-index and <see cref="Int3" /> coordinate access.
///         Use <see cref="GetIndex(Int3)" /> and <see cref="GetXyzInt3(ushort)" /> when converting indices
///         for scalar-indexed storage such as gas channels.
///     </para>
///     <para>
///         All data without <see cref="NumosSerializeAttribute" /> is derived data, scratch data, or data that a marked
///         adapter property such as <see cref="GasChannelCheckpoints" /> saves. Restore must make this data again from
///         the marked members.
///     </para>
/// </remarks>
internal class AtmosChunk
{
    private static long _nextGeneration;
    private readonly Lock _fieldGate = new();

    /// <summary>
    ///     Number of valid entries at the beginning of <see cref="ActiveAirIndices" />.
    /// </summary>
    public int ActiveAirCount;

    /// <summary>
    ///     Flat indices of gas-bearing voxels in this chunk while it is awake.
    /// </summary>
    /// <remarks>
    ///     Only the first <see cref="ActiveAirCount" /> entries are valid, and only those are checkpointed, which
    ///     preserves inactive topology exactly. Rebuild this list with <see cref="RebuildActiveAirIndices" /> after
    ///     changing <see cref="VoxelRoomMap" />.
    /// </remarks>
    [NumosSerialize(Count = nameof(ActiveAirCount))]
    public ushort[] ActiveAirIndices;

    /// <summary>
    ///     Number of valid gas channels at the beginning of <see cref="ActiveGases" />.
    /// </summary>
    [NumosIgnore]
    public int ActiveGasCount;

    /// <summary>
    ///     Gas channels currently present in this chunk.
    /// </summary>
    /// <remarks>
    ///     Only the first <see cref="ActiveGasCount" /> entries are valid. Each valid channel contains
    ///     one moles value for every voxel in the chunk.
    /// </remarks>
    [NumosIgnore]
    public GasChannel[] ActiveGases;

    /// <summary>
    ///     Increases on each write of <see cref="VoxelRoomMap" /> or of the face data in this class, and at the end of
    ///     each <see cref="RebuildActiveAirIndices" />. Solvers that calculate geometry from the room map and the
    ///     active-air list compare it to know when to build the geometry again.
    /// </summary>
    /// <remarks>
    ///     The counter only increases, so if two reads give the same value, the room map did not change between them.
    ///     A chunk from a checkpoint restore is a new object, so cached geometry must also compare the chunk reference
    ///     and its generation.
    /// </remarks>
    [NumosIgnore]
    internal long AirTopologyVersion;

    /// <summary>
    ///     The blocked faces of each voxel, indexed like <see cref="VoxelRoomMap" />.
    /// </summary>
    [NumosSerialize("BlockedFaces")]
    public FlatArray<VoxelFaces> BlockedFaces;

    /// <summary>
    ///     The chunk's index for solver lookup tables in this simulation.
    /// </summary>
    /// <remarks>
    ///     Each registered chunk in this simulation has a different ID. Numos can use the ID again when it removes
    ///     a chunk. Your solver must use a lookup table for this simulation. You must make sure that the chunk owns its
    ///     slot before you use the data there.
    /// </remarks>
    [NumosIgnore]
    public int DenseId;

    // Sorting the grid assigns both fields. A collection change clears Activity until the next sort.
    [NumosIgnore]
    internal int GridIndex;
    [NumosIgnore]
    internal ChunkActivity? Activity;

    /// <summary>
    ///     The number of voxels along the z-axis.
    /// </summary>
    [NumosIgnore]
    public int Depth;

    /// <summary>
    ///     The volume of each voxel that gas fills, in cubic metres (m³), indexed like <see cref="VoxelRoomMap" />:
    ///     <c>max(V − host − stage, floor)</c>, with the voxel volume <c>V</c> and the floor that
    ///     <see cref="SetGasVolumeInputs" /> gives.
    /// </summary>
    /// <remarks>
    ///     The values are current only while <see cref="HasOccupiedVolume" /> is <see langword="true" />. The chunk
    ///     allocates the array the first time that turns on and keeps it after that.
    /// </remarks>
    [NumosIgnore]
    public CubicMetre[]? GasVolumes;

    /// <summary>
    ///     The position of this chunk in the chunk grid. Each coordinate counts whole chunks.
    /// </summary>
    [NumosSerialize("Position")]
    public Int3 GridPosition;

    /// <summary>
    ///     The number of voxels along the y-axis.
    /// </summary>
    [NumosIgnore]
    public int Height;

    /// <summary>
    ///     The volume of each voxel that the host takes from the gas, in cubic metres (m³), indexed like
    ///     <see cref="VoxelRoomMap" />. The default is 0.
    /// </summary>
    [ElementQuantity("volume")]
    [NumosSerialize("HostOccupiedVolume")]
    public FlatArray<CubicMetre> HostOccupiedVolume;

    /// <summary>
    ///     <see langword="true" /> if stages can select the chunk for work on awake chunks. Stages can select a
    ///     sleeping chunk for other work, such as vacuum cleanup after its <see cref="SleepStamp" /> changes.
    /// </summary>
    [NumosSerialize]
    public bool IsAwake;

    /// <summary>
    ///     Whether each voxel currently represents vacuum.
    /// </summary>
    /// <remarks>
    ///     Each pressure refresh and solver commit sets it for a voxel without gas and clears it for a voxel with gas,
    ///     and <see cref="SetVoxelToVacuum" /> sets it. Consumers must use this flag, and not the temperature of a
    ///     vacuum voxel, to find vacuum.
    /// </remarks>
    [NumosIgnore]
    public FlatArray<bool> IsVacuum;

    /// <summary>
    ///     The world clock that increases when <see cref="SleepStamp" /> increases, or <see langword="null" /> when no
    ///     kernel owns the chunk.
    /// </summary>
    /// <remarks>
    ///     The kernel that owns the chunk sets it when it registers or restores the chunk, and clears it when it
    ///     unregisters the chunk. Mixture pages do not sleep and have no clock.
    /// </remarks>
    [NumosIgnore]
    internal ChunkLifecycleClock? LifecycleClock;

    /// <summary>
    ///     The number of voxels with a non-zero <see cref="HostOccupiedVolume" /> or <see cref="StageOccupiedVolume" />.
    ///     A voxel with the two counts one time.
    /// </summary>
    /// <remarks>
    ///     <see cref="SetHostOccupiedVolume" />, <see cref="SetStageOccupiedVolume" />, the classification setters,
    ///     <see cref="Initialize" /> and a checkpoint restore keep it correct. A reader checks
    ///     <see cref="HasOccupiedVolume" /> before it reads the occupied volumes, so it does not do that work for a chunk
    ///     whose voxels all hold the full voxel volume of gas.
    /// </remarks>
    [NumosIgnore]
    public int OccupiedVoxelCount;

    /// <summary>
    ///     The state of the chunk's open writer, or <see langword="null" />. A writer sets it with an interlocked
    ///     compare-exchange when it opens, so a second writer cannot open on the chunk.
    /// </summary>
    [NumosIgnore]
    internal ChunkCommit? OpenWriter;

    /// <summary>
    ///     A value that is not zero when a stage tells this chunk to sleep. The tick thread puts the chunk to sleep
    ///     after the stage returns.
    /// </summary>
    [NumosIgnore]
    internal int PendingSleep;

    /// <summary>
    ///     The permeability of each voxel, indexed like <see cref="VoxelRoomMap" />.
    ///     <see cref="VoxelPermeability.IsValid" /> returns true for each value, and the default is
    ///     <see cref="VoxelPermeability.Open" />.
    /// </summary>
    [NumosSerialize("Permeability")]
    public FlatArray<float> Permeability;

    /// <summary>
    ///     The ideal-gas pressure coefficient <c>R/V_i</c> of each voxel, in Pa/(mol·K), from <see cref="GasVolumes" />.
    /// </summary>
    /// <remarks>
    ///     Like <see cref="GasVolumes" />, the values are current only while <see cref="HasOccupiedVolume" /> is
    ///     <see langword="true" />. A voxel without occupied volume holds the bits of
    ///     <see cref="AtmosConfigSnapshot.PressurePerMoleKelvin" />.
    /// </remarks>
    [NumosIgnore]
    public PascalPerMoleKelvin[]? PressurePerMoleKelvin;

    /// <summary>
    ///     The number of voxels with one or more blocked faces or a permeability less than
    ///     <see cref="VoxelPermeability.Open" />. A voxel with the two counts one time.
    /// </summary>
    /// <remarks>
    ///     <see cref="SetBlockedFaces" />, <see cref="SetPermeability" />, the classification setters,
    ///     <see cref="Initialize" /> and a checkpoint restore keep it correct. A stage reads
    ///     <see cref="HasRestrictedFaces" /> before it reads face data, so the stage does not do that work for an open
    ///     chunk.
    /// </remarks>
    [NumosIgnore]
    public int RestrictedVoxelCount;

    /// <summary>
    ///     Increases to the next even value each time <see cref="Sleep" /> puts this awake chunk to sleep. Increases to
    ///     the next odd value each time <see cref="StampWrittenAsleep" /> records a write after which the chunk stays
    ///     asleep.
    /// </summary>
    /// <remarks>
    ///     A stage that must see a sleeping chunk again after one of these changes keeps the stamp that it read last.
    ///     It compares that stamp with the current stamp. An odd stamp shows that a write changed the chunk after the
    ///     chunk last went to sleep. Only Initialize sets the stamp to zero. The stamp can overflow, and an overflow
    ///     keeps its parity, so compare it only for equality.
    /// </remarks>
    [NumosSerialize]
    public int SleepStamp;

    /// <summary>
    ///     The volume of each voxel that stages take from the gas, in cubic metres (m³), indexed like
    ///     <see cref="VoxelRoomMap" />. The default is 0.
    /// </summary>
    [ElementQuantity("volume")]
    [NumosSerialize("StageOccupiedVolume")]
    public FlatArray<CubicMetre> StageOccupiedVolume;


    /// <summary>
    ///     Temperature for each voxel, in kelvins (K), indexed by flat voxel index or local coordinate.
    /// </summary>
    [ElementQuantity("temperature")]
    [NumosSerialize("Temperatures")]
    public FlatArray<Kelvin> Temperature;

    /// <summary>
    ///     Cached total heat capacity for each voxel, in joules per kelvin (J/K).
    /// </summary>
    /// <remarks>
    ///     For each air voxel, the value is the sum of <c>moles × effective molar heat capacity</c> for its gases.
    ///     The commit loops and host writes update this cache as they update <see cref="TotalPressure" />. The value
    ///     for a solid or void voxel is 0.
    /// </remarks>
    [ElementQuantity("heatCapacity")]
    [NumosSerialize("HeatCapacities")]
    public FlatArray<JoulePerKelvin> TotalHeatCapacity;

    /// <summary>
    ///     Cached pressure for each voxel, in pascals (Pa), indexed by flat voxel index or local coordinate.
    /// </summary>
    /// <remarks>
    ///     The commit loops and host writes keep each value up to date when they change the gas of the voxel, so no
    ///     stage calculates it again.
    /// </remarks>
    [ElementQuantity("pressure")]
    [NumosSerialize("Pressures")]
    public FlatArray<Pascal> TotalPressure;

    /// <summary>
    ///     Total number of voxels in this chunk, equal to <c>Width * Height * Depth</c>.
    /// </summary>
    [NumosIgnore]
    public int VoxelCount;

    /// <summary>
    ///     Room classification for each voxel, indexed by flat voxel index or local coordinate.
    /// </summary>
    /// <remarks>
    ///     Positive IDs identify rooms. The reserved values
    ///     <see cref="VoxelClassification.RoomUnassigned" />, <see cref="VoxelClassification.RoomVoid" />, and
    ///     <see cref="VoxelClassification.RoomSolid" />
    ///     identify unassigned, void, and solid voxels respectively.
    /// </remarks>
    /// <seealso cref="VoxelClassification.RoomSolid" />
    /// <seealso cref="VoxelClassification.RoomVoid" />
    /// <seealso cref="VoxelClassification.RoomUnassigned" />
    [NumosSerialize("Classifications")]
    public FlatArray<int> VoxelRoomMap;

    /// <summary>
    ///     The number of voxels along the x-axis.
    /// </summary>
    [NumosIgnore]
    public int Width;
    [NumosIgnore]
    private int _capturedFieldCount;

    // Indexed by ChunkFieldDescriptor.Slot. Readers load the array without a lock; writers hold _fieldGate and
    // publish a grown copy instead of resizing in place.
    [NumosIgnore]
    private SolverArrayStorage?[]? _fields;

    // Zero means absent. Store column + 1 so a new array needs no fill. Limit its length to the channel
    // capacity because a chunk can hold just one gas with a large ID.
    [NumosIgnore]
    private int[] _gasColumns = [];
    [NumosIgnore]
    private Dictionary<int, int>? _sparseGasColumns;

    [NumosIgnore]
    private long _generation;
    [NumosIgnore]
    private CubicMetre _minimumGasVolume =
        AtmosConfigDefaults.VoxelVolume * AtmosConfigDefaults.MinimumGasVolumeFraction;
    [NumosIgnore]
    private long _revision;

    // The rollback storages of _fields in ordinal key order, which a capture reads in sequence. The first capture after
    // the set changes builds it. Writers hold _fieldGate and set it to null when they add or replace a rollback field.
    [NumosIgnore]
    private SolverArrayStorage[]? _rollbackFields;

    // The kernel sets the two inputs from its configuration. A pool page keeps the defaults and never has occupied
    // volume.
    [NumosIgnore]
    private CubicMetre _voxelVolume = AtmosConfigDefaults.VoxelVolume;

    /// <summary>
    ///     Creates a chunk with the specified dimensions.
    /// </summary>
    /// <param name="width">The number of voxels along the x axis.</param>
    /// <param name="height">The number of voxels along the y axis.</param>
    /// <param name="depth">The number of voxels along the z axis.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A dimension is non-positive or the combined voxel count exceeds
    ///     <see cref="AtmosChunkConstants.MaximumVoxelCount" />.
    /// </exception>
    public AtmosChunk(
        int width = AtmosChunkConstants.DefaultWidth,
        int height = AtmosChunkConstants.DefaultHeight,
        int depth = AtmosChunkConstants.DefaultDepth)
    {
        int voxelCount = GetValidatedVoxelCount(width, height, depth);
        Width = width;
        Height = height;
        Depth = depth;
        VoxelCount = voxelCount;
        EnsureInitialized();
        IsVacuum.Fill(true);
    }

    internal bool HasCapturedSolverArrays => Volatile.Read(ref _capturedFieldCount) > 0;

    /// <summary>
    ///     Gets <see langword="true" /> if one or more voxels of the chunk have a face that is not fully open.
    /// </summary>
    public bool HasRestrictedFaces => RestrictedVoxelCount > 0;

    /// <summary>
    ///     Gets <see langword="true" /> if one or more voxels of the chunk have a non-zero occupied volume.
    /// </summary>
    public bool HasOccupiedVolume => OccupiedVoxelCount > 0;

    /// <summary>
    ///     Identity and revision used by conditional snapshot consumers.
    /// </summary>
    /// <remarks>
    ///     The read is atomic, so a worker can read it while a different worker marks the chunk changed.
    /// </remarks>
    public AtmosChunkVersion Version => new(_generation, Volatile.Read(ref _revision));

    /// <summary>
    ///     The number of voxels along each axis.
    /// </summary>
    /// <remarks>A checkpoint restore requires a chunk with the same dimensions.</remarks>
    [NumosSerialize]
    public Int3 Dimensions => new(Width, Height, Depth);

    /// <summary>
    ///     Gas channels in solver reduction order, including channels whose moles are all zero.
    /// </summary>
    /// <remarks>
    ///     The checkpoint keeps channel order because it can change floating-point results. For each active channel,
    ///     the getter saves the gas ID and copies the mole quantities from pooled storage. The setter releases all
    ///     channels and makes them in the given order.
    /// </remarks>
    [NumosSerialize("Gases")]
    public IReadOnlyList<AtmosGasChannelCheckpoint> GasChannelCheckpoints
    {
        get
        {
            var gases = new AtmosGasChannelCheckpoint[ActiveGasCount];
            for (int gas = 0; gas < gases.Length; gas++)
                gases[gas] = new AtmosGasChannelCheckpoint(ActiveGases[gas], VoxelCount);

            return gases;
        }
        set
        {
            ResetGasChannels();
            foreach (var gas in value)
            {
                int channel = GetOrCreateGasChannel(gas.GasId);
                StateArray.CopyTo(gas.Moles, ActiveGases[channel].Moles.AsSpan(0, VoxelCount));
            }
        }
    }

    /// <summary>
    ///     Rollback <c>ChunkField&lt;T&gt;</c> arrays in ordinal key order, detached from live chunk storage.
    /// </summary>
    /// <remarks>
    ///     Transient fields are left out. Assigning drops every field, transient ones included, and recreates the
    ///     given arrays. Reacquire them through the same <c>ChunkField&lt;T&gt;</c>. Its key, element type, and length
    ///     must match.
    /// </remarks>
    [NumosSerialize(Codec = typeof(SolverArraysCodec))]
    public IReadOnlyList<AtmosSolverArraySnapshot> SolverArrays
    {
        get
        {
            AtmosSolverArraySnapshot[] captured = CaptureSolverArrays();
            return captured.Length == 0
                ? StateArray<AtmosSolverArraySnapshot>.Empty
                : new StateArray<AtmosSolverArraySnapshot>(captured);
        }
        set => RestoreSolverArrays(value);
    }

    /// <summary>
    ///     Allocates any per-voxel array that is missing or sized for different dimensions.
    /// </summary>
    /// <remarks>
    ///     Existing arrays are reused when they already have the required length. This method does not
    ///     clear existing values or reset active counts. Use <see cref="Initialize" /> to reset the chunk.
    /// </remarks>
    [MemberNotNull(nameof(ActiveAirIndices), nameof(ActiveGases))]
    [PublicAPI]
    public void EnsureInitialized()
    {
        var dimensions = Dimensions;
        EnsureInitialized(ref VoxelRoomMap, dimensions);
        EnsureInitialized(ref BlockedFaces, dimensions);
        if (!Permeability.IsInitialized || Permeability.Length != VoxelCount)
        {
            Permeability = new FlatArray<float>(new float[VoxelCount], dimensions);
            Permeability.Fill(VoxelPermeability.Open);
        }
        else if (Permeability.Dimensions != dimensions)
        {
            Permeability = Permeability.Reshape(dimensions);
        }

        EnsureInitialized(ref HostOccupiedVolume, dimensions);
        EnsureInitialized(ref StageOccupiedVolume, dimensions);

        if (ActiveAirIndices == null || ActiveAirIndices.Length != VoxelCount)
            ActiveAirIndices = new ushort[VoxelCount];

        EnsureInitialized(ref TotalPressure, dimensions);
        EnsureInitialized(ref TotalHeatCapacity, dimensions);
        EnsureInitialized(ref Temperature, dimensions);
        EnsureInitialized(ref IsVacuum, dimensions);
        if (ActiveGases == null)
            ActiveGases = new GasChannel[AtmosChunkConstants.InitialGasChannelCapacity];
    }

    /// <summary>
    ///     Initializes or reinitializes the chunk with the specified position and dimensions.
    /// </summary>
    /// <param name="position">The chunk's position in the grid of chunks.</param>
    /// <param name="width">The number of voxels along the x axis.</param>
    /// <param name="height">The number of voxels along the y axis.</param>
    /// <param name="depth">The number of voxels along the z axis.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A dimension is non-positive or the combined voxel count exceeds
    ///     <see cref="AtmosChunkConstants.MaximumVoxelCount" />.
    /// </exception>
    /// <remarks>
    ///     Initialization puts the chunk to sleep and resets all active counts and lifecycle counts. It clears
    ///     the per-voxel and gas-channel data and detaches solver arrays.
    /// </remarks>
    [PublicAPI]
    public void Initialize(
        Int3 position,
        int width = AtmosChunkConstants.DefaultWidth,
        int height = AtmosChunkConstants.DefaultHeight,
        int depth = AtmosChunkConstants.DefaultDepth)
    {
        int voxelCount = GetValidatedVoxelCount(width, height, depth);
        ResetFields();
        GridPosition = position;
        IsAwake = false;
        Width = width;
        Height = height;
        Depth = depth;
        VoxelCount = voxelCount;

        EnsureInitialized();

        ActiveAirCount = 0;
        ResetGasChannels();
        SleepStamp = 0;

        VoxelRoomMap.Clear();
        BlockedFaces.Clear();
        Permeability.Fill(VoxelPermeability.Open);
        RestrictedVoxelCount = 0;
        HostOccupiedVolume.Clear();
        StageOccupiedVolume.Clear();
        OccupiedVoxelCount = 0;
        AirTopologyVersion++;
        Array.Clear(ActiveAirIndices, 0, ActiveAirIndices.Length);
        TotalPressure.Clear();
        TotalHeatCapacity.Clear();
        Temperature.Clear();
        IsVacuum.Fill(true);

        _generation = Interlocked.Increment(ref _nextGeneration);
        Interlocked.Exchange(ref _revision, 1);
    }

    /// <summary>
    ///     Gives a chunk straight out of the constructor its position and a fresh generation. This equals
    ///     <see cref="Initialize" /> with the constructor's dimensions, except that it skips clearing new arrays.
    /// </summary>
    internal void InitializeConstructed(Int3 position)
    {
        GridPosition = position;
        _generation = Interlocked.Increment(ref _nextGeneration);
        Interlocked.Exchange(ref _revision, 1);
    }

    /// <summary>
    ///     Marks the externally observable state as potentially changed.
    /// </summary>
    /// <remarks>
    ///     Each write to the checkpointed state of the chunk must call this, also a write to a rollback chunk field. In
    ///     a tick, a chunk writer and a transfer batch call it for each chunk they change (see
    ///     <see cref="AtmosChunkVersion" />). A stage that writes directly to a rollback field calls it through
    ///     <c>AtmosSolverChunk.MarkChanged</c>. Parallel workers can call this method at the same time.
    /// </remarks>
    public void MarkChanged()
    {
        Interlocked.Increment(ref _revision);
    }

    /// <summary>
    ///     Releases resources held by the chunk's active gas channels.
    /// </summary>
    /// <remarks>
    ///     After releasing a chunk, do not use its active gas channels until they have been initialized again.
    /// </remarks>
    public void Release()
    {
        ResetFields();
        ResetGasChannels();
    }

    private void ResetGasChannels()
    {
        for (int gas = 0; gas < ActiveGasCount; gas++)
            ActiveGases[gas].Release();

        ActiveGasCount = 0;
        Array.Clear(_gasColumns);
        _sparseGasColumns = null;
    }

    /// <summary>
    ///     Gets a field's storage, allocating it on first use in this chunk.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="field">The field descriptor.</param>
    /// <returns>The live array, initially filled with default values.</returns>
    /// <remarks>
    ///     Safe to call from parallel workers, including the first touch of a field. Storage stays lazy because
    ///     allocating every registered field up front would add zero-filled arrays to every checkpoint and
    ///     change state hashes. Arrays survive ticks. Sleep and vacuum clear them only when the descriptor opts in.
    ///     Initialization or
    ///     release detaches them.
    /// </remarks>
    internal T[] GetOrCreateField<T>(ChunkFieldDescriptor<T> field)
    {
        return Expose(GetOrCreateStorage(field));
    }

    internal Span<byte> GetFieldForRecordedWrite<T>(ChunkFieldDescriptor<T> field)
    {
        return SolverArrayStorage<T>.AsBytes(GetOrCreateStorage(field).Values);
    }

    private SolverArrayStorage<T> GetOrCreateStorage<T>(ChunkFieldDescriptor<T> field)
    {
        return FindField(Volatile.Read(ref _fields), field) ?? CreateField(field);
    }

    /// <summary>
    ///     Gets a field's storage if this chunk has already allocated it.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="field">The field descriptor.</param>
    /// <param name="array">The live array, or <see langword="null" /> when the chunk has no storage for the field.</param>
    /// <param name="writable">Pass <see langword="false" /> only if the caller cannot write through the array.</param>
    /// <returns><see langword="true" /> when the chunk has storage for <paramref name="field" />.</returns>
    /// <remarks>
    ///     This never allocates. A read through it leaves checkpoints and state hashes unchanged. Safe to call from
    ///     parallel workers.
    /// </remarks>
    internal bool TryGetField<T>(ChunkFieldDescriptor<T> field, [NotNullWhen(true)] out T[]? array, bool writable = true)
    {
        var storage = FindField(Volatile.Read(ref _fields), field);
        array = writable && storage != null ? Expose(storage) : storage?.Values;
        return array != null;
    }

    private T[] Expose<T>(SolverArrayStorage<T> storage)
    {
        if (typeof(T) == typeof(int) && storage is ScalarStorage<T> { Exposed: false } scalar)
        {
            if (Activity == null)
                scalar.Exposed = true;
            else
                Activity.ExposeField(scalar, GridIndex);
        }

        return storage.Values;
    }

    // A caller can keep a writable array and change the stamp after a match or an acknowledgment.
    internal bool NeedsStampCheck(int slot)
    {
        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        if (fields != null && (uint)slot < (uint)fields.Length && fields[slot] is ScalarStorage<int> storage)
            return storage.Exposed || storage.Values[0] != SleepStamp;

        return SleepStamp != 0;
    }

    internal void AcknowledgeSleepStamp(ChunkFieldDescriptor<int> field)
    {
        var storage = GetOrCreateStorage(field);
        storage.Values[0] = SleepStamp;
        MarkChanged();
        Activity?.FieldChanged(field.Slot, GridIndex);
    }

    /// <summary>
    ///     Reads the first element of an int field by its slot, or zero when the chunk has no storage for it. This
    ///     method does not allocate.
    /// </summary>
    /// <remarks>
    ///     The caller gives the slot of a fixed-length int field with one or more elements. Parallel workers can call
    ///     this method at the same time.
    /// </remarks>
    internal int ReadFirstInt(int slot)
    {
        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        return fields != null && (uint)slot < (uint)fields.Length && fields[slot] is SolverArrayStorage<int> storage
            ? storage.Values[0]
            : 0;
    }

    /// <summary>
    ///     Increases <see cref="SleepStamp" /> for a write that changed the chunk when it was asleep and did not wake
    ///     it.
    /// </summary>
    /// <remarks>
    ///     Only the chunk's writer calls it, as it closes, and a chunk has one writer at a time.
    /// </remarks>
    internal void StampWrittenAsleep()
    {
        SleepStamp = unchecked(SleepStamp + 1) | 1;
        Activity?.StampChanged(GridIndex);
        LifecycleClock?.Advance();
    }

    private static SolverArrayStorage<T>? FindField<T>(SolverArrayStorage?[]? fields, ChunkFieldDescriptor<T> field)
    {
        int slot = field.Slot;
        return fields != null && (uint)slot < (uint)fields.Length ? fields[slot] as SolverArrayStorage<T> : null;
    }

    private SolverArrayStorage<T> CreateField<T>(ChunkFieldDescriptor<T> field)
    {
        lock (_fieldGate)
        {
            if (FindField(_fields, field) is { } existing)
                return existing;

            SolverArrayStorage<T> storage = field.Allocate(VoxelCount);
            PublishField(field.Slot, storage);
            if (field.CaptureForRollback)
            {
                Volatile.Write(ref _rollbackFields, null);
                Interlocked.Increment(ref _capturedFieldCount);
                MarkChanged();
            }

            return storage;
        }
    }

    // Caller holds _fieldGate.
    private void PublishField(int slot, SolverArrayStorage storage)
    {
        SolverArrayStorage?[]? fields = _fields;
        if (fields == null || slot >= fields.Length)
        {
            var grown = new SolverArrayStorage?[Math.Max(slot + 1, ChunkFieldRegistry.SlotCount)];
            fields?.CopyTo(grown, 0);
            grown[slot] = storage;
            Volatile.Write(ref _fields, grown);
            return;
        }

        Volatile.Write(ref fields[slot], storage);
    }

    private void ResetFields()
    {
        lock (_fieldGate)
        {
            Volatile.Write(ref _fields, null);
            Volatile.Write(ref _rollbackFields, null);
            Volatile.Write(ref _capturedFieldCount, 0);
        }
    }

    internal AtmosSolverArraySnapshot[] CaptureSolverArrays()
    {
        if (Volatile.Read(ref _fields) == null)
            return [];

        SolverArrayStorage[] ordered = Volatile.Read(ref _rollbackFields) ?? OrderRollbackFields();
        if (ordered.Length == 0)
            return [];

        var captured = new AtmosSolverArraySnapshot[ordered.Length];
        for (int index = 0; index < ordered.Length; index++)
            captured[index] = AtmosSolverArraySnapshot.Copy(ordered[index]);

        return captured;
    }

    private SolverArrayStorage[] OrderRollbackFields()
    {
        lock (_fieldGate)
        {
            if (_rollbackFields is { } current)
                return current;

            // The loop uses key order, not slot order. The slot order comes from the static initialization order, which
            // must not get into checkpoints or hashes.
            SolverArrayStorage?[]? fields = _fields;
            var ordered = new List<SolverArrayStorage>();
            if (fields != null)
            {
                foreach (var field in ChunkFieldRegistry.RollbackFieldsByKey)
                {
                    if ((uint)field.Slot < (uint)fields.Length && fields[field.Slot] is { } storage)
                        ordered.Add(storage);
                }
            }

            SolverArrayStorage[] result = ordered.Count == 0 ? [] : ordered.ToArray();
            Volatile.Write(ref _rollbackFields, result);
            return result;
        }
    }

    // This method replaces each field, also the transient fields, with copies of the given arrays.
    internal void RestoreSolverArrays(IReadOnlyList<AtmosSolverArraySnapshot> snapshots)
    {
        ReadOnlySpan<AtmosSolverArraySnapshot> arrays = snapshots is StateArray<AtmosSolverArraySnapshot> owned
            ? owned.Span
            : snapshots.ToArray();

        SolverArrayStorage?[]? fields = null;
        if (!arrays.IsEmpty)
        {
            fields = new SolverArrayStorage?[ChunkFieldRegistry.SlotCount];
            ref var first = ref MemoryMarshal.GetArrayDataReference(fields);
            foreach (var snapshot in arrays)
            {
                // This method made the table with this element type, so a covariance check of the store is not
                // necessary.
                int slot = snapshot.Field.Slot;
                if ((uint)slot >= (uint)fields.Length)
                    throw new InvalidOperationException($"Chunk field '{snapshot.Key}' has no slot in the table.");

                Unsafe.Add(ref first, slot) = snapshot.Materialize();
            }
        }

        lock (_fieldGate)
        {
            Volatile.Write(ref _fields, fields);
            Volatile.Write(ref _rollbackFields, null);
            Volatile.Write(ref _capturedFieldCount, arrays.Length);
        }
    }

    /// <summary>
    ///     Wakes the chunk, resets each field that clears on wake, and builds its active gas-bearing voxel index again.
    /// </summary>
    /// <remarks>
    ///     Every non-solid, non-void voxel participates while the chunk is awake. Classification IDs do not partition
    ///     simulation work. A chunk that is awake also resets its clear-on-wake fields, so a host write starts a sleep
    ///     timer in one of these fields again.
    /// </remarks>
    public virtual void Wake()
    {
        if (!IsAwake)
        {
            IsAwake = true;
            Activity?.Wake(GridIndex);
        }

        ClearFieldsOnWake();
        RebuildActiveAirIndices();
        MarkChanged();
    }

    /// <summary>
    ///     Wakes a sleeping chunk. An awake chunk only resets its clear-on-wake fields and does not build its
    ///     active-air index again.
    /// </summary>
    public void KeepAwake()
    {
        if (IsAwake)
            ClearFieldsOnWake();
        else
            Wake();
    }

    /// <summary>
    ///     Wakes the chunk for a gas or temperature write and marks it changed. An awake chunk resets its clear-on-wake
    ///     fields and keeps its active-air index.
    /// </summary>
    /// <remarks>
    ///     The active-air index changes only when a chunk wakes from sleep or a voxel changes classification, and a
    ///     classification edit rebuilds the index itself through <c>AtmosKernel.RebuildActiveTopology</c>. A write
    ///     that changes <see cref="VoxelRoomMap" /> must not use this method. A host that fills an awake chunk one voxel
    ///     at a time does not scan the chunk on each write.
    /// </remarks>
    internal void WakeForStateWrite()
    {
        if (!IsAwake)
        {
            Wake();
            return;
        }

        ClearFieldsOnWake();
        MarkChanged();
    }

    private void ClearFieldsOnWake()
    {
        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        if (fields == null)
            return;

        foreach (var storage in fields)
        {
            if (storage is { Field.ClearOnWake: true })
                storage.ClearAll();
        }
    }

    /// <summary>
    ///     Rebuilds the dense list of gas-bearing voxel indices.
    /// </summary>
    /// <remarks>
    ///     The resulting list is stored in <see cref="ActiveAirIndices" /> and its valid length is written
    ///     to <see cref="ActiveAirCount" />. Call this after modifying voxel classifications.
    /// </remarks>
    public void RebuildActiveAirIndices()
    {
        ActiveAirCount = 0;
        for (ushort i = 0; i < VoxelCount; i++)
        {
            int classification = VoxelRoomMap[i];
            if (classification == VoxelClassification.RoomSolid || classification == VoxelClassification.RoomVoid)
                continue;

            ActiveAirIndices[ActiveAirCount] = i;
            ActiveAirCount++;
        }

        AirTopologyVersion++;
    }

    /// <summary>
    ///     Puts the chunk to sleep and clears its clear-on-sleep fields.
    /// </summary>
    /// <remarks>
    ///     An awake chunk also increases <see cref="SleepStamp" />, so a stage that compares the stamp sees the chunk
    ///     again.
    /// </remarks>
    public virtual void Sleep()
    {
        if (IsAwake)
        {
            SleepStamp = unchecked(SleepStamp + 2) & ~1;
            Activity?.Sleep(GridIndex);
            LifecycleClock?.Advance();
        }

        IsAwake = false;
        MarkChanged();
        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        if (fields == null)
            return;

        foreach (var storage in fields)
        {
            if (storage is { Field.ClearOnSleep: true })
                storage.ClearAll();
        }
    }

    /// <summary>
    ///     Adds gas at <paramref name="temperature" /> to a voxel, blending the voxel's temperature by heat
    ///     capacity and recomputing its pressure. Solid and void voxels are ignored. A sleeping chunk wakes.
    /// </summary>
    /// <param name="localVoxelIndex">The flat index of the target voxel within this chunk.</param>
    /// <param name="gasId">The ID of the gas to add.</param>
    /// <param name="molesToAdd">The number of moles to add.</param>
    /// <param name="temperature">The temperature of the injected gas, in kelvins (K).</param>
    /// <param name="effectiveMolarHeatCapacityAtConstantVolume">
    ///     The already-resolved, finite, positive molar heat capacity at constant volume, in J/(mol·K).
    /// </param>
    /// <param name="pressurePerMoleKelvin">
    ///     The already-resolved ideal-gas coefficient <c>R/V</c>, in Pa/(mol·K).
    /// </param>
    /// TODO
    /// molesToAdd can be negative, this is helpful but should have related checks.
    public void InjectGasToVoxel(
        ushort localVoxelIndex, int gasId, Mole molesToAdd, Kelvin temperature,
        JoulePerMoleKelvin effectiveMolarHeatCapacityAtConstantVolume,
        PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        Debug.Assert(
            float.IsFinite(effectiveMolarHeatCapacityAtConstantVolume) &&
            effectiveMolarHeatCapacityAtConstantVolume > 0f);

        Debug.Assert(float.IsFinite(pressurePerMoleKelvin) && pressurePerMoleKelvin > 0f);

        int classification = VoxelRoomMap[localVoxelIndex];
        if (classification == VoxelClassification.RoomSolid)
            return;

        if (classification == VoxelClassification.RoomVoid)
            return;

        KeepAwake();

        JoulePerKelvin currentHeatCapacity = TotalHeatCapacity[localVoxelIndex];

        int targetChannelIndex = GetOrCreateGasChannel(gasId);

        ActiveGases[targetChannelIndex].Moles[localVoxelIndex] += molesToAdd;

        Mole currentTotalMoles = 0f;
        for (int g = 0; g < ActiveGasCount; g++)
        {
            currentTotalMoles += ActiveGases[g].Moles[localVoxelIndex];
        }

        JoulePerKelvin incomingHeatCapacity = molesToAdd * effectiveMolarHeatCapacityAtConstantVolume;
        JoulePerKelvin newHeatCapacity = currentHeatCapacity + incomingHeatCapacity;
        Kelvin currentTemp = Temperature[localVoxelIndex];
        Kelvin newTemp = currentHeatCapacity > 0f && newHeatCapacity > 0f
            ? currentTemp == temperature
                ? currentTemp
                // Interpolation avoids the overflow-prone sum C1*T1 + C2*T2.
                : currentTemp + (temperature - currentTemp) * incomingHeatCapacity / newHeatCapacity
            : temperature;

        TotalHeatCapacity[localVoxelIndex] = newHeatCapacity;
        Temperature[localVoxelIndex] = newTemp;

        TotalPressure[localVoxelIndex] = GasLaw.Pressure(currentTotalMoles, newTemp, pressurePerMoleKelvin);
        IsVacuum[localVoxelIndex] = TotalPressure[localVoxelIndex] <= 0f;
        MarkChanged();
    }

    /// <summary>
    ///     Clears one voxel to vacuum: zeroes <see cref="TotalPressure" />, each gas channel, and
    ///     <see cref="TotalHeatCapacity" />, and sets <see cref="IsVacuum" />. Per-voxel fields that opt into vacuum
    ///     clearing are reset for this voxel.
    /// </summary>
    /// <param name="idx">Index of voxel</param>
    /// <remarks>Temperature is left as is, and the chunk revision is not advanced.</remarks>
    [PublicAPI]
    public void SetVoxelToVacuum(ushort idx)
    {
        TotalPressure[idx] = 0f;
        for (int g = 0; g < ActiveGasCount; g++)
        {
            ActiveGases[g].Moles[idx] = 0f;
        }

        TotalHeatCapacity[idx] = 0f;
        IsVacuum[idx] = true;
        ClearVacuumFields(idx);
    }

    /// <summary>
    ///     Resets the element of one voxel in each per-voxel field that clears on vacuum.
    /// </summary>
    /// <param name="idx">Index of voxel</param>
    /// <remarks>
    ///     Solver workers call this for each voxel, so it reads only the allocated fields of this chunk and does not
    ///     use a lock.
    /// </remarks>
    internal void ClearVacuumFields(ushort idx)
    {
        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        if (fields == null)
            return;

        foreach (var storage in fields)
        {
            if (storage is { Field: { ClearOnVacuum: true, FixedLength: null } })
                storage.ClearElement(idx);
        }
    }

    /// <summary>
    ///     Resets one voxel's element of every per-voxel field, whatever the field's clear options are.
    /// </summary>
    /// <param name="idx">Index of voxel</param>
    /// <remarks>
    ///     The mixture pool calls this when a cell changes owner, so one mixture never sees the data of another.
    ///     Fixed-length fields belong to the whole chunk and keep their values.
    /// </remarks>
    internal void ClearVoxelFields(ushort idx)
    {
        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        if (fields == null)
            return;

        foreach (var storage in fields)
        {
            if (storage is { Field.FixedLength: null })
                storage.ClearElement(idx);
        }
    }

    /// <summary>
    ///     Clears every voxel in the chunk to vacuum, as <see cref="SetVoxelToVacuum" /> does for one voxel.
    ///     Fixed-length fields that opt into vacuum clearing are also reset.
    /// </summary>
    [PublicAPI]
    public void SetChunkToVacuum()
    {
        TotalPressure.Fill(0f);
        for (int g = 0; g < ActiveGasCount; g++)
        {
            Array.Clear(ActiveGases[g].Moles, 0, ActiveGases[g].Moles.Length);
        }

        TotalHeatCapacity.Fill(0f);
        IsVacuum.Fill(true);

        SolverArrayStorage?[]? fields = Volatile.Read(ref _fields);
        if (fields == null)
            return;

        foreach (var storage in fields)
        {
            if (storage is { Field.ClearOnVacuum: true })
                storage.ClearAll();
        }
    }

    /// <inheritdoc cref="SetVoxelClassification(ushort, VoxelClassification)" path="/summary" />
    /// <param name="idx">Index of voxel</param>
    /// <param name="roomId">Classification value to assign.</param>
    [PublicAPI]
    public void SetVoxelClassification(ushort idx, int roomId)
    {
        SetVoxelClassification(idx, new VoxelClassification(roomId));
    }

    /// <summary>
    ///     Sets the classification of one voxel. Solid and void classifications set the voxel to vacuum and reset its
    ///     blocked faces, permeability and occupied volumes, so only air voxels have that data.
    /// </summary>
    /// <param name="idx">Index of voxel</param>
    /// <param name="classification">Classification value to assign.</param>
    [PublicAPI]
    public void SetVoxelClassification(ushort idx, VoxelClassification classification)
    {
        if (classification.IsSolid || classification.IsVoid)
        {
            SetVoxelToVacuum(idx);
            SetBlockedFaces(idx, VoxelFaces.None);
            SetPermeability(idx, VoxelPermeability.Open);
            SetHostOccupiedVolume(idx, 0f);
            SetStageOccupiedVolume(idx, 0f);
        }

        VoxelRoomMap[idx] = classification.RoomId;
        AirTopologyVersion++;
    }


    /// <inheritdoc cref="SetChunkClassification(VoxelClassification)" />
    /// <param name="roomId">Classification value to assign.</param>
    [PublicAPI]
    public void SetChunkClassification(int roomId)
    {
        SetChunkClassification(new VoxelClassification(roomId));
    }

    /// <summary>
    ///     Sets the classification of all voxels in the chunk. Solid and void classifications set the chunk to vacuum
    ///     and reset its blocked faces, permeability and occupied volumes.
    /// </summary>
    /// <param name="classification">Classification value to assign.</param>
    [PublicAPI]
    public void SetChunkClassification(VoxelClassification classification)
    {
        if (classification.IsSolid || classification.IsVoid)
        {
            SetChunkToVacuum();
            BlockedFaces.Clear();
            Permeability.Fill(VoxelPermeability.Open);
            RestrictedVoxelCount = 0;
            HostOccupiedVolume.Clear();
            StageOccupiedVolume.Clear();
            OccupiedVoxelCount = 0;
        }

        VoxelRoomMap.Fill(classification.RoomId);
        AirTopologyVersion++;
    }

    /// <summary>
    ///     Stores the blocked faces of one voxel and keeps <see cref="RestrictedVoxelCount" />.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    /// <param name="faces">
    ///     A mask without reserved bits. A solid or void voxel only accepts <see cref="VoxelFaces.None" />.
    /// </param>
    /// <returns><see langword="true" /> when the stored mask changed.</returns>
    /// <remarks>
    ///     A change increases <see cref="AirTopologyVersion" />, so solvers build the cached face geometry again. The
    ///     caller validates the mask and the classification, calls <see cref="MarkChanged" />, and wakes chunks.
    /// </remarks>
    internal bool SetBlockedFaces(ushort idx, VoxelFaces faces)
    {
        Debug.Assert(VoxelFaceDirections.IsValid(faces));
        Debug.Assert(faces == VoxelFaces.None || VoxelClassification.IsAirRoom(VoxelRoomMap[idx]));
        if (BlockedFaces[idx] == faces)
            return false;

        bool wasRestricted = IsRestricted(idx);
        BlockedFaces[idx] = faces;
        UpdateRestrictedVoxelCount(idx, wasRestricted);
        return true;
    }

    /// <summary>
    ///     Stores the permeability of one voxel and keeps <see cref="RestrictedVoxelCount" />.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    /// <param name="permeability">
    ///     A value that passes <see cref="VoxelPermeability.IsValid" />. A solid or void voxel only accepts
    ///     <see cref="VoxelPermeability.Open" />.
    /// </param>
    /// <returns><see langword="true" /> when the stored value changed.</returns>
    /// <remarks>
    ///     A change increases <see cref="AirTopologyVersion" />, so solvers build the cached face geometry again. The
    ///     caller validates the value and the classification, calls <see cref="MarkChanged" />, and wakes chunks.
    /// </remarks>
    internal bool SetPermeability(ushort idx, float permeability)
    {
        Debug.Assert(VoxelPermeability.IsValid(permeability));
        Debug.Assert(permeability == VoxelPermeability.Open || VoxelClassification.IsAirRoom(VoxelRoomMap[idx]));
        if (Permeability[idx] == permeability)
            return false;

        bool wasRestricted = IsRestricted(idx);
        Permeability[idx] = permeability;
        UpdateRestrictedVoxelCount(idx, wasRestricted);
        return true;
    }

    /// <summary>
    ///     Recounts <see cref="RestrictedVoxelCount" /> from the stored face data.
    /// </summary>
    internal void RebuildRestrictedVoxelCount()
    {
        // Most chunks have no face data, so the count starts at the first voxel that has face data.
        ReadOnlySpan<VoxelFaces> faces = BlockedFaces.AsSpan();
        ReadOnlySpan<float> permeabilities = Permeability.AsSpan();
        int firstMask = MemoryMarshal.AsBytes(faces).IndexOfAnyExcept((byte)VoxelFaces.None);
        int firstPermeability = MemoryMarshal.Cast<float, int>(permeabilities)
            .IndexOfAnyExcept(BitConverter.SingleToInt32Bits(VoxelPermeability.Open));

        int start = firstMask < 0 ? firstPermeability
            : firstPermeability < 0 ? firstMask
            : Math.Min(firstMask, firstPermeability);

        int count = 0;
        if (start >= 0)
        {
            for (int index = start; index < faces.Length; index++)
            {
                if (faces[index] != VoxelFaces.None || permeabilities[index] != VoxelPermeability.Open)
                    count++;
            }
        }

        RestrictedVoxelCount = count;
    }

    /// <summary>
    ///     Stores the host occupied volume of one voxel and keeps <see cref="OccupiedVoxelCount" />.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    /// <param name="volume">A finite volume, in m³. A solid or void voxel only accepts 0.</param>
    /// <returns><see langword="true" /> when the stored value changed.</returns>
    /// <remarks>
    ///     The caller validates the value and the classification, calls <see cref="MarkChanged" />, and wakes chunks.
    /// </remarks>
    internal bool SetHostOccupiedVolume(ushort idx, CubicMetre volume)
    {
        return SetOccupiedVolume(HostOccupiedVolume, idx, volume);
    }

    /// <summary>
    ///     Stores the stage occupied volume of one voxel and keeps <see cref="OccupiedVoxelCount" />.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    /// <param name="volume">A finite volume, in m³. A solid or void voxel only accepts 0.</param>
    /// <returns><see langword="true" /> when the stored value changed.</returns>
    /// <remarks>
    ///     The caller validates the value and the classification, calls <see cref="MarkChanged" />, and wakes chunks.
    /// </remarks>
    internal bool SetStageOccupiedVolume(ushort idx, CubicMetre volume)
    {
        return SetOccupiedVolume(StageOccupiedVolume, idx, volume);
    }

    private bool SetOccupiedVolume(FlatArray<CubicMetre> target, ushort idx, CubicMetre volume)
    {
        Debug.Assert(float.IsFinite(volume));
        Debug.Assert(volume == 0f || VoxelClassification.IsAirRoom(VoxelRoomMap[idx]));
        // The field stores +0 for -0, so two states that differ only in the sign of a zero hash the same.
        if (volume == 0f)
            volume = 0f;

        if (BitConverter.SingleToInt32Bits(target[idx]) == BitConverter.SingleToInt32Bits(volume))
            return false;

        bool wasOccupied = IsOccupied(idx);
        target[idx] = volume;
        bool isOccupied = IsOccupied(idx);
        int count = OccupiedVoxelCount;
        if (isOccupied && !wasOccupied)
            count++;
        else if (wasOccupied && !isOccupied)
            count--;

        // The arrays are current before the gate turns on, so a reader that sees the gate reads current entries.
        if (count == 0)
        {
            // A writer that holds PressurePerMoleKelvin reads this entry until it reads the gate again.
            if (GasVolumes != null)
                StoreGasVolume(idx);
        }
        else if (!HasOccupiedVolume)
        {
            RebuildGasVolumes();
        }
        else
        {
            StoreGasVolume(idx);
        }

        OccupiedVoxelCount = count;
        return true;
    }

    /// <summary>
    ///     Limits an occupied volume of one voxel so that the voxel keeps the minimum gas volume.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    /// <param name="field">The field that gets the volume. The other field keeps its value.</param>
    /// <param name="volume">A finite volume, in m³.</param>
    /// <returns>
    ///     <paramref name="volume" />, or the largest volume that leaves the minimum gas volume. When the voxel is under
    ///     the minimum already, after a configuration change, the field's current value is the limit. -0 gives +0.
    /// </returns>
    /// <remarks>
    ///     There is no lower limit. A negative volume gives the gas more than the voxel volume.
    /// </remarks>
    internal CubicMetre ClampOccupiedVolume(ushort idx, OccupiedVolumeField field, CubicMetre volume)
    {
        bool host = field == OccupiedVolumeField.Host;
        CubicMetre current = host ? HostOccupiedVolume[idx] : StageOccupiedVolume[idx];
        CubicMetre other = host ? StageOccupiedVolume[idx] : HostOccupiedVolume[idx];
        CubicMetre largest = MathF.Max(_voxelVolume - other - _minimumGasVolume, current);
        CubicMetre clamped = MathF.Min(volume, largest);
        return clamped == 0f ? 0f : clamped;
    }

    /// <summary>
    ///     Gets the gas volume that one voxel would have with a different value in one occupied volume field, with the
    ///     arithmetic of <see cref="GasVolumes" />.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    /// <param name="field">The field that gets <paramref name="volume" />. The other field keeps its value.</param>
    /// <param name="volume">The occupied volume, in m³.</param>
    internal CubicMetre PreviewGasVolume(ushort idx, OccupiedVolumeField field, CubicMetre volume)
    {
        return field == OccupiedVolumeField.Host
            ? ComputeGasVolume(volume, StageOccupiedVolume[idx])
            : ComputeGasVolume(HostOccupiedVolume[idx], volume);
    }

    /// <summary>
    ///     Sets the configuration inputs of <see cref="GasVolumes" /> and <see cref="PressurePerMoleKelvin" />.
    /// </summary>
    /// <param name="voxelVolume">The voxel volume of the configuration, in m³.</param>
    /// <param name="minimumGasVolume">The smallest gas volume of a voxel, in m³, no more than the voxel volume.</param>
    internal void SetGasVolumeInputs(CubicMetre voxelVolume, CubicMetre minimumGasVolume)
    {
        Debug.Assert(FloatMath.IsFinitePositive(minimumGasVolume) && minimumGasVolume <= voxelVolume);
        if (BitConverter.SingleToInt32Bits(voxelVolume) == BitConverter.SingleToInt32Bits(_voxelVolume) &&
            BitConverter.SingleToInt32Bits(minimumGasVolume) == BitConverter.SingleToInt32Bits(_minimumGasVolume))
        {
            return;
        }

        _voxelVolume = voxelVolume;
        _minimumGasVolume = minimumGasVolume;
        if (HasOccupiedVolume)
            RebuildGasVolumes();
    }

    /// <summary>
    ///     Gets the volume that gas fills in one voxel, in m³. This is the voxel volume while
    ///     <see cref="HasOccupiedVolume" /> is <see langword="false" />.
    /// </summary>
    /// <param name="idx">The flat voxel index.</param>
    internal CubicMetre GetGasVolume(int idx)
    {
        return HasOccupiedVolume ? GasVolumes![idx] : _voxelVolume;
    }

    [MemberNotNull(nameof(GasVolumes), nameof(PressurePerMoleKelvin))]
    private void RebuildGasVolumes()
    {
        if (GasVolumes == null || GasVolumes.Length != VoxelCount)
        {
            GasVolumes = new CubicMetre[VoxelCount];
            PressurePerMoleKelvin = new PascalPerMoleKelvin[VoxelCount];
        }

        Debug.Assert(PressurePerMoleKelvin != null);
        for (int index = 0; index < VoxelCount; index++)
            StoreGasVolume(index);
    }

    // R/V_i divides the same way as AtmosConfigSnapshot.PressurePerMoleKelvin, so a voxel without occupied volume gets
    // the bits of the configuration's coefficient.
    private void StoreGasVolume(int idx)
    {
        CubicMetre gasVolume = ComputeGasVolume(HostOccupiedVolume[idx], StageOccupiedVolume[idx]);
        GasVolumes![idx] = gasVolume;
        PressurePerMoleKelvin![idx] = AtmosPhysicalConstants.MolarGasConstant / gasVolume;
    }

    private CubicMetre ComputeGasVolume(CubicMetre host, CubicMetre stage)
    {
        return AtmosConfigSnapshot.ComputeGasVolume(_voxelVolume, _minimumGasVolume, host, stage);
    }

    /// <summary>
    ///     Recounts <see cref="OccupiedVoxelCount" /> from the stored occupied volumes and rebuilds the gas volumes
    ///     from them.
    /// </summary>
    internal void RebuildOccupiedVoxelCount()
    {
        // Most chunks have no occupied volume, so the count starts at the first voxel whose bits are not +0. That
        // voxel can still hold -0, so the loop compares values.
        ReadOnlySpan<float> host = HostOccupiedVolume.AsSpan();
        ReadOnlySpan<float> stage = StageOccupiedVolume.AsSpan();
        int firstHost = MemoryMarshal.Cast<float, int>(host).IndexOfAnyExcept(0);
        int firstStage = MemoryMarshal.Cast<float, int>(stage).IndexOfAnyExcept(0);

        int start = firstHost < 0 ? firstStage
            : firstStage < 0 ? firstHost
            : Math.Min(firstHost, firstStage);

        int count = 0;
        if (start >= 0)
        {
            for (int index = start; index < host.Length; index++)
            {
                if (host[index] != 0f || stage[index] != 0f)
                    count++;
            }
        }

        OccupiedVoxelCount = count;
        if (HasOccupiedVolume)
            RebuildGasVolumes();
    }

    private bool IsOccupied(int idx)
    {
        return HostOccupiedVolume[idx] != 0f || StageOccupiedVolume[idx] != 0f;
    }

    private bool IsRestricted(int idx)
    {
        return BlockedFaces[idx] != VoxelFaces.None || Permeability[idx] != VoxelPermeability.Open;
    }

    private void UpdateRestrictedVoxelCount(ushort idx, bool wasRestricted)
    {
        bool isRestricted = IsRestricted(idx);
        if (isRestricted && !wasRestricted)
            RestrictedVoxelCount++;
        else if (wasRestricted && !isRestricted)
            RestrictedVoxelCount--;

        AirTopologyVersion++;
    }


    /// <summary>
    ///     Finds the channel index holding <paramref name="gasId" />, or -1 if this chunk has no channel for it.
    /// </summary>
    /// <remarks>
    ///     Channels are appended in the order gases first reach the chunk, so the same index can hold different
    ///     gases in different chunks. Look gas up by ID when you compare chunks.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int FindGasChannel(int gasId)
    {
        if ((uint)gasId < (uint)_gasColumns.Length)
            return _gasColumns[gasId] - 1;

        return _sparseGasColumns != null && _sparseGasColumns.TryGetValue(gasId, out int column) ? column : -1;
    }

    /// <summary>
    ///     Gets the channel index of <paramref name="gasId" />, and appends an empty channel if the chunk has none.
    /// </summary>
    /// <remarks>
    ///     This is the only method that adds a channel, so a chunk holds at most one channel for each gas. Code that
    ///     maps gas IDs to columns relies on this.
    /// </remarks>
    internal int GetOrCreateGasChannel(int gasId)
    {
        int existing = FindGasChannel(gasId);
        if (existing >= 0)
            return existing;

        if (ActiveGasCount == ActiveGases.Length)
        {
            int newLength = checked(Math.Max(ActiveGases.Length * 2, ActiveGasCount + 1));
            Array.Resize(ref ActiveGases, newLength);
        }

        int channelIndex = ActiveGasCount;
        var channel = new GasChannel();
        channel.Initialize(gasId, VoxelCount);
        if (_gasColumns.Length < ActiveGases.Length)
            GrowGasIndex();

        if ((uint)gasId < (uint)_gasColumns.Length)
            _gasColumns[gasId] = channelIndex + 1;
        else
            (_sparseGasColumns ??= []).Add(gasId, channelIndex);

        ActiveGases[channelIndex] = channel;
        ActiveGasCount++;
        return channelIndex;
    }

    private void GrowGasIndex()
    {
        int oldLength = _gasColumns.Length;
        Array.Resize(ref _gasColumns, ActiveGases.Length);
        if (_sparseGasColumns == null)
            return;

        // FindGasChannel checks only the array for IDs that now fit.
        for (int gasId = oldLength; gasId < _gasColumns.Length; gasId++)
        {
            if (_sparseGasColumns.Remove(gasId, out int column))
                _gasColumns[gasId] = column + 1;
        }

        if (_sparseGasColumns.Count == 0)
            _sparseGasColumns = null;
    }

    /// <summary>
    ///     Creates a detached snapshot of the chunk's current state.
    /// </summary>
    /// <param name="fields">The per-voxel fields to copy.</param>
    /// <returns>A snapshot containing selected physical fields and solver arrays opted into capture.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="fields" /> contains undefined flags.</exception>
    [PublicAPI]
    public AtmosChunkSnapshot GetNetworkSnapshot(AtmosChunkSnapshotFields fields)
    {
        if ((fields & ~AtmosChunkSnapshotFields.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(fields));

        var snapshot = new AtmosChunkSnapshot
        {
            Fields = fields,
            HasExplicitFields = true,
            GridPosition = GridPosition,
            Dimensions = Dimensions,
            TotalPressure = fields.HasFlag(AtmosChunkSnapshotFields.Pressure)
                ? TotalPressure.ToArray()
                : [],
            Temperature = fields.HasFlag(AtmosChunkSnapshotFields.Temperature)
                ? Temperature.ToArray()
                : [],
            TotalHeatCapacity = fields.HasFlag(AtmosChunkSnapshotFields.TotalHeatCapacity)
                ? TotalHeatCapacity.ToArray()
                : [],
            Gases = fields.HasFlag(AtmosChunkSnapshotFields.Gases)
                ? new GasSnapshot[ActiveGasCount]
                : [],
            VoxelRoomMap = fields.HasFlag(AtmosChunkSnapshotFields.VoxelClassification)
                ? VoxelRoomMap.ToArray()
                : [],
            BlockedFaces = fields.HasFlag(AtmosChunkSnapshotFields.BlockedFaces)
                ? BlockedFaces.ToArray()
                : [],
            Permeability = fields.HasFlag(AtmosChunkSnapshotFields.Permeability)
                ? Permeability.ToArray()
                : [],
            HostOccupiedVolume = fields.HasFlag(AtmosChunkSnapshotFields.OccupiedVolume)
                ? HostOccupiedVolume.ToArray()
                : [],
            StageOccupiedVolume = fields.HasFlag(AtmosChunkSnapshotFields.OccupiedVolume)
                ? StageOccupiedVolume.ToArray()
                : [],
            SolverArrays = fields.HasFlag(AtmosChunkSnapshotFields.SolverArrays)
                ? SolverArrays
                : StateArray<AtmosSolverArraySnapshot>.Empty,
            ActiveAirCount = ActiveAirCount,
            ActiveGasCount = ActiveGasCount,
            IsAwake = IsAwake
        };

        if (fields.HasFlag(AtmosChunkSnapshotFields.Gases))
        {
            for (int g = 0; g < ActiveGasCount; g++)
            {
                snapshot.Gases[g] = new GasSnapshot
                {
                    GasId = ActiveGases[g].GasId,
                    Moles = new float[VoxelCount]
                };

                Array.Copy(ActiveGases[g].Moles, snapshot.Gases[g].Moles, VoxelCount);
            }
        }

        // Kernel snapshot entry points serialize this copy against ticks and direct mutations.
        // Capture the version after all requested fields have been detached.
        snapshot.Version = Version;
        return snapshot;
    }

    /// <summary>
    ///     Converts local voxel coordinates to an index into the chunk's flat arrays.
    /// </summary>
    /// <param name="x">The local x coordinate, from zero through <see cref="Width" /> minus one.</param>
    /// <param name="y">The local y coordinate, from zero through <see cref="Height" /> minus one.</param>
    /// <param name="z">The local z coordinate, from zero through <see cref="Depth" /> minus one.</param>
    /// <returns>The flat voxel index.</returns>
    [PublicAPI]
    public ushort GetIndex(int x, int y, int z)
    {
        return GetIndex(new Int3(x, y, z));
    }

    /// <inheritdoc cref="GetIndex(int, int, int)" />
    [PublicAPI]
    public ushort GetIndex(Int3 vec)
    {
        return (ushort)VoxelRoomMap.GetIndex(vec);
    }

    /// <inheritdoc cref="GetIndex(int, int, int)" />
    [PublicAPI]
    public ushort GetIndexUnsafe(Int3 vec)
    {
        return (ushort)VoxelRoomMap.GetIndexUnsafe(vec);
    }


    /// <summary>
    ///     Converts a flat voxel index to local x, y, and z coordinates.
    /// </summary>
    /// <param name="index">The flat voxel index.</param>
    /// <returns>The local coordinates as an <c>(x, y, z)</c> tuple.</returns>
    [PublicAPI]
    public (int x, int y, int z) GetXyz(ushort index)
    {
        var position = GetXyzInt3(index);
        return (position.X, position.Y, position.Z);
    }

    /// <summary>
    ///     Converts a flat voxel index to local coordinates as an <see cref="Int3" />.
    /// </summary>
    /// <param name="index">The flat voxel index.</param>
    /// <returns>The local voxel coordinates.</returns>
    [PublicAPI]
    public Int3 GetXyzInt3(ushort index)
    {
        return VoxelRoomMap.GetPosition(index);
    }

    private void EnsureInitialized<T>(ref FlatArray<T> array, Int3 dimensions)
    {
        if (!array.IsInitialized || array.Length != VoxelCount)
            array = new FlatArray<T>(new T[VoxelCount], dimensions);
        else if (array.Dimensions != dimensions)
            array = array.Reshape(dimensions);
    }

    private static int GetValidatedVoxelCount(int width, int height, int depth)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(depth);
        ThrowIfOverMaximum(width, nameof(width));
        ThrowIfOverMaximum(height, nameof(height));
        ThrowIfOverMaximum(depth, nameof(depth));

        long voxelCount = (long)width * height * depth;
        if (voxelCount > AtmosChunkConstants.MaximumVoxelCount)
        {
            throw new ArgumentOutOfRangeException(
                nameof(width),
                $"Chunk dimensions contain {voxelCount} voxels, but at most " +
                $"{AtmosChunkConstants.MaximumVoxelCount} are supported.");
        }

        return (int)voxelCount;
    }

    private static void ThrowIfOverMaximum(int dimension, string parameterName)
    {
        if (dimension > AtmosChunkConstants.MaximumVoxelCount)
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                dimension,
                $"No chunk dimension may exceed {AtmosChunkConstants.MaximumVoxelCount}.");
        }
    }
}

/// <summary>
///     Names one of the two occupied volume fields of a voxel.
/// </summary>
internal enum OccupiedVolumeField : byte
{
    /// <summary>
    ///     <see cref="AtmosChunk.HostOccupiedVolume" />, which only host calls write, between ticks.
    /// </summary>
    Host,

    /// <summary>
    ///     <see cref="AtmosChunk.StageOccupiedVolume" />, which stages write.
    /// </summary>
    Stage
}