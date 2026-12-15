using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     The engine side of a chunk writer: the state of one open writer, the commit loops, and the repair counts the
///     loops add up.
/// </summary>
/// <remarks>
///     <para>
///         The writers of a world rent instances from a <see cref="ChunkCommitPool" /> and return them when the writer
///         closes, so a steady flow of writers allocates nothing. The kernel's ClassificationDisplacement keeps its own
///         instance. The generation increases at each open and each close, so a handle that captured an earlier
///         generation fails <see cref="IsCurrent" />, also after the instance is the writer of a different chunk.
///     </para>
///     <para>
///         Range calls can run on more than one worker at the same time, on disjoint ranges. Each call counts in locals
///         and adds its counts to the totals one time, with interlocked adds.
///     </para>
/// </remarks>
internal sealed class ChunkCommit
{
    /// <summary>
    ///     The relative rounding that checked mode accepts in a repair, 2⁻¹⁹ or 16 float ulps.
    /// </summary>
    internal const double RelativeTolerance = 1.0 / (1 << 19);

    /// <summary>
    ///     The channel count up to which a commit loop keeps its per-column tables on the stack.
    /// </summary>
    internal const int StackGasLimit = 64;

    /// <summary>
    ///     The number of voxels in one block of <see cref="ApplyHeat" />. <see cref="ApplyHeat" /> adds the moles of
    ///     each block, some gas channels at a time.
    /// </summary>
    private const int PressureBlockSize = 64;

    /// <summary>
    ///     <see langword="true" /> if <see cref="SetState" /> takes contiguous voxels one vector at a time. It needs a
    ///     double vector of half the float width, so each float lane widens into one double lane. Tests disable it to
    ///     compare the two paths.
    /// </summary>
    internal static bool VectorizeSetState = Vector.IsHardwareAccelerated &&
                                             Vector<float>.Count >= 4 &&
                                             Vector<double>.Count * 2 == Vector<float>.Count;
    private int _bitsChanged;
    private int _cleared;

    private int _generation;
    private CommitCounts _totals;

    /// <summary>
    ///     The <see cref="AtmosChunk.PressurePerMoleKelvin" /> array of a grid chunk with occupied volume, or
    ///     <see langword="null" />. <see cref="Open" /> reads the gate one time. Thus a writer on a chunk without
    ///     occupied volume keeps the configured <c>R/V</c> in a register.
    /// </summary>
    private PascalPerMoleKelvin[]? _voxelPressurePerMoleKelvin;
    private Mole[]? _zeroRow;

    /// <summary>
    ///     The chunk of the open writer.
    /// </summary>
    internal AtmosChunk Chunk { get; private set; } = null!;

    /// <summary>
    ///     The gas law and gas tables of the stage that opened the writer.
    /// </summary>
    internal AtmosConfigSnapshot Config { get; private set; } = null!;

    internal string StageName { get; private set; } = "";

    /// <summary>
    ///     <see langword="true" /> if a repair larger than the rounding error throws, and the writer does not count it.
    /// </summary>
    internal bool IsChecked { get; private set; }

    /// <summary>
    ///     The chunk's channel count after the caller adds the requested channels. Range calls read this many columns.
    /// </summary>
    internal int ColumnCount { get; private set; }

    /// <summary>
    ///     <see langword="true" /> if the chunk was asleep when the writer opened. Only the close of such a writer can
    ///     wake the chunk. A mixture page does not count as asleep.
    /// </summary>
    internal bool OpenedAsleep { get; private set; }

    /// <summary>
    ///     <see langword="true" /> if the chunk was awake and had a pending sleep request when the writer opened.
    ///     If <see cref="BitsChanged" /> is <see langword="true" />, the writer cancels the request when it closes.
    /// </summary>
    internal bool OpenedWithSleepRequest { get; private set; }

    /// <summary>
    ///     <see langword="true" /> if the writer monitors <see cref="BitsChanged" />, because it can wake its chunk or
    ///     cancel a sleep request.
    /// </summary>
    internal bool TracksBits => OpenedAsleep || OpenedWithSleepRequest;

    /// <summary>
    ///     <see langword="true" /> if a commit can queue a wake or cancel a sleep request.
    ///     The writer uses the chunk state at the time it opened to choose which action to take.
    /// </summary>
    /// <remarks>
    ///     When <see cref="TracksBits" /> is <see langword="true" />, the gas commit loops compare mole quantities
    ///     and temperatures as bit patterns. The flag also records some repairs and commits that make a voxel
    ///     a vacuum. A change to an occupied volume sets the flag even in a vacuum.
    ///     <see cref="ApplyHeat" /> and the heat-only voxels of <see cref="CommitTransfers" /> do not set it, so a
    ///     heat-only commit cannot cause two chunks with a temperature difference across a face to wake each other.
    ///     Each transport stage wakes a heated chunk with its own test. <see cref="ClearToVacuum" /> also keeps
    ///     the flag at its current value.
    /// </remarks>
    internal bool BitsChanged => Volatile.Read(ref _bitsChanged) != 0;

    /// <summary>
    ///     The volume of each cell when the writer is on a mixture page, or <see langword="null" /> on a grid chunk.
    /// </summary>
    internal CubicMetre[]? CellVolumes { get; private set; }

    /// <summary>
    ///     Starts a writer on <paramref name="chunk" />. Before this call, the caller sets the
    ///     <see cref="AtmosChunk.OpenWriter" /> of the chunk to this instance.
    /// </summary>
    /// <param name="chunk">The chunk, or the chunk storage of a mixture page.</param>
    /// <param name="cellVolumes">The page's cell volumes, or <see langword="null" /> for a grid chunk.</param>
    /// <param name="config">The gas law and gas tables of the stage.</param>
    /// <param name="stageName">The stage name, for the messages of checked mode.</param>
    /// <param name="isChecked">
    ///     <see langword="true" /> if a repair larger than the rounding error throws.
    /// </param>
    /// <returns>The new generation, which the handle keeps.</returns>
    /// <remarks>
    ///     After this method returns, the caller makes the channels that the writer needs, then calls
    ///     <see cref="CaptureColumns" />.
    /// </remarks>
    internal int Open(
        AtmosChunk chunk, CubicMetre[]? cellVolumes, AtmosConfigSnapshot config, string stageName, bool isChecked)
    {
        Chunk = chunk;
        CellVolumes = cellVolumes;
        Config = config;
        StageName = stageName;
        IsChecked = isChecked;
        OpenedAsleep = cellVolumes == null && !chunk.IsAwake;
        OpenedWithSleepRequest = cellVolumes == null && chunk.IsAwake && Volatile.Read(ref chunk.PendingSleep) != 0;
        _voxelPressurePerMoleKelvin = cellVolumes == null && chunk.HasOccupiedVolume ? chunk.PressurePerMoleKelvin : null;
        _bitsChanged = 0;
        _cleared = 0;
        _totals = default;
        return Interlocked.Increment(ref _generation);
    }

