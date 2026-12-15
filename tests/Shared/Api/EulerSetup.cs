using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Solvers;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Tests;

/// <summary>
///     Builds Euler test scenes and reads and writes the <c>euler-flow</c> stage's momentum through the public chunk
///     field API.
/// </summary>
internal static class EulerSetup
{
    internal const string AirGasName = "Air";
    internal const string UnitGasName = "Unit";
    internal const int AirGasId = 0;
    internal const int UnitGasId = 1;
    internal const float AirMolarMass = 0.02897f;

    // Keyed on the snapshot's solver array list, which its copies share. Snapshots without solver arrays can share one
    // empty list, so they are not cached.
    private static readonly ConditionalWeakTable<object, float[][]> VelocityCache = new();

    private static readonly AtmosConfigSnapshot StandardConfig = CreateConfig().CreateSnapshot();

    /// <summary>
    ///     Builds an SI configuration for the Euler transport tests with 1 m³ voxels, air, and a synthetic gas
    ///     with a molar mass of 1 kg/mol.
    ///     The two gases use <c>Cv = 5R/2</c> (γ = 1.4). The configuration disables sleep, vacuum cleanup, and
    ///     diffusion. The caller can set a substep cap.
    /// </summary>
    internal static AtmosConfig CreateConfig(EulerFlowConfig? eulerFlow = null)
    {
        var config = new AtmosConfig
        {
            DefaultTemperatureFallback = AtmosPhysicalConstants.RoomTemperature,
            DefaultMolarHeatCapacityAtConstantVolume =
                AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            VoxelVolume = 1f,
            GasRegistry =
            [
                Gas(AirGasName, AirMolarMass),
                Gas(UnitGasName, 1f)
            ],
            SolverConfigurations =
            {
                new GasTransportConfig
                {
                    DefaultDiffusionCoefficient = 0f,
                    VacuumThreshold = 0f,
                    SleepDelay = float.MaxValue,
                    SleepEpsilon = 0f
                }
            }
        };

        config.SolverConfigurations.Add(eulerFlow ?? new EulerFlowConfig { MaxSubstepsPerSecond = 0 });
        return config;
    }

    /// <summary>
    ///     A one-chunk simulation on the Euler pipeline. <paramref name="exactGasDynamics" /> turns off
    ///     <c>thermodynamics</c> and <c>gas-reactions</c> so the result can be compared with the Euler equations alone.
    /// </summary>
    internal static AtmosSimulation CreateSimulation(
        AtmosConfig config, int width, int height, int depth,
        out AtmosChunkHandle chunk, bool exactGasDynamics = true, int tickRate = 20)
    {
        var simulation = new AtmosSimulation(config, width, height, depth, NumosLayouts.Euler, tickRate);
        if (exactGasDynamics)
        {
            simulation.World.Solvers.SetEnabled(NumosStages.Thermodynamics, false);
            simulation.World.Solvers.SetEnabled(NumosStages.GasReactions, false);
        }

        chunk = SimSetup.CreateOpenChunk(simulation, default);
        return simulation;
    }

    /// <summary>
    ///     Moles of an ideal gas that put one voxel of the configured volume at <paramref name="pressure" /> and
    ///     <paramref name="temperature" />.
    /// </summary>
    internal static float MolesFor(AtmosConfig config, float pressure, float temperature)
    {
        return pressure * config.VoxelVolume / (AtmosPhysicalConstants.MolarGasConstant * temperature);
    }

    /// <summary>
    ///     Stores a voxel's momentum the way a host does: three recorded chunk field writes.
    /// </summary>
    /// <remarks>
    ///     A solid or void voxel, or one with no pressure, is left alone, so a test can write momentum only where gas
    ///     carries it.
    /// </remarks>
    internal static void SetMomentum(
        AtmosSimulation simulation, AtmosChunkHandle chunk, ushort voxel, float momentumX, float momentumY,
        float momentumZ)
    {
        AtmosVoxelSnapshot snapshot = simulation.GetVoxelSnapshot(chunk, voxel);
        if (snapshot.RoomId == VoxelClassification.RoomSolid ||
            snapshot.RoomId == VoxelClassification.RoomVoid ||
            snapshot.Pressure <= 0f)
            return;

        simulation.SetChunkData(chunk, EulerMomentum.Fields.X, voxel, momentumX);
        simulation.SetChunkData(chunk, EulerMomentum.Fields.Y, voxel, momentumY);
        simulation.SetChunkData(chunk, EulerMomentum.Fields.Z, voxel, momentumZ);
    }

