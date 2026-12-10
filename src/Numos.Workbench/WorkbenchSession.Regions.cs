using System.Globalization;
using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.Workbench;

/// <summary>
///     One gas to add to every voxel of a region.
/// </summary>
/// <remarks>
///     Set exactly one of <paramref name="Moles" /> and <paramref name="PartialPressurePa" />.
/// </remarks>
/// <param name="GasId">A registered gas id.</param>
/// <param name="Moles">Moles added to each voxel.</param>
/// <param name="PartialPressurePa">
///     The partial pressure in pascals that the gas has in each voxel. The session converts it to moles with the ideal-gas
///     law `n = pV / (RT)`, using the gas volume of each voxel and the gas temperature.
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
    public VoxelBox? GetChunkBounds(AtmosSimulationId? simulation = null)
    {
        var target = RequireSimulation(simulation);
        var handles = target.GetChunkHandles();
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

        return new VoxelBox(
            new Int3(min.X * dimensions.X, min.Y * dimensions.Y, min.Z * dimensions.Z),
            new Int3(
                (max.X + 1) * dimensions.X - 1,
                (max.Y + 1) * dimensions.Y - 1,
                (max.Z + 1) * dimensions.Z - 1));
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
    ///         The session creates the missing chunks first when <see cref="RegionEdit.CreateChunks" /> is set. Each
    ///         created chunk adds one chunk operation to the replay.
    ///     </para>
    ///     <para>
    ///         The session then applies the other changes with one <see cref="AtmosSimulation.EditVoxelBox" /> call. The
    ///         call adds one operation to the replay for the whole region. The session writes one summary line to the log.
    ///     </para>
    ///     <para>
    ///         A partial pressure gives each air voxel `n = pV_i / (RT)` with its own gas volume `V_i`. The box call
    ///         adds the moles for the full <see cref="AtmosConfig.VoxelVolume" />, and the session then corrects each
    ///         voxel with occupied volume through its <see cref="IGasMixture" />. Each correction adds a replay operation.
    ///     </para>
    ///     <para>
    ///         A velocity sets the momentum of each air voxel to its gas mass times the velocity. The mass is
    ///         <c>sum(n_k M_k)</c> over the gases in the voxel after the other changes. Solid and void voxels and
    ///         voxels without gas ignore the velocity. The session wakes each chunk that gets momentum. Then it records
    ///         one <see cref="AtmosSimulation.WriteChunkData{T}" /> for each axis, for the span of voxel indices that
    ///         the box includes in the chunk. Voxels of that span outside the box keep their values.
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
            "Could not edit the region",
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
                long chunkCount = (long)(maxChunk.X - minChunk.X + 1) *
                                  (maxChunk.Y - minChunk.Y + 1) *
                                  (maxChunk.Z - minChunk.Z + 1);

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

                    for (int cz = minChunk.Z; cz <= maxChunk.Z; cz++)
                    for (int cy = minChunk.Y; cy <= maxChunk.Y; cy++)
                    for (int cx = minChunk.X; cx <= maxChunk.X; cx++)
                    {
                        var position = new Int3(cx, cy, cz);
                        if (!existing.Add(position))
                            continue;

                        var newChunk = target.CreateAndRegisterChunk(position);
                        target.SetChunkClassification(newChunk, new VoxelClassification(0));
                        created++;
                    }
                }

                // A chunk created above holds no gas, so removing gas from a box of new chunks only wakes them.
                bool clearGas = edit.ClearGas && created < chunkCount;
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
                    Gases = plan.Gases
                        .Where(static gas => gas.Moles > 0f)
                        .Select(static gas => new AtmosGasAmount(gas.GasId, gas.Moles))
                        .ToArray(),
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

                Info(DescribeRegionEdit(box, edit, result));
                return result;
            });
    }

    private readonly record struct RegionGasPlan(
        (int GasId, float Moles, float? PartialPressurePa)[] Gases,
        float GasTemperature,
        Vector3? Velocity);

    private RegionGasPlan PlanRegionGases(RegionEdit edit, AtmosConfig config)
    {
        if (edit.TemperatureK is { } temperature && (!float.IsFinite(temperature) || temperature < 0f))
            throw new ArgumentException("temperatureK must be finite and at least 0.");

        float gasTemperature = edit.GasTemperatureK ?? edit.TemperatureK ?? config.DefaultTemperatureFallback;
        var gases = edit.Gases ?? [];
        var planned = new (int GasId, float Moles, float? PartialPressurePa)[gases.Count];
        for (int index = 0; index < planned.Length; index++)
        {
            var gas = gases[index];
            if (gas.GasId < 0 || gas.GasId >= config.GasRegistry.Count)
                throw new ArgumentException($"No gas is registered with ID {gas.GasId}.");

            if (gas.Moles.HasValue == gas.PartialPressurePa.HasValue)
            {
                throw new ArgumentException(
                    $"Gas {gas.GasId} needs exactly one of moles and partialPressurePa.");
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

    // The box edit adds the moles of the full voxel volume to every voxel. This tops up or trims each partial-pressure
    // gas in the air voxels of the box whose gas volume differs, so they reach the requested partial pressure too. A
    // trim keeps the voxel's temperature, so a voxel that held gas at another temperature ends slightly off it.
    private static void FillOccupiedVoxels(AtmosSimulation target, VoxelBox box, RegionGasPlan plan)
    {
        if (!plan.Gases.Any(static gas => gas.PartialPressurePa > 0f))
            return;

        const AtmosChunkSnapshotFields fields = AtmosChunkSnapshotFields.OccupiedVolume |
                                                AtmosChunkSnapshotFields.VoxelClassification;

        float voxelVolume = target.Config.VoxelVolume;
        Int3 dimensions = target.ChunkDimensions;
        foreach (AtmosChunkHandle handle in target.GetChunkHandles())
        {
            var origin = new Int3(
                handle.Position.X * dimensions.X,
                handle.Position.Y * dimensions.Y,
                handle.Position.Z * dimensions.Z);
            var low = new Int3(
                Math.Max(box.Min.X - origin.X, 0),
                Math.Max(box.Min.Y - origin.Y, 0),
                Math.Max(box.Min.Z - origin.Z, 0));
            var high = new Int3(
                Math.Min(box.Max.X - origin.X, dimensions.X - 1),
                Math.Min(box.Max.Y - origin.Y, dimensions.Y - 1),
                Math.Min(box.Max.Z - origin.Z, dimensions.Z - 1));

            if (low.X > high.X || low.Y > high.Y || low.Z > high.Z)
                continue;

            if (!target.TryGetChunkSnapshot(handle, default, fields, out AtmosChunkSnapshot snapshot))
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

                IGasMixture mixture = target.GetVoxelGasMixture(handle, (ushort)index);
                foreach (var gas in plan.Gases)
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

    private static string DescribeRegionEdit(VoxelBox box, RegionEdit edit, RegionEditResult result)
    {
        var parts = new List<string>();
        if (edit.Classification is { } classification)
            parts.Add($"classification {classification}");

        if (edit.Displacement == GasDisplacement.Displace && edit.Classification == VoxelClassification.RoomSolid)
            parts.Add("pushing gas out");

        if (edit.BlockedFaces is { } faces)
            parts.Add($"blocked faces {VoxelFaceLabels.Format(faces)}");

        if (edit.Permeability is { } permeability)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"permeability {permeability:G6}"));

        if (edit.ClearGas)
            parts.Add("cleared gas");

        if (edit.TemperatureK is { } temperature)
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"temperature {temperature:G6} K"));

        if (edit.Gases is { Count: > 0 } gases)
            parts.Add($"{gases.Count} gas{(gases.Count == 1 ? string.Empty : "es")}");

        if (edit.Velocity is { } velocity)
        {
            parts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"velocity ({velocity.X:G6}, {velocity.Y:G6}, {velocity.Z:G6}) m/s"));
        }

        string what = parts.Count == 0 ? "no changes" : string.Join(", ", parts);
        string text = string.Create(
            CultureInfo.InvariantCulture,
            $"Edited region ({box.Min.X}, {box.Min.Y}, {box.Min.Z}) to ({box.Max.X}, {box.Max.Y}, {box.Max.Z}): " +
            $"{what}, {result.VoxelsEdited} voxels in {result.ChunksTouched} chunks");

        if (result.ChunksCreated > 0)
            text += $", {result.ChunksCreated} chunks created";

        if (result.VoxelsSkipped > 0)
            text += $", {result.VoxelsSkipped} voxels skipped outside chunks";

        if (result.SolidOrVoidVoxelsSkipped > 0)
            text += $", {result.SolidOrVoidVoxelsSkipped} solid or void voxels left without face data";

        return text + ".";
    }
}
