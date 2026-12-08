using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Classifies the six faces of every air voxel in a chunk for the Euler sweeps, once per tick, from
///     <see cref="AtmosSolverChunk.Classification" /> of the chunk and of its six neighbours.
/// </summary>
/// <remarks>
///     <para>
///         Each air voxel gets two bit masks indexed by the direction slots of
///         <see cref="FaceDirections" /> (NegX, PosX, NegY, PosY, NegZ, PosZ, so the
///         opposite of slot <c>d</c> is <c>d ^ 1</c>). A set bit in the open mask means the neighbour is an air
///         voxel, in this chunk or in the registered chunk across the face. A set bit in the void mask means the
///         neighbour is <see cref="VoxelClassification.RoomVoid" />, a sink that swallows whatever crosses the face.
///         A face with neither bit is a wall: a solid voxel, or the edge of the grid where no chunk is registered.
///     </para>
///     <para>
///         The masks describe geometry only. Whether an open face into another chunk is actually solved this tick
///         depends on that chunk being active, which <see cref="EulerSweep" /> decides per sweep from the
///         workspace's neighbour slots. The masks do not change when a chunk is activated mid-tick.
///     </para>
///     <para>
///         Solid and void voxels carry zero masks. The sweep decides a face from the masks of both cells, so the
///         two air cells of a shared face always agree by construction.
///     </para>
///     <para>
///         A face that <see cref="AtmosSolverChunk.BlockedFaces" /> blocks on either side gets neither bit, also
///         toward a void neighbour, so it is a wall. When neither the chunk nor a registered neighbour has
///         <see cref="AtmosSolverChunk.HasRestrictedFaces" />, no mask is read.
///     </para>
/// </remarks>
internal static class EulerFaceTopology
{
    /// <summary>
    ///     Fills the masks for every voxel in <paramref name="chunk" />'s active-air list and zeroes the rest.
    /// </summary>
    /// <param name="chunk">The chunk whose classification the masks describe.</param>
    /// <param name="neighborChunks">
    ///     The registered chunk in each direction slot, or <see langword="null" /> where there is none. Every
    ///     chunk of a simulation has the same dimensions, so a voxel's coordinate wraps straight into the neighbour.
    /// </param>
    /// <param name="openMask">
    ///     Receives the open-face bits, at least <see cref="TransportChunk.VoxelCount" /> long.
    /// </param>
    /// <param name="voidMask">
    ///     Receives the void-face bits, at least <see cref="TransportChunk.VoxelCount" /> long.
    /// </param>
    /// <returns>
    ///     <see cref="HasRestrictedFaces" /> of the chunk and its neighbours, which says whether the masks honour
    ///     blocked faces.
    /// </returns>
    internal static bool Build(TransportChunk chunk, TransportChunk?[] neighborChunks, byte[] openMask, byte[] voidMask)
    {
        if (HasRestrictedFaces(chunk, neighborChunks))
        {
            Build<RestrictedFaces>(chunk, neighborChunks, openMask, voidMask);
            return true;
        }

        Build<OpenFaces>(chunk, neighborChunks, openMask, voidMask);
        return false;
    }

    /// <summary>
    ///     Whether <paramref name="chunk" /> or a registered neighbour has
    ///     <see cref="AtmosSolverChunk.HasRestrictedFaces" />, so some face of the chunk can be blocked or partly open.
    /// </summary>
    internal static bool HasRestrictedFaces(TransportChunk chunk, TransportChunk?[] neighborChunks)
    {
        if (chunk.Solver.HasRestrictedFaces)
            return true;

        foreach (TransportChunk? neighbor in neighborChunks)
        {
            if (neighbor != null && neighbor.Solver.HasRestrictedFaces)
                return true;
        }

        return false;
    }