    /// <inheritdoc cref="SetMomentum(AtmosSimulation, AtmosChunkHandle, ushort, float, float, float)" />
    internal static void SetMomentum(
        AtmosSimulation simulation, AtmosChunkHandle chunk, int x, int y, int z, float momentumX, float momentumY,
        float momentumZ)
    {
        SetMomentum(simulation, chunk, Index(simulation, x, y, z), momentumX, momentumY, momentumZ);
    }

    /// <summary>
    ///     Reads one voxel's stored momentum. An axis without storage reads as zero.
    /// </summary>
    internal static Vector3 Momentum(AtmosSimulation simulation, AtmosChunkHandle chunk, int voxel)
    {
        return new Vector3(
            Read(simulation, chunk, EulerMomentum.Fields.X, voxel),
            Read(simulation, chunk, EulerMomentum.Fields.Y, voxel),
            Read(simulation, chunk, EulerMomentum.Fields.Z, voxel));
    }

    /// <summary>
    ///     Reads one voxel's velocity.
    /// </summary>
    internal static Vector3 Velocity(AtmosSimulation simulation, AtmosChunkHandle chunk, ushort voxel)
    {
        return EulerMomentum.GetVelocity(simulation, chunk, voxel);
    }

    /// <inheritdoc cref="Velocity(AtmosSimulation, AtmosChunkHandle, ushort)" />
    internal static Vector3 Velocity(AtmosSimulation simulation, AtmosChunkHandle chunk, int x, int y, int z)
    {
        return Velocity(simulation, chunk, Index(simulation, x, y, z));
    }

    /// <summary>
    ///     The velocity of every voxel of a snapshot taken with the gas channels and solver arrays.
    /// </summary>
    internal static (float[] X, float[] Y, float[] Z) Velocities(AtmosConfigSnapshot config, in AtmosChunkSnapshot snapshot)
    {
        int count = snapshot.Dimensions.X * snapshot.Dimensions.Y * snapshot.Dimensions.Z;
        var velocity = (X: new float[count], Y: new float[count], Z: new float[count]);
        if (!EulerMomentum.TryGetVelocity(in snapshot, config, velocity.X, velocity.Y, velocity.Z))
            throw new ArgumentException("The snapshot needs the gas channels and the solver arrays.", nameof(snapshot));

        return velocity;
    }

    /// <summary>
    ///     The velocity of every voxel of a snapshot, cached per snapshot. See
    ///     <see cref="Velocities(AtmosConfigSnapshot, in AtmosChunkSnapshot)" />.
    /// </summary>
    internal static (float[] X, float[] Y, float[] Z) Velocity(this AtmosChunkSnapshot snapshot, AtmosConfigSnapshot config)
    {
        if (snapshot.SolverArrays is { Count: > 0 } && VelocityCache.TryGetValue(snapshot.SolverArrays, out var cached))
            return (cached[0], cached[1], cached[2]);

        var velocity = Velocities(config, snapshot);
        if (snapshot.SolverArrays is { Count: > 0 })
            VelocityCache.AddOrUpdate(snapshot.SolverArrays, [velocity.X, velocity.Y, velocity.Z]);

        return velocity;
    }

    /// <summary>
    ///     The velocity of every voxel of a snapshot, with the molar masses of <see cref="CreateConfig" />, cached per
    ///     snapshot. Use it only for a simulation whose gas registry is that one.
    /// </summary>
    internal static (float[] X, float[] Y, float[] Z) Velocity(this AtmosChunkSnapshot snapshot)
    {
        return snapshot.Velocity(StandardConfig);
    }

    /// <summary>
    ///     The acoustic scaling factor in a snapshot taken with the solver arrays, 1 when the chunk has no storage for
    ///     it.
    /// </summary>
    internal static float MomentumScale(this AtmosChunkSnapshot snapshot)
    {
        foreach (AtmosSolverArraySnapshot array in snapshot.SolverArrays)
        {
            if (array.Key != EulerAcoustic.Fields.Scale.Key)
                continue;

            float scale = array.CopyValues<float>()[0];
            return scale >= 1f ? scale : 1f;
        }

        return 1f;
    }

    /// <summary>
    ///     The transport sleep timer of a snapshot taken with the solver arrays. A chunk without the storage reads
    ///     zero.
    /// </summary>
    internal static int SleepTimer(this AtmosChunkSnapshot snapshot)
    {
        foreach (AtmosSolverArraySnapshot array in snapshot.SolverArrays)
        {
            if (array.Key == TransportSleep.Fields.Timer.Key)
                return array.CopyValues<int>()[0];
        }

        return 0;
    }

