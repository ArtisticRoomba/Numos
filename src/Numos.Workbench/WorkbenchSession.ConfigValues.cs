using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.Workbench;

public sealed partial class WorkbenchSession
{
    private static readonly SolverConfigurationTypes ConfigurationTypes = new();

    /// <summary>
    ///     Reads the <see cref="AtmosConfig" /> members of the project's configuration, in declaration order.
    /// </summary>
    /// <remarks>
    ///     The gas registry is a collection member, so the method lists it as read-only with its gas count. Edit gases
    ///     with <see cref="AddGas" />, <see cref="RemoveGas" />, and the gas component methods.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No project is open.</exception>
    public IReadOnlyList<WorkbenchStateMember> GetAtmosConfigMembers()
    {
        return AtmosConfigEditor.GetAtmosConfigMembers(RequireConfig());
    }

    /// <summary>
    ///     Parses a value and applies it to one <see cref="AtmosConfig" /> member as one recorded configuration change.
    /// </summary>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">
    ///     The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> gives the format.
    /// </param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     The change keeps the gas registry and all solver configurations.
    /// </remarks>
    /// <exception cref="KeyNotFoundException"><see cref="AtmosConfig" /> has no such member.</exception>
    /// <exception cref="ArgumentException">
    ///     The text does not parse for the member's type, or the value is outside the member's <c>[Range]</c>.
    /// </exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new configuration.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The member is read-only to tools, no project is open, or the timeline inspects history.
    /// </exception>
    public WorkbenchStateMember SetAtmosConfigMember(string member, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return GuardConfig(
            $"Could not set '{member}' of the atmosphere configuration",
            () =>
            {
                WorkbenchStateMember result = null!;
                ApplyConfigChange(c => result = AtmosConfigEditor.SetAtmosConfigMember(c, member, value), $"set {member}");
                Info($"Set '{member}' of the atmosphere configuration to {result.Text}.");
                return result;
            });
    }

    /// <summary>
    ///     Lists each registered solver configuration key and each key that the configuration holds, in ordinal key
    ///     order.
    /// </summary>
    /// <remarks>
    ///     A key that the configuration does not hold shows the value that the default of its type builds. A
    ///     configuration type registers when code in its assembly first runs, so the list has no key from an assembly
    ///     that did not run.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No project is open.</exception>
    public IReadOnlyList<WorkbenchSolverConfiguration> GetSolverConfigurations()
    {
        return AtmosConfigEditor.GetSolverConfigurations(RequireConfig());
    }

    /// <summary>
    ///     Parses a value and applies it to one member of a solver configuration as one recorded configuration change.
    /// </summary>
    /// <param name="key">The solver configuration key.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">
    ///     The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> gives the format.
    /// </param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     When the configuration holds no entry with <paramref name="key" />, the change adds the registered default
    ///     with the one member changed.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">
    ///     No type is registered under <paramref name="key" />, or it has no such member.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     The text does not parse for the member's type, or the value is outside the member's <c>[Range]</c>.
    /// </exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new configuration.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The member is read-only to tools, the key has no entry and no default value, no project is open, or the
    ///     timeline inspects history.
    /// </exception>
    public WorkbenchStateMember SetSolverConfigurationMember(string key, string member, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return GuardConfig(
            $"Could not set '{member}' of solver configuration '{key}'",
            () =>
            {
                WorkbenchStateMember result = null!;
                ApplyConfigChange(
                    c => result = AtmosConfigEditor.SetSolverConfigurationMember(c, key, member, value),
                    $"set {member} of {key}");

                Info($"Set '{member}' of solver configuration '{key}' to {result.Text}.");
                return result;
            });
    }

