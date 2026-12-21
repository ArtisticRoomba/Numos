using System.Buffers;
using Numos.API;
using Numos.CoreSim;
using Numos.Solvers.Transport;
using static Numos.CoreSim.UnitConversions;

namespace Numos.Solvers;

/// <summary>
///     Opens the storage that one <see cref="PhaseChangeSolver" /> pass condenses in.
/// </summary>
internal interface IPhaseChangeCells
{
    /// <summary>
    ///     Gets <see langword="true" /> if <see cref="Open" /> returns a volume for each cell. A page returns a
    ///     constant, so the JIT removes the grid-only branches.
    /// </summary>
    bool HasCellVolumes { get; }

    /// <summary>
    ///     Opens the live view of the chunk or page.
    /// </summary>
    /// <param name="cellVolumes">
    ///     The gas volume of each cell, at its voxel index, for a mixture page or a grid chunk with occupied volume.
    ///     For any other grid chunk the span is empty, because its voxels have the configured voxel volume.
    /// </param>
    CellStorage Open(out ReadOnlySpan<float> cellVolumes);

    /// <summary>
    ///     Opens the writer that commits the pass.
    /// </summary>
    AtmosChunkWriter BeginWrite();
}

/// <summary>
///     Opens a grid chunk for <see cref="PhaseChangeSolver" />.
/// </summary>
internal readonly struct GridPhaseChangeCells : IPhaseChangeCells
{
    // A value exists for one call of the stage's Solve, so the view does not stay after the tick.
    private readonly AtmosSolverChunk _chunk;

    internal GridPhaseChangeCells(AtmosSolverChunk chunk)
    {
        _chunk = chunk;
    }

    public CellStorage Open(out ReadOnlySpan<float> cellVolumes)
    {
        cellVolumes = _chunk.HasOccupiedVolume ? _chunk.GasVolume : default;
        return new CellStorage(_chunk);
    }

    public AtmosChunkWriter BeginWrite()
    {
        return _chunk.BeginWrite([]);
    }

    public bool HasCellVolumes => _chunk.HasOccupiedVolume;
}

/// <summary>
///     Opens a gas mixture page for <see cref="PhaseChangeSolver" />, so each cell condenses at its own <c>R / V</c>.
/// </summary>
internal readonly struct PagePhaseChangeCells : IPhaseChangeCells
{
    private readonly AtmosSolverGasMixturePage _page;

    internal PagePhaseChangeCells(AtmosSolverGasMixturePage page)
    {
        _page = page;
    }

    public CellStorage Open(out ReadOnlySpan<float> cellVolumes)
    {
        cellVolumes = _page.CellVolumes;
        return new CellStorage(_page);
    }

    public AtmosChunkWriter BeginWrite()
    {
        return _page.BeginWrite([]);
    }

    public bool HasCellVolumes => true;
}

/// <summary>
///     Applies the configured gas condensation and its constant-volume internal-energy change.
/// </summary>
internal static class PhaseChangeSolver
{
    private const int MaximumEquilibriumIterations = 24;

    private const Mole64 MinimumMoleTolerance = 1e-7d;
    private const Scalar64 RelativeMoleTolerance = 1d / (1 << 23);

    /// <summary>
    ///     The vapor quantity at or below which a gas does not condense, in moles.
    /// </summary>
    internal const Mole MinimumMolesForCondensation = 0.01f;

    /// <summary>
    ///     The remaining equilibrium condensation after a rate-limited step, in moles, at or below which the pass
    ///     condenses the full equilibrium quantity in one run.
    /// </summary>
    private const Mole64 CondensationFactorCutoff = 0.1d;

    // This per-thread buffer holds the suffix sums for the second and later gases in the equilibrium solve.
    // A voxel uses the buffer only while its own walk runs on this thread, so no other voxel can use it.
    // It becomes as large as the largest number of condensing gases so far, with a minimum of 16 entries.
    // A buffer from the pool for each voxel uses more time than the calculation of the sums in the buffer.
    [ThreadStatic]
    private static JoulePerKelvin64[]? _suffixHeatCapacityScratch;

