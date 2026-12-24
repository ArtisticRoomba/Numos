using Numos.Maths;

namespace Numos.Workbench;

/// <summary>
///     An inclusive box of voxels in global voxel coordinates.
/// </summary>
/// <remarks>
///     A global coordinate is `chunkPosition * chunkDimensions + localCoordinate`, so it stays valid for negative
///     chunk positions. Both corners belong to the box.
/// </remarks>
/// <param name="Min">The corner with the lowest coordinates.</param>
/// <param name="Max">The corner with the highest coordinates. Each component must be at least that of <paramref name="Min" />.</param>
public readonly record struct VoxelBox(Int3 Min, Int3 Max)
{
    /// <summary>
    ///     The number of voxels along each axis.
    /// </summary>
    /// <exception cref="OverflowException">An axis has more than <see cref="int.MaxValue" /> voxels.</exception>
    public Int3 Size => checked(new Int3(Max.X - Min.X + 1, Max.Y - Min.Y + 1, Max.Z - Min.Z + 1));

    /// <summary>
    ///     The number of voxels in the box.
    /// </summary>
    /// <exception cref="OverflowException">The volume exceeds <see cref="long.MaxValue" /> voxels.</exception>
    public long VoxelCount => checked((long)Count(Min, Max));

    /// <summary>
    ///     Returns whether every component of <see cref="Max" /> is at least that of <see cref="Min" />.
    /// </summary>
    public bool IsValid => Max.X >= Min.X && Max.Y >= Min.Y && Max.Z >= Min.Z;

    /// <summary>
    ///     Returns whether a global voxel lies in the box.
    /// </summary>
    public bool Contains(Int3 point)
    {
        return point.X >= Min.X && point.X <= Max.X &&
               point.Y >= Min.Y && point.Y <= Max.Y &&
               point.Z >= Min.Z && point.Z <= Max.Z;
    }

    /// <summary>
    ///     Throws when <see cref="IsValid" /> is false.
    /// </summary>
    /// <exception cref="ArgumentException">A component of <see cref="Max" /> is below <see cref="Min" />.</exception>
    public void ThrowIfInvalid()
    {
        if (!IsValid)
        {
            throw new ArgumentException(
                $"Region max ({Max.X}, {Max.Y}, {Max.Z}) must be at least min ({Min.X}, {Min.Y}, {Min.Z}) on every axis.");
        }
    }

    /// <summary>
    ///     Splits a global coordinate into a chunk position and a local coordinate.
    /// </summary>
    /// <param name="global">The global voxel coordinate.</param>
    /// <param name="chunkDimensions">The chunk dimensions of the simulation.</param>
    /// <param name="local">The coordinate inside the chunk.</param>
    /// <returns>The chunk position.</returns>
    public static Int3 SplitGlobal(Int3 global, Int3 chunkDimensions, out Int3 local)
    {
        var chunk = new Int3(
            FloorDivide(global.X, chunkDimensions.X),
            FloorDivide(global.Y, chunkDimensions.Y),
            FloorDivide(global.Z, chunkDimensions.Z));

        local = new Int3(
            (int)(global.X - (long)chunk.X * chunkDimensions.X),
            (int)(global.Y - (long)chunk.Y * chunkDimensions.Y),
            (int)(global.Z - (long)chunk.Z * chunkDimensions.Z));

        return chunk;
    }

    internal static Int128 Count(Int3 min, Int3 max, int padding = 0)
    {
        return (Int128)((long)max.X - min.X + 1 + padding) *
               ((long)max.Y - min.Y + 1 + padding) *
               ((long)max.Z - min.Z + 1 + padding);
    }

    internal bool TryGetLocalBounds(Int3 chunk, Int3 dimensions, out Int3 low, out Int3 high)
    {
        bool intersectsX = TryClipAxis(Min.X, Max.X, chunk.X, dimensions.X, out int x0, out int x1);
        bool intersectsY = TryClipAxis(Min.Y, Max.Y, chunk.Y, dimensions.Y, out int y0, out int y1);
        bool intersectsZ = TryClipAxis(Min.Z, Max.Z, chunk.Z, dimensions.Z, out int z0, out int z1);
        low = new Int3(x0, y0, z0);
        high = new Int3(x1, y1, z1);
        return intersectsX && intersectsY && intersectsZ;
    }

    private static bool TryClipAxis(int min, int max, int chunk, int dimension, out int low, out int high)
    {
        long origin = (long)chunk * dimension;
        long first = Math.Max(min - origin, 0);
        long last = Math.Min(max - origin, dimension - 1);
        if (first > last)
        {
            low = high = 0;
            return false;
        }

        low = (int)first;
        high = (int)last;
        return true;
    }

    /// <summary>
    ///     Divides and rounds toward negative infinity.
    /// </summary>
    internal static int FloorDivide(int value, int divisor)
    {
        int quotient = value / divisor;
        return value % divisor != 0 && (value < 0 != divisor < 0) ? quotient - 1 : quotient;
    }
}
