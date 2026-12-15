using System.Diagnostics;
using BenchmarkDotNet.Attributes;
using Numos.API;
using Numos.CoreSim.Benchmarks.Infrastructure;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.CoreSim.Benchmarks.Regular;

/// <summary>
///     The scenes <see cref="EulerTickRateBenchmarks" /> runs.
/// </summary>
public enum EulerTickRateScene
{
    /// <summary>
    ///     A 16 m cube of room air with no gradients. The chunk stays awake, so each scheduled Euler run includes the
    ///     stage's fixed cost.
    /// </summary>
    QuietRoom,

    /// <summary>
    ///     A 256 m tube with 2 atm on its left quarter and 1 atm on the rest.
    /// </summary>
    ShockTube,

    /// <summary>
    ///     A 16 m cube with a hot 4 atm sphere in the middle.
    /// </summary>
    Blast,

    /// <summary>
    ///     A pressurized 16 m cube with a 4 m by 4 m hole in one wall that opens onto void.
    /// </summary>
    VacuumBreach
}

/// <summary>
///     Compares the Euler transport model at world tick rates of 20 Hz and 960 Hz. Each measurement covers one
///     simulated second.
/// </summary>
/// <remarks>
///     <para>
///         At 20 Hz the Euler stage runs each tick. At 960 Hz it runs each 16th tick.
///         One operation is one simulated second, so the mean is in nanoseconds per simulated second.
///         The allocation column is in bytes per simulated second.
///     </para>
///     <para>
///         The benchmark builds a new scene before the timed part of each iteration, so a blast or breach starts at
///         the same state each time. <c>[IterationSetup]</c> gives BenchmarkDotNet one invocation per iteration.
///         <see cref="WarmUp" /> gives the JIT time for tiered compilation before measurements start.
///     </para>
/// </remarks>
[BenchmarkCategory("Regular", "Solvers", "EulerTickRate")]
[MemoryDiagnoser]
public class EulerTickRateBenchmarks
{
    private const int CubeSize = 16;
    private const int TubeLength = 256;
    private const float Temperature = AtmosPhysicalConstants.RoomTemperature;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;
    private const string AirName = "Air";
    private static readonly TimeSpan WarmUpTime = TimeSpan.FromSeconds(3);

    private AtmosSimulation? _simulation;

    /// <summary>
    ///     Gets or sets the tick rate of the world, in ticks per second.
    /// </summary>
    [Params(20, 960)]
    public int TickRate { get; set; }

    /// <summary>
    ///     Gets or sets the scene.
    /// </summary>
    [ParamsSource(nameof(Scenes))]
    public EulerTickRateScene Scene { get; set; }

    /// <summary>
    ///     Gets the scenes to run, reduced to the quiet room when NUMOS_BENCHMARK_SMOKE=1.
    /// </summary>
    public IEnumerable<EulerTickRateScene> Scenes =>
        ScalingBenchmark.Smoke ? [EulerTickRateScene.QuietRoom] : Enum.GetValues<EulerTickRateScene>();

