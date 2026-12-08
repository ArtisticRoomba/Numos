using Numos.API;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Numos.Collections;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Finds awake chunks whose gas is perfectly uniform and at rest, so the <c>euler-flow</c> stage can leave them
///     without a workspace when nothing near them can change them this tick.
/// </summary>
/// <remarks>
///     <para>
///         A chunk is static when every air voxel has zero momentum and bit-identical pressure, temperature, and
///         moles of every gas. It must hold no trace cells and have no unblocked face into void. Each open face into a
///         registered neighbour chunk, asleep or awake, must meet a cell with the same bits.
///         No pressure threshold takes part. A sweep over such a chunk gives every face the flux of a resting gas,
///         so the chunk keeps its bits.
///     </para>
///     <para>
///         Static alone does not allow a skip. A split first-order sweep moves information one cell per axis sweep,
///         so a source can reach a chunk only if it lies within the substep count of cells along a path of open
///         faces. The stage checks that after the pre-pass (see <see cref="EulerFlowSolver" />).
///     </para>
///     <para>
///         The test reads live chunk fields only and writes nothing to the chunk, so chunks run in parallel and
///         the result does not depend on the worker count.
///     </para>
///     <para>
///         The interior and void passes read only the chunk's gas, temperature, pressure, room map, and blocked
///         faces. While the chunk's <see cref="TransportChunk.Version" /> holds, those hold too, so the caller keeps
///         the version at which both passed and the test skips them. Momentum is a public chunk field, and a custom
///         stage can write it in place without <see cref="AtmosSolverChunk.MarkChanged" />, so the momentum pass runs
///         on every call for a chunk that has momentum storage. Creating that storage advances the version, so a
///         chunk without it at the stored version still has none. The signal speed and the face passes also run every
///         call, because they read the config and the neighbours, which change on their own.
///     </para>
/// </remarks>
internal static class EulerStaticChunk
{
    /// <summary>
    ///     The largest channel map, in ints, that <see cref="IsStatic" /> keeps on the stack.
    ///     A chunk with more than 84 gas channels takes an array instead.
    /// </summary>
    private const int MaximumStackChannelMapLength = 1024;

    /// <summary>
    ///     The number of cells across a face that <see cref="FaceMatchesNeighbor" /> checks together. A 16 by 16 face
    ///     is one batch.
    /// </summary>
    private const int FaceBatchLength = 256;

