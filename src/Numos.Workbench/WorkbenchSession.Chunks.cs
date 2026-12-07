using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.SimDrawer;

namespace Numos.Workbench;

/// <summary>
///     Names one voxel by its chunk position and local index, without a chunk generation.
/// </summary>
/// <param name="ChunkPosition">The chunk position in the simulation's chunk grid.</param>
/// <param name="LocalIndex">The voxel index inside the chunk, as `x + width * (y + height * z)`.</param>
public readonly record struct VoxelCell(Int3 ChunkPosition, ushort LocalIndex)
{
    /// <summary>
    ///     Drops the chunk generation from a drawing-layer address.
    /// </summary>
    public static VoxelCell From(VoxelAddress address)
    {
        return new VoxelCell(address.Chunk.Position, address.LocalIndex);
    }
}

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Creates and registers a chunk, then gives it a uniform classification.
    /// </summary>
    /// <param name="position">The chunk position.</param>
    /// <param name="classification">The room id for every voxel. 0 is unassigned.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>A handle to the new chunk.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The position or classification is invalid.</exception>
    /// <exception cref="InvalidOperationException">The chunk already exists or edits are blocked.</exception>
    public AtmosChunkHandle AddChunk(Int3 position, int classification = 0, AtmosSimulationId? simulation = null)
    {
        return Guard(
            $"Could not add chunk {FormatChunk(position)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                var chunk = target.CreateAndRegisterChunk(position);
                target.SetChunkClassification(chunk, new VoxelClassification(classification));
                Info($"Added chunk {FormatChunk(position)}.");
                return chunk;
            });
    }

    /// <summary>
    ///     Unregisters a chunk.
    /// </summary>
    /// <returns><see langword="true" /> when the chunk existed.</returns>
    public bool RemoveChunk(Int3 position, AtmosSimulationId? simulation = null)
    {
        return Guard(
            $"Could not remove chunk {FormatChunk(position)}",
            () =>
            {
                ThrowIfInspecting();
                bool removed = RequireSimulation(simulation).UnregisterChunk(new AtmosChunkHandle(position));
                if (removed)
                    Info($"Removed chunk {FormatChunk(position)}.");
                else
                    Warn($"Chunk {FormatChunk(position)} no longer exists.");

                return removed;
            });
    }

    /// <summary>
    ///     Replaces the outer faces of a chunk with solid walls.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void SealChunk(Int3 position, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not seal chunk {FormatChunk(position)}",
            () =>
            {
                ThrowIfInspecting();
                RequireSimulation(simulation)
                    .SetChunkBoundaryClassification(new AtmosChunkHandle(position), VoxelClassification.RoomSolid);

                Info($"Sealed chunk {FormatChunk(position)} with solid outer faces.");
            });
    }

    /// <summary>
    ///     Wakes a sleeping chunk.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void WakeChunk(Int3 position, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not wake chunk {FormatChunk(position)}",
            () =>
            {
                ThrowIfInspecting();
                RequireSimulation(simulation).WakeChunk(new AtmosChunkHandle(position));
                Info($"Woke chunk {FormatChunk(position)}.");
            });
    }

    /// <summary>
    ///     Puts a chunk to sleep so the solver skips it until something wakes it.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void SleepChunk(Int3 position, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not sleep chunk {FormatChunk(position)}",
            () =>
            {
                ThrowIfInspecting();
                RequireSimulation(simulation).SleepChunk(new AtmosChunkHandle(position));
                Info($"Slept chunk {FormatChunk(position)}.");
            });
    }

    /// <summary>
    ///     Sets the classification of every voxel in a chunk.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The classification is invalid.</exception>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void FillChunk(Int3 position, int classification, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not fill chunk {FormatChunk(position)}",
            () =>
            {
                ThrowIfInspecting();
                RequireSimulation(simulation)
                    .SetChunkClassification(new AtmosChunkHandle(position), new VoxelClassification(classification));

                Info($"Filled chunk {FormatChunk(position)} with classification {classification}.");
            });
    }

    /// <summary>
    ///     Builds a <see cref="VoxelCell" /> from local coordinates.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The coordinates are outside the chunk.</exception>
    public VoxelCell GetCell(Int3 chunkPosition, int x, int y, int z, AtmosSimulationId? simulation = null)
    {
        var dimensions = RequireSimulation(simulation).ChunkDimensions;
        if (x < 0 || x >= dimensions.X || y < 0 || y >= dimensions.Y || z < 0 || z >= dimensions.Z)
        {
            throw new ArgumentOutOfRangeException(
                nameof(x),
                $"Voxel ({x}, {y}, {z}) is outside a {dimensions.X} x {dimensions.Y} x {dimensions.Z} chunk.");
        }

        return new VoxelCell(chunkPosition, checked((ushort)(x + dimensions.X * (y + dimensions.Y * z))));
    }

    /// <summary>
    ///     Sets the classification of one voxel.
    /// </summary>
    public void SetVoxelClassification(
        VoxelCell cell,
        int classification,
        AtmosSimulationId? simulation = null)
    {
        SetVoxelClassification([cell], classification, simulation);
    }

    /// <summary>
    ///     Sets the classification of each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     The edit stops at the first failure. Voxels edited before it keep the new value.
    /// </remarks>
    public int SetVoxelClassification(
        IEnumerable<VoxelCell> cells,
        int classification,
        AtmosSimulationId? simulation = null)
    {
        return EditVoxels(
            cells,
            simulation,
            $"Set classification {classification}",
            (target, cell) => target.SetVoxelClassification(
                new AtmosChunkHandle(cell.ChunkPosition),
                cell.LocalIndex,
                new VoxelClassification(classification)));
    }

    /// <summary>
    ///     Sets the temperature of one voxel.
    /// </summary>
    public void SetVoxelTemperature(VoxelCell cell, float temperature, AtmosSimulationId? simulation = null)
    {
        SetVoxelTemperature([cell], temperature, simulation);
    }

    /// <summary>
    ///     Sets the temperature of each distinct voxel in <paramref name="cells" />, in kelvins.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    public int SetVoxelTemperature(
        IEnumerable<VoxelCell> cells,
        float temperature,
        AtmosSimulationId? simulation = null)
    {
        return EditVoxels(
            cells,
            simulation,
            $"Set temperature to {temperature:F1} K for",
            (target, cell) => target.SetVoxelTemperature(
                new AtmosChunkHandle(cell.ChunkPosition),
                cell.LocalIndex,
                temperature));
    }

    /// <summary>
    ///     Writes a run of elements into a chunk's storage for a rollback chunk field, then wakes the chunk.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="chunk">The chunk's grid position.</param>
    /// <param name="field">The field. It must be registered with rollback.</param>
    /// <param name="values">The elements to write.</param>
    /// <param name="start">
    ///     The index of the first element. For a per-voxel field it is the flat local voxel index.
    /// </param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <remarks>
    ///     The write does not wake a sleeping chunk, so the session wakes the chunk after it. Both steps are recorded:
    ///     <see cref="AtmosSimulation.WriteChunkData{T}" /> and <see cref="AtmosSimulation.WakeChunk" />. A write that
    ///     fails records and wakes nothing. The values go in as given. A stage that owns the field decides what it
    ///     accepts.
    /// </remarks>
    public void SetChunkField<T>(
        Int3 chunk,
        ChunkField<T> field,
        IReadOnlyList<T> values,
        int start,
        AtmosSimulationId? simulation = null)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(values);
        Guard(
            "Could not write the chunk field",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                var handle = new AtmosChunkHandle(chunk);
                T[] copy = [..values];
                target.WriteChunkData(handle, field, copy, start);
                target.WakeChunk(handle);
                Info($"Wrote {copy.Length} element{(copy.Length == 1 ? string.Empty : "s")} of {field.Key} in chunk " +
                     $"{FormatChunk(chunk)} from index {start}.");
                return copy.Length;
            });
    }

    /// <summary>
    ///     Adds gas to one voxel. Pass <paramref name="vent" /> to add the gas as a vent does, with its enthalpy.
    /// </summary>
    public void AddVoxelGas(
        VoxelCell cell,
        int gasId,
        float moles,
        float temperature,
        AtmosSimulationId? simulation = null,
        bool vent = false)
    {
        AddVoxelGas([cell], gasId, moles, temperature, simulation, vent);
    }

    /// <summary>
    ///     Adds gas to each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <param name="cells">The voxels to inject into.</param>
    /// <param name="gasId">A registered gas id.</param>
    /// <param name="moles">Moles added to each voxel. Must be positive and finite.</param>
    /// <param name="temperature">Temperature of the added gas, in kelvins.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <param name="vent">
    ///     <see langword="true" /> to add the gas with <see cref="AtmosSimulation.VentGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" />,
    ///     so it carries its enthalpy.
    /// </param>
    /// <returns>The number of distinct voxels edited.</returns>
    public int AddVoxelGas(
        IEnumerable<VoxelCell> cells,
        int gasId,
        float moles,
        float temperature,
        AtmosSimulationId? simulation = null,
        bool vent = false)
    {
        string gas = Config != null && gasId >= 0 && gasId < Config.GasRegistry.Count
            ? $"{Config.GasRegistry[gasId].Name} ({gasId})"
            : gasId.ToString();

        return EditVoxels(
            cells,
            simulation,
            $"Injected {moles:G4} mol {gas} into",
            (target, cell) =>
            {
                var handle = new AtmosChunkHandle(cell.ChunkPosition);
                if (vent)
                    target.VentGasToVoxel(handle, cell.LocalIndex, gasId, moles, temperature);
                else
                    target.AddGasToVoxel(handle, cell.LocalIndex, gasId, moles, temperature);
            });
    }

    /// <summary>
    ///     Removes the gas from one voxel.
    /// </summary>
    public void ClearVoxelGas(VoxelCell cell, AtmosSimulationId? simulation = null)
    {
        ClearVoxelGas([cell], simulation);
    }

    /// <summary>
    ///     Removes the gas from each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    public int ClearVoxelGas(IEnumerable<VoxelCell> cells, AtmosSimulationId? simulation = null)
    {
        return EditVoxels(
            cells,
            simulation,
            "Cleared gas from",
            (target, cell) => target.GetVoxelGasMixture(new AtmosChunkHandle(cell.ChunkPosition), cell.LocalIndex)
                .Clear());
    }

    /// <summary>
    ///     Removes the gas from one voxel and makes it unassigned.
    /// </summary>
    public void ClearVoxelCell(VoxelCell cell, AtmosSimulationId? simulation = null)
    {
        ClearVoxelCells([cell], simulation);
    }

    /// <summary>
    ///     Removes the gas from each distinct voxel in <paramref name="cells" /> and makes them unassigned.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    public int ClearVoxelCells(IEnumerable<VoxelCell> cells, AtmosSimulationId? simulation = null)
    {
        return EditVoxels(
            cells,
            simulation,
            "Cleared",
            (target, cell) =>
            {
                var handle = new AtmosChunkHandle(cell.ChunkPosition);
                target.GetVoxelGasMixture(handle, cell.LocalIndex).Clear();
                target.SetVoxelClassification(
                    handle,
                    cell.LocalIndex,
                    new VoxelClassification(VoxelClassification.RoomUnassigned));
            });
    }

    /// <summary>
    ///     Adds an ignition source to one voxel and wakes its chunk.
    /// </summary>
    /// <param name="cell">The voxel to ignite.</param>
    /// <param name="temperature">The temperature of the ignition source, in kelvins.</param>
    /// <param name="volume">The volume of the ignition source, in cubic metres.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <remarks>
    ///     The session adds the source through <see cref="NumosToolDefaults" />. The source lasts until the next run of
    ///     the reaction stage, and solid and void voxels ignore it. The world records the ignition, so it replays at the
    ///     same position.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The voxel index is outside the chunk.</exception>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public void IgniteVoxel(VoxelCell cell, float temperature, float volume, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not ignite a voxel in chunk {FormatChunk(cell.ChunkPosition)}",
            () =>
            {
                ThrowIfInspecting();
                NumosToolDefaults.IgniteVoxel(
                    RequireSimulation(simulation), new AtmosChunkHandle(cell.ChunkPosition), cell.LocalIndex,
                    temperature, volume);

                Info($"Ignited voxel {cell.LocalIndex} of chunk {FormatChunk(cell.ChunkPosition)} at {temperature:G4} K.");
            });
    }

    private int EditVoxels(
        IEnumerable<VoxelCell> cells,
        AtmosSimulationId? simulation,
        string action,
        Action<AtmosSimulation, VoxelCell> edit)
    {
        return Guard(
            "Could not edit the voxel selection",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                VoxelCell[] targets = cells.Distinct().ToArray();
                foreach (var cell in targets)
                    edit(target, cell);

                if (targets.Length > 0)
                    Info($"{action} {targets.Length} voxel{(targets.Length == 1 ? string.Empty : "s")}.");

                return targets.Length;
            });
    }

    private static string FormatChunk(Int3 position)
    {
        return $"({position.X}, {position.Y}, {position.Z})";
    }
}
