using Numos.CoreSim;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.Tests;

/// <summary>
///     Builds the configurations the simulation tests share.
/// </summary>
internal static class SimConfigs
{
    internal const string FirstGasName = "First";
    internal const string SecondGasName = "Second";
    internal const int FirstGasId = 0;
    internal const int SecondGasId = 1;
    internal const float DefaultTemperature = 300f;

    internal static AtmosConfig CreateDeterministicConfig()
    {
        return new AtmosConfig
        {
            DefaultTemperatureFallback = DefaultTemperature,
            DefaultMolarHeatCapacityAtConstantVolume = 1f,
            // A voxel volume of R gives the reduced-pressure scale P = n·T in solver tests. Production defaults use SI.
            VoxelVolume = AtmosPhysicalConstants.MolarGasConstant,
            SaturationReferencePressure = 1000f,
            GasRegistry =
            [
                TestGases.Create(FirstGasName),
                TestGases.Create(SecondGasName)
            ],
            SolverConfigurations =
            {
                new GasTransportConfig
                {
                    BulkFlowCoefficient = 0.25f, VacuumThreshold = 0f, SleepDelay = float.MaxValue, SleepEpsilon = 0f
                },
                new ThermalConfig { ThermalConductance = 0.05f, CondensationRateFactor = 0.5f }
            }
        };
    }

    /// <summary>
    ///     One gas named <c>TestGas</c> with Cv = 20, and bulk flow, diffusion, and conduction off. Tests use it when
    ///     they examine the pipeline and replay, not transport.
    /// </summary>
    internal static AtmosConfig CreateNoTransportConfig()
    {
        return new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "TestGas", MolarHeatCapacityAtConstantVolume = 20f }],
            SolverConfigurations =
            {
                new GasTransportConfig { BulkFlowCoefficient = 0f, DefaultDiffusionCoefficient = 0f },
                new ThermalConfig { ThermalConductance = 0f }
            }
        };
    }

    /// <summary>
    ///     Replaces the <see cref="GasTransportConfig" /> entry with an edited copy of it, or of the defaults when the
    ///     configuration has none.
    /// </summary>
    /// <returns><paramref name="config" />, so calls can chain.</returns>
    internal static AtmosConfig WithGasTransport(
        this AtmosConfig config, Func<GasTransportConfig, GasTransportConfig> edit)
    {
        int index = config.SolverConfigurations.FindIndex(static entry => entry is GasTransportConfig);
        var current = index >= 0 ? (GasTransportConfig)config.SolverConfigurations[index] : GasTransportConfig.Default;
        if (index >= 0)
            config.SolverConfigurations[index] = edit(current);
        else
            config.SolverConfigurations.Add(edit(current));

        return config;
    }

    /// <summary>
    ///     Replaces the <see cref="ThermalConfig" /> entry with an edited copy of it, or of the defaults when the
    ///     configuration has none.
    /// </summary>
    /// <returns><paramref name="config" />, so calls can chain.</returns>
    internal static AtmosConfig WithThermal(this AtmosConfig config, Func<ThermalConfig, ThermalConfig> edit)
    {
        int index = config.SolverConfigurations.FindIndex(static entry => entry is ThermalConfig);
        var current = index >= 0 ? (ThermalConfig)config.SolverConfigurations[index] : ThermalConfig.Default;
        if (index >= 0)
            config.SolverConfigurations[index] = edit(current);
        else
            config.SolverConfigurations.Add(edit(current));

        return config;
    }

    /// <summary>
    ///     Gets the captured <see cref="ThermalConfig" />, or the defaults when the configuration has none.
    /// </summary>
    internal static ThermalConfig GetThermal(this AtmosConfigSnapshot config)
    {
        return config.TryGetSolverConfiguration(ThermalConfig.ConfigurationKey, out ThermalConfig? thermal)
            ? thermal
            : ThermalConfig.Default;
    }

    /// <summary>
    ///     Gets the captured <see cref="GasTransportConfig" />, or the defaults when the configuration has none.
    /// </summary>
    internal static GasTransportConfig GetGasTransport(this AtmosConfigSnapshot config)
    {
        return config.TryGetSolverConfiguration(GasTransportConfig.ConfigurationKey, out GasTransportConfig? transport)
            ? transport
            : GasTransportConfig.Default;
    }

    /// <summary>
    ///     Replaces one registered gas with an edited copy, keeping its gas ID.
    /// </summary>
    /// <returns><paramref name="config" />, so calls can chain.</returns>
    internal static AtmosConfig WithGas(this AtmosConfig config, int gasId, Func<GasProperties, GasProperties> edit)
    {
        config.GasRegistry.Replace(gasId, edit(config.GasRegistry[gasId]));
        return config;
    }
}