using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.Workbench;

public sealed partial class WorkbenchSession
{
    private static readonly SolverConfigurationTypes ConfigurationTypes = new();

    private static void DescribeConfigurationChanges(AtmosConfigSnapshot before, AtmosConfigSnapshot after, Action<string> report)
    {
        DescribeConfigMembers(
            "the atmosphere configuration", NumosState.StateMembers<AtmosConfig>(),
            new AtmosConfig(before), new AtmosConfig(after), report);
        DescribeSolverConfigurationChanges(before.SolverConfigurations, after.SolverConfigurations, report);
        DescribeGasConfigurationChanges(before.GasRegistry, after.GasRegistry, report);
    }

    private static void DescribeSolverConfigurationChanges(
        IReadOnlyList<IAtmosSolverConfiguration> before, IReadOnlyList<IAtmosSolverConfiguration> after, Action<string> report)
    {
        var previous = before.ToDictionary(static entry => entry.Key, StringComparer.Ordinal);
        var applied = after.ToDictionary(static entry => entry.Key, StringComparer.Ordinal);
        foreach (string key in previous.Keys.Union(applied.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            previous.TryGetValue(key, out var oldEntry);
            applied.TryGetValue(key, out var newEntry);
            string owner = $"solver configuration '{key}'";
            if (oldEntry is not null && newEntry is not null && oldEntry.SemanticallyEquals(newEntry))
                continue;

            bool removed = newEntry is null;
            bool added = oldEntry is null;
            bool fieldsLogged = false;
            if (ConfigurationTypes.TryGetMembers(key, out var members))
            {
                if ((added || removed) && ConfigurationTypes.TryCreateDefault(key, out var defaults))
                {
                    oldEntry ??= defaults;
                    newEntry ??= defaults;
                }

                if (oldEntry is not null && newEntry is not null && oldEntry.GetType() == newEntry.GetType())
                    fieldsLogged = DescribeConfigMembers(owner, members, oldEntry, newEntry, report, removed ? "Reset" : "Changed");
            }

            if (removed && !fieldsLogged)
                report($"Removed the override for {owner}.");
            if (added && !fieldsLogged)
                report($"Added {owner}.");
        }
    }

    private static void DescribeGasConfigurationChanges(IGasRegistry before, IGasRegistry after, Action<string> report)
    {
        for (int oldId = 0; oldId < before.Count; oldId++)
        {
            var gas = before[oldId];
            int newId = FindGas(after, gas.Name, oldId);
            if (newId < 0)
            {
                report($"Removed {DescribeGas(gas.Name, oldId)}.");
                continue;
            }

            string owner = DescribeGas(gas.Name, newId);
            if (newId != oldId)
                report($"Moved {DescribeGas(gas.Name, oldId)} to ID {newId}.");

            DescribeConfigMembers(owner, NumosState.StateMembers<GasProperties>(), gas, after[newId], report);
            DescribeGasComponentChanges(owner, before.GetComponents(oldId), after.GetComponents(newId), report);
        }

        for (int newId = 0; newId < after.Count; newId++)
        {
            string? name = after[newId].Name;
            if (FindGas(before, name, newId) < 0)
            {
                string owner = DescribeGas(name, newId);
                report($"Added {owner}.");
                DescribeGasComponentChanges(owner, [], after.GetComponents(newId), report);
            }
        }
    }

    private static void DescribeGasComponentChanges(
        string gas, IReadOnlyList<GasComponentEntry> before, IReadOnlyList<GasComponentEntry> after, Action<string> report)
    {
        var previous = before.ToDictionary(static entry => entry.Key, StringComparer.Ordinal);
        var applied = after.ToDictionary(static entry => entry.Key, StringComparer.Ordinal);
        foreach (var component in before)
        {
            if (!applied.ContainsKey(component.Key))
                report($"Removed gas component '{component.Key}' from {gas}.");
        }

        foreach (var component in after)
        {
            string owner = $"gas component '{component.Key}' on {gas}";
            if (!previous.TryGetValue(component.Key, out var oldComponent) ||
                oldComponent.ComponentType != component.ComponentType)
            {
                var values = component.Members.Where(static member => WorkbenchStateValues.IsScalar(member.ValueType))
                    .Select(member => $"'{member.Name}' = {FormatConfigValue(member.GetValue(component.Value), member.Unit)}");
                string settings = string.Join(", ", values);
                string verb = oldComponent is null ? "Added" : "Replaced";
                report(settings.Length == 0 ? $"{verb} {owner}." : $"{verb} {owner} with {settings}.");
                continue;
            }

            DescribeConfigMembers(owner, component.Members, oldComponent.Value, component.Value, report);
        }
    }

    private static bool DescribeConfigMembers(
        string owner, IReadOnlyList<AtmosStateMember> members, object before, object after, Action<string> report,
        string verb = "Changed")
    {
        bool logged = false;
        foreach (var member in members)
        {
            if (!WorkbenchStateValues.IsScalar(member.ValueType))
                continue;

            object? oldValue = member.GetValue(before);
            object? newValue = member.GetValue(after);
            string oldText = FormatConfigValue(oldValue, member.Unit);
            string newText = FormatConfigValue(newValue, member.Unit);
            if (oldText == newText)
                continue;

            report($"{verb} '{member.Name}' of {owner} from {oldText} to {newText}.");
            logged = true;
        }

        return logged;
    }

    private static string FormatConfigValue(object? value, string? unit)
    {
        if (value is string text)
            return $"\"{text}\"";

        string formatted = WorkbenchStateValues.Format(value);
        return value is null || unit is null or "Scalar" ? formatted : $"{formatted} {unit}";
    }

    private static int FindGas(IGasRegistry registry, string? name, int id)
    {
        if (name is not null)
            return registry.TryGetGasIndex(name, out int index) ? index : -1;

        return id < registry.Count && registry[id].Name == name ? id : -1;
    }

    private static string DescribeGas(string? name, int id)
    {
        return string.IsNullOrWhiteSpace(name) ? $"gas ID {id}" : $"gas '{name}' (ID {id})";
    }
}
