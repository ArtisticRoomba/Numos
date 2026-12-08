using System.Runtime.CompilerServices;
using Numos.API;
using Numos.Collections;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Transport;

/// <summary>
///     One registered chunk as the transport stages see it: the chunk's fixed shape and identity, and its
///     solver view for the current call.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="EulerStageContext" /> keeps one instance for each chunk incarnation, so two references are
///         equal only when they refer to the same chunk. A chunk that the host unregisters and registers again
///         receives a new instance. After a restore, <see cref="EulerStageContext" /> moves each instance to the
///         next incarnation of the same chunk (see <see cref="Rebind" />). <see cref="Legacy.LegacyChunks" /> does
///         that for each new incarnation at the same dense id, position, and dimensions.
///     </para>
///     <para>
///         <see cref="Solver" /> is applicable only during the call that bound it. Each read through it does a
///         check of the tick, so get the spans one time for each chunk or tile, not for each voxel.
///     </para>
/// </remarks>
internal sealed class TransportChunk
{
    internal TransportChunk(int denseId, long generation, Int3 gridPosition, Int3 dimensions)
    {
        DenseId = denseId;
        Generation = generation;
        GridPosition = gridPosition;
        Dimensions = dimensions;
        Width = dimensions.X;
        Height = dimensions.Y;
        Depth = dimensions.Z;
        VoxelCount = dimensions.X * dimensions.Y * dimensions.Z;
    }

    /// <summary>
    ///     The dense id of the chunk. No other chunk in its simulation has the same dense id.
    /// </summary>
    internal int DenseId { get; }

    /// <summary>
    ///     The <see cref="AtmosChunkVersion.Generation" /> of the chunk incarnation this instance names.
    /// </summary>
    internal long Generation { get; private set; }

    /// <summary>
    ///     Moves the instance to a different incarnation of the chunk at the same dense id, position, and dimensions.
    /// </summary>
    /// <remarks>
    ///     A caller that keeps a cache for each instance across calls must first discard those caches, or else a
    ///     cache stays after the end of the incarnation that the caller built it for. <c>euler-flow</c> keeps such
    ///     caches, so it rebinds only after a restore clears them.
    /// </remarks>
    internal void Rebind(long generation)
    {
        Generation = generation;
        _sleepTimer = default;
    }

    // The timer storage of this incarnation, after a call finds it. The storage stays as long as the incarnation,
    // so only Rebind clears it. A view lookup for each chunk and run cost the station benchmark approximately
    // 0.3%.
    private FlatArray<int> _sleepTimer;

    /// <summary>
    ///     Gets the chunk's <see cref="TransportSleep.Timer" />, and makes the storage when the chunk has none.
    /// </summary>
    internal ref int GetSleepTimer()
    {
        if (!_sleepTimer.IsInitialized)
            _sleepTimer = Solver.Get(TransportSleep.Fields.Timer);

        return ref _sleepTimer[0];
    }

    /// <summary>
    ///     Sets the chunk's <see cref="TransportSleep.Timer" /> to zero, and marks the chunk changed when the timer was
    ///     not zero. A chunk without the storage reads zero, and the method does not make the storage.
    /// </summary>
    internal void ResetSleepTimer()
    {
        if ((_sleepTimer.IsInitialized || Solver.TryGet(TransportSleep.Fields.Timer, out _sleepTimer)) &&
            _sleepTimer[0] != 0)
        {
            _sleepTimer[0] = 0;
            Solver.MarkChanged();
        }
    }

    internal Int3 GridPosition { get; }

    internal Int3 Dimensions { get; }

    internal int Width { get; }

    internal int Height { get; }

    internal int Depth { get; }

    internal int VoxelCount { get; }

    /// <summary>
    ///     The chunk's solver view for the current call.
    /// </summary>
    // TransportChunkCache binds the view again on each call, before work reads it, so the view does not stay
    // after its tick.
#pragma warning disable NUMOSSOLVER004
    internal AtmosSolverChunk Solver;
#pragma warning restore NUMOSSOLVER004

    internal bool IsAwake => Solver.IsAwake;

    internal int ActiveGasCount => Solver.ColumnCount;

    internal int ActiveAirCount => Solver.ActiveAirIndices.Length;

