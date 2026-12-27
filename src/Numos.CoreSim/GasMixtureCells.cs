using System.Buffers;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;

namespace Numos.CoreSim;

internal readonly record struct GasMixtureCellTotals(
    JoulePerKelvin HeatCapacity,
    Pascal Pressure,
    bool HoldsGas);

internal readonly record struct PreparedGasMixture(
    Kelvin Temperature,
    GasMixtureCellTotals Totals,
    AtmosGasAmount[] Gases);

/// <summary>
///     Mixture math for one voxel of a chunk, shared by the kernel's voxel mixtures and the standalone mixture pool.
/// </summary>
/// <remarks>
///     Every pressure comes from the caller's <c>R / V</c> coefficient. A grid voxel gives
///     <see cref="AtmosSolverMath.GetVoxelPressurePerMoleKelvin" />. A pool cell gives the coefficient of its own volume.
///     The methods take no locks and do not wake chunks. Callers own both.
/// </remarks>
internal static class GasMixtureCells
{
    /// <summary>
    ///     Sums all currently allocated gas channels at a voxel.
    /// </summary>
    internal static Mole GetTotalMoles(AtmosChunk chunk, ushort localVoxelIndex)
    {
        return AtmosSolverMath.GetTotalMoles(chunk, localVoxelIndex);
    }

    /// <summary>
    ///     Finds a gas channel by identifier, treating an unallocated channel as zero moles.
    /// </summary>
    internal static Mole GetGasMoles(AtmosChunk chunk, ushort localVoxelIndex, int gasId)
    {
        int channel = chunk.FindGasChannel(gasId);
        return channel < 0 ? 0f : chunk.ActiveGases[channel].Moles[localVoxelIndex];
    }

    /// <summary>
    ///     Sets an existing channel or allocates one only when a positive amount must be stored.
    /// </summary>
    internal static void SetGasMoles(AtmosChunk chunk, ushort localVoxelIndex, int gasId, Mole moles)
    {
        int channel = moles <= 0f ? chunk.FindGasChannel(gasId) : chunk.GetOrCreateGasChannel(gasId);
        if (channel >= 0)
            chunk.ActiveGases[channel].Moles[localVoxelIndex] = moles;
    }

    /// <summary>
    ///     Counts gas channels with a positive amount at a voxel.
    /// </summary>
    internal static int CountActiveGases(AtmosChunk chunk, ushort localVoxelIndex)
    {
        int count = 0;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
        {
            if (chunk.ActiveGases[gas].Moles[localVoxelIndex] > 0f)
                count++;
        }

        return count;
    }

    /// <summary>
    ///     Verifies that a voxel can contain a gas mixture.
    /// </summary>
    internal static void ValidateGasVoxel(AtmosChunk chunk, ushort localVoxelIndex)
    {
        int classification = chunk.VoxelRoomMap[localVoxelIndex];
        if (classification == VoxelClassification.RoomSolid || classification == VoxelClassification.RoomVoid)
            throw new InvalidOperationException("Solid and void voxels cannot contain a gas mixture.");
    }

    /// <summary>
    ///     Captures an ordered, detached list of a voxel's positive gas species, sorted by gas ID.
    /// </summary>
    internal static KeyValuePair<int, Mole>[] CaptureGases(AtmosChunk chunk, ushort localVoxelIndex)
    {
        var gases = new KeyValuePair<int, Mole>[chunk.ActiveGasCount];
        int gasCount = 0;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
        {
            Mole moles = chunk.ActiveGases[gas].Moles[localVoxelIndex];
            if (moles <= 0f)
                continue;

            gases[gasCount++] = new KeyValuePair<int, Mole>(chunk.ActiveGases[gas].GasId, moles);
        }

        if (gasCount != gases.Length)
            Array.Resize(ref gases, gasCount);

        Array.Sort(gases, static (left, right) => left.Key.CompareTo(right.Key));
        return gases;
    }

