using System.Globalization;
using System.Text;
using Numos.CoreSim;
using Numos.Serialization.FileSystem;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Numos.Workbench;

/// <summary>
///     Reads and writes version 1 YAML gas catalogs.
/// </summary>
/// <remarks>Register component types before you read a catalog.</remarks>
public static partial class GasCatalogYaml
{
    /// <summary>
    ///     Loads a catalog from a UTF-8 YAML file.
    /// </summary>
    /// <param name="path">The YAML file.</param>
    /// <returns>A catalog with gas IDs assigned in file order.</returns>
    /// <exception cref="FormatException">The file contains an invalid catalog.</exception>
    public static GasCatalog Load(string path)
    {
        using var reader = new StreamReader(path, new UTF8Encoding(true, true), detectEncodingFromByteOrderMarks: false);
        try
        {
            return Read(reader);
        }
        catch (DecoderFallbackException exception)
        {
            throw new FormatException($"{path}: Invalid UTF-8 text.", exception);
        }
        catch (FormatException exception)
        {
            throw new FormatException($"{path}: {exception.Message}", exception);
        }
    }

    /// <summary>
    ///     Saves the catalog as UTF-8 YAML.
    /// </summary>
    /// <param name="path">The destination file in an existing directory.</param>
    /// <param name="catalog">The definitions to save.</param>
    /// <param name="overwrite"><see langword="true" /> to replace an existing file.</param>
    /// <exception cref="IOException">
    ///     An input/output error occurs.
    ///     There is a file at the destination and <paramref name="overwrite" /> is <see langword="false" />.
    /// </exception>
    public static void Save(string path, GasCatalog catalog, bool overwrite = false)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        AtomicFile.Write(path, overwrite, stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            Write(writer, catalog);
        });
    }

    /// <summary>
    ///     Reads a catalog from a single YAML document.
    /// </summary>
    /// <param name="reader">The caller's text reader.</param>
    /// <returns>A catalog with gas IDs assigned in document order.</returns>
    /// <exception cref="FormatException">The document contains an invalid catalog.</exception>
    public static GasCatalog Read(TextReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var stream = new YamlStream();
        try
        {
            stream.Load(new CatalogParser(reader));
        }
        catch (YamlException exception)
        {
            throw new FormatException($"Line {exception.Start.Line}, column {exception.Start.Column}: {exception.Message}", exception);
        }

        if (stream.Documents.Count != 1)
            throw new FormatException("Expected one YAML document.");

        var root = new Fields(stream.Documents[0].RootNode, "catalog");
        var version = root.Require("version");
        if (Text(version, "version") != "1")
            throw Error(version, "Unsupported catalog version. Expected 1.");

        var config = new AtmosConfig();
        foreach (var gas in Sequence(root.Require("gases"), "gases"))
            ReadGas(gas, config);

        var reactions = new List<ReactionDefinition>();
        if (root.Take("reactions") is { } entries)
        {
            foreach (var reaction in Sequence(entries, "reactions"))
                reactions.Add(ReadReaction(reaction, config.GasRegistry));
        }

        root.Finish();
        if (reactions.Count != 0)
            NumosToolDefaults.SetReactions(reactions, config);
        return GasCatalog.FromConfig(config);
    }

    private static void ReadGas(YamlNode node, AtmosConfig config)
    {
        var fields = new Fields(node, "gas");
        var key = fields.Require("name");
        string name = Text(key, "name").Trim();
        if (name.Length == 0 || config.GasRegistry.TryGetGasIndex(name, out _))
            throw Error(key, $"Gas name '{name}' must be nonempty and unique.");

        int id = config.GasRegistry.Count;
        var gas = new GasProperties
        {
            Name = name,
            MolarHeatCapacityAtConstantVolume = fields.Number("molarHeatCapacityAtConstantVolume"),
            MolarMass = fields.Number("molarMassKgPerMol"),
            LiquidId = -1
        };
        if (fields.Take("liquidId") is { } liquid)
        {
            if (!int.TryParse(Text(liquid, "liquidId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw Error(liquid, "Expected an integer for liquidId.");
            gas.LiquidId = value;
        }
        if (gas.MolarHeatCapacityAtConstantVolume < 0 || gas.MolarMass < 0)
            throw Error(node, $"The molar heat capacity and molar mass of '{name}' must be nonnegative.");

        config.GasRegistry.Add(gas);
        if (fields.Take("components") is { } components)
        {
            foreach (var (component, members) in Mapping(components, "components"))
                ReadComponent(component, members, config, id);
        }
        fields.Finish();
    }

    private static void ReadComponent(YamlNode component, YamlNode members, AtmosConfig config, int gasId)
    {
        string key = Text(component, "component key");
        var fields = Mapping(members, key);
        YamlNode at = component;
        try
        {
            AtmosConfigEditor.AddGasComponent(config, gasId, key);
            foreach (var (member, value) in fields)
            {
                at = member;
                string field = Text(member, "member name");
                string? text = ScalarValue(value, field);
                var result = AtmosConfigEditor.SetGasComponentMember(config, gasId, key, field, text);
                if (!IsFinite(result.Value) || (result.Value is 0f or 0d && Underflows(text)))
                    throw Error(value, $"{key}.{field} is outside the supported numeric range.");
            }

            // The editor makes sure each supplied value is in range. Other members keep their default values.
            var entry = AtmosConfigEditor.FindGasComponent(config, gasId, key)!;
            foreach (var member in entry.Members)
            {
                if (fields.Children.ContainsKey(member.Name))
                    continue;
                object? value = member.GetValue(entry.Value);
                if (!IsFinite(value) || WorkbenchStateValues.ValidateRange(member, value) != null)
                    throw Error(component, $"Supply a valid value for {key}.{member.Name}. Its default is outside the range.");
            }
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            throw Error(at, $"Gas '{config.GasRegistry[gasId].Name}', {key}, {at}: {exception.Message}");
        }
    }

    private static bool IsFinite(object? value) => value switch
    {
        float number => float.IsFinite(number),
        double number => double.IsFinite(number),
        _ => true
    };

    private static ReactionDefinition ReadReaction(YamlNode node, GasRegistry gases)
    {
        var fields = new Fields(node, "reaction");
        var kind = fields.Require("kind");
        var reaction = new ReactionDefinition
        {
            Kind = Text(kind, "kind") switch
            {
                "standard" => ReactionKind.Standard,
                "linear" => ReactionKind.Linear,
                _ => throw Error(kind, "Expected 'standard' or 'linear' for kind.")
            },
            Inputs = Amounts(fields.Require("inputs"), "inputs", gases),
            Outputs = Amounts(fields.Take("outputs"), "outputs", gases),
            EnergyBalance = fields.Number("energyJPerMol"),
            RequiresIgnition = fields.Flag("requiresIgnition")
        };
        if (reaction.Kind == ReactionKind.Standard)
        {
            reaction = reaction with
            {
                ArrheniusFactor = fields.Number("arrheniusFactor"),
                ActivationEnergy = fields.Number("activationEnergyJPerMol"),
                Exponents = Amounts(fields.Take("exponents"), "exponents", gases)
            };
        }
        else
        {
            reaction = reaction with
            {
                LowTemperature = fields.Number("lowTemperatureK"),
                HighTemperature = fields.Number("highTemperatureK"),
                LowSpeed = fields.Number("lowSpeed"),
                HighSpeed = fields.Number("highSpeed"),
                LowStrict = fields.Flag("lowStrict"),
                HighStrict = fields.Flag("highStrict"),
                SpeedFactors = fields.Take("speedFactors") is { } factors
                    ? Sequence(factors, "speedFactors").Select(factor => ReadFactor(factor, gases)).ToArray()
                    : []
            };
        }

        fields.Finish();
        if (ReactionDefinitions.Validate(reaction, gases.Count) is { } error)
            throw Error(node, $"Invalid reaction: {error}");
        return reaction;
    }

    private static ReactionSpeedFactor ReadFactor(YamlNode node, GasRegistry gases)
    {
        var fields = new Fields(node, "speed factor");
        var result = new ReactionSpeedFactor(
            GasId(fields.Require("gas"), gases),
            Number(fields.Require("lowBound"), "lowBound"),
            Number(fields.Require("highBound"), "highBound"),
            Number(fields.Require("lowFactor"), "lowFactor"),
            Number(fields.Require("highFactor"), "highFactor"),
            fields.Flag("lowStrict"),
            fields.Flag("highStrict"));
        fields.Finish();
        return result;
    }

    private static ReactionGasAmount[] Amounts(YamlNode? node, string field, GasRegistry gases)
    {
        if (node == null)
            return [];
        return Mapping(node, field)
            .Select(pair => new ReactionGasAmount(GasId(pair.Key, gases), Number(pair.Value, field)))
            .ToArray();
    }

    private static int GasId(YamlNode key, GasRegistry gases)
    {
        string name = Text(key, "gas name");
        return gases.TryGetGasIndex(name, out int id) ? id : throw Error(key, $"Unknown gas '{name}'.");
    }

    private static FormatException Error(YamlNode node, string message) =>
        new($"Line {node.Start.Line}, column {node.Start.Column}: {message}");

    private static YamlSequenceNode Sequence(YamlNode node, string field) =>
        node as YamlSequenceNode ?? throw Error(node, $"Expected a sequence for {field}.");

    private static YamlMappingNode Mapping(YamlNode node, string field)
    {
        if (node is not YamlMappingNode mapping)
            throw Error(node, $"Expected a mapping for {field}.");
        foreach (var key in mapping.Children.Keys)
        {
            if (key is YamlScalarNode { Style: ScalarStyle.Plain, Value: "<<" })
                throw Error(key, "YAML merge keys are unsupported.");
        }
        return mapping;
    }

    private static string? ScalarValue(YamlNode node, string field)
    {
        if (node is not YamlScalarNode scalar)
            throw Error(node, $"Expected a scalar for {field}.");
        if (scalar.Style == ScalarStyle.Plain && scalar.Value is "" or "~" or "null" or "Null" or "NULL")
            return null;
        return scalar.Value;
    }

    private static string Text(YamlNode node, string field) =>
        ScalarValue(node, field) ?? throw Error(node, $"Expected a value for {field}.");

    private static float Number(YamlNode node, string field)
    {
        string text = Text(node, field);
        if (!float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
            !float.IsFinite(value) || (value == 0f && Underflows(text)))
            throw Error(node, $"Expected a finite number in the supported range for {field}.");
        return value;
    }

    // A zero molar mass selects the reference mass. Reject underflow to zero to prevent this substitution.
    private static bool Underflows(string? text)
    {
        var digits = text.AsSpan();
        int exponent = digits.IndexOfAny('e', 'E');
        return (exponent < 0 ? digits : digits[..exponent]).ContainsAnyInRange('1', '9');
    }

    private sealed class Fields(YamlNode node, string owner)
    {
        private readonly YamlMappingNode _mapping = Mapping(node, owner);

        public YamlNode? Take(string key)
        {
            if (!_mapping.Children.TryGetValue(key, out var value))
                return null;
            _mapping.Children.Remove(key);
            return value;
        }

        public YamlNode Require(string key) => Take(key) ?? throw Error(node, $"Missing {key} in {owner}.");

        public float Number(string key) => Take(key) is { } value ? GasCatalogYaml.Number(value, key) : 0f;

        public bool Flag(string key)
        {
            if (Take(key) is not { } value)
                return false;
            return bool.TryParse(Text(value, key), out bool flag)
                ? flag
                : throw Error(value, $"Expected true or false for {key}.");
        }

        public void Finish()
        {
            if (_mapping.Children.Count != 0)
            {
                var key = _mapping.Children.Keys.First();
                throw Error(key, $"Unknown field '{key}' in {owner}.");
            }
        }
    }

    // Reject aliases before the YAML representation model replaces them with the nodes that they refer to.
    private sealed class CatalogParser(TextReader reader) : IParser
    {
        private readonly Parser _parser = new(reader);
        private int _depth;

        public ParsingEvent? Current => _parser.Current;

        public bool MoveNext()
        {
            if (!_parser.MoveNext())
                return false;
            if (Current is AnchorAlias or NodeEvent { Anchor.IsEmpty: false } or NodeEvent { Tag.IsEmpty: false })
                throw new YamlException(Current.Start, Current.End, "Anchors, aliases and tags are unsupported.");

            if (Current is MappingStart or SequenceStart && ++_depth > 8)
                throw new YamlException(Current.Start, Current.End, "The catalog contains too many nested collections.");
            if (Current is MappingEnd or SequenceEnd)
                _depth--;
            return true;
        }
    }
}
