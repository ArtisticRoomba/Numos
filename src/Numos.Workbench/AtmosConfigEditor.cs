using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.Workbench;

/// <summary>
///     Reads and edits the members of an <see cref="AtmosConfig" />, its solver configurations, and its gas components
///     by name. The configuration can be one that no world uses.
/// </summary>
/// <remarks>
///     Each edit changes the given instance in place, so a front end can edit a draft configuration and apply it later.
///     The methods check the <c>[Range]</c> of the member but do not send a query to a world, so a world can reject the
///     result when the host applies it. <see cref="WorkbenchSession.ApplyConfigChange" /> runs the same edits.
/// </remarks>
public static class AtmosConfigEditor
{
    private static readonly SolverConfigurationTypes ConfigurationTypes = new();
    private static readonly GasComponentTypes ComponentTypes = new();

    /// <summary>
    ///     Reads the <see cref="AtmosConfig" /> members of a configuration, in declaration order.
    /// </summary>
    /// <param name="config">The configuration to read.</param>
    /// <remarks>
    ///     The gas registry is a collection member, so the method lists it as read-only with its gas count.
    /// </remarks>
    public static IReadOnlyList<WorkbenchStateMember> GetAtmosConfigMembers(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return WorkbenchSession.ReadMembers(config, NumosState.StateMembers<AtmosConfig>());
    }

