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
///     solver view for the running call.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="EulerStageContext" /> keeps one instance per chunk incarnation, so two references are equal
///         exactly when they name the same chunk. A chunk that is unregistered and registered again gets a new
///         instance. After a restore, <see cref="EulerStageContext" /> moves each instance to the next incarnation
///         of the same chunk (see <see cref="Rebind" />). <see cref="Legacy.LegacyChunks" /> does that for every new
///         incarnation.
///     </para>
///     <para>
///         <see cref="Solver" /> is valid only during the call that bound it. Each read through it checks the tick,
///         so take spans once per chunk or tile, not once per voxel.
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
    ///     The chunk's dense id, unique among the chunks registered in its simulation.
    /// </summary>
    internal int DenseId { get; }

    /// <summary>
    ///     The <see cref="AtmosChunkVersion.Generation" /> of the chunk incarnation this instance names.
    /// </summary>
    internal long Generation { get; private set; }

    /// <summary>
    ///     Moves the instance to another incarnation of the chunk at the same dense id, position, and dimensions.
    /// </summary>
    /// <remarks>
    ///     A caller that caches work by instance across calls must drop those caches first, or else a cache outlives
    ///     the incarnation it was built for. <c>euler-flow</c> keeps such caches, so it rebinds only after a restore
    ///     has cleared them.
    /// </remarks>
    internal void Rebind(long generation)
    {
        Generation = generation;
        _sleepTimer = default;
    }

    // The timer storage of this incarnation once a call found it. Storage lives as long as the incarnation, so only
    // Rebind drops it. A view lookup per chunk and run cost the station benchmark about 0.3%.
    private FlatArray<int> _sleepTimer;

    /// <summary>
    ///     Gets the chunk's <see cref="TransportSleep.Timer" />, and creates the storage when the chunk has none.
    /// </summary>
    internal ref int GetSleepTimer()
    {
        if (!_sleepTimer.IsInitialized)
            _sleepTimer = Solver.Get(TransportSleep.Fields.Timer);

        return ref _sleepTimer[0];
    }

    /// <summary>
    ///     Sets the chunk's <see cref="TransportSleep.Timer" /> to zero, and marks the chunk changed when the timer was
    ///     not zero. A chunk without the storage already reads zero and gets none.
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
    ///     The chunk's solver view for the running call.
    /// </summary>
    // The view is rebound on every call, before any work reads it, so it never outlives its tick.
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
    ///     Whether a room id belongs to a voxel that can hold gas: neither solid nor void, the same test the chunk's
    ///     active-air list uses.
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
    ///     Converts local coordinates inside the chunk to a flat voxel index, x fastest.
    /// </summary>
    internal int GetIndexUnsafe(Int3 position)
    {
        return position.X + position.Y * Width + position.Z * Width * Height;
    }

    /// <summary>
    ///     Gets the momentum storage, or <see langword="false" /> for each axis whose storage is absent. An absent
    ///     axis holds zero momentum everywhere. Never creates storage.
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
    ///     Gets the momentum storage of all three axes, and creates each one the chunk lacks.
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
    ///     Whether any axis of a voxel's stored momentum is nonzero. An absent axis is zero, and <c>-0</c> is rest.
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
    ///     Gets the acoustic scaling factor that the chunk's momentum was last written with. See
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
