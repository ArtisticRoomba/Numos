using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;
using Numos.Solvers;

namespace Numos.CoreSim.IntegrationTests;

internal static class SimTestHelpers
{
    /// <summary>
    ///     The tick rate the helpers use when a test does not pick one. The pinned numbers in these tests were
    ///     taken at 20 ticks per second; tests about behaviour over simulated time pass their own rate.
    /// </summary>
    internal const int PinnedTickRate = 20;

    // These constants, CreateDeterministicConfig, and the wrappers at the end of the class forward to SimConfigs,
    // SimSetup, and SimMetrics in tests/Shared. Tests that still name SimTestHelpers then get the same values.
    internal const string FirstGasName = SimConfigs.FirstGasName;
    internal const string SecondGasName = SimConfigs.SecondGasName;
    internal const int FirstGasId = SimConfigs.FirstGasId;
    internal const int SecondGasId = SimConfigs.SecondGasId;
    internal const int RoomId = SimSetup.RoomId;
    internal const float DefaultTemperature = SimConfigs.DefaultTemperature;
    internal const float Tolerance = 0.0001f;
    internal const float EnergyTolerance = 0.001f;
    internal const string EulerAirGasName = EulerSetup.AirGasName;
    internal const string EulerUnitGasName = EulerSetup.UnitGasName;
    internal const int EulerAirGasId = EulerSetup.AirGasId;
    internal const int EulerUnitGasId = EulerSetup.UnitGasId;
    internal const float EulerAirMolarMass = EulerSetup.AirMolarMass;

    internal static AtmosConfig CreateDeterministicConfig()
    {
        return SimConfigs.CreateDeterministicConfig();
    }

    /// <inheritdoc cref="EulerSetup.CreateConfig" />
    internal static AtmosConfig CreateEulerConfig(EulerFlowConfig? eulerFlow = null)
    {
        return EulerSetup.CreateConfig(eulerFlow);
    }

    /// <summary>
    ///     A private-world simulation on the <see cref="AtmosTransportModel.Legacy" /> stages. Use it for tests that
    ///     pin the per-tick numbers or the sleep timing of the pressure-relaxation law. Also use it for tests that set
    ///     <see cref="GasTransportConfig.BulkFlowCoefficient" /> to zero to switch bulk flow off. The <c>euler-flow</c>
    ///     stage ignores that setting.
    /// </summary>
    internal static AtmosSimulation CreateLegacySimulation(
        AtmosConfig config, int width, int height, int depth, int tickRate = PinnedTickRate)
    {
        return new AtmosSimulation(config, width, height, depth, NumosLayouts.Legacy, tickRate);
    }

    /// <inheritdoc cref="EulerSetup.CreateSimulation" />
    internal static AtmosSimulation CreateEulerSimulation(
        AtmosConfig config, int width, int height, int depth,
        out AtmosChunkHandle chunk, bool exactGasDynamics = true, int tickRate = PinnedTickRate)
    {
        return EulerSetup.CreateSimulation(config, width, height, depth, out chunk, exactGasDynamics, tickRate);
    }

    /// <inheritdoc cref="EulerSetup.MolesFor" />
    internal static float MolesFor(AtmosConfig config, float pressure, float temperature)
    {
        return EulerSetup.MolesFor(config, pressure, temperature);
    }

    internal static AtmosChunkHandle CreateOpenChunk(
        AtmosSimulation simulation, Int3 position,
        VoxelClassification? classification = null)
    {
        return SimSetup.CreateOpenChunk(simulation, position, classification);
    }

    internal static void SetAllTemperatures(
        AtmosSimulation simulation, AtmosChunkHandle chunk,
        int width, int height, int depth, float temperature = DefaultTemperature)
    {
        SimSetup.SetAllTemperatures(simulation, chunk, width, height, depth, temperature);
    }

    internal static int Index(int x, int y, int z, int width, int height)
    {
        return x + y * width + z * width * height;
    }

    internal static float Moles(AtmosChunkSnapshot snapshot, int gasId, int index)
    {
        return SimMetrics.Moles(snapshot, gasId, index);
    }

    internal static float TotalMoles(AtmosChunkSnapshot snapshot)
    {
        return SimMetrics.TotalMoles(snapshot);
    }

    internal static float TotalMoles(params AtmosChunkSnapshot[] snapshots)
    {
        return SimMetrics.TotalMoles(snapshots);
    }

    internal static double TotalThermalEnergyPrecise(
        AtmosConfig config,
        params AtmosChunkSnapshot[] snapshots)
    {
        return SimMetrics.TotalThermalEnergyPrecise(config, snapshots);
    }
}