using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;

namespace Numos.SimDrawer;

/// <summary>
///     Calculates the velocity of each voxel of a chunk snapshot.
/// </summary>
/// <param name="snapshot">
///     A snapshot that has at least <see cref="SimulationFrameBuilder.VelocitySnapshotFields" />.
/// </param>
/// <param name="config">The configuration that supplies the voxel volume and the molar masses.</param>
/// <param name="velocityX">
///     Receives the X velocity of each voxel, in m/s. Its length is the chunk's voxel count.
/// </param>
/// <param name="velocityY">Receives the Y velocity of each voxel, in m/s.</param>
/// <param name="velocityZ">Receives the Z velocity of each voxel, in m/s.</param>
/// <returns>
///     <see langword="false" /> when the reader cannot calculate the velocity of this snapshot. Its voxels then have
///     NaN velocity.
/// </returns>
/// <remarks>
///     Numos stores no velocity. A transport stage keeps the data that it calculates velocity from, such as momentum in
///     a chunk field, so the host supplies the reader that knows that stage. A host can run several builds at the same
///     time, so the reader must not change shared state.
/// </remarks>
public delegate bool ChunkVelocityReader(
    in AtmosChunkSnapshot snapshot,
    AtmosConfig config,
    [ElementQuantity("velocity")] Span<float> velocityX,
    [ElementQuantity("velocity")] Span<float> velocityY,
    [ElementQuantity("velocity")] Span<float> velocityZ);