    /// <summary>
    ///     Computes the caches that must accompany a mixture mutation, optionally substituting one species amount.
    /// </summary>
    /// <exception cref="InvalidOperationException">A total overflows the float range.</exception>
    internal static GasMixtureCellTotals CalculateTotals(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk chunk,
        ushort localVoxelIndex,
        Kelvin temperature,
        int overrideGasId = -1,
        Mole overrideMoles = 0f)
    {
        Mole totalMoles = 0f;
        JoulePerKelvin totalHeatCapacity = 0f;
        bool foundOverride = false;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
        {
            int gasId = chunk.ActiveGases[gas].GasId;
            Mole moles = gasId == overrideGasId
                ? overrideMoles
                : chunk.ActiveGases[gas].Moles[localVoxelIndex];

            foundOverride |= gasId == overrideGasId;
            if (moles <= 0f)
                continue;

            totalMoles += moles;
            totalHeatCapacity = GasPhysics.AddHeatCapacity(
                totalHeatCapacity,
                moles,
                config.GetMolarHeatCapacityAtConstantVolume(gasId));
        }

        if (!foundOverride && overrideGasId >= 0 && overrideMoles > 0f)
        {
            totalMoles += overrideMoles;
            totalHeatCapacity = GasPhysics.AddHeatCapacity(
                totalHeatCapacity,
                overrideMoles,
                config.GetMolarHeatCapacityAtConstantVolume(overrideGasId));
        }

        return FinishTotals(config, pressurePerMoleKelvin, temperature, totalMoles, totalHeatCapacity);
    }

    internal static GasMixtureCellTotals CalculateTotals(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        Kelvin temperature,
        ReadOnlySpan<AtmosGasAmount> gases)
    {
        Mole totalMoles = 0f;
        JoulePerKelvin heatCapacity = 0f;
        foreach (var gas in gases)
        {
            if (gas.Moles <= 0f)
                continue;

            totalMoles += gas.Moles;
            heatCapacity = GasPhysics.AddHeatCapacity(
                heatCapacity, gas.Moles, config.GetMolarHeatCapacityAtConstantVolume(gas.GasId));
        }

        return FinishTotals(config, pressurePerMoleKelvin, temperature, totalMoles, heatCapacity);
    }

    private static GasMixtureCellTotals FinishTotals(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        Kelvin temperature,
        Mole totalMoles,
        JoulePerKelvin totalHeatCapacity)
    {
        if (!float.IsFinite(totalMoles))
            throw new InvalidOperationException("The mixture's total moles exceed the supported range.");

        if (!float.IsFinite(totalHeatCapacity))
            throw new InvalidOperationException("The mixture's heat capacity exceeds the supported range.");

        Pascal pressure = AtmosSolverMath.CalculatePressure(config, totalMoles, temperature, pressurePerMoleKelvin);
        if (!float.IsFinite(pressure))
            throw new InvalidOperationException("The mixture's pressure exceeds the supported range.");

        return new GasMixtureCellTotals(totalHeatCapacity, pressure, totalMoles > 0f);
    }

    internal static void ApplyTotals(AtmosChunk chunk, ushort localVoxelIndex, GasMixtureCellTotals totals)
    {
        chunk.TotalHeatCapacity[localVoxelIndex] = totals.HeatCapacity;
        chunk.TotalPressure[localVoxelIndex] = totals.Pressure;
        chunk.IsVacuum[localVoxelIndex] = !totals.HoldsGas;
        if (!totals.HoldsGas)
            chunk.ClearVacuumFields(localVoxelIndex);

        chunk.MarkChanged();
    }

    // Pressure can round to zero while the cell still holds gas. Replay must check the amounts after the write.
    internal static void ApplyRecordedTotals(
        AtmosChunk chunk, ushort cell, Kelvin temperature, Pascal pressure, JoulePerKelvin heatCapacity)
    {
        chunk.Temperature[cell] = temperature;
        ApplyTotals(chunk, cell, new GasMixtureCellTotals(heatCapacity, pressure, HoldsGas(chunk, cell)));
    }

