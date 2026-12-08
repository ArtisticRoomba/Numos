using System.Text.Json;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Headless.Protocol;
using Numos.Workbench;

namespace Numos.Headless;

internal sealed partial class HeadlessOperations
{
    // This registry contains the solver configuration types and their members, by key.
    private static readonly SolverConfigurationTypes ConfigurationTypes = new();

    private CommandExecution UpdateConfig(HeadlessRequest request)
    {
        if (request.Config is null && request.SolverConfig is null)
        {
            throw new HeadlessRequestException(
                "missingProperty",
                "updateConfig requires a 'config' or a 'solverConfig' property.");
        }

        ApplyConfigEdits(ReadConfigEdits(request));
        return new CommandExecution();
    }

    private CommandExecution UpdateGas(HeadlessRequest request)
    {
        int gasId = Require(request.GasId, "gasId");
        RequireRegisteredGas(gasId);
        if (request.Components is null && request.RemoveComponents is null)
        {
            throw new HeadlessRequestException(
                "missingProperty",
                "updateGas requires a 'components' or a 'removeComponents' property.");
        }

        var registry = _session.Config!.GasRegistry;
        string gas = registry[gasId].Name;
        var edits = new List<WorkbenchConfigEdit>();
        foreach (string? key in request.RemoveComponents ?? [])
        {
            if (string.IsNullOrWhiteSpace(key))
                throw new HeadlessRequestException("invalidRequest", "removeComponents cannot hold a blank key.");

            if (request.Components?.ContainsKey(key) == true)
            {
                throw new HeadlessRequestException(
                    "invalidRequest",
                    $"Gas component '{key}' is in both 'components' and 'removeComponents'.");
            }

            if (registry.GetComponents(gasId).All(entry => entry.Key != key))
                throw new HeadlessRequestException("componentNotFound", $"Gas '{gas}' holds no gas component '{key}'.");

            edits.Add(WorkbenchConfigEdit.RemoveGasComponent(gasId, key));
        }

        foreach ((string key, var values) in request.Components ?? [])
        {
            var entry = registry.GetComponents(gasId).FirstOrDefault(held => held.Key == key);
            if (entry is null)
            {
                entry = DefaultComponent(key);
                edits.Add(WorkbenchConfigEdit.AddGasComponent(gasId, key));
            }

            string owner = $"gas component '{key}' of gas '{gas}'";
            foreach ((string member, var value) in RequireObject(values, owner))
            {
                CheckValue(entry.Members, member, value, owner, out string? text, out _);
                edits.Add(WorkbenchConfigEdit.SetGasComponentMember(gasId, key, member, text));
            }
        }

        return Result(new CommandResult { Changed = ApplyConfigEdits(edits) });
    }

    private CommandExecution DescribeConfig()
    {
        var solverConfigs = _session.GetSolverConfigurations()
            .Select(static entry => new SolverConfigInfo
            {
                Key = entry.Key,
                Present = entry.IsPresent,
                Members = entry.Members.Select(MemberInfo).ToArray()
            })
            .ToArray();

        var componentTypes = _session.GetGasComponentKeys()
            .Select(static key => new ComponentInfo { Key = key, Members = DefaultComponentMembers(key) })
            .ToArray();

        return Result(new CommandResult
        {
            ConfigMembers = _session.GetAtmosConfigMembers().Select(MemberInfo).ToArray(),
            SolverConfigs = solverConfigs,
            GasComponentTypes = componentTypes
        });
    }

