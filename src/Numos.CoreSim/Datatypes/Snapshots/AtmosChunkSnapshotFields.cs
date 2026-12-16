namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     Selects detached per-voxel fields when creating a chunk snapshot.
/// </summary>
[Flags]
public enum AtmosChunkSnapshotFields
{
    /// <summary>
    ///     Selects no detached fields.
    /// </summary>
    None = 0,
    /// <summary>
    ///     Selects pressure values.
    /// </summary>
    Pressure = 1 << 0,
    /// <summary>
    ///     Selects temperature values.
    /// </summary>
    Temperature = 1 << 1,
    /// <summary>
    ///     Selects gas-channel values.
    /// </summary>
    Gases = 1 << 2,
    /// <summary>
    ///     Selects voxel classifications.
    /// </summary>
    VoxelClassification = 1 << 3,
    /// <summary>
    ///     Selects heat capacity values.
    /// </summary>
    TotalHeatCapacity = 1 << 4,
    /// <summary>
    ///     Selects solver arrays opted into snapshot capture and rollback.
    /// </summary>
    SolverArrays = 1 << 5,
    /// <summary>
    ///     Selects the blocked faces of each voxel.
    /// </summary>
    BlockedFaces = 1 << 6,
    /// <summary>
    ///     Selects the permeability of each voxel.
    /// </summary>
    Permeability = 1 << 7,
    /// <summary>
    ///     Selects the host and stage occupied volumes of each voxel.
    /// </summary>
    OccupiedVolume = 1 << 8,
    /// <summary>
    ///     Selects every detached field.
    /// </summary>
    All = Pressure |
          Temperature |
          Gases |
          VoxelClassification |
          TotalHeatCapacity |
          SolverArrays |
          BlockedFaces |
          Permeability |
          OccupiedVolume
}