    /// <summary>
    ///     Builds and runs the scene in a loop for a fixed wall time to give the JIT time for tiered compilation.
    /// </summary>
    [GlobalSetup]
    public void WarmUp()
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < WarmUpTime)
        {
            BuildScene();
            SimulatedSecond();
        }

        Cleanup();
    }

    /// <summary>
    ///     Builds the scene for the next iteration.
    /// </summary>
    [IterationSetup]
    public void BuildScene()
    {
        _simulation?.Dispose();
        _simulation = Scene switch
        {
            EulerTickRateScene.QuietRoom => BuildQuietRoom(TickRate),
            EulerTickRateScene.ShockTube => BuildShockTube(TickRate),
            EulerTickRateScene.Blast => BuildBlast(TickRate),
            EulerTickRateScene.VacuumBreach => BuildVacuumBreach(TickRate),
            _ => throw new ArgumentOutOfRangeException(nameof(Scene), Scene, null)
        };
    }

    /// <summary>
    ///     Releases the last scene.
    /// </summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _simulation?.Dispose();
        _simulation = null;
    }

    /// <summary>
    ///     Runs one simulated second.
    /// </summary>
    [Benchmark]
    public void SimulatedSecond()
    {
        var world = _simulation!.World;
        for (int tick = 0; tick < TickRate; tick++)
            world.Tick();
    }

    private static AtmosConfig CreateConfig()
    {
        return new AtmosConfig
        {
            DefaultTemperatureFallback = Temperature,
            VoxelVolume = 1f,
            SolverConfigurations =
            {
                new GasTransportConfig
                {
                    DefaultDiffusionCoefficient = 0f, VacuumThreshold = 0f, SleepDelay = float.MaxValue, SleepEpsilon = 0f
                }
            },
            GasRegistry =
            [
                new GasProperties
                {
                    Name = AirName,
                    MolarMass = 0.02897f,
                    MolarHeatCapacityAtConstantVolume =
                        AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume
                }
            ]
        };
    }

    private static float MolesAt(float pressure, float temperature)
    {
        return pressure / (AtmosPhysicalConstants.MolarGasConstant * temperature);
    }

    private static AtmosSimulation CreateSimulation(int width, int height, int depth, int tickRate)
    {
        return new AtmosSimulation(CreateConfig(), width, height, depth, NumosLayouts.Euler, tickRate);
    }

    private static AtmosChunkHandle OpenChunk(AtmosSimulation simulation, Int3 position)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        return chunk;
    }

    private static AtmosSimulation BuildQuietRoom(int tickRate)
    {
        var simulation = CreateSimulation(CubeSize, CubeSize, CubeSize, tickRate);
        var chunk = OpenChunk(simulation, default);
        float moles = MolesAt(Atmosphere, Temperature);
        for (int z = 0; z < CubeSize; z++)
        for (int y = 0; y < CubeSize; y++)
        for (int x = 0; x < CubeSize; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, AirName, moles, Temperature);

        return simulation;
    }

    private static AtmosSimulation BuildShockTube(int tickRate)
    {
        var simulation = CreateSimulation(TubeLength, 1, 1, tickRate);
        var chunk = OpenChunk(simulation, default);
        float high = MolesAt(2f * Atmosphere, Temperature);
        float low = MolesAt(Atmosphere, Temperature);
        for (int x = 0; x < TubeLength; x++)
            simulation.AddGasToVoxel(chunk, x, 0, 0, AirName, x < TubeLength / 4 ? high : low, Temperature);

        return simulation;
    }

    private static AtmosSimulation BuildBlast(int tickRate)
    {
        var simulation = CreateSimulation(CubeSize, CubeSize, CubeSize, tickRate);
        var chunk = OpenChunk(simulation, default);
        float ambient = MolesAt(Atmosphere, Temperature);
        float hot = MolesAt(4f * Atmosphere, 600f);
        const float radius = 4f;
        const float centre = CubeSize / 2f;
        for (int z = 0; z < CubeSize; z++)
        for (int y = 0; y < CubeSize; y++)
        for (int x = 0; x < CubeSize; x++)
        {
            float dx = x + 0.5f - centre;
            float dy = y + 0.5f - centre;
            float dz = z + 0.5f - centre;
            bool inside = dx * dx + dy * dy + dz * dz < radius * radius;
            simulation.AddGasToVoxel(chunk, x, y, z, AirName, inside ? hot : ambient, inside ? 600f : Temperature);
        }

        return simulation;
    }

    private static AtmosSimulation BuildVacuumBreach(int tickRate)
    {
        var simulation = CreateSimulation(CubeSize, CubeSize, CubeSize, tickRate);
        var chunk = OpenChunk(simulation, default);
        float moles = MolesAt(Atmosphere, Temperature);
        for (int z = 0; z < CubeSize; z++)
        for (int y = 0; y < CubeSize; y++)
        for (int x = 0; x < CubeSize; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, AirName, moles, Temperature);

        // The breach is a 4 x 4 patch of void on the +X face. The rest of that face stays solid wall.
        for (int z = 0; z < CubeSize; z++)
        for (int y = 0; y < CubeSize; y++)
        {
            bool hole = y is >= 6 and < 10 && z is >= 6 and < 10;
            simulation.SetVoxelClassification(
                chunk,
                CubeSize - 1,
                y,
                z,
                new VoxelClassification(hole ? VoxelClassification.RoomVoid : VoxelClassification.RoomSolid));
        }

        return simulation;
    }
}