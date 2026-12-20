using Numos.CoreSim;

namespace Numos.Workbench;

/// <summary>
///     Gives access to the gas presets and reactions from the embedded catalog.
/// </summary>
public static class DefaultGases
{
    private static readonly GasCatalog Catalog = Load();

    /// <summary>
    ///     Gives the six built-in presets in gas ID order.
    /// </summary>
    public static readonly IReadOnlyList<GasPreset> Presets = Catalog.Gases;

    public static readonly GasPreset Hydrogen = Find("Hydrogen");

    public static readonly GasPreset Oxygen = Find("Oxygen");

    public static readonly GasPreset Nitrogen = Find("Nitrogen");

    public static readonly GasPreset CarbonDioxide = Find("Carbon Dioxide");

    public static readonly GasPreset NitrousOxide = Find("Nitrous Oxide");

    /// <summary>
    ///     Gives the preset for water vapor.
    /// </summary>
    public static readonly GasPreset Water = Find("Water Vapour");

    /// <summary>
    ///     Registers the built-in gases with transport and phase-change components.
    ///     Each gas has <c>CondensationEnabled</c> set to <see langword="true" />.
    ///     The catalog supplies the hydrogen combustion reaction.
    /// </summary>
    /// <param name="config">A configuration with an empty gas registry.</param>
    /// <exception cref="InvalidOperationException">The registry contains gases.</exception>
    public static void Apply(AtmosConfig config) => Catalog.ApplyTo(config);

    private static GasPreset Find(string name) => Presets.Single(preset => preset.Gas.Name == name);

    private static GasCatalog Load()
    {
        NumosToolDefaults.EnsureRegistered();
        using var stream = typeof(DefaultGases).Assembly.GetManifestResourceStream("Numos.Workbench.default-gases.yaml")
                           ?? throw new InvalidOperationException("The built-in gas catalog is missing.");
        using var reader = new StreamReader(stream);
        return GasCatalogYaml.Read(reader);
    }
}
