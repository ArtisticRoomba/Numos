using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Runs the thermal stages of a world built from <see cref="ScalingWorkloadOptions" />, with every other stage
///     disabled.
/// </summary>
/// <remarks>
///     <para>
///         The thermal stages run in the solver catalog, so a benchmark can reach them only through a world tick. The
///         world runs at 20 Hz, where the thermal interval is 2 ticks. <see cref="Run" /> ticks twice, so it makes
///         exactly one thermal run at a step scale of 1, as the default schedule gives it. The empty tick costs a few
///         microseconds of pipeline overhead.
///     </para>
///     <para>
///         The chunks hold the same gas and temperatures as <see cref="SimulationWorkload" /> gives them. When the
///         constructor gets a <c>mixtureCount</c> more than zero, standalone mixtures hold the condensing gases, 256 to
///         a page.
///     </para>
/// </remarks>
internal sealed class WorldThermalWorkload : IDisposable
{
    private const int TickRate = 20;
    private const float VoxelMoles = 20f;

    private readonly AtmosWorldCheckpoint _initial;
    private readonly List<GasMixture> _mixtures = [];

    /// <param name="options">The chunk and gas layout.</param>
    /// <param name="withThermalBoundary">Whether <c>thermal-boundary</c> runs after <c>thermodynamics</c>.</param>
    /// <param name="mixtureCount">The number of standalone mixtures to create, 256 to a page.</param>
    internal WorldThermalWorkload(ScalingWorkloadOptions options, bool withThermalBoundary = false, int mixtureCount = 0)
    {
        World = new AtmosWorld(CreateConfig(options), NumosLayouts.Get(options.TransportModel), TickRate);
        foreach (var step in World.Solvers.Steps)
        {
            bool enabled = step.Name == NumosStages.Thermodynamics ||
                           (withThermalBoundary && step.Name == NumosStages.ThermalBoundary);

            World.Solvers.SetEnabled(step.Name, enabled);
        }

        var simulation = World.CreateSimulation(options.ChunkWidth, options.ChunkHeight, options.ChunkDepth);
        Int3[] positions = CreatePositions(options.RegisteredChunkCount, options.BoundaryTopology);
        for (int index = 0; index < positions.Length; index++)
            CreateChunk(simulation, options, positions[index], index, index < options.AwakeChunkCount);

        for (int index = 0; index < mixtureCount; index++)
            _mixtures.Add(CreateMixture(options, index));

        _initial = World.CaptureCheckpoint();
    }

    internal AtmosWorld World { get; }

    public void Dispose()
    {
        foreach (var mixture in _mixtures)
            mixture.Dispose();

        World.Dispose();
    }

    /// <summary>
    ///     Makes one run of the enabled thermal stages.
    /// </summary>
    internal void Run()
    {
        World.Tick();
        World.Tick();
    }

    /// <summary>
    ///     Puts the world back to the state it had after construction.
    /// </summary>
    internal void Reset()
    {
        World.RestoreCheckpoint(_initial);
    }

    internal static AtmosConfig CreateConfig(ScalingWorkloadOptions options)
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

        return config;
    }

    internal static void CreateChunk(
        AtmosSimulation simulation, ScalingWorkloadOptions options, Int3 position, int chunkIndex, bool awake)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        if (!awake)
        {
            simulation.SetChunkClassification(chunk, new VoxelClassification(VoxelClassification.RoomSolid));
            return;
        }

        int activeVoxels = options.ActiveVoxelCount;
        int supersaturatedVoxels = (int)Math.Round(activeVoxels * options.SupersaturatedVoxelFraction);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        for (int voxel = activeVoxels; voxel < options.VoxelCount; voxel++)
            simulation.SetVoxelClassification(chunk, (ushort)voxel, new VoxelClassification(VoxelClassification.RoomSolid));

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
                simulation.AddGasToVoxel(chunk, voxel, gas, moles, temperature);
            }
        }
    }

    /// <summary>
    ///     Creates a voxel-sized mixture that holds every condensing gas. One mixture in four is supersaturated.
    /// </summary>
    private GasMixture CreateMixture(ScalingWorkloadOptions options, int index)
    {
        var mixture = World.CreateGasMixture(World.Config.VoxelVolume, 300f);
        for (int gas = 0; gas < options.CondensingGasCount; gas++)
            mixture.AddGas(gas, index % 4 == 0 ? 80f : 0.02f, 300f);

        return mixture;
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