    /// <summary>
    ///     Condenses supersaturated vapor in each active voxel of one chunk or page.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Condensation reads and writes only the columns of its own voxel, so the voxels can run in parallel.
    ///         In one voxel, the walk examines the gases in ascending channel order. It keeps its own temperature
    ///         and moles during the walk, so the condensation of gas <c>g</c> increases the temperature that gas
    ///         <c>g+1</c> sees. The walk does not store a value until it stops.
    ///     </para>
    ///     <para>
    ///         Then the voxel gets one commit: the moles of each gas decrease by its condensed moles <c>n_c</c>, and
    ///         the energy of the voxel increases by <c>ΔE′ = Σ n_c · ΔU_vap</c>, added in double in walk order. The
    ///         condensate goes out at the initial temperature of the voxel with its own sensible heat. Only the latent
    ///         heat stays, so <c>T = T_old + ΔE′ / C_new</c>. The temperatures during the walk only select each
    ///         <c>n_c</c>. The condensate leaves the simulation, because Numos has no liquid state.
    ///     </para>
    ///     <para>
    ///         The second and later gases in the equilibrium solve get the heat capacity of the other gases from
    ///         <see cref="SumOtherHeatCapacity" />, so the work for each voxel is linear in the gas count.
    ///     </para>
    ///     <para>
    ///         To calculate the temperature increase, the walk divides the condensed moles by the new heat capacity.
    ///         Then it multiplies the result by the molar internal energy of vaporization. If the first equilibrium
    ///         solve condenses gas, the heat capacity is a float sum across all channels. If a later solve condenses
    ///         gas, the capacity is a double sum of the prefix, the suffix, and the heat capacity of that gas. The
    ///         condensed quantity of a later gas can be different from its quantity in a pass that condenses one gas
    ///         at a time.
    ///     </para>
    /// </remarks>
    /// <param name="cells">The chunk or page with the voxels to examine for condensation.</param>
    /// <param name="gases">The tables of the run's configuration.</param>
    /// <param name="awakeChunkCount">
    ///     How many chunks or pages the caller dispatches in parallel. If the count is less than the worker count,
    ///     per-voxel parallelism here fills idle workers. If the count is equal to or more than the worker count, the
    ///     outer dispatch fills the workers, so this method runs the voxels in sequence.
    /// </param>
    /// <param name="stepScale">
    ///     The number of default thermal intervals in this run. The nominal rate factor is
    ///     <c>1 - (1 - f)^stepScale</c>. The equilibrium quantity can change between runs. The solver uses the full
    ///     quantity if the nominal step leaves 0.1 mol or less to condense.
    /// </param>
    internal static void Solve<TCells>(TCells cells, TransportConfig gases, int awakeChunkCount, Scalar stepScale)
        where TCells : struct, IPhaseChangeCells
    {
        Scalar64 rateFactor = ScaleRateFactor(gases.CondensationRateFactor, stepScale);
        var chunk = cells.Open(out _);
        int activeAirCount = chunk.ActiveAirIndices.Length;
        if (rateFactor <= 0d || activeAirCount == 0)
            return;

        int gasCount = chunk.ColumnCount;
        if (gasCount == 0)
            return;

        CondensingGas[] condensingGases = ArrayPool<CondensingGas>.Shared.Rent(gasCount);
        int condensingCount = 0;
        try
        {
            for (int gas = 0; gas < gasCount; gas++)
            {
                if (!gases.TryGetCondensingGas(chunk.GetColumnGasId(gas), out var properties))
                    continue;

                condensingGases[condensingCount++] = new CondensingGas(
                    gas,
                    properties.MolarEnthalpyOfVaporization,
                    properties.InverseBoilingPoint);
            }

            if (condensingCount == 0)
                return;

            // Voxels that condense are expensive, and they are usually adjacent, for example in a foggy room or a steam
            // vent. They are also adjacent in the active-air index, so a run of expensive items goes into a small
            // number of adjacent grains. A coprime-stride permutation of the work-item index moves each run of adjacent
            // items across the full range before the scheduler gives the items to the workers. It is a bijection on
            // [0, activeAirCount), so the pass visits each voxel one time only.
            int stride = ChooseStride(activeAirCount);
            Scalar64 logReferencePressure = Math.Log(gases.SaturationReferencePressure / Units.Pascal);
            Scalar64 gridLogReferenceMoleKelvins =
                logReferencePressure - Math.Log(gases.PressurePerMoleKelvin / Units.PascalPerMoleKelvin);

            // The walk writes the deltas of each voxel to the staging buffers in the interleaved layout of the writer,
            // at its active-air position, and sets the flag of each voxel that condensed. The commit applies only the
            // runs of flagged positions. Apply reads all columns of a voxel before it ignores the voxel. In the thermal
            // boundary benchmark (8 gases, condensation in a quarter of the voxels), one Apply on the full chunk used
            // 0.8% more instructions.
            var staging = new CondensationStaging(activeAirCount, gasCount);
            try
            {
                for (int gas = 0; gas < gasCount; gas++)
                    staging.GasIds[gas] = chunk.GetColumnGasId(gas);

                var gather = new GatherMolesAction<TCells>(cells, staging);
                var action = new ProcessVoxelAction<TCells>(
                    cells,
                    gases,
                    rateFactor,
                    condensingGases,
                    condensingCount,
                    stride,
                    activeAirCount,
                    logReferencePressure,
                    gridLogReferenceMoleKelvins,
                    staging);

                var writer = cells.BeginWrite();

                // See the awakeChunkCount doc above. The stride puts the voxels of a run across the full active-air
                // list, so the parallel branch commits in a second phase, on adjacent ranges.
                if (awakeChunkCount < AtmosParallel.WorkerCount)
                {
                    ParallelRanges.Run(activeAirCount, gather);
                    ParallelRanges.Run(activeAirCount, action);
                    if (staging.CondensedVoxels[0] != 0)
                        ParallelRanges.Run(activeAirCount, new CommitAction(writer, staging));
                }
                else
                {
                    gather.Invoke(0, activeAirCount);
                    action.Invoke(0, activeAirCount);
                    if (staging.CondensedVoxels[0] != 0)
                        staging.Commit(writer, 0, activeAirCount);
                }

                writer.Complete();
            }
            finally
            {
                staging.Return();
            }
        }
        finally
        {
            ArrayPool<CondensingGas>.Shared.Return(condensingGases);
        }
    }

