using JetBrains.Annotations;

namespace Numos.API;

public sealed partial class AtmosSimulation
{
    private readonly object _mixtureGate = new();

    /// <summary>
    ///     Mixture operations get this gate after the mixture gate of the world, and <see cref="Dispose" /> gets it
    ///     after <see cref="AtmosWorld.Gate" />. The comment on the private mixture gate of the world gives the full
    ///     order.
    /// </summary>
    internal object MixtureGate => _mixtureGate;

    /// <summary>
    ///     Gets a live view of one voxel's gas.
    /// </summary>
    /// <param name="chunk">A chunk registered with this simulation.</param>
    /// <param name="localVoxelIndex">The voxel's index within the chunk.</param>
    /// <returns>A live mixture whose reads and writes go straight to the voxel's stored state.</returns>
    /// <remarks>
    ///     The view does not operate after the host unregisters the chunk or replaces it at the same position. You can
    ///     read solid and void voxels through the view, but it rejects writes to them. A solver callback
    ///     cannot use the view while this grid is suspended.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="chunk" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not less than the chunk's voxel count.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public IGasMixture GetVoxelGasMixture(AtmosChunkHandle chunk, ushort localVoxelIndex)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            var identity = _kernel.GetVoxelMixtureIdentity(chunk.Position, localVoxelIndex);
            return new VoxelGasMixture(this, chunk.Position, identity.Generation, identity.LocalVoxelIndex);
        }
    }

    /// <summary>
    ///     Gets a live view of one voxel's gas, addressed by local coordinates.
    /// </summary>
    /// <param name="chunk">A chunk registered with this simulation.</param>
    /// <param name="x">The voxel's local X coordinate, in [0, width).</param>
    /// <param name="y">The voxel's local Y coordinate, in [0, height).</param>
    /// <param name="z">The voxel's local Z coordinate, in [0, depth).</param>
    /// <returns>A live mixture whose reads and writes go straight to the voxel's stored state.</returns>
    /// <remarks>
    ///     Behaves like <see cref="GetVoxelGasMixture(AtmosChunkHandle, ushort)" /> with the coordinates converted to
    ///     a local voxel index.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="chunk" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">A coordinate is outside the chunk's dimensions.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    public IGasMixture GetVoxelGasMixture(AtmosChunkHandle chunk, int x, int y, int z)
    {
        lock (_mixtureGate)
        {
            ThrowIfDisposed();
            var identity = _kernel.GetVoxelMixtureIdentity(chunk.Position, x, y, z);
            return new VoxelGasMixture(this, chunk.Position, identity.Generation, identity.LocalVoxelIndex);
        }
    }

    internal int ResolveGasName(string gasName)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrEmpty(gasName);
        return Config.GasRegistry.GasIdToIndex(gasName);
    }
}