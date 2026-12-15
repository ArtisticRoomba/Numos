using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Numos.API;
using Numos.Collections;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Finds awake chunks in which the gas is uniform to within <see cref="RelativeTolerance" /> and has no momentum.
///     The <c>euler-flow</c> stage can then keep such a chunk without a workspace when nothing near it can change it in
///     this tick.
/// </summary>
/// <remarks>
///     <para>
///         The first air voxel is the reference. A chunk is static when each air voxel has zero momentum and its
///         pressure and temperature are within τ = <see cref="RelativeTolerance" /> of the reference values. The
///         concentration of each gas (moles over gas volume) must also be within τ of the reference concentration,
///         and a gas that the reference holds as <c>+0f</c> must be <c>+0f</c> in each voxel. The reference must be a
///         finite gas cell, no air voxel can be trace, and no open face can go into void.
///     </para>
///     <para>
///         For each open face into a registered neighbor chunk, the test examines the cell across the face.
///         The cell must agree with the reference pressure, temperature, and composition within the same tolerance.
///         This applies to awake and sleeping neighbors. The test examines trace gas across that face if one or
///         both chunks have occupied volume. The test examines momentum only in the static chunk.
///     </para>
///     <para>
///         A sweep of such a chunk moves at most about 0.7τ of the mass of a cell and gives speeds below about
///         5e-4 m/s, which <see cref="EulerFlowConfig.VelocityFloor" /> stops at the next settle pass. Thus, a skip
///         equals a sweep to within about τ. When each cell has the same bits, the sweep changes no bit and the skip is
///         exact. Section 5.6 of docs/atmospherics_technical_documentation.md has the bound.
///     </para>
///     <para>
///         The stage can include a static chunk in a sweep. Dimensional splitting lets a first-order sweep move
///         information one cell along each axis for each substep. A diffusion pass adds one cell. After the pre-pass,
///         the stage uses these limits to find the chunks that can receive a signal through open faces (see
///         <see cref="EulerFlowSolver.ActivateWithinReach" />).
///     </para>
/// </remarks>
internal static class EulerStaticChunk
{
    /// <summary>
    ///     The relative tolerance τ of each comparison with the reference voxel.
    /// </summary>
    /// <remarks>
    ///     Each chunk has its own reference, so a line of static chunks can hold a gradient of about 2τ for each
    ///     chunk. That is about 4 Pa over 20 chunks at 101 kPa.
    /// </remarks>
    internal const float RelativeTolerance = 1e-6f;

    /// <summary>
    ///     The factor by which a skipped chunk that is not exactly uniform scales the signal speed of its reference
    ///     voxel. The result is not less than the largest speed that a gather gives one of its air voxels.
    /// </summary>
    /// <remarks>
    ///     The speed at rest is <c>c = sqrt(γ·R·T/M̄)</c>. Pressure, temperature, and each concentration are within τ
    ///     of the reference, so each mole fraction is within about 2τ. Thus, the mean molar mass <c>M̄</c> and
    ///     <c>γ</c> are within about 2τ, and <c>T</c> is within τ. The square root halves the sum, so <c>c</c> is
    ///     within about 2.5τ plus a few float rounding steps. The factor allows 8τ.
    /// </remarks>
    internal const float SignalSpeedMargin = 1f + 8f * RelativeTolerance;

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
    ///     The number of voxels for which the trace test keeps the mass and mole sums on the stack.
    /// </summary>
    private const int TraceBlockLength = 256;