    private CommandExecution ResetSolverConfig(HeadlessRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Key))
            throw Missing("key");

        string key = request.Key;
        if (!ConfigurationTypes.Contains(key) && _session.Config!.SolverConfigurations.All(entry => entry.Key != key))
            throw ConfigNotFound(key);

        return Result(new CommandResult { Changed = _session.ResetSolverConfiguration(key) });
    }

    private static StateMemberInfo[] DefaultComponentMembers(string key)
    {
        if (!NumosToolDefaults.TryCreateGasComponent(key, out var entry))
            return [];

        return entry.Members.Select(member => MemberInfo(WorkbenchStateValues.Read(member, entry.Value))).ToArray();
    }

    /// <summary>
    ///     Validates each member value of the `config` and `solverConfig` properties of the request, before the session
    ///     applies one of them.
    /// </summary>
    /// <exception cref="HeadlessRequestException">
    ///     A key or member is unknown, a member is read-only, or a value does not parse or is out of range.
    /// </exception>
    private static List<WorkbenchConfigEdit> ReadConfigEdits(HeadlessRequest request)
    {
        var edits = new List<WorkbenchConfigEdit>();
        if (request.Config is { } config)
        {
            var members = NumosState.StateMembers<AtmosConfig>();
            foreach ((string member, var value) in config)
            {
                CheckValue(members, member, value, "atmosphere configuration", out string? text, out _);
                edits.Add(WorkbenchConfigEdit.SetAtmosConfigMember(member, text));
            }
        }

        if (request.SolverConfig is { } solverConfig)
        {
            foreach ((string key, var values) in solverConfig)
            {
                if (!ConfigurationTypes.TryGetMembers(key, out var members))
                    throw ConfigNotFound(key);

                string owner = $"solver configuration '{key}'";
                foreach ((string member, var value) in RequireObject(values, owner))
                {
                    CheckValue(members, member, value, owner, out string? text, out _);
                    edits.Add(WorkbenchConfigEdit.SetSolverConfigurationMember(key, member, text));
                }
            }
        }

        return edits;
    }

    /// <summary>
    ///     Applies the validated edits in the order of the request as one recorded configuration change.
    /// </summary>
    /// <returns>
    ///     <see langword="false" /> when <paramref name="edits" /> is empty, so the timeline records nothing.
    /// </returns>
    private bool ApplyConfigEdits(List<WorkbenchConfigEdit> edits)
    {
        try
        {
            return _session.ApplyConfigEdits(edits);
        }
        catch (ArgumentException exception)
        {
            throw new HeadlessRequestException("invalidValue", exception.Message);
        }
    }

    /// <summary>
    ///     Builds the gas components of a gas definition from the registered defaults and the member values it sets.
    /// </summary>
    /// <exception cref="HeadlessRequestException">
    ///     A component key or member is unknown, a member is read-only, or a value does not parse or is out of range.
    /// </exception>
    private static GasComponentEntry[] ReadGasComponents(GasDefinition definition, string gas)
    {
        if (definition.Components is not { } components)
            return [];

        var entries = new GasComponentEntry[components.Count];
        int index = 0;
        foreach ((string key, var values) in components)
        {
            var entry = DefaultComponent(key);
            string owner = $"gas component '{key}' of gas '{gas}'";
            foreach ((string member, var value) in RequireObject(values, owner))
            {
                var descriptor = CheckValue(entry.Members, member, value, owner, out _, out object? parsed);
                entry = entry.With(descriptor, parsed);
            }

            entries[index++] = entry;
        }

        return entries;
    }

    private static GasComponentEntry DefaultComponent(string key)
    {
        if (!NumosToolDefaults.TryCreateGasComponent(key, out var entry))
        {
            throw new HeadlessRequestException(
                "componentNotFound",
                $"No gas component type is registered under '{key}'. describeConfig lists the keys.");
        }

        return entry;
    }

    private static Dictionary<string, JsonElement> RequireObject(Dictionary<string, JsonElement>? values, string owner)
    {
        return values ?? throw new HeadlessRequestException("invalidRequest", $"The {owner} must be a JSON object.");
    }

    /// <summary>
    ///     Finds a writable member, parses its JSON value, and makes sure that the value is in range, with the rules of
    ///     the session.
    /// </summary>
    /// <param name="members">The descriptors of the owner type.</param>
    /// <param name="member">The declared member name.</param>
    /// <param name="value">The JSON value.</param>
    /// <param name="owner">
    ///     The name of the owner in error messages, such as `solver configuration 'my-mod/fire'`.
    /// </param>
    /// <param name="text">Receives the value as invariant text.</param>
    /// <param name="parsed">Receives the parsed value.</param>
    /// <returns>The member's descriptor.</returns>
    private static AtmosStateMember CheckValue(
        IReadOnlyList<AtmosStateMember> members,
        string member,
        JsonElement value,
        string owner,
        out string? text,
        out object? parsed)
    {
        var descriptor = members.FirstOrDefault(candidate => candidate.Name == member) ??
                         throw new HeadlessRequestException(
                             "memberNotFound",
                             $"The {owner} has no member '{member}'. describeConfig lists the members.");

        if (descriptor.WithValue is null)
            throw new HeadlessRequestException("memberReadOnly", $"'{member}' of the {owner} is read-only to tools.");

        text = StateValueJson.ToText(value, $"'{member}' of the {owner}");
        string? error = WorkbenchStateValues.TryParse(descriptor.ValueType, text, out parsed, out string? parseError)
            ? WorkbenchStateValues.ValidateRange(descriptor, parsed)
            : parseError;

        if (error != null)
            throw new HeadlessRequestException("invalidValue", $"Could not set '{member}' of the {owner}. {error}");

        return descriptor;
    }

    private static HeadlessRequestException ConfigNotFound(string key)
    {
        return new HeadlessRequestException(
            "configNotFound",
            $"No solver configuration type is registered under '{key}'. describeConfig lists the keys.");
    }
}
