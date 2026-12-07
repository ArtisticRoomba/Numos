using System.Buffers;
using Numos.API;
using Numos.CoreSim;
using Numos.Solvers.Transport;
using Numos.Maths;

namespace Numos.Solvers;

/// <summary>
///     Opens the storage that one <see cref="PhaseChangeSolver" /> pass condenses in.
/// </summary>
internal interface IPhaseChangeCells
{
    /// <summary>
    ///     Opens the live view of the chunk or page.
    /// </summary>
    /// <param name="cellVolumes">
    ///     The volume of every cell, indexed by voxel, for a mixture page. Empty for a grid chunk, whose voxels have the
    ///     configured voxel volume.
    /// </param>
    CellStorage Open(out ReadOnlySpan<float> cellVolumes);

    /// <summary>
    ///     Opens the writer that commits the pass.
    /// </summary>
    AtmosChunkWriter BeginWrite();

    /// <summary>
    ///     Gets whether <see cref="Open" /> returns a volume for every cell. Each implementation returns a constant, so
    ///     the JIT drops the branches of the other storage kind.
    /// </summary>
    bool HasCellVolumes { get; }
}

/// <summary>
///     Opens a grid chunk for <see cref="PhaseChangeSolver" />.
/// </summary>
internal readonly struct GridPhaseChangeCells : IPhaseChangeCells
{
    // A value lives for one call of the stage's Solve, so the view never outlives the tick.
    private readonly AtmosSolverChunk _chunk;

    internal GridPhaseChangeCells(AtmosSolverChunk chunk)
    {
        _chunk = chunk;
    }

    public CellStorage Open(out ReadOnlySpan<float> cellVolumes)
    {
        cellVolumes = default;
        return new CellStorage(_chunk);
    }

    public AtmosChunkWriter BeginWrite()
    {
        return _chunk.BeginWrite([]);
    }

    public bool HasCellVolumes => false;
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
///     Applies configured gas condensation and its constant-volume internal-energy change.
/// </summary>
internal static class PhaseChangeSolver
{
    private const int MaximumEquilibriumIterations = 24;

    private const Mole64 MinimumMoleTolerance = 1e-7d;
    private const Scalar64 RelativeMoleTolerance = 1d / (1 << 23);

    /// <summary>
    ///     The vapor amount at or below which a gas does not condense, in moles.
    /// </summary>
    internal const Mole MinimumMolesForCondensation = 0.01f;

    /// <summary>
    ///     The equilibrium condensation left over after a rate-limited step, in moles, at or below which the pass
    ///     condenses the whole equilibrium amount in one run.
    /// </summary>
    private const Mole64 CondensationFactorCutoff = 0.1d;

    // This per-thread buffer holds the suffix sums for the second and later gases that get to the equilibrium solve.
    // A voxel uses the buffer only while its own walk runs on this thread, so no other voxel can use it.
    // It becomes as large as the largest number of condensing gases so far, with a minimum of 16 entries.
    // It uses more time to get a buffer from the pool for each voxel than to calculate the sums that the buffer holds.
    [ThreadStatic]
    private static JoulePerKelvin64[]? _suffixHeatCapacityScratch;

    /// <summary>
    ///     Condenses supersaturated vapor in every active voxel of one chunk or page.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Each voxel is independent, because condensation reads and writes only its own columns, so voxels run in
    ///         parallel. In one voxel, the walk takes the gases in ascending channel order. It keeps its own running
    ///         temperature and moles, so the condensation of gas <c>g</c> warms the gas that gas <c>g+1</c> sees.
    ///         Nothing is stored until the walk ends.
    ///     </para>
    ///     <para>
    ///         The voxel then gets one commit: each gas loses its condensed moles <c>n_c</c>, and the voxel gains
    ///         <c>ΔE′ = Σ n_c · ΔU_vap</c>, summed in double in walk order. The condensate leaves at the voxel's old
    ///         temperature and takes its own sensible heat, and only the latent heat stays, so
    ///         <c>T = T_old + ΔE′ / C_new</c>. The running temperatures of the walk only pick each <c>n_c</c>.
    ///         The condensate leaves the simulation, because Numos has no liquid state yet.
    ///     </para>
    ///     <para>
    ///         The second and later gases that get to the equilibrium solve take the heat capacity of the other gases
    ///         from two sums. A running prefix includes the gases below them, after their condensation. A suffix
    ///         includes the gases above them, which have not changed yet. The cost for each voxel is then linear in the
    ///         gas count.
    ///     </para>
    ///     <para>
    ///         After the first solved gas, the running temperature divides by a float heat capacity sum over every
    ///         channel. After a later gas, it divides by a double sum from the prefix and the suffix. The condensed
    ///         amount of a later gas can therefore differ from a pass that condenses one gas at a time, by up to the
    ///         stopping tolerance of the solve.
    ///     </para>
    /// </remarks>
    /// <param name="cells">The chunk or page whose voxels should be checked for condensation.</param>
    /// <param name="gases">The tables of the run's configuration.</param>
    /// <param name="awakeChunkCount">
    ///     How many chunks or pages the caller dispatches in parallel. Below the worker count, per-voxel parallelism
    ///     here fills idle workers. At or above it, the outer dispatch already fills the workers, so this runs
    ///     sequentially.
    /// </param>
    /// <param name="stepScale">
    ///     The number of default thermal intervals in this run. The rate factor <c>f</c> becomes
    ///     <c>1 - (1 - f)^stepScale</c>, which is the fraction that <paramref name="stepScale" /> default runs
    ///     condense.
    /// </param>
    internal static void Solve<TCells>(TCells cells, TransportConfig gases, int awakeChunkCount, Scalar stepScale)
        where TCells : struct, IPhaseChangeCells
    {
        Scalar64 rateFactor = ScaleRateFactor(gases.CondensationRateFactor, stepScale);
        CellStorage chunk = cells.Open(out _);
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
                if (!gases.TryGetCondensingGas(chunk.GetColumnGasId(gas), out CondensingGasProperties properties))
                    continue;

                condensingGases[condensingCount++] = new CondensingGas(
                    gas, properties.MolarEnthalpyOfVaporization, properties.InverseBoilingPoint);
            }

            if (condensingCount == 0)
                return;

            // Condensing (expensive) voxels cluster spatially, for example in a foggy room or a steam vent.
            // They cluster in the active-air index too, so a run of expensive items would land in a few adjacent
            // grains. A coprime-stride permutation of the work-item index spreads any contiguous run across the whole
            // range before the scheduler hands the items out. It is a bijection over [0, activeAirCount), so every
            // voxel is still visited exactly once.
            int stride = ChooseStride(activeAirCount);
            Scalar64 logReferencePressure = Math.Log(gases.SaturationReferencePressure);
            Scalar64 gridLogReferenceMoleKelvins = logReferencePressure - Math.Log(gases.PressurePerMoleKelvin);

            // The walk stages each voxel's deltas in the writer's interleaved layout, at its active-air position, and
            // flags the voxels that condensed. The commit applies only the runs of flagged positions. Apply reads every
            // column of a voxel before it skips it, and one Apply over the whole chunk cost the thermal boundary
            // benchmark (8 gases, a quarter of the voxels condensing) 0.8% more instructions.
            var staging = new CondensationStaging(activeAirCount, gasCount);
            try
            {
                for (int gas = 0; gas < gasCount; gas++)
                    staging.GasIds[gas] = chunk.GetColumnGasId(gas);

                var gather = new GatherMolesAction<TCells>(cells, staging);
                var action = new ProcessVoxelAction<TCells>(
                    cells, gases, rateFactor, condensingGases, condensingCount, stride, activeAirCount,
                    logReferencePressure, gridLogReferenceMoleKelvins, staging);

                AtmosChunkWriter writer = cells.BeginWrite();

                // See the awakeChunkCount doc above. The stride scatters a run's voxels over the whole active-air
                // list, so the parallel branch commits in a second phase, over contiguous ranges.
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
    ///     the direction of saturation. The caller has found the gas above its saturation amount.
    /// </summary>
    /// <remarks>
    ///     <paramref name="condensingGases" /> holds the chunk's condensing gases in ascending channel order.
    ///     The gases of the voxel share <paramref name="walk" />, which tells this gas to use the first-solve path or
    ///     not. The condensed moles go to <paramref name="deltaRow" /> as a negative delta, and the latent heat goes to
    ///     the walk.
    /// </remarks>
    private static void CondenseGas(
        ReadOnlySpan<Mole> voxelMoles, ReadOnlySpan<int> gasIds, TransportConfig gases, Scalar64 rateFactor,
        CondensingGas[] condensingGases, int condensingCount, int position, ushort voxelIndex, Mole gasMoles,
        Kelvin temperature, Mole64 saturationMoles, Scalar64 logReferenceMoleKelvins, Span<Mole> deltaRow,
        ref VoxelWalk walk)
    {
        ref readonly CondensingGas gas = ref condensingGases[position];
        int gasIndex = gas.GasIndex;

        // The count increases also when this gas condenses nothing. A sequence of such gases thus uses the shared
        // sums below, not a full sweep for each gas.
        bool firstSolve = walk.SolvedCount == 0;
        walk.SolvedCount++;

        // TODO PERF: this line uses doubles for precision, so it cannot use cached values.
        // Examine if the precision is necessary.
        JoulePerMoleKelvin64 molarHeatCapacity = gases.GetMolarHeatCapacityAtConstantVolume(gasIds[gasIndex]);

        JoulePerKelvin64 otherHeatCapacity = firstSolve
            ? CalculateOtherHeatCapacityAtVoxel(voxelMoles, gasIds, gases, gasIndex)
            : SumOtherHeatCapacity(
                voxelMoles, gasIds, gases, condensingGases, condensingCount, position, deltaRow, ref walk);

        // ΔU_vap = ΔH_vap - RT, since the condensed liquid has effectively no volume.
        JoulePerMole molarInternalEnergyOfVaporization = MathF.Max(
            0f,
            gas.MolarEnthalpyOfVaporization -
            AtmosPhysicalConstants.MolarGasConstant * temperature);

        // The moles to condense to reach equilibrium at saturation have no analytical solution.
        // An underestimate is fine, because the rest condenses next run.
        // An overestimate can release enough energy to heat the gas well above the boiling point.
        // That is not physical and must be avoided.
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
        // Once the leftover is small, condense all of it now instead of decaying toward it over many runs.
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

        // The commit adds this delta in float, so the gas keeps exactly gasMoles - molesToCondense.
        deltaRow[gasIndex] = -molesToCondense;
        Mole newMoles = gasMoles - molesToCondense;
        walk.Condensed = true;
        walk.ExcessEnergy += (Mole64)molesToCondense * molarInternalEnergyOfVaporization;

        // The running temperature is (T * C_after + n_condensed * U_vap) / C_after. Dividing before multiplying
        // avoids both C*T overflow and the cancellation of two large energies.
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
            JoulePerKelvin64 newHeatCapacity = otherHeatCapacity + (double)newMoles * molarHeatCapacity;
            if (newHeatCapacity > 0d)
            {
                walk.Temperature = (float)Math.Max(
                    0d,
                    temperature + molesToCondense / newHeatCapacity * molarInternalEnergyOfVaporization);
            }
        }

        // TODO: this temperature is wrong. The liquid should be at the equivalent condensation point.
        // Finding that point needs the Lambert W function to invert the saturation pressure equation.
        // The energy the liquid keeps must also come out of the molar internal energy of vaporization.
        // The error is probably small. It may matter once the liquid simulation starts.
        AddPrecipitationEvent(voxelIndex, gasIndex, molesToCondense, temperature);
    }

    /// <summary>
    ///     Sums the voxel's heat capacity in channel order with <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />,
    ///     with the walk's deltas added to the stored moles.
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
    ///     <paramref name="position" />. The second and later gases that get to the equilibrium solve use this sum.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         In this voxel, only the gases below this gas can be different at this time, because the walk is in
    ///         ascending channel order. A suffix is the sum for the gases above one condensing gas.
    ///         The first call fills the suffix of this gas and of each later condensing gas in one backward pass.
    ///         Those sums stay correct for the remaining part of the walk. The prefix for the gases below this gas
    ///         adds the walk's deltas to the stored moles, so it includes what lower gases left after they condensed.
    ///     </para>
    ///     <para>
    ///         Do not subtract this gas from a voxel total to get this sum. With one dominant vapor, that total is
    ///         so large that the difference loses the heat capacity of a trace gas.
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
            // Each condensing gas after this one has a higher channel index, so the backward pass gets to each of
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
    ///     Finds the remaining vapor amount whose warmed partial pressure equals its saturation pressure.
    ///     A safeguarded Newton solve works in log-mole space.
    ///     Large inventories and saturation pressures then avoid an overflow-prone pressure round trip.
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

        // If condensing takes no energy, all of the excess condenses.
        // This happens only with a very low MolarEnthalpyOfVaporization.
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

            // A valid Newton step normally contracts the bracket faster than bisection.
            // If it hugs one endpoint, also evaluate the retained interval's midpoint.
            // Every iteration then still halves the previous width in the worst case.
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
        // direction of more remaining vapor when it converts the target back to the float-backed simulation state.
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
                                      Math.Log(temperature) -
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

        return Math.Log(remainingMoles) - logSaturationMoles;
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
        // H is the Molar Enthalpy Of Vaporization
        // R is Molar Gas Constant
        // T_2 is current temperature
        // P_2 is the pressure at the current temperature which being above would lead to condensation
        // The code converts this equation to use moles instead of pressure.
        // logReferenceMoleKelvins is log(P_1) - log(R / V), so it holds the first two terms of the log.
        // TODO PERF
        Scalar64 logSaturationMoles = logReferenceMoleKelvins -
                                      Math.Log(temperature) -
                                      molarEnthalpyOfVaporization /
                                      AtmosPhysicalConstants.MolarGasConstant *
                                      (1d / temperature - inverseBoilingPoint);

        return Math.Exp(logSaturationMoles);
    }

    private static void AddPrecipitationEvent(ushort localVoxelIndex, int gasIndex, Mole moles, Kelvin temp)
    {
        // TODO
    }

    /// <summary>
    ///     Picks a stride coprime with <paramref name="n" /> so that <c>(i * stride) % n</c> is a bijection
    ///     over <c>[0, n)</c>. A contiguous run of <c>i</c> then lands roughly evenly across the whole range.
    ///     The golden-ratio-derived starting point is a standard Fibonacci-hashing choice for even spread.
    ///     The search adds 2 (staying odd) until the stride is coprime with <paramref name="n" />.
    ///     For the chunk sizes this solver sees, that takes at most a handful of steps.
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
        int gasIndex, JoulePerMole molarEnthalpyOfVaporization, PerKelvin64 inverseBoilingPoint)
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
        ///     The number of gases that got to the equilibrium solve, also the gases that condensed nothing.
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
        ///     stored temperature and is validated on each read.
        /// </summary>
        public Kelvin Temperature;

        /// <summary>
        ///     The latent heat of the condensation so far, <c>Σ n_c · ΔU_vap</c>, in walk order.
        /// </summary>
        public Joule64 ExcessEnergy;

        /// <summary>
        ///     <see langword="true" /> once a gas of the voxel condensed.
        /// </summary>
        public bool Condensed;
    }

    /// <summary>
    ///     Condenses a run of active-air voxels into the staging rows. Each voxel owns its own row and energy entry, so
    ///     runs need no synchronization.
    /// </summary>
    /// <remarks>
    ///     The stride permutes which voxel an index maps to (see <see cref="ChooseStride" />). This only balances load.
    ///     Every voxel is still visited exactly once, so results are unaffected.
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
            CellStorage chunk = cells.Open(out ReadOnlySpan<CubicMetre> cellVolumes);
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

                // A page cell takes the log of its own R / V at its first gas past the minimum-moles test, so a cell
                // that no gas gets past pays no log. NaN marks the log as not taken yet.
                Scalar64 logReferenceMoleKelvins = ownVolumes ? double.NaN : gridLogReferenceMoleKelvins;

                Span<Mole> deltaRow = staging.Deltas.AsSpan(permutedIndex * gasCount, gasCount);
                ReadOnlySpan<Mole> voxelMoles = staging.Moles.AsSpan(permutedIndex * gasCount, gasCount);
                var walk = new VoxelWalk { Temperature = temperatures[voxelIndex] };
                for (int i = 0; i < condensing.Length; i++)
                {
                    ref readonly CondensingGas gas = ref condensing[i];
                    Mole gasMoles = voxelMoles[gas.GasIndex];
                    if (gasMoles <= MinimumMolesForCondensation)
                        continue;

                    if (ownVolumes && double.IsNaN(logReferenceMoleKelvins))
                    {
                        PascalPerMoleKelvin pressurePerMoleKelvin =
                            AtmosPhysicalConstants.MolarGasConstant / cellVolumes[voxelIndex];

                        logReferenceMoleKelvins = logReferencePressure - Math.Log(pressurePerMoleKelvin);
                    }

                    Kelvin temperature = gases.GetValidatedTemp(walk.Temperature);
                    // Saturation amount from the Clausius-Clapeyron equation. Any vapor above it can condense.
                    Mole64 saturationMoles = CalculateSaturationMoles(
                        gas.MolarEnthalpyOfVaporization, temperature, gas.InverseBoilingPoint, logReferenceMoleKelvins);
                    // At or below saturationMoles condensation is not possible. Special cases are ignored.
                    if (gasMoles <= saturationMoles)
                        continue;

                    CondenseGas(
                        voxelMoles, gasIds, gases, rateFactor, condensingGases, condensingCount, i, voxelIndex, gasMoles,
                        temperature, saturationMoles, logReferenceMoleKelvins, deltaRow, ref walk);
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
    ///     The pooled buffers one pass stages its condensation in, indexed by active-air position.
    /// </summary>
    private readonly struct CondensationStaging
    {
        /// <summary>
        ///     A gap of fewer flagged-off positions than this joins two runs into one
        ///     <see cref="AtmosChunkWriter.Apply" /> call. Apply skips the voxels in
        ///     the gap, which costs less than another call for a short gap.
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
        ///     The stored moles of each column before the pass, laid out as <see cref="Deltas" />.
        /// </summary>
        /// <remarks>
        ///     <see cref="GatherMolesAction{TCells}" /> fills it before the walks, so the walks read each column through
        ///     the chunk view once per range and not once per voxel and gas. Nothing writes the chunk until the commit.
        /// </remarks>
        internal Mole[] Moles { get; }

        /// <summary>
        ///     The gas ID of each column.
        /// </summary>
        internal int[] GasIds { get; }

        /// <summary>
        ///     The latent heat of each position. Only flagged positions hold a value, and the rest is left from earlier
        ///     use of the pooled array.
        /// </summary>
        internal Joule64[] Energy { get; }

        /// <summary>
        ///     Whether the voxel at each position condensed.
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
        ///     Apply skips a voxel only when its deltas and its energy are all zero. A gap inside a merged run has zero
        ///     deltas, but only flagged positions hold an energy, so the method writes the energy of a gap as zero first.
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

                writer.Apply(
                    runStart, runEnd, GasRows.Interleaved(Deltas, GasCount, GasKey.Column), Energy);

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
    ///     Copies the stored moles of a contiguous range of active-air positions into
    ///     <see cref="CondensationStaging.Moles" />, one column at a time.
    /// </summary>
    private readonly struct GatherMolesAction<TCells>(TCells cells, CondensationStaging staging) : IParallelRangeAction
        where TCells : struct, IPhaseChangeCells
    {
        public void Invoke(int start, int end)
        {
            CellStorage chunk = cells.Open(out _);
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
    ///     Commits the staged condensation of a contiguous range of active-air positions.
    /// </summary>
    private readonly struct CommitAction(AtmosChunkWriter writer, CondensationStaging staging) : IParallelRangeAction
    {
        public void Invoke(int start, int end)
        {
            staging.Commit(writer, start, end);
        }
    }
}