    /// <summary>
    ///     <see langword="true" /> if all air voxels have no momentum and match the reference voxel to within
    ///     <see cref="RelativeTolerance" />, and each cell across an open chunk face matches it too.
    /// </summary>
    /// <param name="chunk">An awake chunk with at least one gas channel.</param>
    /// <param name="context">The tick context, used to find neighbour chunks.</param>
    /// <param name="interior">
    ///     The stored interior pass of the chunk, or <see langword="default" />. When its version is equal to the chunk
    ///     version, the test does not do the interior and void passes. When the momentum, interior, and void passes all
    ///     give <see langword="true" />, the test stores a new pass. If a pass fails, the test does not change the
    ///     stored pass. You must discard the stored passes when the configuration changes. If you do not, a chunk keeps
    ///     the signal speed of the previous molar masses and voxel volume.
    /// </param>
    /// <param name="signalSpeed">
    ///     The signal speed that a gather gives the reference voxel. If an air voxel does not have the bits of the
    ///     reference, the speed is multiplied by <see cref="SignalSpeedMargin" />. Thus, it is not less than the
    ///     largest speed of the air voxels. It is correct only when the result is true.
    /// </param>
    /// <param name="pressureSpread">
    ///     The sleep score of the chunk, in percent: <c>100·(p_max − p_min)/p_max</c> over its air voxels and the cells
    ///     across its open chunk faces. It is not less than the score that a sweep gives any face of the chunk. It is
    ///     correct only when the result is true.
    /// </param>
    /// <returns>
    ///     <see langword="true" /> when a sweep changes the chunk by about <see cref="RelativeTolerance" /> or less.
    /// </returns>
    /// <remarks>
    ///     The method allocates only when a channel map is too long for the stack (see
    ///     <see cref="MaximumStackChannelMapLength" />). The momentum, the interior, the void test, and each registered
    ///     face are different passes, and each pass stops at its first failure.
    /// </remarks>
    internal static bool IsStatic(
        TransportChunk chunk, EulerStageContext context, ref InteriorPass interior, out MetrePerSecond signalSpeed,
        out Scalar pressureSpread)
    {
        signalSpeed = 0f;
        pressureSpread = 0f;
        AtmosSolverChunk view = chunk.Solver;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        if (activeAir.Length == 0)
            return false;

        ushort reference = activeAir[0];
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
        Span<int> order = stride <= MaximumStackChannelMapLength ? stackalloc int[stride] : new int[stride];
        TransportConfig config = context.TickConfig;

        AtmosChunkVersion version = view.Version;
        if (interior.Version != version)
        {
            if (!IsAtRest(chunk, in view, out bool hasMomentum) ||
                !InteriorIsUniform(
                    chunk,
                    in view,
                    reference,
                    config,
                    order,
                    out MetrePerSecond interiorSpeed,
                    out Pascal interiorMinimum,
                    out Pascal interiorMaximum) ||
                !HasNoVoidNeighbor(chunk, in view))
                return false;

            interior = new InteriorPass
            {
                Version = version,
                HadMomentum = hasMomentum,
                SignalSpeed = interiorSpeed,
                MinimumPressure = interiorMinimum,
                MaximumPressure = interiorMaximum
            };
        }
        else if (interior.HadMomentum && !IsAtRest(chunk, in view, out _))
        {
            return false;
        }

        // The face passes compare each neighbour cell with the reference voxel. The loop below reads its moles one
        // time.
        int columnCount = view.ColumnCount;
        Span<int> referenceBits = columnCount <= MaximumStackChannelMapLength
            ? stackalloc int[columnCount]
            : new int[columnCount];

        Span<MolePerCubicMetre> concentrations = columnCount <= MaximumStackChannelMapLength
            ? stackalloc MolePerCubicMetre[columnCount]
            : new MolePerCubicMetre[columnCount];

        CubicMetre referenceVolume = view.GasVolume[reference];
        for (int gas = 0; gas < columnCount; gas++)
        {
            Mole moles = view.ColumnMoles(gas)[reference];
            referenceBits[gas] = BitConverter.SingleToInt32Bits(moles);
            concentrations[gas] = moles / referenceVolume;
        }

        var referenceCell = new ReferenceCell(view.Pressure[reference], view.Temperature[reference], referenceBits, concentrations);

        Pascal minimum = interior.MinimumPressure;
        Pascal maximum = interior.MaximumPressure;
        for (int direction = 0; direction < FaceDirections.Count; direction++)
        {
            TransportChunk? across = neighbors[direction];
            if (across == null)
                continue;

            AtmosSolverChunk acrossView = across.Solver;
            if (!FaceMatchesNeighbor(
                    chunk,
                    in view,
                    direction,
                    in acrossView,
                    in referenceCell,
                    ref channels,
                    config,
                    order,
                    ref minimum,
                    ref maximum))
                return false;
        }

        signalSpeed = interior.SignalSpeed;
        pressureSpread = maximum > 0f ? SleepPolicy.RelativePressureDelta(maximum, minimum) : 0f;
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
            out FlatArray<KilogramMetrePerSecond> momentumX,
            out FlatArray<KilogramMetrePerSecond> momentumY,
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
    ///     <see langword="true" /> if each air voxel matches the reference voxel to within
    ///     <see cref="RelativeTolerance" />, the reference is a finite gas cell, and no air voxel is trace. On true,
    ///     the method also gives the signal speed of the chunk and the pressure range of the air voxels.
    /// </summary>
    /// <remarks>
    ///     <paramref name="order" /> is scratch with at least one entry for each channel of the chunk. When all voxels
    ///     are air, the method compares the full arrays as spans. The tolerance comparisons fail for a NaN or an
    ///     infinity in a pressure, temperature, mole count, or gas volume, so only the reference needs the full
    ///     primitive conversion. An exactly uniform chunk needs no trace test, because each voxel has the bits of the
    ///     reference.
    /// </remarks>
    private static bool InteriorIsUniform(
        TransportChunk chunk, scoped in AtmosSolverChunk view, ushort reference, TransportConfig config,
        Span<int> order, out MetrePerSecond signalSpeed, out Pascal minimumPressure, out Pascal maximumPressure)
    {
        signalSpeed = 0f;
        minimumPressure = 0f;
        maximumPressure = 0f;
        ReadOnlySpan<ushort> activeAir = view.ActiveAirIndices;
        ReadOnlySpan<Pascal> pressures = view.Pressure;
        ReadOnlySpan<Kelvin> temperatures = view.Temperature;
        ReadOnlySpan<CubicMetre> volumes = view.GasVolume;
        Pascal pressure = pressures[reference];
        Kelvin temperature = temperatures[reference];
        int count = chunk.VoxelCount;
        bool allAir = activeAir.Length == count;
        if (allAir
                ? !AllWithin(pressures[..count], pressure) || !AllWithin(temperatures[..count], temperature)
                : !AllWithin(pressures, activeAir, pressure) || !AllWithin(temperatures, activeAir, temperature))
            return false;

        int columnCount = view.ColumnCount;
        for (int gas = 0; gas < columnCount; gas++)
        {
            ReadOnlySpan<Mole> moles = view.ColumnMoles(gas);
            Mole referenceMoles = moles[reference];
            if (BitConverter.SingleToInt32Bits(referenceMoles) == 0)
            {
                ReadOnlySpan<int> bits = MemoryMarshal.Cast<Mole, int>(moles);
                if (allAir ? bits[..count].IndexOfAnyExcept(0) >= 0 : !AllEqual(bits, activeAir, 0))
                    return false;

                continue;
            }

            MolePerCubicMetre concentration = referenceMoles / volumes[reference];
            if (allAir
                    ? !ConcentrationsWithin(moles[..count], volumes[..count], concentration)
                    : !ConcentrationsWithin(moles, volumes, activeAir, concentration))
                return false;
        }

        Span<int> channels = order[..columnCount];
        EulerChunkWorkspace.GetGasOrder(in view, channels);
        if (!EulerChunkWorkspace.TryGetRestSignalSpeed(in view, reference, config, channels, out MetrePerSecond referenceSpeed))
            return false;

        minimumPressure = pressure;
        maximumPressure = pressure;
        if (IsExactlyUniform(in view, activeAir, allAir, count, reference))
        {
            signalSpeed = referenceSpeed;
            return true;
        }

        // The passes above leave each channel that the reference holds as +0f at +0f in every air voxel, and a +0f
        // row adds nothing to the trace sums.
        int present = 0;
        foreach (int channel in channels)
        {
            if (BitConverter.SingleToInt32Bits(view.ColumnMoles(channel)[reference]) != 0)
                channels[present++] = channel;
        }

        ReadOnlySpan<int> presentChannels = channels[..present];
        if (allAir
                ? !NoneTrace(in view, count, config, presentChannels)
                : !NoneTrace(in view, activeAir, config, presentChannels))
            return false;

        signalSpeed = referenceSpeed * SignalSpeedMargin;
        foreach (ushort voxelIndex in activeAir)
        {
            minimumPressure = MathF.Min(minimumPressure, pressures[voxelIndex]);
            maximumPressure = MathF.Max(maximumPressure, pressures[voxelIndex]);
        }

        return true;
    }

    /// <summary>
    ///     <see langword="true" /> if the pressure, temperature, moles of each channel, and gas volume of each air
    ///     voxel have the same bits as the reference. Then each air voxel has the signal speed of the reference.
    /// </summary>
    private static bool IsExactlyUniform(
        scoped in AtmosSolverChunk view, ReadOnlySpan<ushort> activeAir, bool allAir, int count, ushort reference)
    {
        if (!HasReferenceBits(view.Pressure, activeAir, allAir, count, reference) ||
            !HasReferenceBits(view.Temperature, activeAir, allAir, count, reference) ||
            !HasReferenceBits(view.GasVolume, activeAir, allAir, count, reference))
            return false;

        for (int gas = 0; gas < view.ColumnCount; gas++)
        {
            if (!HasReferenceBits(view.ColumnMoles(gas), activeAir, allAir, count, reference))
                return false;
        }

        return true;
    }

    private static bool HasReferenceBits(
        ReadOnlySpan<float> values, ReadOnlySpan<ushort> activeAir, bool allAir, int count, ushort reference)
    {
        ReadOnlySpan<int> bits = MemoryMarshal.Cast<float, int>(values);
        int expected = bits[reference];
        return allAir ? bits[..count].IndexOfAnyExcept(expected) < 0 : AllEqual(bits, activeAir, expected);
    }

    /// <summary>
    ///     <see langword="true" /> if no voxel in <c>[0, count)</c> is trace by the rule of the gather.
    /// </summary>
    /// <param name="chunk">The chunk that holds the voxels.</param>
    /// <param name="count">The number of voxels, from voxel 0.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="order">
    ///     The channels to sum, in gas id order. A channel can be left out only if it is <c>+0f</c> in each voxel.
    /// </param>
    /// <remarks>
    ///     The sums run channel by channel over a block of voxels, so each voxel adds its moles in gas id order and
    ///     gets the bits of <see cref="EulerChunkWorkspace.TryGetRestSignalSpeed" />.
    /// </remarks>
    private static bool NoneTrace(
        scoped in AtmosSolverChunk chunk, int count, TransportConfig config, ReadOnlySpan<int> order)
    {
        Span<Kilogram> mass = stackalloc Kilogram[TraceBlockLength];
        Span<Mole> totalMoles = stackalloc Mole[TraceBlockLength];
        for (int start = 0; start < count; start += TraceBlockLength)
        {
            int length = Math.Min(TraceBlockLength, count - start);
            Span<Kilogram> blockMass = mass[..length];
            Span<Mole> blockMoles = totalMoles[..length];
            blockMass.Clear();
            blockMoles.Clear();
            foreach (int channel in order)
            {
                AddMoles(
                    chunk.ColumnMoles(channel).Slice(start, length),
                    config.GetMolarMass(chunk.GetColumnGasId(channel)),
                    blockMass,
                    blockMoles);
            }

            if (AnyTrace(blockMass, blockMoles))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     <see langword="true" /> if no cell is trace by the rule of the gather.
    /// </summary>
    /// <param name="chunk">The chunk that holds the cells.</param>
    /// <param name="cells">The voxel indices of the cells.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="order">
    ///     The channels to sum, in gas id order. A channel can be left out only if it is <c>+0f</c> in each cell.
    /// </param>
    private static bool NoneTrace(
        scoped in AtmosSolverChunk chunk, ReadOnlySpan<ushort> cells, TransportConfig config, ReadOnlySpan<int> order)
    {
        Span<Kilogram> mass = stackalloc Kilogram[TraceBlockLength];
        Span<Mole> totalMoles = stackalloc Mole[TraceBlockLength];
        for (int start = 0; start < cells.Length; start += TraceBlockLength)
        {
            ReadOnlySpan<ushort> block = cells.Slice(start, Math.Min(TraceBlockLength, cells.Length - start));
            Span<Kilogram> blockMass = mass[..block.Length];
            Span<Mole> blockMoles = totalMoles[..block.Length];
            blockMass.Clear();
            blockMoles.Clear();
            foreach (int channel in order)
            {
                ReadOnlySpan<Mole> moles = chunk.ColumnMoles(channel);
                KilogramPerMole molarMass = config.GetMolarMass(chunk.GetColumnGasId(channel));
                for (int index = 0; index < block.Length; index++)
                {
                    Mole value = moles[block[index]];
                    value = value > 0f ? value : 0f;
                    blockMass[index] += value * molarMass;
                    blockMoles[index] += value;
                }
            }

            if (AnyTrace(blockMass, blockMoles))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Adds each positive entry of <paramref name="moles" /> to <paramref name="totalMoles" /> and its mass to
    ///     <paramref name="mass" />, with the operations of the gather.
    /// </summary>
    private static void AddMoles(
        ReadOnlySpan<Mole> moles, KilogramPerMole molarMass, Span<Kilogram> mass, Span<Mole> totalMoles)
    {
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<float> zero = Vector<float>.Zero;
            Vector<KilogramPerMole> molarMassLanes = new(molarMass);
            int lastVector = moles.Length - Vector<float>.Count;
            for (; index <= lastVector; index += Vector<float>.Count)
            {
                Vector<Mole> value = new(moles.Slice(index));
                value = Vector.ConditionalSelect(Vector.GreaterThan(value, zero), value, zero);
                (new Vector<Kilogram>(mass.Slice(index)) + value * molarMassLanes).CopyTo(mass.Slice(index));
                (new Vector<Mole>(totalMoles.Slice(index)) + value).CopyTo(totalMoles.Slice(index));
            }
        }

        for (; index < moles.Length; index++)
        {
            Mole value = moles[index] > 0f ? moles[index] : 0f;
            mass[index] += value * molarMass;
            totalMoles[index] += value;
        }
    }

    /// <summary>
    ///     <see langword="true" /> if <see cref="EulerChunkWorkspace.IsTrace" /> is true for some pair of entries.
    /// </summary>
    private static bool AnyTrace(ReadOnlySpan<Kilogram> mass, ReadOnlySpan<Mole> totalMoles)
    {
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<Mole> minimumMoles = new(TransportSchedule.MinimumTrackedMoles);
            int lastVector = mass.Length - Vector<float>.Count;
            for (; index <= lastVector; index += Vector<float>.Count)
            {
                if (Vector.LessThanOrEqualAny(new Vector<Kilogram>(mass.Slice(index)), Vector<float>.Zero) ||
                    Vector.LessThanAny(new Vector<Mole>(totalMoles.Slice(index)), minimumMoles))
                    return true;
            }
        }

        for (; index < mass.Length; index++)
        {
            if (EulerChunkWorkspace.IsTrace(mass[index], totalMoles[index]))
                return true;
        }

        return false;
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

                int otherIndex = voxelIndex +
                                 direction switch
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
    ///     air cell across an open face must match <paramref name="reference" /> and hold no gas that the reference
    ///     chunk has no channel for. The method widens the pressure range by the pressure of each such cell.
    /// </summary>
    /// <remarks>
    ///     <paramref name="order" /> is scratch with at least one entry for each channel of the neighbour. The loop
    ///     collects the open cells across the face in batches of <see cref="FaceBatchLength" />, and
    ///     <see cref="CellsMatch" /> examines each batch one field at a time. Thus, the method gets a gas channel span
    ///     one time for each batch, not one time for each cell. All checks must give true, so the order of the checks
    ///     does not change the result.
    /// </remarks>
    private static bool FaceMatchesNeighbor(
        TransportChunk chunk, scoped in AtmosSolverChunk view, int direction, scoped in AtmosSolverChunk neighborView,
        scoped in ReferenceCell reference, scoped ref FaceGasChannels channels, TransportConfig config,
        Span<int> order, ref Pascal minimumPressure, ref Pascal maximumPressure)
    {
        ReadOnlySpan<int> rooms = view.Classification;
        ReadOnlySpan<int> neighborRooms = neighborView.Classification;
        bool restricted = view.HasRestrictedFaces || neighborView.HasRestrictedFaces;
        ReadOnlySpan<VoxelFaces> faces = restricted ? view.BlockedFaces : default;
        ReadOnlySpan<VoxelFaces> neighborFaces = restricted ? neighborView.BlockedFaces : default;
        var neighborState = new CellState(neighborView);
        ReadOnlySpan<int> ownToNeighbor = channels.OwnToNeighbor(direction, in neighborView);
        ReadOnlySpan<int> neighborToOwn = channels.NeighborToOwn(direction, in neighborView);

        // A cell with less gas volume than the reference holds fewer moles at the same concentration, so it can be
        // trace where the reference is not. The reference can have more than the voxel volume, so occupied volume on
        // either side needs the test. With neither side occupied, all cells have the reference's volume, and only a
        // window of about τ at the trace limit remains.
        // CellsMatch runs first and leaves each neighbour channel that the reference has no gas in at +0f, so the
        // trace sums leave those channels out.
        ReadOnlySpan<int> gasOrder = default;
        if (view.HasOccupiedVolume || neighborView.HasOccupiedVolume)
        {
            Span<int> neighborOrder = order[..neighborView.ColumnCount];
            EulerChunkWorkspace.GetGasOrder(in neighborView, neighborOrder);
            int present = 0;
            foreach (int channel in neighborOrder)
            {
                int own = neighborToOwn[channel];
                if (own >= 0 && reference.MoleBits[own] != 0)
                    neighborOrder[present++] = channel;
            }

            gasOrder = neighborOrder[..present];
        }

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
                        in neighborView,
                        in neighborState,
                        cells,
                        in reference,
                        ownToNeighbor,
                        neighborToOwn,
                        ref minimumPressure,
                        ref maximumPressure) ||
                    (!gasOrder.IsEmpty && !NoneTrace(in neighborView, cells, config, gasOrder)))
                    return false;

                count = 0;
            }
        }

        return CellsMatch(
                   in neighborView,
                   in neighborState,
                   cells[..count],
                   in reference,
                   ownToNeighbor,
                   neighborToOwn,
                   ref minimumPressure,
                   ref maximumPressure) &&
               (gasOrder.IsEmpty || NoneTrace(in neighborView, cells[..count], config, gasOrder));
    }

