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
///     caches current while it does.
/// </summary>
/// <remarks>
///     <para>
///         Open a writer with <see cref="AtmosSolverChunk.BeginWrite" />, commit ranges of the chunk's active-air list
///         (<see cref="AtmosSolverChunk.ActiveAirIndices" />) with <see cref="SetState" />, <see cref="Apply" />,
///         <see cref="React" />, or <see cref="ApplyHeat" />, then call <see cref="Complete" /> once. The two
///         <c>ApplyVoxel</c> overloads commit one voxel, and <see cref="ClearToVacuum" /> empties one. Every call writes
///         its voxels before it returns, so a later read through the chunk view sees the new moles, temperature,
///         pressure, and heat capacity.
///     </para>
///     <para>
///         A writer from <see cref="AtmosSolverGasMixturePage.BeginWrite" /> commits a mixture page the same way. Its
///         active-air list holds the allocated cells, and each cell's pressure uses the cell's own volume. A page
///         writer supports only <see cref="Apply" /> and <see cref="React" />.
///     </para>
///     <para>
///         The writer is a handle. Copies share one state, so a <c>struct</c> parallel action can capture it. Workers
///         may commit disjoint ranges of one writer at the same time. Two calls must not cover the same voxel at the
///         same time, and no other code may write the chunk's gas or temperature while the writer is open.
///     </para>
///     <para>
///         Each value a commit stores is checked with a compare next to the load the loop already does. A bad value
///         gets one defined repair, and the writer counts it. <see cref="Complete" /> returns the counts
///         (<see cref="AtmosCommitRepairs" />). With <see cref="AtmosWorldSolverPipeline.CheckedCommits" /> on, a repair
///         beyond float rounding throws instead.
///     </para>
///     <para>
///         Every member, also on a copy, throws <see cref="InvalidOperationException" /> after
///         <see cref="Complete" />, after the tick ends, and on <see langword="default" />(<see cref="AtmosChunkWriter" />).
///         Writes are not recorded. Replay re-runs the stage, so they must be deterministic.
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
    ///     <paramref name="endActive" />), then rebuilds their heat capacity, temperature, pressure, and vacuum flag.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. At most the length of <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="deltaMoles">
    ///     The change in moles of each gas, in moles (mol), as <see cref="GasRows.Interleaved" /> keyed by
    ///     <see cref="GasKey.Column" />. A gas that leaves is negative.
    /// </param>
    /// <param name="excessEnergy">
    ///     For each active-air position, the energy the voxel gains relative to its own temperature, in joules (J). It
    ///     is the heat added plus <c>Δn · Cv · (T_in − T)</c> for each amount <c>Δn</c> of gas that arrives at
    ///     <c>T_in</c>. Gas that leaves goes at the voxel's temperature, so it adds nothing. Index it by active-air
    ///     position, not by voxel, and make it at least <paramref name="endActive" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The arithmetic per voxel, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             A voxel whose deltas are all zero and whose energy is zero is skipped and keeps every bit.
    ///         </item>
    ///         <item>
    ///             Each column, in column order, stores <c>n + Δn</c>, added in float. That equals
    ///             <c>(float)((double)n + Δn)</c>. A result that is negative or not finite stores 0 instead, and -0
    ///             stays -0. The loop sums <c>Σn</c> and <c>C = Σ n · Cv</c> in float, in column order.
    ///         </item>
    ///         <item>
    ///             A voxel with <c>Σn ≤ 0</c> becomes vacuum: zero moles, pressure, and heat capacity, the vacuum
    ///             flag set, and every <see cref="ChunkField{T}.ClearOnVacuum" /> field reset. Its temperature stays.
    ///         </item>
    ///         <item>
    ///             Otherwise <c>C</c> goes to the heat capacity cache, and the temperature becomes
    ///             <see cref="GasPhysics.TemperatureAfterHeat" />(<c>T</c>, <c>C</c>, <paramref name="excessEnergy" />,
    ///             fallback) with <c>T</c> the validated old temperature. A voxel with <c>C ≤ 0</c> keeps <c>T</c>.
    ///         </item>
    ///         <item>
    ///             The vacuum flag clears and the pressure becomes <c>Σn · T · R/V</c>, as
    ///             <see cref="AtmosConfigSnapshot.CalculatePressure(float, float, float)" /> computes it. On a mixture
    ///             page, <c>R/V</c> comes from the cell's own volume.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The new temperature never reads another voxel, so the order of voxels and of range calls does not change
    ///         the result.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is outside the active-air list, or a span is too short for it.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="deltaMoles" /> is not a <see cref="GasRows.Interleaved" /> layout keyed by
    ///     <see cref="GasKey.Column" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed, default, or its tick has ended, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, also a repair beyond rounding.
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
    ///     Adds gas and energy to one voxel, then rebuilds its heat capacity, temperature, pressure, and vacuum flag.
    /// </summary>
    /// <param name="voxel">The voxel index, not an active-air position. It must be an air voxel.</param>
    /// <param name="deltaByColumn">
    ///     The change in moles of each column, in moles (mol). A gas that leaves is negative. At least
    ///     <see cref="AtmosSolverChunk.ColumnCount" /> long, and entries past that are not read.
    /// </param>
    /// <param name="excessEnergy">
    ///     The energy the voxel gains relative to its own temperature, in joules (J), as in <see cref="Apply" />.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The arithmetic is <see cref="Apply" /> for one voxel, bit for bit. Use it when the voxels you change are scattered, such as the faces of a chunk, so you do
    ///         not stage a delta for every active-air position.
    ///     </para>
    ///     <para>
    ///         Each call adds its counts to the writer's totals with an interlocked add. A loop over most of the chunk
    ///         is cheaper as one range call.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="voxel" /> is outside the chunk, or <paramref name="deltaByColumn" /> is shorter than
    ///     <see cref="AtmosSolverChunk.ColumnCount" />.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="voxel" /> is solid or void.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed, default, or its tick has ended, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, also a repair beyond rounding.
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
    ///     Adds or removes one gas and adds energy in one voxel, then rebuilds its heat capacity, temperature,
    ///     pressure, and vacuum flag.
    /// </summary>
    /// <param name="voxel">The voxel index, not an active-air position. It must be an air voxel.</param>
    /// <param name="gasId">
    ///     The registered gas ID. The chunk must have a column for it. List a gas the chunk may lack in
    ///     <see cref="AtmosSolverChunk.BeginWrite" />, which creates its column.
    /// </param>
    /// <param name="deltaMoles">The change in moles of the gas, in moles (mol). A gas that leaves is negative.</param>
    /// <param name="excessEnergy">
    ///     The energy the voxel gains relative to its own temperature, in joules (J), as in <see cref="Apply" />.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         This is <see cref="ApplyVoxel(ushort, ReadOnlySpan{float}, double)" /> with <paramref name="deltaMoles" />
    ///         in the gas's column and zero in every other column, bit for bit. The other columns keep their stored
    ///         bits.
    ///     </para>
    ///     <para>
    ///         Use it for a stage that burns or vents one gas. A fire that consumes <c>n</c> moles of oxidizer and
    ///         releases <c>n · ΔH</c> calls <c>ApplyVoxel(voxel, oxidizer, -n, n · ΔH)</c>. The oxidizer leaves at the
    ///         voxel's temperature, so it takes its own sensible heat, and the commit computes the new temperature from
    ///         the new heat capacity.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxel" /> is outside the chunk.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="voxel" /> is solid or void, or the chunk has no column for <paramref name="gasId" />.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed, default, or its tick has ended, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, also a repair beyond rounding.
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
    ///     Applies the gas a reaction consumes and produces, and the heat it releases, to the voxels at active-air
    ///     positions [<paramref name="firstActive" />, <paramref name="endActive" />), then rebuilds their heat
    ///     capacity, temperature, pressure, and vacuum flag.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. At most the length of <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="deltaMoles">
    ///     The change in moles of each gas, in moles (mol), as <see cref="GasRows.Interleaved" /> keyed by either
    ///     <see cref="GasKey" />. A consumed gas is negative. A key with no column is not read.
    /// </param>
    /// <param name="reactionHeat">
    ///     For each active-air position, the heat the reactions release, in joules (J). An endothermic reaction is
    ///     negative. Index it by active-air position, not by voxel, and make it at least <paramref name="endActive" />
    ///     long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         A reaction happens inside the voxel, so the internal energy <c>U = C · T</c> gains exactly the heat
    ///         <c>Q</c>: <c>C_new · T_new = C_old · T + Q</c>. A consumed gas leaves its sensible heat behind, and a
    ///         produced gas takes its share from the mixture. Use <see cref="Apply" /> instead for gas
    ///         that enters or leaves the voxel.
    ///     </para>
    ///     <para>
    ///         The arithmetic per voxel, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             A voxel whose deltas are all zero and whose heat is zero is skipped and keeps every bit.
    ///         </item>
    ///         <item>
    ///             With <c>T</c> the validated old temperature, each column with <c>Δn ≠ 0</c>, in column order,
    ///             subtracts <c>Δn · Cv · T</c> from <c>Q</c> in double. That gives <c>ΔE′</c>, the energy relative
    ///             to <c>T</c>. The column then stores <c>n + Δn</c> in float, or 0 when that is below 1e-10 mol. A
    ///             column with <c>Δn = 0</c> keeps its stored bits.
    ///         </item>
    ///         <item>
    ///             Every column adds to <c>Σn</c> and to <c>C</c> with
    ///             <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />, in column order.
    ///         </item>
    ///         <item>
    ///             A voxel with <c>Σn ≤ 0</c> becomes vacuum, as in
    ///             <see cref="Apply" />.
    ///         </item>
    ///         <item>
    ///             Otherwise <c>C</c> goes to the heat capacity cache, and the temperature becomes
    ///             <see cref="GasPhysics.TemperatureAfterHeat" />(<c>T</c>, <c>C</c>, <c>ΔE′</c>, fallback). A voxel
    ///             with <c>C ≤ 0</c> keeps <c>T</c>. The vacuum flag clears and the pressure becomes
    ///             <c>Σn · T · R/V</c>.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The snap removes the residue that rounding leaves of a consumed gas. A positive residue counts as
    ///         <see cref="AtmosCommitRepairs.TinyMolesSnapped" />, and a negative one as
    ///         <see cref="AtmosCommitRepairs.NegativeMoles" />. Checked mode accepts a negative residue down to
    ///         <c>-2⁻¹⁹ · |Δn|</c>.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is outside the active-air list, or a span is too short for it.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="deltaMoles" /> is not a <see cref="GasRows.Interleaved" /> layout.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed, default, or its tick has ended, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, also a repair beyond rounding, or a positive delta at a gas ID that has no
    ///     column.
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
    ///     <paramref name="endActive" />), then rebuilds their heat capacity, temperature, pressure, and vacuum flag.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. At most the length of <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="moles">
    ///     The new amount of each gas, in moles (mol), as <see cref="GasRows.Columns" /> keyed by either
    ///     <see cref="GasKey" />. Each column's row is copied into its channel as it is.
    /// </param>
    /// <param name="internalEnergy">
    ///     The internal energy of each voxel, in joules (J), at a 0 K reference with constant <c>Cv</c>, so that
    ///     <c>T = U / C</c>. Index it by voxel, not by active-air position, and make it at least
    ///     <see cref="AtmosSolverChunk.VoxelCount" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The arithmetic per voxel, in this order:
    ///     </para>
    ///     <list type="number">
    ///         <item>
    ///             Each column stores its row value. A value that is negative or not finite stores 0 instead, and -0
    ///             stays -0.
    ///         </item>
    ///         <item>
    ///             In column order, each value above zero adds to <c>Σn</c> and to <c>C = Σ n · Cv</c> in float,
    ///             and to <c>C64 = Σ n · Cv</c> in double.
    ///         </item>
    ///         <item>
    ///             A voxel with <c>Σn ≤ 0</c> becomes vacuum, as in
    ///             <see cref="Apply" />.
    ///         </item>
    ///         <item>
    ///             Otherwise a negative <c>U</c> becomes 0. The temperature is <c>(float)(U / C64)</c> when
    ///             <c>C64</c> is positive and both are finite, and the stored temperature when not. Either one is
    ///             validated as <see cref="AtmosConfigSnapshot.GetValidatedTemp" /> does, so a <c>U</c> of 0 stores
    ///             the fallback temperature.
    ///         </item>
    ///         <item>
    ///             <c>C</c> goes to the heat capacity cache, the vacuum flag clears, and the pressure becomes
    ///             <c>Σn · T · R/V</c>.
    ///         </item>
    ///     </list>
    ///     <para>
    ///         The temperature divides by <c>C64</c>, so a heat capacity that saturates the float cache to infinity
    ///         still gives a finite temperature. Every voxel of the range counts as written, so
    ///         <see cref="Complete" /> after a range with any voxel advances the revision.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is outside the active-air list, or a row or the energy span is shorter than the chunk.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="moles" /> is not a <see cref="GasRows.Columns" /> layout.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed, default, or its tick has ended, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, also a repair, or a positive amount in a gas-ID row that has no channel.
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
    ///     <paramref name="endActive" />), then refreshes their pressure.
    /// </summary>
    /// <param name="firstActive">The first active-air position of the range.</param>
    /// <param name="endActive">
    ///     The end of the range, exclusive. At most the length of <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="heatByVoxel">
    ///     The heat each voxel gains, in joules (J). A loss is negative. Index it by voxel, not by active-air position,
    ///     and make it at least <see cref="AtmosSolverChunk.VoxelCount" /> long.
    /// </param>
    /// <remarks>
    ///     <para>
    ///         The moles do not change, so the heat capacity comes from the cache, which every commit keeps current. A
    ///         voxel with zero heat is skipped. A vacuum voxel, or one whose cached heat capacity is not finite and
    ///         positive, keeps its temperature, and the heat counts as <see cref="AtmosCommitRepairs.HeatDropped" />.
    ///         Every other voxel gets <see cref="GasPhysics.TemperatureAfterHeat" />(<c>T</c>, <c>C</c>,
    ///         <paramref name="heatByVoxel" />, fallback) with <c>T</c> the validated old temperature.
    ///     </para>
    ///     <para>
    ///         The pressure then becomes <c>Σn · T · R/V</c>, with <c>Σn</c> summed over the columns in column order. A
    ///         voxel whose moles sum to zero or less becomes vacuum, as in
    ///         <see cref="Apply" />.
    ///     </para>
    ///     <para>
    ///         This call never wakes a sleeping chunk, so <see cref="Complete" /> after only this call leaves the chunk
    ///         asleep, with current caches and an advanced revision. It also advances
    ///         <see cref="AtmosSolverChunk.SleepStamp" />. If you heat a sleeping chunk and need it to run, your
    ///         stage must wake it by its own test.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The range is outside the active-air list, or the span is shorter than the chunk.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The writer is completed, default, or its tick has ended, or a gas channel was added to the chunk after the
    ///     writer opened. In checked mode, also a repair beyond rounding.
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
    ///     Clears one voxel to vacuum: zeroes every gas channel, the heat capacity, and the pressure, sets the vacuum
    ///     flag, and resets the voxel in each per-voxel field registered with <c>clearOnVacuum</c>.
    /// </summary>
    /// <param name="voxel">The flat voxel index, in [0, <see cref="AtmosSolverChunk.VoxelCount" />).</param>
    /// <remarks>
    ///     <para>
    ///         The temperature keeps its value. The voxel counts once in
    ///         <see cref="AtmosCommitDiagnostics.VoxelsWritten" /> and once in
    ///         <see cref="AtmosCommitDiagnostics.VoxelsVacuumed" />, also when it held no gas.
    ///     </para>
    ///     <para>
    ///         The clear never wakes a sleeping chunk, so a stage can empty a chunk that just fell asleep and leave it
    ///         asleep. Workers may clear different voxels of one writer at the same time.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="voxel" /> is outside the chunk.</exception>
    /// <exception cref="InvalidOperationException">The writer is completed, default, or its tick has ended.</exception>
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
    ///     Closes the writer. When any voxel was written, it also advances the chunk's revision. When a gas commit
    ///     changed a stored amount or temperature, it also wakes a chunk that slept.
    /// </summary>
    /// <returns>
    ///     The totals of every call since <see cref="AtmosSolverChunk.BeginWrite" />, with the repairs each call made.
    ///     <see cref="AtmosCommitDiagnostics.DebitsScaled" /> is zero and
    ///     <see cref="AtmosCommitDiagnostics.SmallestScale" /> is one.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The revision advances once when <see cref="AtmosCommitDiagnostics.VoxelsWritten" /> is not zero. A chunk
    ///         that slept when the writer opened and still sleeps wakes only when a <see cref="SetState" />,
    ///         <see cref="React" />, <see cref="Apply" />, or <c>ApplyVoxel</c> call stored a mole amount or a temperature with
    ///         different bits, or left a voxel without gas. <see cref="ApplyHeat" /> never wakes the chunk, or else
    ///         chunks with a temperature difference across their face would keep waking each other and never sleep.
    ///         <see cref="ClearToVacuum" /> never wakes it either.
    ///     </para>
    ///     <para>
    ///         A chunk that slept when the writer opened and still sleeps after a write advances
    ///         <see cref="AtmosSolverChunk.SleepStamp" /> once, unless the writer only cleared voxels.
    ///     </para>
    ///     <para>
    ///         A chunk that was awake with a sleep request of the running stage
    ///         (<see cref="AtmosSolverChunk.RequestSleep" />) when the writer opened keeps awake by the same test: such
    ///         a commit cancels the request. A stage that decides to sleep a chunk and then changes it in a later pass
    ///         therefore leaves it awake, and the stage decides again on its next run.
    ///     </para>
    ///     <para>
    ///         On the tick thread the chunk wakes at once. On a worker the wake waits until the outermost
    ///         <c>AtmosParallel.Run</c> returns, or until the stage returns, and the queued wakes then run in chunk grid
    ///         order. A wake resets the chunk's clear-on-wake fields (<see cref="ChunkField{T}.ClearOnWake" />). A
    ///         mixture page never sleeps, so its writer only advances the revision.
    ///     </para>
    ///     <para>
    ///         Call it once, after the last range call has returned on every worker. A stage that returns with a writer
    ///         still open throws <see cref="InvalidOperationException" /> after it returns.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">The writer is completed, default, or its tick has ended.</exception>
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
    ///     Opens a writer on a grid chunk or a mixture page and creates the listed gases' missing channels, in list
    ///     order.
    /// </summary>
    /// <param name="scope">The tick scope, already checked open.</param>
    /// <param name="chunk">The chunk, or the chunk storage of the page.</param>
    /// <param name="cellVolumes">The page's cell volumes, or <see langword="null" /> for a grid chunk.</param>
    /// <param name="gasIdsNeedingChannels">The gases that need a channel.</param>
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
    ///     Checks the writer and a voxel for a single-voxel commit.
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
///     Names what a column index of a <see cref="GasRows" /> layout means.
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
///         The layout only describes the caller's buffer. The writer reads it in place and copies nothing.
///     </para>
///     <para>
///         Each writer method takes some layouts and throws <see cref="ArgumentException" /> for the others:
///     </para>
///     <list type="table">
///         <listheader>
///             <term>Method</term>
///             <description>Layouts it takes</description>
///         </listheader>
///         <item>
///             <term><see cref="AtmosChunkWriter.Apply" /></term>
///             <description><see cref="Interleaved" /> with <see cref="GasKey.Column" /></description>
///         </item>
///         <item>
///             <term><see cref="AtmosChunkWriter.React" /></term>
///             <description><see cref="Interleaved" /> with either key</description>
///         </item>
///         <item>
///             <term><see cref="AtmosChunkWriter.SetState" /></term>
///             <description><see cref="Columns" /> with either key</description>
///         </item>
///     </list>
///     <para>
///         The energy span follows the layout. An <see cref="Interleaved" /> commit indexes it by active-air position,
///         and a <see cref="Columns" /> commit by voxel.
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
    ///     Whether the layout is <see cref="Columns" />: one voxel-indexed row per key.
    /// </summary>
    internal bool IsColumns { get; }

    /// <summary>
    ///     Describes values stored per gas, one voxel-indexed row for each key.
    /// </summary>
    /// <param name="rows">
    ///     The rows, in moles (mol). The value of a voxel and key is at <c>rows[key][voxel]</c>, with <c>voxel</c> the
    ///     voxel index, not the active-air position. Each row is at least <see cref="AtmosSolverChunk.VoxelCount" />
    ///     long, and entries past that are not read. A <see langword="null" /> row, or a key past the end of
    ///     <paramref name="rows" />, reads as zeros.
    /// </param>
    /// <param name="key">What the index into <paramref name="rows" /> means.</param>
    /// <returns>The layout.</returns>
    /// <remarks>
    ///     Only <see cref="AtmosChunkWriter.SetState" /> takes this layout, and it indexes its energy span by voxel too.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="key" /> is not a defined value.</exception>
    public static GasRows Columns(ReadOnlySpan<float[]?> rows, GasKey key)
    {
        if (key is not (GasKey.Column or GasKey.GasId))
            throw new ArgumentOutOfRangeException(nameof(key));

        return new GasRows(rows, key);
    }

    /// <summary>
    ///     Describes values stored per voxel, one run of gas values after another.
    /// </summary>
    /// <param name="values">
    ///     The values, in moles (mol). The value of a voxel and key is at <c>activePosition · stride + key</c>, with
    ///     <c>activePosition</c> the voxel's position in <see cref="AtmosSolverChunk.ActiveAirIndices" />.
    /// </param>
    /// <param name="stride">
    ///     The distance between two voxels' runs. At least <see cref="AtmosSolverChunk.ColumnCount" />, or with
    ///     <see cref="GasKey.GasId" /> one more than the largest gas ID the chunk has a column for.
    /// </param>
    /// <param name="key">
    ///     What the index inside a run means. <see cref="AtmosChunkWriter.React" /> takes either key, and
    ///     <see cref="AtmosChunkWriter.Apply" /> takes only <see cref="GasKey.Column" />.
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
/// <param name="NegativeMoles">Gas values whose <c>n + Δn</c> was negative and that were stored as 0.</param>
/// <param name="NonFiniteMoles">Gas values whose <c>n + Δn</c> was not finite and that were stored as 0.</param>
/// <param name="TinyMolesSnapped">
///     Gas values that <see cref="AtmosChunkWriter.React" /> stored as 0 because <c>n + Δn</c> was positive and below
///     1e-10 mol.
/// </param>
/// <param name="EnergyClamped">
///     Voxels whose new temperature was at or below 0 K and that were stored at the configured fallback temperature.
/// </param>
/// <param name="NonFiniteEnergy">Voxels whose new temperature was not finite and that kept their old temperature.</param>
/// <param name="HeatDropped">Voxels sent heat they could not hold, because they were vacuum or had no heat capacity.</param>
/// <remarks>
///     A count of rounding repairs is normal. A float sum that drains a voxel can end a few ulps below zero. Checked
///     mode tells rounding from a solver bug (see <see cref="AtmosWorldSolverPipeline.CheckedCommits" />).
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
///     Totals what one chunk writer, or one stage run's writers, committed.
/// </summary>
/// <param name="VoxelsWritten">Voxels whose state changed, vacuumed voxels included.</param>
/// <param name="VoxelsVacuumed">Voxels the commit left without gas, which became vacuum.</param>
/// <param name="Repairs">The repairs, by kind.</param>
/// <param name="MolesCreated">The moles the negative-moles repairs added, in moles (mol).</param>
/// <param name="MolesSnapped">
///     The moles the <see cref="AtmosCommitRepairs.TinyMolesSnapped" /> repairs removed, in moles (mol).
/// </param>
/// <param name="EnergyCreated">
///     The energy the 0 K repairs added, in joules (J): for each clamped voxel, <c>C · T_fallback</c> minus the
///     energy <c>C · T + ΔE</c> the voxel had left.
/// </param>
/// <param name="DebitsScaled">
///     The number of transfer debits that an overdraw scaled down. Zero for a chunk writer.
/// </param>
/// <param name="SmallestScale">
///     The smallest <c>held / requested</c> of any overdrawn cell and gas of a transfer batch, or 1 when nothing was
///     scaled. One for a chunk writer.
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