    /// <summary>
    ///     Returns <see langword="true" /> if one or more gas channels hold a positive amount at a voxel.
    /// </summary>
    internal static bool HoldsGas(AtmosChunk chunk, int localVoxelIndex)
    {
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
        {
            if (chunk.ActiveGases[gas].Moles[localVoxelIndex] > 0f)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Replaces one species amount and refreshes the cached heat capacity and pressure.
    /// </summary>
    /// <exception cref="InvalidOperationException">The voxel is solid or void, or a total overflows.</exception>
    internal static void SetMoles(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk chunk,
        ushort localVoxelIndex,
        int gasId,
        Mole moles)
    {
        ValidateGasVoxel(chunk, localVoxelIndex);
        var totals = CalculateTotals(
            config,
            pressurePerMoleKelvin,
            chunk,
            localVoxelIndex,
            chunk.Temperature[localVoxelIndex],
            gasId,
            moles);

        SetGasMoles(chunk, localVoxelIndex, gasId, moles);
        ApplyTotals(chunk, localVoxelIndex, totals);
    }

    /// <summary>
    ///     Applies a signed mole adjustment, clamping the resulting amount at zero.
    /// </summary>
    /// <exception cref="InvalidOperationException">The voxel is solid or void, or a total overflows.</exception>
    internal static void AdjustMoles(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk chunk,
        ushort localVoxelIndex,
        int gasId,
        Mole deltaMoles)
    {
        Mole currentMoles = GetGasMoles(chunk, localVoxelIndex, gasId);
        Mole adjusted = currentMoles + deltaMoles;
        if (!float.IsFinite(adjusted))
            throw new InvalidOperationException("The adjusted gas amount exceeds the supported range.");

        Mole moles = MathF.Max(0f, adjusted);
        ValidateGasVoxel(chunk, localVoxelIndex);
        var totals = CalculateTotals(
            config,
            pressurePerMoleKelvin,
            chunk,
            localVoxelIndex,
            chunk.Temperature[localVoxelIndex],
            gasId,
            moles);

        SetGasMoles(chunk, localVoxelIndex, gasId, moles);
        ApplyTotals(chunk, localVoxelIndex, totals);
    }

    internal static Kelvin MixTemperature(
        AtmosConfigSnapshot config,
        Kelvin currentTemperature,
        JoulePerKelvin currentHeatCapacity,
        Kelvin incomingTemperature,
        JoulePerKelvin incomingHeatCapacity)
    {
        JoulePerKelvin combinedHeatCapacity = currentHeatCapacity + incomingHeatCapacity;
        if (!float.IsFinite(combinedHeatCapacity))
            throw new InvalidOperationException("The mixture's heat capacity exceeds the supported range.");

        Kelvin mixed = incomingTemperature;
        if (combinedHeatCapacity > 0f)
        {
            Kelvin incoming = config.GetValidatedTemp(incomingTemperature);
            Kelvin current = config.GetValidatedTemp(currentTemperature);
            // Interpolation can cancel a small incoming temperature down to zero in an empty cell.
            mixed = currentHeatCapacity == 0f
                ? incoming
                : current + (incoming - current) * incomingHeatCapacity / combinedHeatCapacity;
        }

        if (!float.IsFinite(mixed) || mixed < 0f)
            throw new InvalidOperationException("The merged mixture temperature is outside the supported range.");

        return mixed;
    }

    /// <summary>
    ///     Adds gas at a temperature and heat-capacity-weights the resulting mixture temperature.
    /// </summary>
    /// <remarks>
    ///     Every total is computed and validated before the first write, so a failed call leaves the voxel unchanged.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The voxel is solid or void, or a total overflows.</exception>
    internal static void AddGas(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk chunk,
        ushort localVoxelIndex,
        int gasId,
        Mole moles,
        Kelvin temperature)
    {
        Mole currentGasMoles = GetGasMoles(chunk, localVoxelIndex, gasId);
        Mole combinedGasMoles = currentGasMoles + moles;
        if (!float.IsFinite(combinedGasMoles))
            throw new InvalidOperationException("A merged gas amount exceeds the supported range.");

        var currentTotals = CalculateTotals(
            config,
            pressurePerMoleKelvin,
            chunk,
            localVoxelIndex,
            chunk.Temperature[localVoxelIndex]);

        Kelvin mixedTemperature = MixTemperature(
            config,
            chunk.Temperature[localVoxelIndex],
            currentTotals.HeatCapacity,
            temperature,
            moles * config.GetMolarHeatCapacityAtConstantVolume(gasId));

        ValidateGasVoxel(chunk, localVoxelIndex);
        var totals = CalculateTotals(
            config,
            pressurePerMoleKelvin,
            chunk,
            localVoxelIndex,
            mixedTemperature,
            gasId,
            combinedGasMoles);

        SetGasMoles(chunk, localVoxelIndex, gasId, combinedGasMoles);
        chunk.Temperature[localVoxelIndex] = mixedTemperature;
        ApplyTotals(chunk, localVoxelIndex, totals);
    }

    /// <summary>
    ///     Removes every gas amount from a voxel and clears its cached mixture totals.
    /// </summary>
    /// <exception cref="InvalidOperationException">The voxel is solid or void.</exception>
    internal static void Clear(AtmosChunk chunk, ushort localVoxelIndex)
    {
        ValidateGasVoxel(chunk, localVoxelIndex);
        ClearAmounts(chunk, localVoxelIndex);
        ApplyTotals(chunk, localVoxelIndex, default);
    }

    internal static void ClearAmounts(AtmosChunk chunk, ushort cell)
    {
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
            chunk.ActiveGases[gas].Moles[cell] = 0f;
    }

    // A page can retain a gas channel after a configuration change removes the gas from the registry.
    internal static bool IsValidAmount(int gasCount, AtmosGasAmount amount, int existingChannel)
    {
        return amount.GasId >= 0 && (amount.GasId < gasCount || existingChannel >= 0) &&
               float.IsFinite(amount.Moles) && amount.Moles >= 0f;
    }

    // The caller owns the array until Replace finishes. Each gas occurs at most once.
    internal static PreparedGasMixture Prepare(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk? chunk,
        Kelvin temperature,
        AtmosGasAmount[] amounts,
        bool allowRetainedGas = false)
    {
        int capacity = checked((chunk?.ActiveGasCount ?? 0) + amounts.Length);
        AtmosGasAmount[]? rented = null;
        Span<AtmosGasAmount> scratch = capacity <= ChunkCommit.StackGasLimit
            ? stackalloc AtmosGasAmount[capacity]
            : rented = ArrayPool<AtmosGasAmount>.Shared.Rent(capacity);
        try
        {
            var ordered = OrderAmounts(config, chunk, amounts, scratch, patchCell: null, allowRetainedGas);
            var totals = CalculateTotals(config, pressurePerMoleKelvin, temperature, ordered);
            return new PreparedGasMixture(temperature, totals, amounts);
        }
        finally
        {
            if (rented is not null)
                ArrayPool<AtmosGasAmount>.Shared.Return(rented);
        }
    }

    internal static void SetMoles(
        AtmosConfigSnapshot config,
        PascalPerMoleKelvin pressurePerMoleKelvin,
        AtmosChunk chunk,
        ushort cell,
        ReadOnlySpan<AtmosGasAmount> amounts)
    {
        int existing = chunk.ActiveGasCount;
        int capacity = checked(existing + amounts.Length);
        Span<AtmosGasAmount> scratch = capacity <= ChunkCommit.StackGasLimit
            ? stackalloc AtmosGasAmount[capacity]
            : new AtmosGasAmount[capacity];
        var ordered = OrderAmounts(config, chunk, amounts, scratch, cell, allowRetainedGas: false);
        var totals = CalculateTotals(config, pressurePerMoleKelvin, chunk.Temperature[cell], ordered);

        for (int gas = 0; gas < existing; gas++)
            chunk.ActiveGases[gas].Moles[cell] = ordered[gas].Moles;

        // A later zero in the batch clears the gas but keeps the channel created by its first positive amount.
        foreach (var gas in ordered[existing..])
            WriteChannel(chunk, cell, gas);

        ApplyTotals(chunk, cell, totals);
    }

    // Both sums depend on channel order. A replacement starts with zeroes in every existing channel.
    // A batch patch starts with the cell's amounts. Both append new gases in order of first positive amount.
    private static ReadOnlySpan<AtmosGasAmount> OrderAmounts(
        AtmosConfigSnapshot config,
        AtmosChunk? chunk,
        ReadOnlySpan<AtmosGasAmount> amounts,
        Span<AtmosGasAmount> gases,
        ushort? patchCell,
        bool allowRetainedGas)
    {
        int count = chunk?.ActiveGasCount ?? 0;
        for (int i = 0; i < count; i++)
        {
            var gas = chunk!.ActiveGases[i];
            gases[i] = new AtmosGasAmount(gas.GasId, patchCell is { } cell ? gas.Moles[cell] : 0f);
        }

        // A batch can name a gas more than once. A replacement has one entry per species.
        Dictionary<int, int>? appended = null;
        foreach (var amount in amounts)
        {
            int channel = chunk?.FindGasChannel(amount.GasId) ?? -1;
            if (!IsValidAmount(config.GasRegistry.Count, amount, allowRetainedGas ? channel : -1))
                throw new ArgumentOutOfRangeException(nameof(amounts), "Invalid gas ID or mole amount.");

            if (channel >= 0 || (appended != null && appended.TryGetValue(amount.GasId, out channel)))
                gases[channel] = amount;
            else if (amount.Moles > 0f)
            {
                if (patchCell.HasValue)
                    (appended ??= []).Add(amount.GasId, count);

                gases[count++] = amount;
            }
        }

        return gases[..count];
    }

    // Creating a channel can replace the array, so read ActiveGases after the call.
    internal static void WriteChannel(AtmosChunk chunk, ushort cell, AtmosGasAmount gas)
    {
        int channel = chunk.GetOrCreateGasChannel(gas.GasId);
        chunk.ActiveGases[channel].Moles[cell] = gas.Moles;
    }

    internal static void Replace(AtmosChunk chunk, ushort localVoxelIndex, PreparedGasMixture prepared)
    {
        ClearAmounts(chunk, localVoxelIndex);
        foreach (var gas in prepared.Gases)
        {
            if (gas.Moles > 0f)
                WriteChannel(chunk, localVoxelIndex, gas);
        }

        chunk.Temperature[localVoxelIndex] = prepared.Temperature;
        ApplyTotals(chunk, localVoxelIndex, prepared.Totals);
    }
}
