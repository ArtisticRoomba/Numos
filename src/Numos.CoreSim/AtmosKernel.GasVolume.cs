using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.CoreSim;

internal sealed partial class AtmosKernel
{
    private const string GasVolumeStageName = "gas-volume";

    [NumosIgnore]
    private ChunkCommit? _gasVolumeCommit;

    /// <summary>
    ///     Changes the gas volume of one air voxel by a signed amount, through its host occupied volume.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's flat local index.</param>
    /// <param name="gasVolumeChange">The change, in m³. A positive change gives the gas more room.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The change of the voxel's gas volume after the floor clamp, in m³.</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, <paramref name="mode" /> is not defined, or the change
    ///     or the host occupied volume it gives is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void, or a tick is running.</exception>
    internal CubicMetre ChangeVoxelGasVolume(
        Int3 position, ushort localVoxelIndex, CubicMetre gasVolumeChange, GasVolumeMode mode)
    {
        ThrowIfNotFinite(gasVolumeChange, nameof(gasVolumeChange));
        ThrowIfUndefined(mode);
        lock (StateGate)
        {
            var chunk = GetGasVolumeChunk(position, localVoxelIndex);
            CubicMetre before = chunk.GetGasVolume(localVoxelIndex);
            CubicMetre hostVolume = chunk.HostOccupiedVolume[localVoxelIndex] - gasVolumeChange;
            ApplyHostOccupiedVolume(chunk, position, localVoxelIndex, hostVolume, mode, nameof(gasVolumeChange));
            return chunk.GetGasVolume(localVoxelIndex) - before;
        }
    }

    /// <summary>
    ///     Sets the gas volume of one air voxel, through its host occupied volume. The host occupied volume becomes
    ///     <c>V − stage − gasVolume</c>, so a value over <c>V − stage</c> gives a negative host occupied volume.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's flat local index.</param>
    /// <param name="gasVolume">The gas volume, in m³, before the floor clamp.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the change, in m³.</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, <paramref name="mode" /> is not defined, or the gas
    ///     volume or the host occupied volume it gives is not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void, or a tick is running.</exception>
    internal CubicMetre SetVoxelGasVolume(Int3 position, ushort localVoxelIndex, CubicMetre gasVolume, GasVolumeMode mode)
    {
        ThrowIfNotFinite(gasVolume, nameof(gasVolume));
        ThrowIfUndefined(mode);
        lock (StateGate)
        {
            var chunk = GetGasVolumeChunk(position, localVoxelIndex);
            CubicMetre hostVolume = _config.VoxelVolume - chunk.StageOccupiedVolume[localVoxelIndex] - gasVolume;
            ApplyHostOccupiedVolume(chunk, position, localVoxelIndex, hostVolume, mode, nameof(gasVolume));
            return chunk.GetGasVolume(localVoxelIndex);
        }
    }

    /// <summary>
    ///     Sets the host occupied volume of one air voxel to 0. The voxel's gas volume becomes <c>V − stage</c>, so the
    ///     reset leaves the volume that stages occupy.
    /// </summary>
    /// <param name="position">The target chunk's grid position.</param>
    /// <param name="localVoxelIndex">The voxel's flat local index.</param>
    /// <param name="mode">What the change does with the voxel's gas.</param>
    /// <returns>The voxel's gas volume after the reset, in m³.</returns>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="localVoxelIndex" /> is not in the chunk, or <paramref name="mode" /> is not defined.
    /// </exception>
    /// <exception cref="InvalidOperationException">The voxel is solid or void, or a tick is running.</exception>
    internal CubicMetre ResetVoxelGasVolume(Int3 position, ushort localVoxelIndex, GasVolumeMode mode)
    {
        ThrowIfUndefined(mode);
        lock (StateGate)
        {
            var chunk = GetGasVolumeChunk(position, localVoxelIndex);
            ApplyHostOccupiedVolume(chunk, position, localVoxelIndex, 0f, mode, nameof(mode));
            return chunk.GetGasVolume(localVoxelIndex);
        }
    }