    /// <summary>
    ///     Parses a value and stores it in one <see cref="AtmosConfig" /> member.
    /// </summary>
    /// <param name="config">
    ///     The configuration to change. Its gas registry and solver configurations stay as they are.
    /// </param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">
    ///     The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> gives the format.
    /// </param>
    /// <returns>The member after the change.</returns>
    /// <exception cref="KeyNotFoundException"><see cref="AtmosConfig" /> has no such member.</exception>
    /// <exception cref="ArgumentException">
    ///     The text does not parse for the member's type, or the value is outside the member's <c>[Range]</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">The member is read-only to tools.</exception>
    public static WorkbenchStateMember SetAtmosConfigMember(AtmosConfig config, string member, string? value)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        const string owner = "atmosphere configuration";
        var descriptor = WorkbenchSession.FindEditableMember(NumosState.StateMembers<AtmosConfig>(), member, owner, copy: true);
        WriteAtmosConfigMember(config, WorkbenchSession.ParseValue(descriptor, value));
        return WorkbenchStateValues.Read(descriptor, config);
    }

    internal static void ApplyAtmosConfigMember(AtmosConfig config, ParsedStateValue parsed)
    {
        var bound = BindParsedValue(NumosState.StateMembers<AtmosConfig>(), "atmosphere configuration", parsed);
        WriteAtmosConfigMember(config, bound);
    }

    private static void WriteAtmosConfigMember(AtmosConfig config, ParsedStateValue parsed)
    {
        AtmosConfigSettings.CopyAtmosScalars((AtmosConfig)parsed.Descriptor.WithValue!(config, parsed.Value), config);
    }

    /// <summary>
    ///     Lists each registered solver configuration key and each key that a configuration holds, in ordinal key
    ///     order.
    /// </summary>
    /// <param name="config">The configuration to read.</param>
    /// <remarks>
    ///     A key that the configuration does not hold shows the value that the default of its type builds. A
    ///     configuration type registers when code in its assembly first runs, so the list has no key from an assembly
    ///     that did not run.
    /// </remarks>
    public static IReadOnlyList<WorkbenchSolverConfiguration> GetSolverConfigurations(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var keys = new SortedSet<string>(ConfigurationTypes.Keys, StringComparer.Ordinal);
        foreach (var entry in config.SolverConfigurations)
            keys.Add(entry.Key);

        var result = new List<WorkbenchSolverConfiguration>(keys.Count);
        foreach (string key in keys)
        {
            var present = FindSolverConfiguration(config, key);
            object? instance = present;
            if (instance is null && ConfigurationTypes.TryCreateDefault(key, out var created))
                instance = created;

            IReadOnlyList<WorkbenchStateMember> members = instance is not null &&
                                                          ConfigurationTypes.TryGetMembers(key, out var descriptors)
                ? WorkbenchSession.ReadMembers(instance, descriptors)
                : [];

            result.Add(new WorkbenchSolverConfiguration(key, present is not null, members));
        }

        return result;
    }

    /// <summary>
    ///     Parses a value and stores it in one member of a solver configuration.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="key">The solver configuration key.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">
    ///     The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> gives the format.
    /// </param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     The new entry replaces the old entry in <see cref="AtmosConfig.SolverConfigurations" />. When the
    ///     configuration holds no entry with <paramref name="key" />, the method appends the registered default with
    ///     the one member changed.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">
    ///     No type is registered under <paramref name="key" />, or it has no such member.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     The text does not parse for the member's type, or the value is outside the member's <c>[Range]</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The member is read-only to tools, or the key has no entry and no default value.
    /// </exception>
    public static WorkbenchStateMember SetSolverConfigurationMember(
        AtmosConfig config, string key, string member, string? value)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        var descriptors = GetSolverConfigurationMembers(key);
        string owner = $"solver configuration '{key}'";
        var descriptor = WorkbenchSession.FindEditableMember(descriptors, member, owner, copy: true);
        var changed = WriteSolverConfigurationMember(config, key, WorkbenchSession.ParseValue(descriptor, value));
        return WorkbenchStateValues.Read(descriptor, changed);
    }

    internal static void ApplySolverConfigurationMember(AtmosConfig config, string key, ParsedStateValue parsed)
    {
        var bound = BindParsedValue(GetSolverConfigurationMembers(key), $"solver configuration '{key}'", parsed);
        WriteSolverConfigurationMember(config, key, bound);
    }

    private static IReadOnlyList<AtmosStateMember> GetSolverConfigurationMembers(string key)
    {
        return ConfigurationTypes.TryGetMembers(key, out var descriptors)
            ? descriptors
            : throw new KeyNotFoundException($"No solver configuration type is registered under '{key}'.");
    }

    private static IAtmosSolverConfiguration WriteSolverConfigurationMember(
        AtmosConfig config, string key, ParsedStateValue parsed)
    {
        IAtmosSolverConfiguration current = FindSolverConfiguration(config, key) ??
                                            (ConfigurationTypes.TryCreateDefault(key, out var created)
                                                ? created
                                                : throw new InvalidOperationException(
                                                    $"The configuration holds no '{key}' entry and its type has no default value."));

        var changed = (IAtmosSolverConfiguration)parsed.Descriptor.WithValue!(current, parsed.Value);
        int index = config.SolverConfigurations.FindIndex(entry => entry.Key == key);
        if (index >= 0)
            config.SolverConfigurations[index] = changed;
        else
            config.SolverConfigurations.Add(changed);

        return changed;
    }

    /// <summary>
    ///     Removes the solver configuration entry with a key, so the stages that read it use their defaults.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="key">The solver configuration key.</param>
    /// <returns><see langword="true" /> when the configuration held an entry.</returns>
    /// <remarks>
    ///     The removal also discards members that tools cannot edit, such as a list of reactions.
    ///     <see cref="ResetSolverConfigurationMembers" /> keeps those.
    /// </remarks>
    public static bool ResetSolverConfiguration(AtmosConfig config, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return config.SolverConfigurations.RemoveAll(entry => entry.Key == key) > 0;
    }

    /// <summary>
    ///     Resets the members that tools can edit in the solver configuration entry with a key, and keeps the members
    ///     that tools cannot edit, such as a list of reactions.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="key">The solver configuration key.</param>
    /// <returns>
    ///     <see langword="true" /> when the configuration changed. The method returns <see langword="false" /> and
    ///     changes nothing when the configuration holds no entry with <paramref name="key" />, or when the editable
    ///     members already hold their default values.
    /// </returns>
    /// <remarks>
    ///     The method removes the entry when tools can edit all its members, so the stages that read it use their
    ///     defaults. It also removes an entry whose key has no registered type or no default value.
    /// </remarks>
    public static bool ResetSolverConfigurationMembers(AtmosConfig config, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var entries = config.SolverConfigurations;
        int index = entries.FindIndex(entry => entry.Key == key);
        if (index < 0)
            return false;

        switch (ResetEntry(entries, index))
        {
            case EntryReset.Unregistered:
                entries.RemoveAt(index);
                return true;
            case EntryReset.Unchanged:
                return false;
            default:
                return true;
        }
    }

    /// <summary>
    ///     Resets the entry at <paramref name="index" /> and returns the result.
    /// </summary>
    internal static EntryReset ResetEntry(List<IAtmosSolverConfiguration> entries, int index)
    {
        var entry = entries[index];
        if (!ConfigurationTypes.TryGetMembers(entry.Key, out var members))
            return EntryReset.Unregistered;

        if (members.All(IsToolWritable))
        {
            entries.RemoveAt(index);
            return EntryReset.Removed;
        }

        if (!ConfigurationTypes.TryCreateDefault(entry.Key, out var defaults))
            return EntryReset.Unregistered;

        object reset = entry;
        bool changed = false;
        foreach (var member in members)
        {
            object? value = member.GetValue(defaults);
            if (member.WithValue is { } withValue && !Equals(member.GetValue(entry), value))
            {
                reset = withValue(reset, value);
                changed = true;
            }
        }

        if (!changed)
            return EntryReset.Unchanged;

        entries[index] = (IAtmosSolverConfiguration)reset;
        return EntryReset.Reset;
    }

    // The generator gives a member of a type built from data a copy function and never a writer, so CanWrite is
    // false on every member of a generated solver configuration.
    private static bool IsToolWritable(AtmosStateMember member) => member.CanWrite || member.WithValue is not null;

    /// <summary>
    ///     Gets <see langword="true" /> if a configuration holds an entry for a solver configuration key that a tool
    ///     can reset. Such an entry has a member that a tool can write, with a value that is different from the
    ///     registered default.
    /// </summary>
    /// <param name="config">The configuration to read.</param>
    /// <param name="key">The solver configuration key.</param>
    /// <returns>
    ///     <see langword="false" /> when the configuration holds no entry with <paramref name="key" />. If the key of
    ///     an entry has no registered default, the entry counts as changed.
    /// </returns>
    public static bool DiffersFromDefault(AtmosConfig config, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(key);
        if (FindSolverConfiguration(config, key) is not { } present)
            return false;

        if (!ConfigurationTypes.TryGetMembers(key, out var members) ||
            !ConfigurationTypes.TryCreateDefault(key, out var defaults))
            return true;

        foreach (var member in members)
        {
            if (IsToolWritable(member) &&
                !Equals(member.GetValue(present), member.GetValue(defaults)))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Lists each registered gas component key, in ordinal order.
    /// </summary>
    /// <remarks>
    ///     A component type registers when code in its assembly first runs, so the list has no key from an assembly
    ///     that did not run.
    /// </remarks>
    public static IReadOnlyList<string> GetGasComponentKeys()
    {
        return ComponentTypes.Keys.ToArray();
    }

    /// <summary>
    ///     Reads the components that a gas holds, in the order of the registry.
    /// </summary>
    /// <param name="config">The configuration to read.</param>
    /// <param name="gasId">The registered gas id.</param>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    public static IReadOnlyList<WorkbenchComponentState> GetGasComponents(AtmosConfig config, int gasId)
    {
        ArgumentNullException.ThrowIfNull(config);
        RequireGas(config, gasId);
        var components = new List<WorkbenchComponentState>();
        foreach (var entry in config.GasRegistry.GetComponents(gasId))
            components.Add(new WorkbenchComponentState(entry.Key, WorkbenchSession.ReadMembers(entry.Value, entry.Members)));

        return components;
    }

    /// <summary>
    ///     Attaches the <see cref="NumosToolDefaults.TryCreateGasComponent">tool default</see> of a gas component to a
    ///     gas.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <returns>The new component.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     No component type is registered under <paramref name="key" />.
    /// </exception>
    /// <exception cref="ArgumentException">The gas holds a component with the key <paramref name="key" />.</exception>
    public static WorkbenchComponentState AddGasComponent(AtmosConfig config, int gasId, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        string gas = RequireGas(config, gasId);
        if (FindGasComponent(config, gasId, key) is not null)
            throw new ArgumentException($"{gas} already holds gas component '{key}'.", nameof(key));

        if (!NumosToolDefaults.TryCreateGasComponent(key, out var entry))
            throw new KeyNotFoundException($"No gas component type is registered under '{key}'.");

        config.GasRegistry.SetComponent(gasId, entry);
        return new WorkbenchComponentState(key, WorkbenchSession.ReadMembers(entry.Value, entry.Members));
    }

    /// <summary>
    ///     Parses a value and stores it in one member of a component that a gas holds.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">
    ///     The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> gives the format.
    /// </param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     The method makes sure that the value is in the <c>[Range]</c> of the member. Numos stores a component as
    ///     given, so a component without a range accepts all values that parse.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     The gas holds no component with the key <paramref name="key" />, or the component has no such member.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     The text does not parse for the member's type, or the value is outside the member's <c>[Range]</c>.
    /// </exception>
    /// <exception cref="InvalidOperationException">The member is read-only to tools.</exception>
    public static WorkbenchStateMember SetGasComponentMember(
        AtmosConfig config, int gasId, string key, string member, string? value)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        var entry = GetGasComponent(config, gasId, key);
        string owner = $"gas component '{key}'";
        var descriptor = WorkbenchSession.FindEditableMember(entry.Members, member, owner, copy: true);
        var changed = WriteGasComponentMember(config, gasId, entry, WorkbenchSession.ParseValue(descriptor, value));
        return WorkbenchStateValues.Read(descriptor, changed.Value);
    }

    internal static void ApplyGasComponentMember(AtmosConfig config, int gasId, string key, ParsedStateValue parsed)
    {
        var entry = GetGasComponent(config, gasId, key);
        var bound = BindParsedValue(entry.Members, $"gas component '{key}'", parsed);
        WriteGasComponentMember(config, gasId, entry, bound);
    }

    private static GasComponentEntry GetGasComponent(AtmosConfig config, int gasId, string key)
    {
        string gas = RequireGas(config, gasId);
        return FindGasComponent(config, gasId, key) ??
               throw new KeyNotFoundException($"{gas} holds no gas component '{key}'.");
    }

    private static GasComponentEntry WriteGasComponentMember(
        AtmosConfig config, int gasId, GasComponentEntry entry, ParsedStateValue parsed)
    {
        var changed = entry.With(parsed.Descriptor, parsed.Value);
        config.GasRegistry.SetComponent(gasId, changed);
        return changed;
    }

    /// <summary>
    ///     Removes a component from a gas.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <returns><see langword="true" /> when the gas held the component.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    public static bool RemoveGasComponent(AtmosConfig config, int gasId, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        RequireGas(config, gasId);
        return config.GasRegistry.RemoveComponent(gasId, key);
    }

    /// <summary>
    ///     Applies edits in order to a configuration, all or none.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="edits">The edits. A later edit sees the result of the earlier ones.</param>
    /// <remarks>
    ///     When an edit throws, the method restores the scalars, the gas registry, and the solver configurations of
    ///     <paramref name="config" /> to their values before the first edit, then throws the exception again.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">An edit names an unknown key or member.</exception>
    /// <exception cref="ArgumentException">An edit's value does not parse or is out of range.</exception>
    /// <exception cref="InvalidOperationException">An edit names a member that is read-only to tools.</exception>
    public static void Apply(AtmosConfig config, IEnumerable<WorkbenchConfigEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(edits);
        var restore = Capture(config);
        try
        {
            foreach (var edit in edits)
                edit.ApplyTo(config);
        }
        catch
        {
            restore();
            throw;
        }
    }

    /// <summary>
    ///     Copies the scalars, the gas registry, and the solver configuration list of a configuration. It returns an
    ///     action that writes the copies back.
    /// </summary>
    internal static Action Capture(AtmosConfig config)
    {
        var scalars = new AtmosConfig();
        AtmosConfigSettings.CopyAtmosScalars(config, scalars);
        var registry = new GasRegistry(config.GasRegistry);
        var solvers = config.SolverConfigurations.ToList();
        return () =>
        {
            AtmosConfigSettings.CopyAtmosScalars(scalars, config);
            config.GasRegistry = registry;
            config.SolverConfigurations = solvers;
        };
    }

    internal static IAtmosSolverConfiguration? FindSolverConfiguration(AtmosConfig config, string key)
    {
        return config.SolverConfigurations.FirstOrDefault(entry => entry.Key == key);
    }

    internal static GasComponentEntry? FindGasComponent(AtmosConfig config, int gasId, string key)
    {
        return config.GasRegistry.GetComponents(gasId).FirstOrDefault(entry => entry.Key == key);
    }

    internal static string RequireGas(AtmosConfig config, int gasId)
    {
        if (gasId < 0 || gasId >= config.GasRegistry.Count)
            throw new ArgumentOutOfRangeException(nameof(gasId), $"Gas id {gasId} is not registered.");

        return config.GasRegistry[gasId].Name;
    }

    private static ParsedStateValue BindParsedValue(
        IReadOnlyList<AtmosStateMember> descriptors, string owner, ParsedStateValue parsed)
    {
        string name = parsed.Descriptor.Name;
        if (!WorkbenchStateValues.TryFindEditableMember(descriptors, name, copy: true, out var descriptor, out var failure))
        {
            throw failure == WorkbenchValueError.UnknownMember
                ? new ArgumentException($"The {owner} has no state member '{name}'.", "value")
                : new ArgumentException($"'{name}' of the {owner} is read-only to tools.", "value");
        }

        if (descriptor.ValueType != parsed.Descriptor.ValueType)
            throw new ArgumentException($"'{descriptor.Name}' of the {owner} requires a {descriptor.ValueType} value.", "value");

        if (WorkbenchStateValues.ValidateRange(descriptor, parsed.Value) is { } error)
            throw new ArgumentOutOfRangeException("value", error);

        return new ParsedStateValue(descriptor, parsed.Value);
    }

    /// <summary>
    ///     Gets the outcome of <see cref="ResetEntry" />.
    /// </summary>
    internal enum EntryReset
    {
        /// <summary>
        ///     The key has no registered members or default, and the entry stays.
        /// </summary>
        Unregistered,

        /// <summary>
        ///     Tools can edit every member, so the entry is gone.
        /// </summary>
        Removed,

        /// <summary>
        ///     The entry is a copy with the editable members at their defaults.
        /// </summary>
        Reset,

        /// <summary>
        ///     The editable members already held their defaults, and the entry stays.
        /// </summary>
        Unchanged,
    }
}