    /// <summary>
    ///     Gets the fraction that one run condenses of the vapor that is more than the saturation quantity.
    /// </summary>
    /// <remarks>
    ///     At the default thermal interval, where <paramref name="stepScale" /> is 1, the method returns the configured
    ///     factor bit for bit and does not use <see cref="Math.Pow" />.
    /// </remarks>
    private static Scalar64 ScaleRateFactor(Scalar rateFactor, Scalar stepScale)
    {
        if (stepScale == 1f || rateFactor <= 0f)
            return rateFactor;

        Scalar64 scaled = 1d - Math.Pow(1d - rateFactor, stepScale);
        return scaled;
    }

    /// <summary>
    ///     Condenses the gas at <paramref name="position" /> in <paramref name="condensingGases" /> in one voxel, in
    ///     the direction of saturation. The caller found that the gas is more than its saturation quantity.
    /// </summary>
    /// <remarks>
    ///     <paramref name="condensingGases" /> holds the chunk's condensing gases in ascending channel order.
    ///     The gases of the voxel share <paramref name="walk" />, which shows if this gas uses the first-solve path.
    ///     The condensed moles go to <paramref name="deltaRow" /> as a negative delta, and the latent heat goes to the
    ///     walk.
    /// </remarks>
    private static void CondenseGas(
        ReadOnlySpan<Mole> voxelMoles, ReadOnlySpan<int> gasIds, TransportConfig gases, Scalar64 rateFactor,
        CondensingGas[] condensingGases, int condensingCount, int position, ushort voxelIndex, Mole gasMoles,
        Kelvin temperature, Mole64 saturationMoles, Scalar64 logReferenceMoleKelvins, Span<Mole> deltaRow,
        ref VoxelWalk walk)
    {
        ref readonly var gas = ref condensingGases[position];
        int gasIndex = gas.GasIndex;

        // The count increases also when this gas condenses nothing. Thus, a series of such gases uses the shared
        // sums below, not a full sweep for each gas.
        bool firstSolve = walk.SolvedCount == 0;
        walk.SolvedCount++;

        // TODO PERF: this line uses doubles for precision, so it cannot use cached values.
        // Examine if the precision is necessary.
        JoulePerMoleKelvin64 molarHeatCapacity = gases.GetMolarHeatCapacityAtConstantVolume(gasIds[gasIndex]);

        JoulePerKelvin64 otherHeatCapacity = firstSolve
            ? CalculateOtherHeatCapacityAtVoxel(voxelMoles, gasIds, gases, gasIndex)
            : SumOtherHeatCapacity(voxelMoles, gasIds, gases, condensingGases, condensingCount, position, deltaRow, ref walk);

        // ΔU_vap = ΔH_vap - RT, because the condensed liquid has effectively no volume.
        JoulePerMole molarInternalEnergyOfVaporization = MathF.Max(
            0f,
            gas.MolarEnthalpyOfVaporization -
            AtmosPhysicalConstants.MolarGasConstant * temperature);

        // The quantity of moles that brings the gas to equilibrium at saturation has no analytical solution.
        // An underestimate is permitted, because the remaining vapor condenses in the next run.
        // An overestimate can release sufficient energy to make the gas much hotter than the boiling point.
        // That result is not correct physics, so the solve must prevent it.
        Mole64 equilibriumRemainingMoles = CalculateEquilibriumRemainingMoles(
            gasMoles,
            temperature,
            saturationMoles,
            molarInternalEnergyOfVaporization,
            gas.MolarEnthalpyOfVaporization,
            gas.InverseBoilingPoint,
            logReferenceMoleKelvins,
            molarHeatCapacity,
            otherHeatCapacity);

        Mole64 equilibriumCondensedMoles = gasMoles - equilibriumRemainingMoles;
        // The condensation factor gives an exponential decay of equilibriumCondensedMoles.
        Mole64 initialMolesToCondense = equilibriumCondensedMoles * rateFactor;
        // When the remaining quantity is small, condense all of it in this run, not in a decay across many runs.
        if (equilibriumCondensedMoles - initialMolesToCondense <= CondensationFactorCutoff)
            initialMolesToCondense = equilibriumCondensedMoles;

        Mole64 targetRemainingMoles = gasMoles - Math.Min(gasMoles, initialMolesToCondense);

        Mole remainingMoles = (float)targetRemainingMoles;
        if (remainingMoles < targetRemainingMoles)
            remainingMoles = MathF.BitIncrement(remainingMoles);

        remainingMoles = Math.Clamp(remainingMoles, 0f, gasMoles);

        Mole molesToCondense = gasMoles - remainingMoles;
        if (molesToCondense <= 0f)
            return;

        // The commit adds this delta in float, so the gas keeps gasMoles - molesToCondense with no rounding error.
        deltaRow[gasIndex] = -molesToCondense;
        Mole newMoles = gasMoles - molesToCondense;
        walk.Condensed = true;
        walk.ExcessEnergy += (Mole64)molesToCondense * molarInternalEnergyOfVaporization;

        // The temperature during the walk is (T * C_after + n_condensed * U_vap) / C_after. A division before the
        // multiplication prevents C*T overflow and the cancellation of two large energies.
        if (firstSolve)
        {
            JoulePerKelvin newHeatCapacity = SumHeatCapacity(voxelMoles, gasIds, gases, deltaRow);
            if (newHeatCapacity > 0f)
            {
                walk.Temperature = MathF.Max(
                    0f,
                    temperature + molesToCondense / newHeatCapacity * molarInternalEnergyOfVaporization);
            }
        }
        else
        {
            JoulePerKelvin64 newHeatCapacity = otherHeatCapacity + newMoles * molarHeatCapacity;
            if (newHeatCapacity > 0d)
            {
                walk.Temperature = (float)Math.Max(
                    0d,
                    temperature + molesToCondense / newHeatCapacity * molarInternalEnergyOfVaporization);
            }
        }

        // TODO: this temperature is incorrect. The liquid must be at the equivalent condensation point.
        // To find that point, the code must use the Lambert W function to invert the saturation pressure equation.
        // The calculation must also subtract the energy that the liquid keeps from the molar internal energy of
        // vaporization.
        // The error is possibly small. It can be important when the liquid simulation starts.
        AddPrecipitationEvent(voxelIndex, gasIndex, molesToCondense, temperature);
    }

