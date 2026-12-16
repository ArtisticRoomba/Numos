using Numos.CoreSim;
using Numos.Solvers;
using Numos.Solvers.GasReactions;

namespace Numos.Workbench;

/// <summary>
///     Gas definitions and the hydrogen combustion reaction that a new project starts with.
/// </summary>
public static class DefaultGases
{
    public readonly static GasPreset Hydrogen = Preset(
        new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume =
                AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            LiquidId = 0,
            MolarMass = 0.002016f
        },
        0.02f,
        0.168f,
        20.4f,
        904f);

    public readonly static GasPreset Oxygen = Preset(
        new GasProperties
        {
            Name = "Oxygen",
            MolarHeatCapacityAtConstantVolume =
                AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            LiquidId = 0,
            MolarMass = 0.031998f
        },
        0.02f,
        0.024f,
        90.2f,
        6_820f);

    public readonly static GasPreset Nitrogen = Preset(
        new GasProperties
        {
            Name = "Nitrogen",
            MolarHeatCapacityAtConstantVolume =
                AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            LiquidId = 1,
            MolarMass = 0.028014f
        },
        0.02f,
        0.024f,
        77.34f,
        5_600f);

    public readonly static GasPreset CarbonDioxide = Preset(
        new GasProperties
        {
            Name = "Carbon Dioxide",
            MolarHeatCapacityAtConstantVolume = 28.2f,
            LiquidId = 0,
            MolarMass = 0.04401f
        },
        0.02f,
        0.016f,
        194.7f,
        9800f);

    public readonly static GasPreset NitrousOxide = Preset(
        new GasProperties
        {
            Name = "Nitrous Oxide",
            MolarHeatCapacityAtConstantVolume = 30.3f,
            LiquidId = 0,
            MolarMass = 0.044013f
        },
        0.02f,
        0.016f,
        184.71f,
        16_540f);

    public readonly static GasPreset Water = Preset(
        new GasProperties
        {
            Name = "Water Vapour",
            MolarHeatCapacityAtConstantVolume = 28f,
            LiquidId = 0,
            MolarMass = 0.018015f
        },
        0.02f,
        0.0245f,
        373.15f,
        40_657f);


    /// <summary>
    ///     The six preset gases in gas-ID order.
    /// </summary>
    public readonly static IReadOnlyList<GasPreset> Presets =
        [Hydrogen, Oxygen, Nitrogen, CarbonDioxide, NitrousOxide, Water];

    /// <summary>
    ///     Appends the six <see cref="Presets" /> to the gas registry of <paramref name="config" />, and replaces its
    ///     solver configurations with one <c>GasReactionConfig</c> that holds the hydrogen combustion reaction.
    /// </summary>
    /// <param name="config">
    ///     The configuration to extend. Its gas registry must be empty, so that gas IDs start at 0.
    /// </param>
    /// <remarks>
    ///     Each gas also gets a <see cref="GasTransportProperties" /> and a <see cref="GasPhaseChange" /> with
    ///     condensation enabled.
    /// </remarks>
    public static void Apply(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        foreach (var preset in Presets)
            preset.AddTo(config.GasRegistry);

        var hydrogenFire = new StandardGasReaction(
            new Dictionary<GasProperties, float>
                { { Hydrogen.Gas, 2 }, { Oxygen.Gas, 1 } },
            new Dictionary<GasProperties, float>
            {
                { Water.Gas, 2 }
            },
            UnitConversions.FromKilojoulePerMole(483.6f),
            1.8e13f,
            UnitConversions.FromKilojoulePerMole(256f),
            new Dictionary<GasProperties, float>
            {
                { Hydrogen.Gas, 1 },
                { Oxygen.Gas, 0.5f }
            },
            true);

        config.SolverConfigurations = [new GasReactionConfig(standardReactions: [hydrogenFire])];
    }

    // The floats after the gas are the diffusion coefficient, the thermal conductivity, the boiling point, and the
    // enthalpy of vaporization.
    private static GasPreset Preset(
        GasProperties gas, float diffusionCoefficient, float thermalConductivity, float boilingPoint,
        float molarEnthalpyOfVaporization)
    {
        return new GasPreset(
            gas,
            [
                GasComponentEntry.Create(
                    new GasTransportProperties
                    {
                        DiffusionCoefficient = diffusionCoefficient, ThermalConductivity = thermalConductivity
                    }),
                GasComponentEntry.Create(
                    new GasPhaseChange
                    {
                        BoilingPoint = boilingPoint,
                        CondensationEnabled = true,
                        MolarEnthalpyOfVaporization = molarEnthalpyOfVaporization
                    })
            ]);
    }
}