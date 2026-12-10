using System.Diagnostics;
using Numos.Maths;

namespace Numos.CoreSim.Solvers;

/// <summary>
///     Shared atmospheric calculations used across solver stages and mixture operations.
/// </summary>
internal static class AtmosSolverMath
{
    /// <summary>
    ///     Ideal-gas pressure <c>P = nRT/V</c>, using the validated temperature.
    /// </summary>
    internal static Pascal CalculatePressure(AtmosConfigSnapshot config, Mole moles, Kelvin temperature)
    {
        return CalculatePressure(config, moles, temperature, config.PressurePerMoleKelvin);
    }

    /// <summary>
    ///     Calculates the same value as <see cref="CalculatePressure(AtmosConfigSnapshot, Mole, Kelvin)" />, with the
    ///     cell's own <c>R / V</c> in place of the configured voxel volume.
    /// </summary>
    internal static Pascal CalculatePressure(
        AtmosConfigSnapshot config, Mole moles, Kelvin temperature, PascalPerMoleKelvin pressurePerMoleKelvin)
    {
        Debug.Assert(float.IsFinite(moles) && moles >= 0f);
        return GasLaw.Pressure(moles, config.GetValidatedTemp(temperature), pressurePerMoleKelvin);
    }

    /// <summary>
    ///     Returns the ideal-gas coefficient <c>R/V</c> of one grid voxel: its entry in
    ///     <see cref="AtmosChunk.PressurePerMoleKelvin" /> while the chunk has occupied volume, and
    ///     <see cref="AtmosConfigSnapshot.PressurePerMoleKelvin" /> otherwise.
    /// </summary>
    /// <remarks>
    ///     A mixture pool page never has occupied volume, so for a pool cell this returns the configured coefficient,
    ///     not the coefficient of the cell's own volume. Pool callers pass their own coefficient instead.
    /// </remarks>
    internal static PascalPerMoleKelvin GetVoxelPressurePerMoleKelvin(
        AtmosConfigSnapshot config, AtmosChunk chunk, int localVoxelIndex)
    {
        return chunk.HasOccupiedVolume
            ? chunk.PressurePerMoleKelvin![localVoxelIndex]
            : config.PressurePerMoleKelvin;
    }

    /// <summary>
    ///     Returns a grid voxel's ideal-gas pressure from its current gas amounts, with the coefficient of
    ///     <see cref="GetVoxelPressurePerMoleKelvin" />.
    /// </summary>
    /// <remarks>
    ///     Not a pure function. It updates <see cref="AtmosChunk.IsVacuum" />.
    ///     A voxel with no gas is cleared through <see cref="AtmosChunk.SetVoxelToVacuum" />.
    /// </remarks>
    internal static Pascal CalculatePressureAtVoxel(
        AtmosConfigSnapshot config, AtmosChunk chunk,
        ushort localVoxelIndex)
    {
        return CalculatePressureAtVoxel(
            config, GetVoxelPressurePerMoleKelvin(config, chunk, localVoxelIndex), chunk, localVoxelIndex);
    }

    /// <summary>
    ///     Calculates the same value as
    ///     <see cref="CalculatePressureAtVoxel(AtmosConfigSnapshot, AtmosChunk, ushort)" />, with the cell's own <c>R /
    ///     V</c> in place of the configured voxel volume.
    /// </summary>
    /// <remarks>
    ///     The coefficient is before the chunk because <see cref="Mole" /> and <see cref="PascalPerMoleKelvin" /> are
    ///     both floats. With the coefficient last, this overload has the same signature as the total-moles overload.
    /// </remarks>
    internal static Pascal CalculatePressureAtVoxel(
        AtmosConfigSnapshot config, PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk chunk, ushort localVoxelIndex)
    {
        Mole totalMoles = GetTotalMoles(chunk, localVoxelIndex);
        if (totalMoles <= 0f)
        {
            chunk.SetVoxelToVacuum(localVoxelIndex);
            return 0f;
        }

        chunk.IsVacuum[localVoxelIndex] = false;
        return CalculatePressure(config, totalMoles, chunk.Temperature[localVoxelIndex], pressurePerMoleKelvin);
    }

    /// <summary>
    ///     Calculates the same value as
    ///     <see cref="CalculatePressureAtVoxel(AtmosConfigSnapshot, AtmosChunk, ushort)" />, with the voxel's total
    ///     moles that the caller added.
    /// </summary>
    internal static Pascal CalculatePressureAtVoxel(
        AtmosConfigSnapshot config, AtmosChunk chunk,
        ushort localVoxelIndex, Mole totalMoles)
    {
        if (totalMoles <= 0f)
        {
            chunk.SetVoxelToVacuum(localVoxelIndex);
            return 0f;
        }

        chunk.IsVacuum[localVoxelIndex] = false;
        return CalculatePressure(
            config, totalMoles, chunk.Temperature[localVoxelIndex],
            GetVoxelPressurePerMoleKelvin(config, chunk, localVoxelIndex));
    }

    /// <summary>
    ///     Sums a voxel's heat capacity in channel order with
    ///     <see cref="GasPhysics.AddHeatCapacity(float, float, float)" />. The method does not read or write
    ///     <see cref="AtmosChunk.TotalHeatCapacity" />.
    /// </summary>
    internal static JoulePerKelvin CalculateHeatCapacityAtVoxel(
        AtmosConfigSnapshot config, AtmosChunk chunk,
        ushort localVoxelIndex)
    {
        JoulePerKelvin totalHeatCapacity = 0f;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
        {
            totalHeatCapacity = GasPhysics.AddHeatCapacity(
                totalHeatCapacity,
                chunk.ActiveGases[gas].Moles[localVoxelIndex],
                config.GetMolarHeatCapacityAtConstantVolume(chunk.ActiveGases[gas].GasId));
        }

        return totalHeatCapacity;
    }

    /// <summary>
    ///     Gas count up to which a per-channel molar-mass table lives on the stack. A larger table goes on the heap.
    /// </summary>
    internal const int MolarMassStackLimit = 64;

    /// <summary>
    ///     Returns the sum of all gas moles in a voxel.
    /// </summary>
    internal static Mole GetTotalMoles(AtmosChunk chunk, ushort voxelIndex)
    {
        Mole totalMoles = 0f;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
            totalMoles += chunk.ActiveGases[gas].Moles[voxelIndex];

        return totalMoles;
    }
}
