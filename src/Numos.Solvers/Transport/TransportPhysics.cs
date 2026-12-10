using System.Runtime.CompilerServices;
using Magnitudo;
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Gives the conduction, bulk-flow, and diffusion rules that the Numos transport stages use.
/// </summary>
/// <remarks>
///     Each member is pure. The arithmetic, with the operation order and rounding, is part of each contract.
///     A custom stage that must have the same transport results as Numos calls these members and receives the
///     same bits.
/// </remarks>
public static class TransportPhysics
{
    /// <summary>
    ///     Returns the thermal conductance between two cells: the configured conductance, with a limit of
    ///     <c>C1·C2 / (C1 + C2)</c>.
    /// </summary>
    /// <param name="firstHeatCapacity">The first cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="secondHeatCapacity">The second cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="thermalConductance">The configured conductance of one step, in joules per kelvin (J/K).</param>
    /// <returns>The capped conductance, in joules per kelvin (J/K).</returns>
    /// <remarks>
    ///     The cap is the conductance that equalizes the two temperatures in one step, so a transfer cannot go past
    ///     the equilibrium. The result is symmetric in the two heat capacities, bit for bit, because the method first
    ///     puts them in order with <see cref="MathF.Min" /> and <see cref="MathF.Max" />.
    /// </remarks>
    [return: Quantity("heatCapacity")]
    public static JoulePerKelvin LimitThermalConductance(
        [Quantity("heatCapacity")] JoulePerKelvin firstHeatCapacity,
        [Quantity("heatCapacity")] JoulePerKelvin secondHeatCapacity,
        [Quantity("heatCapacity")] JoulePerKelvin thermalConductance)
    {
        JoulePerKelvin smallerHeatCapacity = MathF.Min(firstHeatCapacity, secondHeatCapacity);
        JoulePerKelvin largerHeatCapacity = MathF.Max(firstHeatCapacity, secondHeatCapacity);
        JoulePerKelvin equilibriumConductance = smallerHeatCapacity / (1f + smallerHeatCapacity / largerHeatCapacity);
        return MathF.Min(thermalConductance, equilibriumConductance);
    }

    /// <summary>
    ///     Returns the scale of a conduction edge in one Jacobi step: <c>min(1, C1 / ΣG1, C2 / ΣG2)</c>.
    /// </summary>
    /// <param name="firstHeatCapacity">The first cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="firstIncidentConductance">
    ///     The sum of the limited conductances of each edge at the first cell, in joules per kelvin (J/K). It must be
    ///     positive.
    /// </param>
    /// <param name="secondHeatCapacity">The second cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="secondIncidentConductance">
    ///     The sum of the limited conductances of each edge at the second cell, in joules per kelvin (J/K). It must be
    ///     positive.
    /// </param>
    /// <returns>The scale, from 0 to 1.</returns>
    /// <remarks>
    ///     Each edge of a step reads the temperatures from before the step. The scale limits the total scaled
    ///     conductance of each cell to its heat capacity, so no cell can go past the mean of its neighbors. The edge
    ///     uses the smaller of its two cell scales, so the heat that it moves stays equal and opposite at the two ends.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Quantity("dimensionless64")]
    public static Scalar64 ConductionStepScale(
        [Quantity("heatCapacity")] JoulePerKelvin firstHeatCapacity,
        [Quantity("heatCapacity64")] JoulePerKelvin64 firstIncidentConductance,
        [Quantity("heatCapacity")] JoulePerKelvin secondHeatCapacity,
        [Quantity("heatCapacity64")] JoulePerKelvin64 secondIncidentConductance)
    {
        return Math.Min(
            1d,
            Math.Min(
                firstHeatCapacity / firstIncidentConductance,
                secondHeatCapacity / secondIncidentConductance));
    }

    /// <summary>
    ///     Returns the heat that one conduction edge moves from the first cell to the second in one step,
    ///     <c>s · G · (T1 − T2)</c>.
    /// </summary>
    /// <param name="stepScale">The edge's <see cref="ConductionStepScale" />.</param>
    /// <param name="conductance">The edge's <see cref="LimitThermalConductance" />, in joules per kelvin (J/K).</param>
    /// <param name="firstTemperature">The first cell's temperature, in kelvins (K).</param>
    /// <param name="secondTemperature">The second cell's temperature, in kelvins (K).</param>
    /// <returns>
    ///     The heat, in joules (J). It is negative when the second cell is hotter. Subtract it from the first cell and
    ///     add it to the second.
    /// </returns>
    /// <remarks>
    ///     The method multiplies left to right in double precision, after the temperature difference.
    /// </remarks>
    [return: Quantity("energy64")]
    public static Joule64 ConductedHeat(
        [Quantity("dimensionless64")] Scalar64 stepScale,
        [Quantity("heatCapacity")] JoulePerKelvin conductance,
        [Quantity("temperature")] Kelvin firstTemperature,
        [Quantity("temperature")] Kelvin secondTemperature)
    {
        return stepScale * conductance * ((double)firstTemperature - secondTemperature);
    }

