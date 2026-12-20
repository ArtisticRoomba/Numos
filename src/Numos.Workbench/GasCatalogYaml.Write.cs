using Numos.CoreSim;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Numos.Workbench;

public static partial class GasCatalogYaml
{
    /// <summary>
    ///     Writes the catalog as YAML in gas ID order.
    /// </summary>
    /// <param name="writer">The caller's text writer.</param>
    /// <param name="catalog">The definitions to write.</param>
    /// <exception cref="InvalidOperationException">
    ///     A definition is invalid or has a component member that the catalog format cannot contain.
    /// </exception>
    public static void Write(TextWriter writer, GasCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(catalog);
        var document = new YamlMappingNode
        {
            { "version", "1" },
            { "gases", new YamlSequenceNode(catalog.Gases.Select(WriteGas)) },
            { "reactions", new YamlSequenceNode(catalog.Reactions.Select(reaction => WriteReaction(reaction, catalog.Gases))) }
        };
        var stream = new YamlStream(new YamlDocument(document));
        stream.Save(new Emitter(writer, EmitterSettings.Default.WithIndentedSequences()), false);
    }

    private static YamlScalarNode StringValue(string text) => new(text) { Style = ScalarStyle.DoubleQuoted };

    private static YamlScalarNode Value(object? value)
    {
        if (!IsFinite(value))
            throw new InvalidOperationException("A gas catalog cannot contain non-finite numbers.");
        string text = WorkbenchStateValues.Format(value);
        return value is string or Enum ? StringValue(text) : new YamlScalarNode(text);
    }

    private static YamlMappingNode WriteGas(GasPreset preset)
    {
        var gas = preset.Gas;
        if (string.IsNullOrWhiteSpace(gas.Name) || gas.Name.Trim() != gas.Name ||
            gas.MolarMass < 0 || gas.MolarHeatCapacityAtConstantVolume < 0)
            throw new InvalidOperationException($"Cannot export gas '{gas.Name}' with an invalid name, molar mass or heat capacity.");

        var result = new YamlMappingNode
        {
            { "name", StringValue(gas.Name) },
            { "molarMassKgPerMol", Value(gas.MolarMass) },
            { "molarHeatCapacityAtConstantVolume", Value(gas.MolarHeatCapacityAtConstantVolume) },
            { "liquidId", Value(gas.LiquidId) }
        };
        var components = new YamlMappingNode();
        foreach (var entry in preset.Components)
        {
            var members = new YamlMappingNode();
            foreach (var member in entry.Members)
            {
                object? value = member.GetValue(entry.Value);
                if (member.WithValue == null || !WorkbenchStateValues.IsScalar(member.ValueType) ||
                    !IsFinite(value) || WorkbenchStateValues.ValidateRange(member, value) != null ||
                    value is Enum && !WorkbenchStateValues.TryParse(member.ValueType, value.ToString(), out _, out _))
                    throw new InvalidOperationException($"Cannot export '{entry.Key}.{member.Name}' of gas '{gas.Name}'.");
                members.Add(StringValue(member.Name), Value(value));
            }
            components.Add(StringValue(entry.Key), members);
        }

        if (preset.Components.Count != 0)
            result.Add("components", components);
        return result;
    }

    private static YamlMappingNode WriteReaction(ReactionDefinition reaction, IReadOnlyList<GasPreset> gases)
    {
        if (ReactionDefinitions.Validate(reaction, gases.Count) is { } error)
            throw new InvalidOperationException($"Cannot export reaction: {error}");

        YamlScalarNode Name(int id) => StringValue(gases[id].Gas.Name);
        YamlMappingNode WriteAmounts(IReadOnlyList<ReactionGasAmount> amounts)
        {
            var result = new YamlMappingNode();
            foreach (var amount in amounts)
                result.Add(Name(amount.GasId), Value(amount.Value));
            return result;
        }

        var fields = new YamlMappingNode
        {
            { "kind", reaction.Kind == ReactionKind.Standard ? "standard" : "linear" },
            { "inputs", WriteAmounts(reaction.Inputs) },
            { "outputs", WriteAmounts(reaction.Outputs) },
            { "energyJPerMol", Value(reaction.EnergyBalance) },
            { "requiresIgnition", Value(reaction.RequiresIgnition) }
        };
        if (reaction.Kind == ReactionKind.Standard)
        {
            fields.Add("arrheniusFactor", Value(reaction.ArrheniusFactor));
            fields.Add("activationEnergyJPerMol", Value(reaction.ActivationEnergy));
            fields.Add("exponents", WriteAmounts(reaction.Exponents));
        }
        else
        {
            fields.Add("lowTemperatureK", Value(reaction.LowTemperature));
            fields.Add("highTemperatureK", Value(reaction.HighTemperature));
            fields.Add("lowSpeed", Value(reaction.LowSpeed));
            fields.Add("highSpeed", Value(reaction.HighSpeed));
            fields.Add("lowStrict", Value(reaction.LowStrict));
            fields.Add("highStrict", Value(reaction.HighStrict));
            var factors = new YamlSequenceNode();
            foreach (var factor in reaction.SpeedFactors)
            {
                factors.Add(new YamlMappingNode
                {
                    { "gas", Name(factor.GasId) },
                    { "lowBound", Value(factor.LowBound) },
                    { "highBound", Value(factor.HighBound) },
                    { "lowFactor", Value(factor.LowFactor) },
                    { "highFactor", Value(factor.HighFactor) },
                    { "lowStrict", Value(factor.LowStrict) },
                    { "highStrict", Value(factor.HighStrict) }
                });
            }
            fields.Add("speedFactors", factors);
        }
        return fields;
    }
}
