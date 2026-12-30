using Numos.CoreSim;

namespace Numos.Workbench;

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Applies <see cref="Config" /> to the world, throwing when the world rejects it.
    /// </summary>
    /// <remarks>
    ///     A rejection leaves the world on its previous configuration, so the caller must undo its edit to
    ///     <see cref="Config" />. Prefer <see cref="ApplyConfigChange" />, which does that.
    /// </remarks>
    public void ApplyConfiguration()
    {
        ApplyConfigurationCore(null);
    }

    /// <summary>
    ///     Applies <see cref="Config" /> to the world, reporting the failure instead of throwing.
    /// </summary>
    /// <param name="error">Why the world rejected the configuration, or <see langword="null" /> on success.</param>
    /// <returns><see langword="true" /> when the world accepted the configuration.</returns>
    /// <remarks>
    ///     See <see cref="ApplyConfiguration" /> for how to undo the edit after a rejection.
    /// </remarks>
    public bool TryApplyConfiguration(out string? error)
    {
        return TryApply(ApplyConfiguration, out error);
    }

    /// <summary>
    ///     Applies a candidate configuration to the world and copies the applied values into <see cref="Config" />.
    /// </summary>
    /// <param name="candidate">
    ///     The configuration to apply. The world takes a snapshot of it, so the caller can keep editing it afterwards.
    /// </param>
    /// <param name="error">Why the world rejected the configuration, or <see langword="null" /> on success.</param>
    /// <returns><see langword="true" /> when the world accepted the configuration.</returns>
    /// <remarks>
    ///     A front end edits a copy made with <see cref="AtmosConfig(AtmosConfigSnapshot)" /> and passes it here.
    ///     On failure the world and <see cref="Config" /> both keep their previous values, so nothing needs undoing.
    ///     On success <see cref="Config" /> holds the values the world normalized, and any edit made to it in place
    ///     is gone.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="candidate" /> is <see langword="null" />.</exception>
    public bool TryApplyConfiguration(AtmosConfig candidate, out string? error)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return TryApply(() => ApplyConfigurationCore(candidate), out error);
    }

    private bool ApplyConfigurationCore(AtmosConfig? candidate, List<string>? changes = null)
    {
        var world = RequireWorld();
        ThrowIfInspecting();
        var before = world.Config;
        bool changed = world.SetAtmosConfig(candidate ?? Config!);
        DefinitionRevision++;
        if (candidate is not null)
            SyncConfigFromWorld();

        if (changed)
        {
            Action<string> report = changes == null ? message => Info(message) : changes.Add;
            DescribeConfigurationChanges(before, world.Config, report);
        }

        return changed;
    }

    private bool TryApply(Action apply, out string? error)
    {
        try
        {
            apply();
            error = null;
            return true;
        }
        catch (Exception exception) when (IsConfigurationRejection(exception))
        {
            error = DescribeConfigurationRejection(exception);
            Failed("Could not apply the atmosphere configuration", exception, error);
            return false;
        }
    }

    private static bool IsConfigurationRejection(Exception exception) =>
        exception is ArgumentException or InvalidOperationException or KeyNotFoundException;

    private static string DescribeConfigurationRejection(Exception exception)
    {
        return exception is KeyNotFoundException
            ? $"a gas reaction still refers to a gas that would not be registered ({exception.Message})"
            : exception.Message;
    }

    /// <summary>
    ///     Edits <see cref="Config" /> and applies it, restoring the old values when the world rejects the edit.
    /// </summary>
    /// <param name="edit">The change to make. It can change scalars, the gas registry, and solver configurations.</param>
    /// <param name="description">What the edit does, for the log and the exception message.</param>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new configuration.</exception>
    public void ApplyConfigChange(Action<AtmosConfig> edit, string description = "change the configuration")
    {
        var config = RequireConfig();
        ThrowIfInspecting();
        var restore = AtmosConfigEditor.Capture(config);
        try
        {
            edit(config);
        }
        catch
        {
            restore();
            throw;
        }

        try
        {
            ApplyConfiguration();
        }
        catch (Exception exception) when (IsConfigurationRejection(exception))
        {
            restore();
            string reason = DescribeConfigurationRejection(exception);
            Failed($"Could not {description}", exception, reason);
            throw new ConfigurationRejectedException($"Could not {description}: {reason}", reason);
        }
    }

    /// <summary>
    ///     Resets the editable <see cref="AtmosConfig" /> and solver settings to their defaults in one operation.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The gas registry stays as it is. The method removes a solver configuration if tools can edit all its
    ///         members, so the stages that read it use their defaults. A solver configuration with a member that tools
    ///         cannot edit, such as a list of reactions, stays. Its editable members change to the value of the
    ///         registered default, and the other members keep their values. An entry with no registered type or no
    ///         default value stays as it is.
    ///     </para>
    ///     <para>
    ///         The reset records one timeline entry if the configuration changes.
    ///         <see cref="ResetSolverConfiguration" /> resets one configuration.
    ///     </para>
    /// </remarks>
    /// <exception cref="ConfigurationRejectedException">The world rejected the defaults.</exception>
    public void ResetConfiguration()
    {
        ApplyConfigChange(
            config =>
            {
                AtmosConfigSettings.CopyAtmosScalars(new AtmosConfig(), config);
                ResetSolverConfigurations(config.SolverConfigurations);
            },
            "reset the settings");
    }

    /// <summary>
    ///     Registers a gas with its components and applies the configuration as one change.
    /// </summary>
    /// <param name="gas">The gas. The method trims its name.</param>
    /// <param name="components">
    ///     The gas components to attach, from <see cref="GasComponentEntry.Create{T}" />, or <see langword="null" />
    ///     for none. If two entries have the same type, the last entry replaces the first one. Two entries of different
    ///     types with one key cause an <see cref="InvalidOperationException" />.
    /// </param>
    /// <returns>The new gas id.</returns>
    /// <remarks>
    ///     The method makes sure that the molar Cv is finite and at least 0, and that each component member is in its
    ///     <c>[Range]</c>. It attaches members without a range as given.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The gas or one of its components is invalid, or a different gas has its name.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     Two entries of different types have the same key, no project is open, or the timeline inspects history.
    /// </exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new registry.</exception>
    public int AddGas(GasProperties gas, IEnumerable<GasComponentEntry>? components = null)
    {
        var config = RequireConfig();
        string name = gas.Name?.Trim() ?? string.Empty;
        try
        {
            ThrowIfInspecting();
            if (name.Length == 0)
                throw new ArgumentException("Could not add the gas: a name is required.", nameof(gas));

            GasComponentEntry[] entries = components?.ToArray() ?? [];
            if (!float.IsFinite(gas.MolarHeatCapacityAtConstantVolume) || gas.MolarHeatCapacityAtConstantVolume < 0f)
                throw new ArgumentException($"Could not add {name}: molar Cv must be finite and at least 0.", nameof(gas));

            if (FindRangeError(entries) is { } rangeError)
                throw new ArgumentException($"Could not add {name}: {rangeError}", nameof(components));

            foreach (var registered in config.GasRegistry)
            {
                if (registered.Name == name)
                {
                    throw new ArgumentException(
                        $"Could not add {name}: a gas with that name is already registered.",
                        nameof(gas));
                }
            }

            gas.Name = name;
            ApplyConfigChange(
                c =>
                {
                    int added = c.GasRegistry.Count;
                    c.GasRegistry.Add(gas);
                    foreach (var entry in entries)
                        c.GasRegistry.SetComponent(added, entry);
                },
                $"add {name}");
        }
        catch (Exception exception) when (exception is not ConfigurationRejectedException)
        {
            Failed("Could not add the gas", exception);
            throw;
        }

        return config.GasRegistry.Count - 1;
    }

    private static string? FindRangeError(GasComponentEntry[] entries)
    {
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            foreach (var member in entry.Members)
            {
                if (WorkbenchStateValues.ValidateRange(member, member.GetValue(entry.Value)) is { } error)
                    return $"gas component '{entry.Key}': {error}";
            }
        }

        return null;
    }

    /// <summary>
    ///     Removes a gas from the registry and applies the configuration.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="InvalidOperationException">
    ///     No project is open, the timeline inspects history, a chunk holds the gas or a later gas, or a standalone
    ///     mixture is live. The caller must remove those chunks and release every mixture first because gas IDs
    ///     after the removed gas decrease by one.
    /// </exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new registry.</exception>
    public void RemoveGas(int gasId)
    {
        var world = RequireWorld();
        var config = Config!;
        try
        {
            ThrowIfInspecting();
            if (gasId < 0 || gasId >= config.GasRegistry.Count)
                throw new ArgumentOutOfRangeException(nameof(gasId), $"Gas id {gasId} is not registered.");

            string name = config.GasRegistry[gasId].Name;
            foreach (var simulation in world.Simulations)
            foreach (var handle in simulation.GetChunkHandles())
            {
                var snapshot = simulation.GetChunkSnapshot(handle);
                if (snapshot.Gases.Any(gas => gas.GasId >= gasId))
                {
                    throw new InvalidOperationException(
                        $"Could not remove {name}: a chunk holds it or a gas added after it. " +
                        "Remove those chunks first.");
                }
            }

            // If the host removes a gas from the registry, live mixtures can use the same IDs for different gases.
            if (world.GetGasMixtureIds() is { Length: > 0 } mixtures)
            {
                throw new InvalidOperationException(
                    $"Could not remove {name}: {mixtures.Length} standalone mixture(s) exist. " +
                    "Release every mixture first so gas IDs remain stable.");
            }

            ApplyConfigChange(c => c.GasRegistry.RemoveAt(gasId), $"remove {name}");
        }
        catch (Exception exception) when (exception is not ConfigurationRejectedException)
        {
            Failed("Could not remove the gas", exception);
            throw;
        }
    }
}