    /// <summary>
    ///     The stored momentum of every voxel of a snapshot taken with the solver arrays. An axis without storage
    ///     reads as zeros.
    /// </summary>
    internal static (float[] X, float[] Y, float[] Z) Momentum(this AtmosChunkSnapshot snapshot)
    {
        int count = snapshot.Dimensions.X * snapshot.Dimensions.Y * snapshot.Dimensions.Z;
        return (Axis(EulerMomentum.Fields.X), Axis(EulerMomentum.Fields.Y), Axis(EulerMomentum.Fields.Z));

        float[] Axis(ChunkField<float> field)
        {
            foreach (AtmosSolverArraySnapshot array in snapshot.SolverArrays)
            {
                if (array.Key == field.Key)
                    return array.CopyValues<float>();
            }

            return new float[count];
        }
    }

    /// <summary>
    ///     The velocity of every voxel of a snapshot, with the molar masses of the simulation's configuration, cached
    ///     per snapshot.
    /// </summary>
    internal static (float[] X, float[] Y, float[] Z) Velocity(
        this AtmosChunkSnapshot snapshot, AtmosSimulation simulation)
    {
        if (snapshot.SolverArrays is { Count: > 0 } && VelocityCache.TryGetValue(snapshot.SolverArrays, out var cached))
            return (cached[0], cached[1], cached[2]);

        int count = snapshot.Dimensions.X * snapshot.Dimensions.Y * snapshot.Dimensions.Z;
        var velocity = (X: new float[count], Y: new float[count], Z: new float[count]);
        if (!EulerMomentum.TryGetVelocity(in snapshot, simulation.Config, velocity.X, velocity.Y, velocity.Z))
            throw new ArgumentException("The snapshot needs the gas channels and the solver arrays.", nameof(snapshot));

        if (snapshot.SolverArrays is { Count: > 0 })
            VelocityCache.AddOrUpdate(snapshot.SolverArrays, [velocity.X, velocity.Y, velocity.Z]);

        return velocity;
    }

    /// <summary>
    ///     The acoustic scaling factor of a chunk, 1 when the chunk has no storage for it.
    /// </summary>
    internal static float MomentumScale(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        if (!simulation.TryGetChunkField(chunk, EulerAcoustic.Fields.Scale, out var scale))
            return 1f;

        return scale[0] >= 1f ? scale[0] : 1f;
    }

    /// <summary>
    ///     Total energy <c>Σ (C·T + ½·m·|u|²)</c> of a snapshot in double, the quantity the Euler stage conserves.
    /// </summary>
    internal static double TotalEnergy(AtmosConfig config, AtmosChunkSnapshot snapshot)
    {
        var velocity = Velocities(config.CreateSnapshot(), snapshot);
        double total = 0d;
        for (int index = 0; index < snapshot.Temperature.Length; index++)
        {
            double heatCapacity = 0d;
            double mass = 0d;
            foreach (var gas in snapshot.Gases)
            {
                var properties = config.GasRegistry[gas.GasId];
                heatCapacity += (double)gas.Moles[index] * properties.MolarHeatCapacityAtConstantVolume;
                mass += (double)gas.Moles[index] * properties.MolarMass;
            }

            if (heatCapacity <= 0d)
                continue;

            double speedSquared = (double)velocity.X[index] * velocity.X[index] +
                                  (double)velocity.Y[index] * velocity.Y[index] +
                                  (double)velocity.Z[index] * velocity.Z[index];

            total += heatCapacity * snapshot.Temperature[index] + 0.5d * mass * speedSquared;
        }

        return total;
    }

    private static float Read(AtmosSimulation simulation, AtmosChunkHandle chunk, ChunkField<float> field, int voxel)
    {
        return simulation.TryGetChunkField(chunk, field, out var values) ? values[voxel] : 0f;
    }

    private static ushort Index(AtmosSimulation simulation, int x, int y, int z)
    {
        var dimensions = simulation.ChunkDimensions;
        if ((uint)x >= (uint)dimensions.X || (uint)y >= (uint)dimensions.Y || (uint)z >= (uint)dimensions.Z)
            throw new ArgumentOutOfRangeException(nameof(x), "The coordinates are outside the chunk.");

        return (ushort)(x + dimensions.X * (y + dimensions.Y * z));
    }

    private static GasProperties Gas(string name, float molarMass)
    {
        return new GasProperties
        {
            Name = name,
            MolarMass = molarMass,
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume
        };
    }
}