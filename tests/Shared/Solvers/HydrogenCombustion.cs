using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Solvers.GasReactions;

namespace Numos.Tests;

internal static class HydrogenCombustion
{
    internal static AtmosConfig CreateConfig(
        float hydrogenHeatCapacity = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
        bool reactions = true)
    {
        var hydrogen = new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume = hydrogenHeatCapacity,
            MolarMass = 0.002016f
        };

        var oxygen = new GasProperties
        {
            Name = "Oxygen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.031998f
        };

        var nitrogen = new GasProperties
        {
            Name = "Nitrogen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.028014f
        };

        var water = new GasProperties
        {
            Name = "Water Vapour",
            MolarHeatCapacityAtConstantVolume = 28f,
            LiquidId = 0,
            MolarMass = 0.018015f
        };

        var hydrogenFire = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { hydrogen, 2 }, { oxygen, 1 } },
            new Dictionary<GasProperties, float> { { water, 2 } },
            UnitConversions.FromKilojoulePerMole(483.6f),
            1.8e13f,
            UnitConversions.FromKilojoulePerMole(256f),
            new Dictionary<GasProperties, float> { { hydrogen, 1 }, { oxygen, 0.5f } },
            true);

        var config = new AtmosConfig
            {
                GasRegistry = [hydrogen, oxygen, nitrogen, water]
            }
            .WithTransport(0, 0.02f, 0.168f)
            .WithPhaseChange(0, 20.4f, 904f, false)
            .WithTransport(1, 0.02f, 0.024f)
            .WithPhaseChange(1, 90.2f, 6_820f, false)
            .WithTransport(2, 0.02f, 0.024f)
            .WithTransport(3, 0.02f, 0.0245f)
            .WithPhaseChange(3, 373.15f, 40_657f);

        if (reactions)
            config.SolverConfigurations = [new GasReactionConfig(standardReactions: [hydrogenFire])];

        return config;
    }
}
