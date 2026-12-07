using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;

namespace Numos.SimDrawer;

/// <summary>
///     Computes the velocity of every voxel of a chunk snapshot.
/// </summary>
/// <param name="snapshot">
///     A snapshot taken with at least <see cref="SimulationFrameBuilder.VelocitySnapshotFields" />.
/// </param>
/// <param name="config">The configuration that supplies the voxel volume and the molar masses.</param>
/// <param name="velocityX">Receives the X velocity of each voxel, in m/s. Its length is the chunk's voxel count.</param>
/// <param name="velocityY">Receives the Y velocity of each voxel, in m/s.</param>
/// <param name="velocityZ">Receives the Z velocity of each voxel, in m/s.</param>
/// <returns>
///     <see langword="false" /> when the reader cannot compute the velocity of this snapshot. Its voxels then read
///     NaN velocity.
/// </returns>
/// <remarks>
///     Numos stores no velocity. A transport stage keeps whatever it derives velocity from, such as momentum in a
///     chunk field, so the host supplies the reader that knows that stage. <see cref="SimulationFrameBuilder" /> calls
///     it from several threads at once, so it must not change shared state.
/// </remarks>
public delegate bool ChunkVelocityReader(
    in AtmosChunkSnapshot snapshot,
    AtmosConfig config,
    [ElementQuantity("velocity")] Span<float> velocityX,
    [ElementQuantity("velocity")] Span<float> velocityY,
    [ElementQuantity("velocity")] Span<float> velocityZ);