    /// <summary>
    ///     Adds the heat capacities of the voxel in channel order with
    ///     <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />, with the walk's deltas added to the stored
    ///     moles.
    /// </summary>
    private static JoulePerKelvin SumHeatCapacity(
        ReadOnlySpan<Mole> voxelMoles, ReadOnlySpan<int> gasIds, TransportConfig gases, ReadOnlySpan<Mole> deltaRow)
    {
        JoulePerKelvin totalHeatCapacity = 0f;
        for (int gas = 0; gas < voxelMoles.Length; gas++)
        {
            totalHeatCapacity = GasPhysics.AddHeatCapacity(
                totalHeatCapacity,
                voxelMoles[gas] + deltaRow[gas],
                gases.GetMolarHeatCapacityAtConstantVolume(gasIds[gas]));
        }

        return totalHeatCapacity;
    }

    /// <summary>
    ///     Calculates the sum of <c>moles × Cv</c> for all gases of the voxel other than the gas at
    ///     <paramref name="position" />. The second and later gases in the equilibrium solve use this sum.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         In this voxel, only the gases below this gas can be different at this time, because the walk is in
    ///         ascending channel order. A suffix is the sum for the gases above one condensing gas.
    ///         The first call fills the suffix of this gas and of each later condensing gas in one backward pass.
    ///         Those sums stay correct for the remaining part of the walk. The prefix for the gases below this gas adds
    ///         the walk's deltas to the stored moles. Thus, it includes the moles that the lower gases kept after their
    ///         condensation.
    ///     </para>
    ///     <para>
    ///         Do not subtract this gas from a voxel total to get this sum. With one dominant vapor, that total is
    ///         so large that the subtraction removes the heat capacity of a trace gas in the rounding.
    ///     </para>
    /// </remarks>
    private static JoulePerKelvin64 SumOtherHeatCapacity(
        ReadOnlySpan<Mole> voxelMoles, ReadOnlySpan<int> gasIds, TransportConfig gases,
        CondensingGas[] condensingGases, int condensingCount, int position, ReadOnlySpan<Mole> deltaRow,
        ref VoxelWalk walk)
    {
        int gasIndex = condensingGases[position].GasIndex;
        JoulePerKelvin64[]? suffix = walk.Suffix;
        if (suffix == null)
        {
            suffix = RentSuffixScratch(condensingCount);
            // Each condensing gas after this one has a higher channel index, so the backward pass finds each of
            // them. The pass writes the suffix of each gas before it adds the term of that gas.
            JoulePerKelvin64 above = 0d;
            int next = condensingCount - 1;
            for (int gas = voxelMoles.Length - 1; gas > gasIndex; gas--)
            {
                if (condensingGases[next].GasIndex == gas)
                {
                    suffix[next] = above;
                    next--;
                }

                Mole moles = voxelMoles[gas];
                if (moles <= 0f)
                    continue;

                above += (double)moles * gases.GetMolarHeatCapacityAtConstantVolume(gasIds[gas]);
            }

            suffix[position] = above;
            walk.Suffix = suffix;
        }

        JoulePerKelvin64 below = walk.Prefix;
        for (int gas = walk.PrefixEnd; gas < gasIndex; gas++)
        {
            Mole moles = voxelMoles[gas] + deltaRow[gas];
            if (moles <= 0f)
                continue;

            below += (double)moles * gases.GetMolarHeatCapacityAtConstantVolume(gasIds[gas]);
        }

        walk.Prefix = below;
        walk.PrefixEnd = gasIndex;
        return below + suffix[position];
    }

    private static JoulePerKelvin64[] RentSuffixScratch(int condensingCount)
    {
        JoulePerKelvin64[]? scratch = _suffixHeatCapacityScratch;
        if (scratch == null || scratch.Length < condensingCount)
        {
            scratch = new JoulePerKelvin64[Math.Max(condensingCount, 16)];
            _suffixHeatCapacityScratch = scratch;
        }

        return scratch;
    }

