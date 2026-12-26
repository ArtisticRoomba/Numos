using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     A mutable gas volume that belongs to one <see cref="AtmosWorld" />.
/// </summary>
/// <remarks>
///     <para>
///         The implementations are <see cref="GasMixture" />, a standalone container, and the voxel mixtures that
///         <see cref="AtmosSimulation.GetVoxelGasMixture(AtmosChunkHandle, ushort)" /> returns. A call waits for a tick
///         that runs. A solver callback can call these members on the tick thread. Do not call them from a worker
///         thread that a solver callback starts, or a deadlock occurs, because the tick thread holds the locks that the
///         call needs.
///     </para>
///     <para>
///         A voxel mixture does not operate after the host unregisters its chunk, and its members then throw
///         <see cref="KeyNotFoundException" />. After the host registers a new chunk at the same position, they throw
///         <see cref="InvalidOperationException" />. Get a new voxel mixture from the simulation.
///     </para>
/// </remarks>
[PublicAPI]
public interface IGasMixture
{
    /// <summary>
    ///     The world that owns this mixture and resolves its gas properties.
    /// </summary>
    AtmosWorld World { get; }

    /// <summary>
    ///     The represented volume, in cubic metres (m³).
    /// </summary>
    /// <remarks>
    ///     For a voxel this is its gas volume: the world's configured voxel volume unless something occupies part of
    ///     the voxel. A solid voxel reads 0, and a void voxel reads the voxel volume.
    /// </remarks>
    float Volume { get; }

    /// <summary>
    ///     The stored temperature, in kelvins (K).
    /// </summary>
    /// <remarks>
    ///     The setter stores the raw value. Pressure and energy calculations use the world's configured fallback
    ///     when the stored value is non-finite or nonpositive.
    /// </remarks>
    /// <exception cref="InvalidOperationException">You call the setter on a solid or void voxel.</exception>
    float Temperature { get; set; }

    /// <summary>
    ///     The ideal-gas pressure, in pascals (Pa), computed from <see cref="TotalMoles" />, <see cref="Volume" />,
    ///     and the effective temperature. Zero when the mixture is empty.
    /// </summary>
    float Pressure { get; }

    /// <summary>
    ///     The total amount of gas, in moles (mol).
    /// </summary>
    float TotalMoles { get; }

    /// <summary>
    ///     The number of gas IDs with a positive amount.
    /// </summary>
    int ActiveGasCount { get; }

    /// <summary>
    ///     Gets the amount of a registered gas, returning zero when absent.
    /// </summary>
    /// <param name="gasName">The exact, case-sensitive registered gas name.</param>
    /// <returns>The amount in moles.</returns>
    /// <exception cref="KeyNotFoundException">The gas name is not registered.</exception>
    /// <exception cref="ArgumentNullException">The gas name is null.</exception>
    /// <exception cref="ArgumentException">The gas name is empty.</exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    float GetMoles(string gasName);

    /// <summary>
    ///     Sets a registered gas amount without changing temperature.
    /// </summary>
    /// <param name="gasName">The exact, case-sensitive registered gas name.</param>
    /// <param name="moles">The nonnegative, finite amount to store, in moles.</param>
    /// <exception cref="KeyNotFoundException">The gas name is not registered.</exception>
    /// <exception cref="ArgumentNullException">The gas name is null.</exception>
    /// <exception cref="ArgumentException">The gas name is empty.</exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The amount is negative or non-finite.</exception>
    /// <exception cref="InvalidOperationException">This is a solid or void voxel.</exception>
    void SetMoles(string gasName, float moles);

    /// <summary>
    ///     Adjusts a registered gas amount without changing temperature.
    /// </summary>
    /// <param name="gasName">The exact, case-sensitive registered gas name.</param>
    /// <param name="deltaMoles">The finite adjustment in moles; the result is clamped to zero.</param>
    /// <exception cref="KeyNotFoundException">The gas name is not registered.</exception>
    /// <exception cref="ArgumentNullException">The gas name is null.</exception>
    /// <exception cref="ArgumentException">The gas name is empty.</exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The adjustment is non-finite.</exception>
    /// <exception cref="InvalidOperationException">This is a solid or void voxel.</exception>
    void AdjustMoles(string gasName, float deltaMoles);

    /// <summary>
    ///     Adds a registered gas and mixes its sensible internal energy.
    /// </summary>
    /// <param name="gasName">The exact, case-sensitive registered gas name.</param>
    /// <param name="moles">The positive, finite amount to add, in moles.</param>
    /// <param name="temperature">The nonnegative, finite incoming temperature, in kelvins.</param>
    /// <exception cref="KeyNotFoundException">The gas name is not registered.</exception>
    /// <exception cref="ArgumentNullException">The gas name is null.</exception>
    /// <exception cref="ArgumentException">The gas name is empty.</exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An amount or temperature is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The merged amount, heat capacity, temperature, or pressure is outside the supported range, or this is a
    ///     solid or void voxel.
    /// </exception>
    /// <example>
    ///     After registering Oxygen, call <c>mixture.AddGas("Oxygen", 2f, 293.15f)</c> to add two moles.
    /// </example>
    void AddGas(string gasName, float moles, float temperature);

