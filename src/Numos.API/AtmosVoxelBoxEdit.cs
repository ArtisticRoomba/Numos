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
///         Each part is optional. Numos applies the selected parts to each chunk in this order: classification,
///         blocked faces, permeability, gas removal, voxel temperature, gas injection.
///     </para>
///     <para>
///         Blocked faces, permeability, gas removal and gas injection do not change solid and void voxels.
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
    ///     A solid or void classification removes the gas of the voxel and resets its element of each field that clears
    ///     on vacuum (<see cref="ChunkField{T}.ClearOnVacuum" />). As an alternative, a solid classification can push
    ///     the gas into the voxels around the box (<see cref="Displacement" />). A voxel that changes between air,
    ///     solid and void wakes the chunk, and the sleeping neighbor chunk across each face that the voxel is on.
    /// </remarks>
    public VoxelClassification? Classification { get; init; }

    /// <summary>
    ///     Gets what occurs to the gas of the air voxels that a solid <see cref="Classification" /> changes. The
    ///     default is <see cref="GasDisplacement.Delete" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Numos reads it only when <see cref="Classification" /> is solid, and
    ///         <see cref="AtmosSimulation.EditVoxelBox" /> rejects <see cref="GasDisplacement.Displace" /> without a
    ///         classification. With <see cref="GasDisplacement.Displace" />, Numos collects the gas of all of the box
    ///         before it changes a voxel. After all other parts run, it divides that gas between the voxels immediately
    ///         adjacent to the box, also across chunk edges. No voxel of the box receives gas, so the gas parts of the
    ///         same edit do not change it.
    ///     </para>
    ///     <para>
    ///         Each air voxel adjacent to the box that has an open face with the box gets a part in proportion to the
    ///         face factors of those faces. Numos deletes the part of a void voxel. Numos also deletes the gas from a
    ///         part of the box that touches no open face.
    ///     </para>
    /// </remarks>
    public GasDisplacement Displacement { get; init; }

    /// <summary>
    ///     Gets the blocked faces to store in each air voxel, or <see langword="null" /> to keep the mask of each
    ///     voxel.
    /// </summary>
    /// <remarks>
    ///     The part applies after <see cref="Classification" />. It does not change solid and void voxels, and counts
    ///     them in <see cref="AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped" />. Thus, if you set faces on a room
    ///     with walls, the walls stay without a mask. A changed mask wakes the chunk, and the sleeping neighbor chunk
    ///     across each changed face on the chunk edge. The mask must not set a bit that is not in <see
    ///     cref="VoxelFaces.All" />.
    /// </remarks>
    public VoxelFaces? BlockedFaces { get; init; }

    /// <summary>
    ///     Gets the permeability to store in each air voxel, or <see langword="null" /> to keep the value of each
    ///     voxel.
    /// </summary>
    /// <remarks>
    ///     The part applies after <see cref="BlockedFaces" />. It does not change solid and void voxels, as that part
    ///     does not, and a voxel that the two parts do not change counts one time in <see
    ///     cref="AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped" />. A changed value wakes the chunk, and the
    ///     sleeping neighbor chunk across each chunk edge that the voxel is on.
    ///     The value must pass <see cref="VoxelPermeability.IsValid" />.
    /// </remarks>
    public float? Permeability { get; init; }

    /// <summary>
    ///     Gets whether to remove the gas from every air voxel before Numos adds any.
    /// </summary>
    /// <remarks>
    ///     Removal keeps the stored temperature. It resets the element of the voxel in each field that clears on vacuum
    ///     (<see cref="ChunkField{T}.ClearOnVacuum" />), also when the same edit adds gas again.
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
///     Solid and void voxels that <see cref="AtmosVoxelBoxEdit.BlockedFaces" /> or <see
///     cref="AtmosVoxelBoxEdit.Permeability" /> did not change, counted after the classification part. A voxel counts
///     one time. The value is zero when the edit sets no blocked faces and no permeability.
/// </param>
[PublicAPI]
public readonly record struct AtmosVoxelBoxEditResult(
    long VoxelsEdited,
    long VoxelsSkipped,
    int ChunksTouched,
    long SolidOrVoidVoxelsSkipped);
