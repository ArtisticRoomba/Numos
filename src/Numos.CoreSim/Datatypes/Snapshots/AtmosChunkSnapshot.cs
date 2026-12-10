using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Magnitudo;

namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     Contains detached simulation data for one atmospheric chunk.
/// </summary>
public struct AtmosChunkSnapshot
{
    /// <summary>
    ///     Gets the chunk's grid position.
    /// </summary>
    public Int3 GridPosition;
    /// <summary>
    ///     Gets the chunk dimensions.
    /// </summary>
    public Int3 Dimensions;

    /// <summary>
    ///     Gets detached per-voxel pressure values, in pascals (Pa).
    /// </summary>
    [ElementQuantity("pressure")]
    public Pascal[] TotalPressure;

    // TODO check this
    /// <summary>
    ///     Gets detached per-voxel total heat capacity values, in joules per kelvin (J/K).
    /// </summary>
    public float[] TotalHeatCapacity;

    /// <summary>
    ///     Gets detached per-voxel temperature values, in kelvins (K).
    /// </summary>
    [ElementQuantity("temperature")]
    public Kelvin[] Temperature;

    /// <summary>
    ///     Gets detached gas-channel data.
    /// </summary>
    public GasSnapshot[] Gases;
    /// <summary>
    ///     Gets detached solver arrays whose capture policy is enabled, ordered by ordinal key.
    /// </summary>
    /// <remarks>
    ///     Empty when solver fields were not requested. Legacy hand-built snapshots may leave this null.
    ///     Rollback uses <see cref="Replay.AtmosSimulationCheckpoint" /> rather than presentation snapshots.
    /// </remarks>
    public IReadOnlyList<AtmosSolverArraySnapshot> SolverArrays;
    /// <summary>
    ///     Gets the room ID for each voxel.
    /// </summary>
    public int[] VoxelRoomMap;
    /// <summary>
    ///     Gets the blocked faces of each voxel, or an empty array when the caller did not select
    ///     <see cref="AtmosChunkSnapshotFields.BlockedFaces" />.
    /// </summary>
    public VoxelFaces[] BlockedFaces;
    /// <summary>
    ///     Gets the permeability of each voxel, or an empty array when the caller did not select
    ///     <see cref="AtmosChunkSnapshotFields.Permeability" />.
    /// </summary>
    public float[] Permeability;
    /// <summary>
    ///     Gets the volume of each voxel that the host takes from the gas, in cubic metres (m³), or an empty array when
    ///     the caller did not select <see cref="AtmosChunkSnapshotFields.OccupiedVolume" />.
    /// </summary>
    [ElementQuantity("volume")]
    public CubicMetre[] HostOccupiedVolume;
    /// <summary>
    ///     Gets the volume of each voxel that stages take from the gas, in cubic metres (m³), or an empty array when the
    ///     caller did not select <see cref="AtmosChunkSnapshotFields.OccupiedVolume" />.
    /// </summary>
    [ElementQuantity("volume")]
    public CubicMetre[] StageOccupiedVolume;
    /// <summary>
    ///     Gets the number of active air voxels.
    /// </summary>
    public int ActiveAirCount;
    /// <summary>
    ///     Gets the number of active gas channels.
    /// </summary>
    public int ActiveGasCount;
    /// <summary>
    ///     Gets whether the chunk is awake.
    /// </summary>
    public bool IsAwake;
    /// <summary>
    ///     Gets the source chunk version.
    /// </summary>
    public AtmosChunkVersion Version;
    /// <summary>
    ///     Gets the detached fields included in the snapshot.
    /// </summary>
    public AtmosChunkSnapshotFields Fields;

    /// <summary>
    ///     Distinguishes an explicit field selection (including <see cref="AtmosChunkSnapshotFields.None" />)
    ///     from legacy hand-built snapshots whose available fields are inferred from their arrays.
    /// </summary>
    public bool HasExplicitFields;

    /// <summary>
    ///     Gets whether the snapshot has valid dimensions and required data arrays.
    /// </summary>
    public bool IsSnapshotValid =>
        Dimensions.X > 0 &&
        Dimensions.Y > 0 &&
        Dimensions.Z > 0 &&
        TotalPressure != null &&
        Temperature != null &&
        Gases != null &&
        VoxelRoomMap != null;

    /// <summary>
    ///     Returns whether this snapshot contains every requested detached field.
    /// </summary>
    /// <param name="fields">The fields to check for.</param>
    /// <returns><see langword="true" /> if every flag in <paramref name="fields" /> is available.</returns>
    public readonly bool HasFields(AtmosChunkSnapshotFields fields)
    {
        if (fields == AtmosChunkSnapshotFields.None)
            return true;

        // Snapshots initialized by older callers predate the explicit field marker. Infer their
        // content from array lengths so hand-built presentation/test snapshots remain compatible.
        var available = Fields;
        if (!HasExplicitFields)
        {
            if (TotalPressure is { Length: > 0 })
                available |= AtmosChunkSnapshotFields.Pressure;

            if (Temperature is { Length: > 0 })
                available |= AtmosChunkSnapshotFields.Temperature;

            if (Gases != null)
                available |= AtmosChunkSnapshotFields.Gases;

            if (VoxelRoomMap is { Length: > 0 })
                available |= AtmosChunkSnapshotFields.VoxelClassification;

            if (SolverArrays != null)
                available |= AtmosChunkSnapshotFields.SolverArrays;

            if (BlockedFaces is { Length: > 0 })
                available |= AtmosChunkSnapshotFields.BlockedFaces;

            if (Permeability is { Length: > 0 })
                available |= AtmosChunkSnapshotFields.Permeability;

            if (HostOccupiedVolume is { Length: > 0 } && StageOccupiedVolume is { Length: > 0 })
                available |= AtmosChunkSnapshotFields.OccupiedVolume;
        }

        return (available & fields) == fields;
    }
}