    private static void Build<TFaces>(
        TransportChunk chunk, TransportChunk?[] neighborChunks, byte[] openMask, byte[] voidMask)
        where TFaces : struct, IFaceScaling
    {
        Array.Clear(openMask, 0, chunk.VoxelCount);
        Array.Clear(voidMask, 0, chunk.VoxelCount);

        AtmosSolverChunk view = chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<int> rooms = view.Classification;
        ReadOnlySpan<VoxelFaces> faces = TFaces.IsRestricted ? view.BlockedFaces : default;
        var neighborRooms = new NeighborRoomMaps(neighborChunks);
        int width = chunk.Width;
        int height = chunk.Height;
        int rowStride = width;
        int slabStride = width * height;
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int row = voxelIndex / width;
            int x = voxelIndex - row * width;
            int z = row / height;
            int y = row - z * height;
            byte open = 0;
            byte sink = 0;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                ReadOnlySpan<VoxelFaces> neighborFaces;
                ushort neighborIndex;
                int room;
                bool onEdge = direction switch
                {
                    0 => x == 0,
                    1 => x == width - 1,
                    2 => y == 0,
                    3 => y == height - 1,
                    4 => z == 0,
                    _ => z == chunk.Depth - 1
                };
                if (!onEdge)
                {
                    int step = direction switch
                    {
                        0 => -1,
                        1 => 1,
                        2 => -rowStride,
                        3 => rowStride,
                        4 => -slabStride,
                        _ => slabStride
                    };
                    neighborFaces = faces;
                    neighborIndex = (ushort)(voxelIndex + step);
                    room = rooms[neighborIndex];
                }
                else
                {
                    TransportChunk? across = neighborChunks[direction];
                    if (across == null)
                        continue;

                    neighborFaces = TFaces.IsRestricted ? across.Solver.BlockedFaces : default;
                    neighborIndex = NeighborIndexAcrossFace(chunk, voxelIndex, direction);
                    room = neighborRooms[direction][neighborIndex];
                }

                // The mask test comes before the void test, so a blocked face toward void is a wall and not a sink.
                if (TFaces.IsRestricted && !IsFaceOpen(faces, voxelIndex, direction, neighborFaces, neighborIndex))
                    continue;

                if (room == VoxelClassification.RoomVoid)
                    sink |= (byte)(1 << direction);
                else if (room != VoxelClassification.RoomSolid)
                    open |= (byte)(1 << direction);
            }

