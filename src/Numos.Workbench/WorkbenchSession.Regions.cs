using System.Globalization;
using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;
using Numos.SimDrawer;

namespace Numos.Workbench;

/// <summary>
///     One gas to add to each air voxel of a region.
/// </summary>
/// <remarks>
///     Set exactly one of <paramref name="Moles" /> and <paramref name="PartialPressurePa" />.
/// </remarks>
/// <param name="GasId">A registered gas ID.</param>
/// <param name="Moles">Moles to add to each air voxel.</param>
/// <param name="PartialPressurePa">
///     The partial pressure in pascals for the gas to add. The session calculates the quantity with the ideal-gas
///     law `n = pV / (RT)` with each voxel's gas volume and the injection temperature.
/// </param>
public readonly record struct RegionGas(int GasId, float? Moles = null, float? PartialPressurePa = null);

/// <summary>
///     The changes <see cref="WorkbenchSession.EditRegion" /> applies to a box of voxels.
/// </summary>
/// <remarks>
///     The session applies the changes in this order: classification, blocked faces, permeability, gas removal,
///     temperature, gas injection, velocity.
/// </remarks>
/// <param name="CreateChunks">Whether to create missing chunks inside the box, with classification 0, first.</param>
/// <param name="Classification">The classification for every voxel, or <see langword="null" /> to keep it.</param>
/// <param name="Displacement">
///     What occurs to the gas of the air voxels that get a solid <paramref name="Classification" />.
///     <see cref="GasDisplacement.Displace" /> is possible only with a <paramref name="Classification" />. See
///     <see cref="AtmosVoxelBoxEdit.Displacement" />.
/// </param>
/// <param name="ClearGas">Whether to remove the gas from every voxel before anything is added.</param>
/// <param name="TemperatureK">The stored temperature for every voxel, or <see langword="null" /> to keep it.</param>
/// <param name="Gases">The gases to add to every voxel.</param>
/// <param name="GasTemperatureK">
///     The temperature of the added gas. It defaults to <paramref name="TemperatureK" />, then to
///     <see cref="AtmosConfig.DefaultTemperatureFallback" />.
/// </param>
/// <param name="Velocity">
///     The bulk velocity of the gas in every air voxel in metres per second (m/s), or <see langword="null" /> to keep
///     the momentum. The session stores momentum equal to the voxel's gas mass times the velocity, after all other
///     changes. A voxel with no gas keeps zero momentum.
/// </param>
/// <param name="BlockedFaces">
///     The blocked faces for each air voxel, or <see langword="null" /> to keep each mask. The session ignores solid
///     and void voxels and counts them in <see cref="RegionEditResult.SolidOrVoidVoxelsSkipped" />.
/// </param>
/// <param name="Permeability">
///     The permeability for each air voxel, in (0, 1], or <see langword="null" /> to keep each value. The session
///     ignores solid and void voxels, as for <paramref name="BlockedFaces" />.
/// </param>
public sealed record RegionEdit(
    bool CreateChunks = false,
    int? Classification = null,
    bool ClearGas = false,
    float? TemperatureK = null,
    IReadOnlyList<RegionGas>? Gases = null,
    float? GasTemperatureK = null,
    Vector3? Velocity = null,
    VoxelFaces? BlockedFaces = null,
    float? Permeability = null,
    GasDisplacement Displacement = GasDisplacement.Delete);