    /// <summary>
    ///     Gets one gas amount, returning zero when the gas is absent.
    /// </summary>
    /// <param name="gasId">The world gas ID. An unregistered nonnegative ID reads as zero.</param>
    /// <returns>The amount in moles.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is negative.</exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    float GetMoles(int gasId);

    /// <summary>
    ///     Sets one registered gas amount without changing the stored temperature.
    /// </summary>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">The nonnegative, finite amount to store, in moles. Zero removes the gas.</param>
    /// <exception cref="ArgumentOutOfRangeException">The gas ID is not registered or the amount is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The pressure or heat capacity after the change is not finite, or this is a solid or void voxel.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    void SetMoles(int gasId, float moles);

    /// <summary>
    ///     Adjusts one registered gas amount, clamping the result to zero, without changing the stored temperature.
    /// </summary>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="deltaMoles">The finite signed adjustment, in moles.</param>
    /// <exception cref="ArgumentOutOfRangeException">The gas ID is not registered or the adjustment is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The adjusted amount, pressure, or heat capacity is not finite, or this is a solid or void voxel.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    void AdjustMoles(int gasId, float deltaMoles);

    /// <summary>
    ///     Adds a registered gas and mixes its sensible internal energy into this mixture.
    /// </summary>
    /// <param name="gasId">The registered gas ID.</param>
    /// <param name="moles">The positive, finite amount to add, in moles.</param>
    /// <param name="temperature">The nonnegative, finite incoming temperature, in kelvins.</param>
    /// <remarks>
    ///     The new temperature is the heat-capacity-weighted average of the current and incoming temperatures, using
    ///     each gas's registered molar heat capacity at constant volume.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The gas ID is not registered, or the amount or temperature is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The merged amount, heat capacity, temperature, or pressure is outside the supported range, or this is a
    ///     solid or void voxel.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    void AddGas(int gasId, float moles, float temperature);

    /// <summary>
    ///     Removes every gas while retaining this mixture's volume and temperature.
    /// </summary>
    /// <exception cref="InvalidOperationException">This is a solid or void voxel.</exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    void Clear();

    /// <summary>
    ///     Removes up to the requested total amount in the mixture's current proportions.
    /// </summary>
    /// <param name="moles">
    ///     The nonnegative, finite amount to remove, in moles. Amounts at or above
    ///     <see cref="TotalMoles" /> remove everything.
    /// </param>
    /// <returns>
    ///     A new <see cref="GasMixture" /> that contains the removed gas, with this mixture's volume and temperature.
    ///     The caller must dispose it. It is empty when the call removes no gas, as from a solid or void voxel. A
    ///     result from a solid voxel has the voxel volume.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="moles" /> is negative or non-finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Called from a solver callback while a tick is executing. To move gas from a solver callback, use
    ///     <see cref="TransferTo" /> or <see cref="TransferRatioTo" /> with an existing destination.
    ///     If one part has non-finite total moles, heat capacity, or pressure, the method throws before it allocates
    ///     a mixture or changes the source.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    GasMixture Remove(float moles);

    /// <summary>
    ///     Removes a fraction of every gas in the mixture.
    /// </summary>
    /// <param name="ratio">The finite fraction to remove, clamped to [0, 1].</param>
    /// <returns>
    ///     A new <see cref="GasMixture" /> that contains the removed gas, with the temperature of the source mixture.
    ///     The result has the volume of the source mixture, or the full voxel volume for a solid voxel.
    ///     For a solid voxel, the source <see cref="Volume" /> is zero.
    ///     The caller must dispose the result. The result is empty when the source voxel is solid or void.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ratio" /> is non-finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The method throws if a solver callback calls it during a tick. If one part has non-finite total moles,
    ///     heat capacity, or pressure, the method throws before it allocates a mixture or changes the source.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    GasMixture RemoveRatio(float ratio);

    /// <summary>
    ///     Removes the gas occupying <paramref name="volume" /> cubic metres of this mixture, that is, the fraction
    ///     <c>volume / Volume</c> of every gas.
    /// </summary>
    /// <param name="volume">
    ///     The nonnegative, finite volume to remove, in cubic metres. Values at or above
    ///     <see cref="Volume" /> remove everything.
    /// </param>
    /// <returns>
    ///     A new <see cref="GasMixture" /> that contains the removed gas, with the temperature of the source mixture.
    ///     The result has the volume of the source mixture, or the full voxel volume for a solid voxel.
    ///     For a solid voxel, the source <see cref="Volume" /> is zero.
    ///     The caller must dispose the result. The result is empty when the source voxel is solid or void.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="volume" /> is negative or non-finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The method throws if a solver callback calls it during a tick. If one part has non-finite total moles,
    ///     heat capacity, or pressure, the method throws before it allocates a mixture or changes the source.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    GasMixture RemoveVolume(float volume);

