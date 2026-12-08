using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.SimDrawer.Tests;

/// <summary>
///     Gives hand-built snapshots the stored momentum that velocity derives from.
/// </summary>
/// <remarks>
///     Code outside Numos cannot build the solver arrays of a snapshot. Thus the helper writes the momentum into a real
///     simulation and copies the arrays from its snapshot.
/// </remarks>
internal static class VelocitySnapshots
{
    /// <summary>
    ///     The reader a host on the Numos stages passes to <see cref="SimulationFrameBuilder" />.
    /// </summary>
    internal static readonly ChunkVelocityReader Reader = EulerMomentum.TryGetVelocity;

    /// <summary>
    ///     A configuration with one gas, id 0, of molar mass 1 kg/mol. One mole of it per voxel makes velocity equal
    ///     momentum.
    /// </summary>
    internal static AtmosConfig UnitMassConfig()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "Unit", MolarMass = 1f });
        return config;
    }

    /// <summary>
    ///     One mole of the <see cref="UnitMassConfig" /> gas in each of <paramref name="voxelCount" /> voxels.
    /// </summary>
    internal static GasSnapshot UnitGas(int voxelCount)
    {
        return new GasSnapshot { GasId = 0, Moles = Enumerable.Repeat(1f, voxelCount).ToArray() };
    }

    /// <summary>
    ///     Returns <paramref name="snapshot" /> with solver arrays whose momentum gives each voxel the requested
    ///     velocity for the gas the snapshot holds. A missing array means zero velocity on that axis.
    /// </summary>
    internal static AtmosChunkSnapshot WithVelocity(
        AtmosChunkSnapshot snapshot, AtmosConfig config, float[]? velocityX = null, float[]? velocityY = null,
        float[]? velocityZ = null)
    {
        Int3 dimensions = snapshot.Dimensions;
        int count = dimensions.X * dimensions.Y * dimensions.Z;
        using var simulation = new AtmosSimulation(new AtmosConfig(), dimensions.X, dimensions.Y, dimensions.Z);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        float[] mass = new float[count];
        foreach (GasSnapshot gas in snapshot.Gases)
        {
            for (int voxel = 0; voxel < count; voxel++)
            {
                if (gas.Moles[voxel] > 0f)
                    mass[voxel] += gas.Moles[voxel] * config.GetMolarMass(gas.GasId);
            }
        }

        Write(simulation, chunk, EulerMomentum.Fields.X, velocityX, mass);
        Write(simulation, chunk, EulerMomentum.Fields.Y, velocityY, mass);
        Write(simulation, chunk, EulerMomentum.Fields.Z, velocityZ, mass);
        snapshot.SolverArrays = simulation.GetChunkSnapshot(chunk).SolverArrays;
        return snapshot;
    }

    private static void Write(
        AtmosSimulation simulation, AtmosChunkHandle chunk, ChunkField<float> field, float[]? velocity, float[] mass)
    {
        if (velocity == null)
            return;

        float[] momentum = new float[mass.Length];
        for (int voxel = 0; voxel < momentum.Length; voxel++)
            momentum[voxel] = velocity[voxel] * mass[voxel];

        simulation.WriteChunkData(chunk, field, momentum);
    }
}
