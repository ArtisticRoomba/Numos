using System.Numerics;
using System.Runtime.InteropServices;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Finds if one face between two voxels of a sleeping chunk has a pressure step that is large enough for the
///     transport stage.
/// </summary>
internal interface IHeatWakeTest
{
    /// <summary>
    ///     Returns <see langword="true" /> if the face between two adjacent voxels of the same chunk wakes the chunk.
    /// </summary>
    /// <param name="room">The classification of the voxel with the lower index.</param>
    /// <param name="pressure">The cached pressure of the voxel with the lower index.</param>
    /// <param name="otherRoom">The classification of the voxel with the higher index.</param>
    /// <param name="otherPressure">The cached pressure of the voxel with the higher index.</param>
    bool Wakes(int room, Pascal pressure, int otherRoom, Pascal otherPressure);

    /// <summary>
    ///     Applies <see cref="Wakes(int, Pascal, int, Pascal)" /> to each lane, with the same float operations, so
    ///     each lane gives the same decision bit for bit.
    /// </summary>
    /// <returns>All bits set in each lane where the face wakes the chunk, and zero in the other lanes.</returns>
    Vector<int> Wakes(Vector<int> room, Vector<Pascal> pressure, Vector<int> otherRoom, Vector<Pascal> otherPressure);
}

/// <summary>
///     Wakes the sleeping chunks that heat-only commits changed, if the heat made a pressure step that is large
///     enough for the transport stage.
/// </summary>
/// <remarks>
///     <para>
///         Heat alone does not wake a chunk. A heat-only commit increases the
///         <see cref="AtmosSolverChunk.SleepStamp" /> of the chunk to an odd value. A chunk that gets heat through
///         a thermal portal or dock can have only sleeping neighbours, so no face test of an active chunk compares
///         its pressures. This pass uses the <see cref="IHeatWakeTest" /> of the stage to examine each such chunk
///         one time after each heat commit.
///     </para>
///     <para>
///         The test reads only the faces in the chunk. A face into a sleeping neighbour can have a pressure step
///         that was there when the two chunks fell asleep (§9 of the technical documentation), and the heat did
///         not cause it. A pressure step in the chunk that stays while it sleeps wakes it at the first heat. A
///         chunk that gets equal heat in all voxels stays asleep. A blocked face does not wake the chunk, because
///         no gas goes across it.
///     </para>
///     <para>
///         It wakes each chunk at once with <see cref="AtmosSolverChunk.Wake" />, so call it on the tick thread,
///         outside a parallel phase. Call it before the stage reads <see cref="AtmosSolverChunk.IsAwake" />, so a
///         woken chunk is part of the same call. It examines the chunks in grid order, so the wakes are the same for
///         each worker count. The pass stores the stamp of a chunk that stays asleep in
///         <see cref="TransportHeatCheck" />, so the next call examines it again only after more heat.
///     </para>
///     <para>
///         When a chunk falls asleep, its stamp increases to an even value. The pass stores an even stamp without
///         a test, so a chunk that fell asleep gets no test until heat arrives. This is also true when the host
///         put the chunk to sleep.
///     </para>
/// </remarks>
internal static class HeatWake
{
    /// <summary>
    ///     Examines each sleeping chunk of one simulation that received heat after its last test, and wakes each
    ///     chunk with a face that <paramref name="test" /> accepts.
    /// </summary>
    /// <param name="chunks">The simulation's chunks.</param>
    /// <param name="test">The stage's face test.</param>
    /// <param name="indices">
    ///     Scratch for the chunk indices that the search finds. The method replaces it with a larger array when it is
    ///     shorter than the chunk count.
    /// </param>
    internal static void WakeHeatedChunks<TTest>(AtmosSolverChunks chunks, TTest test, ref int[] indices)
        where TTest : struct, IHeatWakeTest
    {
        if (indices.Length < chunks.Count)
            indices = new int[Math.Max(chunks.Count, indices.Length * 2)];

        int count = chunks.FindSleepStampChanged(TransportHeatCheck.Fields.SleepStamp, indices, includeAwake: false);
        foreach (int index in indices.AsSpan(0, count))
        {
            AtmosSolverChunk chunk = chunks[index];
            int stamp = chunk.SleepStamp;
            if ((stamp & 1) != 0 && HasWakingFace(chunk, test))
            {
                chunk.Wake();
            }
            else
            {
                // The search found the chunk because its stored stamp is different, so the store changes it.
                chunk.GetTransportHeatCheck().SleepStamp[0] = stamp;
                chunk.MarkChanged();
            }
        }
    }

    /// <summary>
    ///     Returns <see langword="true" /> if <paramref name="test" /> accepts a face between two voxels of the
    ///     chunk that is not blocked.
    /// </summary>
    private static bool HasWakingFace<TTest>(AtmosSolverChunk chunk, TTest test)
        where TTest : struct, IHeatWakeTest
    {
        return chunk.HasRestrictedFaces
            ? HasWakingOpenFace(chunk.Classification, chunk.Pressure, chunk.BlockedFaces, chunk.Dimensions, test)
            : HasWakingFace(chunk.Classification, chunk.Pressure, chunk.Dimensions, test);
    }