    /// <summary>
    ///     <see langword="true" /> if each cell matches <paramref name="reference" /> to within
    ///     <see cref="RelativeTolerance" />. Also, no cell can have a gas for which the reference chunk has no channel.
    ///     The method widens the pressure range by the pressure of each cell.
    /// </summary>
    /// <remarks>
    ///     <paramref name="ownToNeighbor" /> holds the channel of <paramref name="chunk" /> for each channel of the
    ///     reference chunk, or -1. A gas without a channel counts as <c>+0f</c>. <paramref name="neighborToOwn" /> is
    ///     the map in the opposite direction, with one entry for each channel of <paramref name="chunk" />.
    /// </remarks>
    private static bool CellsMatch(
        scoped in AtmosSolverChunk chunk, scoped in CellState state, ReadOnlySpan<ushort> cells,
        scoped in ReferenceCell reference, ReadOnlySpan<int> ownToNeighbor, ReadOnlySpan<int> neighborToOwn,
        ref Pascal minimumPressure, ref Pascal maximumPressure)
    {
        if (cells.IsEmpty)
            return true;

        ReadOnlySpan<Pascal> pressures = state.Pressures;
        if (!AllWithin(pressures, cells, reference.Pressure) ||
            !AllWithin(state.Temperatures, cells, reference.Temperature))
            return false;

        ReadOnlySpan<int> referenceBits = reference.MoleBits;
        for (int gas = 0; gas < referenceBits.Length; gas++)
        {
            int channel = ownToNeighbor[gas];
            if (channel < 0)
            {
                if (referenceBits[gas] != 0)
                    return false;

                continue;
            }

            // Read the reference values after the column. The inlined view check can call a method that is not
            // inlined. The JIT keeps a value that the loop uses after that call on the stack. Then the cell loop loads
            // it again for each cell. In the station benchmark, this adds approximately 1% to the instructions.
            ReadOnlySpan<Mole> moles = chunk.ColumnMoles(channel);
            bool matches = referenceBits[gas] == 0
                ? AllEqual(MemoryMarshal.Cast<Mole, int>(moles), cells, 0)
                : ConcentrationsWithin(moles, state.GasVolumes, cells, reference.Concentrations[gas]);

            if (!matches)
                return false;
        }

        for (int gas = 0; gas < neighborToOwn.Length; gas++)
        {
            if (neighborToOwn[gas] < 0 &&
                !AllEqual(MemoryMarshal.Cast<Mole, int>(chunk.ColumnMoles(gas)), cells, 0))
                return false;
        }

        foreach (ushort cell in cells)
        {
            minimumPressure = MathF.Min(minimumPressure, pressures[cell]);
            maximumPressure = MathF.Max(maximumPressure, pressures[cell]);
        }

        return true;
    }

