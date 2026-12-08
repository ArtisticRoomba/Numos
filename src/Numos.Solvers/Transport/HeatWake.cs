using System.Numerics;
using System.Runtime.InteropServices;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Decides whether one face between two voxels of a sleeping chunk shows a pressure step that the transport stage
///     acts on.
/// </summary>
internal interface IHeatWakeTest
{
    /// <summary>
    ///     Whether the face between two neighbouring voxels of the same chunk wakes the chunk.
    /// </summary>
    /// <param name="room">The classification of the voxel with the lower index.</param>
    /// <param name="pressure">The cached pressure of the voxel with the lower index.</param>
    /// <param name="otherRoom">The classification of the voxel with the higher index.</param>
    /// <param name="otherPressure">The cached pressure of the voxel with the higher index.</param>
    bool Wakes(int room, Pascal pressure, int otherRoom, Pascal otherPressure);

    /// <summary>
    ///     Applies <see cref="Wakes(int, Pascal, int, Pascal)" /> to each lane, with the same float operations, so
    ///     every lane gives the same decision bit for bit.
    /// </summary>
    /// <returns>All bits set in a lane whose face wakes the chunk, and zero in the other lanes.</returns>
    Vector<int> Wakes(Vector<int> room, Vector<Pascal> pressure, Vector<int> otherRoom, Vector<Pascal> otherPressure);
}

/// <summary>
///     Wakes the sleeping chunks that heat-only commits changed, when the heat opened a pressure step that the
///     transport stage would act on.
/// </summary>
/// <remarks>
///     <para>
///         Heat never wakes a chunk by itself, and advances its <see cref="AtmosSolverChunk.SleepStamp" /> to an odd
///         value instead. A chunk heated through a thermal portal or dock can have only sleeping neighbours, so no
///         face test of an active chunk compares its pressures. This pass checks each such chunk once per heat with
///         the stage's <see cref="IHeatWakeTest" />.
///     </para>
///     <para>
///         The test reads only faces inside the chunk. A face into a sleeping neighbour can hold a pressure step that
///         was there when both fell asleep (§9 of the technical documentation), and the heat did not cause it. A step
///         frozen in inside the chunk still wakes it at the first heat. A chunk heated evenly stays asleep. A blocked
///         face never wakes the chunk, because no gas crosses it.
///     </para>
///     <para>
///         Call it on the tick thread before the stage reads <see cref="AtmosSolverChunk.IsAwake" />, so a woken chunk
///         joins the same call. It walks the chunks in grid order, so the wakes do not depend on the worker count. A
///         chunk that stays asleep stores its stamp in <see cref="TransportHeatCheck" />, so the next call checks it
///         again only after more heat.
///     </para>
///     <para>
///         The stamp also advances when a chunk falls asleep, to an even value. The pass only stores an even stamp, so
///         a chunk that fell asleep gets no check until heat arrives, also when the host put it to sleep.
///     </para>
/// </remarks>
internal static class HeatWake
{
    /// <summary>
    ///     Checks every sleeping chunk of one simulation that got heat since its last check, and wakes the ones with a
    ///     face that <paramref name="test" /> passes.
    /// </summary>
    /// <param name="chunks">The simulation's chunks.</param>
    /// <param name="test">The stage's face test.</param>
    /// <param name="indices">
    ///     Scratch for the found chunk indices. Grown when it is shorter than the chunk count.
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
                chunk.RequestWake();
            }
            else
            {
                // The search found the chunk because its stored stamp differs, so the store changes it.
                chunk.GetTransportHeatCheck().SleepStamp[0] = stamp;
                chunk.MarkChanged();
            }
        }
    }

    /// <summary>
    ///     Whether <paramref name="test" /> passes any face between two voxels of the chunk that is not blocked.
    /// </summary>
    private static bool HasWakingFace<TTest>(AtmosSolverChunk chunk, TTest test)
        where TTest : struct, IHeatWakeTest
    {
        return chunk.HasRestrictedFaces
            ? HasWakingOpenFace(chunk.Classification, chunk.Pressure, chunk.BlockedFaces, chunk.Dimensions, test)
            : HasWakingFace(chunk.Classification, chunk.Pressure, chunk.Dimensions, test);
    }

    /// <summary>
    ///     Whether <paramref name="test" /> passes any face between two voxels of a chunk with
    ///     <paramref name="dimensions" /> that neither voxel's mask blocks.
    /// </summary>
    /// <remarks>
    ///     A chunk with restricted faces is rare, so this scalar scan visits the +X, +Y and +Z face of each voxel and
    ///     skips a blocked one. A face with a permeability below 1 can wake the chunk.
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
    ///     Whether <paramref name="test" /> passes any face between two voxels of a chunk with
    ///     <paramref name="dimensions" />, with voxels indexed x fastest.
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
    ///     Whether <paramref name="test" /> passes a face between voxel <c>v</c> and voxel <c>v + stride</c>, for any
    ///     <c>v</c> with <c>v % period &lt; faceLimit</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         One axis is one call. The X faces use period X, so the pair at the end of a row, which crosses into the
    ///         next row, is masked out. The Y faces mask the pair that crosses into the next slab in the same way.
    ///     </para>
    ///     <para>
    ///         The scan tests a whole vector of lower voxels at once, and carries each lane's index modulo
    ///         <paramref name="period" /> in a vector. Each step adds the vector width modulo the period, and one
    ///         conditional subtract brings it back below the period. The faces past the last full vector take the
    ///         scalar test.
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