    /// <summary>
    ///     Finds the remaining vapor quantity at which the partial pressure, with the latent heat added, is equal to
    ///     the saturation pressure.
    ///     A safeguarded Newton solve works in log-mole space.
    ///     Thus, large inventories and saturation pressures do not go through a pressure round trip that can overflow.
    /// </summary>
    /// <remarks>
    ///     <paramref name="molarHeatCapacity" /> is the molar <c>Cv</c> of the condensing gas.
    ///     <paramref name="otherHeatCapacity" /> is the heat capacity of all other gases in the voxel.
    /// </remarks>
    private static Mole64 CalculateEquilibriumRemainingMoles(
        Mole64 gasMoles,
        Kelvin64 initialTemperature, Mole64 initialSaturationMoles,
        JoulePerMole64 molarInternalEnergyOfVaporization, JoulePerMole molarEnthalpyOfVaporization,
        PerKelvin64 inverseBoilingPoint, Scalar64 logReferenceMoleKelvins,
        JoulePerMoleKelvin64 molarHeatCapacity, JoulePerKelvin64 otherHeatCapacity)
    {
        JoulePerKelvin64 initialTotalHeatCapacity = otherHeatCapacity + gasMoles * molarHeatCapacity;

        // If condensation uses no energy, all of the vapor more than the saturation quantity condenses.
        // This occurs only with a very low MolarEnthalpyOfVaporization.
        if (molarInternalEnergyOfVaporization == 0d)
            return Math.Clamp(initialSaturationMoles, 0d, gasMoles);

        Mole64 lowerBound = 0d;
        Mole64 upperBound = gasMoles;
        Mole64 candidate = Math.Clamp(initialSaturationMoles, lowerBound, upperBound);
        Mole64 moleTolerance = Math.Max(
            MinimumMoleTolerance,
            gasMoles * RelativeMoleTolerance);

        for (int iteration = 0; iteration < MaximumEquilibriumIterations; iteration++)
        {
            if (candidate <= lowerBound || candidate >= upperBound)
                candidate = (lowerBound + upperBound) * 0.5d;

            Mole64 previousWidth = upperBound - lowerBound;
            Scalar64 residual = CalculateSaturationLogResidual(
                gasMoles,
                initialTemperature,
                initialTotalHeatCapacity,
                otherHeatCapacity,
                molarHeatCapacity,
                molarInternalEnergyOfVaporization,
                molarEnthalpyOfVaporization,
                inverseBoilingPoint,
                logReferenceMoleKelvins,
                candidate,
                out PerMole64 residualDerivative);

            if (residual > 0d)
                upperBound = candidate;
            else
                lowerBound = candidate;

            // A correct Newton step usually makes the bracket smaller more quickly than bisection does.
            // If the step stays near one endpoint, the solve also calculates the value at the midpoint of the
            // kept interval.
            // Thus, each iteration makes the previous width half or less, also in the worst condition.
            if (upperBound - lowerBound > previousWidth * 0.5d)
            {
                candidate = (lowerBound + upperBound) * 0.5d;
                residual = CalculateSaturationLogResidual(
                    gasMoles,
                    initialTemperature,
                    initialTotalHeatCapacity,
                    otherHeatCapacity,
                    molarHeatCapacity,
                    molarInternalEnergyOfVaporization,
                    molarEnthalpyOfVaporization,
                    inverseBoilingPoint,
                    logReferenceMoleKelvins,
                    candidate,
                    out residualDerivative);

                if (residual > 0d)
                    upperBound = candidate;
                else
                    lowerBound = candidate;
            }

            if (upperBound - lowerBound <= moleTolerance ||
                (float)lowerBound == (float)upperBound)
                break;

            Mole64 nextCandidate = double.NaN;
            if (double.IsFinite(residual) &&
                double.IsFinite(residualDerivative) &&
                residualDerivative != 0d)
                nextCandidate = candidate - residual / residualDerivative;

            candidate = nextCandidate > lowerBound && nextCandidate < upperBound
                ? nextCandidate
                : (lowerBound + upperBound) * 0.5d;
        }

        // upperBound is the supersaturated side of the bracket. CondenseGas also rounds the target in the
        // direction of more remaining vapor when it converts the target to the float-backed simulation state.
        return upperBound;
    }

    private static Scalar64 CalculateSaturationLogResidual(
        Mole64 gasMoles, Kelvin64 initialTemperature, JoulePerKelvin64 initialTotalHeatCapacity,
        JoulePerKelvin64 otherHeatCapacity, JoulePerMoleKelvin64 molarHeatCapacity,
        JoulePerMole64 molarInternalEnergyOfVaporization, JoulePerMole molarEnthalpyOfVaporization,
        PerKelvin64 inverseBoilingPoint, Scalar64 logReferenceMoleKelvins, Mole64 remainingMoles,
        out PerMole64 residualDerivative)
    {
        JoulePerKelvin64 remainingHeatCapacity = otherHeatCapacity + remainingMoles * molarHeatCapacity;
        if (remainingHeatCapacity <= 0d || !double.IsFinite(remainingHeatCapacity))
        {
            residualDerivative = double.NaN;
            return double.NegativeInfinity;
        }

        Mole64 condensedMoles = gasMoles - remainingMoles;
        Kelvin64 temperature = initialTemperature +
                               condensedMoles /
                               remainingHeatCapacity *
                               molarInternalEnergyOfVaporization;

        if (temperature <= 0d || !double.IsFinite(temperature))
        {
            residualDerivative = double.NaN;
            return double.NegativeInfinity;
        }

        Scalar64 logSaturationMoles = logReferenceMoleKelvins -
                                      Math.Log(temperature / Units.Kelvin64) -
                                      molarEnthalpyOfVaporization /
                                      AtmosPhysicalConstants.MolarGasConstant *
                                      (1d / temperature - inverseBoilingPoint);

        KelvinPerMole64 temperatureDerivative = -molarInternalEnergyOfVaporization *
                                                initialTotalHeatCapacity /
                                                (remainingHeatCapacity * remainingHeatCapacity);

        PerKelvin64 saturationLogTemperatureDerivative =
            molarEnthalpyOfVaporization /
            (AtmosPhysicalConstants.MolarGasConstant * temperature * temperature) -
            1d / temperature;

        residualDerivative = 1d / remainingMoles -
                             saturationLogTemperatureDerivative * temperatureDerivative;

        return Math.Log(remainingMoles / Units.Mole64) - logSaturationMoles;
    }

