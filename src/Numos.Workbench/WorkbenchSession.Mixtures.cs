using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;

namespace Numos.Workbench;

/// <summary>
///     A detached copy of one standalone gas mixture in the project world's mixture pool.
/// </summary>
/// <param name="Id">
///     The mixture ID. It identifies the same allocation at positions in the issuing timeline where that allocation
///     is live.
/// </param>
/// <param name="Volume">The container volume, in cubic metres (m³).</param>
/// <param name="Temperature">The temperature, in kelvins (K).</param>
/// <param name="Pressure">The ideal-gas pressure, in pascals (Pa).</param>
/// <param name="TotalMoles">The total amount, in moles (mol).</param>
/// <param name="Gases">The gases with a positive amount, ordered by gas id.</param>
/// <remarks>
///     <paramref name="Gases" /> uses the voxel snapshot type, so code that draws a voxel's gases can draw a mixture.
///     Record equality compares <paramref name="Gases" /> by reference.
/// </remarks>
public sealed record WorkbenchMixtureFrame(
    GasMixtureId Id,
    float Volume,
    float Temperature,
    float Pressure,
    float TotalMoles,
    IReadOnlyList<VoxelGasSnapshot> Gases);

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Counts the mixture commands this session has run.
    /// </summary>
    /// <remarks>
    ///     Each mixture command increases this value, even if it fails. A tick or timeline position change can also
    ///     change a mixture without a mixture command.
    ///     Front ends also examine the tick count, <see cref="TimelineRevision" />, and the applied configuration.
    /// </remarks>
    public long MixtureRevision { get; private set; }

    /// <summary>
    ///     Lists the standalone mixtures of the project world.
    /// </summary>
    /// <returns>One frame per live mixture, in slot order.</returns>
    /// <remarks>
    ///     Reading is allowed while the timeline inspects history. The list then shows the mixtures at the inspected
    ///     position.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No project is open.</exception>
    public IReadOnlyList<WorkbenchMixtureFrame> GetMixtures()
    {
        var world = RequireWorld();
        var ids = world.GetGasMixtureIds();
        var frames = new List<WorkbenchMixtureFrame>(ids.Length);
        foreach (var id in ids)
        {
            // The handle is not disposed, because disposing it would free the slot.
            if (!world.TryGetGasMixture(id, out var mixture))
                continue;

            var snapshot = mixture.GetSnapshot();
            var gases = new VoxelGasSnapshot[snapshot.Gases.Length];
            for (int index = 0; index < gases.Length; index++)
                gases[index] = new VoxelGasSnapshot(snapshot.Gases[index].GasId, snapshot.Gases[index].Moles);

            frames.Add(new WorkbenchMixtureFrame(
                id,
                snapshot.Volume,
                snapshot.Temperature,
                snapshot.Pressure,
                snapshot.TotalMoles,
                gases));
        }

        return frames;
    }

    /// <summary>
    ///     Creates an empty standalone mixture in the project world.
    /// </summary>
    /// <param name="volume">
    ///     The container volume, in cubic meters (m³), positive and finite.
    ///     The pressure coefficient <c>R/V</c> must be finite.
    /// </param>
    /// <param name="temperature">The initial temperature, in kelvins (K), nonnegative and finite.</param>
    /// <returns>The id of the new mixture.</returns>
    /// <remarks>
    ///     The world records the creation and ticks the mixture with the grids. The mixture stays until
    ///     <see cref="ReleaseMixture" /> or a timeline move to a position before the creation.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The volume or the temperature is invalid.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public GasMixtureId CreateMixture(float volume, float temperature = AtmosPhysicalConstants.RoomTemperature)
    {
        return EditMixtures(
            "Could not create the mixture",
            () =>
            {
                if (!float.IsFinite(AtmosPhysicalConstants.MolarGasConstant / volume))
                    throw new ArgumentOutOfRangeException(nameof(volume), "The volume must give a finite pressure coefficient.");

                // The world owns the slot. The session keeps only the id, so this handle is dropped, not disposed.
                var id = RequireWorld().CreateGasMixture(volume, temperature).Id;
                Info($"Created {FormatMixture(id)} with {volume:G4} m³ at {temperature:G4} K.", MixtureLogDetails(id));
                return id;
            });
    }

    /// <summary>
    ///     Sets the container volume of a mixture. The stored gas and temperature stay, so the pressure scales
    ///     inversely.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="volume">The new volume, in cubic metres (m³), positive and finite.</param>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The volume is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, the timeline inspects history, or the pressure would not be finite.
    /// </exception>
    public void SetMixtureVolume(GasMixtureId id, float volume)
    {
        EditMixture(
            id,
            "set the volume of",
            mixture =>
            {
                mixture.Volume = volume;
                return $"Set the volume of {FormatMixture(id)} to {mixture.Volume:G4} m³.";
            });
    }

    /// <summary>
    ///     Sets the temperature of a mixture.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="temperature">
    ///     The new temperature, in kelvins (K). The caller must give a finite, nonnegative value.
    /// </param>
    /// <remarks>
    ///     At 0 K, Numos uses the fallback temperature from the configuration to calculate pressure.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The temperature is negative or nonfinite.</exception>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, the timeline shows history, or the calculation gives a nonfinite pressure.
    /// </exception>
    public void SetMixtureTemperature(GasMixtureId id, float temperature)
    {
        EditMixture(
            id,
            "set the temperature of",
            mixture =>
            {
                if (!float.IsFinite(temperature) || temperature < 0f)
                    throw new ArgumentOutOfRangeException(nameof(temperature), "Temperature must be finite and nonnegative.");

                float pressure = mixture.World.Config.CalculatePressure(
                    mixture.TotalMoles, temperature, AtmosPhysicalConstants.MolarGasConstant / mixture.Volume);
                if (!float.IsFinite(pressure))
                    throw new InvalidOperationException("The mixture's pressure exceeds the supported range.");

                mixture.Temperature = temperature;
                return $"Set the temperature of {FormatMixture(id)} to {mixture.Temperature:G4} K.";
            });
    }

    /// <summary>
    ///     Adds gas at its own temperature to a mixture.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="moles">The amount to add, in moles (mol), positive and finite.</param>
    /// <param name="temperature">The temperature of the added gas, in kelvins (K), nonnegative and finite.</param>
    /// <remarks>
    ///     With positive combined heat capacity, the new mixture temperature is the heat-capacity-weighted average
    ///     of the validated temperatures. With zero combined heat capacity, the mixture gets the added gas temperature.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The gas id, amount, or temperature is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, the timeline inspects history, or the resulting amount, heat capacity, or pressure
    ///     exceeds the supported range.
    /// </exception>
    public void AddMixtureGas(GasMixtureId id, int gasId, float moles, float temperature)
    {
        EditMixture(
            id,
            "add gas to",
            mixture =>
            {
                mixture.AddGas(gasId, moles, temperature);
                string gas = DescribeGas(mixture.World.Config.GasRegistry[gasId].Name, gasId);
                return $"Added {moles:G4} mol of {gas} at {temperature:G4} K to {FormatMixture(id)}.";
            });
    }

    /// <summary>
    ///     Sets the amount of one gas in a mixture and keeps the mixture temperature.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="moles">The new amount, in moles (mol), nonnegative and finite. Zero removes the gas.</param>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The gas id or the amount is invalid.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, the timeline inspects history, or the resulting total moles, heat capacity, or pressure
    ///     exceeds the supported range.
    /// </exception>
    public void SetMixtureGas(GasMixtureId id, int gasId, float moles)
    {
        EditMixture(
            id,
            "set gas in",
            mixture =>
            {
                mixture.SetMoles(gasId, moles);
                string gas = DescribeGas(mixture.World.Config.GasRegistry[gasId].Name, gasId);
                return $"Set {gas} in {FormatMixture(id)} to {mixture.GetMoles(gasId):G4} mol.";
            });
    }

    /// <summary>
    ///     Removes every gas from a mixture. The volume and temperature stay.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public void ClearMixture(GasMixtureId id)
    {
        EditMixture(
            id,
            "clear",
            mixture =>
            {
                mixture.Clear();
                return $"Cleared gas from {FormatMixture(id)}.";
            });
    }

    /// <summary>
    ///     Adds an ignition source to a mixture. The next <c>gas-reactions</c> pass that processes the mixture
    ///     consumes the source.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="temperature">The source temperature, in kelvins (K), nonnegative and finite.</param>
    /// <param name="volume">
    ///     The volume the source ignites, in cubic metres (m³), positive and finite. The reaction pass clamps it to the
    ///     mixture volume.
    /// </param>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The temperature or the volume is invalid.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public void IgniteMixture(GasMixtureId id, float temperature, float volume)
    {
        EditMixture(
            id,
            "ignite",
            mixture =>
            {
                NumosToolDefaults.IgniteMixture(mixture, temperature, volume);
                return $"Queued ignition for {FormatMixture(id)} at {temperature:G4} K with a source volume of {volume:G4} m³.";
            });
    }

    /// <summary>
    ///     Sets each input gas of a reaction to its coefficient times <paramref name="extent" />.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="reactionId">The reaction id from <see cref="GetReactions" />.</param>
    /// <param name="extent">The moles of reaction to prepare for, nonnegative and finite.</param>
    /// <remarks>
    ///     The mixture keeps its temperature and the amounts of gases outside the reaction inputs.
    ///     The world validates the new composition before it changes the mixture.
    ///     During recording, the world records one content operation if this command succeeds.
    /// </remarks>
    /// <example>
    ///     An extent of 10 for <c>2 Hydrogen + Oxygen -> 2 Water Vapour</c> sets hydrogen to 20 mol and oxygen to
    ///     10 mol.
    /// </example>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="reactionId" /> names no reaction, <paramref name="extent" /> is invalid, or a calculated gas
    ///     amount is nonfinite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, or the timeline shows history.
    ///     The exception also occurs if the new total moles, heat capacity, or pressure is nonfinite.
    /// </exception>
    public void FillMixtureFromReaction(GasMixtureId id, int reactionId, float extent)
    {
        EditMixture(
            id,
            "fill",
            mixture =>
            {
                if (!float.IsFinite(extent) || extent < 0f)
                {
                    throw new ArgumentOutOfRangeException(
                        nameof(extent), extent, "The reaction extent must be finite and at least 0.");
                }

                var reactions = GetReactions();
                RequireReactionId(reactionId, reactions.Count);
                var inputs = reactions[reactionId].Inputs;
                var amounts = new AtmosGasAmount[inputs.Count];
                for (int i = 0; i < inputs.Count; i++)
                    amounts[i] = new AtmosGasAmount(inputs[i].GasId, inputs[i].Value * extent);

                mixture.SetMoles(amounts);

                return $"Set the reactants in {FormatMixture(id)} for {extent:G4} mol of reaction {reactionId}.";
            });
    }

    /// <summary>
    ///     Frees a mixture's slot and destroys the link sets that use it.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <remarks>
    ///     The world records the release. The id names nothing afterwards, because the slot's next allocation gets a
    ///     new generation.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No live mixture has the id.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public void ReleaseMixture(GasMixtureId id)
    {
        EditMixture(
            id,
            "release",
            mixture =>
            {
                mixture.Dispose();
                return $"Released {FormatMixture(id)}.";
            });
    }

    /// <summary>
    ///     Resolves a mixture, runs <paramref name="edit" /> on it, and logs the message it returns.
    /// </summary>
    private void EditMixture(GasMixtureId id, string action, Func<GasMixture, string> edit)
    {
        EditMixtures(
            $"Could not {action} {FormatMixture(id)}",
            () =>
            {
                Info(edit(RequireMixture(id)), MixtureLogDetails(id));
                return 0;
            });
    }

    private T EditMixtures<T>(string action, Func<T> body)
    {
        try
        {
            return Guard(
                action,
                () =>
                {
                    RequireWorld();
                    ThrowIfInspecting();
                    return body();
                });
        }
        finally
        {
            MixtureRevision++;
        }
    }

    private GasMixture RequireMixture(GasMixtureId id)
    {
        if (!RequireWorld().TryGetGasMixture(id, out var mixture))
            throw new KeyNotFoundException($"{FormatMixture(id)} with ID {id.Slot}.{id.Generation} no longer exists.");

        return mixture;
    }

    private static string FormatMixture(GasMixtureId id)
    {
        return $"Mixture {id.Slot + 1}";
    }

    private static string? MixtureLogDetails(GasMixtureId id) =>
        id.Generation > 1 ? $"Mixture ID {id.Slot}.{id.Generation}." : null;
}
