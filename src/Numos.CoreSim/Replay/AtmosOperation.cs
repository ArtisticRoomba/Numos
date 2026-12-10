using Numos.CoreSim.State;

namespace Numos.CoreSim.Replay;

/// <summary>
///     Identifies an exact state in the recorded timeline.
/// </summary>
/// <param name="Tick">Number of completed Numos ticks. Operations stamped with this tick occur before the next tick.</param>
/// <param name="OperationSequence">Highest incorporated external operation sequence in the recording history.</param>
public readonly partial record struct AtmosTimelinePosition(
    [property: NumosSerialize] ulong Tick,
    [property: NumosSerialize] ulong OperationSequence);

/// <summary>
///     Stable codes for replayable semantic simulation operations.
/// </summary>
/// <remarks>
///     Values are wire-format opcodes. Opcodes 1, 11, 13, and 15 are retired. Do not assign them again.
/// </remarks>
public enum AtmosOperationCode : ushort
{
    /// <summary>
    ///     Create an empty sleeping chunk.
    /// </summary>
    CreateChunk = 2,
    /// <summary>
    ///     Remove a registered chunk.
    /// </summary>
    RemoveChunk = 3,
    /// <summary>
    ///     Classify all voxels and refresh awake topology.
    /// </summary>
    SetChunkClassification = 4,
    /// <summary>
    ///     Classify outer faces or a two-dimensional perimeter.
    /// </summary>
    SetChunkBoundaryClassification = 5,
    /// <summary>
    ///     Classify one canonical flat voxel index.
    /// </summary>
    SetVoxelClassification = 6,
    /// <summary>
    ///     Store raw kelvins and refresh voxel pressure.
    /// </summary>
    SetVoxelTemperature = 7,
    /// <summary>
    ///     Inject gas and mix sensible energy immediately.
    /// </summary>
    AddGasToVoxel = 8,
    /// <summary>
    ///     Wake a chunk and reset its clear-on-wake fields.
    /// </summary>
    WakeChunk = 9,
    /// <summary>
    ///     Put a chunk to sleep without discarding its stored state.
    /// </summary>
    SleepChunk = 10,
    /// <summary>
    ///     Apply resolved voxel gas and thermal state. A transfer with a standalone mixture records that side separately.
    /// </summary>
    SetVoxelMixture = 12,

    /// <summary>
    ///     Edit a box of voxels across chunks in one operation.
    /// </summary>
    EditVoxelBox = 14,

    /// <summary>
    ///     Vent gas into a voxel, adding its enthalpy.
    /// </summary>
    VentGasToVoxel = 16,

    /// <summary>
    ///     Write a run of elements into one chunk's storage for a rollback chunk field.
    /// </summary>
    WriteChunkField = 17,

    /// <summary>
    ///     Store one element in every voxel of a box for a per-voxel rollback chunk field.
    /// </summary>
    FillChunkFieldBox = 18,

    /// <summary>
    ///     Store the blocked faces of one air voxel.
    /// </summary>
    SetVoxelBlockedFaces = 19,

    /// <summary>
    ///     Store the permeability of one air voxel.
    /// </summary>
    SetVoxelPermeability = 20,

    /// <summary>
    ///     Classify a set of voxels across chunks in one operation.
    /// </summary>
    SetVoxelSetClassification = 21,

    /// <summary>
    ///     Store the host occupied volume of one air voxel and apply a gas volume mode to its gas.
    /// </summary>
    SetVoxelOccupiedVolume = 22,

    /// <summary>
    ///     Move host occupied volume from one air voxel to another, with the gas that no longer fits.
    /// </summary>
    MoveVoxelOccupiedVolume = 23
}

/// <summary>
///     Represents one supported external mutation of a single simulation's grid.
/// </summary>
/// <remarks>
///     A world recording carries these inside <c>AtmosWorldSimulationOperation</c>, which names the target simulation.
/// </remarks>
public abstract record AtmosOperation
{
    /// <summary>
    ///     Gets the stable discriminator used when Numos replays this payload.
    /// </summary>
    public abstract AtmosOperationCode Code { get; }

    /// <summary>
    ///     Replays this operation against <paramref name="kernel" /> through its matching <c>Apply</c> overload.
    /// </summary>
    /// <remarks>Internal, so the operation set stays closed to the opcodes Numos can serialize and replay.</remarks>
    internal abstract void Apply(AtmosKernel kernel);
}