            openMask[voxelIndex] = open;
            voidMask[voxelIndex] = sink;
        }
    }

    /// <summary>
    ///     Records which voxels are air and how far each air voxel's stretch of air reaches along its x-row, so the
    ///     sweeps do not classify cells again for every bundle of every substep.
    /// </summary>
    /// <param name="chunk">The chunk to classify.</param>
    /// <param name="airMap">
    ///     Receives one flag per voxel, at least <see cref="TransportChunk.VoxelCount" /> long.
    /// </param>
    /// <param name="airRunLength">
    ///     Receives, per voxel, the number of consecutive air voxels from that voxel to the end of its air span in
    ///     the x-row, or 0 for a voxel that is not air. It must be at least <see cref="TransportChunk.VoxelCount" />
    ///     long. Every contiguous run of a sweep bundle lies in one x-row, so a row is all air when its first
    ///     voxel's entry equals the chunk width.
    /// </param>
    /// <remarks>
    ///     The room map cannot change while the solver ticks, so one call per binding stays valid for every sweep.
    /// </remarks>
    internal static void BuildAirMap(TransportChunk chunk, bool[] airMap, int[] airRunLength)
    {
        ReadOnlySpan<int> rooms = chunk.Solver.Classification;
        int width = chunk.Width;
        int rowCount = chunk.Height * chunk.Depth;
        for (int row = 0; row < rowCount; row++)
        {
            // Walk the row backwards, so each air voxel extends the span of the voxel after it.
            int first = row * width;
            int span = 0;
            for (int x = width - 1; x >= 0; x--)
            {
                bool air = TransportChunk.IsAirRoom(rooms[first + x]);
                airMap[first + x] = air;
                span = air ? span + 1 : 0;
                airRunLength[first + x] = span;
            }
        }
    }

    /// <summary>
    ///     Whether neither voxel's mask blocks the face between a voxel and its neighbour, in the same chunk or across
    ///     a chunk face.
    /// </summary>
    /// <param name="faces">
    ///     The <see cref="AtmosSolverChunk.BlockedFaces" /> of the chunk holding <paramref name="voxelIndex" />.
    /// </param>
    /// <param name="voxelIndex">The voxel the face belongs to.</param>
    /// <param name="direction">The face's direction slot.</param>
    /// <param name="neighborFaces">
    ///     The <see cref="AtmosSolverChunk.BlockedFaces" /> of the chunk holding <paramref name="neighborIndex" />, or
    ///     <paramref name="faces" /> for an interior face.
    /// </param>
    /// <param name="neighborIndex">The voxel on the other side, indexed in its own chunk.</param>
    /// <remarks>
    ///     The test ignores classification. When neither chunk has <see cref="AtmosSolverChunk.HasRestrictedFaces" />,
    ///     every mask is <see cref="VoxelFaces.None" />, so the callers skip the test.
    /// </remarks>
    internal static bool IsFaceOpen(
        ReadOnlySpan<VoxelFaces> faces, ushort voxelIndex, int direction, ReadOnlySpan<VoxelFaces> neighborFaces,
        ushort neighborIndex)
    {
        return !VoxelFaceDirections.IsFaceBlocked(faces[voxelIndex], neighborFaces[neighborIndex], direction);
    }

    /// <summary>
    ///     Fills the face factor <c>k</c> of every face that <paramref name="openMask" /> or
    ///     <paramref name="voidMask" /> marks, from
    ///     <see cref="AtmosSolverChunk.GetFaceFactor(int, int, AtmosSolverChunk, int)" />.
    /// </summary>
    /// <param name="chunk">The chunk the masks describe.</param>
    /// <param name="neighborChunks">The neighbours that <see cref="Build" /> read.</param>
    /// <param name="openMask">The open-face bits that <see cref="Build" /> filled.</param>
    /// <param name="voidMask">The void-face bits that <see cref="Build" /> filled.</param>
    /// <param name="faceFactors">
    ///     Receives the factor of slot <c>d</c> of voxel <c>v</c> at <c>v * FaceDirections.Count + d</c>. It must be
    ///     at least <see cref="TransportChunk.VoxelCount" /> times <see cref="FaceDirections.Count" /> long. Every
    ///     other entry is set to 0.
    /// </param>
    /// <remarks>
    ///     A marked face has a factor in (0, 1], and both sides of a shared face hold the same float. When
    ///     <see cref="Build" /> returns <see langword="false" />, every factor is 1, so the caller skips this method.
    /// </remarks>
    internal static void BuildFaceFactors(
        TransportChunk chunk, TransportChunk?[] neighborChunks, byte[] openMask, byte[] voidMask, Scalar[] faceFactors)
    {
        Array.Clear(faceFactors, 0, chunk.VoxelCount * FaceDirections.Count);
        AtmosSolverChunk view = chunk.Solver;
        Int3 last = chunk.Dimensions - new Int3(1, 1, 1);
        foreach (ushort voxelIndex in view.ActiveAirIndices)
        {
            int marked = openMask[voxelIndex] | voidMask[voxelIndex];
            if (marked == 0)
                continue;

            Int3 position = chunk.GetXyzInt3(voxelIndex);
            int slotBase = voxelIndex * FaceDirections.Count;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                if ((marked & (1 << direction)) == 0)
                    continue;

                if (!IsOnEdge(position, last, direction))
                {
                    faceFactors[slotBase + direction] = view.GetFaceFactor(voxelIndex, direction);
                    continue;
                }

                // A marked face on the chunk edge always has a registered chunk across it.
                TransportChunk across = neighborChunks[direction]!;
                ushort neighborIndex = NeighborIndexAcrossFace(chunk, voxelIndex, direction);
                faceFactors[slotBase + direction] =
                    view.GetFaceFactor(voxelIndex, direction, across.Solver, neighborIndex);
            }
        }
    }

    /// <summary>
    ///     Whether gas can cross from <paramref name="chunk" /> into <paramref name="neighbor" /> anywhere on the chunk
    ///     face in <paramref name="direction" />.
    /// </summary>
    /// <param name="chunk">The chunk whose face is walked.</param>
    /// <param name="direction">The face's direction slot.</param>
    /// <param name="neighbor">The registered chunk across the face.</param>
    /// <returns>
    ///     <see langword="true" /> when some air voxel on the face meets an air voxel of <paramref name="neighbor" />
    ///     and <see cref="IsFaceOpen" /> holds for the pair.
    /// </returns>
    /// <remarks>
    ///     This is the test <see cref="Build" /> uses for the open bits of that face, read from the room maps and
    ///     blocked faces, so it needs no workspace. A void voxel passes nothing on, so a pair with a void side does
    ///     not count. The result is the same seen from either chunk. The walk stops at the first open pair.
    /// </remarks>
    internal static bool HasOpenFace(TransportChunk chunk, int direction, TransportChunk neighbor)
    {
        AtmosSolverChunk view = chunk.Solver;
        AtmosSolverChunk neighborView = neighbor.Solver;
        ReadOnlySpan<int> rooms = view.Classification;
        ReadOnlySpan<int> neighborRooms = neighborView.Classification;
        bool restricted = view.HasRestrictedFaces || neighborView.HasRestrictedFaces;
        ReadOnlySpan<VoxelFaces> faces = restricted ? view.BlockedFaces : default;
        ReadOnlySpan<VoxelFaces> neighborFaces = restricted ? neighborView.BlockedFaces : default;
        FacePlane plane = GetFacePlane(chunk, direction);
        for (int outer = 0; outer < plane.OuterCount; outer++)
        {
            for (int inner = 0; inner < plane.InnerCount; inner++)
            {
                ushort voxelIndex = plane.VoxelIndex(inner, outer);
                if (!TransportChunk.IsAirRoom(rooms[voxelIndex]))
                    continue;

                ushort neighborIndex = NeighborIndexAcrossFace(chunk, voxelIndex, direction);
                if (TransportChunk.IsAirRoom(neighborRooms[neighborIndex]) &&
                    (!restricted || IsFaceOpen(faces, voxelIndex, direction, neighborFaces, neighborIndex)))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     The voxels of the chunk face in <paramref name="direction" />, as a loop over the two axes that span it.
    /// </summary>
    /// <remarks>
    ///     The inner axis is the lower of the two, so the loop visits the face in ascending voxel index.
    /// </remarks>
    internal static FacePlane GetFacePlane(TransportChunk chunk, int direction)
    {
        int rowStride = chunk.Width;
        int slabStride = chunk.Width * chunk.Height;
        bool high = (direction & 1) != 0;
        return (direction >> 1) switch
        {
            0 => new FacePlane(high ? chunk.Width - 1 : 0, chunk.Height, rowStride, chunk.Depth, slabStride),
            1 => new FacePlane(high ? (chunk.Height - 1) * rowStride : 0, chunk.Width, 1, chunk.Depth, slabStride),
            _ => new FacePlane(high ? (chunk.Depth - 1) * slabStride : 0, chunk.Width, 1, chunk.Height, rowStride)
        };
    }

    /// <summary>
    ///     Index, in the chunk across the face, of the voxel that shares a boundary face with
    ///     <paramref name="voxelIndex" /> in <paramref name="direction" />.
    /// </summary>
    /// <remarks>
    ///     The caller guarantees the voxel sits on that edge of the chunk. Leaving through the positive X face
    ///     lands on <c>x = 0</c> of the neighbour, which is <c>width − 1</c> flat indices lower. The negative face
    ///     is the mirror. Y and Z scale the same offset by the row and slab strides.
    /// </remarks>
    internal static ushort NeighborIndexAcrossFace(TransportChunk chunk, ushort voxelIndex, int direction)
    {
        int offset = direction switch
        {
            0 or 1 => chunk.Width - 1,
            2 or 3 => (chunk.Height - 1) * chunk.Width,
            _ => (chunk.Depth - 1) * chunk.Width * chunk.Height
        };

        return (ushort)((direction & 1) == 0 ? voxelIndex + offset : voxelIndex - offset);
    }

    /// <summary>
    ///     Whether the face of a voxel in <paramref name="direction" /> leaves the chunk.
    /// </summary>
    /// <param name="position">The voxel's local position.</param>
    /// <param name="last">The chunk's dimensions minus one on every axis.</param>
    /// <param name="direction">The face's direction slot.</param>
    internal static bool IsOnEdge(Int3 position, Int3 last, int direction)
    {
        return direction switch
        {
            0 => position.X == 0,
            1 => position.X == last.X,
            2 => position.Y == 0,
            3 => position.Y == last.Y,
            4 => position.Z == 0,
            _ => position.Z == last.Z
        };
    }

    /// <summary>
    ///     Reads the open bit of one direction slot.
    /// </summary>
    internal static bool IsOpen(byte openMask, int direction)
    {
        return (openMask & (1 << direction)) != 0;
    }

    /// <summary>
    ///     Reads the void bit of one direction slot.
    /// </summary>
    internal static bool IsVoid(byte voidMask, int direction)
    {
        return (voidMask & (1 << direction)) != 0;
    }
}

/// <summary>
///     The room maps of the six registered neighbours of a chunk, indexed by direction slot. A slot without a
///     neighbour holds an empty span.
/// </summary>
internal readonly ref struct NeighborRoomMaps
{
    private readonly ReadOnlySpan<int> _negX;
    private readonly ReadOnlySpan<int> _posX;
    private readonly ReadOnlySpan<int> _negY;
    private readonly ReadOnlySpan<int> _posY;
    private readonly ReadOnlySpan<int> _negZ;
    private readonly ReadOnlySpan<int> _posZ;

    internal NeighborRoomMaps(TransportChunk?[] neighbors)
    {
        _negX = Rooms(neighbors[0]);
        _posX = Rooms(neighbors[1]);
        _negY = Rooms(neighbors[2]);
        _posY = Rooms(neighbors[3]);
        _negZ = Rooms(neighbors[4]);
        _posZ = Rooms(neighbors[5]);
    }

    internal ReadOnlySpan<int> this[int direction] => direction switch
    {
        0 => _negX,
        1 => _posX,
        2 => _negY,
        3 => _posY,
        4 => _negZ,
        _ => _posZ
    };

    private static ReadOnlySpan<int> Rooms(TransportChunk? chunk)
    {
        return chunk == null ? default : chunk.Solver.Classification;
    }
}

/// <summary>
///     The live pressures of the six registered neighbours of a chunk, indexed by direction slot. A slot without a
///     neighbour holds an empty span.
/// </summary>
internal readonly ref struct NeighborPressures
{
    private readonly ReadOnlySpan<Pascal> _negX;
    private readonly ReadOnlySpan<Pascal> _posX;
    private readonly ReadOnlySpan<Pascal> _negY;
    private readonly ReadOnlySpan<Pascal> _posY;
    private readonly ReadOnlySpan<Pascal> _negZ;
    private readonly ReadOnlySpan<Pascal> _posZ;

    internal NeighborPressures(TransportChunk?[] neighbors)
    {
        _negX = Pressures(neighbors[0]);
        _posX = Pressures(neighbors[1]);
        _negY = Pressures(neighbors[2]);
        _posY = Pressures(neighbors[3]);
        _negZ = Pressures(neighbors[4]);
        _posZ = Pressures(neighbors[5]);
    }

    internal ReadOnlySpan<Pascal> this[int direction] => direction switch
    {
        0 => _negX,
        1 => _posX,
        2 => _negY,
        3 => _posY,
        4 => _negZ,
        _ => _posZ
    };

    private static ReadOnlySpan<Pascal> Pressures(TransportChunk? chunk)
    {
        return chunk == null ? default : chunk.Solver.Pressure;
    }
}

/// <summary>
///     The voxels of one chunk face as a 2D loop: a start voxel, then an inner and an outer axis with their counts
///     and strides. See <see cref="EulerFaceTopology.GetFacePlane" />.
/// </summary>
internal readonly record struct FacePlane(int Start, int InnerCount, int InnerStride, int OuterCount, int OuterStride)
{
    /// <summary>
    ///     The flat index of the voxel at one position of the loop.
    /// </summary>
    internal ushort VoxelIndex(int inner, int outer) => (ushort)(Start + outer * OuterStride + inner * InnerStride);
}
