using Magnitudo;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Datatypes.Snapshots;

/// <summary>
///     One gas channel sampled at a single voxel.
/// </summary>
/// <param name="GasId">Gas registry ID.</param>
/// <param name="Moles">Sampled amount, in moles (mol).</param>
public readonly record struct VoxelGasSnapshot(
    int GasId,
    [Quantity("amount")] [property: Quantity("amount")] Mole Moles);

/// <summary>
///     Detached values for one voxel, intended for interaction details and tooltips.
/// </summary>
/// <param name="ChunkVersion">Version of the source chunk.</param>
/// <param name="ChunkPosition">Grid position of the source chunk.</param>
/// <param name="LocalIndex">Local voxel index within the chunk.</param>
/// <param name="RoomId">ID of the voxel's room.</param>
/// <param name="BlockedFaces">
///     The voxel's blocked faces. Always <see cref="VoxelFaces.None" /> for a solid or void voxel.
/// </param>
/// <param name="Permeability">
///     The voxel's permeability, in (0, 1]. Always <see cref="VoxelPermeability.Open" /> for a solid or void voxel.
/// </param>
/// <param name="GasVolume">
///     The volume that the gas of the voxel fills, in cubic metres (m³): the voxel volume less the host and stage
///     occupied volumes, and no less than the voxel volume times <see cref="AtmosConfig.MinimumGasVolumeFraction" />.
///     0 for a solid voxel, and the voxel volume for a void voxel.
/// </param>
/// <param name="Pressure">Pressure in pascals (Pa).</param>
/// <param name="Temperature">Temperature in kelvins (K).</param>
/// <param name="Gases">Gas-channel values at the voxel.</param>
public readonly record struct AtmosVoxelSnapshot(
    AtmosChunkVersion ChunkVersion,
    Int3 ChunkPosition,
    ushort LocalIndex,
    int RoomId,
    VoxelFaces BlockedFaces,
    float Permeability,
    [Quantity("volume")] [property: Quantity("volume")] CubicMetre GasVolume,
    [Quantity("pressure")] [property: Quantity("pressure")] Pascal Pressure,
    [Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature,
    VoxelGasSnapshot[] Gases);