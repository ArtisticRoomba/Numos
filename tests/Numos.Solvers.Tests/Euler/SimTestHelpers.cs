using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     The scene helpers the Euler tests share. They forward to <see cref="EulerSetup" />, <see cref="SimSetup" />,
///     and <see cref="SimMetrics" /> in tests/Shared.
/// </summary>
internal static class SimTestHelpers
{
    /// <summary>
    ///     The tick rate the helpers use when a test does not pick one. The pinned numbers in these tests were taken
    ///     at 20 ticks per second. Tests about behaviour over simulated time pass their own rate.
    /// </summary>
    internal const int PinnedTickRate = 20;

    internal const string EulerAirGasName = EulerSetup.AirGasName;
    internal const string EulerUnitGasName = EulerSetup.UnitGasName;
    internal const int EulerAirGasId = EulerSetup.AirGasId;
    internal const int EulerUnitGasId = EulerSetup.UnitGasId;
    internal const float EulerAirMolarMass = EulerSetup.AirMolarMass;
    internal const float Tolerance = 0.0001f;

    /// <inheritdoc cref="EulerSetup.CreateConfig" />
    internal static AtmosConfig CreateEulerConfig(EulerFlowConfig? eulerFlow = null)
    {
        return EulerSetup.CreateConfig(eulerFlow);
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

    /// <inheritdoc cref="EulerSetup.TotalEnergy" />
    internal static double TotalEulerEnergy(AtmosConfig config, AtmosChunkSnapshot snapshot)
    {
        return EulerSetup.TotalEnergy(config, snapshot);
    }

    /// <summary>
    ///     The checkpointed <c>euler-flow</c> counters of a simulation, zero before the stage first runs.
    /// </summary>
    internal static (int SettleTicks, int SweepPhase) Counters(AtmosSimulation simulation)
    {
        return simulation.TryGetComponent(out EulerFlowCounters? counters)
            ? (counters.SettleTicks, counters.SweepPhase)
            : (0, 0);
    }

    internal static AtmosChunkHandle CreateOpenChunk(
        AtmosSimulation simulation, Int3 position,
        VoxelClassification? classification = null)
    {
        return SimSetup.CreateOpenChunk(simulation, position, classification);
    }

    internal static int Index(int x, int y, int z, int width, int height)
    {
        return x + y * width + z * width * height;
    }

    internal static void FillRoom(
        AtmosSimulation simulation, AtmosChunkHandle chunk, float moles, float temperature, string gas = EulerAirGasName)
    {
        var dimensions = simulation.ChunkDimensions;
        for (int z = 0; z < dimensions.Z; z++)
        for (int y = 0; y < dimensions.Y; y++)
        for (int x = 0; x < dimensions.X; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, gas, moles, temperature);
    }

    internal static double GasMoles(AtmosSimulation simulation, int gasId, params AtmosChunkHandle[] chunks)
    {
        double total = 0d;
        foreach (var chunk in chunks)
        {
            var snapshot = simulation.GetChunkSnapshot(chunk);
            for (int index = 0; index < snapshot.Temperature.Length; index++)
                total += Moles(snapshot, gasId, index);
        }

        return total;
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