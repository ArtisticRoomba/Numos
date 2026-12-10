using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Applies one gas injection while keeping the voxel's heat capacity, temperature, and pressure coherent.
/// </summary>
/// <remarks>
///     Callers validate the target and wake its chunk before entry. <see cref="AtmosChunk.InjectGasToVoxel" />
///     remains the single invariant guard at the storage boundary.
/// </remarks>
internal static class HostGasInjection
{
    /// <summary>
    ///     Injects gas between ticks (direct API mutations such as explosions or tools).
    /// </summary>
    /// <remarks>
    ///     The new temperature is the mean of the voxel temperature and the gas temperature, weighted by the heat
    ///     capacity of the voxel's composition before the injection. The pressure, heat capacity, and vacuum flag then
    ///     come from <see cref="DerivedStateRefresh.RefreshVoxel" />, so they hold the bits that a refresh of the chunk
    ///     gives.
    /// </remarks>
    internal static void Inject(
        AtmosChunk chunk, ushort localVoxelIndex, int gasId, Mole moles,
        Kelvin temperature, AtmosConfigSnapshot config)
    {
        JoulePerKelvin currentHeatCapacity = AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, chunk, localVoxelIndex);

        InjectCore(
            chunk,
            localVoxelIndex,
            gasId,
            moles,
            temperature,
            config.GetMolarHeatCapacityAtConstantVolume(gasId),
            currentHeatCapacity,
            config.GetValidatedTemp(chunk.Temperature[localVoxelIndex]),
            AtmosSolverMath.GetVoxelPressurePerMoleKelvin(config, chunk, localVoxelIndex));

        DerivedStateRefresh.RefreshVoxel(chunk, config, localVoxelIndex);
    }

    /// <summary>
    ///     Injects gas that a vent pushes in, outside a tick. The voxel's sensible energy grows by the enthalpy
    ///     <c>n * (cv + R) * T_in</c> because the vent also does flow work <c>p * V = n * R * T_in</c>.
    /// </summary>
    /// <remarks>
    ///     The heat capacity still grows by <c>n * cv</c>. The method therefore injects at the effective temperature
    ///     <c>T_in * (cv + R) / cv</c>, where <c>R</c> is <see cref="AtmosPhysicalConstants.MolarGasConstant" />.
    ///     An empty voxel lands at <c>gamma * T_in</c>, the textbook result for filling an evacuated rigid tank.
    /// </remarks>
    internal static void Vent(
        AtmosChunk chunk, ushort localVoxelIndex, int gasId, Mole moles,
        Kelvin temperature, AtmosConfigSnapshot config)
    {
        JoulePerMoleKelvin cv = config.GetMolarHeatCapacityAtConstantVolume(gasId);
        Kelvin effectiveTemperature = temperature * ((cv + AtmosPhysicalConstants.MolarGasConstant) / cv);
        Inject(chunk, localVoxelIndex, gasId, moles, effectiveTemperature, config);
    }

    private static void InjectCore(
        AtmosChunk chunk, ushort localVoxelIndex, int gasId, Mole moles,
        Kelvin temperature, JoulePerMoleKelvin molarHeatCapacity, JoulePerKelvin currentHeatCapacity,
        Kelvin effectiveCurrentTemperature, PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        chunk.TotalHeatCapacity[localVoxelIndex] = currentHeatCapacity;
        if (currentHeatCapacity > 0f && !FloatMath.IsFinitePositive(chunk.Temperature[localVoxelIndex]))
            chunk.Temperature[localVoxelIndex] = effectiveCurrentTemperature;

        chunk.InjectGasToVoxel(
            localVoxelIndex,
            gasId,
            moles,
            temperature,
            molarHeatCapacity,
            pressurePerMoleKelvin);
    }
}
