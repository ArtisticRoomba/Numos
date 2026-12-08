using JetBrains.Annotations;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;

namespace Numos.API;

/// <summary>
///     The changes <see cref="AtmosSimulation.EditVoxelBox" /> applies to a box of voxels.
/// </summary>
/// <remarks>
///     <para>
///         Every part is optional. Numos applies the selected parts to each chunk in this order: classification,
///         blocked faces, permeability, gas removal, voxel temperature, gas injection.
///     </para>
///     <para>
///         Blocked faces, permeability, gas removal and gas injection skip solid and void voxels.
///     </para>
/// </remarks>
/// <example>
///     Fill a box with air at 293.15 K:
///     <code>
///     simulation.EditVoxelBox(min, max, new AtmosVoxelBoxEdit
///     {
///         Gases = [new AtmosGasAmount(airId, 0.04f)],
///         GasTemperatureK = 293.15f
///     });
///     </code>
/// </example>
[PublicAPI]
public readonly record struct AtmosVoxelBoxEdit
{
    /// <summary>
    ///     Gets the classification to assign to every voxel, or <see langword="null" /> to keep the classification.
    /// </summary>
    /// <remarks>
    ///     A solid or void classification removes the gas of the voxel and resets its element of every field that clears
    ///     on vacuum (<see cref="ChunkField{T}.ClearOnVacuum" />). A solid classification can push the gas into the
    ///     voxels around the box instead (<see cref="Displacement" />). A voxel that changes between air, solid and
    ///     void wakes the chunk, and the sleeping neighbour chunk across each face that it sits on.
    /// </remarks>
    public VoxelClassification? Classification { get; init; }

    /// <summary>
    ///     Gets what happens to the gas of the air voxels that a solid <see cref="Classification" /> covers. The default
    ///     is <see cref="GasDisplacement.Delete" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Numos reads it only when <see cref="Classification" /> is solid, and
    ///         <see cref="AtmosSimulation.EditVoxelBox" /> rejects <see cref="GasDisplacement.Displace" /> without a
    ///         classification. With <see cref="GasDisplacement.Displace" />, Numos pools the gas of the whole box
    ///         before it changes any voxel. It shares that gas among the voxels just outside the box, across chunk edges too, after every
    ///         other part has run. No voxel of the box receives gas, so the gas parts of the same edit do not see it.
    ///     </para>
    ///     <para>
    ///         Each air voxel outside the box that shares an open face with the box gets a share in proportion to the
    ///         face factors it shares. A void voxel's share is lost. Gas from a part of the box that touches no open
    ///         face is deleted.
    ///     </para>
    /// </remarks>
    public GasDisplacement Displacement { get; init; }

    /// <summary>
    ///     Gets the blocked faces to store in every air voxel, or <see langword="null" /> to keep each voxel's mask.
    /// </summary>
    /// <remarks>
    ///     The part applies after <see cref="Classification" />. It skips solid and void voxels and counts them in
    ///     <see cref="AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped" />, so painting faces over a room with walls
    ///     leaves the walls without a mask. A changed mask wakes the chunk, and the sleeping neighbour chunk across
    ///     each changed face on the chunk edge. The mask must not set a bit outside <see cref="VoxelFaces.All" />.
    /// </remarks>
    public VoxelFaces? BlockedFaces { get; init; }

    /// <summary>
    ///     Gets the permeability to store in every air voxel, or <see langword="null" /> to keep each voxel's value.
    /// </summary>
    /// <remarks>
    ///     The part applies after <see cref="BlockedFaces" />. It skips solid and void voxels like that part does, and a
    ///     voxel that both parts skip counts once in <see cref="AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped" />.
    ///     A changed value wakes the chunk, and the sleeping neighbour chunk across each chunk edge the voxel sits on.
    ///     The value must pass <see cref="VoxelPermeability.IsValid" />.
    /// </remarks>
    public float? Permeability { get; init; }

    /// <summary>
    ///     Gets whether to remove the gas from every air voxel before Numos adds any.
    /// </summary>
    /// <remarks>
    ///     Removal keeps the stored temperature. It resets the voxel's element of every field that clears on vacuum
    ///     (<see cref="ChunkField{T}.ClearOnVacuum" />), even when the same edit adds gas back.
    /// </remarks>
    public bool ClearGas { get; init; }

    /// <summary>
    ///     Gets the stored temperature, in kelvins, for every voxel, or <see langword="null" /> to keep it.
    /// </summary>
    /// <remarks>
    ///     The value must be finite and at least 0. Numos refreshes the cached pressure of each voxel and wakes the chunk.
    /// </remarks>
    public float? TemperatureK { get; init; }

    /// <summary>
    ///     Gets the gases to add to every air voxel, in injection order, or <see langword="null" /> for none.
    /// </summary>
    /// <remarks>
    ///     Each amount must be positive and finite, and each gas ID must be registered. Numos mixes the gas into each
    ///     voxel exactly as <see cref="AtmosSimulation.AddGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" />
    ///     does.
    /// </remarks>
    public IReadOnlyList<AtmosGasAmount>? Gases { get; init; }

    /// <summary>
    ///     Gets the temperature of the added gas, in kelvins.
    /// </summary>
    /// <remarks>
    ///     The default is <see cref="TemperatureK" />, then <see cref="AtmosConfigSnapshot.DefaultTemperatureFallback" />.
    ///     The value must be finite and at least 0.
    /// </remarks>
    public float? GasTemperatureK { get; init; }
}

/// <summary>
///     What <see cref="AtmosSimulation.EditVoxelBox" /> did.
/// </summary>
/// <param name="VoxelsEdited">Voxels of the box inside an existing chunk. Solid voxels count.</param>
/// <param name="VoxelsSkipped">Voxels of the box outside every chunk.</param>
/// <param name="ChunksTouched">Existing chunks that intersect the box.</param>
/// <param name="SolidOrVoidVoxelsSkipped">
///     Solid and void voxels that <see cref="AtmosVoxelBoxEdit.BlockedFaces" /> or
///     <see cref="AtmosVoxelBoxEdit.Permeability" /> skipped, counted after the classification part. A voxel counts once.
///     Zero when the edit sets neither.
/// </param>
[PublicAPI]
public readonly record struct AtmosVoxelBoxEditResult(
    long VoxelsEdited,
    long VoxelsSkipped,
    int ChunksTouched,
    long SolidOrVoidVoxelsSkipped);