    /// <summary>
    ///     Returns <see langword="true" /> if <paramref name="test" /> accepts a face between two voxels of a chunk
    ///     with <paramref name="dimensions" />, where the masks of the two voxels do not block the face.
    /// </summary>
    /// <remarks>
    ///     Not many chunks have restricted faces, so this scalar scan examines the +X, +Y and +Z face of each voxel
    ///     and ignores a blocked face. A face with a permeability less than 1 can wake the chunk.
    /// </remarks>
    internal static bool HasWakingOpenFace<TTest>(
        ReadOnlySpan<int> rooms, ReadOnlySpan<Pascal> pressures, ReadOnlySpan<VoxelFaces> blockedFaces,
        Int3 dimensions, TTest test)
        where TTest : struct, IHeatWakeTest
    {
        // The slots of +X, +Y and +Z in AtmosSolverChunk.NeighborDirections.
        const int posXSlot = 1;
        const int posYSlot = 3;
        const int posZSlot = 5;
        int row = dimensions.X;
        int slab = dimensions.X * dimensions.Y;
        int voxel = 0;
        for (int z = 0; z < dimensions.Z; z++)
        for (int y = 0; y < dimensions.Y; y++)
        for (int x = 0; x < dimensions.X; x++, voxel++)
        {
            if ((x + 1 < dimensions.X && WakesOpenFace(rooms, pressures, blockedFaces, voxel, 1, posXSlot, test)) ||
                (y + 1 < dimensions.Y && WakesOpenFace(rooms, pressures, blockedFaces, voxel, row, posYSlot, test)) ||
                (z + 1 < dimensions.Z && WakesOpenFace(rooms, pressures, blockedFaces, voxel, slab, posZSlot, test)))
                return true;
        }

        return false;
    }

    private static bool WakesOpenFace<TTest>(
        ReadOnlySpan<int> rooms, ReadOnlySpan<Pascal> pressures, ReadOnlySpan<VoxelFaces> blockedFaces, int voxel,
        int stride, int slot, TTest test)
        where TTest : struct, IHeatWakeTest
    {
        int other = voxel + stride;
        return !VoxelFaceDirections.IsFaceBlocked(blockedFaces[voxel], blockedFaces[other], slot) &&
               test.Wakes(rooms[voxel], pressures[voxel], rooms[other], pressures[other]);
    }

    /// <summary>
    ///     Returns <see langword="true" /> if <paramref name="test" /> accepts a face between two voxels of a chunk
    ///     with <paramref name="dimensions" />, with voxels indexed x fastest.
    /// </summary>
    internal static bool HasWakingFace<TTest>(
        ReadOnlySpan<int> rooms, ReadOnlySpan<Pascal> pressures, Int3 dimensions, TTest test)
        where TTest : struct, IHeatWakeTest
    {
        int row = dimensions.X;
        int slab = dimensions.X * dimensions.Y;
        int voxelCount = slab * dimensions.Z;
        rooms = rooms[..voxelCount];
        pressures = pressures[..voxelCount];
        return HasWakingFace(rooms, pressures, 1, row, row - 1, test) ||
               HasWakingFace(rooms, pressures, row, slab, slab - row, test) ||
               HasWakingFace(rooms, pressures, slab, slab, slab, test);
    }

    /// <summary>
    ///     Returns <see langword="true" /> if <paramref name="test" /> accepts a face between voxel <c>v</c>
    ///     and voxel <c>v + stride</c>, for a <c>v</c> with <c>v % period &lt; faceLimit</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         One call does one axis. The X faces use period X, so the mask removes the pair at the end of a row,
    ///         which goes into the next row. The Y faces use period X·Y, so the mask removes the pair that goes into
    ///         the next slab.
    ///     </para>
    ///     <para>
    ///         The scan does a test of a full vector of lower voxels at the same time, and keeps the index of each
    ///         lane modulo <paramref name="period" /> in a vector. Each step adds the vector width modulo the period,
    ///         and one conditional subtraction makes the index less than the period again. The faces after the last
    ///         full vector get the scalar test.
    ///     </para>
    /// </remarks>
    private static bool HasWakingFace<TTest>(
        ReadOnlySpan<int> rooms, ReadOnlySpan<Pascal> pressures, int stride, int period, int faceLimit, TTest test)
        where TTest : struct, IHeatWakeTest
    {
        int faceCount = rooms.Length - stride;
        if (faceCount <= 0 || faceLimit <= 0)
            return false;

        int width = Vector<int>.Count;
        int voxel = 0;
        if (Vector.IsHardwareAccelerated && faceCount >= width)
        {
            var periodLanes = new Vector<int>(period);
            var limitLanes = new Vector<int>(faceLimit);
            var step = new Vector<int>(width % period);
            Vector<int> phase = Vector<int>.Indices;
            while (Vector.GreaterThanOrEqualAny(phase, periodLanes))
                phase -= Vector.GreaterThanOrEqual(phase, periodLanes) & periodLanes;

            ref int room = ref MemoryMarshal.GetReference(rooms);
            ref Pascal pressure = ref MemoryMarshal.GetReference(pressures);
            // voxel + width <= faceCount, so the loads at voxel + stride end at the span's end or before it.
            for (; voxel + width <= faceCount; voxel += width)
            {
                Vector<int> wakes = test.Wakes(
                    Vector.LoadUnsafe(ref room, (nuint)voxel),
                    Vector.LoadUnsafe(ref pressure, (nuint)voxel),
                    Vector.LoadUnsafe(ref room, (nuint)(voxel + stride)),
                    Vector.LoadUnsafe(ref pressure, (nuint)(voxel + stride)));
                if (!Vector.EqualsAll(wakes & Vector.LessThan(phase, limitLanes), Vector<int>.Zero))
                    return true;

                phase += step;
                phase -= Vector.GreaterThanOrEqual(phase, periodLanes) & periodLanes;
            }
        }

        for (; voxel < faceCount; voxel++)
        {
            if (voxel % period < faceLimit &&
                test.Wakes(rooms[voxel], pressures[voxel], rooms[voxel + stride], pressures[voxel + stride]))
                return true;
        }

        return false;
    }
}
