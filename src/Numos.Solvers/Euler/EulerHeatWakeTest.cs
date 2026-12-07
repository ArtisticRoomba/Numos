using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The face test <see cref="HeatWake" /> runs for <c>euler-flow</c>: two air voxels whose pressures differ by more
///     than <see cref="EulerFlowConfig.WakePressureDelta" />.
/// </summary>
/// <remarks>
///     A sleeping chunk carries no momentum, so the speed half of <see cref="EulerSweep.WakesNeighbor" /> never fires.
///     A chunk with one air voxel stays asleep. Heat that <c>thermal-boundary</c> sends in from an active neighbour
///     still meets the face test of the sweep.
/// </remarks>
/// <param name="wakeDelta">The normalized <see cref="EulerFlowConfig.WakePressureDelta" />.</param>
internal readonly struct EulerHeatWakeTest(Pascal wakeDelta) : IHeatWakeTest
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Wakes(int room, Pascal pressure, int otherRoom, Pascal otherPressure)
    {
        return TransportChunk.IsAirRoom(room) && TransportChunk.IsAirRoom(otherRoom) &&
               EulerSweep.WakesNeighbor(0f, pressure - otherPressure, 0f, wakeDelta);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector<int> Wakes(
        Vector<int> room, Vector<Pascal> pressure, Vector<int> otherRoom, Vector<Pascal> otherPressure)
    {
        var solid = new Vector<int>(VoxelClassification.RoomSolid);
        var vacuum = new Vector<int>(VoxelClassification.RoomVoid);
        Vector<int> closed = Vector.Equals(room, solid) | Vector.Equals(room, vacuum) |
                             Vector.Equals(otherRoom, solid) | Vector.Equals(otherRoom, vacuum);
        Vector<int> step = Vector.GreaterThan(Vector.Abs(pressure - otherPressure), new Vector<Pascal>(wakeDelta));
        return Vector.AndNot(step, closed);
    }
}
