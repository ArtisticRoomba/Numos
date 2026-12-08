using System.Runtime.CompilerServices;
using Magnitudo;
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Gives the conduction, bulk-flow, and diffusion rules that the Numos transport stages share.
/// </summary>
/// <remarks>
///     Every member is pure. The exact arithmetic, including operation order and rounding, is part of each contract.
///     A custom stage that wants Numos's transport results calls these members and gets the same bits.
/// </remarks>
public static class TransportPhysics
{
    /// <summary>
    ///     Returns the thermal conductance between two cells: the configured conductance capped at
    ///     <c>C1·C2 / (C1 + C2)</c>.
    /// </summary>
    /// <param name="firstHeatCapacity">The first cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="secondHeatCapacity">The second cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="thermalConductance">The configured conductance of one step, in joules per kelvin (J/K).</param>
    /// <returns>The capped conductance, in joules per kelvin (J/K).</returns>
    /// <remarks>
    ///     The cap is the conductance that equalizes the two temperatures in one step, so a transfer cannot overshoot
    ///     equilibrium. The result is symmetric in the two heat capacities, bit for bit, because the method orders them
    ///     with <see cref="MathF.Min" /> and <see cref="MathF.Max" /> first.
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
    ///     The sum of the limited conductances of every edge at the first cell, in joules per kelvin (J/K). It must be
    ///     positive.
    /// </param>
    /// <param name="secondHeatCapacity">The second cell's heat capacity, in joules per kelvin (J/K).</param>
    /// <param name="secondIncidentConductance">
    ///     The sum of the limited conductances of every edge at the second cell, in joules per kelvin (J/K). It must be
    ///     positive.
    /// </param>
    /// <returns>The scale, from 0 to 1.</returns>
    /// <remarks>
    ///     Every edge of a step reads the temperatures from before the step. The scale bounds each cell's total scaled
    ///     conductance by its heat capacity, so no cell can overshoot the mean of its neighbors. The edge takes the
    ///     smaller of its two cell scales, so the heat it moves stays equal and opposite at both ends.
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
    /// <param name="pressurePerMoleKelvin">The upstream cell's <c>R/V</c>, in pascals per mole-kelvin (Pa/(mol·K)).</param>
    /// <returns>The moles that move, in moles (mol). It is never negative.</returns>
    /// <remarks>
    ///     The method caps the coefficient at 0.5, so a transfer never asks for more than half the pressure difference.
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
    ///     Returns the moles of one gas that a source voxel sends to each neighbor in one diffusion step,
    ///     <c>D · f · n · Δt</c>, capped at <c>n / 7</c>.
    /// </summary>
    /// <param name="diffusivity">The gas's reference diffusivity, in square metres per second (m²/s).</param>
    /// <param name="environmentFactor">
    ///     The source voxel's environment factor, in inverse square metres (1/m²). It scales the reference diffusivity
    ///     to the voxel's temperature and pressure, over the square of the voxel edge.
    /// </param>
    /// <param name="sourceMoles">The source voxel's positive moles of the gas, in moles (mol).</param>
    /// <param name="deltaTime">The time the step covers, in seconds (s).</param>
    /// <returns>The moles sent to each neighbor, in moles (mol).</returns>
    /// <remarks>
    ///     A voxel can lose at most one seventh of a gas to each of its six neighbors plus itself, so the debit
    ///     cannot exceed the inventory. Both cells of a face that crosses a chunk boundary evaluate this method, and
    ///     the operation order here is what makes them agree bit for bit.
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
    ///     The factor. It is above 1 for a gas lighter than the reference and below 1 for a heavier one. It is exactly
    ///     1 when the two masses are equal, and also when either mass or the result is not finite and positive.
    /// </returns>
    /// <remarks>
    ///     Pass the factor to <see cref="EffectiveFaceFactor" />. The factor depends only on the gas, so a stage
    ///     computes it once per gas and run, not once per face.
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
    ///     Returns the fraction of an open face's transfer that one gas gets through a partly open face:
    ///     <c>k_eff = f·k / (f·k + 1 − k)</c>.
    /// </summary>
    /// <param name="faceFactor">
    ///     The face factor <c>k</c>, in [0, 1], from <see cref="AtmosSolverChunk.GetFaceFactor(int, int)" />.
    /// </param>
    /// <param name="grahamFactor">The gas's <see cref="GrahamFactor" />. It must be finite and positive.</param>
    /// <returns>The gas's factor for the face, in [0, 1].</returns>
    /// <remarks>
    ///     <para>
    ///         Graham's law scales effusion through a small opening by <c>1/√M</c>, and a face is only partly a small
    ///         opening. Split the face's resistance <c>R₀/k</c> into the open-face part <c>R₀</c>, which every gas
    ///         sees alike, and the extra <c>R₀(1/k − 1)</c> that the restriction adds. Only the extra part is divided
    ///         by <c>f</c>, so <c>R = R₀ + R₀(1/k − 1)/f</c>, and <c>k_eff = R₀ / R</c>. A narrow crack is almost all
    ///         restriction and passes about <c>f·k</c>. A wide grille barely separates gases.
    ///     </para>
    ///     <para>
    ///         Three cases are exact in float arithmetic. <c>k = 1</c> gives exactly 1, so an open face passes every
    ///         gas unscaled. <c>k = 0</c> gives exactly 0. <c>f = 1</c> gives exactly <c>k</c>, because
    ///         <c>k + (1 − k)</c> rounds to 1 for every float in [0, 1].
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