    /// <summary>
    ///     Transfers up to the requested total amount to another mixture in the same world.
    /// </summary>
    /// <param name="destination">A <see cref="GasMixture" /> or voxel mixture in <see cref="World" />.</param>
    /// <param name="moles">
    ///     The nonnegative, finite amount to move, in moles. Amounts at or above
    ///     <see cref="TotalMoles" /> move everything.
    /// </param>
    /// <returns>
    ///     The amount that the call moved, in moles (mol). It is zero when the destination is this mixture or this
    ///     mixture is a solid or void voxel.
    /// </returns>
    /// <remarks>
    ///     Gas leaves in this mixture's proportions and the destination temperature becomes the heat-capacity-weighted
    ///     average of both sides. Both sides are validated before either is written, so a failed transfer leaves
    ///     both unchanged.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="destination" /> is null.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="destination" /> was not created by Numos or belongs to a different world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="moles" /> is negative or non-finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The merged amount, heat capacity, temperature, or pressure is not finite, or the call must move gas into a
    ///     solid or void voxel.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    float TransferTo(IGasMixture destination, float moles);

    /// <summary>
    ///     Transfers a fraction of every gas to another mixture in the same world.
    /// </summary>
    /// <param name="destination">A <see cref="GasMixture" /> or voxel mixture in <see cref="World" />.</param>
    /// <param name="ratio">The finite fraction to move, clamped to [0, 1].</param>
    /// <returns>
    ///     The amount that the call moved, in moles (mol). It is zero when the destination is this mixture or this
    ///     mixture is a solid or void voxel.
    /// </returns>
    /// <remarks>
    ///     Mixing and validation behave as in <see cref="TransferTo" />.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="destination" /> is null.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="destination" /> was not created by Numos or belongs to a different world.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="ratio" /> is non-finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The merged amount, heat capacity, temperature, or pressure is not finite, or the call must move gas into a
    ///     solid or void voxel.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    float TransferRatioTo(IGasMixture destination, float ratio);

    /// <summary>
    ///     Makes a standalone copy in the same world.
    /// </summary>
    /// <returns>
    ///     A new <see cref="GasMixture" /> with this mixture's volume, stored temperature, and gas amounts. A clone of
    ///     a voxel gives a container sized to the voxel's gas volume, or to the voxel volume for a solid voxel. The
    ///     caller must dispose it.
    /// </returns>
    /// <remarks>
    ///     The clone can keep a gas with no registry entry only if the destination page has a channel
    ///     for its gas ID.
    ///     The world validates the totals before it allocates the mixture or records the allocation.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     A gas in the source mixture has no registry entry and no channel on the destination page.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The total number of moles, heat capacity, or pressure is NaN or infinity, or a solver callback calls
    ///     this method during a tick.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    GasMixture Clone();

    /// <summary>
    ///     Captures a detached, deterministic snapshot of this mixture.
    /// </summary>
    /// <returns>The current values, with gases ordered by ID and only positive amounts included.</returns>
    /// <exception cref="ObjectDisposedException">The mixture, its simulation, or its world has been disposed.</exception>
    GasMixtureSnapshot GetSnapshot();
}

/// <summary>
///     A gas ID and its positive amount in a mixture snapshot.
/// </summary>
/// <param name="GasId">Simulation gas ID.</param>
/// <param name="Moles">Amount in moles (mol).</param>
public readonly record struct GasMixtureGas(int GasId, float Moles);

/// <summary>
///     Detached scalar and composition values captured from an <see cref="IGasMixture" />.
/// </summary>
/// <param name="Volume">Volume in cubic metres (m³).</param>
/// <param name="Temperature">Stored temperature in kelvins (K).</param>
/// <param name="Pressure">Ideal-gas pressure in pascals (Pa).</param>
/// <param name="TotalMoles">Total amount in moles (mol).</param>
/// <param name="Gases">Positive gas amounts ordered by gas ID.</param>
public readonly record struct GasMixtureSnapshot(
    float Volume,
    float Temperature,
    float Pressure,
    float TotalMoles,
    GasMixtureGas[] Gases)
{
    /// <summary>
    ///     Gets one captured gas amount, returning zero when the gas is absent.
    /// </summary>
    /// <param name="gasId">The world gas ID.</param>
    /// <returns>The captured amount in moles.</returns>
    /// <remarks>
    ///     The <see cref="Gases" /> array must be in gas-ID order, as <see cref="IGasMixture.GetSnapshot" /> returns
    ///     it. If it is not, the lookup can return zero for a gas that the array contains. The method uses an empty
    ///     array for a null <see cref="Gases" /> array.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is negative.</exception>
    public float GetMoles(int gasId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        GasMixtureGas[] gases = Gases ?? [];
        for (int index = 0; index < gases.Length; index++)
        {
            if (gases[index].GasId == gasId)
                return gases[index].Moles;

            if (gases[index].GasId > gasId)
                break;
        }

        return 0f;
    }
}

internal interface IInternalGasMixture : IGasMixture
{
}