    internal AtmosChunkVersion Version => Solver.Version;

    internal long AirTopologyVersion => Solver.AirTopologyVersion;

    /// <summary>
    ///     Returns the channel index of a gas, or -1 when the chunk has no channel for it.
    /// </summary>
    internal int FindGasChannel(int gasId)
    {
        return Solver.ColumnOf(gasId);
    }

    /// <summary>
    ///     Returns <see langword="true" /> if a room id is for a voxel that can hold gas, that is, a voxel that is not
    ///     solid and not void. The active-air list of the chunk uses the same test.
    /// </summary>
    internal static bool IsAirRoom(int room)
    {
        return room != VoxelClassification.RoomSolid && room != VoxelClassification.RoomVoid;
    }

    /// <summary>
    ///     Converts a flat voxel index to local coordinates, x fastest.
    /// </summary>
    internal Int3 GetXyzInt3(int voxelIndex)
    {
        int slab = Width * Height;
        int z = voxelIndex / slab;
        int rest = voxelIndex - z * slab;
        int y = rest / Width;
        return new Int3(rest - y * Width, y, z);
    }

    /// <summary>
    ///     Converts local coordinates in the chunk to a flat voxel index, x fastest.
    /// </summary>
    internal int GetIndexUnsafe(Int3 position)
    {
        return position.X + position.Y * Width + position.Z * Width * Height;
    }

    /// <summary>
    ///     Gets the momentum storage of each axis. An absent axis gets an empty array and holds zero momentum
    ///     everywhere. The method returns <see langword="false" /> only when all three axes are absent, and it does
    ///     not make storage.
    /// </summary>
    internal bool TryGetMomentum(
        out FlatArray<KilogramMetrePerSecond> momentumX, out FlatArray<KilogramMetrePerSecond> momentumY,
        out FlatArray<KilogramMetrePerSecond> momentumZ)
    {
        bool hasX = Solver.TryGet(EulerMomentum.Fields.X, out momentumX);
        bool hasY = Solver.TryGet(EulerMomentum.Fields.Y, out momentumY);
        bool hasZ = Solver.TryGet(EulerMomentum.Fields.Z, out momentumZ);
        return hasX | hasY | hasZ;
    }

    /// <summary>
    ///     Gets the momentum storage of all three axes, and makes the storage of each axis that the chunk does not
    ///     have.
    /// </summary>
    internal void GetMomentum(
        out FlatArray<KilogramMetrePerSecond> momentumX, out FlatArray<KilogramMetrePerSecond> momentumY,
        out FlatArray<KilogramMetrePerSecond> momentumZ)
    {
        momentumX = Solver.Get(EulerMomentum.Fields.X);
        momentumY = Solver.Get(EulerMomentum.Fields.Y);
        momentumZ = Solver.Get(EulerMomentum.Fields.Z);
    }

    /// <summary>
    ///     Returns <see langword="true" /> if an axis of the stored momentum of a voxel is not zero. A missing axis
    ///     is zero, and <c>-0</c> is rest.
    /// </summary>
    internal static bool HasMomentum(
        in FlatArray<KilogramMetrePerSecond> momentumX, in FlatArray<KilogramMetrePerSecond> momentumY,
        in FlatArray<KilogramMetrePerSecond> momentumZ, int voxelIndex)
    {
        return (momentumX.Length != 0 && momentumX[voxelIndex] != 0f) ||
               (momentumY.Length != 0 && momentumY[voxelIndex] != 0f) ||
               (momentumZ.Length != 0 && momentumZ[voxelIndex] != 0f);
    }

    /// <summary>
    ///     Gets the acoustic scaling factor that the last write of the chunk's momentum used. See
    ///     <see cref="EulerAcoustic.GetScale" />.
    /// </summary>
    internal float MomentumScale => EulerAcoustic.GetScale(Solver);

    /// <summary>
    ///     Sets the acoustic scaling factor. See <see cref="EulerAcoustic.SetScale" />.
    /// </summary>
    internal void SetMomentumScale(float scale)
    {
        EulerAcoustic.SetScale(Solver, scale);
    }

    public override string ToString()
    {
        return $"TransportChunk({GridPosition})";
    }
}
