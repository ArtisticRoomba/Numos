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
///     Finds awake chunks in which the gas has the same bits in each voxel and no momentum. The <c>euler-flow</c> stage
///     can then keep such a chunk without a workspace when nothing near it can change it in this tick.
/// </summary>
/// <remarks>
///     <para>
///         A chunk is static when each air voxel has zero momentum and bit-identical pressure, temperature, and moles
///         of each gas. It must hold no trace cells and have no open face into void. Across each open face into a
///         registered neighbour chunk, asleep or awake, the cell must have the same bits. The test uses no pressure
///         threshold. A sweep of such a chunk gives each face the flux of a gas with no movement, so the chunk keeps
///         its bits.
///     </para>
///     <para>
///         A static chunk can need a sweep. A first-order sweep with dimensional splitting moves information one cell
///         in each axis sweep. A source can change a chunk only if the path of open faces between them is not longer
///         than the substep count, in cells. The stage does this check after the pre-pass (see
///         <see cref="EulerFlowSolver" />).
///     </para>
///     <para>
///         The test reads only the chunk fields and writes nothing to the chunk. Thus, the test can run on chunks in
///         parallel, and the result is the same for each worker count.
///     </para>
///     <para>
///         The interior and void passes read only the chunk's gas, temperature, pressure, room map, and blocked
///         faces. If the <see cref="TransportChunk.Version" /> of the chunk does not change, these fields do not
///         change. Thus, the caller keeps the version at which the two passes gave true, and the test does not do them
///         again. Momentum is a public chunk field, and a custom stage can write it in place without
///         <see cref="AtmosSolverChunk.MarkChanged" />. Thus, the momentum pass runs on each call for a chunk that has
///         momentum storage. When a stage makes that storage, the version increases, so a chunk without it at the
///         stored version has no storage at this time. The signal speed and face passes also run on each call. They
///         read the config and the neighbours, which can change when the chunk does not.
///     </para>
/// </remarks>
internal static class EulerStaticChunk
{
    /// <summary>
    ///     The largest channel map, in ints, that <see cref="IsStatic" /> keeps on the stack.
    ///     If the chunk or a neighbour has more than 84 gas channels, <see cref="IsStatic" /> uses an array.
    /// </summary>
    private const int MaximumStackChannelMapLength = 1024;

    /// <summary>
    ///     The number of cells across a face that <see cref="FaceMatchesNeighbor" /> examines together. A face of 16 by
    ///     16 cells is one batch.
    /// </summary>
    private const int FaceBatchLength = 256;

    /// <summary>
    ///     <see langword="true" /> if all air voxels have no momentum and the same bits, and each cell across an open
    ///     chunk face has these bits.
    /// </summary>
    /// <param name="chunk">An awake chunk with at least one gas channel.</param>
    /// <param name="context">The tick context, used to find neighbour chunks.</param>
    /// <param name="interiorPassedAt">
    ///     The chunk version at which the interior and void passes last gave true, or <see langword="default" />. When
    ///     it is equal to the chunk version, the test does not do the two passes. When the momentum, interior, and void
    ///     passes all give true, the test stores the chunk version.
    /// </param>
    /// <param name="interiorHadMomentum">
    ///     <see langword="true" /> if the chunk had momentum storage at <paramref name="interiorPassedAt" />. The test
    ///     sets it when it stores the version.
    /// </param>
    /// <param name="signalSpeed">
    ///     The signal speed that a gather gives each cell. It is correct only when the result is true.
    /// </param>
    /// <returns><see langword="true" /> when a sweep of the chunk changes no bit of it.</returns>
    /// <remarks>
    ///     The method allocates only when a channel map is too long for the stack (see
    ///     <see cref="MaximumStackChannelMapLength" />). The first air voxel is the reference, and the method compares
    ///     each other cell with it bit for bit. The momentum, the interior, the void test, and each registered face are
    ///     different passes, and each pass stops at its first failure. If a pass fails,
    ///     <paramref name="interiorPassedAt" /> does not change.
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

        // The face passes compare each neighbour cell with the moles of the reference voxel. The loop below reads them
        // one time.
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
    ///     <see langword="true" /> if no air voxel has momentum.
    /// </summary>
    /// <remarks>
    ///     The test uses float equality, as <see cref="TransportChunk.HasMomentum" /> does: <c>-0f</c> is no momentum
    ///     and NaN is momentum. An axis without storage has no momentum, so for a chunk that did not move, the test
    ///     does one lookup for each axis. When all voxels are air, the test compares the full arrays as spans.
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
    ///     <see langword="true" /> if each air voxel has the reference pressure, temperature, and moles.
    /// </summary>
    /// <remarks>
    ///     When all voxels are air, the method compares the bits of the full arrays as spans.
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
    ///     <see langword="true" /> if each value is zero in a float comparison. A NaN is not zero. For an empty
    ///     span, the result is true.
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
    ///     <see langword="true" /> if no air voxel has a void neighbour in the chunk across an open face.
    ///     <see cref="FaceMatchesNeighbor" /> does the test for faces on the chunk boundary.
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
    ///     <see langword="true" /> if no air voxel on one chunk face has a void cell across an open face. Also, each
    ///     air cell across an open face must have the reference state and no gas that the reference chunk has no
    ///     channel for.
    /// </summary>
    /// <remarks>
    ///     The loop collects the open cells across the face in batches of <see cref="FaceBatchLength" />, and
    ///     <see cref="CellsMatch" /> examines each batch one field at a time. Thus, the method gets a gas channel span
    ///     one time for each batch, not one time for each cell. All checks must give true, so the order of the checks
    ///     does not change the result.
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
    ///     <see langword="true" /> if each cell has the reference pressure and temperature bits and the reference
    ///     moles of each gas in the reference chunk. Also, no cell can have a gas for which the reference chunk has no
    ///     channel.
    /// </summary>
    /// <remarks>
    ///     <paramref name="referenceBits" /> holds the bits of the reference voxel's moles in each channel of the
    ///     reference chunk. <paramref name="ownToNeighbor" /> holds the channel of <paramref name="chunk" /> for each
    ///     channel of the reference chunk, or -1. A gas without a channel counts as <c>+0f</c>.
    ///     <paramref name="neighborToOwn" /> is the map in the opposite direction, with one entry for each channel of
    ///     <paramref name="chunk" />.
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

            // Read the expected bits after the column. The inlined view check can call a method that is not inlined.
            // The JIT keeps a value that the loop uses after that call on the stack. Then the cell loop loads it again
            // for each cell. In the station benchmark, this adds approximately 1% to the instructions.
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
    ///     The pressure and temperature bits of a chunk, which the face pass reads one time for all batches of one
    ///     face.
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