/// <summary>
///     What <see cref="WorkbenchSession.EditRegion" /> did.
/// </summary>
/// <param name="VoxelsEdited">Voxels inside the box and inside a chunk. Solid voxels ignore gas but still count.</param>
/// <param name="VoxelsSkipped">Voxels inside the box but outside every chunk.</param>
/// <param name="ChunksTouched">Chunks that hold edited voxels.</param>
/// <param name="ChunksCreated">Chunks the edit created.</param>
/// <param name="MolesPerVoxel">
///     The moles added to each voxel for each entry of <see cref="RegionEdit.Gases" />. For a partial pressure this is
///     the amount for the full <see cref="AtmosConfig.VoxelVolume" />, and a voxel with occupied volume gets the amount
///     for its gas volume.
/// </param>
/// <param name="VelocityVoxels">The voxels that received momentum from <see cref="RegionEdit.Velocity" />.</param>
/// <param name="SolidOrVoidVoxelsSkipped">
///     Solid and void voxels that <see cref="RegionEdit.BlockedFaces" /> or <see cref="RegionEdit.Permeability" /> did
///     not change, counted after the classification change.
/// </param>
public sealed record RegionEditResult(
    long VoxelsEdited,
    long VoxelsSkipped,
    int ChunksTouched,
    int ChunksCreated,
    IReadOnlyList<float> MolesPerVoxel,
    long VelocityVoxels = 0,
    long SolidOrVoidVoxelsSkipped = 0);

public sealed partial class WorkbenchSession
{
    private const int MaximumCreatedChunksPerEdit = 1_000_000;

    /// <summary>
    ///     Converts a partial pressure to moles for one voxel with the ideal-gas law.
    /// </summary>
    /// <remarks>
    ///     The result is `n = pV / (RT)`. The session reads `V` from <see cref="AtmosConfig.VoxelVolume" /> through
    ///     <see cref="AtmosConfig.PressurePerMoleKelvin" />, which equals `R / V`.
    /// </remarks>
    /// <param name="partialPressurePa">The partial pressure in pascals. It must be finite and not negative.</param>
    /// <param name="temperatureK">The gas temperature in kelvins. It must be finite and positive.</param>
    /// <returns>The moles in one voxel.</returns>
    /// <exception cref="ArgumentOutOfRangeException">An argument is outside its range.</exception>
    public float PartialPressureToMoles(float partialPressurePa, float temperatureK)
    {
        if (!float.IsFinite(partialPressurePa) || partialPressurePa < 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(partialPressurePa),
                "The partial pressure must be finite and at least 0 Pa.");
        }