    /// <summary>
    ///     Sets the column count to the chunk's channel count.
    /// </summary>
    internal void CaptureColumns()
    {
        ColumnCount = Chunk.ActiveGasCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsCurrent(int generation)
    {
        return Volatile.Read(ref _generation) == generation;
    }

    /// <summary>
    ///     Closes the writer and returns the totals of all range calls since it opened.
    /// </summary>
    /// <remarks>
    ///     The caller clears <see cref="AtmosChunk.OpenWriter" /> after this call. A pooled instance then goes back to
    ///     its pool.
    /// </remarks>
    internal CommitCounts Close()
    {
        Interlocked.Increment(ref _generation);
        CellVolumes = null;
        _voxelPressurePerMoleKelvin = null;
        _totals.VoxelsWritten += _cleared;
        _totals.VoxelsVacuumed += _cleared;
        return _totals;
    }

    /// <summary>
    ///     Adds mole and energy deltas to the voxels at [<paramref name="firstActive" />,
    ///     <paramref name="endActive" />) of the active-air index, then rebuilds their heat capacity, temperature,
    ///     pressure, and vacuum flag.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">The end of the range, exclusive.</param>
    /// <param name="deltas">The mole deltas, at <c>position · stride + column</c>.</param>
    /// <param name="stride">The distance between two positions in <paramref name="deltas" />.</param>
    /// <param name="energy">
    ///     The energy relative to the previous temperature of each voxel, indexed by active-air position.
    /// </param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     <para>
    ///         For each voxel, in this order: the loop ignores a voxel if all of its deltas and its energy are zero. Each
    ///         channel, in channel order, gets <c>n + Δn</c> in float. The loop repairs a negative or non-finite value to
    ///         0. The channel then adds to <c>Σn</c> and to <c>C = Σ n · Cv</c> in float. A voxel with <c>Σn ≤ 0</c>
    ///         becomes vacuum. If not, the loop stores <c>C</c>, then <c>T = T_old + (float)(ΔE / C)</c> when <c>C &gt;
    ///         0</c> (the arithmetic of <see cref="GasPhysics.TemperatureAfterHeat" />, with T_old validated) or T_old,
    ///         then clears the vacuum flag and stores <c>P = Σn · T · R/V</c>.
    ///     </para>
    ///     <para>
    ///         The gas loop keeps the largest bit pattern of the values it stores, and one compare per voxel sends a voxel
    ///         with a bad value to <see cref="RepairMoles" />. The temperature and pressure checks are one compare each.
    ///         Each call builds its heat capacity table.
    ///     </para>
    ///     <para>
    ///         On a mixture page, <c>R/V</c> is <c>R / V</c> of each cell's own volume. On a grid chunk with occupied
    ///         volume, it is the voxel's entry in <see cref="AtmosChunk.PressurePerMoleKelvin" />.
    ///     </para>
    /// </remarks>
    internal void Apply(
        int firstActive, int endActive, ReadOnlySpan<Mole> deltas, int stride, ReadOnlySpan<Joule64> energy,
        out CommitCounts counts)
    {
        CubicMetre[]? cellVolumes = CellVolumes;
        PascalPerMoleKelvin[]? voxelCoefficients = _voxelPressurePerMoleKelvin;
        if (cellVolumes != null)
        {
            ApplyCore<CellPressureCoefficient, ChangesUntracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                energy,
                new CellPressureCoefficient(cellVolumes),
                out counts);
        }
        else if (voxelCoefficients != null && TracksBits)
        {
            ApplyCore<VoxelPressureCoefficient, ChangesTracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                energy,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (voxelCoefficients != null)
        {
            ApplyCore<VoxelPressureCoefficient, ChangesUntracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                energy,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (TracksBits)
        {
            ApplyCore<GridPressureCoefficient, ChangesTracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                energy,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
        else
        {
            ApplyCore<GridPressureCoefficient, ChangesUntracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                energy,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
    }

    /// <summary>
    ///     The loop of <see cref="Apply" />, specialized on how a voxel gets its <c>R/V</c>, so a grid chunk without
    ///     occupied volume keeps one coefficient in a register, and on whether it tracks <see cref="BitsChanged" />.
    /// </summary>
    private void ApplyCore<TCoefficient, TTracking>(
        int firstActive, int endActive, ReadOnlySpan<Mole> deltas, int stride, ReadOnlySpan<Joule64> energy,
        TCoefficient pressureCoefficient, out CommitCounts counts)
        where TCoefficient : struct, IPressureCoefficient
        where TTracking : struct, IChangeTracking
    {
        counts = default;
        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        int gasCount = ColumnCount;
        GasChannel[] channels = chunk.ActiveGases;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        Span<Kelvin> temperatures = chunk.Temperature.AsSpan();
        Span<JoulePerKelvin> heatCapacityCache = chunk.TotalHeatCapacity.AsSpan();
        Span<Pascal> pressures = chunk.TotalPressure.AsSpan();
        Span<bool> isVacuum = chunk.IsVacuum.AsSpan();
        Kelvin fallbackTemperature = gasLaw.DefaultTemperatureFallback;
        JoulePerMoleKelvin[]? rented = null;
        Span<JoulePerMoleKelvin> heatCapacities = gasCount <= StackGasLimit
            ? stackalloc JoulePerMoleKelvin[StackGasLimit]
            : rented = ArrayPool<JoulePerMoleKelvin>.Shared.Rent(gasCount);

        for (int gas = 0; gas < gasCount; gas++)
            heatCapacities[gas] = gasLaw.GetMolarHeatCapacityAtConstantVolume(channels[gas].GasId);

        int written = 0;
        int vacuumed = 0;
        uint changedBits = 0;
        for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            int deltaBase = activeIndex * stride;
            Joule64 energyDelta = energy[activeIndex];
            bool anyMoleChange = false;
            for (int gas = 0; gas < gasCount; gas++)
                anyMoleChange |= deltas[deltaBase + gas] != 0f;

            if (energyDelta == 0d && !anyMoleChange)
                continue;

            written++;
            Mole totalMoles = 0f;
            JoulePerKelvin totalHeatCapacity = 0f;
            uint largestBits = 0;
            for (int gas = 0; gas < gasCount; gas++)
            {
                Mole[] channelMoles = channels[gas].Moles;
                Mole oldMoles = channelMoles[voxelIndex];
                Mole moles = oldMoles + deltas[deltaBase + gas];
                channelMoles[voxelIndex] = moles;
                largestBits = Math.Max(largestBits, BitConverter.SingleToUInt32Bits(moles));
                if (TTracking.Enabled)
                    changedBits |= BitConverter.SingleToUInt32Bits(oldMoles) ^ BitConverter.SingleToUInt32Bits(moles);

                totalMoles += moles;
                totalHeatCapacity += moles * heatCapacities[gas];
            }

            // As unsigned bits, +0 through the largest finite float are less than 0x7F800000. -0, negatives,
            // infinities, and NaN are equal to it or more than it. The repair is not in the gas loop. A call in the
            // loop makes the JIT keep the two sums on the stack. In the flow benchmarks, that cost approximately 3% of
            // their instructions.
            if (largestBits >= 0x7F800000u)
            {
                (totalMoles, totalHeatCapacity) = RepairMoles(
                    voxelIndex,
                    deltas.Slice(deltaBase, gasCount),
                    heatCapacities,
                    ref counts);
            }

            if (totalMoles <= 0f)
            {
                chunk.SetVoxelToVacuum(voxelIndex);
                vacuumed++;
                if (TTracking.Enabled)
                    changedBits = 1;

                continue;
            }

            heatCapacityCache[voxelIndex] = totalHeatCapacity;
            Kelvin storedTemperature = temperatures[voxelIndex];
            Kelvin oldTemperature = FloatMath.IsFinitePositive(storedTemperature)
                ? storedTemperature
                : fallbackTemperature;

            Kelvin temperature = oldTemperature;
            if (totalHeatCapacity > 0f)
            {
                temperature = oldTemperature + (Kelvin)(energyDelta / totalHeatCapacity);
                if (!(temperature > 0f && temperature < float.PositiveInfinity))
                {
                    temperature = RepairTemperature(
                        voxelIndex,
                        oldTemperature,
                        totalHeatCapacity,
                        energyDelta,
                        temperature,
                        ref counts);
                }
            }
            else if (energyDelta != 0d)
            {
                DropHeat(voxelIndex, energyDelta, ref counts);
            }

            temperatures[voxelIndex] = temperature;
            if (TTracking.Enabled)
                changedBits |= BitConverter.SingleToUInt32Bits(storedTemperature) ^ BitConverter.SingleToUInt32Bits(temperature);

            isVacuum[voxelIndex] = false;
            Pascal pressure = gasLaw.CalculatePressure(totalMoles, temperature, pressureCoefficient.At(voxelIndex));
            if (!float.IsFinite(pressure))
                ReportPressure(voxelIndex, pressure);

            pressures[voxelIndex] = pressure;
        }

        // The method returns a rented table only on the normal path. If an exception occurs, the garbage collector
        // collects the table.
        if (rented != null)
            ArrayPool<JoulePerMoleKelvin>.Shared.Return(rented);

        if (TTracking.Enabled)
            NoteBitsChanged(changedBits);

        counts.VoxelsWritten = written;
        counts.VoxelsVacuumed = vacuumed;
        Accumulate(in counts);
    }

    /// <summary>
    ///     Adds one grid voxel's mole deltas and energy, with the arithmetic of <see cref="Apply" />.
    /// </summary>
    /// <param name="voxelIndex">The voxel. The caller makes sure that it is air.</param>
    /// <param name="deltas">The mole delta of each column. Its length is <see cref="ColumnCount" />.</param>
    /// <param name="energyDelta">The energy relative to the previous temperature of the voxel.</param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     The gas loop reads each column's molar heat capacity from the configuration, so a call for one voxel builds
    ///     no table. The values are the ones in the table of <see cref="Apply" />, so the bits match.
    /// </remarks>
    internal void ApplyVoxel(ushort voxelIndex, ReadOnlySpan<Mole> deltas, Joule64 energyDelta, out CommitCounts counts)
    {
        PascalPerMoleKelvin[]? voxelCoefficients = _voxelPressurePerMoleKelvin;
        if (voxelCoefficients != null && TracksBits)
        {
            ApplyVoxelCore<VoxelPressureCoefficient, ChangesTracked>(
                voxelIndex,
                deltas,
                energyDelta,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (voxelCoefficients != null)
        {
            ApplyVoxelCore<VoxelPressureCoefficient, ChangesUntracked>(
                voxelIndex,
                deltas,
                energyDelta,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (TracksBits)
        {
            ApplyVoxelCore<GridPressureCoefficient, ChangesTracked>(
                voxelIndex,
                deltas,
                energyDelta,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
        else
        {
            ApplyVoxelCore<GridPressureCoefficient, ChangesUntracked>(
                voxelIndex,
                deltas,
                energyDelta,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
    }

    private void ApplyVoxelCore<TCoefficient, TTracking>(
        ushort voxelIndex, ReadOnlySpan<Mole> deltas, Joule64 energyDelta, TCoefficient pressureCoefficient,
        out CommitCounts counts)
        where TCoefficient : struct, IPressureCoefficient
        where TTracking : struct, IChangeTracking
    {
        counts = default;
        bool anyMoleChange = false;
        for (int gas = 0; gas < deltas.Length; gas++)
            anyMoleChange |= deltas[gas] != 0f;

        if (energyDelta == 0d && !anyMoleChange)
            return;

        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        GasChannel[] channels = chunk.ActiveGases;
        counts.VoxelsWritten = 1;
        Mole totalMoles = 0f;
        JoulePerKelvin totalHeatCapacity = 0f;
        uint largestBits = 0;
        uint changedBits = 0;
        for (int gas = 0; gas < deltas.Length; gas++)
        {
            GasChannel channel = channels[gas];
            Mole[] channelMoles = channel.Moles;
            Mole oldMoles = channelMoles[voxelIndex];
            Mole moles = oldMoles + deltas[gas];
            channelMoles[voxelIndex] = moles;
            largestBits = Math.Max(largestBits, BitConverter.SingleToUInt32Bits(moles));
            if (TTracking.Enabled)
                changedBits |= BitConverter.SingleToUInt32Bits(oldMoles) ^ BitConverter.SingleToUInt32Bits(moles);

            totalMoles += moles;
            totalHeatCapacity += moles * gasLaw.GetMolarHeatCapacityAtConstantVolume(channel.GasId);
        }

        // The unsigned bit test of Apply: -0, negatives, infinities, and NaN are equal to 0x7F800000 or more.
        if (largestBits >= 0x7F800000u)
            (totalMoles, totalHeatCapacity) = RepairVoxelMoles(voxelIndex, deltas, ref counts);

        if (totalMoles <= 0f)
        {
            chunk.SetVoxelToVacuum(voxelIndex);
            counts.VoxelsVacuumed = 1;
            if (TTracking.Enabled)
                NoteBitsChanged(1);

            Accumulate(in counts);
            return;
        }

        chunk.TotalHeatCapacity[voxelIndex] = totalHeatCapacity;
        Kelvin storedTemperature = chunk.Temperature[voxelIndex];
        Kelvin oldTemperature = FloatMath.IsFinitePositive(storedTemperature)
            ? storedTemperature
            : gasLaw.DefaultTemperatureFallback;

        Kelvin temperature = oldTemperature;
        if (totalHeatCapacity > 0f)
        {
            temperature = oldTemperature + (Kelvin)(energyDelta / totalHeatCapacity);
            if (!(temperature > 0f && temperature < float.PositiveInfinity))
            {
                temperature = RepairTemperature(voxelIndex, oldTemperature, totalHeatCapacity, energyDelta, temperature, ref counts);
            }
        }
        else if (energyDelta != 0d)
        {
            DropHeat(voxelIndex, energyDelta, ref counts);
        }

        chunk.Temperature[voxelIndex] = temperature;
        if (TTracking.Enabled)
        {
            changedBits |= BitConverter.SingleToUInt32Bits(storedTemperature) ^ BitConverter.SingleToUInt32Bits(temperature);
            NoteBitsChanged(changedBits);
        }

        chunk.IsVacuum[voxelIndex] = false;
        Pascal pressure = gasLaw.CalculatePressure(totalMoles, temperature, pressureCoefficient.At(voxelIndex));
        if (!float.IsFinite(pressure))
            ReportPressure(voxelIndex, pressure);

        chunk.TotalPressure[voxelIndex] = pressure;
        Accumulate(in counts);
    }

    /// <summary>
    ///     Builds the heat capacity table that <see cref="RepairMoles" /> reads, then repairs one voxel of
    ///     <see cref="ApplyVoxel" />.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (Mole TotalMoles, JoulePerKelvin TotalHeatCapacity) RepairVoxelMoles(
        ushort voxelIndex, ReadOnlySpan<Mole> deltas, ref CommitCounts counts)
    {
        GasChannel[] channels = Chunk.ActiveGases;
        JoulePerMoleKelvin[] heatCapacities = new JoulePerMoleKelvin[deltas.Length];
        for (int gas = 0; gas < deltas.Length; gas++)
            heatCapacities[gas] = Config.GetMolarHeatCapacityAtConstantVolume(channels[gas].GasId);

        return RepairMoles(voxelIndex, deltas, heatCapacities, ref counts);
    }

    /// <summary>
    ///     Applies the mole changes and heat of a reaction to the voxels at [<paramref name="firstActive" />,
    ///     <paramref name="endActive" />) of the active-air index, then rebuilds their heat capacity, temperature,
    ///     pressure, and vacuum flag.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">The end of the range, exclusive.</param>
    /// <param name="deltas">The mole deltas, at <c>position · stride + key</c>.</param>
    /// <param name="stride">The distance between two positions in <paramref name="deltas" />.</param>
    /// <param name="deltasByGasId">
    ///     <see langword="true" /> if a key is a gas ID, and <see langword="false" /> if it is a column.
    /// </param>
    /// <param name="reactionHeat">The heat each voxel's reactions release, indexed by active-air position.</param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     <para>
    ///         For each voxel, in this order: the loop ignores a voxel if its heat and all of its deltas are zero. Let
    ///         <c>T</c> be the validated previous temperature. Each channel with <c>Δn ≠ 0</c>, in channel order, subtracts
    ///         <c>Δn · Cv · T</c> from the heat in double. It then stores <c>n + Δn</c> in float, or 0 when that value is
    ///         less than 1e-10 mol. A channel with <c>Δn = 0</c> keeps its stored bits. Each channel adds its quantity to
    ///         <c>Σn</c> and to <c>C</c> with <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />. A voxel with
    ///         <c>Σn ≤ 0</c> becomes vacuum. If not, the loop stores <c>C</c>, then <c>T + (float)(ΔE′ / C)</c> when <c>C
    ///         &gt; 0</c> (the arithmetic of <see cref="GasPhysics.TemperatureAfterHeat" />) or <c>T</c>, then clears the
    ///         vacuum flag and stores <c>P = Σn · T · R/V</c>.
    ///     </para>
    ///     <para>
    ///         The gas loop stores each result before it examines it. If the snap discards a result, the loop sends the
    ///         voxel to <see cref="RepairReaction" /> one time, after the gas loop. That call counts the residue and stores
    ///         0. A call or a scratch row inside the gas loop makes the JIT keep the heat sum on the stack.
    ///     </para>
    /// </remarks>
    internal void React(
        int firstActive, int endActive, ReadOnlySpan<Mole> deltas, int stride, bool deltasByGasId,
        ReadOnlySpan<Joule64> reactionHeat, out CommitCounts counts)
    {
        if (IsChecked && deltasByGasId)
            CheckDeltasWithoutChannel(firstActive, endActive, deltas, stride);

        CubicMetre[]? cellVolumes = CellVolumes;
        PascalPerMoleKelvin[]? voxelCoefficients = _voxelPressurePerMoleKelvin;
        if (cellVolumes != null)
        {
            ReactCore<CellPressureCoefficient, ChangesUntracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                deltasByGasId,
                reactionHeat,
                new CellPressureCoefficient(cellVolumes),
                out counts);
        }
        else if (voxelCoefficients != null && TracksBits)
        {
            ReactCore<VoxelPressureCoefficient, ChangesTracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                deltasByGasId,
                reactionHeat,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (voxelCoefficients != null)
        {
            ReactCore<VoxelPressureCoefficient, ChangesUntracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                deltasByGasId,
                reactionHeat,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (TracksBits)
        {
            ReactCore<GridPressureCoefficient, ChangesTracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                deltasByGasId,
                reactionHeat,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
        else
        {
            ReactCore<GridPressureCoefficient, ChangesUntracked>(
                firstActive,
                endActive,
                deltas,
                stride,
                deltasByGasId,
                reactionHeat,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
    }

    private void ReactCore<TCoefficient, TTracking>(
        int firstActive, int endActive, ReadOnlySpan<Mole> deltas, int stride, bool deltasByGasId,
        ReadOnlySpan<Joule64> reactionHeat, TCoefficient pressureCoefficient, out CommitCounts counts)
        where TCoefficient : struct, IPressureCoefficient
        where TTracking : struct, IChangeTracking
    {
        counts = default;
        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        int gasCount = ColumnCount;
        GasChannel[] channels = chunk.ActiveGases;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        Span<Kelvin> temperatures = chunk.Temperature.AsSpan();
        Span<JoulePerKelvin> heatCapacityCache = chunk.TotalHeatCapacity.AsSpan();
        Span<Pascal> pressures = chunk.TotalPressure.AsSpan();
        Span<bool> isVacuum = chunk.IsVacuum.AsSpan();
        Kelvin fallbackTemperature = gasLaw.DefaultTemperatureFallback;
        ReactColumn[]? rented = null;
        Span<ReactColumn> columns = gasCount <= StackGasLimit
            ? stackalloc ReactColumn[StackGasLimit]
            : rented = ArrayPool<ReactColumn>.Shared.Rent(gasCount);

        columns = columns[..gasCount];
        for (int gas = 0; gas < columns.Length; gas++)
        {
            int gasId = channels[gas].GasId;
            columns[gas] = new ReactColumn(deltasByGasId ? gasId : gas, gasLaw.GetMolarHeatCapacityAtConstantVolume(gasId));
        }

        int written = 0;
        int vacuumed = 0;
        uint changedBits = 0;
        for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
        {
            ushort voxelIndex = activeAir[activeIndex];
            ReadOnlySpan<Mole> voxelDeltas = deltas.Slice(activeIndex * stride);
            Joule64 heat = reactionHeat[activeIndex];
            if (heat == 0d && !AnyDelta(voxelDeltas, columns))
                continue;

            written++;
            Kelvin storedTemperature = temperatures[voxelIndex];
            Kelvin oldTemperature = FloatMath.IsFinitePositive(storedTemperature)
                ? storedTemperature
                : fallbackTemperature;

            // The reactions increase the energy U = C·T by the heat Q that they release, so C_new·T_new = C_old·T + Q.
            // Relative to the previous temperature T, that is ΔE′ = Q − Σ Δn·Cv·T, because C_new = C_old + Σ Δn·Cv. The
            // Δn are the reacted amounts before the 1e-10 snap, so a snapped residue goes out of or into the voxel at
            // T.
            Mole totalMoles = 0f;
            JoulePerKelvin totalHeatCapacity = 0f;
            bool snapped = false;
            for (int gas = 0; gas < columns.Length; gas++)
            {
                ReactColumn column = columns[gas];
                Mole[] channelMoles = channels[gas].Moles;
                Mole moles = channelMoles[voxelIndex];
                Mole delta = voxelDeltas[column.Key];
                if (delta != 0f)
                {
                    heat -= (Mole64)delta * column.MolarHeatCapacity * oldTemperature;
                    Mole oldMoles = moles;
                    moles += delta;
                    channelMoles[voxelIndex] = moles;
                    if (TTracking.Enabled)
                        changedBits |= BitConverter.SingleToUInt32Bits(oldMoles) ^ BitConverter.SingleToUInt32Bits(moles);

                    // The residue stays in the channel until RepairReaction counts it and stores 0. Anything but +0
                    // goes there, so a -0 result also stores +0.
                    if (moles < 1e-10)
                    {
                        snapped |= BitConverter.SingleToUInt32Bits(moles) != 0;
                        moles = 0f;
                    }
                }

                totalMoles += moles;
                totalHeatCapacity = GasPhysics.AddHeatCapacity(totalHeatCapacity, moles, column.MolarHeatCapacity);
            }

            // The snap test does not catch NaN and +∞, so they get to the sum and make it not finite. The call returns
            // the heat and the previous temperature, so neither value is live across the call. All xmm registers are
            // caller-saved, so a float that is live across the call stays on the stack through the full gas loop.
            if (snapped || !(totalMoles < float.PositiveInfinity))
            {
                (totalMoles, totalHeatCapacity, heat, oldTemperature) = RepairReaction(
                    voxelIndex,
                    voxelDeltas,
                    columns,
                    heat,
                    oldTemperature,
                    ref counts);
            }

            if (totalMoles <= 0f)
            {
                chunk.SetVoxelToVacuum(voxelIndex);
                vacuumed++;
                if (TTracking.Enabled)
                    changedBits = 1;

                continue;
            }

            Kelvin temperature = oldTemperature;
            if (totalHeatCapacity > 0f)
            {
                temperature = oldTemperature + (Kelvin)(heat / totalHeatCapacity);
                if (!(temperature > 0f && temperature < float.PositiveInfinity))
                {
                    temperature = RepairTemperature(voxelIndex, oldTemperature, totalHeatCapacity, heat, temperature, ref counts);
                }
            }
            else if (heat != 0d)
            {
                DropHeat(voxelIndex, heat, ref counts);
            }

            temperatures[voxelIndex] = temperature;
            if (TTracking.Enabled)
                changedBits |= BitConverter.SingleToUInt32Bits(storedTemperature) ^ BitConverter.SingleToUInt32Bits(temperature);

            heatCapacityCache[voxelIndex] = totalHeatCapacity;
            Pascal pressure = gasLaw.CalculatePressure(totalMoles, temperature, pressureCoefficient.At(voxelIndex));
            if (!float.IsFinite(pressure))
                ReportPressure(voxelIndex, pressure);

            pressures[voxelIndex] = pressure;
            isVacuum[voxelIndex] = false;
        }

        // The method returns a rented table only on the normal path. If an exception occurs, the garbage collector
        // collects the table.
        if (rented != null)
            ArrayPool<ReactColumn>.Shared.Return(rented);

        if (TTracking.Enabled)
            NoteBitsChanged(changedBits);

        counts.VoxelsWritten = written;
        counts.VoxelsVacuumed = vacuumed;
        Accumulate(in counts);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool AnyDelta(ReadOnlySpan<Mole> voxelDeltas, ReadOnlySpan<ReactColumn> columns)
    {
        foreach (ReactColumn column in columns)
        {
            if (voxelDeltas[column.Key] != 0f)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Stores 0 in each changed channel of a reacted voxel that has a result of less than 1e-10 mol or a result
    ///     that is not finite, counts it, then adds the voxel's moles and heat capacity again.
    /// </summary>
    /// <param name="voxelIndex">The voxel.</param>
    /// <param name="voxelDeltas">The voxel's deltas, at each column's key.</param>
    /// <param name="columns">The key and molar heat capacity of each column.</param>
    /// <param name="heat">The voxel's <c>ΔE′</c>, returned as it is.</param>
    /// <param name="oldTemperature">The validated previous temperature of the voxel, returned as it is.</param>
    /// <param name="counts">The counts of the range call.</param>
    /// <returns>
    ///     The sums, in column order, in the sequence of the gas loop, and the two values without change.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         A positive residue counts as <see cref="CommitCounts.TinyMolesSnapped" />. A negative residue counts as
    ///         <see cref="CommitCounts.NegativeMoles" /> and the moles that creates. In checked mode, a negative residue of
    ///         less than <c>ε · Δn</c> throws. For a negative result, <c>|Δn|</c> is larger than the previous quantity, so
    ///         this is the rounding bound <c>-ε · max(n, |Δn|)</c>. A result that is not finite counts as
    ///         <see cref="CommitCounts.NonFiniteMoles" />, and checked mode throws for it.
    ///     </para>
    ///     <para>
    ///         A channel the reaction did not change keeps its bits.
    ///     </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (Mole TotalMoles, JoulePerKelvin TotalHeatCapacity, Joule64 Heat, Kelvin OldTemperature) RepairReaction(
        ushort voxelIndex, ReadOnlySpan<Mole> voxelDeltas, ReadOnlySpan<ReactColumn> columns, Joule64 heat,
        Kelvin oldTemperature, ref CommitCounts counts)
    {
        GasChannel[] channels = Chunk.ActiveGases;
        Mole totalMoles = 0f;
        JoulePerKelvin totalHeatCapacity = 0f;
        for (int gas = 0; gas < columns.Length; gas++)
        {
            Mole[] channelMoles = channels[gas].Moles;
            Mole delta = voxelDeltas[columns[gas].Key];
            Mole moles = channelMoles[voxelIndex];
            if (delta != 0f && !(moles >= 1e-10 && moles < float.PositiveInfinity))
            {
                if (!float.IsFinite(moles))
                {
                    counts.NonFiniteMoles++;
                    if (IsChecked)
                        ThrowViolation(voxelIndex, gas, $"n + Δn is {moles} (Δn = {delta})");
                }
                else if (moles > 0f)
                {
                    counts.TinyMolesSnapped++;
                    counts.MolesSnapped += moles;
                }
                else if (moles < 0f)
                {
                    counts.NegativeMoles++;
                    counts.MolesCreated -= moles;
                    if (IsChecked && moles < RelativeTolerance * delta)
                        ThrowViolation(voxelIndex, gas, $"n + Δn is {moles} mol (Δn = {delta})");
                }

                moles = 0f;
                channelMoles[voxelIndex] = moles;
            }

            totalMoles += moles;
            totalHeatCapacity = GasPhysics.AddHeatCapacity(totalHeatCapacity, moles, columns[gas].MolarHeatCapacity);
        }

        return (totalMoles, totalHeatCapacity, heat, oldTemperature);
    }

    /// <summary>
    ///     Throws in checked mode when a gas-ID key with no column holds a positive delta in the range. The commit does
    ///     not read such a key, so the commit discards the gas.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckDeltasWithoutChannel(int firstActive, int endActive, ReadOnlySpan<Mole> deltas, int stride)
    {
        ReadOnlySpan<ushort> activeAir = Chunk.ActiveAirIndices;
        for (int gasId = 0; gasId < stride; gasId++)
        {
            int column = Chunk.FindGasChannel(gasId);
            if ((uint)column < (uint)ColumnCount)
                continue;

            for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
            {
                int index = activeIndex * stride + gasId;
                if (index < deltas.Length && deltas[index] > 0f)
                {
                    ushort voxelIndex = activeAir[activeIndex];
                    ThrowViolation(
                        voxelIndex,
                        -1,
                        $"the delta of gas {gasId} is {deltas[index]} mol, but the chunk has no channel for it");
                }
            }
        }
    }

    /// <summary>
    ///     Stores absolute moles and internal energy for the voxels at [<paramref name="firstActive" />,
    ///     <paramref name="endActive" />) of the active-air index, then rebuilds their heat capacity, temperature,
    ///     pressure, and vacuum flag.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">The end of the range, exclusive.</param>
    /// <param name="rows">
    ///     One voxel-indexed row per key, at least <see cref="AtmosChunk.VoxelCount" /> long. A null row, or a key past
    ///     the end, reads as zeros.
    /// </param>
    /// <param name="rowsByGasId">
    ///     <see langword="true" /> if a row's key is a gas ID, and <see langword="false" /> if it is a column.
    /// </param>
    /// <param name="internalEnergy">
    ///     The internal energy of each voxel at a 0 K reference, indexed by voxel, at least
    ///     <see cref="AtmosChunk.VoxelCount" /> long.
    /// </param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     <para>
    ///         The loop first copies the row of each column into its channel for the full range. Then, for each voxel, in
    ///         channel order, each <c>n &gt; 0</c> adds to <c>Σn</c> and <c>C = Σ n · Cv</c> in float and to <c>C64 = Σ
    ///         (double)n · Cv</c> in double. A voxel with <c>Σn ≤ 0</c> becomes vacuum. If not, the loop calculates <c>T =
    ///         (float)(U / C64)</c>, or uses the stored temperature when <c>U</c> or <c>C64</c> is not usable. It validates
    ///         <c>T</c>, stores it with <c>C</c>, clears the vacuum flag, and stores <c>P = Σn · T · R/V</c>. Each voxel of
    ///         the range counts as written.
    ///     </para>
    ///     <para>
    ///         The vector path takes a full vector of voxels that are contiguous in memory. The scalar path, which repairs
    ///         and counts, gets the full vector if one of its voxels changes to vacuum, or has a row value or an energy
    ///         that is negative or not finite. A row value of -0 also sends the vector to the scalar path. The two paths
    ///         give the same bits.
    ///     </para>
    /// </remarks>
    internal void SetState(
        int firstActive, int endActive, ReadOnlySpan<Mole[]?> rows, bool rowsByGasId,
        ReadOnlySpan<Joule64> internalEnergy, out CommitCounts counts)
    {
        counts = default;
        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        int gasCount = ColumnCount;
        GasChannel[] channels = chunk.ActiveGases;
        RowTable stackRows = default;
        Mole[][]? rentedRows = null;
        Span<Mole[]> columnRows = gasCount <= StackGasLimit
            ? stackRows
            : rentedRows = ArrayPool<Mole[]>.Shared.Rent(gasCount);

        JoulePerMoleKelvin[]? rentedHeatCapacities = null;
        Span<JoulePerMoleKelvin> heatCapacities = gasCount <= StackGasLimit
            ? stackalloc JoulePerMoleKelvin[StackGasLimit]
            : rentedHeatCapacities = ArrayPool<JoulePerMoleKelvin>.Shared.Rent(gasCount);

        for (int gas = 0; gas < gasCount; gas++)
        {
            int gasId = channels[gas].GasId;
            int key = rowsByGasId ? gasId : gas;
            Mole[]? row = (uint)key < (uint)rows.Length ? rows[key] : null;
            columnRows[gas] = row ?? ZeroRow(chunk.VoxelCount);
            heatCapacities[gas] = gasLaw.GetMolarHeatCapacityAtConstantVolume(gasId);
        }

        if (IsChecked && rowsByGasId)
            CheckRowsWithoutChannel(firstActive, endActive, rows);

        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices.AsSpan(0, chunk.ActiveAirCount);
        Kelvin[]? oldTemperatures = TracksBits
            ? CompareRowsAndKeepTemperatures(firstActive, endActive, columnRows[..gasCount])
            : null;

        // The active-air list is in ascending order, so in a chunk without solid or void voxels, positions are voxel
        // indices.
        bool full = activeAir.Length == chunk.VoxelCount;
        for (int gas = 0; gas < gasCount; gas++)
        {
            Mole[] row = columnRows[gas];
            Span<Mole> target = channels[gas].Moles;
            if (full)
            {
                row.AsSpan(firstActive, endActive - firstActive).CopyTo(target.Slice(firstActive));
                continue;
            }

            for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                target[voxelIndex] = row[voxelIndex];
            }
        }

        var targets = new StateTargets(
            columnRows[..gasCount],
            heatCapacities[..gasCount],
            internalEnergy,
            chunk.Temperature.AsSpan(),
            chunk.TotalHeatCapacity.AsSpan(),
            chunk.TotalPressure.AsSpan(),
            chunk.IsVacuum.AsSpan());

        PascalPerMoleKelvin[]? voxelCoefficients = _voxelPressurePerMoleKelvin;
        if (voxelCoefficients != null)
        {
            SetStateRange(
                in targets,
                activeAir,
                firstActive,
                endActive,
                full,
                new VoxelPressureCoefficient(voxelCoefficients),
                ref counts);
        }
        else
        {
            SetStateRange(
                in targets,
                activeAir,
                firstActive,
                endActive,
                full,
                new GridPressureCoefficient(gasLaw.PressurePerMoleKelvin),
                ref counts);
        }

        // The method returns rented tables only on the normal path. If an exception occurs, the garbage collector
        // collects the tables.
        if (rentedRows != null)
            ArrayPool<Mole[]>.Shared.Return(rentedRows, clearArray: true);

        if (rentedHeatCapacities != null)
            ArrayPool<JoulePerMoleKelvin>.Shared.Return(rentedHeatCapacities);

        if (oldTemperatures != null)
            CompareTemperatures(firstActive, endActive, oldTemperatures, counts.VoxelsVacuumed != 0);

        counts.VoxelsWritten = endActive - firstActive;
        Accumulate(in counts);
    }

    /// <summary>
    ///     Sets <see cref="BitsChanged" /> when a row value of the range has other bits than the channel value it
    ///     replaces, and copies the range's temperatures for <see cref="CompareTemperatures" />.
    /// </summary>
    /// <returns>A rented array that holds the temperature at each position of the range.</returns>
    /// <remarks>
    ///     <see cref="SetState" /> copies rows in bulk and stores temperatures one vector at a time, so it cannot
    ///     compare values when it stores them. It calls this method only when the writer monitors
    ///     <see cref="BitsChanged" />.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Kelvin[] CompareRowsAndKeepTemperatures(int firstActive, int endActive, ReadOnlySpan<Mole[]> columnRows)
    {
        AtmosChunk chunk = Chunk;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        GasChannel[] channels = chunk.ActiveGases;
        uint changedBits = 0;
        for (int gas = 0; gas < columnRows.Length; gas++)
        {
            Mole[] row = columnRows[gas];
            Mole[] channelMoles = channels[gas].Moles;
            for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                changedBits |= BitConverter.SingleToUInt32Bits(row[voxelIndex]) ^
                               BitConverter.SingleToUInt32Bits(channelMoles[voxelIndex]);
            }
        }

        NoteBitsChanged(changedBits);
        Kelvin[] temperatures = ArrayPool<Kelvin>.Shared.Rent(Math.Max(1, endActive - firstActive));
        for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
            temperatures[activeIndex - firstActive] = chunk.Temperature[activeAir[activeIndex]];

        return temperatures;
    }

    /// <summary>
    ///     Sets <see cref="BitsChanged" /> when a voxel of the range changed to vacuum or stored a temperature with
    ///     other bits than <paramref name="oldTemperatures" />, then returns the array to the pool.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CompareTemperatures(int firstActive, int endActive, Kelvin[] oldTemperatures, bool vacuumed)
    {
        AtmosChunk chunk = Chunk;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        uint changedBits = vacuumed ? 1u : 0u;
        for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
        {
            changedBits |= BitConverter.SingleToUInt32Bits(oldTemperatures[activeIndex - firstActive]) ^
                           BitConverter.SingleToUInt32Bits(chunk.Temperature[activeAir[activeIndex]]);
        }

        NoteBitsChanged(changedBits);
        ArrayPool<Kelvin>.Shared.Return(oldTemperatures);
    }

    /// <summary>
    ///     Returns the length of the run of voxel indices that increase by one, from position
    ///     <paramref name="activeIndex" /> of <paramref name="indices" />, and that stops before position
    ///     <paramref name="endActive" />. A run is contiguous in voxel memory, so a vector can load it.
    /// </summary>
    private static int ContiguousRunLength(ReadOnlySpan<ushort> indices, int activeIndex, int endActive)
    {
        int first = indices[activeIndex];
        int length = 1;
        while (activeIndex + length < endActive && indices[activeIndex + length] == first + length)
            length++;

        return length;
    }

    private void SetStateRange<TCoefficient>(
        scoped in StateTargets targets, ReadOnlySpan<ushort> activeAir, int firstActive, int endActive, bool full,
        TCoefficient pressureCoefficient, ref CommitCounts counts)
        where TCoefficient : struct, IVectorPressureCoefficient
    {
        bool vector = VectorizeSetState;
        for (int activeIndex = firstActive; activeIndex < endActive;)
        {
            int firstVoxel = activeAir[activeIndex];
            int length = full ? endActive - activeIndex : ContiguousRunLength(activeAir, activeIndex, endActive);
            int done = vector && length >= Vector<float>.Count
                ? SetStateRun(in targets, firstVoxel, length, pressureCoefficient, ref counts)
                : 0;

            for (int cell = done; cell < length; cell++)
                SetStateVoxel(in targets, (ushort)(firstVoxel + cell), pressureCoefficient, ref counts);

            activeIndex += length;
        }
    }

    /// <summary>
    ///     Does the scalar <see cref="SetState" /> of one voxel, for the voxels that <see cref="SetStateRun" /> does
    ///     not do.
    /// </summary>
    private void SetStateVoxel<TCoefficient>(
        scoped in StateTargets targets, ushort voxelIndex, TCoefficient pressureCoefficient, ref CommitCounts counts)
        where TCoefficient : struct, IPressureCoefficient
    {
        ReadOnlySpan<Mole[]> rows = targets.Rows;
        ReadOnlySpan<JoulePerMoleKelvin> molarHeatCapacities = targets.MolarHeatCapacities;
        Mole totalMoles = 0f;
        JoulePerKelvin heatCapacity = 0f;
        JoulePerKelvin64 preciseHeatCapacity = 0d;
        bool negative = false;
        for (int gas = 0; gas < rows.Length; gas++)
        {
            Mole moles = rows[gas][voxelIndex];
            if (moles <= 0f)
            {
                negative |= moles < 0f;
                continue;
            }

            JoulePerMoleKelvin molarHeatCapacity = molarHeatCapacities[gas];

            totalMoles += moles;
            heatCapacity += moles * molarHeatCapacity;
            preciseHeatCapacity += (Mole64)moles * molarHeatCapacity;
        }

        // The loop's test does not catch NaN and +∞, so they get to the sum and make it not finite.
        if (negative || !(totalMoles < float.PositiveInfinity))
            (totalMoles, heatCapacity, preciseHeatCapacity) = RepairRow(in targets, voxelIndex, ref counts);

        if (totalMoles <= 0f)
        {
            Chunk.SetVoxelToVacuum(voxelIndex);
            counts.VoxelsVacuumed++;
            return;
        }

        Joule64 internalEnergy = targets.Energy[voxelIndex];
        Kelvin temperature = internalEnergy >= 0d &&
                             internalEnergy < double.PositiveInfinity &&
                             preciseHeatCapacity > 0d &&
                             preciseHeatCapacity < double.PositiveInfinity
            ? (float)(internalEnergy / preciseHeatCapacity)
            : RepairEnergy(voxelIndex, internalEnergy, preciseHeatCapacity, targets.Temperature[voxelIndex], ref counts);

        temperature = Config.GetValidatedTemp(temperature);
        targets.Temperature[voxelIndex] = temperature;
        targets.HeatCapacity[voxelIndex] = heatCapacity;
        targets.IsVacuum[voxelIndex] = false;
        Pascal pressure = Config.CalculatePressure(totalMoles, temperature, pressureCoefficient.At(voxelIndex));
        if (!float.IsFinite(pressure))
            ReportPressure(voxelIndex, pressure);

        targets.Pressure[voxelIndex] = pressure;
    }

    /// <summary>
    ///     Does the <see cref="SetState" /> of the voxels <c>[firstVoxel, firstVoxel + count)</c>, one full vector at a
    ///     time, with the same bits as <see cref="SetStateVoxel" />.
    /// </summary>
    /// <param name="targets">The rows, the energy, and the chunk storage.</param>
    /// <param name="firstVoxel">The first voxel. The voxels are contiguous in voxel memory and all active air.</param>
    /// <param name="count">The number of voxels.</param>
    /// <param name="pressureCoefficient">The <c>R/V</c> of the voxels.</param>
    /// <param name="counts">The counts of the range call.</param>
    /// <returns>
    ///     The number of voxels that the method did, a multiple of the vector width that is not more than
    ///     <paramref name="count" />.
    /// </returns>
    /// <remarks>
    ///     If a lane of a vector needs the vacuum path or a repair, the full vector goes to
    ///     <see cref="SetStateVoxel" />. The method validates the temperature before it writes it, so the pressure is
    ///     <see cref="AtmosConfigSnapshot.CalculatePressure(float, float, float)" /> without its second validation.
    ///     That validation gives the same value.
    /// </remarks>
    private int SetStateRun<TCoefficient>(
        scoped in StateTargets targets, int firstVoxel, int count, TCoefficient pressureCoefficient,
        ref CommitCounts counts)
        where TCoefficient : struct, IVectorPressureCoefficient
    {
        ReadOnlySpan<Mole[]> rows = targets.Rows;
        ReadOnlySpan<JoulePerMoleKelvin> molarHeatCapacities = targets.MolarHeatCapacities;
        ref Joule64 energy = ref MemoryMarshal.GetReference(targets.Energy);
        int width = Vector<float>.Count;
        int halfWidth = Vector<double>.Count;
        Span<Kelvin> temperatures = targets.Temperature;
        Span<JoulePerKelvin> heatCapacities = targets.HeatCapacity;
        Span<Pascal> pressures = targets.Pressure;
        Span<bool> vacuum = targets.IsVacuum;
        bool isChecked = IsChecked;
        Vector<float> zero = Vector<float>.Zero;
        Vector<float> infinity = new Vector<float>(float.PositiveInfinity);
        Vector<double> infinityDouble = new Vector<double>(double.PositiveInfinity);
        Vector<uint> firstBadBits = new Vector<uint>(0x7F800000u);
        Vector<Kelvin> fallbackTemperature = new Vector<float>(Config.DefaultTemperatureFallback);
        Vector<PascalPerMoleKelvin> uniformPressurePerMoleKelvin = TCoefficient.IsUniform
            ? new Vector<float>(pressureCoefficient.At((ushort)firstVoxel))
            : default;

        int done = 0;
        for (; done + width <= count; done += width)
        {
            int voxel = firstVoxel + done;
            Vector<Mole> totalMoles = zero;
            Vector<JoulePerKelvin> heatCapacity = zero;
            Vector<JoulePerKelvin64> preciseLow = Vector<double>.Zero;
            Vector<JoulePerKelvin64> preciseHigh = Vector<double>.Zero;
            Vector<uint> largestBits = Vector<uint>.Zero;
            for (int gas = 0; gas < rows.Length; gas++)
            {
                // A lane with an amount that is not more than zero ignores the gas, as the scalar `continue` does. The
                // lane keeps NaN.
                Vector<Mole> moles = new Vector<float>(rows[gas], voxel);
                largestBits = Vector.Max(largestBits, Vector.AsVectorUInt32(moles));
                Vector<int> held = ~Vector.LessThanOrEqual(moles, zero);
                Vector.Widen(held, out Vector<long> heldLow, out Vector<long> heldHigh);
                Vector.Widen(moles, out Vector<Mole64> molesLow, out Vector<Mole64> molesHigh);
                JoulePerMoleKelvin molarHeatCapacity = molarHeatCapacities[gas];
                Vector<JoulePerMoleKelvin64> preciseMolarHeatCapacity = new Vector<double>((double)molarHeatCapacity);

                totalMoles = Vector.ConditionalSelect(held, totalMoles + moles, totalMoles);
                heatCapacity = Vector.ConditionalSelect(
                    held,
                    heatCapacity + moles * new Vector<float>(molarHeatCapacity),
                    heatCapacity);

                preciseLow = Vector.ConditionalSelect(heldLow, preciseLow + molesLow * preciseMolarHeatCapacity, preciseLow);
                preciseHigh = Vector.ConditionalSelect(heldHigh, preciseHigh + molesHigh * preciseMolarHeatCapacity, preciseHigh);
            }

            Vector<Joule64> internalLow = Vector.LoadUnsafe(ref energy, (nuint)voxel);
            Vector<Joule64> internalHigh = Vector.LoadUnsafe(ref energy, (nuint)(voxel + halfWidth));
            Vector<long> usableLow = Vector.GreaterThanOrEqual(internalLow, Vector<double>.Zero) &
                                     Vector.LessThan(internalLow, infinityDouble) &
                                     Vector.GreaterThan(preciseLow, Vector<double>.Zero);

            Vector<long> usableHigh = Vector.GreaterThanOrEqual(internalHigh, Vector<double>.Zero) &
                                      Vector.LessThan(internalHigh, infinityDouble) &
                                      Vector.GreaterThan(preciseHigh, Vector<double>.Zero);

            // As unsigned bits, +0 through the largest finite float are less than 0x7F800000. -0, negatives,
            // infinities, and NaN are equal to it or more than it, so a -0 also takes the scalar path, which keeps it.
            if (Vector.LessThanOrEqualAny(totalMoles, zero) ||
                Vector.GreaterThanOrEqualAny(largestBits, firstBadBits) ||
                !Vector.EqualsAll(usableLow & usableHigh, Vector<long>.AllBitsSet))
            {
                for (int lane = 0; lane < width; lane++)
                    SetStateVoxel(in targets, (ushort)(voxel + lane), pressureCoefficient, ref counts);

                continue;
            }

            Vector<Kelvin> temperature = Vector.Narrow(internalLow / preciseLow, internalHigh / preciseHigh);

            // GetValidatedTemp: a temperature that is not finite and positive becomes the fallback.
            Vector<int> validTemperature = Vector.GreaterThan(temperature, zero) & Vector.LessThan(temperature, infinity);
            temperature = Vector.ConditionalSelect(validTemperature, temperature, fallbackTemperature);

            Vector<PascalPerMoleKelvin> pressurePerMoleKelvin = TCoefficient.IsUniform
                ? uniformPressurePerMoleKelvin
                : pressureCoefficient.LoadVector(voxel);

            Vector<Pascal> pressure = totalMoles * temperature * pressurePerMoleKelvin;
            if (isChecked && !Vector.LessThanAll(pressure, infinity))
                ReportPressures(voxel, pressure);

            // The analyzer sees a span store as unannotated float. Each span is the chunk field of the same unit.
#pragma warning disable QNT002
            temperature.CopyTo(temperatures.Slice(voxel));
            heatCapacity.CopyTo(heatCapacities.Slice(voxel));
            pressure.CopyTo(pressures.Slice(voxel));
#pragma warning restore QNT002
            vacuum.Slice(voxel, width).Fill(false);
        }

        return done;
    }

    /// <summary>
    ///     Repairs the row values of a voxel that are negative or not finite, stores the voxel's channels again, and
    ///     adds its moles and heat capacities again.
    /// </summary>
    /// <returns>The sums, in column order, in the sequence of the scalar loop.</returns>
    /// <remarks>
    ///     -0 stays, uncounted. A negative value becomes 0 and counts the moles that creates. A value that is not
    ///     finite becomes 0. In checked mode, the two conditions throw. The rows are absolute quantities, so a negative
    ///     value cannot be a rounding error.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (Mole TotalMoles, JoulePerKelvin HeatCapacity, JoulePerKelvin64 PreciseHeatCapacity) RepairRow(
        scoped in StateTargets targets, ushort voxelIndex, ref CommitCounts counts)
    {
        GasChannel[] channels = Chunk.ActiveGases;
        ReadOnlySpan<Mole[]> rows = targets.Rows;
        Mole totalMoles = 0f;
        JoulePerKelvin heatCapacity = 0f;
        JoulePerKelvin64 preciseHeatCapacity = 0d;
        for (int gas = 0; gas < rows.Length; gas++)
        {
            Mole moles = rows[gas][voxelIndex];
            if (!float.IsFinite(moles))
            {
                counts.NonFiniteMoles++;
                if (IsChecked)
                    ThrowViolation(voxelIndex, gas, $"the row holds {moles} mol");

                moles = 0f;
            }
            else if (moles < 0f)
            {
                counts.NegativeMoles++;
                counts.MolesCreated -= moles;
                if (IsChecked)
                    ThrowViolation(voxelIndex, gas, $"the row holds {moles} mol");

                moles = 0f;
            }

            channels[gas].Moles[voxelIndex] = moles;
            if (moles <= 0f)
                continue;

            JoulePerMoleKelvin molarHeatCapacity = targets.MolarHeatCapacities[gas];
            totalMoles += moles;
            heatCapacity += moles * molarHeatCapacity;
            preciseHeatCapacity += (Mole64)moles * molarHeatCapacity;
        }

        return (totalMoles, heatCapacity, preciseHeatCapacity);
    }

    /// <summary>
    ///     Returns the temperature before validation, for a voxel with an internal energy that is negative or not
    ///     finite, or with a heat capacity that is not finite and positive.
    /// </summary>
    /// <remarks>
    ///     A negative energy, -∞ included, becomes 0 and counts as <see cref="CommitCounts.EnergyClamped" />, with the
    ///     energy that the stored temperature then holds above it. The temperature is then <c>U / C64</c> when both are
    ///     usable. Otherwise the voxel keeps its stored temperature and counts as
    ///     <see cref="CommitCounts.NonFiniteEnergy" />. Checked mode throws for the two conditions. The writer gets
    ///     <c>U</c> and not <c>E</c> and <c>K</c>, so it has no scale to tell rounding in <c>E − K</c> from a bug.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Kelvin RepairEnergy(
        ushort voxelIndex, Joule64 internalEnergy, JoulePerKelvin64 heatCapacity, Kelvin storedTemperature,
        ref CommitCounts counts)
    {
        Joule64 givenEnergy = internalEnergy;
        bool clamped = internalEnergy < 0d;
        if (clamped)
        {
            counts.EnergyClamped++;
            if (IsChecked)
                ThrowViolation(voxelIndex, -1, $"the internal energy is {internalEnergy} J");

            internalEnergy = 0d;
        }

        Kelvin temperature;
        if (heatCapacity > 0d && double.IsFinite(heatCapacity) && double.IsFinite(internalEnergy))
        {
            temperature = (float)(internalEnergy / heatCapacity);
        }
        else
        {
            counts.NonFiniteEnergy++;
            if (IsChecked)
            {
                ThrowViolation(voxelIndex, -1, $"the internal energy is {internalEnergy} J with C = {heatCapacity} J/K");
            }

            temperature = storedTemperature;
        }

        if (clamped && double.IsFinite(givenEnergy))
            counts.EnergyCreated += heatCapacity * Config.GetValidatedTemp(temperature) - givenEnergy;

        return temperature;
    }

    /// <summary>
    ///     Throws in checked mode for the first lane of a vector whose pressure is not finite.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReportPressures(int firstVoxel, Vector<Pascal> pressure)
    {
        for (int lane = 0; lane < Vector<float>.Count; lane++)
        {
            if (!float.IsFinite(pressure[lane]))
                ReportPressure((ushort)(firstVoxel + lane), pressure[lane]);
        }
    }

    /// <summary>
    ///     Throws in checked mode when a gas-ID row with no channel in the chunk holds a positive quantity in the
    ///     range. The commit does not read such a row, so the commit discards the gas.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckRowsWithoutChannel(int firstActive, int endActive, ReadOnlySpan<Mole[]?> rows)
    {
        ReadOnlySpan<ushort> activeAir = Chunk.ActiveAirIndices;
        for (int gasId = 0; gasId < rows.Length; gasId++)
        {
            Mole[]? row = rows[gasId];
            if (row == null)
                continue;

            int column = Chunk.FindGasChannel(gasId);
            if ((uint)column < (uint)ColumnCount)
                continue;

            for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                if (row[voxelIndex] > 0f)
                {
                    ThrowViolation(
                        voxelIndex,
                        -1,
                        $"the row of gas {gasId} holds {row[voxelIndex]} mol, but the chunk has no channel for it");
                }
            }
        }
    }

    /// <summary>
    ///     Returns a row of zeros at least <paramref name="voxelCount" /> long, for a key that has no row.
    /// </summary>
    /// <remarks>
    ///     Concurrent calls can each make a row. Each of these rows is correct, because no code writes to them.
    /// </remarks>
    private Mole[] ZeroRow(int voxelCount)
    {
        Mole[]? zeros = Volatile.Read(ref _zeroRow);
        if (zeros == null || zeros.Length < voxelCount)
        {
            zeros = new Mole[voxelCount];
            Volatile.Write(ref _zeroRow, zeros);
        }

        return zeros;
    }

    /// <summary>
    ///     Adds heat to the voxels at [<paramref name="firstActive" />, <paramref name="endActive" />) of the
    ///     active-air index, then refreshes their pressure.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">The end of the range, exclusive.</param>
    /// <param name="heatByVoxel">The heat of each voxel relative to its previous temperature, indexed by voxel.</param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     <para>
    ///         The loop ignores a voxel with zero heat. A voxel that is vacuum, or that has a cached heat capacity that is
    ///         not finite and positive, keeps its temperature and counts as discarded heat. Each other voxel gets <c>T =
    ///         T_old + (float)(ΔE / C)</c> with the cached <c>C</c> and T_old validated.
    ///     </para>
    ///     <para>
    ///         The pressure refresh takes each gas channel one time for each block of <see cref="PressureBlockSize" />
    ///         voxels, and not one time for each voxel. Each voxel adds its moles in channel order, from zero.
    ///     </para>
    /// </remarks>
    internal void ApplyHeat(
        int firstActive, int endActive, ReadOnlySpan<Joule64> heatByVoxel, out CommitCounts counts)
    {
        PascalPerMoleKelvin[]? voxelCoefficients = _voxelPressurePerMoleKelvin;
        if (voxelCoefficients != null)
        {
            ApplyHeatCore(firstActive, endActive, heatByVoxel, new VoxelPressureCoefficient(voxelCoefficients), out counts);
        }
        else
        {
            ApplyHeatCore(
                firstActive,
                endActive,
                heatByVoxel,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
    }

    private void ApplyHeatCore<TCoefficient>(
        int firstActive, int endActive, ReadOnlySpan<Joule64> heatByVoxel, TCoefficient pressureCoefficient,
        out CommitCounts counts)
        where TCoefficient : struct, IPressureCoefficient
    {
        counts = default;
        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        Span<Kelvin> temperatures = chunk.Temperature.AsSpan();
        ReadOnlySpan<JoulePerKelvin> heatCapacities = chunk.TotalHeatCapacity.AsSpan();
        Span<bool> isVacuum = chunk.IsVacuum.AsSpan();
        Span<Pascal> pressures = chunk.TotalPressure.AsSpan();
        int gasCount = ColumnCount;
        Kelvin fallbackTemperature = gasLaw.DefaultTemperatureFallback;
        Span<ushort> block = stackalloc ushort[PressureBlockSize];
        Span<Mole> blockMoles = stackalloc Mole[PressureBlockSize];
        int written = 0;
        int vacuumed = 0;
        int activeIndex = firstActive;
        while (activeIndex < endActive)
        {
            int count = 0;
            for (; activeIndex < endActive && count < block.Length; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                Joule64 heat = heatByVoxel[voxelIndex];
                if (heat == 0d)
                    continue;

                JoulePerKelvin heatCapacity = heatCapacities[voxelIndex];
                if (!float.IsFinite(heatCapacity) || heatCapacity <= 0f || isVacuum[voxelIndex])
                {
                    DropHeat(voxelIndex, heat, ref counts);
                    continue;
                }

                Kelvin storedTemperature = temperatures[voxelIndex];
                Kelvin oldTemperature = FloatMath.IsFinitePositive(storedTemperature)
                    ? storedTemperature
                    : fallbackTemperature;

                Kelvin temperature = oldTemperature + (Kelvin)(heat / heatCapacity);
                if (!(temperature > 0f && temperature < float.PositiveInfinity))
                    temperature = RepairTemperature(voxelIndex, oldTemperature, heatCapacity, heat, temperature, ref counts);

                temperatures[voxelIndex] = temperature;
                block[count++] = voxelIndex;
            }

            // The block is full before the range ends, so an empty block shows that the range is complete.
            if (count == 0)
                break;

            written += count;
            ReadOnlySpan<ushort> voxels = block[..count];
            Span<Mole> totals = blockMoles[..count];
            totals.Clear();
            SumChannelMoles(chunk.ActiveGases, gasCount, voxels, totals);
            for (int i = 0; i < totals.Length; i++)
            {
                ushort voxelIndex = voxels[i];
                if (totals[i] <= 0f)
                {
                    chunk.SetVoxelToVacuum(voxelIndex);
                    vacuumed++;
                    pressures[voxelIndex] = 0f;
                    continue;
                }

                isVacuum[voxelIndex] = false;
                Pascal pressure = gasLaw.CalculatePressure(totals[i], temperatures[voxelIndex], pressureCoefficient.At(voxelIndex));
                if (!float.IsFinite(pressure))
                    ReportPressure(voxelIndex, pressure);

                pressures[voxelIndex] = pressure;
            }
        }

        counts.VoxelsWritten = written;
        counts.VoxelsVacuumed = vacuumed;
        Accumulate(in counts);
    }

    /// <summary>
    ///     Clears one voxel to vacuum with <see cref="AtmosChunk.SetVoxelToVacuum" /> and counts it as written and as
    ///     changed to vacuum.
    /// </summary>
    /// <param name="voxelIndex">The flat voxel index, in the chunk.</param>
    /// <remarks>
    ///     The clear does not set <see cref="BitsChanged" />, so it does not wake a sleeping chunk. Workers can clear
    ///     different voxels of one writer at the same time. The clears count in one interlocked counter that
    ///     <see cref="Close" /> adds to the two totals. One locked add took approximately 25 cycles in a measurement,
    ///     and a stage that empties full chunks clears thousands of voxels in each run.
    /// </remarks>
    internal void ClearToVacuum(ushort voxelIndex)
    {
        Chunk.SetVoxelToVacuum(voxelIndex);
        Interlocked.Increment(ref _cleared);
    }

    /// <summary>
    ///     Stores one occupied volume of an air voxel, then applies the gas rule of <paramref name="mode" /> to the
    ///     voxel's gas.
    /// </summary>
    /// <param name="voxelIndex">The flat index of an air voxel, in a grid chunk.</param>
    /// <param name="field">The occupied volume field to store.</param>
    /// <param name="occupiedVolume">A finite volume, in m³, before <see cref="AtmosChunk.ClampOccupiedVolume" />.</param>
    /// <param name="mode"><see cref="GasVolumeMode.Compress" /> or <see cref="GasVolumeMode.Delete" />.</param>
    /// <returns>The stored occupied volume.</returns>
    /// <remarks>
    ///     <para>
    ///         Let <c>V_old</c> and <c>V_new</c> be the voxel's gas volume before and after the store. Compress keeps the
    ///         moles and stores <see cref="GasPhysics.TemperatureAfterVolumeChange" />. Delete with <c>V_new &lt;
    ///         V_old</c> removes <see cref="GasPhysics.MolesLeavingVolume" /> of each channel with the arithmetic of
    ///         <see cref="ApplyVoxel" /> and zero energy, so the temperature keeps its bits. Delete with a growth keeps the
    ///         moles and the temperature. Each mode then stores <c>P = Σn · T · R/V_new</c>. A vacuum voxel only stores
    ///         the field.
    ///     </para>
    ///     <para>
    ///         The writer reads the chunk's gate again after the store, so the later calls of the writer use the
    ///         per-voxel coefficient exactly while the chunk has occupied volume. A changed field sets
    ///         <see cref="BitsChanged" />, so the close of the writer wakes a sleeping chunk. It also counts the voxel
    ///         one time in <see cref="CommitCounts.VoxelsWritten" />, so the close advances the chunk's revision.
    ///     </para>
    ///     <para>
    ///         Another call on the same commit must not run at the same time. The store can allocate the chunk's gas
    ///         volume arrays and switches the coefficient array that the range loops read.
    ///     </para>
    /// </remarks>
    internal CubicMetre ChangeVolume(
        ushort voxelIndex, OccupiedVolumeField field, CubicMetre occupiedVolume, GasVolumeMode mode)
    {
        Debug.Assert(CellVolumes == null);
        Debug.Assert(mode is GasVolumeMode.Compress or GasVolumeMode.Delete);
        AtmosChunk chunk = Chunk;
        CubicMetre applied = chunk.ClampOccupiedVolume(voxelIndex, field, occupiedVolume);
        CubicMetre oldGasVolume = chunk.GetGasVolume(voxelIndex);
        bool changed = field == OccupiedVolumeField.Host
            ? chunk.SetHostOccupiedVolume(voxelIndex, applied)
            : chunk.SetStageOccupiedVolume(voxelIndex, applied);

        if (!changed)
            return applied;

        _voxelPressurePerMoleKelvin = chunk.HasOccupiedVolume ? chunk.PressurePerMoleKelvin : null;
        NoteBitsChanged(1);
        CubicMetre newGasVolume = chunk.GetGasVolume(voxelIndex);
        if (!chunk.IsVacuum[voxelIndex] &&
            BitConverter.SingleToInt32Bits(oldGasVolume) != BitConverter.SingleToInt32Bits(newGasVolume))
        {
            // ApplyVoxel counts the voxel itself.
            if (mode == GasVolumeMode.Delete &&
                newGasVolume < oldGasVolume &&
                RemoveLeavingMoles(voxelIndex, oldGasVolume, newGasVolume))
            {
                return applied;
            }

            StoreVolumeChange(voxelIndex, mode == GasVolumeMode.Compress, oldGasVolume, newGasVolume);
        }

        Interlocked.Increment(ref _totals.VoxelsWritten);
        return applied;
    }

    // Returns false when no channel loses a representable amount. ApplyVoxel then ignores the voxel, so the caller
    // stores the pressure for the new volume.
    private bool RemoveLeavingMoles(ushort voxelIndex, CubicMetre oldGasVolume, CubicMetre newGasVolume)
    {
        int columns = ColumnCount;
        Span<Mole> deltas = columns <= StackGasLimit ? stackalloc Mole[columns] : new Mole[columns];
        GasChannel[] channels = Chunk.ActiveGases;
        bool any = false;
        for (int column = 0; column < columns; column++)
        {
            Mole leaving = GasPhysics.MolesLeavingVolume(channels[column].Moles[voxelIndex], oldGasVolume, newGasVolume);
            deltas[column] = -leaving;
            any |= leaving != 0f;
        }

        if (!any)
            return false;

        ApplyVoxel(voxelIndex, deltas, 0d, out _);
        return true;
    }

    private void StoreVolumeChange(ushort voxelIndex, bool compress, CubicMetre oldGasVolume, CubicMetre newGasVolume)
    {
        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        GasChannel[] channels = chunk.ActiveGases;
        Mole totalMoles = 0f;
        for (int column = 0; column < chunk.ActiveGasCount; column++)
            totalMoles += channels[column].Moles[voxelIndex];

        if (!(totalMoles > 0f))
            return;

        Kelvin storedTemperature = chunk.Temperature[voxelIndex];
        Kelvin temperature = FloatMath.IsFinitePositive(storedTemperature)
            ? storedTemperature
            : gasLaw.DefaultTemperatureFallback;

        if (compress)
        {
            temperature = GasPhysics.TemperatureAfterVolumeChange(
                temperature,
                totalMoles,
                chunk.TotalHeatCapacity[voxelIndex],
                oldGasVolume,
                newGasVolume);
        }

        chunk.Temperature[voxelIndex] = temperature;
        PascalPerMoleKelvin coefficient = _voxelPressurePerMoleKelvin?[voxelIndex] ?? gasLaw.PressurePerMoleKelvin;
        Pascal pressure = gasLaw.CalculatePressure(totalMoles, temperature, coefficient);
        if (!float.IsFinite(pressure))
            ReportPressure(voxelIndex, pressure);

        chunk.TotalPressure[voxelIndex] = pressure;
    }

    /// <summary>
    ///     Commits the nets of a transfer batch to a list of voxels: mole nets in double for the voxels that move gas,
    ///     heat on the cached heat capacity for the voxels that only conduct.
    /// </summary>
    /// <param name="voxels">The voxels. No voxel occurs more than one time, and the order is not specified.</param>
    /// <param name="movesGas">
    ///     For each voxel, <see langword="true" /> if a record moved gas into it or out of it.
    /// </param>
    /// <param name="deltas">The mole net of each voxel and column, at <c>slot · stride + column</c>.</param>
    /// <param name="stride">
    ///     The distance between two voxels in <paramref name="deltas" />, at least <see cref="ColumnCount" />.
    /// </param>
    /// <param name="energy">
    ///     For a voxel that moves gas, the energy relative to its previous temperature. For a voxel that only conducts,
    ///     the heat.
    /// </param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     <para>
    ///         For a voxel that moves gas, in this order: the loop ignores the voxel if all of its nets and its energy are
    ///         zero. Each column with a net <c>Δ ≠ 0</c> stores <c>(float)(n + Δ)</c>, added in double. A column with <c>Δ
    ///         = 0</c> keeps its bits, -0 included. The loop repairs a stored value that is negative or not finite to 0 and
    ///         counts it. It changes -0 to +0 and does not count it. Then the loop adds <c>Σn</c> and <c>C</c> for each
    ///         column with <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />. The voxel then gets the
    ///         temperature, pressure, and vacuum rules of <see cref="Apply" />.
    ///     </para>
    ///     <para>
    ///         A voxel that only conducts gets the arithmetic of <see cref="ApplyHeat" /> for one voxel: the loop ignores
    ///         zero heat, and the cached heat capacity sets the temperature.
    ///     </para>
    ///     <para>
    ///         The double sum prevents two rounding steps for a credit and a debit of the same voxel. This is the
    ///         arithmetic that a transfer batch uses to commit its records.
    ///     </para>
    /// </remarks>
    internal void CommitTransfers(
        ReadOnlySpan<ushort> voxels, ReadOnlySpan<bool> movesGas, ReadOnlySpan<Mole64> deltas, int stride,
        ReadOnlySpan<Joule64> energy, out CommitCounts counts)
    {
        CommitTransfersAs<RowsInOrder>(default, voxels, movesGas, deltas, stride, energy, out counts);
    }

    /// <summary>
    ///     Commits the nets of a transfer batch as <see cref="CommitTransfers" /> does, for the rows that
    ///     <paramref name="rows" /> lists.
    /// </summary>
    /// <param name="rows">The rows to commit, in this order. Each row is for a different voxel of this chunk.</param>
    /// <param name="voxels">The voxel of each row.</param>
    /// <param name="movesGas">
    ///     For each row, <see langword="true" /> if a record moved gas into its voxel or out of it.
    /// </param>
    /// <param name="deltas">The mole net of each row and column, at <c>row · stride + column</c>.</param>
    /// <param name="stride">
    ///     The distance between two rows in <paramref name="deltas" />, at least <see cref="ColumnCount" />.
    /// </param>
    /// <param name="energy">The energy or heat of each row.</param>
    /// <param name="counts">Receives the counts of this call.</param>
    /// <remarks>
    ///     The tables can hold rows of other chunks, which this call does not read.
    /// </remarks>
    internal void CommitTransferRows(
        ReadOnlySpan<int> rows, ReadOnlySpan<ushort> voxels, ReadOnlySpan<bool> movesGas, ReadOnlySpan<Mole64> deltas,
        int stride, ReadOnlySpan<Joule64> energy, out CommitCounts counts)
    {
        CommitTransfersAs<RowsListed>(rows, voxels, movesGas, deltas, stride, energy, out counts);
    }

    private void CommitTransfersAs<TRows>(
        ReadOnlySpan<int> rows, ReadOnlySpan<ushort> voxels, ReadOnlySpan<bool> movesGas, ReadOnlySpan<Mole64> deltas,
        int stride, ReadOnlySpan<Joule64> energy, out CommitCounts counts)
        where TRows : struct, ITransferRows
    {
        CubicMetre[]? cellVolumes = CellVolumes;
        PascalPerMoleKelvin[]? voxelCoefficients = _voxelPressurePerMoleKelvin;
        if (cellVolumes != null)
        {
            CommitTransfersCore<CellPressureCoefficient, ChangesUntracked, TRows>(
                rows,
                voxels,
                movesGas,
                deltas,
                stride,
                energy,
                new CellPressureCoefficient(cellVolumes),
                out counts);
        }
        else if (voxelCoefficients != null && TracksBits)
        {
            CommitTransfersCore<VoxelPressureCoefficient, ChangesTracked, TRows>(
                rows,
                voxels,
                movesGas,
                deltas,
                stride,
                energy,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (voxelCoefficients != null)
        {
            CommitTransfersCore<VoxelPressureCoefficient, ChangesUntracked, TRows>(
                rows,
                voxels,
                movesGas,
                deltas,
                stride,
                energy,
                new VoxelPressureCoefficient(voxelCoefficients),
                out counts);
        }
        else if (TracksBits)
        {
            CommitTransfersCore<GridPressureCoefficient, ChangesTracked, TRows>(
                rows,
                voxels,
                movesGas,
                deltas,
                stride,
                energy,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
        else
        {
            CommitTransfersCore<GridPressureCoefficient, ChangesUntracked, TRows>(
                rows,
                voxels,
                movesGas,
                deltas,
                stride,
                energy,
                new GridPressureCoefficient(Config.PressurePerMoleKelvin),
                out counts);
        }
    }

    private void CommitTransfersCore<TCoefficient, TTracking, TRows>(
        ReadOnlySpan<int> rows, ReadOnlySpan<ushort> voxels, ReadOnlySpan<bool> movesGas, ReadOnlySpan<Mole64> deltas,
        int stride, ReadOnlySpan<Joule64> energy, TCoefficient pressureCoefficient, out CommitCounts counts)
        where TCoefficient : struct, IPressureCoefficient
        where TTracking : struct, IChangeTracking
        where TRows : struct, ITransferRows
    {
        counts = default;
        AtmosChunk chunk = Chunk;
        AtmosConfigSnapshot gasLaw = Config;
        int gasCount = ColumnCount;
        GasChannel[] channels = chunk.ActiveGases;
        Span<Kelvin> temperatures = chunk.Temperature.AsSpan();
        Span<JoulePerKelvin> heatCapacityCache = chunk.TotalHeatCapacity.AsSpan();
        Span<Pascal> pressures = chunk.TotalPressure.AsSpan();
        Span<bool> isVacuum = chunk.IsVacuum.AsSpan();
        Kelvin fallbackTemperature = gasLaw.DefaultTemperatureFallback;
        JoulePerMoleKelvin[]? rented = null;
        Span<JoulePerMoleKelvin> heatCapacities = gasCount <= StackGasLimit
            ? stackalloc JoulePerMoleKelvin[StackGasLimit]
            : rented = ArrayPool<JoulePerMoleKelvin>.Shared.Rent(gasCount);

        heatCapacities = heatCapacities[..gasCount];
        for (int gas = 0; gas < gasCount; gas++)
            heatCapacities[gas] = gasLaw.GetMolarHeatCapacityAtConstantVolume(channels[gas].GasId);

        int written = 0;
        int vacuumed = 0;
        uint changedBits = 0;
        int rowCount = TRows.Listed ? rows.Length : voxels.Length;
        for (int item = 0; item < rowCount; item++)
        {
            int slot = TRows.Listed ? rows[item] : item;
            ushort voxelIndex = voxels[slot];
            Joule64 energyDelta = energy[slot];
            Mole totalMoles = 0f;
            JoulePerKelvin totalHeatCapacity;
            Kelvin storedTemperature = temperatures[voxelIndex];
            Kelvin oldTemperature = FloatMath.IsFinitePositive(storedTemperature)
                ? storedTemperature
                : fallbackTemperature;

            if (movesGas[slot])
            {
                ReadOnlySpan<Mole64> voxelDeltas = deltas.Slice(slot * stride, gasCount);
                bool anyChange = energyDelta != 0d;
                foreach (Mole64 delta in voxelDeltas)
                    anyChange |= delta != 0d;

                if (!anyChange)
                    continue;

                written++;
                totalHeatCapacity = 0f;
                uint largestBits = 0;
                for (int gas = 0; gas < gasCount; gas++)
                {
                    Mole[] channelMoles = channels[gas].Moles;
                    Mole moles = channelMoles[voxelIndex];
                    Mole64 delta = voxelDeltas[gas];
                    if (delta != 0d)
                    {
                        Mole oldMoles = moles;
                        moles = (Mole)(oldMoles + delta);
                        channelMoles[voxelIndex] = moles;
                        largestBits = Math.Max(largestBits, BitConverter.SingleToUInt32Bits(moles));
                        if (TTracking.Enabled)
                            changedBits |= BitConverter.SingleToUInt32Bits(oldMoles) ^ BitConverter.SingleToUInt32Bits(moles);
                    }

                    totalMoles += moles;
                    totalHeatCapacity = GasPhysics.AddHeatCapacity(totalHeatCapacity, moles, heatCapacities[gas]);
                }

                // The unsigned bit test of Apply. Here the test also sends -0 to the repair, because only a negative
                // sum that rounds to zero gives -0, and the repair stores +0 for it.
                if (largestBits >= 0x7F800000u)
                {
                    (totalMoles, totalHeatCapacity) = RepairTransferMoles(voxelIndex, voxelDeltas, heatCapacities, ref counts);
                }

                if (totalMoles <= 0f)
                {
                    chunk.SetVoxelToVacuum(voxelIndex);
                    vacuumed++;
                    if (TTracking.Enabled)
                        changedBits = 1;

                    continue;
                }

                heatCapacityCache[voxelIndex] = totalHeatCapacity;
            }
            else
            {
                if (energyDelta == 0d)
                    continue;

                totalHeatCapacity = heatCapacityCache[voxelIndex];
                if (!float.IsFinite(totalHeatCapacity) || totalHeatCapacity <= 0f || isVacuum[voxelIndex])
                {
                    DropHeat(voxelIndex, energyDelta, ref counts);
                    continue;
                }

                // The order of ApplyHeat: the loop stores the temperature before it adds the moles, also for a voxel
                // that has no gas.
                written++;
                Kelvin heated = oldTemperature + (Kelvin)(energyDelta / totalHeatCapacity);
                if (!(heated > 0f && heated < float.PositiveInfinity))
                {
                    heated = RepairTemperature(voxelIndex, oldTemperature, totalHeatCapacity, energyDelta, heated, ref counts);
                }

                temperatures[voxelIndex] = heated;
                for (int gas = 0; gas < gasCount; gas++)
                    totalMoles += channels[gas].Moles[voxelIndex];

                if (totalMoles <= 0f)
                {
                    chunk.SetVoxelToVacuum(voxelIndex);
                    vacuumed++;
                    continue;
                }

                isVacuum[voxelIndex] = false;
                Pascal heatedPressure = gasLaw.CalculatePressure(totalMoles, heated, pressureCoefficient.At(voxelIndex));
                if (!float.IsFinite(heatedPressure))
                    ReportPressure(voxelIndex, heatedPressure);

                pressures[voxelIndex] = heatedPressure;
                continue;
            }

            Kelvin temperature = oldTemperature;
            if (totalHeatCapacity > 0f)
            {
                temperature = oldTemperature + (Kelvin)(energyDelta / totalHeatCapacity);
                if (!(temperature > 0f && temperature < float.PositiveInfinity))
                {
                    temperature = RepairTemperature(
                        voxelIndex,
                        oldTemperature,
                        totalHeatCapacity,
                        energyDelta,
                        temperature,
                        ref counts);
                }
            }
            else if (energyDelta != 0d)
            {
                DropHeat(voxelIndex, energyDelta, ref counts);
            }

            temperatures[voxelIndex] = temperature;
            if (TTracking.Enabled)
                changedBits |= BitConverter.SingleToUInt32Bits(storedTemperature) ^ BitConverter.SingleToUInt32Bits(temperature);

            isVacuum[voxelIndex] = false;
            Pascal pressure = gasLaw.CalculatePressure(totalMoles, temperature, pressureCoefficient.At(voxelIndex));
            if (!float.IsFinite(pressure))
                ReportPressure(voxelIndex, pressure);

            pressures[voxelIndex] = pressure;
        }

        // The method returns a rented table only on the normal path. If an exception occurs, the garbage collector
        // collects the table.
        if (rented != null)
            ArrayPool<JoulePerMoleKelvin>.Shared.Return(rented);

        if (TTracking.Enabled)
            NoteBitsChanged(changedBits);

        counts.VoxelsWritten = written;
        counts.VoxelsVacuumed = vacuumed;
        Accumulate(in counts);
    }

    /// <summary>
    ///     Repairs the changed channels of a transfer voxel that hold a negative, -0, or non-finite value, then adds
    ///     the voxel's moles and heat capacity again.
    /// </summary>
    /// <returns>The sums, in column order, in the sequence of the loop of <see cref="CommitTransfers" />.</returns>
    /// <remarks>
    ///     The repair changes -0 to +0 and does not count it. For other values, the counts and the checked-mode bound
    ///     are those of <see cref="RepairMoles" />. The repair does not change a column with a zero net, and that
    ///     column keeps its bits.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (Mole TotalMoles, JoulePerKelvin TotalHeatCapacity) RepairTransferMoles(
        ushort voxelIndex, ReadOnlySpan<Mole64> deltas, ReadOnlySpan<JoulePerMoleKelvin> heatCapacities,
        ref CommitCounts counts)
    {
        GasChannel[] channels = Chunk.ActiveGases;
        Mole totalMoles = 0f;
        JoulePerKelvin totalHeatCapacity = 0f;
        for (int gas = 0; gas < deltas.Length; gas++)
        {
            Mole[] channelMoles = channels[gas].Moles;
            Mole moles = channelMoles[voxelIndex];
            Mole64 delta = deltas[gas];
            if (delta != 0d && BitConverter.SingleToUInt32Bits(moles) >= 0x7F800000u)
            {
                if (!float.IsFinite(moles))
                {
                    counts.NonFiniteMoles++;
                    if (IsChecked)
                        ThrowViolation(voxelIndex, gas, $"n + Δn is {moles} (Δn = {delta})");
                }
                else if (moles < 0f)
                {
                    counts.NegativeMoles++;
                    counts.MolesCreated -= moles;
                    Mole64 oldMoles = moles - delta;
                    if (IsChecked && moles < -RelativeTolerance * Math.Max(oldMoles, Math.Abs(delta)))
                        ThrowViolation(voxelIndex, gas, $"n + Δn is {moles} mol (Δn = {delta})");
                }

                moles = 0f;
                channelMoles[voxelIndex] = moles;
            }

            totalMoles += moles;
            totalHeatCapacity = GasPhysics.AddHeatCapacity(totalHeatCapacity, moles, heatCapacities[gas]);
        }

        return (totalMoles, totalHeatCapacity);
    }

    /// <summary>
    ///     Adds the moles of all gas channels to the total of each voxel in <paramref name="voxels" />.
    /// </summary>
    /// <remarks>
    ///     The loop takes four channels in each pass, so it loads and stores each total one time for each four gases.
    ///     Each total adds the channels one at a time in channel order, so it rounds as a loop on single channels does.
    /// </remarks>
    private static void SumChannelMoles(
        GasChannel[] channels, int gasCount, ReadOnlySpan<ushort> voxels, Span<Mole> totals)
    {
        int gas = 0;
        for (; gas + 4 <= gasCount; gas += 4)
        {
            AddMoles(
                channels[gas].Moles,
                channels[gas + 1].Moles,
                channels[gas + 2].Moles,
                channels[gas + 3].Moles,
                voxels,
                totals);
        }

        for (; gas < gasCount; gas++)
        {
            ReadOnlySpan<Mole> moles = channels[gas].Moles;
            for (int i = 0; i < voxels.Length; i++)
                totals[i] += moles[voxels[i]];
        }
    }

    private static void AddMoles(
        ReadOnlySpan<Mole> first, ReadOnlySpan<Mole> second, ReadOnlySpan<Mole> third, ReadOnlySpan<Mole> fourth,
        ReadOnlySpan<ushort> voxels, Span<Mole> totals)
    {
        for (int i = 0; i < voxels.Length; i++)
        {
            int voxel = voxels[i];
            totals[i] = totals[i] + first[voxel] + second[voxel] + third[voxel] + fourth[voxel];
        }
    }

    /// <summary>
    ///     Repairs the channels of a voxel that hold a negative or non-finite <c>n + Δn</c>, then sums the voxel's
    ///     moles and heat capacity again.
    /// </summary>
    /// <param name="voxelIndex">The voxel.</param>
    /// <param name="deltas">The voxel's deltas, one per column.</param>
    /// <param name="heatCapacities">The molar heat capacity of each column.</param>
    /// <param name="counts">The counts of the range call.</param>
    /// <returns>The sums, in column order, as the gas loop forms them.</returns>
    /// <remarks>
    ///     <para>
    ///         -0 stays, uncounted. A negative value becomes 0 and counts the moles that creates. A value that is not
    ///         finite becomes 0. The sums start again from zero in column order. Thus they have the bits that the gas loop
    ///         gives when it repairs each value before it adds it.
    ///     </para>
    ///     <para>
    ///         In checked mode, a value that is not finite throws, and so does a negative value below <c>-ε · max(n,
    ///         |Δn|)</c>. At that point, the previous quantity <c>n</c> is not available, so the check uses <c>(n + Δn) −
    ///         Δn</c> in double. That value is sufficiently accurate for a tolerance.
    ///     </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private (Mole TotalMoles, JoulePerKelvin TotalHeatCapacity) RepairMoles(
        ushort voxelIndex, ReadOnlySpan<Mole> deltas, ReadOnlySpan<JoulePerMoleKelvin> heatCapacities,
        ref CommitCounts counts)
    {
        GasChannel[] channels = Chunk.ActiveGases;
        Mole totalMoles = 0f;
        JoulePerKelvin totalHeatCapacity = 0f;
        for (int gas = 0; gas < deltas.Length; gas++)
        {
            Mole[] channelMoles = channels[gas].Moles;
            Mole moles = channelMoles[voxelIndex];
            if (!float.IsFinite(moles))
            {
                counts.NonFiniteMoles++;
                if (IsChecked)
                    ThrowViolation(voxelIndex, gas, $"n + Δn is {moles} (Δn = {deltas[gas]})");

                moles = 0f;
            }
            else if (moles < 0f)
            {
                counts.NegativeMoles++;
                counts.MolesCreated -= moles;
                Mole64 oldMoles = (Mole64)moles - deltas[gas];
                if (IsChecked && moles < -RelativeTolerance * Math.Max(oldMoles, Math.Abs(deltas[gas])))
                    ThrowViolation(voxelIndex, gas, $"n + Δn is {moles} mol (Δn = {deltas[gas]})");

                moles = 0f;
            }

            channelMoles[voxelIndex] = moles;
            totalMoles += moles;
            totalHeatCapacity += moles * heatCapacities[gas];
        }

        return (totalMoles, totalHeatCapacity);
    }

    /// <summary>
    ///     Returns the stored temperature for a voxel with a <c>T_old + ΔE / C</c> of 0 K or less, or a value that is
    ///     not finite.
    /// </summary>
    /// <remarks>
    ///     A result that is not finite keeps <paramref name="oldTemperature" />. A result of 0 K or less stores the
    ///     fallback temperature and counts the energy that creates, <c>C · T_fallback − (C · T_old + ΔE)</c>. In
    ///     checked mode, a result that is not finite throws, and so does a deficit below 0 K of more than <c>ε · (C ·
    ///     T_old + |ΔE|)</c>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Kelvin RepairTemperature(
        ushort voxelIndex, Kelvin oldTemperature, JoulePerKelvin heatCapacity, Joule64 heat, Kelvin result,
        ref CommitCounts counts)
    {
        if (!float.IsFinite(result))
        {
            counts.NonFiniteEnergy++;
            if (IsChecked)
                ThrowViolation(voxelIndex, -1, $"T_old + ΔE / C is {result} (ΔE = {heat} J, C = {heatCapacity} J/K)");

            return oldTemperature;
        }

        Kelvin fallbackTemperature = Config.DefaultTemperatureFallback;
        Joule64 oldEnergy = (JoulePerKelvin64)heatCapacity * oldTemperature;
        Joule64 deficit = -(oldEnergy + heat);
        counts.EnergyClamped++;
        counts.EnergyCreated += (JoulePerKelvin64)heatCapacity * fallbackTemperature + deficit;
        if (IsChecked && deficit > RelativeTolerance * (oldEnergy + Math.Abs(heat)))
        {
            ThrowViolation(voxelIndex, -1, $"ΔE = {heat} J takes the gas {deficit} J below 0 K (C = {heatCapacity} J/K)");
        }

        return fallbackTemperature;
    }

    /// <summary>
    ///     Counts heat sent to a voxel that cannot hold it: vacuum, or no positive heat capacity. Checked mode throws.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DropHeat(ushort voxelIndex, Joule64 heat, ref CommitCounts counts)
    {
        counts.HeatDropped++;
        if (IsChecked)
            ThrowViolation(voxelIndex, -1, $"{heat} J of heat goes to a voxel without heat capacity");
    }

    /// <summary>
    ///     Throws in checked mode for a pressure that is not finite. If not in checked mode, the method stores the
    ///     pressure as it is.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReportPressure(ushort voxelIndex, Pascal pressure)
    {
        if (IsChecked)
            ThrowViolation(voxelIndex, -1, $"the pressure is {pressure} Pa");
    }

    [DoesNotReturn]
    private void ThrowViolation(ushort voxelIndex, int column, string detail)
    {
        string gas = column < 0 ? "" : $", gas {Chunk.ActiveGases[column].GasId}";
        throw new InvalidOperationException(
            $"Checked commit: stage '{StageName}' wrote chunk {Chunk.GridPosition}, voxel {voxelIndex}{gas}: " +
            $"{detail}.");
    }

    private void Accumulate(in CommitCounts counts)
    {
        CommitCounts.AddInterlocked(ref _totals, in counts);
    }

    /// <summary>
    ///     Sets <see cref="BitsChanged" /> when <paramref name="changedBits" /> is not zero.
    /// </summary>
    /// <remarks>
    ///     The flag only goes from 0 to 1 while the writer is open, so concurrent range calls can use a plain store and
    ///     no interlocked operation.
    /// </remarks>
    private void NoteBitsChanged(uint changedBits)
    {
        if (changedBits != 0 && _bitsChanged == 0)
            Volatile.Write(ref _bitsChanged, 1);
    }
}

/// <summary>
///     Tells a commit loop at compile time if it monitors <see cref="ChunkCommit.BitsChanged" />. The loop compares
///     values only if the chunk was asleep or had a sleep request when the writer opened.
/// </summary>
internal interface IChangeTracking
{
    static abstract bool Enabled { get; }
}

internal readonly struct ChangesTracked : IChangeTracking
{
    public static bool Enabled => true;
}

internal readonly struct ChangesUntracked : IChangeTracking
{
    public static bool Enabled => false;
}

/// <summary>
///     Says how a transfer commit finds its rows: each index in turn, or from a list.
/// </summary>
internal interface ITransferRows
{
    static abstract bool Listed { get; }
}

internal readonly struct RowsInOrder : ITransferRows
{
    public static bool Listed => false;
}

internal readonly struct RowsListed : ITransferRows
{
    public static bool Listed => true;
}

/// <summary>
///     Gives the <c>R/V</c> of a voxel for the pressure a commit stores.
/// </summary>
internal interface IPressureCoefficient
{
    PascalPerMoleKelvin At(ushort voxelIndex);
}

/// <summary>
///     The configured <c>R/V</c> of a grid voxel in a chunk without occupied volume, the same for all voxels.
/// </summary>
internal readonly struct GridPressureCoefficient(PascalPerMoleKelvin pressurePerMoleKelvin) : IVectorPressureCoefficient
{
    public static bool IsUniform => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PascalPerMoleKelvin At(ushort voxelIndex)
    {
        return pressurePerMoleKelvin;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector<PascalPerMoleKelvin> LoadVector(int firstVoxel)
    {
        return new Vector<float>(pressurePerMoleKelvin);
    }
}

/// <summary>
///     Gives the <c>R/V</c> of a run of voxels that are contiguous in voxel memory, for the vector loop of
///     <see cref="ChunkCommit.SetState" />.
/// </summary>
internal interface IVectorPressureCoefficient : IPressureCoefficient
{
    /// <summary>
    ///     <see langword="true" /> if all voxels have the same <c>R/V</c>, so the loop broadcasts it one time.
    /// </summary>
    static abstract bool IsUniform { get; }

    /// <summary>
    ///     Loads the <c>R/V</c> of the voxels from <paramref name="firstVoxel" />, one lane per voxel.
    /// </summary>
    Vector<PascalPerMoleKelvin> LoadVector(int firstVoxel);
}

/// <summary>
///     The <c>R/V_i</c> of each grid voxel, from the gas volume of the voxel in
///     <see cref="AtmosChunk.PressurePerMoleKelvin" />.
/// </summary>
internal readonly struct VoxelPressureCoefficient(PascalPerMoleKelvin[] pressurePerMoleKelvin)
    : IVectorPressureCoefficient
{
    public static bool IsUniform => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PascalPerMoleKelvin At(ushort voxelIndex)
    {
        return pressurePerMoleKelvin[voxelIndex];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector<PascalPerMoleKelvin> LoadVector(int firstVoxel)
    {
        return new Vector<float>(pressurePerMoleKelvin, firstVoxel);
    }
}

/// <summary>
///     The <c>R / V</c> of a mixture page cell, from the cell's own volume.
/// </summary>
internal readonly struct CellPressureCoefficient(CubicMetre[] cellVolumes) : IPressureCoefficient
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PascalPerMoleKelvin At(ushort voxelIndex)
    {
        return AtmosPhysicalConstants.MolarGasConstant / cellVolumes[voxelIndex];
    }
}

/// <summary>
///     The rows, energy, and chunk storage that one <see cref="ChunkCommit.SetState" /> call reads and writes. The call
///     gets them one time.
/// </summary>
internal readonly ref struct StateTargets(
    ReadOnlySpan<Mole[]> rows,
    ReadOnlySpan<JoulePerMoleKelvin> molarHeatCapacities,
    ReadOnlySpan<Joule64> energy,
    Span<Kelvin> temperature,
    Span<JoulePerKelvin> heatCapacity,
    Span<Pascal> pressure,
    Span<bool> isVacuum)
{
    /// <summary>
    ///     The row of each column, with a row of zeros for a column that has none.
    /// </summary>
    public ReadOnlySpan<Mole[]> Rows { get; } = rows;

    public ReadOnlySpan<JoulePerMoleKelvin> MolarHeatCapacities { get; } = molarHeatCapacities;

    public ReadOnlySpan<Joule64> Energy { get; } = energy;

    public Span<Kelvin> Temperature { get; } = temperature;

    public Span<JoulePerKelvin> HeatCapacity { get; } = heatCapacity;

    public Span<Pascal> Pressure { get; } = pressure;

    public Span<bool> IsVacuum { get; } = isVacuum;
}

/// <summary>
///     What <see cref="ChunkCommit.React" /> reads for one column: the position of the column's delta in a voxel's run,
///     and the column gas's molar heat capacity. One table keeps the gas loop to one base pointer and one bounds check.
/// </summary>
internal readonly record struct ReactColumn(int Key, JoulePerMoleKelvin MolarHeatCapacity);

/// <summary>
///     Room on the stack for the row of each column of a <see cref="ChunkCommit.SetState" /> call.
/// </summary>
[InlineArray(ChunkCommit.StackGasLimit)]
internal struct RowTable
{
    private Mole[] _row;
}

/// <summary>
///     Lends <see cref="ChunkCommit" /> instances to the writers of one world.
/// </summary>
/// <remarks>
///     A world keeps one pool for its lifetime, so writers allocate nothing after the pool has as many instances as the
///     number of writers that are open at the same time. All threads can rent and return.
/// </remarks>
internal sealed class ChunkCommitPool
{
    private readonly Lock _gate = new();
    private int _count;
    private ChunkCommit[] _free = new ChunkCommit[8];

    internal ChunkCommit Rent()
    {
        lock (_gate)
        {
            if (_count > 0)
            {
                ChunkCommit commit = _free[--_count];
                _free[_count] = null!;
                return commit;
            }
        }

        return new ChunkCommit();
    }

    internal void Return(ChunkCommit commit)
    {
        lock (_gate)
        {
            if (_count == _free.Length)
                Array.Resize(ref _free, _count * 2);

            _free[_count++] = commit;
        }
    }
}

/// <summary>
///     The counts of one commit range call, or the totals of a writer.
/// </summary>
internal struct CommitCounts
{
    public int VoxelsWritten;
    public int VoxelsVacuumed;
    public int NegativeMoles;
    public int NonFiniteMoles;
    public int TinyMolesSnapped;
    public int EnergyClamped;
    public int NonFiniteEnergy;
    public int HeatDropped;
    public Mole64 MolesCreated;
    public Mole64 MolesSnapped;
    public Joule64 EnergyCreated;

    public readonly bool HasRepairs =>
        (NegativeMoles | NonFiniteMoles | TinyMolesSnapped | EnergyClamped | NonFiniteEnergy | HeatDropped) != 0;

    /// <summary>
    ///     Adds counts to totals that other threads add to at the same time.
    /// </summary>
    /// <remarks>
    ///     The method adds each field separately, so a reader that runs during the adds can see some fields added and
    ///     others not. Read the totals after all adders return.
    /// </remarks>
    public static void AddInterlocked(ref CommitCounts totals, in CommitCounts counts)
    {
        if (counts.VoxelsWritten != 0)
            Interlocked.Add(ref totals.VoxelsWritten, counts.VoxelsWritten);

        if (counts.VoxelsVacuumed != 0)
            Interlocked.Add(ref totals.VoxelsVacuumed, counts.VoxelsVacuumed);

        if (!counts.HasRepairs)
            return;

        Interlocked.Add(ref totals.NegativeMoles, counts.NegativeMoles);
        Interlocked.Add(ref totals.NonFiniteMoles, counts.NonFiniteMoles);
        Interlocked.Add(ref totals.TinyMolesSnapped, counts.TinyMolesSnapped);
        Interlocked.Add(ref totals.EnergyClamped, counts.EnergyClamped);
        Interlocked.Add(ref totals.NonFiniteEnergy, counts.NonFiniteEnergy);
        Interlocked.Add(ref totals.HeatDropped, counts.HeatDropped);
        AddDouble(ref totals.MolesCreated, counts.MolesCreated);
        AddDouble(ref totals.MolesSnapped, counts.MolesSnapped);
        AddDouble(ref totals.EnergyCreated, counts.EnergyCreated);
    }

    private static void AddDouble(ref double target, double value)
    {
        if (value == 0d)
            return;

        double current = Volatile.Read(ref target);
        while (true)
        {
            double seen = Interlocked.CompareExchange(ref target, current + value, current);
            if (seen.Equals(current))
                return;

            current = seen;
        }
    }
}