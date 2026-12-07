using Numos.CoreSim;

namespace Numos.Tests;

/// <summary>
///     Supplies named gases for tests that exercise storage and lifecycle rather than a particular physical species.
/// </summary>
internal sealed partial class TestAtmosConfig : AtmosConfig
{
    internal TestAtmosConfig()
    {
        for (int index = 0; index < 8; index++)
        {
            GasRegistry.Add(TestGases.Create($"TestGas{index}"));
        }

        AttachNumosComponents();
    }

    /// <summary>
    ///     Gives each gas the Numos components of a test project that references <c>Numos.Solvers</c>.
    /// </summary>
    /// <remarks>
    ///     <c>tests/Shared/Api/TestAtmosConfig.Numos.cs</c> implements it. This file also compiles into projects
    ///     without <c>Numos.Solvers</c>, where the call does nothing.
    /// </remarks>
    partial void AttachNumosComponents();
}

internal static class TestGases
{
    internal static GasProperties Create(string name, float molarMass = 0f)
    {
        return new GasProperties
        {
            Name = name,
            // Zero selects the configuration's heat-capacity fallback, and the same for molar mass.
            MolarHeatCapacityAtConstantVolume = 0f,
            MolarMass = molarMass
        };
    }
}
