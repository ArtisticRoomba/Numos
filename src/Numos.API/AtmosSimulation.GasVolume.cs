using JetBrains.Annotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;

namespace Numos.API;

public sealed partial class AtmosSimulation
{
    /// <summary>
    ///     Changes the volume that gas fills in one air voxel by a signed amount.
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
    ///         This call changes the host occupied volume. The gas volume is the voxel volume minus the host and stage
    ///         occupied volumes, subject to the minimum.
    ///         Numos keeps each gas volume at <see cref="AtmosConfigSnapshot.VoxelVolume" /> times
    ///         <see cref="AtmosConfigSnapshot.MinimumGasVolumeFraction" /> or more, so a shrink can apply less than
    ///         you ask for.
    ///     </para>
    ///     <para>
    ///         The docs of each <see cref="GasVolumeMode" /> value give its effect on the gas.
    ///     </para>
    ///     <para>
    ///         A change wakes the chunk and the sleeping neighbor chunk across each chunk edge that the voxel is on.
    ///         When a voxel becomes solid or void, Numos sets its occupied volume to 0.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, <paramref name="mode" /> is not defined, or the
    ///     change or the gas volume that it gives is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Changes the volume that gas fills in one air voxel at local coordinates by a signed amount.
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
    ///     volume that it gives is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Sets the volume that gas fills in one air voxel.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="gasVolume">
    ///     The gas volume, in m³. It can be more than the voxel volume. A value more than the voxel volume minus the
    ///     stage occupied volume gives a negative host occupied volume.
    /// </param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <remarks>
    ///     The floor and the wake rule are the same as for
    ///     <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />. Stages can occupy part of
    ///     the voxel too, and the call keeps their part.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, <paramref name="mode" /> is not defined, or
    ///     <paramref name="gasVolume" /> is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Sets the volume that gas fills in one air voxel at local coordinates.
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
    ///     <paramref name="gasVolume" /> is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Sets the host occupied volume in one air voxel to zero, subject to the gas volume floor.
    /// </summary>
    /// <param name="chunk">A handle identifying the target chunk.</param>
    /// <param name="localVoxelIndex">The voxel's zero-based index in the chunk's flattened storage.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the call, in m³.</returns>
    /// <remarks>
    ///     <para>
    ///         The new gas volume is the voxel volume minus the stage occupied volume, with a minimum at the gas
    ///         volume floor. At the floor the reset can keep the host occupied volume negative. A reset can decrease
    ///         the gas volume if the host occupied volume was negative.
    ///     </para>
    ///     <para>
    ///         In <see cref="GasVolumeMode.Displace" /> mode, the reset pulls gas through open faces when a voxel
    ///         that contains gas expands. The quantity and temperature of gas from these neighbors set the resulting
    ///         pressure and temperature together with the gas in the voxel.
    ///         When an object leaves the grid, use the reset.
    ///         To move an object to the next voxel, use
    ///         <see cref="MoveVoxelOccupiedVolume(AtmosChunkHandle, ushort, AtmosChunkHandle, ushort, float)" />.
    ///     </para>
    ///     <para>
    ///         The floor and the wake rule are the same as for
    ///         <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="mode" /> is not defined.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Releases the volume that the host occupies in one air voxel at local coordinates.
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
    ///     A local coordinate is not in the chunk, or <paramref name="mode" /> is not defined.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Moves volume that the host occupies from one air voxel to a different air voxel, with the gas that has no
    ///     room after the move. Call it each time an object that displaces gas moves to the next voxel.
    /// </summary>
    /// <param name="fromChunk">A handle identifying the chunk of the voxel that the object leaves.</param>
    /// <param name="fromVoxel">The zero-based index of the voxel that the object leaves.</param>
    /// <param name="toChunk">A handle identifying the chunk of the voxel that the object enters.</param>
    /// <param name="toVoxel">The zero-based index of the voxel that the object enters.</param>
    /// <param name="volume">The volume to move, in m³. It must be 0 or more.</param>
    /// <returns>The volume that Numos moved, in m³, after the clamps.</returns>
    /// <remarks>
    ///     <para>
    ///         An object that moves pushes the air in front of it around it, into the space behind it. This call does
    ///         the same in one step. The gas that has no room in the new voxel goes into the voxel that the object
    ///         moves out of. Section 3.8 of the technical documentation gives the pressure and temperature after the
    ///         move.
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
    ///         The two handles identify chunks of this simulation. A move wakes the two chunks, as
    ///         <see cref="ChangeVoxelGasVolume(AtmosChunkHandle, ushort, float, GasVolumeMode)" /> does. A move from a
    ///         voxel to the same voxel applies 0, and so does a volume too small to change the stored value of the host
    ///         occupied volume.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A voxel index is not in its chunk, or <paramref name="volume" /> is negative or not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, or the call occurs while a tick runs.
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
    ///     Moves volume that the host occupies from one air voxel to a different air voxel at local coordinates, with
    ///     the gas that has no room after the move.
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
    ///     A local coordinate is not in its chunk, or <paramref name="volume" /> is negative or not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     A voxel is solid or void, or the call occurs while a tick runs.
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
        return _kernel.MoveVoxelOccupiedVolume(fromChunk.Position, fromX, fromY, fromZ, toChunk.Position, toX, toY, toZ, volume);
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