    /// <summary>
    ///     Returns the moles that pressure-driven bulk flow moves from an upstream cell in one step: the pressure
    ///     difference times the bulk-flow coefficient, as moles at the upstream temperature.
    /// </summary>
    /// <param name="bulkFlowCoefficient">The fraction of the pressure difference that moves in one step.</param>
    /// <param name="pressureDelta">The upstream pressure minus the downstream pressure, in pascals (Pa).</param>
    /// <param name="validatedUpstreamTemperature">
    ///     The upstream temperature, in kelvins (K), after <see cref="AtmosConfigSnapshot.GetValidatedTemp" />.
    /// </param>
    /// <param name="pressurePerMoleKelvin">
    ///     The face's <c>R/V</c>, in pascals per mole-kelvin (Pa/(mol·K)). The legacy stages take <c>R/V_f</c> on a
    ///     face between two voxels, with the face volume <c>V_f = min(V_a, V_b, V)</c>. An explicit link takes
    ///     <see cref="FacePressurePerMoleKelvin" /> of its two gas volumes. Into void, it is the upstream cell's own
    ///     <c>R/V</c>.
    /// </param>
    /// <returns>The moles that move, in moles (mol). The value is zero or more.</returns>
    /// <remarks>
    ///     The method limits the coefficient to 0.5, so a transfer moves the moles of half the pressure difference
    ///     or less.
    ///     A difference that is zero, negative, or NaN moves nothing.
    /// </remarks>
    [return: Quantity("amount")]
    public static Mole BulkFlowMoles(
        [Quantity("dimensionless")] Scalar bulkFlowCoefficient,
        [Quantity("pressure")] Pascal pressureDelta,
        [Quantity("temperature")] Kelvin validatedUpstreamTemperature,
        [Quantity("pressurePerMoleKelvin")] PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        if (pressureDelta <= 0f)
            return 0f;

        Scalar cappedCoefficient = MathF.Min(bulkFlowCoefficient, 0.5f);
        Pascal transfer = pressureDelta * cappedCoefficient;
        if (transfer <= 0f || float.IsNaN(transfer))
            return 0f;

        PascalPerMole denominator = pressurePerMoleKelvin * validatedUpstreamTemperature;
        return transfer / denominator;
    }

    /// <summary>
    ///     Returns the <c>R/V</c> that <see cref="BulkFlowMoles" /> takes for an explicit link between two cells: the
    ///     mean of the two cells' <c>R/V</c>.
    /// </summary>
    /// <param name="first">The first cell's <c>R/V</c>, in pascals per mole-kelvin (Pa/(mol·K)).</param>
    /// <param name="second">The second cell's <c>R/V</c>, in pascals per mole-kelvin (Pa/(mol·K)).</param>
    /// <returns>The face's <c>R/V</c>, in pascals per mole-kelvin (Pa/(mol·K)).</returns>
    /// <remarks>
    ///     <para>
    ///         Moving <c>Δn</c> moles at temperature <c>T</c> from cell 1 to cell 2 closes their pressure difference by
    ///         <c>Δn · R · T · (1/V1 + 1/V2)</c>. That is <c>Δn · T</c> times twice the mean of the two <c>R/V</c>,
    ///         so a coefficient of 0.5 in <see cref="BulkFlowMoles" /> equalizes the pair in one step. The mean of the
    ///         two <c>R/V</c> is <c>R/V_h</c>, with <c>V_h</c> the harmonic mean of the two volumes.
    ///     </para>
    ///     <para>
    ///         Two cells with the same <c>R/V</c> get that value back with no rounding error. The result is the same
    ///         bits in both argument orders.
    ///     </para>
    /// </remarks>
    [return: Quantity("pressurePerMoleKelvin")]
    public static PascalPerMoleKelvin FacePressurePerMoleKelvin(
        [Quantity("pressurePerMoleKelvin")] PascalPerMoleKelvin first,
        [Quantity("pressurePerMoleKelvin")] PascalPerMoleKelvin second)
    {
        return (first + second) * 0.5f;
    }

