using JetBrains.Annotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;

namespace Numos.API;

public sealed partial class AtmosSimulation
{
    /// <summary>
    ///     Changes the volume that gas fills in one air voxel by a signed amount, and records one replay operation.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasVolumeChange">
    ///     The change, in cubic metres (m³). A positive change gives the gas more room, and a negative change takes room
    ///     from it.
    /// </param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The change of the voxel's gas volume that Numos applied, in m³, after the floor.</returns>
    /// <remarks>
    ///     <para>
    ///         The host owns part of each voxel's volume, and the gas fills the rest. This call moves the host's part.
    ///         Numos keeps each gas volume at <see cref="AtmosConfigSnapshot.VoxelVolume" /> times
    ///         <see cref="AtmosConfigSnapshot.MinimumGasVolumeFraction" /> or more, so a shrink can apply less than
    ///         you ask for.
    ///     </para>
    ///     <para>
    ///         <see cref="GasVolumeMode.Compress" /> keeps the gas and heats or cools it. Use it for a pressure pulse.
    ///         <see cref="GasVolumeMode.Displace" /> pushes the gas that no longer fits into the voxels around it, and a
    ///         growth pulls gas back from them. Use it for furniture and moving objects.
    ///         <see cref="GasVolumeMode.Delete" /> removes the gas that no longer fits. Use it for map loads. The
    ///         technical documentation gives the rules in section 3.8, "Occupied volume".
    ///     </para>
    ///     <para>
    ///         A change wakes the chunk and the sleeping neighbor chunk across each chunk edge that the voxel is on. A
    ///         call that changes nothing records nothing. When a voxel becomes solid or void, Numos sets its occupied
    ///         volume to 0.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, <paramref name="mode" /> is not defined, or the
    ///     change or the gas volume that it gives is not finite. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float ChangeVoxelGasVolume(
        AtmosChunkHandle chunk, ushort localVoxelIndex, [Quantity("volume")] float gasVolumeChange, GasVolumeMode mode)
    {
        ThrowIfDisposed();
        return _kernel.ChangeVoxelGasVolume(chunk.Position, localVoxelIndex, gasVolumeChange, mode);
    }

    /// <summary>
    ///     Changes the volume that gas fills in one air voxel at local coordinates by a signed amount, and records one
    ///     replay operation.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasVolumeChange">The change, in m³. A positive change gives the gas more room.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The change of the voxel's gas volume that Numos applied, in m³, after the floor.</returns>
    /// <remarks>
    ///     This overload does the same as
    ///     <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, <paramref name="mode" /> is not defined, or the change or the gas
    ///     volume that it gives is not finite. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float ChangeVoxelGasVolume(
        AtmosChunkHandle chunk, int x, int y, int z, [Quantity("volume")] float gasVolumeChange, GasVolumeMode mode)
    {
        ThrowIfDisposed();
        return _kernel.ChangeVoxelGasVolume(chunk.Position, x, y, z, gasVolumeChange, mode);
    }

    /// <summary>
    ///     Sets the volume that gas fills in one air voxel, and records one replay operation.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasVolume">
    ///     The gas volume, in m³. A value over the voxel volume less the volume that stages occupy is valid, and gives
    ///     the gas more than the voxel volume.
    /// </param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <remarks>
    ///     The floor, the modes and the wake rule are the same as for
    ///     <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />. Stages can occupy part of
    ///     the voxel too, and the call keeps their part.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, <paramref name="mode" /> is not defined, or
    ///     <paramref name="gasVolume" /> is not finite. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float SetVoxelGasVolume(
        AtmosChunkHandle chunk, ushort localVoxelIndex, [Quantity("volume")] float gasVolume, GasVolumeMode mode)
    {
        ThrowIfDisposed();
        return _kernel.SetVoxelGasVolume(chunk.Position, localVoxelIndex, gasVolume, mode);
    }

    /// <summary>
    ///     Sets the volume that gas fills in one air voxel at local coordinates, and records one replay operation.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="gasVolume">The gas volume, in m³.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <remarks>
    ///     This overload does the same as <see cref="SetVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, <paramref name="mode" /> is not defined, or
    ///     <paramref name="gasVolume" /> is not finite. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float SetVoxelGasVolume(
        AtmosChunkHandle chunk, int x, int y, int z, [Quantity("volume")] float gasVolume, GasVolumeMode mode)
    {
        ThrowIfDisposed();
        return _kernel.SetVoxelGasVolume(chunk.Position, x, y, z, gasVolume, mode);
    }

    /// <summary>
    ///     Frees the volume that the host occupies in one air voxel, and records one replay operation.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <remarks>
    ///     <para>
    ///         The gas gets the voxel volume less the volume that stages occupy. Under
    ///         <see cref="GasVolumeMode.Displace" />, the reset pulls gas from the voxels around it, so its pressure and
    ///         temperature stay the same when those voxels can supply the gas. Use it when an object leaves the grid.
    ///         To move an object to the next voxel, use
    ///         <see cref="MoveVoxelOccupiedVolume(AtmosChunkHandle, ushort, AtmosChunkHandle, ushort, float)" />.
    ///     </para>
    ///     <para>
    ///         The floor, the modes and the wake rule are the same as for
    ///         <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="mode" /> is not defined. Numos
    ///     records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float ResetVoxelGasVolume(AtmosChunkHandle chunk, ushort localVoxelIndex, GasVolumeMode mode)
    {
        ThrowIfDisposed();
        return _kernel.ResetVoxelGasVolume(chunk.Position, localVoxelIndex, mode);
    }

    /// <summary>
    ///     Frees the volume that the host occupies in one air voxel at local coordinates, and records one replay
    ///     operation.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <remarks>
    ///     This overload does the same as <see cref="ResetVoxelGasVolume(AtmosChunkHandle, ushort, GasVolumeMode)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in the chunk, or <paramref name="mode" /> is not defined. Numos records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float ResetVoxelGasVolume(AtmosChunkHandle chunk, int x, int y, int z, GasVolumeMode mode)
    {
        ThrowIfDisposed();
        return _kernel.ResetVoxelGasVolume(chunk.Position, x, y, z, mode);
    }

    /// <summary>
    ///     Moves volume that the host occupies from one air voxel to another, with the gas that no longer fits, and
    ///     records one replay operation. Call it each time an object that displaces gas moves to the next voxel.
    /// </summary>
    /// <param name="fromChunk">A handle identifying the chunk of the voxel that the object leaves.</param>
    /// <param name="fromVoxel">The zero-based index of the voxel that the object leaves.</param>
    /// <param name="toChunk">A handle identifying the chunk of the voxel that the object enters.</param>
    /// <param name="toVoxel">The zero-based index of the voxel that the object enters.</param>
    /// <param name="volume">The volume to move, in m³. It must be 0 or more.</param>
    /// <returns>The volume that Numos moved, in m³, after the clamps.</returns>
    /// <remarks>
    ///     <para>
    ///         A real object pushes the air ahead of it around itself into the space that it leaves, so the gas volume
    ///         of the room does not change. This call does the same in one step. The gas that no longer fits in the
    ///         voxel that the object enters goes into the voxel that it leaves, which gains exactly that room. The
    ///         entered voxel keeps its pressure and temperature. The left voxel mixes the gas in at constant volume, so
    ///         when the two voxels hold the same gas, both keep their pressure and temperature.
    ///     </para>
    ///     <para>
    ///         Numos moves no more than the host occupies in the left voxel, and no more than the entered voxel can give
    ///         before it reaches <see cref="AtmosConfigSnapshot.VoxelVolume" /> times
    ///         <see cref="AtmosConfigSnapshot.MinimumGasVolumeFraction" />. The call takes no
    ///         <see cref="GasVolumeMode" />, because a move always displaces. Place the object first with
    ///         <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" /> and
    ///         <see cref="GasVolumeMode.Displace" />.
    ///     </para>
    ///     <para>
    ///         Use two adjacent voxels. A move to a voxel further away carries the gas there with no flow between. An
    ///         object larger than one voxel's room needs several voxels, because each voxel keeps the floor for its
    ///         gas. Move each of its voxels with its own call.
    ///     </para>
    ///     <para>
    ///         Both handles name chunks of this simulation. A move wakes both chunks and the sleeping neighbor chunk
    ///         across each chunk edge that a voxel is on. A move that applies 0 records nothing. A move from a voxel to
    ///         itself applies 0, and so does a volume too small to change the stored host occupied volume of a voxel.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A voxel index is not in its chunk, or <paramref name="volume" /> is negative or not finite. Numos records
    ///     nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the position of a handle.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float MoveVoxelOccupiedVolume(
        AtmosChunkHandle fromChunk,
        ushort fromVoxel,
        AtmosChunkHandle toChunk,
        ushort toVoxel,
        [Quantity("volume")] float volume)
    {
        ThrowIfDisposed();
        return _kernel.MoveVoxelOccupiedVolume(fromChunk.Position, fromVoxel, toChunk.Position, toVoxel, volume);
    }

    /// <summary>
    ///     Moves volume that the host occupies from one air voxel to another at local coordinates, with the gas that no
    ///     longer fits, and records one replay operation.
    /// </summary>
    /// <param name="fromChunk">A handle identifying the chunk of the voxel that the object leaves.</param>
    /// <param name="fromX">The zero-based local x-coordinate of the voxel that the object leaves.</param>
    /// <param name="fromY">The zero-based local y-coordinate of the voxel that the object leaves.</param>
    /// <param name="fromZ">The zero-based local z-coordinate of the voxel that the object leaves.</param>
    /// <param name="toChunk">A handle identifying the chunk of the voxel that the object enters.</param>
    /// <param name="toX">The zero-based local x-coordinate of the voxel that the object enters.</param>
    /// <param name="toY">The zero-based local y-coordinate of the voxel that the object enters.</param>
    /// <param name="toZ">The zero-based local z-coordinate of the voxel that the object enters.</param>
    /// <param name="volume">The volume to move, in m³. It must be 0 or more.</param>
    /// <returns>The volume that Numos moved, in m³, after the clamps.</returns>
    /// <remarks>
    ///     This overload does the same as
    ///     <see cref="MoveVoxelOccupiedVolume(AtmosChunkHandle, ushort, AtmosChunkHandle, ushort, float)" />.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A local coordinate is not in its chunk, or <paramref name="volume" /> is negative or not finite. Numos
    ///     records nothing.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, or a tick is running. Numos records nothing.
    /// </exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the position of a handle.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float MoveVoxelOccupiedVolume(
        AtmosChunkHandle fromChunk,
        int fromX,
        int fromY,
        int fromZ,
        AtmosChunkHandle toChunk,
        int toX,
        int toY,
        int toZ,
        [Quantity("volume")] float volume)
    {
        ThrowIfDisposed();
        return _kernel.MoveVoxelOccupiedVolume(
            fromChunk.Position, fromX, fromY, fromZ, toChunk.Position, toX, toY, toZ, volume);
    }

    /// <summary>
    ///     Gets the volume that gas fills in one voxel.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <returns>
    ///     The gas volume, in m³, as <see cref="AtmosVoxelSnapshot.GasVolume" /> gives it. A solid voxel has no room
    ///     for gas, so it reads 0. A void voxel reads the voxel volume.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is not in the chunk.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float GetVoxelGasVolume(AtmosChunkHandle chunk, ushort localVoxelIndex)
    {
        ThrowIfDisposed();
        return _kernel.GetVoxelGasVolume(chunk.Position, localVoxelIndex);
    }

    /// <summary>
    ///     Gets the volume that gas fills in one voxel at local coordinates.
    /// </summary>
    /// <param name="chunk">A handle identifying the chunk.</param>
    /// <param name="x">The zero-based local x-coordinate.</param>
    /// <param name="y">The zero-based local y-coordinate.</param>
    /// <param name="z">The zero-based local z-coordinate.</param>
    /// <returns>
    ///     The gas volume, in m³: 0 for a solid voxel, and the voxel volume for a void voxel.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">A local coordinate is not in the chunk.</exception>
    /// <exception cref="KeyNotFoundException">No chunk is registered at the handle's position.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    [PublicAPI]
    [return: Quantity("volume")]
    public float GetVoxelGasVolume(AtmosChunkHandle chunk, int x, int y, int z)
    {
        ThrowIfDisposed();
        return _kernel.GetVoxelGasVolume(chunk.Position, x, y, z);
    }
}
