using System.Buffers;
using CommunityToolkit.HighPerformance.Helpers;
using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Applies configured gas condensation and its constant-volume internal-energy change.
/// </summary>
internal sealed class PhaseChangeSolver
{
    private const int MaximumEquilibriumIterations = 24;
    private const Mole64 MinimumMoleTolerance = 1e-7d;
    private const Scalar64 RelativeMoleTolerance = 1d / (1 << 23);

    // This per-thread buffer holds the suffix sums for the second and later gases that get to the equilibrium solve.
    // A voxel uses the buffer only while its own walk runs on this thread, so no other voxel can use it.
    // It becomes as large as the largest number of condensing gases so far, with a minimum of 16 entries.
    // It uses more time to get a buffer from the pool for each voxel than to calculate the sums that the buffer holds.
    [ThreadStatic]
    private static JoulePerKelvin64[]? _suffixHeatCapacityScratch;

    /// <summary>
    ///     Condenses supersaturated vapor in every active voxel of one chunk.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Each voxel is independent, because condensation reads and writes only its own <see cref="AtmosChunk" />
    ///         column, so voxels run in parallel.
    ///         In one voxel, the solver processes the gases in ascending channel order, as a fully sequential
    ///         pass does.
    ///         The condensation of gas <c>g</c> can change the voxel temperature before gas <c>g+1</c> reads it.
    ///     </para>
    ///     <para>
    ///         The first gas in a voxel that gets to the equilibrium solve runs as it does when it is the only
    ///         condensing gas.
    ///         A voxel where not more than one gas gets that far is thus bit-identical to a pass that processes one gas
    ///         at a time.
    ///     </para>
    ///     <para>
    ///         Later gases in the voxel get the heat capacity of the other gases from two sums. A running prefix
    ///         includes the gases below them. A suffix includes the gases above them, from before those gases can
    ///         change. The cost for each voxel is then linear in the gas count.
    ///     </para>
    ///     <para>
    ///         These later gases also calculate the heat capacity after condensation in double precision. Their
    ///         temperature can be different from a one-gas-at-a-time pass by a rounding error. Their remaining
    ///         moles can be different by not more than the stopping tolerance of the equilibrium solve.
    ///     </para>
    /// </remarks>
    /// <param name="chunk">The chunk whose voxels should be checked for condensation.</param>
    /// <param name="config">The solver settings captured for this tick.</param>
    /// <param name="awakeChunkCount">
    ///     How many awake, gas-bearing chunks <see cref="ThermodynamicsSolver" /> is dispatching this tick.
    ///     Below worker count, per-voxel parallelism here helps fill idle workers.
    ///     At or above it, the outer per-chunk dispatch already saturates the pool, so this runs sequentially.
    /// </param>
    /// <param name="cellVolumes">
    ///     Optional volume of every voxel, indexed by local voxel index. Standalone mixture pages pass it so each
    ///     cell condenses at its own <c>R / V</c>. Null uses the configured voxel volume for every voxel.
    /// </param>
    /// <param name="stepScale">
    ///     The number of default thermal intervals in this run. The rate factor <c>f</c> becomes
    ///     <c>1 - (1 - f)^stepScale</c>, which is the fraction that <paramref name="stepScale" /> default runs
    ///     condense.
    /// </param>
    internal void Solve(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, int awakeChunkCount, CubicMetre[]? cellVolumes = null,
        Scalar stepScale = 1f)
    {
        Scalar64 rateFactor = ScaleRateFactor(config.CondensationRateFactor, stepScale);
        if (rateFactor <= 0d || chunk.ActiveAirCount == 0)
            return;

        int gasCount = chunk.ActiveGasCount;
        if (gasCount == 0)
            return;

        CondensingGas[] condensingGases = ArrayPool<CondensingGas>.Shared.Rent(gasCount);
        int condensingCount = 0;
        try
        {
            for (int gas = 0; gas < gasCount; gas++)
            {
                int gasId = chunk.ActiveGases[gas].GasId;
                if (!config.TryGetGasProperties(gasId, out var properties) || !properties.CondensationEnabled)
                    continue;

                if (!AtmosSolverMath.IsFinitePositive(properties.BoilingPoint) ||
                    !AtmosSolverMath.IsFinitePositive(properties.MolarEnthalpyOfVaporization))
                    continue;

                condensingGases[condensingCount++] =
                    new CondensingGas(gas, properties, 1d / properties.BoilingPoint);
            }

            if (condensingCount == 0)
                return;

            // Condensing (expensive) voxels cluster spatially, for example in a foggy room or a steam vent.
            // They cluster in ActiveAirIndices too, so a run of expensive items would land in a few adjacent grains.
            // A coprime-stride permutation of the work-item index spreads any contiguous run across the whole range
            // before ParallelPhase hands the items out.
            // It is a bijection over [0, ActiveAirCount), so every voxel is still visited exactly once.
            int stride = ChooseStride(chunk.ActiveAirCount);
            var action = new ProcessVoxelAction(
                chunk, config, rateFactor, condensingGases, condensingCount, stride, cellVolumes);

            // See the awakeChunkCount doc above.
            // Add per-voxel parallelism only when ThermodynamicsSolver's per-chunk dispatch leaves workers idle.
            int workerCount = ParallelPhase.WorkerCount;
            if (awakeChunkCount < workerCount)
            {
                ParallelPhase.Run(chunk.ActiveAirCount, action);
            }
            else
            {
                for (int activeIndex = 0; activeIndex < chunk.ActiveAirCount; activeIndex++)
                    action.Invoke(activeIndex);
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
    ///     the direction of saturation.
    /// </summary>
    /// <remarks>
    ///     <paramref name="condensingGases" /> holds the chunk's condensing gases in ascending channel order.
    ///     The gases of the voxel share <paramref name="walk" />, which tells this gas to use the first-solve path or
    ///     not.
    /// </remarks>
    private static void ProcessVoxelForGas(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, Scalar64 rateFactor, CondensingGas[] condensingGases,
        int condensingCount, int position, ushort voxelIndex, PascalPerMoleKelvin pressurePerMoleKelvin,
        ref VoxelWalk walk)
    {
        ref readonly CondensingGas gas = ref condensingGases[position];
        int gasIndex = gas.GasIndex;
        Mole gasMoles = chunk.ActiveGases[gasIndex].Moles[voxelIndex];
        if (gasMoles <= AtmosSolverConstants.MinimumMolesForCondensation)
            return;

        GasProperties properties = gas.Properties;
        PerKelvin64 inverseBoilingPoint = gas.InverseBoilingPoint;
        Kelvin temperature = config.GetValidatedTemp(chunk.Temperature[voxelIndex]);
        // Saturation amount from the Clausius-Clapeyron equation. Any vapor above it can condense.
        Mole64 saturationMoles = CalculateSaturationMoles(
            config, properties, temperature, inverseBoilingPoint, pressurePerMoleKelvin);
        // At or below saturationMoles condensation is not possible. Special cases are ignored.
        if (gasMoles <= saturationMoles)
            return;

        // The count increases also when this gas condenses nothing. A sequence of such gases thus uses the shared
        // sums below, not a full sweep for each gas.
        bool firstSolve = walk.SolvedCount == 0;
        walk.SolvedCount++;

        // TODO PERF: this line uses doubles for precision, so it cannot use cached values.
        // Examine if the precision is necessary.
        JoulePerMoleKelvin64 molarHeatCapacity =
            config.GetMolarHeatCapacityAtConstantVolume(chunk.ActiveGases[gasIndex].GasId);

        JoulePerKelvin64 otherHeatCapacity = firstSolve
            ? CalculateOtherHeatCapacityAtVoxel(chunk, config, gasIndex, voxelIndex)
            : SumOtherHeatCapacity(chunk, config, condensingGases, condensingCount, position, voxelIndex, ref walk);

        // ΔU_vap = ΔH_vap - RT, since the condensed liquid has effectively no volume.
        JoulePerMole molarInternalEnergyOfVaporization = MathF.Max(
            0f,
            properties.MolarEnthalpyOfVaporization -
            AtmosPhysicalConstants.MolarGasConstant * temperature);

        // The moles to condense to reach equilibrium at saturation have no analytical solution.
        // An underestimate is fine, because the rest condenses next tick.
        // An overestimate can release enough energy to heat the gas well above the boiling point.
        // That is not physical and must be avoided.
        Mole64 equilibriumRemainingMoles = CalculateEquilibriumRemainingMoles(
            config,
            gasMoles,
            temperature,
            saturationMoles,
            molarInternalEnergyOfVaporization,
            properties,
            inverseBoilingPoint,
            pressurePerMoleKelvin,
            molarHeatCapacity,
            otherHeatCapacity);

        Mole64 equilibriumCondensedMoles = gasMoles - equilibriumRemainingMoles;
        // The condensation factor gives an exponential decay of equilibriumCondensedMoles.
        Mole64 initialMolesToCondense = equilibriumCondensedMoles * rateFactor;
        // Once the leftover is small, condense all of it now instead of decaying toward it over many ticks.
        if (equilibriumCondensedMoles - initialMolesToCondense <= AtmosSolverConstants.CondensationFactorCutoff)
            initialMolesToCondense = equilibriumCondensedMoles;

        Mole64 targetRemainingMoles = gasMoles - Math.Min(gasMoles, initialMolesToCondense);

        Mole remainingMoles = (float)targetRemainingMoles;
        if (remainingMoles < targetRemainingMoles)
            remainingMoles = MathF.BitIncrement(remainingMoles);

        remainingMoles = Math.Clamp(remainingMoles, 0f, gasMoles);

        Mole molesToCondense = gasMoles - remainingMoles;
        if (molesToCondense <= 0f)
            return;

        if (firstSolve)
        {
            ApplyCondensation(
                chunk,
                config,
                gasIndex,
                voxelIndex,
                temperature,
                remainingMoles,
                molesToCondense,
                molarInternalEnergyOfVaporization,
                pressurePerMoleKelvin);
        }
        else
        {
            ApplyCondensationDeferringCaches(
                chunk,
                gasIndex,
                voxelIndex,
                temperature,
                remainingMoles,
                molesToCondense,
                molarInternalEnergyOfVaporization,
                molarHeatCapacity,
                otherHeatCapacity);

            walk.CachesStale = true;
        }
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
    ///         reads the live moles, so it includes what lower gases left after they condensed.
    ///     </para>
    ///     <para>
    ///         Do not subtract this gas from a voxel total to get this sum. With one dominant vapor, that total is
    ///         so large that the difference loses the heat capacity of a trace gas.
    ///     </para>
    /// </remarks>
    private static JoulePerKelvin64 SumOtherHeatCapacity(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config, CondensingGas[] condensingGases, int condensingCount,
        int position, ushort voxelIndex, ref VoxelWalk walk)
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
            for (int gas = chunk.ActiveGasCount - 1; gas > gasIndex; gas--)
            {
                if (condensingGases[next].GasIndex == gas)
                {
                    suffix[next] = above;
                    next--;
                }

                Mole moles = chunk.ActiveGases[gas].Moles[voxelIndex];
                if (moles <= 0f)
                    continue;

                above += (double)moles * config.GetMolarHeatCapacityAtConstantVolume(chunk.ActiveGases[gas].GasId);
            }

            suffix[position] = above;
            walk.Suffix = suffix;
        }

        JoulePerKelvin64 below = walk.Prefix;
        for (int gas = walk.PrefixEnd; gas < gasIndex; gas++)
        {
            Mole moles = chunk.ActiveGases[gas].Moles[voxelIndex];
            if (moles <= 0f)
                continue;

            below += (double)moles * config.GetMolarHeatCapacityAtConstantVolume(chunk.ActiveGases[gas].GasId);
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
        AtmosSolverConfigSnapshot config, Mole64 gasMoles,
        Kelvin64 initialTemperature, Mole64 initialSaturationMoles,
        JoulePerMole64 molarInternalEnergyOfVaporization, GasProperties properties,
        PerKelvin64 inverseBoilingPoint, PascalPerMoleKelvin pressurePerMoleKelvin,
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
                config,
                gasMoles,
                initialTemperature,
                initialTotalHeatCapacity,
                otherHeatCapacity,
                molarHeatCapacity,
                molarInternalEnergyOfVaporization,
                properties,
                inverseBoilingPoint,
                pressurePerMoleKelvin,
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
                    config,
                    gasMoles,
                    initialTemperature,
                    initialTotalHeatCapacity,
                    otherHeatCapacity,
                    molarHeatCapacity,
                    molarInternalEnergyOfVaporization,
                    properties,
                    inverseBoilingPoint,
                    pressurePerMoleKelvin,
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

        // upperBound is the supersaturated side of the bracket. ProcessVoxelForGas also rounds the target in the
        // direction of more remaining vapor when it converts the target back to the float-backed simulation state.
        return upperBound;
    }

    private static Scalar64 CalculateSaturationLogResidual(
        AtmosSolverConfigSnapshot config,
        Mole64 gasMoles, Kelvin64 initialTemperature, JoulePerKelvin64 initialTotalHeatCapacity,
        JoulePerKelvin64 otherHeatCapacity, JoulePerMoleKelvin64 molarHeatCapacity,
        JoulePerMole64 molarInternalEnergyOfVaporization, GasProperties properties,
        PerKelvin64 inverseBoilingPoint, PascalPerMoleKelvin pressurePerMoleKelvin, Mole64 remainingMoles,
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

        Scalar64 logSaturationMoles = Math.Log(config.SaturationReferencePressure) -
                                      Math.Log(pressurePerMoleKelvin) -
                                      Math.Log(temperature) -
                                      properties.MolarEnthalpyOfVaporization /
                                      AtmosPhysicalConstants.MolarGasConstant *
                                      (1d / temperature - inverseBoilingPoint);

        KelvinPerMole64 temperatureDerivative = -molarInternalEnergyOfVaporization *
                                                initialTotalHeatCapacity /
                                                (remainingHeatCapacity * remainingHeatCapacity);

        PerKelvin64 saturationLogTemperatureDerivative =
            properties.MolarEnthalpyOfVaporization /
            (AtmosPhysicalConstants.MolarGasConstant * temperature * temperature) -
            1d / temperature;

        residualDerivative = 1d / remainingMoles -
                             saturationLogTemperatureDerivative * temperatureDerivative;

        return Math.Log(remainingMoles) - logSaturationMoles;
    }

    private static JoulePerKelvin64 CalculateOtherHeatCapacityAtVoxel(
        AtmosChunk chunk,
        AtmosSolverConfigSnapshot config, int excludedGasIndex, ushort voxelIndex)
    {
        JoulePerKelvin64 totalHeatCapacity = 0d;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
        {
            if (gas == excludedGasIndex)
                continue;

            Mole moles = chunk.ActiveGases[gas].Moles[voxelIndex];
            if (moles <= 0f)
                continue;

            totalHeatCapacity += (double)moles *
                                 config.GetMolarHeatCapacityAtConstantVolume(chunk.ActiveGases[gas].GasId);
        }

        return totalHeatCapacity;
    }

    private static Mole64 CalculateSaturationMoles(
        AtmosSolverConfigSnapshot config,
        GasProperties properties, Kelvin64 temperature, PerKelvin64 inverseBoilingPoint,
        PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        // Clausius-Clapeyron equation for saturation vapor pressure:
        // P_2 = P_1 \exp{\frac{\Delta H_{vap}}{R}\left( \frac{1}{T_1} - \frac{1}{T_2} \right)}
        // P_1 is SaturationReferencePressure and T_1 is the gas's BoilingPoint at that pressure
        // H is the Molar Enthalpy Of Vaporization
        // R is Molar Gas Constant
        // T_2 is current temperature
        // P_2 is the pressure at the current temperature which being above would lead to condensation
        // The code converts this equation to use moles instead of pressure.
        // TODO PERF
        Scalar64 logSaturationMoles = Math.Log(config.SaturationReferencePressure) -
                                      Math.Log(pressurePerMoleKelvin) -
                                      Math.Log(temperature) -
                                      properties.MolarEnthalpyOfVaporization /
                                      AtmosPhysicalConstants.MolarGasConstant *
                                      (1d / temperature - inverseBoilingPoint);

        return Math.Exp(logSaturationMoles);
    }

    private static void ApplyCondensation(
        AtmosChunk chunk, AtmosSolverConfigSnapshot config,
        int gasIndex, ushort voxelIndex, Kelvin temperature, Mole remainingMoles,
        Mole condensedMoles, JoulePerMole molarInternalEnergyOfVaporization,
        PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        chunk.ActiveGases[gasIndex].Moles[voxelIndex] = remainingMoles;

        JoulePerKelvin newHeatCapacity = AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, chunk, voxelIndex);
        chunk.TotalHeatCapacity[voxelIndex] = newHeatCapacity;
        if (newHeatCapacity > 0f)
        {
            // Algebraically this is (T*C_remaining + n_condensed*U_vap) / C_remaining.
            // Dividing before multiplying avoids both C*T overflow and the cancellation of two large energies.
            chunk.Temperature[voxelIndex] = MathF.Max(
                0f,
                temperature + condensedMoles / newHeatCapacity * molarInternalEnergyOfVaporization);
        }

        chunk.TotalPressure[voxelIndex] =
            AtmosSolverMath.CalculatePressureAtVoxel(config, pressurePerMoleKelvin, chunk, voxelIndex);

        // TODO: this temperature is wrong. The liquid should be at the equivalent condensation point.
        // Finding that point needs the Lambert W function to invert the saturation pressure equation.
        // The energy the liquid keeps must also come out of the molar internal energy of vaporization.
        // The error is probably small. It may matter once the liquid simulation starts.
        AddPrecipitationEvent(voxelIndex, gasIndex, condensedMoles, temperature);
    }

    /// <summary>
    ///     Applies the condensation of the second or a later solved gas in a voxel.
    /// </summary>
    /// <remarks>
    ///     The temperature changes immediately, because the next gas reads it.
    ///     <see cref="AtmosChunk.TotalHeatCapacity" /> and <see cref="AtmosChunk.TotalPressure" /> stay incorrect
    ///     until <see cref="ProcessVoxelAction" /> writes them again after the last gas of the voxel. Nothing in the
    ///     walk reads them. The pressure write also does the vacuum check that <see cref="ApplyCondensation" /> does
    ///     for each gas. When a voxel is empty, each later gas returns at the minimum-moles test, so the vacuum check
    ///     at the end gives the same result.
    /// </remarks>
    private static void ApplyCondensationDeferringCaches(
        AtmosChunk chunk, int gasIndex, ushort voxelIndex, Kelvin temperature, Mole remainingMoles,
        Mole condensedMoles, JoulePerMole molarInternalEnergyOfVaporization, JoulePerMoleKelvin64 molarHeatCapacity,
        JoulePerKelvin64 otherHeatCapacity)
    {
        chunk.ActiveGases[gasIndex].Moles[voxelIndex] = remainingMoles;

        JoulePerKelvin64 newHeatCapacity = otherHeatCapacity + (double)remainingMoles * molarHeatCapacity;
        if (newHeatCapacity > 0d)
        {
            // This line divides before it multiplies, as ApplyCondensation does.
            chunk.Temperature[voxelIndex] = (float)Math.Max(
                0d,
                temperature + condensedMoles / newHeatCapacity * molarInternalEnergyOfVaporization);
        }

        // See the TODO in ApplyCondensation about the liquid's temperature.
        AddPrecipitationEvent(voxelIndex, gasIndex, condensedMoles, temperature);
    }

    private static void AddPrecipitationEvent(ushort LocalVoxelIndex, int gasIndex, Mole moles, Kelvin temp)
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

    private readonly record struct CondensingGas(int GasIndex, GasProperties Properties, PerKelvin64 InverseBoilingPoint);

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
        ///     The sum of <c>moles × Cv</c> for channels <c>[0, PrefixEnd)</c>, read from the live moles.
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
        ///     <see langword="true" /> if a later solved gas condensed and did not write the heat capacity and pressure
        ///     caches of the voxel again.
        /// </summary>
        public bool CachesStale;
    }

    /// <summary>
    ///     One work item per active-air voxel. Each voxel owns its own <see cref="AtmosChunk" /> columns
    ///     (moles, temperature, heat capacity, pressure). Distinct voxels never write the same slot,
    ///     so workers need no synchronization.
    ///     <paramref name="stride" /> permutes which voxel a work-item index maps to (see <see cref="ChooseStride" />).
    ///     This only balances load. Every voxel is still visited exactly once, so results are unaffected.
    /// </summary>
    private readonly struct ProcessVoxelAction(
        AtmosChunk chunk,
        AtmosSolverConfigSnapshot config,
        Scalar64 rateFactor,
        CondensingGas[] condensingGases,
        int condensingCount,
        int stride,
        CubicMetre[]? cellVolumes) : IAction
    {
        public void Invoke(int activeIndex)
        {
            int permutedIndex = (int)((long)activeIndex * stride % chunk.ActiveAirCount);
            ushort voxelIndex = chunk.ActiveAirIndices[permutedIndex];
            PascalPerMoleKelvin pressurePerMoleKelvin = cellVolumes == null
                ? config.PressurePerMoleKelvin
                : AtmosPhysicalConstants.MolarGasConstant / cellVolumes[voxelIndex];
            var walk = new VoxelWalk();
            for (int i = 0; i < condensingCount; i++)
            {
                ProcessVoxelForGas(
                    chunk, config, rateFactor, condensingGases, condensingCount, i, voxelIndex, pressurePerMoleKelvin,
                    ref walk);
            }

            if (!walk.CachesStale)
                return;

            // The two writes are full float sums of the live moles, as ApplyCondensation writes them.
            // The pressure call also sets an empty voxel to vacuum.
            // The prefix and suffix of the walk are double sums that do not include all of its condensation, so they
            // cannot replace these sums.
            chunk.TotalHeatCapacity[voxelIndex] = AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, chunk, voxelIndex);
            chunk.TotalPressure[voxelIndex] =
                AtmosSolverMath.CalculatePressureAtVoxel(config, pressurePerMoleKelvin, chunk, voxelIndex);
        }
    }
}