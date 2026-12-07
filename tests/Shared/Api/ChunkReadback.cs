using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.Tests;

/// <summary>
///     A detached copy of one chunk's gas, temperature, caches, and classification, for test assertions.
/// </summary>
/// <remarks>
///     <see cref="Capture" /> copies inside a stage, where every member is readable. <see cref="Read" /> copies from host
///     code through a snapshot, which has no vacuum flags and no air topology version, so <see cref="IsVacuum" /> and
///     <see cref="AirTopologyVersion" /> throw on such a copy.
/// </remarks>
internal sealed class ChunkReadback
{
    private readonly bool[]? _isVacuum;
    private readonly long? _airTopologyVersion;
    private readonly Channel[] _channels;

    private ChunkReadback(
        Int3 position, Int3 dimensions, float[] temperature, float[] pressure, float[] heatCapacity, bool[]? isVacuum,
        int[] rooms, Channel[] channels, AtmosChunkVersion version, bool isAwake, long? airTopologyVersion)
    {
        _airTopologyVersion = airTopologyVersion;
        Position = position;
        Dimensions = dimensions;
        Temperature = temperature;
        TotalPressure = pressure;
        TotalHeatCapacity = heatCapacity;
        _isVacuum = isVacuum;
        VoxelRoomMap = rooms;
        _channels = channels;
        Version = version;
        IsAwake = isAwake;
        var activeAir = new List<ushort>();
        for (int voxel = 0; voxel < rooms.Length; voxel++)
        {
            if (rooms[voxel] != VoxelClassification.RoomSolid && rooms[voxel] != VoxelClassification.RoomVoid)
                activeAir.Add((ushort)voxel);
        }

        ActiveAirIndices = activeAir.ToArray();
    }

    internal Int3 Position { get; }

    internal Int3 Dimensions { get; }

    internal int VoxelCount => Temperature.Length;

    internal float[] Temperature { get; }

    internal float[] TotalPressure { get; }

    internal float[] TotalHeatCapacity { get; }

    internal bool[] IsVacuum =>
        _isVacuum ?? throw new InvalidOperationException("A snapshot has no vacuum flags. Capture the state in a stage.");

    internal int[] VoxelRoomMap { get; }

    internal ushort[] ActiveAirIndices { get; }

    internal int ActiveAirCount => ActiveAirIndices.Length;

    internal int ActiveGasCount => _channels.Length;

    internal AtmosChunkVersion Version { get; }

    internal bool IsAwake { get; }

    internal long AirTopologyVersion =>
        _airTopologyVersion ??
        throw new InvalidOperationException("A snapshot has no air topology version. Capture the state in a stage.");

    internal Channel GetGasChannel(int column)
    {
        return _channels[column];
    }

    /// <summary>
    ///     Gets the moles of a gas in a voxel, zero when the chunk has no channel for it.
    /// </summary>
    internal float Moles(int gasId, int voxel)
    {
        foreach (Channel channel in _channels)
        {
            if (channel.GasId == gasId)
                return channel.Moles[voxel];
        }

        return 0f;
    }

    internal bool HasChannel(int gasId)
    {
        return Array.Exists(_channels, channel => channel.GasId == gasId);
    }

    /// <summary>
    ///     Computes the pressure and heat capacity of each voxel from the copied moles and temperatures, with the
    ///     arithmetic of a full refresh: sums in channel order, and zero for solid, void, and empty voxels.
    /// </summary>
    internal (float[] Pressure, float[] HeatCapacity) ExpectedCaches(AtmosConfigSnapshot config)
    {
        var pressure = new float[VoxelCount];
        var heatCapacity = new float[VoxelCount];
        foreach (ushort voxel in ActiveAirIndices)
        {
            float totalMoles = 0f;
            float voxelHeatCapacity = 0f;
            foreach (Channel channel in _channels)
            {
                totalMoles += channel.Moles[voxel];
                voxelHeatCapacity = GasPhysics.AddHeatCapacity(
                    voxelHeatCapacity, channel.Moles[voxel], config.GetMolarHeatCapacityAtConstantVolume(channel.GasId));
            }

            if (totalMoles <= 0f)
                continue;

            pressure[voxel] = config.CalculatePressure(totalMoles, Temperature[voxel]);
            heatCapacity[voxel] = voxelHeatCapacity;
        }

        return (pressure, heatCapacity);
    }

    internal static ChunkReadback Capture(AtmosSolverChunk chunk)
    {
        var channels = new Channel[chunk.ColumnCount];
        for (int column = 0; column < channels.Length; column++)
            channels[column] = new Channel(chunk.GetColumnGasId(column), chunk.ColumnMoles(column).ToArray());

        return new ChunkReadback(
            chunk.Position, chunk.Dimensions, chunk.Temperature.ToArray(), chunk.Pressure.ToArray(),
            chunk.HeatCapacity.ToArray(), chunk.IsVacuum.ToArray(), chunk.Classification.ToArray(), channels,
            chunk.Version, chunk.IsAwake, chunk.AirTopologyVersion);
    }

    internal static ChunkReadback Read(AtmosSimulation simulation, AtmosChunkHandle handle)
    {
        AtmosChunkSnapshot snapshot = simulation.GetChunkSnapshot(handle);
        var channels = new Channel[snapshot.Gases.Length];
        for (int column = 0; column < channels.Length; column++)
            channels[column] = new Channel(snapshot.Gases[column].GasId, snapshot.Gases[column].Moles.ToArray());

        return new ChunkReadback(
            snapshot.GridPosition, snapshot.Dimensions, snapshot.Temperature.ToArray(),
            snapshot.TotalPressure.ToArray(), snapshot.TotalHeatCapacity.ToArray(), null,
            snapshot.VoxelRoomMap.ToArray(), channels, snapshot.Version, snapshot.IsAwake, null);
    }

    internal readonly record struct Channel(int GasId, float[] Moles);
}
