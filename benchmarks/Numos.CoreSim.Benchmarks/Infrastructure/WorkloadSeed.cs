using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

internal static class WorkloadSeed
{
    /// <summary>
    ///     Moles every active voxel starts with, split evenly over the injected gases before the gradients scale it.
    /// </summary>
    internal const float VoxelMoles = 20f;

    internal static AtmosConfig CreateConfig(ScalingWorkloadOptions options, bool includeReactions = false)
    {
        var config = new AtmosConfig
        {
            SolverConfigurations =
            {
                new GasTransportConfig { SleepDelay = float.MaxValue },
                new ThermalConfig { ThermalConductance = 2f }
            }
        };

        for (int gas = 0; gas < options.GasCount; gas++)
        {
            config.GasRegistry.Add(
                new GasProperties
                {
                    Name = $"Gas{gas:D3}",
                    MolarHeatCapacityAtConstantVolume = 20f + gas % 11,
                    MolarMass = 0.028f + gas % 5 * 0.004f
                });

            config.GasRegistry.SetComponent(gas, new GasTransportProperties { DiffusionCoefficient = 0.02f });
            config.GasRegistry.SetComponent(
                gas,
                new GasPhaseChange
                {
                    CondensationEnabled = gas < options.CondensingGasCount,
                    BoilingPoint = 373f,
                    MolarEnthalpyOfVaporization = 40000f
                });
        }

        if (includeReactions && options.ReactionCount > 0)
            config.SolverConfigurations.Add(new GasReactionConfig(CreateReactions(config, options)));

        return config;
    }

    private static IEnumerable<LinearGasReaction> CreateReactions(AtmosConfig config, ScalingWorkloadOptions options)
    {
        for (int reaction = 0; reaction < options.ReactionCount; reaction++)
        {
            bool dense = options.ReactionWorkload == ReactionWorkload.ActiveDense;
            int inputCount = dense
                ? Math.Max(1, options.GasCount / 2)
                : options.GasCount == 2
                    ? 1
                    : Math.Min(2, options.GasCount);

            var input = new Dictionary<GasProperties, float>();
            for (int gas = 0; gas < inputCount; gas++)
                input[config.GasRegistry[(gas + reaction) % options.GasCount]] = 0.01f;

            int outputId = (reaction + inputCount) % options.GasCount;
            while (input.ContainsKey(config.GasRegistry[outputId]) && options.GasCount > 1)
                outputId = (outputId + 1) % options.GasCount;

            var output = new Dictionary<GasProperties, float>();
            if (!input.ContainsKey(config.GasRegistry[outputId]))
                output[config.GasRegistry[outputId]] = 0.01f;

            bool inactive = options.ReactionWorkload == ReactionWorkload.Inactive;
            yield return new LinearGasReaction(
                input,
                output,
                0f,
                inactive ? 500f : 200f,
                inactive ? 900f : 1000f,
                0.01f,
                0.01f,
                true,
                true,
                new HashSet<LinearGasReaction.LinearSpeedFactor>());
        }
    }

    internal static void Populate(AtmosSimulation simulation, ScalingWorkloadOptions options, AtmosChunkHandle[]? handles = null)
    {
        Int3[] positions = CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology);
        for (int index = 0; index < positions.Length; index++)
        {
            var chunk = simulation.CreateAndRegisterChunk(positions[index]);
            if (handles != null)
                handles[index] = chunk;

            if (index >= options.AwakeChunkCount)
            {
                simulation.SetChunkClassification(chunk, new VoxelClassification(VoxelClassification.RoomSolid));
                continue;
            }

            simulation.SetChunkClassification(chunk, new VoxelClassification(0));
            for (int voxel = options.ActiveVoxelCount; voxel < options.VoxelCount; voxel++)
                simulation.SetVoxelClassification(chunk, (ushort)voxel, new VoxelClassification(VoxelClassification.RoomSolid));

            foreach (var (voxel, gas, moles, temperature) in Injections(options, index))
                simulation.AddGasToVoxel(chunk, voxel, gas, moles, temperature);
        }
    }

    internal static IEnumerable<(ushort Voxel, int Gas, float Moles, float Temperature)> Injections(
        ScalingWorkloadOptions options, int chunkIndex)
    {
        int activeVoxels = options.ActiveVoxelCount;
        int supersaturatedVoxels = (int)Math.Round(activeVoxels * options.SupersaturatedVoxelFraction);
        int injectedGases = options.InjectedGasCount;
        for (ushort voxel = 0; voxel < activeVoxels; voxel++)
        {
            for (int gas = 0; gas < injectedGases; gas++)
            {
                float baseMoles = VoxelMoles / injectedGases;
                float moles = gas < options.CondensingGasCount
                    ? voxel < supersaturatedVoxels ? 80f : 0.02f
                    : baseMoles *
                      GradientScale(options.PressureGradient, chunkIndex) *
                      LocalPressureScale(options.PressureGradient, voxel, gas, options.RandomSeed);

                float temperature = 300f + TemperatureOffset(options.TemperatureGradient, chunkIndex, voxel);
                yield return (voxel, gas, moles, temperature);
            }
        }
    }

    private static float GradientScale(GradientStrength strength, int chunkIndex)
    {
        return strength switch
        {
            GradientStrength.None => 1f,
            GradientStrength.Small => chunkIndex % 2 == 0 ? 1f : 1.05f,
            _ => chunkIndex % 2 == 0 ? 0.5f : 1.5f
        };
    }

    private static float TemperatureOffset(GradientStrength strength, int chunkIndex, int voxel)
    {
        return strength switch
        {
            GradientStrength.None => 0f,
            GradientStrength.Small => (chunkIndex + voxel & 1) == 0 ? -2f : 2f,
            _ => (chunkIndex + voxel & 1) == 0 ? -40f : 40f
        };
    }

    private static float LocalPressureScale(GradientStrength strength, int voxel, int gas, int seed)
    {
        return strength == GradientStrength.None ? 1f : 1f + (voxel + gas + seed & 3) * 0.01f;
    }

    internal static Int3[] CreatePositions(int count, BoundaryTopology topology)
    {
        var positions = new Int3[count];
        int side2 = (int)Math.Ceiling(Math.Sqrt(count));
        int side3 = (int)Math.Ceiling(Math.Pow(count, 1d / 3d));
        for (int index = 0; index < count; index++)
        {
            positions[index] = topology switch
            {
                BoundaryTopology.Isolated => new Int3(index * 2, 0, 0),
                BoundaryTopology.Line => new Int3(index, 0, 0),
                BoundaryTopology.Grid2D => new Int3(index % side2, index / side2, 0),
                BoundaryTopology.Grid3D => new Int3(index % side3, index / side3 % side3, index / (side3 * side3)),
                _ => throw new ArgumentOutOfRangeException(nameof(topology))
            };
        }

        return positions;
    }
}