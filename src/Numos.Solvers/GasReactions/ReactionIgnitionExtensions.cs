using JetBrains.Annotations;
using Numos.API;
using Numos.Collections;
using Numos.Solvers.Transport;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Adds ignition sources for the <c>gas-reactions</c> stage from host code.
/// </summary>
public static class ReactionIgnitionExtensions
{
    /// <summary>
    ///     Adds an ignition source to a standalone mixture for the next pass that processes it.
    /// </summary>
    /// <param name="mixture">The mixture that receives the source.</param>
    /// <param name="temperature">The source temperature in kelvins, finite and nonnegative.</param>
    /// <param name="volume">The source volume in cubic meters, finite and positive.</param>
    /// <remarks>
    ///     If you add two or more sources before a pass, the mixture keeps the highest temperature and the largest
    ///     volume.
    ///     A source volume equal to or greater than the mixture volume can ignite all the gas in the mixture.
    /// </remarks>
    [PublicAPI]
    public static void Ignite(this GasMixture mixture, float temperature, float volume)
    {
        ArgumentNullException.ThrowIfNull(mixture);
        ValidateSource(temperature, volume);
        mixture.RaiseFieldValues(
            [(ReactionIgnition.Fields.SourceTemperature, temperature), (ReactionIgnition.Fields.SourceVolume, volume)]);
    }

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
        var dimensions = simulation.ChunkDimensions;
        if (x < 0 || x >= dimensions.X)
            throw new ArgumentOutOfRangeException(nameof(x));

        if (y < 0 || y >= dimensions.Y)
            throw new ArgumentOutOfRangeException(nameof(y));

        if (z < 0 || z >= dimensions.Z)
            throw new ArgumentOutOfRangeException(nameof(z));

        ushort localVoxelIndex = (ushort)(x + y * dimensions.X + z * dimensions.X * dimensions.Y);
        simulation.IgniteVoxel(chunk, localVoxelIndex, temperature, volume);
    }

    /// <summary>
    ///     Adds an ignition source to a voxel and wakes its chunk.
    /// </summary>
    /// <param name="simulation">The simulation that owns the chunk.</param>
    /// <param name="chunk">The target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based flat index.</param>
    /// <param name="temperature">The temperature of the source, in kelvins. Nonnegative and finite.</param>
    /// <param name="volume">The volume of gas that the source ignites, in cubic metres. Positive and finite.</param>
    /// <remarks>
    ///     <para>
    ///         You can think of a source as a spark, a small volume at a high temperature. A source can start a flame
    ///         in cold gas if the mixture can burn at the source temperature. The stage clears the source when it
    ///         processes the voxel, so a torch or a welder calls this method before each pass. The stage does not
    ///         process voxels when the configuration has no reactions. Sleep or vacuum also clears the source.
    ///     </para>
    ///     <para>
    ///         The source fraction is <paramref name="volume" /> divided by the voxel's gas volume, with a maximum of
    ///         1. Occupied volume makes the gas volume smaller, so the same spark gives a larger source fraction.
    ///         A source with a positive temperature increases the flame only if the source fraction is more than the
    ///         flame fraction. The solver uses a volume-weighted mean of the flame temperature and the temperature of
    ///         the volume that the source adds. If the flame fills the voxel, the solver uses the voxel's mean
    ///         temperature for the reaction rate.
    ///     </para>
    ///     <para>
    ///         When a voxel gets two or more sources before a pass, it keeps the highest temperature and the largest
    ///         volume. A solid or void voxel ignores the call and records nothing.
    ///     </para>
    ///     <para>
    ///         The threading rules of <see cref="AtmosSimulation.WakeChunk" /> and
    ///         <see cref="AtmosSimulation.SetChunkData{T}" /> apply. The call makes three changes and does not lock the
    ///         chunk for all of them, so you must not change the chunk from another thread while the call runs. If you
    ///         do, the call can lose your edit.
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
        var voxel = simulation.GetVoxelSnapshot(chunk, localVoxelIndex);
        ValidateSource(temperature, volume);

        if (!TransportChunk.IsAirRoom(voxel.RoomId))
            return;

        // The wake comes first. A chunk that sleeps clears the source fields.
        simulation.WakeChunk(chunk);

        Kelvin sourceTemperature = 0f;
        if (simulation.TryGetChunkField(chunk, ReactionIgnition.Fields.SourceTemperature, out ReadOnlyFlatArray<Kelvin> temperatures))
            sourceTemperature = temperatures[localVoxelIndex];

        CubicMetre sourceVolume = 0f;
        if (simulation.TryGetChunkField(chunk, ReactionIgnition.Fields.SourceVolume, out ReadOnlyFlatArray<CubicMetre> volumes))
            sourceVolume = volumes[localVoxelIndex];

        simulation.SetChunkData(
            chunk,
            ReactionIgnition.Fields.SourceTemperature,
            localVoxelIndex,
            MathF.Max(sourceTemperature, temperature));

        simulation.SetChunkData(chunk, ReactionIgnition.Fields.SourceVolume, localVoxelIndex, MathF.Max(sourceVolume, volume));
    }

    private static void ValidateSource(float temperature, float volume)
    {
        if (!float.IsFinite(temperature) || temperature < 0f)
            throw new ArgumentOutOfRangeException(nameof(temperature), temperature, "Temperature must be nonnegative and finite.");

        if (!float.IsFinite(volume) || volume <= 0f)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Volume must be positive and finite.");
    }
}
