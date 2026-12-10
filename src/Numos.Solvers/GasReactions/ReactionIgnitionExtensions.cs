using JetBrains.Annotations;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Adds ignition sources for the <c>gas-reactions</c> stage from host code.
/// </summary>
public static class ReactionIgnitionExtensions
{
    /// <summary>
    ///     Adds an ignition source to a voxel addressed by local coordinates and wakes its chunk.
    /// </summary>
    /// <param name="simulation">The simulation that owns the chunk.</param>
    /// <param name="chunk">The target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="temperature">The temperature of the source, in kelvins. Nonnegative and finite.</param>
    /// <param name="volume">The volume of gas that the source ignites, in cubic metres. Positive and finite.</param>
    /// <remarks>
    ///     The remarks of <see cref="IgniteVoxel(AtmosSimulation, AtmosChunkHandle, ushort, float, float)" /> apply.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A coordinate is out of the chunk, or the temperature or volume is not in its permitted range.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation is disposed.</exception>
    [PublicAPI]
    public static void IgniteVoxel(
        this AtmosSimulation simulation, AtmosChunkHandle chunk, int x, int y, int z, float temperature, float volume)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        Int3 dimensions = simulation.ChunkDimensions;
        if (x < 0 || x >= dimensions.X)
            throw new ArgumentOutOfRangeException(nameof(x));

        if (y < 0 || y >= dimensions.Y)
            throw new ArgumentOutOfRangeException(nameof(y));

        if (z < 0 || z >= dimensions.Z)
            throw new ArgumentOutOfRangeException(nameof(z));

        // Each chunk field uses this flat voxel order: x changes fastest, then y, then z.
        ushort localVoxelIndex = (ushort)(x + y * dimensions.X + z * dimensions.X * dimensions.Y);
        simulation.IgniteVoxel(chunk, localVoxelIndex, temperature, volume);
    }

    /// <summary>
    ///     Adds an ignition source to a voxel and wakes its chunk. The source stays until the next
    ///     <c>gas-reactions</c> pass.
    /// </summary>
    /// <param name="simulation">The simulation that owns the chunk.</param>
    /// <param name="chunk">The target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based flat index.</param>
    /// <param name="temperature">The temperature of the source, in kelvins. Nonnegative and finite.</param>
    /// <param name="volume">The volume of gas that the source ignites, in cubic metres. Positive and finite.</param>
    /// <remarks>
    ///     <para>
    ///         You can think of a source as a spark: a very small volume at a high temperature. It starts a flame even
    ///         when the gas around it is far below its ignition temperature, if the mixture can burn at the source
    ///         temperature. A source stays for one pass, so a torch or a welder calls this method before each pass.
    ///     </para>
    ///     <para>
    ///         The source sets the burning fraction of the voxel to <paramref name="volume" /> divided by the voxel's
    ///         gas volume, with a maximum of 1. The method treats <paramref name="volume" /> as a volume of gas, not
    ///         a volume of the voxel, so furniture that occupies part of the voxel makes the same spark ignite a
    ///         larger fraction. The flame front then grows across the whole voxel edge, because the model takes the
    ///         furniture as evenly spread through the voxel.
    ///     </para>
    ///     <para>
    ///         When a voxel gets two or more sources before a pass, it keeps the highest temperature and the largest
    ///         volume. A solid or void voxel ignores the call and records nothing.
    ///     </para>
    ///     <para>
    ///         The call records a <see cref="AtmosSimulation.WakeChunk" /> and one
    ///         <see cref="AtmosSimulation.SetChunkData{T}" /> for each of
    ///         <see cref="ReactionIgnition.SourceTemperature" /> and <see cref="ReactionIgnition.SourceVolume" />, so
    ///         replay reproduces it. The threading rules of those members apply. The three steps do not use one lock,
    ///         so you must not change the chunk from a different thread while the call runs.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="simulation" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is out of the chunk, or the temperature or volume is not in its
    ///     permitted range.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation is disposed.</exception>
    /// <example>
    ///     <code>
    ///     simulation.IgniteVoxel(chunk, voxel, temperature: 1500f, volume: 0.01f);
    ///     world.Tick();
    ///     </code>
    /// </example>
    [PublicAPI]
    public static void IgniteVoxel(
        this AtmosSimulation simulation, AtmosChunkHandle chunk, ushort localVoxelIndex, float temperature,
        float volume)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        AtmosVoxelSnapshot voxel = simulation.GetVoxelSnapshot(chunk, localVoxelIndex);
        if (!float.IsFinite(temperature) || temperature < 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(temperature),
                temperature,
                "Temperature must be nonnegative and finite.");
        }

        if (!float.IsFinite(volume) || volume <= 0f)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Volume must be positive and finite.");

        if (!TransportChunk.IsAirRoom(voxel.RoomId))
            return;

        // The wake comes first. A chunk that sleeps clears the source fields.
        simulation.WakeChunk(chunk);

        Kelvin sourceTemperature = 0f;
        if (simulation.TryGetChunkField(chunk, ReactionIgnition.Fields.SourceTemperature, out var temperatures))
            sourceTemperature = temperatures[localVoxelIndex];

        CubicMetre sourceVolume = 0f;
        if (simulation.TryGetChunkField(chunk, ReactionIgnition.Fields.SourceVolume, out var volumes))
            sourceVolume = volumes[localVoxelIndex];

        simulation.SetChunkData(
            chunk, ReactionIgnition.Fields.SourceTemperature, localVoxelIndex, MathF.Max(sourceTemperature, temperature));
        simulation.SetChunkData(
            chunk, ReactionIgnition.Fields.SourceVolume, localVoxelIndex, MathF.Max(sourceVolume, volume));
    }
}
