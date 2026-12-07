using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.Workbench;

/// <summary>
///     Reads and edits the members of an <see cref="AtmosConfig" />, its solver configurations, and its gas components
///     by name, on a configuration that no world needs to hold.
/// </summary>
/// <remarks>
///     <para>
///         Each edit changes the given instance in place. A scalar edit copies the new values back into it, a solver
///         configuration edit replaces the entry in <see cref="AtmosConfig.SolverConfigurations" />, and a gas
///         component edit goes through <see cref="AtmosConfig.GasRegistry" />. A front end can so edit a draft
///         configuration and apply it later.
///     </para>
///     <para>
///         The methods parse values with <see cref="WorkbenchStateValues.TryParse" /> and check the member's
///         <c>[Range]</c>. They do not ask a world, so a world can still reject the result when it is applied.
///         <see cref="WorkbenchSession" /> runs the same edits through <see cref="WorkbenchSession.ApplyConfigChange" />.
///     </para>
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
    ///     The gas registry is a collection member, so it is listed read-only with its gas count.
    /// </remarks>
    public static IReadOnlyList<WorkbenchStateMember> GetAtmosConfigMembers(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return WorkbenchSession.ReadMembers(config, NumosState.StateMembers<AtmosConfig>());
    }

    /// <summary>
    ///     Parses a value and stores it in one <see cref="AtmosConfig" /> member.
    /// </summary>
    /// <param name="config">The configuration to change. Its gas registry and solver configurations stay as they are.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> describes it.</param>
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
        var descriptor = WorkbenchSession.FindMember(NumosState.StateMembers<AtmosConfig>(), member, owner);
        var withValue = RequireWithValue(descriptor, owner);
        object? parsed = WorkbenchSession.ParseValue(descriptor, value);
        AtmosConfigSettings.CopyAtmosScalars((AtmosConfig)withValue(config, parsed), config);
        return WorkbenchStateValues.Read(descriptor, config);
    }

    /// <summary>
    ///     Lists every registered solver configuration key and each key a configuration holds, in ordinal key order.
    /// </summary>
    /// <param name="config">The configuration to read.</param>
    /// <remarks>
    ///     A key the configuration does not hold shows the value its type's default builds. A configuration type
    ///     registers when code in its assembly first runs, so a key from an assembly that has not run yet is missing.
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
    /// <param name="value">The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> describes it.</param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     The new entry takes the place of the old one in <see cref="AtmosConfig.SolverConfigurations" />. When the
    ///     configuration holds no entry under <paramref name="key" />, the method appends the registered default with
    ///     the one member changed.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">No type is registered under <paramref name="key" />, or it has no such member.</exception>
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
        if (!ConfigurationTypes.TryGetMembers(key, out var descriptors))
            throw new KeyNotFoundException($"No solver configuration type is registered under '{key}'.");

        string owner = $"solver configuration '{key}'";
        var descriptor = WorkbenchSession.FindMember(descriptors, member, owner);
        var withValue = RequireWithValue(descriptor, owner);
        object? parsed = WorkbenchSession.ParseValue(descriptor, value);
        IAtmosSolverConfiguration current = FindSolverConfiguration(config, key) ??
                                            (ConfigurationTypes.TryCreateDefault(key, out var created)
                                                ? created
                                                : throw new InvalidOperationException(
                                                    $"The configuration holds no '{key}' entry and its type has no default value."));

        var changed = (IAtmosSolverConfiguration)withValue(current, parsed);
        int index = config.SolverConfigurations.FindIndex(entry => entry.Key == key);
        if (index >= 0)
            config.SolverConfigurations[index] = changed;
        else
            config.SolverConfigurations.Add(changed);

        return WorkbenchStateValues.Read(descriptor, changed);
    }

    /// <summary>
    ///     Removes the solver configuration entry under a key, so the stages that read it use their defaults.
    /// </summary>
    /// <param name="config">The configuration to change.</param>
    /// <param name="key">The solver configuration key.</param>
    /// <returns><see langword="true" /> when the configuration held an entry.</returns>
    /// <remarks>
    ///     Removal also drops members that tools cannot edit, such as a list of reactions.
    /// </remarks>
    public static bool ResetSolverConfiguration(AtmosConfig config, string key)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return config.SolverConfigurations.RemoveAll(entry => entry.Key == key) > 0;
    }

    /// <summary>
    ///     Gets whether a configuration holds an entry under a solver configuration key that a tool can reset: one with
    ///     a member a tool can write whose value differs from the registered default.
    /// </summary>
    /// <param name="config">The configuration to read.</param>
    /// <param name="key">The solver configuration key.</param>
    /// <returns>
    ///     <see langword="false" /> when the configuration holds no entry under <paramref name="key" />. An entry whose
    ///     key has no registered default counts as changed.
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
            if ((member.CanWrite || member.WithValue is not null) &&
                !Equals(member.GetValue(present), member.GetValue(defaults)))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Lists every registered gas component key, in ordinal order.
    /// </summary>
    /// <remarks>
    ///     A component type registers when code in its assembly first runs, so a key from an assembly that has not run
    ///     yet is missing.
    /// </remarks>
    public static IReadOnlyList<string> GetGasComponentKeys()
    {
        return ComponentTypes.Keys.ToArray();
    }

    /// <summary>
    ///     Reads the components a gas holds, in the registry's order.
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
    /// <exception cref="KeyNotFoundException">No component type is registered under <paramref name="key" />.</exception>
    /// <exception cref="ArgumentException">The gas already holds a component under <paramref name="key" />.</exception>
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
    /// <param name="value">The value as invariant text. <see cref="WorkbenchStateValues.TryParse" /> describes it.</param>
    /// <returns>The member after the change.</returns>
    /// <remarks>
    ///     The method checks the member's <c>[Range]</c>. Numos stores a component as given, so a component without a
    ///     range takes any value that parses.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The id is not registered.</exception>
    /// <exception cref="KeyNotFoundException">The gas holds no component under <paramref name="key" />, or it has no such member.</exception>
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
        string gas = RequireGas(config, gasId);
        var entry = FindGasComponent(config, gasId, key) ??
                    throw new KeyNotFoundException($"{gas} holds no gas component '{key}'.");

        string owner = $"gas component '{key}'";
        var descriptor = WorkbenchSession.FindMember(entry.Members, member, owner);
        RequireWithValue(descriptor, owner);
        object? parsed = WorkbenchSession.ParseValue(descriptor, value);
        var changed = entry.With(descriptor, parsed);
        config.GasRegistry.SetComponent(gasId, changed);
        return WorkbenchStateValues.Read(descriptor, changed.Value);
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
    ///     <paramref name="config" /> to their values before the first edit, then rethrows.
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
    ///     Copies the scalars, the gas registry, and the solver configuration list of a configuration, and returns an
    ///     action that puts the copies back.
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

    private static Func<object, object?, object> RequireWithValue(AtmosStateMember descriptor, string owner)
    {
        return descriptor.WithValue ??
               throw new InvalidOperationException($"'{descriptor.Name}' of the {owner} is read-only to tools.");
    }
}
