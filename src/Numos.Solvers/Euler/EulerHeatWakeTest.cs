using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The face test that <see cref="HeatWake" /> runs for <c>euler-flow</c>. It is true for two air voxels with a
///     pressure difference of more than <see cref="EulerFlowConfig.WakePressureDelta" />.
/// </summary>
/// <remarks>
///     A sleeping chunk has no momentum, so the speed test of <see cref="EulerSweep.WakesNeighbor" /> is not true for
///     heat, and only the pressure difference wakes the chunk. A chunk with one air voxel does not wake. For heat that
///     <c>thermal-boundary</c> moves into the chunk from an active neighbour, the face test of the sweep applies.
/// </remarks>
/// <param name="wakeDelta">The normalized <see cref="EulerFlowConfig.WakePressureDelta" />.</param>
internal readonly struct EulerHeatWakeTest(Pascal wakeDelta) : IHeatWakeTest
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Wakes(int room, Pascal pressure, int otherRoom, Pascal otherPressure)
    {
        return TransportChunk.IsAirRoom(room) &&
               TransportChunk.IsAirRoom(otherRoom) &&
               EulerSweep.WakesNeighbor(0f, pressure - otherPressure, 0f, wakeDelta);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector<int> Wakes(
        Vector<int> room, Vector<Pascal> pressure, Vector<int> otherRoom, Vector<Pascal> otherPressure)
    {
        var solid = new Vector<int>(VoxelClassification.RoomSolid);
        var vacuum = new Vector<int>(VoxelClassification.RoomVoid);
        Vector<int> closed = Vector.Equals(room, solid) |
                             Vector.Equals(room, vacuum) |
                             Vector.Equals(otherRoom, solid) |
                             Vector.Equals(otherRoom, vacuum);

        Vector<int> step = Vector.GreaterThan(Vector.Abs(pressure - otherPressure), new Vector<Pascal>(wakeDelta));
        return Vector.AndNot(step, closed);
    }
}