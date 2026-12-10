using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

/// <summary>
///     Reads the values of one voxel from a detached chunk snapshot, for tooltips and the selection details.
/// </summary>
/// <remarks>
///     The viewer cannot ask the world for a voxel, because only the host thread touches it. It widens the snapshot
///     fields it requests to <see cref="RequiredFields" /> while voxel details are on screen and reads them here.
/// </remarks>
internal static class VoxelDetails
{
    /// <summary>
    ///     The snapshot fields that <see cref="TryRead" /> uses. The solver arrays contain the momentum that the
    ///     velocity calculation uses.
    /// </summary>
    public const AtmosChunkSnapshotFields RequiredFields =
        AtmosChunkSnapshotFields.VoxelClassification |
        AtmosChunkSnapshotFields.Pressure |
        AtmosChunkSnapshotFields.Temperature |
        AtmosChunkSnapshotFields.Gases |
        AtmosChunkSnapshotFields.SolverArrays |
        AtmosChunkSnapshotFields.BlockedFaces |
        AtmosChunkSnapshotFields.Permeability |
        AtmosChunkSnapshotFields.OccupiedVolume;

    // A snapshot is a value, so this class keeps the velocity of its chunk in a cache, with the solver array list of
    // the snapshot as the key. All copies of the snapshot have the same list. Snapshots without solver arrays can have
    // the same empty list, so the cache does not include them. The velocity changes with the molar masses of the
    // configuration, so each entry also keeps its configuration.
    private static readonly ConditionalWeakTable<object, ChunkVelocities> Velocities = new();

    /// <summary>
    ///     Reads one voxel.
    /// </summary>
    /// <param name="chunk">The chunk snapshot.</param>
    /// <param name="localIndex">The voxel index inside the chunk.</param>
    /// <param name="config">
    ///     The world's captured configuration, which supplies the molar masses for the velocity.
    /// </param>
    /// <param name="voxel">The voxel values, with one gas entry per gas channel of the chunk.</param>
    /// <param name="velocity">
    ///     The voxel's velocity in meters per second, from
    ///     <see cref="NumosToolDefaults.TryGetVelocity(in AtmosChunkSnapshot, AtmosConfigSnapshot, Span{float}, Span{float}, Span{float})" />.
    ///     Zero for a voxel without gas.
    /// </param>
    /// <returns>
    ///     <see langword="false" /> when the snapshot lacks one of <see cref="RequiredFields" /> or the index is
    ///     outside the chunk.
    /// </returns>
    /// <remarks>
    ///     The first read of a snapshot calculates the velocity of all voxels of its chunk. Later reads of the same
    ///     snapshot use that result again if <paramref name="config" /> is the same instance.
    /// </remarks>
    public static bool TryRead(
        in AtmosChunkSnapshot chunk, ushort localIndex, AtmosConfigSnapshot config, out AtmosVoxelSnapshot voxel,
        out Vector3 velocity)
    {
        var dimensions = chunk.Dimensions;
        long cellCount = (long)dimensions.X * dimensions.Y * dimensions.Z;
        if (localIndex >= cellCount || !chunk.HasFields(RequiredFields))
        {
            voxel = default;
            velocity = default;
            return false;
        }

        var gases = new VoxelGasSnapshot[chunk.Gases.Length];
        for (int index = 0; index < gases.Length; index++)
        {
            var gas = chunk.Gases[index];
            gases[index] = new VoxelGasSnapshot(gas.GasId, gas.Moles[localIndex]);
        }

        voxel = new AtmosVoxelSnapshot(
            chunk.Version,
            chunk.GridPosition,
            localIndex,
            chunk.VoxelRoomMap[localIndex],
            chunk.BlockedFaces is { Length: > 0 } faces ? faces[localIndex] : VoxelFaces.None,
            chunk.Permeability is { Length: > 0 } permeability ? permeability[localIndex] : VoxelPermeability.Open,
            config.GetGasVolume(in chunk, localIndex),
            chunk.TotalPressure[localIndex],
            chunk.Temperature[localIndex],
            gases);

        if (chunk.SolverArrays.Count == 0)
        {
            // The chunk has no stored momentum.
            velocity = Vector3.Zero;
            return true;
        }

        float[][] velocities = GetVelocities(in chunk, (int)cellCount, config);
        velocity = new Vector3(velocities[0][localIndex], velocities[1][localIndex], velocities[2][localIndex]);
        return true;
    }

    private static float[][] GetVelocities(in AtmosChunkSnapshot chunk, int cellCount, AtmosConfigSnapshot config)
    {
        if (Velocities.TryGetValue(chunk.SolverArrays, out ChunkVelocities? cached) &&
            ReferenceEquals(cached.Config, config))
        {
            return cached.Components;
        }

        float[][] velocities = [new float[cellCount], new float[cellCount], new float[cellCount]];
        NumosToolDefaults.TryGetVelocity(in chunk, config, velocities[0], velocities[1], velocities[2]);
        Velocities.AddOrUpdate(chunk.SolverArrays, new ChunkVelocities(config, velocities));
        return velocities;
    }

    private sealed record ChunkVelocities(AtmosConfigSnapshot Config, float[][] Components);
}
