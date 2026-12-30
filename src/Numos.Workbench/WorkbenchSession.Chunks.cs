using System.Globalization;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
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

/// <summary>
///     The face data of one voxel, read from the live simulation.
/// </summary>
/// <param name="Classification">The voxel's room id. Solid and void voxels always hold open face data.</param>
/// <param name="BlockedFaces">The faces that the voxel blocks with its own mask.</param>
/// <param name="Permeability">The voxel's permeability, in (0, 1].</param>
/// <param name="FaceFactors">
///     The six face factors from <see cref="AtmosSimulation.GetFaceFactor" />, in the order -X, +X, -Y, +Y, -Z, +Z.
///     Each factor is in [0, 1] and includes the two voxels of the face.
/// </param>
public sealed record VoxelFaceState(
    int Classification,
    VoxelFaces BlockedFaces,
    float Permeability,
    IReadOnlyList<float> FaceFactors);

/// <summary>
///     The classification and the voxel's own face data, read from the live simulation without the face factors.
/// </summary>
/// <param name="Classification">The voxel's room id.</param>
/// <param name="BlockedFaces">
///     The faces that the voxel blocks with its own mask. Solid and void voxels have <see cref="VoxelFaces.None" />.
/// </param>
/// <param name="Permeability">The voxel's permeability, in (0, 1].</param>
public readonly record struct VoxelFaceData(int Classification, VoxelFaces BlockedFaces, float Permeability)
{
    /// <summary>
    ///     Gets <see langword="true" /> if the voxel is air, that is, not solid and not void. Only air voxels accept
    ///     blocked faces and permeability edits.
    /// </summary>
    public bool IsAir => IsAirRoom(Classification);

    /// <summary>
    ///     Returns <see langword="true" /> if a voxel with this room id is air, that is, not solid and not void.
    /// </summary>
    /// <param name="classification">The voxel's room id.</param>
    public static bool IsAirRoom(int classification)
    {
        return classification != VoxelClassification.RoomSolid && classification != VoxelClassification.RoomVoid;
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
            $"Could not add {DescribeChunk(position, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                var chunk = target.CreateAndRegisterChunk(position);
                target.SetChunkClassification(chunk, new VoxelClassification(classification));
                Info($"Added {DescribeChunk(position, target.Id)}.");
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
            $"Could not remove {DescribeChunk(position, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                string chunk = DescribeChunk(position, target.Id);
                bool removed = target.UnregisterChunk(new AtmosChunkHandle(position));
                if (removed)
                    Info($"Removed {chunk}.");
                else
                    Warn($"Could not remove {chunk}. It no longer exists.");

                return removed;
            });
    }

    /// <summary>
    ///     Replaces the outer faces of a chunk with solid walls.
    /// </summary>
    /// <param name="position">The chunk position.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <param name="displacement">What occurs to the gas of the air voxels that change to solid.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="displacement" /> is not a defined value.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void SealChunk(
        Int3 position,
        AtmosSimulationId? simulation = null,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        Guard(
            $"Could not seal {DescribeChunk(position, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                target.SetChunkBoundaryClassification(
                    new AtmosChunkHandle(position),
                    VoxelClassification.RoomSolid,
                    displacement);

                Info(
                    $"Sealed {DescribeChunk(position, target.Id)} with solid outer faces" +
                    $"{DescribeDisplacement(VoxelClassification.RoomSolid, displacement)}.");
            });
    }

    /// <summary>
    ///     Wakes a sleeping chunk.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void WakeChunk(Int3 position, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not wake {DescribeChunk(position, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                target.WakeChunk(new AtmosChunkHandle(position));
                Info($"Woke {DescribeChunk(position, target.Id)}.");
            });
    }

    /// <summary>
    ///     Puts a chunk to sleep. Stages that process only awake chunks skip it, but other stage work can still process it.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void SleepChunk(Int3 position, AtmosSimulationId? simulation = null)
    {
        Guard(
            $"Could not put {DescribeChunk(position, simulation)} to sleep",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                target.SleepChunk(new AtmosChunkHandle(position));
                Info($"Put {DescribeChunk(position, target.Id)} to sleep.");
            });
    }

    /// <summary>
    ///     Sets the classification of every voxel in a chunk.
    /// </summary>
    /// <param name="position">The chunk position.</param>
    /// <param name="classification">The room id, or a solid or void classification.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <param name="displacement">What occurs to the gas of the air voxels that change to solid.</param>
    /// <exception cref="ArgumentOutOfRangeException">The classification or displacement is invalid.</exception>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    public void FillChunk(
        Int3 position,
        int classification,
        AtmosSimulationId? simulation = null,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        Guard(
            $"Could not fill {DescribeChunk(position, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                target.SetChunkClassification(
                    new AtmosChunkHandle(position),
                    new VoxelClassification(classification),
                    displacement);

                Info(
                    $"Filled {DescribeChunk(position, target.Id)} with classification {classification}" +
                    $"{DescribeDisplacement(classification, displacement)}.");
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
    /// <param name="cell">The voxel.</param>
    /// <param name="classification">The room id, or a solid or void classification.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <param name="displacement">What occurs to the gas of the voxel when it changes to solid.</param>
    public void SetVoxelClassification(
        VoxelCell cell,
        int classification,
        AtmosSimulationId? simulation = null,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        SetVoxelClassification([cell], classification, simulation, displacement);
    }

    /// <summary>
    ///     Sets the classification of each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <param name="cells">The voxels to edit.</param>
    /// <param name="classification">The room id, or a solid or void classification.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <param name="displacement">What occurs to the gas of each voxel that changes to solid.</param>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     With <see cref="GasDisplacement.Displace" />, the gas of the voxels that change to solid goes to the open
    ///     voxels around the set. It does not go into a voxel of the set. If the edit fails, no voxel changes.
    /// </remarks>
    public int SetVoxelClassification(
        IEnumerable<VoxelCell> cells,
        int classification,
        AtmosSimulationId? simulation = null,
        GasDisplacement displacement = GasDisplacement.Delete)
    {
        return EditVoxelSet(
            cells,
            simulation,
            "set classification",
            $"Set classification {classification}{DescribeDisplacement(classification, displacement)} for",
            (target, targets) =>
            {
                var voxels = new AtmosCellRef[targets.Length];
                for (int index = 0; index < targets.Length; index++)
                {
                    voxels[index] = new AtmosCellRef(
                        target.Id,
                        new AtmosChunkHandle(targets[index].ChunkPosition),
                        targets[index].LocalIndex);
                }

                target.SetVoxelClassification(voxels, new VoxelClassification(classification), displacement);
            });
    }

    /// <summary>
    ///     Sets the blocked faces of one air voxel.
    /// </summary>
    public void SetVoxelBlockedFaces(VoxelCell cell, VoxelFaces faces, AtmosSimulationId? simulation = null)
    {
        SetVoxelBlockedFaces([cell], faces, simulation);
    }

    /// <summary>
    ///     Sets the blocked faces of each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     The edit stops at the first failure. Voxels edited before it keep the new mask.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="faces" /> sets a bit outside <see cref="VoxelFaces.All" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public int SetVoxelBlockedFaces(
        IEnumerable<VoxelCell> cells,
        VoxelFaces faces,
        AtmosSimulationId? simulation = null)
    {
        return EditVoxels(
            cells,
            simulation,
            "set blocked faces",
            $"Set blocked faces {VoxelFaceLabels.Format(faces)} for",
            (target, cell) => target.SetVoxelBlockedFaces(
                new AtmosChunkHandle(cell.ChunkPosition),
                cell.LocalIndex,
                faces));
    }

    /// <summary>
    ///     Sets the permeability of one air voxel.
    /// </summary>
    public void SetVoxelPermeability(VoxelCell cell, float permeability, AtmosSimulationId? simulation = null)
    {
        SetVoxelPermeability([cell], permeability, simulation);
    }

    /// <summary>
    ///     Sets the permeability of each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     The edit stops at the first failure. Voxels edited before it keep the new value.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <see cref="VoxelPermeability.IsValid" /> returns <see langword="false" /> for
    ///     <paramref name="permeability" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public int SetVoxelPermeability(
        IEnumerable<VoxelCell> cells,
        float permeability,
        AtmosSimulationId? simulation = null)
    {
        return EditVoxels(
            cells,
            simulation,
            "set permeability",
            string.Create(CultureInfo.InvariantCulture, $"Set permeability {permeability:G6} for"),
            (target, cell) => target.SetVoxelPermeability(
                new AtmosChunkHandle(cell.ChunkPosition),
                cell.LocalIndex,
                permeability));
    }

    /// <summary>
    ///     Changes the gas volume of one air voxel by a signed amount through
    ///     <see cref="AtmosSimulation.ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />.
    /// </summary>
    /// <param name="cell">The voxel.</param>
    /// <param name="gasVolumeChange">The change, in m³. A negative change takes room from the gas.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>The change that Numos applied, in m³, after the floor.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="mode" /> is not defined, or the change or the gas volume that it gives is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public float ChangeVoxelGasVolume(
        VoxelCell cell, float gasVolumeChange, GasVolumeMode mode, AtmosSimulationId? simulation = null)
    {
        EditGasVolumes([cell], simulation, GasVolumeEdit.Change, gasVolumeChange, mode, out float applied);
        return applied;
    }

    /// <summary>
    ///     Changes the gas volume of each distinct voxel in <paramref name="cells" /> by the same signed amount.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     The edit stops at the first failure. Voxels edited before it keep the new volume. The floor can apply less
    ///     than <paramref name="gasVolumeChange" /> to a voxel; read the result with <see cref="GetVoxelGasVolume" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="mode" /> is not defined, or the change or the gas volume that it gives is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public int ChangeVoxelGasVolume(
        IEnumerable<VoxelCell> cells,
        float gasVolumeChange,
        GasVolumeMode mode,
        AtmosSimulationId? simulation = null)
    {
        return EditGasVolumes(cells, simulation, GasVolumeEdit.Change, gasVolumeChange, mode, out _);
    }

    /// <summary>
    ///     Sets the gas volume of one air voxel through
    ///     <see cref="AtmosSimulation.SetVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />.
    /// </summary>
    /// <param name="cell">The voxel.</param>
    /// <param name="gasVolume">The gas volume, in m³.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="mode" /> is not defined, or <paramref name="gasVolume" /> is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public float SetVoxelGasVolume(
        VoxelCell cell, float gasVolume, GasVolumeMode mode, AtmosSimulationId? simulation = null)
    {
        EditGasVolumes([cell], simulation, GasVolumeEdit.Set, gasVolume, mode, out float reached);
        return reached;
    }

    /// <summary>
    ///     Sets the gas volume of each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     The edit stops at the first failure. Voxels edited before it keep the new volume.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="mode" /> is not defined, or <paramref name="gasVolume" /> is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public int SetVoxelGasVolume(
        IEnumerable<VoxelCell> cells,
        float gasVolume,
        GasVolumeMode mode,
        AtmosSimulationId? simulation = null)
    {
        return EditGasVolumes(cells, simulation, GasVolumeEdit.Set, gasVolume, mode, out _);
    }

    /// <summary>
    ///     Moves host occupied volume from one air voxel to another through
    ///     <see cref="AtmosSimulation.MoveVoxelOccupiedVolume(AtmosChunkHandle, ushort, AtmosChunkHandle, ushort, float)" />.
    /// </summary>
    /// <param name="from">The voxel that the object leaves.</param>
    /// <param name="to">The voxel that the object enters.</param>
    /// <param name="volume">The volume to move, in m³. It must be 0 or more.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>The volume that Numos moved, in m³, after the clamps.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="volume" /> is negative or not finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public float MoveVoxelOccupiedVolume(
        VoxelCell from, VoxelCell to, float volume, AtmosSimulationId? simulation = null)
    {
        return Guard(
            $"Could not move occupied volume from voxel {from.LocalIndex} of {DescribeChunk(from.ChunkPosition, simulation)}" +
            $" to voxel {to.LocalIndex} of chunk {FormatChunk(to.ChunkPosition)}",
            () =>
            {
                ThrowIfInspecting();
                var simulationTarget = RequireSimulation(simulation);
                float moved = simulationTarget.MoveVoxelOccupiedVolume(
                    new AtmosChunkHandle(from.ChunkPosition),
                    from.LocalIndex,
                    new AtmosChunkHandle(to.ChunkPosition),
                    to.LocalIndex,
                    volume);

                string source = $"voxel {from.LocalIndex} of chunk {FormatChunk(from.ChunkPosition)}";
                string target = $"voxel {to.LocalIndex} of {DescribeChunk(to.ChunkPosition, simulationTarget.Id)}";
                Info(
                    from == to
                        ? $"Moved no occupied volume, because {target} is both the source and the target."
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"Moved {moved:G6} m³ of occupied volume from {source} to {target}."));

                return moved;
            });
    }

    /// <summary>
    ///     Requests zero host occupied volume in one air voxel. The gas volume limit can keep the host occupied
    ///     volume negative.
    ///     See <see cref="AtmosSimulation.ResetVoxelGasVolume(AtmosChunkHandle, ushort, GasVolumeMode)" />.
    /// </summary>
    /// <param name="cell">The voxel.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>
    ///     The voxel's gas volume after the call, in m³.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is not defined.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public float ResetVoxelGasVolume(VoxelCell cell, GasVolumeMode mode, AtmosSimulationId? simulation = null)
    {
        EditGasVolumes([cell], simulation, GasVolumeEdit.Reset, 0f, mode, out float reached);
        return reached;
    }

    /// <summary>
    ///     Frees the volume that the host occupies in each distinct voxel in <paramref name="cells" />.
    /// </summary>
    /// <returns>The number of distinct voxels edited.</returns>
    /// <remarks>
    ///     The edit stops at the first failure. Voxels edited before it keep the new volume.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is not defined.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, edits are blocked, no project is open, or the project has no active simulation.
    /// </exception>
    public int ResetVoxelGasVolume(
        IEnumerable<VoxelCell> cells,
        GasVolumeMode mode,
        AtmosSimulationId? simulation = null)
    {
        return EditGasVolumes(cells, simulation, GasVolumeEdit.Reset, 0f, mode, out _);
    }

    /// <summary>
    ///     Reads the volume that the gas of one voxel fills.
    /// </summary>
    /// <param name="cell">The voxel.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>The gas volume in m³: 0 for a solid voxel, and the voxel volume for a void voxel.</returns>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The local index is outside the chunk.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, or the project has no active simulation.
    /// </exception>
    public float GetVoxelGasVolume(VoxelCell cell, AtmosSimulationId? simulation = null)
    {
        return RequireSimulation(simulation).GetVoxelGasVolume(
            new AtmosChunkHandle(cell.ChunkPosition),
            cell.LocalIndex);
    }

    /// <summary>
    ///     Reads the classification, blocked faces and permeability of one voxel.
    /// </summary>
    /// <remarks>
    ///     This method does not read the face factors and does not make the gas copy of
    ///     <see cref="GetVoxelFaceState" />. Use the list overload for many voxels, because it copies the
    ///     classification of each chunk one time.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The local index is outside the chunk.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, or the project has no active simulation.
    /// </exception>
    public VoxelFaceData GetVoxelFaceData(VoxelCell cell, AtmosSimulationId? simulation = null)
    {
        return GetVoxelFaceData([cell], simulation)[0];
    }

    /// <summary>
    ///     Reads the classification, blocked faces and permeability of each voxel in <paramref name="cells" />.
    /// </summary>
    /// <param name="cells">The voxels. The method reads a duplicate again.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <returns>One entry for each voxel, in the order of <paramref name="cells" />.</returns>
    /// <remarks>
    ///     The session copies the classification of each chunk one time, then reads the mask and permeability of each
    ///     voxel with <see cref="AtmosSimulation.GetBlockedFaces" /> and
    ///     <see cref="AtmosSimulation.GetPermeability" />.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">A voxel's chunk does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A local index is outside its chunk.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, or the project has no active simulation.
    /// </exception>
    public VoxelFaceData[] GetVoxelFaceData(IReadOnlyList<VoxelCell> cells, AtmosSimulationId? simulation = null)
    {
        ArgumentNullException.ThrowIfNull(cells);
        var target = RequireSimulation(simulation);
        var classifications = new Dictionary<Int3, int[]>();
        var result = new VoxelFaceData[cells.Count];
        for (int index = 0; index < result.Length; index++)
        {
            var cell = cells[index];
            var handle = new AtmosChunkHandle(cell.ChunkPosition);
            if (!classifications.TryGetValue(cell.ChunkPosition, out int[]? rooms))
            {
                if (!target.TryGetChunkSnapshot(
                        handle,
                        default,
                        AtmosChunkSnapshotFields.VoxelClassification,
                        out var snapshot))
                {
                    throw new InvalidOperationException(
                        $"Chunk {FormatChunk(cell.ChunkPosition)} returned no classification snapshot.");
                }

                rooms = snapshot.VoxelRoomMap;
                classifications.Add(cell.ChunkPosition, rooms);
            }

            if (cell.LocalIndex >= rooms.Length)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cells),
                    $"Voxel {cell.LocalIndex} is outside chunk {FormatChunk(cell.ChunkPosition)}.");
            }

            result[index] = new VoxelFaceData(
                rooms[cell.LocalIndex],
                target.GetBlockedFaces(handle, cell.LocalIndex),
                target.GetPermeability(handle, cell.LocalIndex));
        }

        return result;
    }

    /// <summary>
    ///     Reads the classification, blocked faces, permeability and face factors of one voxel.
    /// </summary>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The local index is outside the chunk.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, or the project has no active simulation.
    /// </exception>
    public VoxelFaceState GetVoxelFaceState(VoxelCell cell, AtmosSimulationId? simulation = null)
    {
        var target = RequireSimulation(simulation);
        var handle = new AtmosChunkHandle(cell.ChunkPosition);
        var snapshot = target.GetVoxelSnapshot(handle, cell.LocalIndex);
        float[] factors = new float[6];
        for (int slot = 0; slot < factors.Length; slot++)
            factors[slot] = target.GetFaceFactor(handle, cell.LocalIndex, VoxelFaceDirections.FromSlot(slot));

        return new VoxelFaceState(snapshot.RoomId, snapshot.BlockedFaces, snapshot.Permeability, factors);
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
            "set voxel temperature",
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
    /// <param name="field">The field. You must register it with rollback.</param>
    /// <param name="values">The elements to write.</param>
    /// <param name="start">
    ///     The index of the first element. For a per-voxel field it is the flat index of the local voxel.
    /// </param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <remarks>
    ///     If the write is not successful, the session wakes no chunk. The session writes the values as they are. The
    ///     stage that owns the field must make sure that it can use these values.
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
            $"Could not write {field.Key} in {DescribeChunk(chunk, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                var handle = new AtmosChunkHandle(chunk);
                T[] copy = [.. values];
                target.WriteChunkData(handle, field, copy, start);
                target.WakeChunk(handle);
                Info(
                    $"Wrote {copy.Length} element{(copy.Length == 1 ? string.Empty : "s")} of {field.Key} in " +
                    $"{DescribeChunk(chunk, target.Id)} from index {start}.");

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
    ///     <see langword="true" /> to add the gas with
    ///     <see cref="AtmosSimulation.VentGasToVoxel(AtmosChunkHandle, ushort, int, float, float)" />,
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
        string dose = FormattableString.Invariant($"{moles:G6} mol {gas} per voxel at {temperature:G6} K");

        return ApplyVoxelSelection(
            cells,
            simulation,
            $"inject {dose}",
            (target, cell) =>
            {
                var handle = new AtmosChunkHandle(cell.ChunkPosition);
                if (vent)
                    target.VentGasToVoxel(handle, cell.LocalIndex, gasId, moles, temperature);
                else
                    target.AddGasToVoxel(handle, cell.LocalIndex, gasId, moles, temperature);

                return VoxelFaceData.IsAirRoom(target.GetVoxelSnapshot(handle, cell.LocalIndex).RoomId);
            },
            (target, selection, changed) =>
            {
                string where = DescribeSelection(selection, target);
                int skipped = selection.Length - changed;
                if (changed == 0)
                    return $"Skipped gas injection for {where}. All selected voxels were solid or void.";

                return skipped > 0
                    ? $"Injected {dose} into {VoxelCount(changed)} of the selection ({where})." +
                      $" Skipped {VoxelCount(skipped)} (solid or void)."
                    : $"Injected {dose} into {where}.";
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
            "clear voxel gas",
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
            "clear voxels",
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
    ///     Adds an ignition source to one air voxel and wakes its chunk.
    /// </summary>
    /// <param name="cell">The voxel to ignite.</param>
    /// <param name="temperature">The source temperature, in kelvins. It must be finite and at least 0.</param>
    /// <param name="volume">The source volume, in cubic meters. It must be finite and more than 0.</param>
    /// <param name="simulation">The target simulation, or <see langword="null" /> for the active one.</param>
    /// <remarks>
    ///     The reaction stage clears the source when it processes the voxel. Sleep and vacuum can clear it before that.
    ///     The source can stay if the configuration has no reactions. A source with correct values has no effect on
    ///     solid or void voxels.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The voxel index is not in the chunk, or the temperature or volume is not in its permitted range.
    ///     The method validates the temperature and volume for solid and void voxels too.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The chunk does not exist.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public void IgniteVoxel(VoxelCell cell, float temperature, float volume, AtmosSimulationId? simulation = null)
    {
        _ = TryQueueVoxelIgnition(cell, temperature, volume, simulation);
    }

    internal bool TryQueueVoxelIgnition(
        VoxelCell cell, float temperature, float volume, AtmosSimulationId? simulation)
    {
        return Guard(
            $"Could not ignite voxel {cell.LocalIndex} of {DescribeChunk(cell.ChunkPosition, simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                var chunk = new AtmosChunkHandle(cell.ChunkPosition);
                NumosToolDefaults.IgniteVoxel(target, chunk, cell.LocalIndex, temperature, volume);

                string where = DescribeVoxel(cell, target);
                int room = target.GetVoxelSnapshot(chunk, cell.LocalIndex).RoomId;
                if (!VoxelFaceData.IsAirRoom(room))
                {
                    string classification = room == VoxelClassification.RoomSolid ? "solid" : "void";
                    string skipped = $"Skipped ignition for {where} because the voxel is {classification}.";
                    Warn(skipped);
                    return false;
                }

                string message = FormattableString.Invariant(
                    $"Queued ignition at {temperature:G6} K with a source volume of {volume:G6} m³ for {where}.");
                Info(message);
                return true;
            });
    }

    private enum GasVolumeEdit
    {
        Change,
        Set,
        Reset
    }

    private int EditGasVolumes(
        IEnumerable<VoxelCell> cells,
        AtmosSimulationId? simulation,
        GasVolumeEdit operation,
        float request,
        GasVolumeMode mode,
        out float applied)
    {
        float last = 0f;
        float min = float.PositiveInfinity;
        float max = float.NegativeInfinity;
        int limited = 0;
        string action = operation switch
        {
            GasVolumeEdit.Change => "change gas volume",
            GasVolumeEdit.Set => "set gas volume",
            _ => "reset host-occupied volume"
        };
        int count = ApplyVoxelSelection(
            cells,
            simulation,
            action,
            (target, cell) =>
            {
                var chunk = new AtmosChunkHandle(cell.ChunkPosition);
                float before = target.GetVoxelGasVolume(chunk, cell.LocalIndex);
                float floor = RequireConfig().GetMinimumGasVolume();
                if (operation == GasVolumeEdit.Change)
                {
                    last = target.ChangeVoxelGasVolume(chunk, cell.LocalIndex, request, mode);
                    if (before + request < floor)
                        limited++;
                }
                else if (operation == GasVolumeEdit.Set)
                {
                    last = target.SetVoxelGasVolume(chunk, cell.LocalIndex, request, mode);
                    if (request < floor)
                        limited++;
                }
                else
                {
                    last = target.ResetVoxelGasVolume(chunk, cell.LocalIndex, mode);
                }

                min = MathF.Min(min, last);
                max = MathF.Max(max, last);
                return operation == GasVolumeEdit.Change ? last != 0f : last != before;
            },
            (target, selection, changed) =>
            {
                if (operation == GasVolumeEdit.Reset)
                    limited = CountLimitedVolumeResets(target, selection);

                string volume = min == max
                    ? FormattableString.Invariant($"{min:G6} m³")
                    : FormattableString.Invariant($"{min:G6} to {max:G6} m³");
                string outcome = operation switch
                {
                    GasVolumeEdit.Change => $"Applied gas volume change of {volume}",
                    GasVolumeEdit.Set => $"Reached gas volume of {volume}",
                    _ => limited > 0
                        ? $"Reset host-occupied volume where the minimum gas volume allowed it. Gas volume reached {volume}"
                        : $"Reset host-occupied volume. Gas volume reached {volume}"
                };
                string limit = limited > 0 ? $" The minimum gas volume limited {VoxelCount(limited)}." : string.Empty;
                return $"{outcome} ({mode}) for {DescribeSelection(selection, target)}. Gas volume changed in {VoxelCount(changed)}." + limit;
            });

        applied = last;
        return count;
    }

    private static int CountLimitedVolumeResets(AtmosSimulation target, VoxelCell[] selection)
    {
        int limited = 0;
        foreach (var chunk in selection.GroupBy(static cell => cell.ChunkPosition))
        {
            if (!target.TryGetChunkSnapshot(
                    new AtmosChunkHandle(chunk.Key), default, AtmosChunkSnapshotFields.OccupiedVolume, out var snapshot))
                continue;

            foreach (var cell in chunk)
            {
                if (snapshot.HostOccupiedVolume[cell.LocalIndex] < 0f)
                    limited++;
            }
        }

        return limited;
    }

    private int EditVoxels(
        IEnumerable<VoxelCell> cells,
        AtmosSimulationId? simulation,
        string action,
        string outcome,
        Action<AtmosSimulation, VoxelCell> edit)
    {
        return ApplyVoxelSelection(
            cells,
            simulation,
            action,
            (target, cell) =>
            {
                edit(target, cell);
                return true;
            },
            (target, selection, _) => $"{outcome} {DescribeSelection(selection, target)}.");
    }

    private int EditVoxelSet(
        IEnumerable<VoxelCell> cells,
        AtmosSimulationId? simulation,
        string action,
        string outcome,
        Action<AtmosSimulation, VoxelCell[]> edit)
    {
        return Guard(
            $"Could not {action}{DescribeSimulationTarget(simulation)}",
            () =>
            {
                ThrowIfInspecting();
                var target = RequireSimulation(simulation);
                VoxelCell[] targets = cells.Distinct().ToArray();
                edit(target, targets);

                if (targets.Length > 0)
                    Info($"{outcome} {DescribeSelection(targets, target)}.");

                return targets.Length;
            });
    }

    private int ApplyVoxelSelection(
        IEnumerable<VoxelCell> cells,
        AtmosSimulationId? simulation,
        string action,
        Func<AtmosSimulation, VoxelCell, bool> edit,
        Func<AtmosSimulation, VoxelCell[], int, string> describeOutcome)
    {
        string failure = $"Could not {action}{DescribeSimulationTarget(simulation)}";
        var (target, selection) = Guard(
            failure,
            () =>
            {
                ThrowIfInspecting();
                return (RequireSimulation(simulation), cells.Distinct().ToArray());
            });

        int changed = 0;
        foreach (var cell in selection)
        {
            try
            {
                if (edit(target, cell))
                    changed++;
            }
            catch (Exception exception)
            {
                Failed(
                    $"Could not {action} for {DescribeVoxel(cell, target)}. Applied to {VoxelCount(changed)} before stopping",
                    exception);
                throw;
            }
        }

        if (selection.Length > 0)
            Info(describeOutcome(target, selection, changed));

        return selection.Length;
    }

    private string DescribeSelection(VoxelCell[] selection, AtmosSimulation target)
    {
        if (selection.Length == 1)
            return DescribeVoxel(selection[0], target);

        var chunks = selection.Select(static cell => cell.ChunkPosition).Distinct().Take(4).ToArray();
        string positions = string.Join(", ", chunks.Take(3).Select(FormatChunk));
        string more = chunks.Length > 3 ? " and other chunks" : string.Empty;
        return $"{VoxelCount(selection.Length)} in {(chunks.Length == 1 ? "chunk" : "chunks")} {positions}{more}" +
               DescribeSimulationTarget(target.Id);
    }

    private string DescribeVoxel(VoxelCell cell, AtmosSimulation target)
    {
        var dimensions = target.ChunkDimensions;
        int x = cell.LocalIndex % dimensions.X;
        int yz = cell.LocalIndex / dimensions.X;
        int y = yz % dimensions.Y;
        int z = yz / dimensions.Y;
        return $"voxel ({x}, {y}, {z}) of {DescribeChunk(cell.ChunkPosition, target.Id)}";
    }

    private string DescribeChunk(Int3 position, AtmosSimulationId? simulation)
    {
        return $"chunk {FormatChunk(position)}{DescribeSimulationTarget(simulation)}";
    }

    private string DescribeSimulationTarget(AtmosSimulationId? simulation)
    {
        return (simulation ?? ActiveSimulationId) is { } id ? $" in '{GetSimulationName(id)}'" : string.Empty;
    }

    private static string VoxelCount(long count)
    {
        return $"{count} {(count == 1 ? "voxel" : "voxels")}";
    }

    private static string DescribeDisplacement(int classification, GasDisplacement displacement)
    {
        return displacement == GasDisplacement.Displace && classification == VoxelClassification.RoomSolid
            ? " (pushing gas out)"
            : string.Empty;
    }

    private static string FormatChunk(Int3 position)
    {
        return $"({position.X}, {position.Y}, {position.Z})";
    }
}