    /// <summary>
    ///     Removes the solver configuration entry with a key as one recorded configuration change, so the stages that
    ///     read it use their defaults.
    /// </summary>
    /// <param name="key">The solver configuration key.</param>
    /// <returns>
    ///     <see langword="true" /> when the configuration held an entry. If it did not, the method changes and records
    ///     nothing.
    /// </returns>
    /// <remarks>
    ///     The removal also discards members that tools cannot edit, such as a list of reactions.
    ///     <see cref="ResetConfiguration" /> keeps those.
    /// </remarks>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new configuration.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public bool ResetSolverConfiguration(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return GuardConfig(
            $"Could not reset solver configuration '{key}'",
            () =>
            {
                var config = RequireConfig();
                ThrowIfInspecting();
                if (AtmosConfigEditor.FindSolverConfiguration(config, key) is null)
                    return false;

                ApplyConfigChange(c => AtmosConfigEditor.ResetSolverConfiguration(c, key), $"reset {key}");
                Info($"Reset solver configuration '{key}' to its defaults.");
                return true;
            });
    }

    /// <summary>
    ///     Lists each registered gas component key, in ordinal order.
    /// </summary>
    /// <remarks>
    ///     A component type registers when code in its assembly first runs, so the list has no key from an assembly
    ///     that did not run.
    /// </remarks>
    public IReadOnlyList<string> GetGasComponentKeys()
    {
        return AtmosConfigEditor.GetGasComponentKeys();
    }

    /// <summary>
    ///     Reads the components that a gas holds, in the order of the registry.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="InvalidOperationException">No project is open.</exception>
    public IReadOnlyList<WorkbenchComponentState> GetGasComponents(int gasId)
    {
        return AtmosConfigEditor.GetGasComponents(RequireConfig(), gasId);
    }

    /// <summary>
    ///     Attaches the <see cref="NumosToolDefaults.TryCreateGasComponent">tool default</see> of a gas component to a
    ///     gas as one recorded configuration change.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <returns>The new component.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     No component type is registered under <paramref name="key" />.
    /// </exception>
    /// <exception cref="ArgumentException">The gas holds a component with the key <paramref name="key" />.</exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new registry.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public WorkbenchComponentState AddGasComponent(int gasId, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return GuardConfig(
            $"Could not add gas component '{key}'",
            () =>
            {
                string gas = AtmosConfigEditor.RequireGas(RequireConfig(), gasId);
                WorkbenchComponentState result = null!;
                ApplyConfigChange(c => result = AtmosConfigEditor.AddGasComponent(c, gasId, key), $"add {key} to {gas}");
                Info($"Added gas component '{key}' to {gas}.");
                return result;
            });
    }

    /// <summary>
    ///     Parses a value and applies it to one member of a gas component as one recorded configuration change.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">
    ///     The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> gives the format.
    /// </param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     The session makes sure that the value is in the <c>[Range]</c> of the member. Numos stores a component as
    ///     given, so a component without a range accepts all values that parse.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     The gas holds no component with the key <paramref name="key" />, or the component has no such member.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     The text does not parse for the member's type, or the value is outside the member's <c>[Range]</c>.
    /// </exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new registry.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The member is read-only to tools, no project is open, or the timeline inspects history.
    /// </exception>
    public WorkbenchStateMember SetGasComponentMember(int gasId, string key, string member, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return GuardConfig(
            $"Could not set '{member}' of gas component '{key}'",
            () =>
            {
                string gas = AtmosConfigEditor.RequireGas(RequireConfig(), gasId);
                WorkbenchStateMember result = null!;
                ApplyConfigChange(
                    c => result = AtmosConfigEditor.SetGasComponentMember(c, gasId, key, member, value),
                    $"set {member} of {key} on {gas}");

                Info($"Set '{member}' of gas component '{key}' on {gas} to {result.Text}.");
                return result;
            });
    }

    /// <summary>
    ///     Removes a component from a gas as one recorded configuration change.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <returns>
    ///     <see langword="true" /> when the gas held the component. If it did not, the method changes and records
    ///     nothing.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new registry.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public bool RemoveGasComponent(int gasId, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return GuardConfig(
            $"Could not remove gas component '{key}'",
            () =>
            {
                var config = RequireConfig();
                ThrowIfInspecting();
                string gas = AtmosConfigEditor.RequireGas(config, gasId);
                if (AtmosConfigEditor.FindGasComponent(config, gasId, key) is null)
                    return false;

                ApplyConfigChange(c => AtmosConfigEditor.RemoveGasComponent(c, gasId, key), $"remove {key} from {gas}");
                Info($"Removed gas component '{key}' from {gas}.");
                return true;
            });
    }

    /// <summary>
    ///     Applies edits in order to the project's configuration as one recorded configuration change.
    /// </summary>
    /// <param name="edits">The edits. A later edit sees the result of the earlier ones.</param>
    /// <returns>
    ///     <see langword="true" /> when the list held an edit. An empty list changes and records nothing.
    /// </returns>
    /// <remarks>
    ///     The change is all or nothing. When an edit throws or the world rejects the result, the configuration keeps
    ///     its values from before the first edit, and the timeline records nothing.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">An edit names an unknown key or member.</exception>
    /// <exception cref="ArgumentException">An edit's value does not parse or is out of range.</exception>
    /// <exception cref="ConfigurationRejectedException">The world rejected the new configuration.</exception>
    /// <exception cref="InvalidOperationException">
    ///     An edit names a member that is read-only to tools, no project is open, or the timeline inspects history.
    /// </exception>
    public bool ApplyConfigEdits(IReadOnlyList<WorkbenchConfigEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (edits.Count == 0)
            return false;

        string description = string.Join(", ", edits.Select(static edit => edit.Description));
        return GuardConfig(
            $"Could not {description}",
            () =>
            {
                ApplyConfigChange(c => AtmosConfigEditor.Apply(c, edits), description);
                Info($"Applied {edits.Count} configuration edits: {description}.");
                return true;
            });
    }

    // ApplyConfigChange writes a rejection to the log, so this method writes only the other failures to the log.
    private T GuardConfig<T>(string action, Func<T> body)
    {
        try
        {
            return body();
        }
        catch (Exception exception) when (exception is not ConfigurationRejectedException)
        {
            Failed(action, exception);
            throw;
        }
    }

    private static void ResetSolverConfigurations(List<IAtmosSolverConfiguration> entries)
    {
        for (int index = entries.Count - 1; index >= 0; index--)
        {
            var entry = entries[index];
            if (!ConfigurationTypes.TryGetMembers(entry.Key, out var members))
                continue;

            if (members.All(member => member.WithValue is not null))
            {
                entries.RemoveAt(index);
                continue;
            }

            if (!ConfigurationTypes.TryCreateDefault(entry.Key, out var defaults))
                continue;

            object reset = entry;
            foreach (var member in members)
            {
                if (member.WithValue is { } withValue)
                    reset = withValue(reset, member.GetValue(defaults));
            }

            entries[index] = (IAtmosSolverConfiguration)reset;
        }
    }
}