    /// <summary>
    ///     Returns the moles of one gas that a source voxel sends to each neighbor in one diffusion step,
    ///     <c>D · f · n · Δt</c>, with a limit of <c>n / 7</c>.
    /// </summary>
    /// <param name="diffusivity">The gas's reference diffusivity, in square metres per second (m²/s).</param>
    /// <param name="environmentFactor">
    ///     The source voxel's environment factor, in inverse square metres (1/m²). It scales the reference diffusivity
    ///     to the voxel's temperature and pressure, divided by the square of the voxel edge.
    /// </param>
    /// <param name="sourceMoles">The source voxel's positive moles of the gas, in moles (mol).</param>
    /// <param name="deltaTime">The time of the step, in seconds (s).</param>
    /// <returns>The moles sent to each neighbor, in moles (mol).</returns>
    /// <remarks>
    ///     A voxel can send a maximum of one seventh of a gas to each of its six neighbors, and keeps the remaining
    ///     seventh. Thus, the debit cannot be more than the moles of the voxel. The two cells of a face across a
    ///     chunk boundary call this method, and the operation order here makes them agree bit for bit.
    /// </remarks>
    [return: Quantity("amount")]
    public static Mole DiffusedMoles(
        [Quantity("diffusivity")] SquareMetrePerSecond diffusivity,
        [Quantity("inverseArea")] PerSquareMetre environmentFactor,
        [Quantity("amount")] Mole sourceMoles,
        [Quantity("seconds")] Second deltaTime)
    {
        PerSecond diffusionConstant = diffusivity * environmentFactor;
        Mole molesDiffused = diffusionConstant * sourceMoles * deltaTime;
        if (molesDiffused * 7 > sourceMoles)
            molesDiffused = sourceMoles / 7;

        return molesDiffused;
    }

    /// <summary>
    ///     Returns how much faster than the reference gas a gas effuses through a narrow opening, by Graham's law:
    ///     <c>f = √(M_ref / M)</c>.
    /// </summary>
    /// <param name="molarMass">The gas's molar mass, in kilograms per mole (kg/mol).</param>
    /// <param name="referenceMolarMass">The reference molar mass, in kilograms per mole (kg/mol).</param>
    /// <returns>
    ///     The factor. It is more than 1 for a gas that is lighter than the reference gas, and less than 1 for a
    ///     heavier gas. It is 1, with no rounding error, when the two masses are equal, and also when one mass or the
    ///     result is not finite and positive.
    /// </returns>
    /// <remarks>
    ///     Give the factor to <see cref="EffectiveFaceFactor" />. Only the gas changes the factor, so a stage
    ///     calculates it one time for each gas and run, not for each face.
    /// </remarks>
    [return: Quantity("dimensionless")]
    public static Scalar GrahamFactor(
        [Quantity("molarMass")] KilogramPerMole molarMass,
        [Quantity("molarMass")] KilogramPerMole referenceMolarMass)
    {
        if (!FloatMath.IsFinitePositive(molarMass) || !FloatMath.IsFinitePositive(referenceMolarMass))
            return 1f;

        Scalar factor = MathF.Sqrt(referenceMolarMass / molarMass);
        return FloatMath.IsFinitePositive(factor) ? factor : 1f;
    }

    /// <summary>
    ///     Returns the fraction of an open face's transfer that one gas receives through a face that is not fully
    ///     open: <c>k_eff = f·k / (f·k + 1 − k)</c>.
    /// </summary>
    /// <param name="faceFactor">
    ///     The face factor <c>k</c>, in [0, 1], from <see cref="AtmosSolverChunk.GetFaceFactor(int, int)" />.
    /// </param>
    /// <param name="grahamFactor">The gas's <see cref="GrahamFactor" />. It must be finite and positive.</param>
    /// <returns>The gas's factor for the face, in [0, 1].</returns>
    /// <remarks>
    ///     <para>
    ///         Graham's law scales effusion through a small opening by <c>1/√M</c>, and a face is not fully a small
    ///         opening. The model divides the face's resistance <c>R₀/k</c> into two parts. The open-face part
    ///         <c>R₀</c> is the same for each gas, and the restriction adds the remaining <c>R₀(1/k − 1)</c>. The
    ///         model divides only the restriction part by <c>f</c>, so <c>R = R₀ + R₀(1/k − 1)/f</c>, and
    ///         <c>k_eff = R₀ / R</c>. A narrow crack is almost all restriction and gives approximately <c>f·k</c>.
    ///         A wide grille gives almost the same factor to each gas.
    ///     </para>
    ///     <para>
    ///         Three conditions have no rounding error in float arithmetic. <c>k = 1</c> gives 1, so an open face
    ///         does not scale a gas. <c>k = 0</c> gives 0. <c>f = 1</c> gives <c>k</c>, because
    ///         <c>k + (1 − k)</c> rounds to 1 for each float in [0, 1].
    ///     </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [return: Quantity("dimensionless")]
    public static Scalar EffectiveFaceFactor(
        [Quantity("dimensionless")] Scalar faceFactor,
        [Quantity("dimensionless")] Scalar grahamFactor)
    {
        Scalar scaled = grahamFactor * faceFactor;
        return scaled / (scaled + (1f - faceFactor));
    }
}