    /// <summary>
    ///     Whether the chunk is uniform, at rest, and bit-identical across every open chunk face.
    /// </summary>
    /// <param name="chunk">An awake chunk with at least one gas channel.</param>
    /// <param name="context">The tick context, used to find neighbour chunks.</param>
    /// <param name="interiorPassedAt">
    ///     The chunk version at which the interior and void passes last passed, or <see langword="default" />. The
    ///     test skips both passes when it equals the current version, and stores the current version when both pass.
    /// </param>
    /// <param name="interiorHadMomentum">
    ///     Whether the chunk had momentum storage at <paramref name="interiorPassedAt" />. The test sets it when it
    ///     stores the version.
    /// </param>
    /// <param name="signalSpeed">The signal speed a gather would give every cell, valid when the result is true.</param>
    /// <returns><see langword="true" /> when a sweep over the chunk would change no bit of it.</returns>
    /// <remarks>
    ///     No allocation. The first air voxel is the reference, and every other cell is compared with it bit for
    ///     bit. The momentum, the interior, the void test, and each registered face are separate passes with early
    ///     exits. A failed pass leaves <paramref name="interiorPassedAt" /> unchanged.
    /// </remarks>
    internal static bool IsStatic(
        TransportChunk chunk, EulerStageContext context, ref AtmosChunkVersion interiorPassedAt,
        ref bool interiorHadMomentum, out MetrePerSecond signalSpeed)
    {
        signalSpeed = 0f;
        AtmosSolverChunk view = chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        if (activeAir.Length == 0)
            return false;

        ushort reference = activeAir[0];
        Pascal pressure = view.Pressure[reference];
        Kelvin temperature = view.Temperature[reference];
        if (!float.IsFinite(pressure) || !float.IsFinite(temperature))
            return false;

        if (!EulerChunkWorkspace.TryGetRestSignalSpeed(in view, reference, context.TickConfig, out signalSpeed))
            return false;

        int pressureBits = BitConverter.SingleToInt32Bits(pressure);
        int temperatureBits = BitConverter.SingleToInt32Bits(temperature);
        var neighbors = new NeighborRing();
        int stride = view.ColumnCount;
        for (int direction = 0; direction < FaceDirections.Count; direction++)
        {
            Int3 neighborPosition = chunk.GridPosition + FaceDirections.Offsets[direction];
            if (!context.TryGetChunk(neighborPosition, out TransportChunk neighbor))
                continue;

            neighbors[direction] = neighbor;
            stride = Math.Max(stride, neighbor.ActiveGasCount);
        }

        int scratchLength = FaceGasChannels.GetScratchLength(stride);
        Span<int> scratch = scratchLength <= MaximumStackChannelMapLength
            ? stackalloc int[scratchLength]
            : new int[scratchLength];

        var channels = new FaceGasChannels(view, stride, scratch);

        AtmosChunkVersion version = view.Version;
        if (interiorPassedAt != version)
        {
            if (!IsAtRest(chunk, in view, out bool hasMomentum) ||
                !InteriorIsUniform(chunk, in view, reference, pressureBits, temperatureBits) ||
                !HasNoVoidNeighbor(chunk, in view))
                return false;

            interiorPassedAt = version;
            interiorHadMomentum = hasMomentum;
        }
        else if (interiorHadMomentum && !IsAtRest(chunk, in view, out _))
        {
            return false;
        }

        // The faces compare each neighbour cell with the reference voxel's moles, read once here.
        int columnCount = view.ColumnCount;
        Span<int> referenceBits = columnCount <= MaximumStackChannelMapLength
            ? stackalloc int[columnCount]
            : new int[columnCount];

        for (int gas = 0; gas < columnCount; gas++)
            referenceBits[gas] = BitConverter.SingleToInt32Bits(view.ColumnMoles(gas)[reference]);

        for (int direction = 0; direction < FaceDirections.Count; direction++)
        {
            TransportChunk? across = neighbors[direction];
            if (across == null)
                continue;

            AtmosSolverChunk acrossView = across.Solver;
            if (!FaceMatchesNeighbor(
                    chunk, in view, direction, in acrossView, referenceBits, pressureBits, temperatureBits,
                    ref channels))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Whether every air voxel has no momentum.
    /// </summary>
    /// <remarks>
    ///     Momentum uses float equality like <see cref="TransportChunk.HasMomentum" />, where <c>-0f</c> is rest and NaN
    ///     is not. An axis without storage is at rest, so a chunk that never moved costs one lookup per axis. When every
    ///     voxel is air the arrays are contiguous, so they are compared as spans.
    /// </remarks>
    private static bool IsAtRest(TransportChunk chunk, scoped in AtmosSolverChunk view, out bool hasMomentum)
    {
        hasMomentum = chunk.TryGetMomentum(
            out FlatArray<KilogramMetrePerSecond> momentumX, out FlatArray<KilogramMetrePerSecond> momentumY,
            out FlatArray<KilogramMetrePerSecond> momentumZ);

        if (!hasMomentum)
            return true;

        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        if (activeAir.Length == chunk.VoxelCount)
            return IsAllZero(momentumX.AsSpan()) && IsAllZero(momentumY.AsSpan()) && IsAllZero(momentumZ.AsSpan());

        foreach (ushort voxelIndex in activeAir)
        {
            if (TransportChunk.HasMomentum(in momentumX, in momentumY, in momentumZ, voxelIndex))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Whether every air voxel has the reference pressure, temperature, and moles.
    /// </summary>
    /// <remarks>
    ///     When every voxel is air the arrays are contiguous, so the bits are compared as spans.
    /// </remarks>
    private static bool InteriorIsUniform(
        TransportChunk chunk, scoped in AtmosSolverChunk view, ushort reference, int pressureBits,
        int temperatureBits)
    {
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        int columnCount = view.ColumnCount;
        if (activeAir.Length != chunk.VoxelCount)
        {
            ReadOnlySpan<int> pressures = MemoryMarshal.Cast<Pascal, int>(view.Pressure);
            ReadOnlySpan<int> temperatures = MemoryMarshal.Cast<Kelvin, int>(view.Temperature);
            foreach (ushort voxelIndex in activeAir)
            {
                if (pressures[voxelIndex] != pressureBits || temperatures[voxelIndex] != temperatureBits)
                    return false;
            }

            for (int gas = 0; gas < columnCount; gas++)
            {
                ReadOnlySpan<int> moles = MemoryMarshal.Cast<Mole, int>(view.ColumnMoles(gas));
                if (!AllEqual(moles, activeAir, moles[reference]))
                    return false;
            }

            return true;
        }

        int count = chunk.VoxelCount;
        if (MemoryMarshal.Cast<Pascal, int>(view.Pressure[..count]).IndexOfAnyExcept(pressureBits) >= 0 ||
            MemoryMarshal.Cast<Kelvin, int>(view.Temperature[..count]).IndexOfAnyExcept(temperatureBits) >= 0)
            return false;

        for (int gas = 0; gas < columnCount; gas++)
        {
            ReadOnlySpan<Mole> moles = view.ColumnMoles(gas);
            int expected = BitConverter.SingleToInt32Bits(moles[reference]);
            if (MemoryMarshal.Cast<Mole, int>(moles[..count]).IndexOfAnyExcept(expected) >= 0)
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Whether every value equals zero by float comparison. A NaN is not zero. An empty span is all zero.
    /// </summary>
    private static bool IsAllZero(ReadOnlySpan<float> values)
    {
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            int lastVector = values.Length - Vector<float>.Count;
            for (; index <= lastVector; index += Vector<float>.Count)
            {
                if (!Vector.EqualsAll(new Vector<float>(values.Slice(index)), Vector<float>.Zero))
                    return false;
            }
        }

        for (; index < values.Length; index++)
        {
            if (values[index] != 0f)
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Whether no air voxel has a void neighbour inside the chunk behind a face that neither mask blocks. Faces
    ///     that leave the chunk are tested by <see cref="FaceMatchesNeighbor" />.
    /// </summary>
    private static bool HasNoVoidNeighbor(TransportChunk chunk, scoped in AtmosSolverChunk view)
    {
        ReadOnlySpan<int> rooms = view.Classification;
        if (!rooms[..chunk.VoxelCount].Contains(VoxelClassification.RoomVoid))
            return true;

        bool restricted = view.HasRestrictedFaces;
        ReadOnlySpan<VoxelFaces> faces = restricted ? view.BlockedFaces : default;

        Int3 last = chunk.Dimensions - new Int3(1, 1, 1);
        int rowStride = chunk.Width;
        int slabStride = chunk.Width * chunk.Height;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            Int3 position = chunk.GetXyzInt3(voxelIndex);
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                if (EulerFaceTopology.IsOnEdge(position, last, direction))
                    continue;

                int otherIndex = voxelIndex + direction switch
                {
                    0 => -1,
                    1 => 1,
                    2 => -rowStride,
                    3 => rowStride,
                    4 => -slabStride,
                    _ => slabStride
                };

                if (rooms[otherIndex] == VoxelClassification.RoomVoid &&
                    (!restricted ||
                     EulerFaceTopology.IsFaceOpen(faces, voxelIndex, direction, faces, (ushort)otherIndex)))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Whether every air voxel on one chunk face meets a non-void cell or a blocked face, and an air cell across an
    ///     open face has the reference state and no extra gas.
    /// </summary>
    /// <remarks>
    ///     The walk collects the open cells across the face in batches of <see cref="FaceBatchLength" />, and
    ///     <see cref="CellsMatch" /> checks each batch one field at a time. A gas channel span is then taken once per
    ///     batch and not once per cell. Every check must pass, so the order of the checks does not change the result.
    /// </remarks>
    private static bool FaceMatchesNeighbor(
        TransportChunk chunk, scoped in AtmosSolverChunk view, int direction, scoped in AtmosSolverChunk neighborView,
        ReadOnlySpan<int> referenceBits, int pressureBits, int temperatureBits, scoped ref FaceGasChannels channels)
    {
        ReadOnlySpan<int> rooms = view.Classification;
        ReadOnlySpan<int> neighborRooms = neighborView.Classification;
        bool restricted = view.HasRestrictedFaces || neighborView.HasRestrictedFaces;
        ReadOnlySpan<VoxelFaces> faces = restricted ? view.BlockedFaces : default;
        ReadOnlySpan<VoxelFaces> neighborFaces = restricted ? neighborView.BlockedFaces : default;
        var neighborState = new CellStateBits(neighborView);
        ReadOnlySpan<int> ownToNeighbor = channels.OwnToNeighbor(direction, in neighborView);
        ReadOnlySpan<int> neighborToOwn = channels.NeighborToOwn(direction, in neighborView);
        Span<ushort> cells = stackalloc ushort[FaceBatchLength];
        int count = 0;
        FacePlane plane = EulerFaceTopology.GetFacePlane(chunk, direction);
        for (int outer = 0; outer < plane.OuterCount; outer++)
        {
            for (int inner = 0; inner < plane.InnerCount; inner++)
            {
                ushort voxelIndex = plane.VoxelIndex(inner, outer);
                int ownRoom = rooms[voxelIndex];
                if (!TransportChunk.IsAirRoom(ownRoom))
                    continue;

                ushort otherIndex = EulerFaceTopology.NeighborIndexAcrossFace(chunk, voxelIndex, direction);
                int room = neighborRooms[otherIndex];
                if (room == VoxelClassification.RoomSolid ||
                    (restricted &&
                     !EulerFaceTopology.IsFaceOpen(faces, voxelIndex, direction, neighborFaces, otherIndex)))
                    continue;

                if (room == VoxelClassification.RoomVoid)
                    return false;

                cells[count++] = otherIndex;
                if (count < cells.Length)
                    continue;

                if (!CellsMatch(
                        in neighborView, in neighborState, cells, pressureBits, temperatureBits, referenceBits,
                        ownToNeighbor, neighborToOwn))
                    return false;

                count = 0;
            }
        }

        return CellsMatch(
            in neighborView, in neighborState, cells[..count], pressureBits, temperatureBits, referenceBits,
            ownToNeighbor, neighborToOwn);
    }

    /// <summary>
    ///     Whether every cell has the reference pressure and temperature bits, the reference moles of every gas the
    ///     reference chunk lists, and no gas the reference chunk lacks a channel for.
    /// </summary>
    /// <remarks>
    ///     <paramref name="referenceBits" /> holds the bits of the reference voxel's moles in each channel of the
    ///     reference chunk. <paramref name="ownToNeighbor" /> holds the channel of <paramref name="chunk" /> for each
    ///     channel of the reference chunk, or -1. A gas without a channel counts as <c>+0f</c>.
    ///     <paramref name="neighborToOwn" /> is the reverse map, one entry per channel of <paramref name="chunk" />.
    /// </remarks>
    private static bool CellsMatch(
        scoped in AtmosSolverChunk chunk, scoped in CellStateBits state, ReadOnlySpan<ushort> cells, int pressureBits,
        int temperatureBits, ReadOnlySpan<int> referenceBits, ReadOnlySpan<int> ownToNeighbor,
        ReadOnlySpan<int> neighborToOwn)
    {
        if (cells.IsEmpty)
            return true;

        ReadOnlySpan<int> pressures = state.Pressures;
        ReadOnlySpan<int> temperatures = state.Temperatures;
        foreach (ushort cell in cells)
        {
            if (pressures[cell] != pressureBits || temperatures[cell] != temperatureBits)
                return false;
        }

        for (int gas = 0; gas < referenceBits.Length; gas++)
        {
            int channel = ownToNeighbor[gas];
            if (channel < 0)
            {
                if (referenceBits[gas] != 0)
                    return false;

                continue;
            }

            // Read the expected bits after the column. The inlined view check can call out of line, and the JIT keeps
            // a value that lives across that call on the stack. The cell loop then loads it again for every cell,
            // which costs the station benchmark about 1% of its instructions.
            ReadOnlySpan<int> moles = MemoryMarshal.Cast<Mole, int>(chunk.ColumnMoles(channel));
            if (!AllEqual(moles, cells, referenceBits[gas]))
                return false;
        }

        for (int gas = 0; gas < neighborToOwn.Length; gas++)
        {
            if (neighborToOwn[gas] < 0 &&
                !AllEqual(MemoryMarshal.Cast<Mole, int>(chunk.ColumnMoles(gas)), cells, 0))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     The pressure and temperature bits of a chunk, read once for the batches of one face.
    /// </summary>
    private readonly ref struct CellStateBits(AtmosSolverChunk chunk)
    {
        internal ReadOnlySpan<int> Pressures { get; } = MemoryMarshal.Cast<Pascal, int>(chunk.Pressure);

        internal ReadOnlySpan<int> Temperatures { get; } = MemoryMarshal.Cast<Kelvin, int>(chunk.Temperature);
    }

    private static bool AllEqual(ReadOnlySpan<int> values, ReadOnlySpan<ushort> cells, int expected)
    {
        foreach (ushort cell in cells)
        {
            if (values[cell] != expected)
                return false;
        }

        return true;
    }

    /// <summary>
    ///     The registered chunk in each direction slot, held on the stack.
    /// </summary>
    [InlineArray(6)]
    private struct NeighborRing
    {
        private TransportChunk? _first;
    }
}