    private static JoulePerKelvin64 CalculateOtherHeatCapacityAtVoxel(
        ReadOnlySpan<Mole> voxelMoles, ReadOnlySpan<int> gasIds, TransportConfig gases, int excludedGasIndex)
    {
        JoulePerKelvin64 totalHeatCapacity = 0d;
        for (int gas = 0; gas < voxelMoles.Length; gas++)
        {
            if (gas == excludedGasIndex)
                continue;

            Mole moles = voxelMoles[gas];
            if (moles <= 0f)
                continue;

            totalHeatCapacity += (double)moles * gases.GetMolarHeatCapacityAtConstantVolume(gasIds[gas]);
        }

        return totalHeatCapacity;
    }

    private static Mole64 CalculateSaturationMoles(
        JoulePerMole molarEnthalpyOfVaporization, Kelvin64 temperature, PerKelvin64 inverseBoilingPoint,
        Scalar64 logReferenceMoleKelvins)
    {
        // Clausius-Clapeyron equation for saturation vapor pressure:
        // P_2 = P_1 \exp{\frac{\Delta H_{vap}}{R}\left( \frac{1}{T_1} - \frac{1}{T_2} \right)}
        // P_1 is SaturationReferencePressure and T_1 is the gas's BoilingPoint at that pressure
        // ΔH_vap is the molar enthalpy of vaporization.
        // R is the molar gas constant.
        // T_2 is the current temperature.
        // P_2 is the saturation pressure at T_2. A partial pressure more than P_2 causes condensation.
        // The code converts this equation to use moles, not pressure.
        // logReferenceMoleKelvins is the log of the numeric value of P_1 V / R in mole kelvins.
        // TODO PERF
        Scalar64 logSaturationMoles = logReferenceMoleKelvins -
                                      Math.Log(temperature / Units.Kelvin64) -
                                      molarEnthalpyOfVaporization /
                                      AtmosPhysicalConstants.MolarGasConstant *
                                      (1d / temperature - inverseBoilingPoint);

        return Math.Exp(logSaturationMoles) * Units.Mole64;
    }

    private static void AddPrecipitationEvent(ushort localVoxelIndex, int gasIndex, Mole moles, Kelvin temp)
    {
        // TODO
    }

    /// <summary>
    ///     Selects a stride coprime with <paramref name="n" /> so that <c>(i * stride) % n</c> is a bijection
    ///     on <c>[0, n)</c>. Then a run of adjacent <c>i</c> values goes approximately equally across the full range.
    ///     The start value from the golden ratio is the usual Fibonacci-hashing selection for an equal distribution.
    ///     The search adds 2 (so the stride stays odd) until the stride is coprime with <paramref name="n" />.
    ///     For the chunk dimensions of this solver, the search stops after a small number of steps.
    /// </summary>
    private static int ChooseStride(int n)
    {
        if (n <= 2)
            return 1;

        int stride = (int)(n * 0.6180339887498949) | 1;
        while (Gcd(stride, n) != 1)
            stride += 2;

        return stride;
    }

    private static int Gcd(int a, int b)
    {
        while (b != 0)
            (a, b) = (b, a % b);

        return a;
    }

    private readonly struct CondensingGas(
        int gasIndex,
        JoulePerMole molarEnthalpyOfVaporization,
        PerKelvin64 inverseBoilingPoint)
    {
        public readonly int GasIndex = gasIndex;
        public readonly JoulePerMole MolarEnthalpyOfVaporization = molarEnthalpyOfVaporization;
        public readonly PerKelvin64 InverseBoilingPoint = inverseBoilingPoint;
    }

    /// <summary>
    ///     Holds the data that the walk of one voxel builds for its condensing gases. Each voxel starts from the
    ///     default value.
    /// </summary>
    private struct VoxelWalk
    {
        /// <summary>
        ///     The number of gases that the equilibrium solve examined. This number also counts the gases that
        ///     condensed nothing.
        /// </summary>
        public int SolvedCount;

        /// <summary>
        ///     The sum of <c>moles × Cv</c> for channels <c>[0, PrefixEnd)</c>, with the walk's deltas added.
        /// </summary>
        public JoulePerKelvin64 Prefix;

        /// <summary>
        ///     The first channel that <see cref="Prefix" /> does not include.
        /// </summary>
        public int PrefixEnd;

        /// <summary>
        ///     For each condensing position from the second solved gas, the sum of <c>moles × Cv</c> for the channels
        ///     above that gas. The field is null until the second solved gas builds it.
        /// </summary>
        public JoulePerKelvin64[]? Suffix;

