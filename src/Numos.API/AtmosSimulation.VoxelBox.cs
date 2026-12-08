using JetBrains.Annotations;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.API;

public sealed partial class AtmosSimulation
{
    /// <summary>
    ///     Edits every voxel of a box in global voxel coordinates and records one replay operation.
    /// </summary>
    /// <param name="min">The inclusive minimum corner, in global voxel coordinates.</param>
    /// <param name="max">The inclusive maximum corner, in global voxel coordinates.</param>
    /// <param name="edit">The changes to apply. See <see cref="AtmosVoxelBoxEdit" /> for the order.</param>
    /// <returns>Counts of edited and skipped voxels.</returns>
    /// <remarks>
    ///     <para>
    ///         A global voxel coordinate is the chunk grid position times the chunk dimensions, plus the local
    ///         coordinate. The box can span many chunks. Voxels in chunks that do not exist are skipped and counted in
    ///         <see cref="AtmosVoxelBoxEditResult.VoxelsSkipped" />. The edit never creates a chunk.
    ///     </para>
    ///     <para>
    ///         The result equals the same edit made with one per-voxel call for each part and voxel, except for the
    ///         cost. The edit takes the kernel lock once per box and records one operation, where the per-voxel calls
    ///         record one operation each. Blocked faces, permeability and gas removal do not change solid and void
    ///         voxels, but the per-voxel calls throw for them. <see cref="AtmosVoxelBoxEdit.Displacement" /> is the
    ///         other difference: the box pushes its gas only into voxels that are not in the box.
    ///     </para>
    ///     <para>
    ///         Numos validates the box and the edit before it changes any state. An invalid edit throws and leaves the
    ///         simulation and the recording as they were.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     <paramref name="min" /> exceeds <paramref name="max" /> on an axis, a gas ID is not registered, an amount is
    ///     not positive and finite, or a temperature is not finite or is negative. Or the blocked-face mask sets a bit
    ///     that is not in <see cref="VoxelFaces.All" />, or the permeability does not pass <see
    ///     cref="VoxelPermeability.IsValid" />. Or the displacement is not a <see cref="GasDisplacement" /> value, or
    ///     it is <see cref="GasDisplacement.Displace" /> without a classification.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A solver callback calls it during a tick with a solid <see cref="AtmosVoxelBoxEdit.Classification" /> and
    ///     <see cref="GasDisplacement.Displace" />. Numos changes nothing and records nothing.
    /// </exception>
    [PublicAPI]
    public AtmosVoxelBoxEditResult EditVoxelBox(Int3 min, Int3 max, in AtmosVoxelBoxEdit edit)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            if (edit.Displacement is not (GasDisplacement.Delete or GasDisplacement.Displace))
                throw new ArgumentException($"Unknown gas displacement {(byte)edit.Displacement}.", nameof(edit));

            if (edit.Displacement != GasDisplacement.Delete && edit.Classification is null)
                throw new ArgumentException("A gas displacement needs a classification.", nameof(edit));

            var parts = AtmosVoxelBoxParts.None;
            VoxelClassification classification = default;
            if (edit.Classification is { } assigned)
            {
                parts |= AtmosVoxelBoxParts.Classification;
                classification = assigned;
            }

            var blockedFaces = VoxelFaces.None;
            if (edit.BlockedFaces is { } faces)
            {
                parts |= AtmosVoxelBoxParts.BlockedFaces;
                blockedFaces = faces;
            }

            float permeability = 0f;
            if (edit.Permeability is { } assignedPermeability)
            {
                parts |= AtmosVoxelBoxParts.Permeability;
                permeability = assignedPermeability;
            }

            if (edit.ClearGas)
                parts |= AtmosVoxelBoxParts.ClearGas;

            float voxelTemperature = 0f;
            if (edit.TemperatureK is { } temperature)
            {
                parts |= AtmosVoxelBoxParts.Temperature;
                voxelTemperature = temperature;
            }

            var gases = edit.Gases is { Count: > 0 } list ? Array.AsReadOnly(list.ToArray()) : [];
            float gasTemperature = 0f;
            if (gases.Count > 0)
            {
                gasTemperature = edit.GasTemperatureK ??
                                 edit.TemperatureK ??
                                 _kernel.GetAtmosConfig().DefaultTemperatureFallback;
            }

            var counts = _kernel.EditVoxelBox(new EditVoxelBoxOperation(
                min,
                max,
                parts,
                classification,
                blockedFaces,
                permeability,
                voxelTemperature,
                gasTemperature,
                gases,
                edit.Displacement));

            return new AtmosVoxelBoxEditResult(
                counts.VoxelsEdited,
                counts.VoxelsSkipped,
                counts.ChunksTouched,
                counts.SolidOrVoidVoxelsSkipped);
        }
    }
}