    /// <summary>
    ///     <see langword="true" /> if <c>|value − reference| ≤ τ·reference</c> for each value. A NaN, an infinity,
    ///     or a negative reference fails.
    /// </summary>
    /// <remarks>
    ///     The vector and scalar loops use the same IEEE subtraction, absolute value, and comparison, so the result
    ///     does not depend on the vector width.
    /// </remarks>
    private static bool AllWithin(ReadOnlySpan<float> values, float reference)
    {
        float bound = RelativeTolerance * reference;
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var referenceLanes = new Vector<float>(reference);
            var boundLanes = new Vector<float>(bound);
            int lastVector = values.Length - Vector<float>.Count;
            for (; index <= lastVector; index += Vector<float>.Count)
            {
                Vector<float> distance = Vector.Abs(new Vector<float>(values.Slice(index)) - referenceLanes);
                if (!Vector.LessThanOrEqualAll(distance, boundLanes))
                    return false;
            }
        }

        for (; index < values.Length; index++)
        {
            if (!(MathF.Abs(values[index] - reference) <= bound))
                return false;
        }

        return true;
    }

    private static bool AllWithin(ReadOnlySpan<float> values, ReadOnlySpan<ushort> cells, float reference)
    {
        float bound = RelativeTolerance * reference;
        foreach (ushort cell in cells)
        {
            if (!(MathF.Abs(values[cell] - reference) <= bound))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     <see langword="true" /> if <c>|n/V − c| ≤ τ·c</c> for each pair of moles <c>n</c> and gas volume <c>V</c>.
    /// </summary>
    /// <remarks>
    ///     Do not cross-multiply into <c>n·V_r − n_r·V</c> to save the division. That form invites a fused
    ///     multiply-add, as <c>MultiplyAddEstimate</c> and <c>TensorPrimitives</c> use on some CPUs, and then x64 and
    ///     arm64 disagree (section 5.10 of the technical documentation).
    /// </remarks>
    private static bool ConcentrationsWithin(
        ReadOnlySpan<Mole> moles, ReadOnlySpan<CubicMetre> volumes, MolePerCubicMetre concentration)
    {
        MolePerCubicMetre bound = RelativeTolerance * concentration;
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<MolePerCubicMetre> concentrationLanes = new(concentration);
            Vector<MolePerCubicMetre> boundLanes = new(bound);
            int lastVector = moles.Length - Vector<float>.Count;
            for (; index <= lastVector; index += Vector<float>.Count)
            {
                Vector<MolePerCubicMetre> lanes =
                    new Vector<Mole>(moles.Slice(index)) / new Vector<CubicMetre>(volumes.Slice(index));

                if (!Vector.LessThanOrEqualAll(Vector.Abs(lanes - concentrationLanes), boundLanes))
                    return false;
            }
        }

        for (; index < moles.Length; index++)
        {
            if (!(MathF.Abs(moles[index] / volumes[index] - concentration) <= bound))
                return false;
        }

        return true;
    }

    private static bool ConcentrationsWithin(
        ReadOnlySpan<Mole> moles, ReadOnlySpan<CubicMetre> volumes, ReadOnlySpan<ushort> cells,
        MolePerCubicMetre concentration)
    {
        MolePerCubicMetre bound = RelativeTolerance * concentration;
        foreach (ushort cell in cells)
        {
            if (!(MathF.Abs(moles[cell] / volumes[cell] - concentration) <= bound))
                return false;
        }

        return true;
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
    ///     The result of the interior and void passes of one chunk, which the caller keeps between calls.
    /// </summary>
    /// <remarks>
    ///     The two passes read the chunk's gas, temperature, pressure, room map, blocked faces, and gas volumes. These
    ///     fields do not change while <see cref="TransportChunk.Version" /> stays the same, so a stored pass at the
    ///     same version replaces the two passes. The momentum pass runs on each call for a chunk with momentum storage,
    ///     because a custom stage can write momentum in place without <see cref="AtmosSolverChunk.MarkChanged" />. A
    ///     stage that makes that storage increases the version. The face passes also run on each call, because the
    ///     neighbors can change when the chunk does not.
    /// </remarks>
    internal struct InteriorPass
    {
        /// <summary>
        ///     The chunk version at which the momentum, interior, and void passes last gave true, or
        ///     <see langword="default" />.
        /// </summary>
        internal AtmosChunkVersion Version;

        /// <summary>
        ///     <see langword="true" /> if the chunk had momentum storage at <see cref="Version" />.
        /// </summary>
        internal bool HadMomentum;

        /// <summary>
        ///     The signal speed that the skipped chunk reports (see the <c>signalSpeed</c> parameter of
        ///     <see cref="IsStatic" />).
        /// </summary>
        internal MetrePerSecond SignalSpeed;

        internal Pascal MinimumPressure;

        internal Pascal MaximumPressure;
    }

    /// <summary>
    ///     The state of the reference voxel that each compared cell must match.
    /// </summary>
    private readonly ref struct ReferenceCell(
        Pascal pressure,
        Kelvin temperature,
        ReadOnlySpan<int> moleBits,
        ReadOnlySpan<MolePerCubicMetre> concentrations)
    {
        internal Pascal Pressure { get; } = pressure;

        internal Kelvin Temperature { get; } = temperature;

        /// <summary>
        ///     The bits of the reference moles in each channel of the reference chunk. A gas with bits 0 must be
        ///     <c>+0f</c> in each cell.
        /// </summary>
        internal ReadOnlySpan<int> MoleBits { get; } = moleBits;

        /// <summary>
        ///     The reference moles over the reference gas volume in each channel of the reference chunk.
        /// </summary>
        internal ReadOnlySpan<MolePerCubicMetre> Concentrations { get; } = concentrations;
    }

    /// <summary>
    ///     The pressures, temperatures, and gas volumes of a chunk, which the face pass reads one time for all batches
    ///     of one face.
    /// </summary>
    private readonly ref struct CellState(AtmosSolverChunk chunk)
    {
        internal ReadOnlySpan<Pascal> Pressures { get; } = chunk.Pressure;

        internal ReadOnlySpan<Kelvin> Temperatures { get; } = chunk.Temperature;

        internal ReadOnlySpan<CubicMetre> GasVolumes { get; } = chunk.GasVolume;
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