        /// <summary>
        ///     The voxel's temperature after the condensation so far, as the walk's gases see it. It starts at the
        ///     stored temperature, and the walk validates it at each read.
        /// </summary>
        public Kelvin Temperature;

        /// <summary>
        ///     The latent heat of the condensation so far, <c>Σ n_c · ΔU_vap</c>, in walk order.
        /// </summary>
        public Joule64 ExcessEnergy;

        /// <summary>
        ///     <see langword="true" /> if a gas of the voxel condensed.
        /// </summary>
        public bool Condensed;
    }

    /// <summary>
    ///     Condenses a run of active-air voxels into the staging rows. Each voxel owns its own row and energy entry, so
    ///     runs have no synchronization.
    /// </summary>
    /// <remarks>
    ///     The stride permutes which voxel an index maps to (see <see cref="ChooseStride" />). This permutation
    ///     only balances the work load. The action visits each voxel one time only, so the results do not change.
    /// </remarks>
    private readonly struct ProcessVoxelAction<TCells>(
        TCells cells,
        TransportConfig gases,
        Scalar64 rateFactor,
        CondensingGas[] condensingGases,
        int condensingCount,
        int stride,
        int activeAirCount,
        Scalar64 logReferencePressure,
        Scalar64 gridLogReferenceMoleKelvins,
        CondensationStaging staging) : IParallelRangeAction
        where TCells : struct, IPhaseChangeCells
    {
        public void Invoke(int start, int end)
        {
            var chunk = cells.Open(out ReadOnlySpan<CubicMetre> cellVolumes);
            ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
            ReadOnlySpan<CondensingGas> condensing = condensingGases.AsSpan(0, condensingCount);
            ReadOnlySpan<Kelvin> temperatures = chunk.Temperature;
            bool ownVolumes = cells.HasCellVolumes;
            int gasCount = staging.GasCount;
            ReadOnlySpan<int> gasIds = staging.GasIds.AsSpan(0, gasCount);
            int condensed = 0;
            for (int activeIndex = start; activeIndex < end; activeIndex++)
            {
                int permutedIndex = (int)((long)activeIndex * stride % activeAirCount);
                ushort voxelIndex = activeAir[permutedIndex];

                // A cell with its own volume calculates the log of its own R / V at its first gas that is more than
                // the minimum moles. Thus, a cell with no such gas does not calculate the log. NaN shows that the cell did
                // not calculate the log at this time.
                Scalar64 logReferenceMoleKelvins = ownVolumes ? double.NaN : gridLogReferenceMoleKelvins;

                Span<Mole> deltaRow = staging.Deltas.AsSpan(permutedIndex * gasCount, gasCount);
                ReadOnlySpan<Mole> voxelMoles = staging.Moles.AsSpan(permutedIndex * gasCount, gasCount);
                var walk = new VoxelWalk { Temperature = temperatures[voxelIndex] };
                for (int i = 0; i < condensing.Length; i++)
                {
                    ref readonly var gas = ref condensing[i];
                    Mole gasMoles = voxelMoles[gas.GasIndex];
                    if (gasMoles <= MinimumMolesForCondensation)
                        continue;

                    if (ownVolumes && double.IsNaN(logReferenceMoleKelvins))
                    {
                        PascalPerMoleKelvin pressurePerMoleKelvin =
                            AtmosPhysicalConstants.MolarGasConstant / cellVolumes[voxelIndex];

                        logReferenceMoleKelvins =
                            logReferencePressure - Math.Log(pressurePerMoleKelvin / Units.PascalPerMoleKelvin);
                    }

                    Kelvin temperature = gases.GetValidatedTemp(walk.Temperature);
                    // The Clausius-Clapeyron equation gives the saturation quantity. Vapor that is more than
                    // this quantity can condense.
                    Mole64 saturationMoles = CalculateSaturationMoles(
                        gas.MolarEnthalpyOfVaporization,
                        temperature,
                        gas.InverseBoilingPoint,
                        logReferenceMoleKelvins);

                    // If gasMoles is equal to or less than saturationMoles, condensation is not possible.
                    // This code does not examine special conditions.
                    if (gasMoles <= saturationMoles)
                        continue;

                    CondenseGas(
                        voxelMoles,
                        gasIds,
                        gases,
                        rateFactor,
                        condensingGases,
                        condensingCount,
                        i,
                        voxelIndex,
                        gasMoles,
                        temperature,
                        saturationMoles,
                        logReferenceMoleKelvins,
                        deltaRow,
                        ref walk);
                }

                if (!walk.Condensed)
                    continue;

                staging.Energy[permutedIndex] = walk.ExcessEnergy;
                staging.Condensed[permutedIndex] = true;
                condensed++;
            }

            if (condensed != 0)
                Interlocked.Add(ref staging.CondensedVoxels[0], condensed);
        }
    }