    /// <summary>
    ///     Does <see cref="ChangeVoxelGasVolume(Int3, ushort, CubicMetre, GasVolumeMode)" /> for a voxel at local
    ///     coordinates.
    /// </summary>
    internal CubicMetre ChangeVoxelGasVolume(
        Int3 position, int x, int y, int z, CubicMetre gasVolumeChange, GasVolumeMode mode)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            return ChangeVoxelGasVolume(position, GetValidatedVoxelIndex(chunk, x, y, z), gasVolumeChange, mode);
        }
    }

    /// <summary>
    ///     Does <see cref="SetVoxelGasVolume(Int3, ushort, CubicMetre, GasVolumeMode)" /> for a voxel at local
    ///     coordinates.
    /// </summary>
    internal CubicMetre SetVoxelGasVolume(Int3 position, int x, int y, int z, CubicMetre gasVolume, GasVolumeMode mode)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            return SetVoxelGasVolume(position, GetValidatedVoxelIndex(chunk, x, y, z), gasVolume, mode);
        }
    }

    /// <summary>
    ///     Does <see cref="ResetVoxelGasVolume(Int3, ushort, GasVolumeMode)" /> for a voxel at local coordinates.
    /// </summary>
    internal CubicMetre ResetVoxelGasVolume(Int3 position, int x, int y, int z, GasVolumeMode mode)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            return ResetVoxelGasVolume(position, GetValidatedVoxelIndex(chunk, x, y, z), mode);
        }
    }

    /// <summary>
    ///     Gets the volume that gas fills in one voxel, in m³. A solid voxel reads 0 and a void voxel the voxel volume.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No chunk is registered at <paramref name="position" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="localVoxelIndex" /> is not in the chunk.</exception>
    internal CubicMetre GetVoxelGasVolume(Int3 position, ushort localVoxelIndex)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            ValidateVoxelIndex(chunk, localVoxelIndex);
            return GetHostGasVolume(chunk, localVoxelIndex);
        }
    }

    /// <summary>
    ///     Does <see cref="GetVoxelGasVolume(Int3, ushort)" /> for a voxel at local coordinates.
    /// </summary>
    internal CubicMetre GetVoxelGasVolume(Int3 position, int x, int y, int z)
    {
        lock (StateGate)
        {
            var chunk = GetChunk(position);
            return GetHostGasVolume(chunk, GetValidatedVoxelIndex(chunk, x, y, z));
        }
    }

    // The chunk keeps the voxel volume for a solid voxel, so the pressure coefficient stays finite. A host read says 0,
    // because a solid voxel has no room for gas. A void voxel has no occupied volume, so it reads the voxel volume.
    private static CubicMetre GetHostGasVolume(AtmosChunk chunk, ushort index)
    {
        return chunk.VoxelRoomMap[index] == VoxelClassification.RoomSolid ? 0f : chunk.GetGasVolume(index);
    }

    // Replay stores the requested host occupied volume through the path of the live calls, so the floor clamp and the
    // Displace fallback run again with the state that replay reached.
    private void SetVoxelHostOccupiedVolume(
        Int3 position, ushort localVoxelIndex, CubicMetre hostOccupiedVolume, GasVolumeMode mode)
    {
        ThrowIfUndefined(mode);
        lock (StateGate)
        {
            var chunk = GetGasVolumeChunk(position, localVoxelIndex);
            ApplyHostOccupiedVolume(
                chunk, position, localVoxelIndex, hostOccupiedVolume, mode, nameof(hostOccupiedVolume));
        }
    }

    // Every mode throws inside a tick, so the host field only holds writes that a recording can hold.
    private AtmosChunk GetGasVolumeChunk(Int3 position, ushort localVoxelIndex)
    {
        ThrowIfTickExecuting("change the gas volume of a voxel");
        var chunk = GetChunk(position);
        ValidateVoxelIndex(chunk, localVoxelIndex);
        if (!VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[localVoxelIndex]))
        {
            throw new InvalidOperationException(
                "Only an air voxel can have an occupied volume. A solid or void voxel has no gas volume.");
        }

        return chunk;
    }

    /// <summary>
    ///     Clamps and stores the requested host occupied volume <paramref name="hostVolume" /> of one air voxel, in m³,
    ///     applies <paramref name="mode" /> to its gas, wakes the chunks the change affects, and records the request.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A request that the clamp leaves at the stored bits changes, wakes and records nothing.
    ///     </para>
    ///     <para>
    ///         <see cref="GasVolumeMode.Displace" /> gathers the leaving gas, or the gas that a growth pulls, from the
    ///         state before the change. When a shrinking voxel has no receiver, the change compresses the gas. If not,
    ///         the commit stores the change with <see cref="GasVolumeMode.Delete" /> and closes before the deposit
    ///         opens its own commits, because the voxel's chunk can also hold receivers or suppliers. A growth without
    ///         a supplier keeps the moles and the temperature, as <see cref="GasVolumeMode.Delete" /> does.
    ///     </para>
    /// </remarks>
    private void ApplyHostOccupiedVolume(
        AtmosChunk chunk, Int3 position, ushort index, CubicMetre hostVolume, GasVolumeMode mode, string parameterName)
    {
        if (!float.IsFinite(hostVolume) ||
            !float.IsFinite(_config.VoxelVolume - chunk.StageOccupiedVolume[index] - hostVolume))
        {
            throw new ArgumentOutOfRangeException(
                parameterName, "The host occupied volume and the gas volume that it gives must be finite.");
        }

        CubicMetre applied = chunk.ClampOccupiedVolume(index, OccupiedVolumeField.Host, hostVolume);
        if (BitConverter.SingleToInt32Bits(applied) == BitConverter.SingleToInt32Bits(chunk.HostOccupiedVolume[index]))
            return;

        GasVolumeMode commitMode = mode;
        ClassificationDisplacement? displaced = null;
        if (mode == GasVolumeMode.Displace)
        {
            commitMode = GasVolumeMode.Delete;
            CubicMetre oldGasVolume = chunk.GetGasVolume(index);
            CubicMetre newGasVolume = chunk.PreviewGasVolume(index, OccupiedVolumeField.Host, applied);
            if (newGasVolume < oldGasVolume && !chunk.IsVacuum[index])
            {
                displaced = BeginDisplacement();
                displaced.AddShrinkingVoxel(chunk, index, oldGasVolume, newGasVolume);
                displaced.Gather(_chunkMap, _config);
                if (!displaced.HasReceivers)
                    commitMode = GasVolumeMode.Compress;
            }
            else if (newGasVolume > oldGasVolume && !chunk.IsVacuum[index])
            {
                displaced = BeginDisplacement();
                displaced.GatherPull(chunk, index, oldGasVolume, newGasVolume, _chunkMap, _config);
            }
        }

        CommitHostOccupiedVolume(chunk, index, applied, commitMode);
        displaced?.Deposit(_config);
        WakeAfterGasVolumeChange(chunk, position, index);
        if (ShouldRecord) RecordOperation(new SetVoxelOccupiedVolumeOperation(position, index, hostVolume, mode));
    }

    /// <summary>
    ///     Moves host occupied volume from one air voxel to another, and the gas that no longer fits in
    ///     <paramref name="toIndex" /> into <paramref name="fromIndex" />.
    /// </summary>
    /// <param name="fromPosition">The grid position of the chunk that holds the voxel the object leaves.</param>
    /// <param name="fromIndex">The flat local index of the voxel the object leaves.</param>
    /// <param name="toPosition">The grid position of the chunk that holds the voxel the object enters.</param>
    /// <param name="toIndex">The flat local index of the voxel the object enters.</param>
    /// <param name="volume">The requested volume, in m³, before the clamps.</param>
    /// <returns>
    ///     The volume that moved, in m³: <paramref name="volume" />, limited to the host occupied volume of the first
    ///     voxel and to the room above the floor in the second, then rounded to what the second voxel's float gains.
    ///     A move from a voxel to itself, or one that leaves the bits of either voxel's host occupied volume as they
    ///     are, returns 0.
    /// </returns>
    /// <remarks>
    ///     The second voxel shrinks as <see cref="GasVolumeMode.Delete" /> does, so it keeps its pressure and
    ///     temperature. The first voxel grows by the same volume and receives the removed gas, mixed at constant volume.
    ///     A move that applies 0 changes, wakes and records nothing.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No chunk is registered at one of the positions.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A voxel index is not in its chunk, or <paramref name="volume" /> is negative or not finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">A voxel is solid or void, or a tick is running.</exception>
    internal CubicMetre MoveVoxelOccupiedVolume(
        Int3 fromPosition, ushort fromIndex, Int3 toPosition, ushort toIndex, CubicMetre volume)
    {
        ThrowIfNotFinite(volume, nameof(volume));
        if (volume < 0f)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "The volume must not be negative.");

        lock (StateGate)
        {
            var from = GetGasVolumeChunk(fromPosition, fromIndex);
            var to = GetGasVolumeChunk(toPosition, toIndex);
            if (ReferenceEquals(from, to) && fromIndex == toIndex)
                return 0f;

            CubicMetre fromHost = from.HostOccupiedVolume[fromIndex];
            CubicMetre toHost = to.HostOccupiedVolume[toIndex];
            CubicMetre limit = MathF.Min(volume, MathF.Max(fromHost, 0f));
            CubicMetre room = to.ClampOccupiedVolume(toIndex, OccupiedVolumeField.Host, toHost + volume) - toHost;
            CubicMetre applied = MathF.Min(limit, MathF.Max(room, 0f));
            if (!(applied > 0f))
                return 0f;

            // The sum toHost + applied rounds, so the target can gain a little more or less than applied. The
            // moved volume is what the target's bits gain. A step down keeps it within the limit, or else the
            // source could go below 0.
            CubicMetre toApplied = to.ClampOccupiedVolume(toIndex, OccupiedVolumeField.Host, toHost + applied);
            CubicMetre moved = toApplied - toHost;
            while (moved > limit)
            {
                toApplied = MathF.BitDecrement(toApplied);
                moved = toApplied - toHost;
            }

            CubicMetre fromApplied = fromHost - moved;
            if (!(moved > 0f) ||
                BitConverter.SingleToInt32Bits(fromApplied) == BitConverter.SingleToInt32Bits(fromHost))
                return 0f;

            CubicMetre oldGasVolume = to.GetGasVolume(toIndex);
            CubicMetre newGasVolume = to.PreviewGasVolume(toIndex, OccupiedVolumeField.Host, toApplied);
            ClassificationDisplacement? displaced = null;
            if (newGasVolume < oldGasVolume && !to.IsVacuum[toIndex])
            {
                displaced = BeginDisplacement();
                displaced.AddShrinkingVoxel(to, toIndex, oldGasVolume, newGasVolume);
                displaced.GatherInto(from, fromIndex, _config);
            }

            // The first voxel grows before the deposit, so the gas that it receives mixes in its new volume.
            CommitHostOccupiedVolume(to, toIndex, toApplied, GasVolumeMode.Delete);
            CommitHostOccupiedVolume(from, fromIndex, fromApplied, GasVolumeMode.Delete);
            displaced?.Deposit(_config);
            WakeAfterGasVolumeChange(to, toPosition, toIndex);
            WakeAfterGasVolumeChange(from, fromPosition, fromIndex);
            if (ShouldRecord)
            {
                RecordOperation(
                    new MoveVoxelOccupiedVolumeOperation(fromPosition, fromIndex, toPosition, toIndex, volume));
            }

            return moved;
        }
    }

    /// <summary>
    ///     Does <see cref="MoveVoxelOccupiedVolume(Int3, ushort, Int3, ushort, CubicMetre)" /> for two voxels at local
    ///     coordinates.
    /// </summary>
    internal CubicMetre MoveVoxelOccupiedVolume(
        Int3 fromPosition, int fromX, int fromY, int fromZ, Int3 toPosition, int toX, int toY, int toZ,
        CubicMetre volume)
    {
        lock (StateGate)
        {
            ushort fromIndex = GetValidatedVoxelIndex(GetChunk(fromPosition), fromX, fromY, fromZ);
            ushort toIndex = GetValidatedVoxelIndex(GetChunk(toPosition), toX, toY, toZ);
            return MoveVoxelOccupiedVolume(fromPosition, fromIndex, toPosition, toIndex, volume);
        }
    }

    private void CommitHostOccupiedVolume(AtmosChunk chunk, ushort index, CubicMetre hostVolume, GasVolumeMode mode)
    {
        ChunkCommit commit = _gasVolumeCommit ??= new ChunkCommit();
        if (Interlocked.CompareExchange(ref chunk.OpenWriter, commit, null) != null)
            throw new InvalidOperationException("A writer is open on the chunk whose gas volume changes.");

        try
        {
            commit.Open(chunk, null, _config, GasVolumeStageName, isChecked: false);
            commit.CaptureColumns();
            commit.ChangeVolume(index, OccupiedVolumeField.Host, hostVolume, mode);
        }
        finally
        {
            commit.Close();
            Volatile.Write(ref chunk.OpenWriter, null);
        }
    }

    private void WakeAfterGasVolumeChange(AtmosChunk chunk, Int3 position, ushort index)
    {
        var voxel = chunk.GetXyzInt3(index);
        chunk.KeepAwake();
        WakeSleepingNeighbors(position, GetChunkFaces(chunk.Dimensions, voxel.X, voxel.Y, voxel.Z));
        chunk.MarkChanged();
    }

    private static void ThrowIfNotFinite(CubicMetre value, string parameterName)
    {
        if (!float.IsFinite(value))
            throw new ArgumentOutOfRangeException(parameterName, value, "The volume must be finite.");
    }

    private static void ThrowIfUndefined(GasVolumeMode mode)
    {
        if (mode > GasVolumeMode.Delete)
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "The gas volume mode is not defined.");
    }
}
