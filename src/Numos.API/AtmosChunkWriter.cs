using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using JetBrains.Annotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;

namespace Numos.API;

/// <summary>
///     Commits a solver's changes to one chunk's gas and temperature, and keeps the pressure, heat capacity, and vacuum
///     caches correct while it does.
/// </summary>
/// <remarks>
///     <para>
///         Open a writer with <see cref="AtmosSolverChunk.BeginWrite" />. Commit ranges of the active-air list of the
///         chunk (<see cref="AtmosSolverChunk.ActiveAirIndices" />) with <see cref="SetState" />, <see cref="Apply" />,
///         <see cref="React" />, or <see cref="ApplyHeat" />. Then call <see cref="Complete" /> one time. The two
///         <c>ApplyVoxel</c> overloads commit one voxel, and <see cref="ClearToVacuum" /> removes all gas from one
///         voxel. Each call writes its voxels before it returns, so a later read through the chunk view gets the new
///         moles, temperature, pressure, and heat capacity.
///     </para>
///     <para>
///         A writer from <see cref="AtmosSolverGasMixturePage.BeginWrite" /> commits a mixture page the same way. Its
///         active-air list holds the allocated cells, and each cell's pressure uses the cell's own volume. You can use
///         only <see cref="Apply" /> and <see cref="React" /> on a page writer.
///     </para>
///     <para>
///         The writer is a handle. All copies use one state, so a <c>struct</c> parallel action can capture it. Workers
///         can commit disjoint ranges of one writer at the same time. Two calls must not include the same voxel at the
///         same time. Other code must not write the gas or temperature of the chunk while the writer is open.
///         <see cref="ChangeGasVolume" /> is the exception: no other call on the writer can run at the same time as
///         it, because it can change the gas volume of every voxel that the other calls read.
///     </para>
///     <para>
///         The commit loop examines each value that it stores with one compare, adjacent to a load that the loop does.
///         A bad value gets one specified repair, and the writer counts it. <see cref="Complete" /> returns the counts
///         (<see cref="AtmosCommitRepairs" />). When <see cref="AtmosWorldSolverPipeline.CheckedCommits" /> is on, the
///         writer throws for a repair that is more than float rounding.
///     </para>
///     <para>
///         Each member, also on a copy, throws <see cref="InvalidOperationException" /> after <see cref="Complete" />,
///         after the end of the tick, and on <see langword="default" />(<see cref="AtmosChunkWriter" />). Numos does
///         not record the writes. Replay runs the stage again, so the writes must be deterministic.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     AtmosChunkWriter writer = chunk.BeginWrite([]);
///     ReadOnlySpan&lt;ushort&gt; activeAir = chunk.ActiveAirIndices;
///     double[] heat = new double[chunk.VoxelCount];
///     foreach (ushort voxel in activeAir)
///         heat[voxel] = chunk.Temperature[voxel] &lt; 250f ? 100.0 : 0.0;
///
///     writer.ApplyHeat(0, activeAir.Length, heat);
///     writer.Complete();
///     </code>
/// </example>
[PublicAPI]
public readonly struct AtmosChunkWriter
{
    private readonly AtmosSolverTickScope? _scope;
    private readonly ChunkCommit? _commit;
    private readonly int _generation;

    internal AtmosChunkWriter(AtmosSolverTickScope scope, ChunkCommit commit, int generation)
    {
        _scope = scope;
        _commit = commit;
        _generation = generation;
    }

    /// <summary>
    ///     Adds gas and energy to the voxels at active-air positions [<paramref name="firstActive" />,
    ///     <paramref name="endActive" />), then calculates their heat capacity, temperature, pressure, and vacuum flag
    ///     again.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. It is not more than the length of
    ///     <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="deltaMoles">
    ///     The change in moles of each gas, in moles (mol), as <see cref="GasRows.Interleaved" /> with the key
    ///     <see cref="GasKey.Column" />. The change of a gas that goes out is negative.
    /// </param>
    /// <param name="excessEnergy">
    ///     For each active-air position, the energy that the voxel gets relative to its own temperature, in joules (J).
    ///     It is the heat added plus <c>Δn · Cv · (T_in − T)</c> for each amount <c>Δn</c> of gas that goes into the
    ///     voxel at <c>T_in</c>. Gas that goes out goes at the temperature of the voxel, so it adds nothing. Use the
    ///     active-air position as the index, not the voxel. Make the span at least <paramref name="endActive" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The arithmetic for each voxel, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             If all deltas and the energy of a voxel are zero, the loop does not change the voxel, and the voxel
    ///             keeps all its bits.
    ///         </item>
    ///         <item>
    ///             Each column, in column order, stores <c>n + Δn</c>, added in float. That is equal to
    ///             <c>(float)((double)n + Δn)</c>. For a result that is negative or not finite, the column stores 0. A
    ///             -0 stays -0. The loop calculates the sums <c>Σn</c> and <c>C = Σ n · Cv</c> in float, in column
    ///             order.
    ///         </item>
    ///         <item>
    ///             A voxel with <c>Σn ≤ 0</c> becomes vacuum: zero moles, pressure, and heat capacity, the vacuum flag
    ///             set, and each <see cref="ChunkField{T}.ClearOnVacuum" /> field reset. Its temperature does not
    ///             change.
    ///         </item>
    ///         <item>
    ///             If <c>Σn &gt; 0</c>, <c>C</c> goes to the heat capacity cache, and the temperature becomes
    ///             <see cref="GasPhysics.TemperatureAfterHeat" />(<c>T</c>, <c>C</c>, <paramref name="excessEnergy" />,
    ///             fallback) with <c>T</c> the validated previous temperature. A voxel with <c>C ≤ 0</c> keeps
    ///             <c>T</c>.
    ///         </item>
    ///         <item>
    ///             The commit sets the vacuum flag to false, and the pressure becomes <c>Σn · T · R/V</c>, as
    ///             <see cref="AtmosConfigSnapshot.CalculatePressure(float, float, float)" /> calculates it. On a
    ///             mixture page, <c>R/V</c> uses the volume of the cell. On a grid chunk, it is the voxel's entry of
    ///             <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />, which an occupied volume makes larger.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The calculation of the new temperature does not read a different voxel, so the order of voxels and of
    ///         range calls does not change the result.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is not in the active-air list, or a span is too short for the range.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="deltaMoles" /> is not a <see cref="GasRows.Interleaved" /> layout with the key
    ///     <see cref="GasKey.Column" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, a repair that is more than rounding also causes this exception.
    /// </exception>
    public void Apply(
        int firstActive, int endActive, GasRows deltaMoles,
        [ElementQuantity("energy64")] ReadOnlySpan<double> excessEnergy)
    {
        ChunkCommit commit = Open;
        ThrowIfBadRange(commit, firstActive, endActive);
        int columns = commit.ColumnCount;
        if (commit.Chunk.ActiveGasCount != columns)
            ThrowColumnsChanged();

        if (deltaMoles.IsColumns || deltaMoles.Key != GasKey.Column)
            throw new ArgumentException("Apply takes an Interleaved layout keyed by column.", nameof(deltaMoles));

        int stride = deltaMoles.Stride;
        if (stride < columns)
            throw new ArgumentOutOfRangeException(nameof(deltaMoles), "The stride is less than ColumnCount.");

        if (endActive > firstActive && deltaMoles.Values.Length < (long)(endActive - 1) * stride + columns)
            throw new ArgumentOutOfRangeException(nameof(deltaMoles), "The values do not cover the range.");

        if (excessEnergy.Length < endActive)
            throw new ArgumentOutOfRangeException(nameof(excessEnergy), "The span does not cover the range.");

        commit.Apply(firstActive, endActive, deltaMoles.Values, stride, excessEnergy, out _);
    }

    /// <summary>
    ///     Adds gas and energy to one voxel, then calculates its heat capacity, temperature, pressure, and vacuum flag
    ///     again.
    /// </summary>
    /// <param name="voxel">The voxel index, not an active-air position. It must be an air voxel.</param>
    /// <param name="deltaByColumn">
    ///     The change in moles of each column, in moles (mol). The change of a gas that goes out is negative. The span
    ///     must be at least <see cref="AtmosSolverChunk.ColumnCount" /> long. The writer does not read the entries
    ///     after that.
    /// </param>
    /// <param name="excessEnergy">
    ///     The energy that the voxel gets relative to its own temperature, in joules (J), as in <see cref="Apply" />.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The arithmetic is <see cref="Apply" /> for one voxel, bit for bit. Use it when the voxels that you
    ///         change are not adjacent, for example the faces of a chunk. Then you do not prepare a delta for each
    ///         active-air position.
    ///     </para>
    ///     <para>
    ///         Each call adds its counts to the totals of the writer with an interlocked add. For a loop on most of the
    ///         chunk, one range call uses less time.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="voxel" /> is not in the chunk, or <paramref name="deltaByColumn" /> is shorter than
    ///     <see cref="AtmosSolverChunk.ColumnCount" />.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="voxel" /> is solid or void.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, a repair that is more than rounding also causes this exception.
    /// </exception>
    /// <exception cref="NotSupportedException">The writer is on a mixture page.</exception>
    public void ApplyVoxel(
        ushort voxel, [ElementQuantity("amount")] ReadOnlySpan<float> deltaByColumn,
        [Quantity("energy64")] double excessEnergy)
    {
        ChunkCommit commit = OpenVoxel(voxel, out int columns);
        if (deltaByColumn.Length < columns)
            throw new ArgumentOutOfRangeException(nameof(deltaByColumn), "The span is shorter than ColumnCount.");

        commit.ApplyVoxel(voxel, deltaByColumn[..columns], excessEnergy, out _);
    }

    /// <summary>
    ///     Adds or removes one gas and adds energy in one voxel, then calculates its heat capacity, temperature,
    ///     pressure, and vacuum flag again.
    /// </summary>
    /// <param name="voxel">The voxel index, not an active-air position. It must be an air voxel.</param>
    /// <param name="gasId">
    ///     The registered gas ID. The chunk must have a column for it. Give a gas that the chunk possibly does not have
    ///     to <see cref="AtmosSolverChunk.BeginWrite" />, which makes its column.
    /// </param>
    /// <param name="deltaMoles">
    ///     The change in moles of the gas, in moles (mol). The change of a gas that goes out is negative.
    /// </param>
    /// <param name="excessEnergy">
    ///     The energy that the voxel gets relative to its own temperature, in joules (J), as in <see cref="Apply" />.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         This is <see cref="ApplyVoxel(ushort, ReadOnlySpan{float}, double)" /> with
    ///         <paramref name="deltaMoles" /> in the gas's column and zero in each other column, bit for bit. The other
    ///         columns keep their stored values, but a -0 in a different column changes to +0.
    ///     </para>
    ///     <para>
    ///         Use it for a stage that burns or releases one gas. A fire that uses <c>n</c> moles of oxidizer and
    ///         releases <c>n · ΔH</c> calls <c>ApplyVoxel(voxel, oxidizer, -n, n · ΔH)</c>. The oxidizer goes out at
    ///         the temperature of the voxel, so it removes its own sensible heat. The commit calculates the new
    ///         temperature from the new heat capacity.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxel" /> is not in the chunk.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="voxel" /> is solid or void, or the chunk has no column for <paramref name="gasId" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, a repair that is more than rounding also causes this exception.
    /// </exception>
    /// <exception cref="NotSupportedException">The writer is on a mixture page.</exception>
    public void ApplyVoxel(
        ushort voxel, int gasId, [Quantity("amount")] float deltaMoles, [Quantity("energy64")] double excessEnergy)
    {
        ChunkCommit commit = OpenVoxel(voxel, out int columns);
        int column = commit.Chunk.FindGasChannel(gasId);
        if (column < 0)
        {
            throw new ArgumentException(
                $"The chunk has no column for gas {gasId}. List the gas in BeginWrite.", nameof(gasId));
        }

        Span<float> deltas = columns <= 64 ? stackalloc float[columns] : new float[columns];
        deltas.Clear();
        deltas[column] = deltaMoles;
        commit.ApplyVoxel(voxel, deltas, excessEnergy, out _);
    }

    /// <summary>
    ///     Applies the gas that a reaction uses and makes, and the heat that it releases, to the voxels at active-air
    ///     positions [<paramref name="firstActive" />, <paramref name="endActive" />). Then it calculates their heat
    ///     capacity, temperature, pressure, and vacuum flag again.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. It is not more than the length of
    ///     <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="deltaMoles">
    ///     The change in moles of each gas, in moles (mol), as <see cref="GasRows.Interleaved" /> with one of the two
    ///     <see cref="GasKey" /> values. The change of a used gas is negative. The writer does not read a key that has
    ///     no column.
    /// </param>
    /// <param name="reactionHeat">
    ///     For each active-air position, the heat that the reactions release, in joules (J). The heat of an endothermic
    ///     reaction is negative. Use the active-air position as the index, not the voxel. Make the span at least
    ///     <paramref name="endActive" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         A reaction occurs in the voxel, so the internal energy <c>U = C · T</c> increases by the heat <c>Q</c>:
    ///         <c>C_new · T_new = C_old · T + Q</c>. A used gas keeps its sensible heat in the mixture, and a gas that
    ///         the reaction makes gets its share from the mixture. For gas that goes into or out of the voxel, use
    ///         <see cref="Apply" />.
    ///     </para>
    ///     <para>
    ///         The arithmetic for each voxel, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             If all deltas and the heat of a voxel are zero, the loop does not change the voxel, and the voxel
    ///             keeps all its bits.
    ///         </item>
    ///         <item>
    ///             With <c>T</c> the validated previous temperature, each column with <c>Δn ≠ 0</c>, in column order,
    ///             subtracts <c>Δn · Cv · T</c> from <c>Q</c> in double. That gives <c>ΔE′</c>, the energy relative to
    ///             <c>T</c>. The column then stores <c>n + Δn</c> in float, or 0 when that is less than 1e-10 mol. A
    ///             column with <c>Δn = 0</c> keeps its stored bits.
    ///         </item>
    ///         <item>
    ///             Each column adds to <c>Σn</c> and to <c>C</c> with
    ///             <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />, in column order.
    ///         </item>
    ///         <item>
    ///             A voxel with <c>Σn ≤ 0</c> becomes vacuum, as in
    ///             <see cref="Apply" />.
    ///         </item>
    ///         <item>
    ///             If <c>Σn &gt; 0</c>, <c>C</c> goes to the heat capacity cache, and the temperature becomes
    ///             <see cref="GasPhysics.TemperatureAfterHeat" />(<c>T</c>, <c>C</c>, <c>ΔE′</c>, fallback). A voxel
    ///             with <c>C ≤ 0</c> keeps <c>T</c>. The commit sets the vacuum flag to false, and the pressure becomes
    ///             <c>Σn · T · R/V</c>. On a grid chunk, <c>R/V</c> is the voxel's entry of
    ///             <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />, as in <see cref="Apply" />.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The 1e-10 mol limit removes the residue that rounding makes of a used gas. A positive residue counts as
    ///         <see cref="AtmosCommitRepairs.TinyMolesSnapped" />, and a negative one as
    ///         <see cref="AtmosCommitRepairs.NegativeMoles" />. Checked mode accepts a negative residue that is not
    ///         less than <c>-2⁻¹⁹ · |Δn|</c>.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is not in the active-air list, or a span is too short for the range.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="deltaMoles" /> is not a <see cref="GasRows.Interleaved" /> layout.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, a repair that is more than rounding also causes this exception, and so does
    ///     a positive delta at a gas ID that has no column.
    /// </exception>
    public void React(
        int firstActive, int endActive, GasRows deltaMoles,
        [ElementQuantity("energy64")] ReadOnlySpan<double> reactionHeat)
    {
        ChunkCommit commit = Open;
        ThrowIfBadRange(commit, firstActive, endActive);
        int columns = commit.ColumnCount;
        AtmosChunk chunk = commit.Chunk;
        if (chunk.ActiveGasCount != columns)
            ThrowColumnsChanged();

        if (deltaMoles.IsColumns)
            throw new ArgumentException("React takes an Interleaved layout.", nameof(deltaMoles));

        bool byGasId = deltaMoles.Key == GasKey.GasId;
        int keyCount = columns;
        if (byGasId)
        {
            keyCount = 0;
            GasChannel[] channels = chunk.ActiveGases;
            for (int column = 0; column < columns; column++)
                keyCount = Math.Max(keyCount, channels[column].GasId + 1);
        }

        int stride = deltaMoles.Stride;
        if (stride < keyCount)
            throw new ArgumentOutOfRangeException(nameof(deltaMoles), "The stride does not cover every column's key.");

        if (endActive > firstActive && deltaMoles.Values.Length < (long)(endActive - 1) * stride + keyCount)
            throw new ArgumentOutOfRangeException(nameof(deltaMoles), "The values do not cover the range.");

        if (reactionHeat.Length < endActive)
            throw new ArgumentOutOfRangeException(nameof(reactionHeat), "The span does not cover the range.");

        commit.React(firstActive, endActive, deltaMoles.Values, stride, byGasId, reactionHeat, out _);
    }

    /// <summary>
    ///     Sets the gas and internal energy of the voxels at active-air positions [<paramref name="firstActive" />,
    ///     <paramref name="endActive" />), then calculates their heat capacity, temperature, pressure, and vacuum flag
    ///     again.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. It is not more than the length of
    ///     <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="moles">
    ///     The new amount of each gas, in moles (mol), as <see cref="GasRows.Columns" /> with one of the two
    ///     <see cref="GasKey" /> values. The writer copies the row of each column into its channel as it is.
    /// </param>
    /// <param name="internalEnergy">
    ///     The internal energy of each voxel, in joules (J), at a 0 K reference with constant <c>Cv</c>, so that
    ///     <c>T = U / C</c>. Use the voxel as the index, not the active-air position. Make the span at least
    ///     <see cref="AtmosSolverChunk.VoxelCount" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The arithmetic for each voxel, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             Each column stores its row value. For a value that is negative or not finite, the column stores 0. A
    ///             -0 stays -0.
    ///         </item>
    ///         <item>
    ///             In column order, each value more than zero adds to <c>Σn</c> and to <c>C = Σ n · Cv</c> in float,
    ///             and to <c>C64 = Σ n · Cv</c> in double.
    ///         </item>
    ///         <item>
    ///             A voxel with <c>Σn ≤ 0</c> becomes vacuum, as in
    ///             <see cref="Apply" />.
    ///         </item>
    ///         <item>
    ///             If <c>Σn &gt; 0</c>, a negative <c>U</c> becomes 0. The temperature is <c>(float)(U / C64)</c> when
    ///             <c>C64</c> is positive and the two values are finite. If not, the temperature is the stored
    ///             temperature. The commit validates the result as <see cref="AtmosConfigSnapshot.GetValidatedTemp" />
    ///             does, so a <c>U</c> of 0 stores the fallback temperature.
    ///         </item>
    ///         <item>
    ///             <c>C</c> goes to the heat capacity cache, the vacuum flag changes to false, and the pressure becomes
    ///             <c>Σn · T · R/V</c>. On a grid chunk, <c>R/V</c> is the voxel's entry of
    ///             <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />, as in <see cref="Apply" />.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The temperature divides <c>U</c> by <c>C64</c>, so a heat capacity that makes the float cache infinite
    ///         gives a finite temperature. Each voxel of the range counts as written, so <see cref="Complete" /> after
    ///         a range that is not empty increases the revision.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is not in the active-air list, or a row or the energy span is shorter than the chunk.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="moles" /> is not a <see cref="GasRows.Columns" /> layout.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, a repair also causes this exception, and so does a positive amount in a
    ///     gas-ID row that has no channel.
    /// </exception>
    /// <exception cref="NotSupportedException">The writer is on a mixture page.</exception>
    public void SetState(
        int firstActive, int endActive, GasRows moles,
        [ElementQuantity("energy64")] ReadOnlySpan<double> internalEnergy)
    {
        ChunkCommit commit = Open;
        ThrowIfPage(commit);
        ThrowIfBadRange(commit, firstActive, endActive);
        AtmosChunk chunk = commit.Chunk;
        if (chunk.ActiveGasCount != commit.ColumnCount)
            ThrowColumnsChanged();

        if (!moles.IsColumns)
            throw new ArgumentException("SetState takes a Columns layout.", nameof(moles));

        int voxelCount = chunk.VoxelCount;
        foreach (float[]? row in moles.Rows)
        {
            if (row != null && row.Length < voxelCount)
                throw new ArgumentOutOfRangeException(nameof(moles), "A row is shorter than the chunk.");
        }

        if (internalEnergy.Length < voxelCount)
            throw new ArgumentOutOfRangeException(nameof(internalEnergy), "The span is shorter than the chunk.");

        commit.SetState(
            firstActive, endActive, moles.Rows, moles.Key == GasKey.GasId, internalEnergy, out _);
    }

    /// <summary>
    ///     Adds heat to the voxels at active-air positions [<paramref name="firstActive" />,
    ///     <paramref name="endActive" />), then calculates their pressure again.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. It is not more than the length of
    ///     <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="heatByVoxel">
    ///     The heat that each voxel gets, in joules (J). A loss is negative. Use the voxel as the index, not the
    ///     active-air position. Make the span at least <see cref="AtmosSolverChunk.VoxelCount" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The moles do not change, so the writer reads the heat capacity from the cache, which each commit keeps
    ///         correct. The writer ignores a voxel with zero heat. A vacuum voxel, or a voxel with a cached heat
    ///         capacity that is not finite and positive, keeps its temperature, and the heat counts as
    ///         <see cref="AtmosCommitRepairs.HeatDropped" />. Each other voxel gets
    ///         <see cref="GasPhysics.TemperatureAfterHeat" />(<c>T</c>, <c>C</c>, <paramref name="heatByVoxel" />,
    ///         fallback) with <c>T</c> the validated previous temperature.
    ///     </para>
    ///     <para>
    ///         The pressure then becomes <c>Σn · T · R/V</c>, with <c>Σn</c> the sum of all columns in column order. On
    ///         a grid chunk, <c>R/V</c> is the voxel's entry of <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />.
    ///         A voxel with a mole sum of zero or less becomes vacuum, as in <see cref="Apply" />.
    ///     </para>
    ///     <para>
    ///         This call does not wake a sleeping chunk, so <see cref="Complete" /> after only this call lets the chunk
    ///         stay asleep, with correct caches and an increased revision. It also increases
    ///         <see cref="AtmosSolverChunk.SleepStamp" />. If you add heat to a sleeping chunk and the chunk must run,
    ///         your stage must wake it by its own test.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is not in the active-air list, or the span is shorter than the chunk.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, a repair that is more than rounding also causes this exception.
    /// </exception>
    /// <exception cref="NotSupportedException">The writer is on a mixture page.</exception>
    public void ApplyHeat(
        int firstActive, int endActive, [ElementQuantity("energy64")] ReadOnlySpan<double> heatByVoxel)
    {
        ChunkCommit commit = Open;
        ThrowIfPage(commit);
        ThrowIfBadRange(commit, firstActive, endActive);
        if (commit.Chunk.ActiveGasCount != commit.ColumnCount)
            ThrowColumnsChanged();

        if (heatByVoxel.Length < commit.Chunk.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(heatByVoxel), "The span is shorter than the chunk.");

        commit.ApplyHeat(firstActive, endActive, heatByVoxel, out _);
    }

    /// <summary>
    ///     Changes one voxel to vacuum. It sets each gas channel, the heat capacity, and the pressure to zero, and sets
    ///     the vacuum flag. It also resets the voxel in each per-voxel field registered with <c>clearOnVacuum</c>.
    /// </summary>
    /// <param name="voxel">The flat voxel index, in [0, <see cref="AtmosSolverChunk.VoxelCount" />).</param>
    /// <remarks>
    ///     <para>
    ///         The temperature keeps its value. The voxel counts one time in
    ///         <see cref="AtmosCommitDiagnostics.VoxelsWritten" /> and one time in
    ///         <see cref="AtmosCommitDiagnostics.VoxelsVacuumed" />, also when it held no gas.
    ///     </para>
    ///     <para>
    ///         This call does not wake a sleeping chunk, so a stage can remove all gas from a chunk that went to sleep
    ///         a short time before, and the chunk stays asleep. Workers can change different voxels of one writer to
    ///         vacuum at the same time.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxel" /> is not in the chunk.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, or its tick is closed.
    /// </exception>
    /// <exception cref="NotSupportedException">The writer is on a mixture page.</exception>
    public void ClearToVacuum(ushort voxel)
    {
        ChunkCommit commit = Open;
        ThrowIfPage(commit);
        if (voxel >= commit.Chunk.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(voxel), voxel, "The voxel is outside the chunk.");

        commit.ClearToVacuum(voxel);
    }

    /// <summary>
    ///     Changes the gas volume of one air voxel by a signed amount, through the volume that stages occupy, and
    ///     compresses or expands the voxel's gas.
    /// </summary>
    /// <param name="voxel">The flat voxel index, in [0, <see cref="AtmosSolverChunk.VoxelCount" />).</param>
    /// <param name="gasVolumeChange">
    ///     The change in cubic metres (m³). A positive change gives the gas more room. A negative change takes room
    ///     for something that the stage owns, such as liquid.
    /// </param>
    /// <returns>
    ///     The change of the voxel's gas volume that the call applied, in m³. A shrink stops where the voxel keeps
    ///     <see cref="AtmosConfigSnapshot.VoxelVolume" /> times
    ///     <see cref="AtmosConfigSnapshot.MinimumGasVolumeFraction" /> for its gas, so the result can be smaller than
    ///     the request.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The change is always <see cref="GasVolumeMode.Compress" />. The voxel keeps its moles, the temperature
    ///         follows the ideal-gas adiabat <c>T' = T · (V_old / V_new)^(N·R / C)</c>, and the pressure uses the new
    ///         entry of <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />. A vacuum voxel only stores the volume.
    ///         Gas that does not fit leaves later, through flow or through the stage's own transfer batch, which
    ///         commits at <see cref="AtmosTransferBatch.Apply" /> after you complete the writer.
    ///     </para>
    ///     <para>
    ///         The stage's share is apart from the host's. <see cref="AtmosSimulation.ResetVoxelGasVolume(AtmosChunkHandle, ushort, GasVolumeMode)" />
    ///         leaves it, and a classification edit to solid or void sets it back to 0. A change counts the voxel
    ///         one time in <see cref="AtmosCommitDiagnostics.VoxelsWritten" />, and <see cref="Complete" /> wakes a
    ///         sleeping chunk. The checkpoint holds the stage's share.
    ///     </para>
    ///     <para>
    ///         Do not call it while another call on this writer runs on a different thread. The call can turn
    ///         <see cref="AtmosSolverChunk.HasOccupiedVolume" /> on or off, allocate the chunk's gas volume arrays,
    ///         and switch the coefficient array that the later calls of the writer read. A range call at the same time
    ///         can then store a pressure from the wrong gas volume. Numos does not detect this, also in checked mode.
    ///     </para>
    ///     <para>
    ///         Read <see cref="AtmosSolverChunk.GasVolume" /> and <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />
    ///         again after the call. A span from before a call that turns the gate on is a shared array of the
    ///         configured values, and the call does not change it. After the call returns, a stage on any thread can
    ///         read the new values, as it reads the gas after a commit. A stage that reads neighbour chunks changes gas
    ///         volumes in a phase before or after its reads, as it does for gas commits.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="voxel" /> is not in the chunk, or <paramref name="gasVolumeChange" /> or the occupied volume
    ///     that it gives is not finite.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="voxel" /> is solid or void.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, its tick is closed, or a gas channel was added to the chunk after the
    ///     writer opened.
    /// </exception>
    /// <exception cref="NotSupportedException">The writer is on a mixture page.</exception>
    [return: Quantity("volume")]
    public float ChangeGasVolume(ushort voxel, [Quantity("volume")] float gasVolumeChange)
    {
        if (!float.IsFinite(gasVolumeChange))
            throw new ArgumentOutOfRangeException(nameof(gasVolumeChange), gasVolumeChange, "The change must be finite.");

        ChunkCommit commit = OpenVoxel(voxel, out _);
        AtmosChunk chunk = commit.Chunk;
        float stageVolume = chunk.StageOccupiedVolume[voxel] - gasVolumeChange;
        if (!float.IsFinite(stageVolume) ||
            !float.IsFinite(commit.Config.VoxelVolume - chunk.HostOccupiedVolume[voxel] - stageVolume))
        {
            throw new ArgumentOutOfRangeException(
                nameof(gasVolumeChange), "The stage occupied volume and the gas volume that it gives must be finite.");
        }

        float before = chunk.GetGasVolume(voxel);
        commit.ChangeVolume(voxel, OccupiedVolumeField.Stage, stageVolume, GasVolumeMode.Compress);
        return chunk.GetGasVolume(voxel) - before;
    }

    /// <summary>
    ///     Closes the writer. When a call wrote a voxel, it also increases the revision of the chunk. When a gas commit
    ///     changed a stored amount or temperature, it also wakes a sleeping chunk.
    /// </summary>
    /// <returns>
    ///     The totals of all calls since <see cref="AtmosSolverChunk.BeginWrite" />, with the repairs that each call
    ///     made.
    ///     <see cref="AtmosCommitDiagnostics.DebitsScaled" /> is zero and
    ///     <see cref="AtmosCommitDiagnostics.SmallestScale" /> is one.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The revision increases one time when <see cref="AtmosCommitDiagnostics.VoxelsWritten" /> is not zero. If
    ///         a chunk was asleep when the writer opened, it wakes only when a <see cref="SetState" />,
    ///         <see cref="React" />, <see cref="Apply" />, or <c>ApplyVoxel</c> call stored a mole amount or a
    ///         temperature with different bits, or removed all gas from a voxel. <see cref="ApplyHeat" /> does not wake
    ///         the chunk, or else two chunks with a temperature difference across their face wake each other on each
    ///         run and do not go to sleep. <see cref="ClearToVacuum" /> also does not wake it.
    ///     </para>
    ///     <para>
    ///         If a chunk was asleep when the writer opened and is asleep after a write, its
    ///         <see cref="AtmosSolverChunk.SleepStamp" /> increases one time. This does not occur if the writer only
    ///         used <see cref="ClearToVacuum" />.
    ///     </para>
    ///     <para>
    ///         If a chunk was awake with a sleep request of the running stage
    ///         (<see cref="AtmosSolverChunk.RequestSleep" />) when the writer opened, the same test keeps the chunk
    ///         awake. Such a commit cancels the request. Thus, if a stage tells a chunk to sleep and then changes the
    ///         chunk in a later pass, the chunk stays awake. The stage selects again on its next run.
    ///     </para>
    ///     <para>
    ///         The wake waits in a queue on every thread, as <see cref="AtmosSolverChunk.QueueWake" /> does. The queue
    ///         runs in chunk grid order when the stage returns or calls
    ///         <see cref="AtmosWorldSolverContext.RunQueuedWakes" />. Until then the chunk reads as asleep. Call
    ///         <see cref="AtmosSolverChunk.Wake" /> after this method when the stage must see the chunk awake at once.
    ///         A wake resets the clear-on-wake fields of the chunk (<see cref="ChunkField{T}.ClearOnWake" />). A
    ///         mixture page does not sleep, so its writer only increases the revision.
    ///     </para>
    ///     <para>
    ///         Call it one time, after the last range call returns on all workers. If a stage returns with an open
    ///         writer, the pipeline throws <see cref="InvalidOperationException" /> after the stage returns.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed or default, or its tick is closed.
    /// </exception>
    public AtmosCommitDiagnostics Complete()
    {
        ChunkCommit commit = Open;
        bool changed = commit.BitsChanged;
        bool openedAsleep = commit.OpenedAsleep;
        bool wake = openedAsleep && changed;
        bool cancelSleep = commit.OpenedWithSleepRequest && changed;
        CommitCounts totals = commit.Close();
        AtmosChunk chunk = commit.Chunk;
        if (cancelSleep)
            Volatile.Write(ref chunk.PendingSleep, 0);

        Volatile.Write(ref chunk.OpenWriter, null);
        _scope!.World.CommitPool.Return(commit);

        if (totals.VoxelsWritten != 0)
            chunk.MarkChanged();

        _scope.WriterClosed(
            chunk, in totals, wake && !chunk.IsAwake,
            AtmosSolverTickScope.IsWrittenAsleep(openedAsleep, changed, in totals));
        return AtmosCommitDiagnostics.From(in totals);
    }

    /// <summary>
    ///     Opens a writer on a grid chunk or a mixture page and makes the missing channels of the given gases, in list
    ///     order.
    /// </summary>
    /// <param name="scope">The tick scope, which the caller found open.</param>
    /// <param name="chunk">The chunk, or the chunk storage of the page.</param>
    /// <param name="cellVolumes">The page's cell volumes, or <see langword="null" /> for a grid chunk.</param>
    /// <param name="gasIdsNeedingChannels">The gases that must have a channel.</param>
    internal static AtmosChunkWriter Begin(
        AtmosSolverTickScope scope, AtmosChunk chunk, float[]? cellVolumes,
        ReadOnlySpan<int> gasIdsNeedingChannels)
    {
        foreach (int gasId in gasIdsNeedingChannels)
        {
            if (gasId < 0)
                throw new ArgumentOutOfRangeException(nameof(gasIdsNeedingChannels), $"Gas ID {gasId} is negative.");
        }

        ChunkCommitPool pool = scope.World.CommitPool;
        ChunkCommit commit = pool.Rent();
        if (Interlocked.CompareExchange(ref chunk.OpenWriter, commit, null) != null)
        {
            pool.Return(commit);
            throw new InvalidOperationException(
                "A writer is already open on this chunk. Complete it before you open another.");
        }

        scope.WriterOpened();
        AtmosWorldSolverPipeline solvers = scope.World.Solvers;
        int generation = commit.Open(
            chunk, cellVolumes, scope.Config, solvers.RunningStageName, solvers.CheckedCommits);

        foreach (int gasId in gasIdsNeedingChannels)
            chunk.GetOrCreateGasChannel(gasId);

        commit.CaptureColumns();
        return new AtmosChunkWriter(scope, commit, generation);
    }

    private ChunkCommit Open
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            ChunkCommit commit = _commit ?? throw DefaultWriterException();
            _scope!.ThrowIfClosed();
            if (!commit.IsCurrent(_generation))
                ThrowCompleted();

            return commit;
        }
    }

    /// <summary>
    ///     Examines the writer and a voxel for a single-voxel commit.
    /// </summary>
    private ChunkCommit OpenVoxel(ushort voxel, out int columns)
    {
        ChunkCommit commit = Open;
        ThrowIfPage(commit);
        AtmosChunk chunk = commit.Chunk;
        columns = commit.ColumnCount;
        if (chunk.ActiveGasCount != columns)
            ThrowColumnsChanged();

        if (voxel >= chunk.VoxelCount)
            throw new ArgumentOutOfRangeException(nameof(voxel));

        int classification = chunk.VoxelRoomMap[voxel];
        if (classification == VoxelClassification.RoomSolid || classification == VoxelClassification.RoomVoid)
            throw new ArgumentException($"Voxel {voxel} is solid or void.", nameof(voxel));

        return commit;
    }

    private static void ThrowIfPage(ChunkCommit commit)
    {
        if (commit.CellVolumes != null)
            throw new NotSupportedException("A mixture page writer supports only the range Apply and React.");
    }

    private static void ThrowIfBadRange(ChunkCommit commit, int firstActive, int endActive)
    {
        if ((uint)endActive > (uint)commit.Chunk.ActiveAirCount)
            throw new ArgumentOutOfRangeException(nameof(endActive));

        if ((uint)firstActive > (uint)endActive)
            throw new ArgumentOutOfRangeException(nameof(firstActive));
    }

    private static InvalidOperationException DefaultWriterException()
    {
        return new InvalidOperationException("This chunk writer is uninitialized. Open one with AtmosSolverChunk.BeginWrite.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowCompleted()
    {
        throw new InvalidOperationException("This chunk writer is completed. Open a new one with BeginWrite.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowColumnsChanged()
    {
        throw new InvalidOperationException(
            "A gas channel was added to the chunk after the writer opened. List the gas in BeginWrite instead.");
    }
}

/// <summary>
///     Gives the meaning of a column index in a <see cref="GasRows" /> layout.
/// </summary>
public enum GasKey
{
    /// <summary>
    ///     The index is a column of the chunk, in [0, <see cref="AtmosSolverChunk.ColumnCount" />).
    /// </summary>
    Column,

    /// <summary>
    ///     The index is a registered gas ID. The writer reads the gas of each column at its ID and does not read a gas
    ///     the chunk has no channel for.
    /// </summary>
    GasId,
}

/// <summary>
///     The layout of the per-gas values a chunk writer reads for a range of voxels.
/// </summary>
/// <remarks>
///     <para>
    ///         The layout only gives the shape of the caller's buffer. The writer reads the buffer where it is and does
    ///         not copy it.
///     </para>
///     <para>
    ///         Each writer method accepts some layouts and throws <see cref="ArgumentException" /> for the other
    ///         layouts:
///     </para>
///     <list type="table">
///         <listheader>
///             <term>Method</term>
///             <description>Layouts that it accepts</description>
///         </listheader>
///         <item>
///             <term><see cref="AtmosChunkWriter.Apply" /></term>
///             <description><see cref="Interleaved" /> with <see cref="GasKey.Column" /></description>
///         </item>
///         <item>
///             <term><see cref="AtmosChunkWriter.React" /></term>
///             <description><see cref="Interleaved" /> with one of the two keys</description>
///         </item>
///         <item>
///             <term><see cref="AtmosChunkWriter.SetState" /></term>
///             <description><see cref="Columns" /> with one of the two keys</description>
///         </item>
///     </list>
///     <para>
    ///         The index of the energy span agrees with the layout. An <see cref="Interleaved" /> commit uses the
    ///         active-air position as the index, and a <see cref="Columns" /> commit uses the voxel.
///     </para>
/// </remarks>
[PublicAPI]
public readonly ref struct GasRows
{
    private GasRows(ReadOnlySpan<float> values, int stride, GasKey key)
    {
        Values = values;
        Stride = stride;
        Key = key;
    }

    private GasRows(ReadOnlySpan<float[]?> rows, GasKey key)
    {
        Rows = rows;
        Key = key;
        IsColumns = true;
    }

    internal ReadOnlySpan<float> Values { get; }

    internal int Stride { get; }

    internal ReadOnlySpan<float[]?> Rows { get; }

    internal GasKey Key { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the layout is <see cref="Columns" />, with one voxel-indexed row for each
    ///     key.
    /// </summary>
    internal bool IsColumns { get; }

    /// <summary>
    ///     Makes a layout of values in rows, one voxel-indexed row for each key.
    /// </summary>
    /// <param name="rows">
    ///     The rows, in moles (mol). The value of a voxel and key is at <c>rows[key][voxel]</c>, with <c>voxel</c> the
    ///     voxel index, not the active-air position. Each row is at least <see cref="AtmosSolverChunk.VoxelCount" />
    ///     long, and the writer does not read the entries after that. The writer reads a <see langword="null" /> row,
    ///     or a key after the end of <paramref name="rows" />, as zeros.
    /// </param>
    /// <param name="key">The meaning of the index into <paramref name="rows" />.</param>
    /// <returns>The layout.</returns>
    /// <remarks>
    ///     Only <see cref="AtmosChunkWriter.SetState" /> accepts this layout. <see cref="AtmosChunkWriter.SetState" />
    ///     also uses the voxel as the index of its energy span.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="key" /> is not a defined value.</exception>
    public static GasRows Columns(ReadOnlySpan<float[]?> rows, GasKey key)
    {
        if (key is not (GasKey.Column or GasKey.GasId))
            throw new ArgumentOutOfRangeException(nameof(key));

        return new GasRows(rows, key);
    }

    /// <summary>
    ///     Makes a layout of values in runs, one run of gas values for each voxel, one run after the other.
    /// </summary>
    /// <param name="values">
    ///     The values, in moles (mol). The value of a voxel and key is at <c>activePosition · stride + key</c>, with
    ///     <c>activePosition</c> the voxel's position in <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="stride">
    ///     The distance between the runs of two voxels. It must be at least
    ///     <see cref="AtmosSolverChunk.ColumnCount" />. With <see cref="GasKey.GasId" />, it must be one more than the
    ///     largest gas ID that has a column in the chunk.
    /// </param>
    /// <param name="key">
    ///     The meaning of the index in a run. <see cref="AtmosChunkWriter.React" /> accepts the two keys, and
    ///     <see cref="AtmosChunkWriter.Apply" /> accepts only <see cref="GasKey.Column" />.
    /// </param>
    /// <returns>The layout.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="stride" /> is negative, or <paramref name="key" /> is not a defined value.
    /// </exception>
    public static GasRows Interleaved(
        [ElementQuantity("amount")] ReadOnlySpan<float> values, int stride, GasKey key)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stride);
        if (key is not (GasKey.Column or GasKey.GasId))
            throw new ArgumentOutOfRangeException(nameof(key));

        return new GasRows(values, stride, key);
    }
}

/// <summary>
///     Counts the repairs that chunk writer commits made.
/// </summary>
/// <param name="NegativeMoles">Gas values with a negative <c>n + Δn</c>, which the writer stored as 0.</param>
/// <param name="NonFiniteMoles">
///     Gas values with an <c>n + Δn</c> that was not finite, which the writer stored as 0.
/// </param>
/// <param name="TinyMolesSnapped">
///     Gas values that <see cref="AtmosChunkWriter.React" /> stored as 0 because <c>n + Δn</c> was positive and less
///     than 1e-10 mol.
/// </param>
/// <param name="EnergyClamped">
///     Voxels with a new temperature at or less than 0 K, which the writer set to the configured fallback temperature.
/// </param>
/// <param name="NonFiniteEnergy">
///     Voxels with a new temperature that was not finite, which kept their previous temperature.
/// </param>
/// <param name="HeatDropped">
///     Voxels sent heat they could not hold, because they were vacuum or had no heat capacity.
/// </param>
/// <remarks>
///     A count of rounding repairs is usual. A float sum that removes all gas from a voxel can be a small number of
///     ulps less than zero. Checked mode finds the difference between rounding and a solver bug (see
///     <see cref="AtmosWorldSolverPipeline.CheckedCommits" />).
/// </remarks>
public readonly record struct AtmosCommitRepairs(
    int NegativeMoles, int NonFiniteMoles, int TinyMolesSnapped, int EnergyClamped, int NonFiniteEnergy,
    int HeatDropped)
{
    internal static AtmosCommitRepairs From(in CommitCounts counts)
    {
        return new AtmosCommitRepairs(
            counts.NegativeMoles, counts.NonFiniteMoles, counts.TinyMolesSnapped, counts.EnergyClamped,
            counts.NonFiniteEnergy, counts.HeatDropped);
    }
}

/// <summary>
///     Gives the totals of what one chunk writer, or all writers of one stage run, committed.
/// </summary>
/// <param name="VoxelsWritten">Voxels that a commit wrote, vacuumed voxels included.</param>
/// <param name="VoxelsVacuumed">Voxels from which the commit removed all gas, which became vacuum.</param>
/// <param name="Repairs">The repairs, by kind.</param>
/// <param name="MolesCreated">The moles the negative-moles repairs added, in moles (mol).</param>
/// <param name="MolesSnapped">
///     The moles the <see cref="AtmosCommitRepairs.TinyMolesSnapped" /> repairs removed, in moles (mol).
/// </param>
/// <param name="EnergyCreated">
///     The energy that the 0 K repairs added, in joules (J): for each voxel that a 0 K repair changed,
///     <c>C · T_fallback</c> minus the remaining energy <c>C · T + ΔE</c> of the voxel.
/// </param>
/// <param name="DebitsScaled">
///     The number of transfer debits that an overdraw scaled. It is zero for a chunk writer.
/// </param>
/// <param name="SmallestScale">
///     The smallest <c>held / requested</c> of all overdrawn cells and gases of a transfer batch, or 1 when the batch
///     scaled no debit. It is 1 for a chunk writer.
/// </param>
public readonly record struct AtmosCommitDiagnostics(
    int VoxelsWritten, int VoxelsVacuumed, AtmosCommitRepairs Repairs, double MolesCreated, double MolesSnapped,
    double EnergyCreated, int DebitsScaled, [property: Quantity("dimensionless64")] double SmallestScale)
{
    internal static AtmosCommitDiagnostics From(in CommitCounts counts, int debitsScaled = 0, double smallestScale = 1d)
    {
        return new AtmosCommitDiagnostics(
            counts.VoxelsWritten, counts.VoxelsVacuumed, AtmosCommitRepairs.From(in counts), counts.MolesCreated,
            counts.MolesSnapped, counts.EnergyCreated, debitsScaled, smallestScale);
    }
}