    /// <summary>
    ///     The pooled buffers that hold the staged condensation of one pass, at the active-air position.
    /// </summary>
    private readonly struct CondensationStaging
    {
        /// <summary>
        ///     If the space between two runs has less than this number of positions with no flag, the two runs go into
        ///     one <see cref="AtmosChunkWriter.Apply" /> call. Apply ignores the voxels in that space, and for a short
        ///     space this uses less time than a second call.
        /// </summary>
        private const int MergeGap = 4;

        /// <summary>
        ///     Gets the number of columns, the run length of <see cref="Deltas" /> and <see cref="Moles" />.
        /// </summary>
        internal int GasCount { get; }

        internal CondensationStaging(int activeAirCount, int gasCount)
        {
            GasCount = gasCount;
            int deltaCount = activeAirCount * gasCount;
            Deltas = ArrayPool<Mole>.Shared.Rent(deltaCount);
            Moles = ArrayPool<Mole>.Shared.Rent(deltaCount);
            GasIds = ArrayPool<int>.Shared.Rent(gasCount);
            Energy = ArrayPool<Joule64>.Shared.Rent(activeAirCount);
            Condensed = ArrayPool<bool>.Shared.Rent(activeAirCount);
            CondensedVoxels = ArrayPool<int>.Shared.Rent(1);
            Array.Clear(Deltas, 0, deltaCount);
            Array.Clear(Condensed, 0, activeAirCount);
            CondensedVoxels[0] = 0;
        }

        /// <summary>
        ///     The mole delta of each column, at <c>position · gasCount + column</c>.
        /// </summary>
        internal Mole[] Deltas { get; }

        /// <summary>
        ///     The stored moles of each column before the pass, in the same layout as <see cref="Deltas" />.
        /// </summary>
        /// <remarks>
        ///     <see cref="GatherMolesAction{TCells}" /> fills it before the walks, so the walks read each column through
        ///     the chunk view one time for each range and not one time for each voxel and gas. No code writes the chunk
        ///     until the commit.
        /// </remarks>
        internal Mole[] Moles { get; }

        /// <summary>
        ///     The gas ID of each column.
        /// </summary>
        internal int[] GasIds { get; }

        /// <summary>
        ///     The latent heat of each position. Only flagged positions hold a value. The other positions keep values
        ///     from a previous use of the pooled array.
        /// </summary>
        internal Joule64[] Energy { get; }

        /// <summary>
        ///     For each position, <see langword="true" /> if the voxel condensed.
        /// </summary>
        internal bool[] Condensed { get; }

        /// <summary>
        ///     The number of voxels that condensed, in element 0.
        /// </summary>
        internal int[] CondensedVoxels { get; }

        /// <summary>
        ///     Applies the runs of flagged positions in [<paramref name="start" />, <paramref name="end" />).
        /// </summary>
        /// <remarks>
        ///     Apply ignores a voxel only when its deltas and its energy are all zero. In a merged run, the space
        ///     between two flagged runs has zero deltas. But only flagged positions hold an energy, so the method first
        ///     writes zero to the energy of that space.
        /// </remarks>
        internal void Commit(AtmosChunkWriter writer, int start, int end)
        {
            ReadOnlySpan<bool> condensed = Condensed.AsSpan(0, end);
            int first = condensed[start..].IndexOf(true);
            while (first >= 0)
            {
                int runStart = start + first;
                int runEnd = runStart;
                int next;
                while (true)
                {
                    int off = condensed[runEnd..].IndexOf(false);
                    runEnd = off < 0 ? end : runEnd + off;
                    next = condensed[runEnd..].IndexOf(true);
                    if (next < 0 || next >= MergeGap)
                        break;

                    Energy.AsSpan(runEnd, next).Clear();
                    runEnd += next;
                }

                writer.Apply(runStart, runEnd, GasRows.Interleaved(Deltas, GasCount, GasKey.Column), Energy);

                first = next < 0 ? -1 : runEnd - start + next;
            }
        }

        internal void Return()
        {
            ArrayPool<int>.Shared.Return(CondensedVoxels);
            ArrayPool<bool>.Shared.Return(Condensed);
            ArrayPool<Joule64>.Shared.Return(Energy);
            ArrayPool<int>.Shared.Return(GasIds);
            ArrayPool<Mole>.Shared.Return(Moles);
            ArrayPool<Mole>.Shared.Return(Deltas);
        }
    }

    /// <summary>
    ///     Copies the stored moles of a range of adjacent active-air positions into
    ///     <see cref="CondensationStaging.Moles" />, one column at a time.
    /// </summary>
    private readonly struct GatherMolesAction<TCells>(TCells cells, CondensationStaging staging) : IParallelRangeAction
        where TCells : struct, IPhaseChangeCells
    {
        public void Invoke(int start, int end)
        {
            var chunk = cells.Open(out _);
            ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices[start..end];
            int gasCount = staging.GasCount;
            Span<Mole> moles = staging.Moles.AsSpan(start * gasCount, activeAir.Length * gasCount);
            for (int gas = 0; gas < gasCount; gas++)
            {
                ReadOnlySpan<Mole> column = chunk.ColumnMoles(gas);
                for (int position = 0; position < activeAir.Length; position++)
                    moles[position * gasCount + gas] = column[activeAir[position]];
            }
        }
    }

    /// <summary>
    ///     Commits the staged condensation of a range of adjacent active-air positions.
    /// </summary>
    private readonly struct CommitAction(AtmosChunkWriter writer, CondensationStaging staging) : IParallelRangeAction
    {
        public void Invoke(int start, int end)
        {
            staging.Commit(writer, start, end);
        }
    }
}