        if (!float.IsFinite(temperatureK) || temperatureK <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(temperatureK),
                "The gas temperature must be finite and above 0 K.");
        }

        return partialPressurePa / (RequireConfig().PressurePerMoleKelvin * temperatureK);
    }

    /// <summary>
    ///     Gets the global box that covers every chunk of a simulation.
    /// </summary>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>The box, or <see langword="null" /> when the simulation has no chunks.</returns>
    /// <exception cref="OverflowException">A corner is outside the range of global voxel coordinates.</exception>
    public VoxelBox? GetChunkBounds(AtmosSimulationId? simulation = null)
    {
        return GetVoxelBounds(simulation, null);
    }

    private VoxelBox? GetVoxelBounds(AtmosSimulationId? simulation, (SliceAxis Axis, int Index)? slice)
    {
        var target = RequireSimulation(simulation);
        AtmosChunkHandle[] handles = target.GetChunkHandles();
        if (handles.Length == 0)
            return null;

        var dimensions = target.ChunkDimensions;
        var min = handles[0].Position;
        var max = min;
        foreach (var handle in handles)
        {
            var position = handle.Position;
            min = new Int3(Math.Min(min.X, position.X), Math.Min(min.Y, position.Y), Math.Min(min.Z, position.Z));
            max = new Int3(Math.Max(max.X, position.X), Math.Max(max.Y, position.Y), Math.Max(max.Z, position.Z));
        }

        var x = Bounds(SliceAxis.X, min.X, max.X, dimensions.X);
        var y = Bounds(SliceAxis.Y, min.Y, max.Y, dimensions.Y);
        var z = Bounds(SliceAxis.Z, min.Z, max.Z, dimensions.Z);
        return new VoxelBox(new Int3(x.Min, y.Min, z.Min), new Int3(x.Max, y.Max, z.Max));

        (int Min, int Max) Bounds(SliceAxis axis, int first, int last, int length)
        {
            long low = (long)first * length;
            long high = ((long)last + 1) * length - 1;
            if (slice is not { } plane || plane.Axis != axis)
                return (checked((int)low), checked((int)high));

            int index = plane.Index;
            if (index < low || index > high)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(index),
                    $"Slice index {index} is outside the chunk bounds {low} to {high}.");
            }

            return (index, index);
        }
    }

    /// <summary>
    ///     Edits every voxel of a global box.
    /// </summary>
    /// <param name="box">The inclusive box in global voxel coordinates.</param>
    /// <param name="edit">The changes to apply.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>Counts of edited and skipped voxels.</returns>
    /// <remarks>
    ///     <para>
    ///         The session creates the missing chunks first when <see cref="RegionEdit.CreateChunks" /> is set. The
    ///         other changes follow in the order that <see cref="RegionEdit" /> gives.
    ///     </para>
    ///     <para>
    ///         A partial pressure sets how many moles to add at the injection temperature and the voxel's gas volume.
    ///         The session keeps the existing gas unless the edit clears it or changes the voxel to solid or void.
    ///         The gases mix, so the partial pressure after the edit can be different from the value in the edit.
    ///     </para>
    ///     <para>
    ///         A velocity sets the momentum of each air voxel to its gas mass times the velocity. The mass is
    ///         <c>sum(n_k M_k)</c> over the gases in the voxel after the other changes. Solid and void voxels and
    ///         voxels without gas ignore the velocity. The session wakes each chunk that gets momentum.
    ///     </para>
    ///     <para>
    ///         The session validates the edit before it changes anything. A failure while it creates chunks leaves the
    ///         chunks created so far.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The box, a gas, a temperature, a pressure, the blocked faces, the permeability, or the displacement is
    ///     invalid.
    /// </exception>
    /// <exception cref="InvalidOperationException">Edits are blocked, or the edit would create too many chunks.</exception>
    public RegionEditResult EditRegion(VoxelBox box, RegionEdit edit, AtmosSimulationId? simulation = null)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return Guard(
            $"Could not edit region {FormatChunk(box.Min)} to {FormatChunk(box.Max)}{DescribeSimulationTarget(simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                var config = RequireConfig();
                box.ThrowIfInvalid();
                if (edit.Displacement is not (GasDisplacement.Delete or GasDisplacement.Displace))
                    throw new ArgumentException($"Unknown gas displacement {(byte)edit.Displacement}.");

                if (edit.Displacement != GasDisplacement.Delete && edit.Classification is null)
                    throw new ArgumentException("A gas displacement needs a classification.");

                var plan = PlanRegionGases(edit, config);
                var dimensions = target.ChunkDimensions;
                var minChunk = VoxelBox.SplitGlobal(box.Min, dimensions, out _);
                var maxChunk = VoxelBox.SplitGlobal(box.Max, dimensions, out _);
                Int128 chunkCount = VoxelBox.Count(minChunk, maxChunk);

                if (edit.CreateChunks && chunkCount > MaximumCreatedChunksPerEdit)
                {
                    throw new InvalidOperationException(
                        $"The region spans {chunkCount} chunks. Creating more than {MaximumCreatedChunksPerEdit} " +
                        "chunks in one edit is not allowed.");
                }

                int created = 0;
                if (edit.CreateChunks)
                {
                    var existing = new HashSet<Int3>();
                    foreach (var handle in target.GetChunkHandles())
                        existing.Add(handle.Position);

                    for (long cz = minChunk.Z; cz <= maxChunk.Z; cz++)
                    for (long cy = minChunk.Y; cy <= maxChunk.Y; cy++)
                    for (long cx = minChunk.X; cx <= maxChunk.X; cx++)
                    {
                        var position = new Int3((int)cx, (int)cy, (int)cz);
                        if (!existing.Add(position))
                            continue;

                        var newChunk = target.CreateAndRegisterChunk(position);
                        target.SetChunkClassification(newChunk, new VoxelClassification(0));
                        created++;
                    }
                }

                // A chunk created above holds no gas, so removing gas from a box of new chunks only wakes them.
                bool clearGas = edit.ClearGas && created < chunkCount;
                var gases = plan.Gases
                    .Where(static gas => gas.Moles > 0f)
                    .Select(static gas => new AtmosGasAmount(gas.GasId, gas.Moles))
                    .ToArray();
                var boxEdit = new AtmosVoxelBoxEdit
                {
                    Classification = edit.Classification is { } classification
                        ? new VoxelClassification(classification)
                        : null,
                    Displacement = edit.Displacement,
                    BlockedFaces = edit.BlockedFaces,
                    Permeability = edit.Permeability,
                    ClearGas = clearGas,
                    TemperatureK = edit.TemperatureK,
                    Gases = gases,
                    GasTemperatureK = plan.GasTemperature
                };

                var applied = target.EditVoxelBox(box.Min, box.Max, boxEdit);
                FillOccupiedVoxels(target, box, plan);
                long edited = applied.VoxelsEdited;
                long skipped = applied.VoxelsSkipped;
                long velocityVoxels = plan.Velocity is { } velocity ? NumosToolDefaults.ApplyVelocity(target, box, velocity) : 0;
                int touched = applied.ChunksTouched;

                var result = new RegionEditResult(
                    edited,
                    skipped,
                    touched,
                    created,
                    plan.Gases.Select(static gas => gas.Moles).ToArray(),
                    velocityVoxels,
                    applied.SolidOrVoidVoxelsSkipped);

                long airVoxels = clearGas || gases.Length > 0
                    ? CountRegionAirVoxels(target, box, edit, result)
                    : edited - result.SolidOrVoidVoxelsSkipped;
                Info(DescribeRegionEdit(box, edit, result, target.Id, airVoxels, clearGas, gases.Length));
                return result;
            });
    }

    private RegionGasPlan PlanRegionGases(RegionEdit edit, AtmosConfig config)
    {
        if (edit.TemperatureK is { } temperature && (!float.IsFinite(temperature) || temperature < 0f))
            throw new ArgumentException("temperatureK must be finite and at least 0.");

        float gasTemperature = edit.GasTemperatureK ?? edit.TemperatureK ?? config.DefaultTemperatureFallback;
        IReadOnlyList<RegionGas> gases = edit.Gases ?? [];
        var planned = new (int GasId, float Moles, float? PartialPressurePa)[gases.Count];
        for (int index = 0; index < planned.Length; index++)
        {
            var gas = gases[index];
            if (gas.GasId < 0 || gas.GasId >= config.GasRegistry.Count)
                throw new ArgumentException($"No gas is registered with ID {gas.GasId}.");

            if (gas.Moles.HasValue == gas.PartialPressurePa.HasValue)
            {
                throw new ArgumentException($"Gas {gas.GasId} needs exactly one of moles and partialPressurePa.");
            }

            float moles;
            if (gas.Moles is { } explicitMoles)
            {
                if (!float.IsFinite(explicitMoles) || explicitMoles < 0f)
                    throw new ArgumentException($"Gas {gas.GasId} moles must be finite and at least 0.");

                moles = explicitMoles;
            }
            else
            {
                moles = PartialPressureToMoles(gas.PartialPressurePa!.Value, gasTemperature);
            }

            planned[index] = (gas.GasId, moles, gas.PartialPressurePa);
        }

        if (planned.Length > 0 && (!float.IsFinite(gasTemperature) || gasTemperature < 0f))
            throw new ArgumentException("gasTemperatureK must be finite and at least 0.");

        if (edit.Velocity is { } velocity &&
            (!float.IsFinite(velocity.X) || !float.IsFinite(velocity.Y) || !float.IsFinite(velocity.Z)))
        {
            throw new ArgumentException("velocity components must be finite.");
        }

        if (edit.BlockedFaces is { } faces && !VoxelFaceDirections.IsValid(faces))
            throw new ArgumentException($"blockedFaces must be a mask from 0 to {(int)VoxelFaces.All}.");

        if (edit.Permeability is { } permeability && !VoxelPermeability.IsValid(permeability))
            throw new ArgumentException("permeability must be a normal number above 0 and at most 1.");

        return new RegionGasPlan(planned, gasTemperature, edit.Velocity);
    }

    // The box edit uses the full voxel volume. Correct its added quantity for air voxels with a different gas volume.
    // The calculation uses the injection temperature, but AdjustMoles removes gas at the mixed temperature.
    private static void FillOccupiedVoxels(AtmosSimulation target, VoxelBox box, RegionGasPlan plan)
    {
        if (!plan.Gases.Any(static gas => gas.PartialPressurePa > 0f))
            return;

        const AtmosChunkSnapshotFields fields = AtmosChunkSnapshotFields.OccupiedVolume |
                                                AtmosChunkSnapshotFields.VoxelClassification;

        float voxelVolume = target.Config.VoxelVolume;
        var dimensions = target.ChunkDimensions;
        foreach (var handle in target.GetChunkHandles())
        {
            if (!box.TryGetLocalBounds(handle.Position, dimensions, out var low, out var high))
                continue;

            if (!target.TryGetChunkSnapshot(handle, default, fields, out var snapshot))
                continue;

            for (int z = low.Z; z <= high.Z; z++)
            for (int y = low.Y; y <= high.Y; y++)
            for (int x = low.X; x <= high.X; x++)
            {
                int index = x + dimensions.X * (y + dimensions.Y * z);
                int room = snapshot.VoxelRoomMap[index];
                if (room == VoxelClassification.RoomSolid ||
                    room == VoxelClassification.RoomVoid ||
                    snapshot.HostOccupiedVolume[index] == 0f && snapshot.StageOccupiedVolume[index] == 0f)
                    continue;

                float gasVolume = target.GetVoxelGasVolume(handle, (ushort)index);
                if (gasVolume == voxelVolume)
                    continue;

                var mixture = target.GetVoxelGasMixture(handle, (ushort)index);
                foreach ((int GasId, float Moles, float? PartialPressurePa) gas in plan.Gases)
                {
                    if (gas.PartialPressurePa is not { } pressure || !(pressure > 0f))
                        continue;

                    float moles = pressure / (AtmosPhysicalConstants.MolarGasConstant / gasVolume * plan.GasTemperature);
                    float delta = moles - gas.Moles;
                    if (delta > 0f)
                        mixture.AddGas(gas.GasId, delta, plan.GasTemperature);
                    else if (delta < 0f)
                        mixture.AdjustMoles(gas.GasId, delta);
                }
            }
        }
    }

    private static long CountRegionAirVoxels(
        AtmosSimulation target,
        VoxelBox box,
        RegionEdit edit,
        RegionEditResult result)
    {
        if (edit.Classification is { } classification)
            return VoxelFaceData.IsAirRoom(classification) ? result.VoxelsEdited : 0;

        if (edit.BlockedFaces.HasValue || edit.Permeability.HasValue)
            return result.VoxelsEdited - result.SolidOrVoidVoxelsSkipped;

        long count = 0;
        var dimensions = target.ChunkDimensions;
        foreach (var handle in target.GetChunkHandles())
        {
            if (!box.TryGetLocalBounds(handle.Position, dimensions, out var low, out var high))
                continue;

            if (!target.TryGetChunkSnapshot(handle, default, AtmosChunkSnapshotFields.VoxelClassification, out var snapshot))
                continue;

            for (int z = low.Z; z <= high.Z; z++)
            for (int y = low.Y; y <= high.Y; y++)
            {
                int row = dimensions.X * (y + dimensions.Y * z);
                for (int x = low.X; x <= high.X; x++)
                {
                    if (VoxelFaceData.IsAirRoom(snapshot.VoxelRoomMap[row + x]))
                        count++;
                }
            }
        }

        return count;
    }

    private string DescribeRegionEdit(
        VoxelBox box,
        RegionEdit edit,
        RegionEditResult result,
        AtmosSimulationId simulation,
        long airVoxels,
        bool clearedGas,
        int gasDoses)
    {
        var parts = new List<string>();
        long covered = result.VoxelsEdited;
        long nonAir = covered - airVoxels;
        if (edit.Classification is { } classification)
        {
            parts.Add($"Set classification {classification}{DescribeDisplacement(classification, edit.Displacement)}" +
                      $" for {VoxelCount(covered)}.");
        }

        if (edit.BlockedFaces is { } faces)
            parts.Add(DescribeAirRegionEdit("Blocked faces", VoxelFaceLabels.Format(faces), airVoxels, nonAir));

        if (edit.Permeability is { } permeability)
        {
            parts.Add(DescribeAirRegionEdit(
                "Permeability", permeability.ToString("G6", CultureInfo.InvariantCulture), airVoxels, nonAir));
        }

        if (edit.ClearGas)
        {
            parts.Add(clearedGas
                ? DescribeAirRegionEdit("Gas removal", null, airVoxels, nonAir)
                : $"Gas removal skipped for {VoxelCount(covered)}. New chunks start empty.");
        }

        if (edit.TemperatureK is { } temperature)
            parts.Add(FormattableString.Invariant($"Set temperature to {temperature:G6} K for {VoxelCount(covered)}."));

        if (gasDoses > 0)
        {
            string types = $"{gasDoses} gas {(gasDoses == 1 ? "dose" : "doses")} per voxel";
            parts.Add(DescribeAirRegionEdit("Gas injection", types, airVoxels, nonAir));
        }
        else if (edit.Gases is { Count: > 0 })
        {
            parts.Add($"Gas injection skipped for {VoxelCount(covered)}. All gas amounts were zero.");
        }

        if (edit.Velocity is { } velocity)
        {
            long written = result.VelocityVoxels;
            string value = FormattableString.Invariant($"({velocity.X:G6}, {velocity.Y:G6}, {velocity.Z:G6}) m/s");
            parts.Add(written > 0
                ? $"Set velocity to {value} for {VoxelCount(written)}. Skipped {VoxelCount(covered - written)}."
                : $"Velocity skipped for {VoxelCount(covered)}.");
        }

        if (result.ChunksCreated > 0)
            parts.Add($"Created {result.ChunksCreated} {(result.ChunksCreated == 1 ? "chunk" : "chunks")}.");

        if (result.VoxelsSkipped > 0)
            parts.Add($"Skipped {VoxelCount(result.VoxelsSkipped)} outside chunks.");

        string region = $"Region {FormatChunk(box.Min)} to {FormatChunk(box.Max)}{DescribeSimulationTarget(simulation)}.";
        return parts.Count > 0 ? $"{region} {string.Join(" ", parts)}" : $"{region} No edits requested.";
    }

    private static string DescribeAirRegionEdit(string operation, string? value, long applied, long nonAir)
    {
        if (applied == 0)
            return $"{operation} skipped for {VoxelCount(nonAir)}" + (nonAir > 0 ? " (solid or void)." : ".");

        string detail = value is null ? string.Empty : $" ({value})";
        string skipped = nonAir > 0 ? $" Skipped {VoxelCount(nonAir)} (solid or void)." : string.Empty;
        return $"{operation}{detail} applied to {VoxelCount(applied)}." + skipped;
    }

    private readonly record struct RegionGasPlan(
        (int GasId, float Moles, float? PartialPressurePa)[] Gases,
        float GasTemperature,
        Vector3? Velocity);
}
