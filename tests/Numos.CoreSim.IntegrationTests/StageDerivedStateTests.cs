using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.GasReactions;

namespace Numos.CoreSim.IntegrationTests;

/// <summary>
///     Every built-in stage must leave <see cref="AtmosChunk.TotalPressure" />, <see cref="AtmosChunk.TotalHeatCapacity" />
///     and <see cref="AtmosChunk.IsVacuum" /> equal to what the current moles and temperatures produce. A probe stage
///     registered after each built-in stage recomputes the three fields and compares them.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class StageDerivedStateTests
{
    private const int Hydrogen = 0;
    private const int Oxygen = 1;
    private const int Nitrogen = 2;
    private const int Water = 3;
    private const int ChunkSize = 4;
    private const int TickRate = 960;
    private const int Ticks = 960;
    private const string ProbePrefix = "probe/";

    private static readonly string[] Fields = ["pressure", "heat-capacity", "is-vacuum"];

    [TestCase(AtmosTransportModel.Euler)]
    [TestCase(AtmosTransportModel.Legacy)]
    public void EveryStage_LeavesDerivedStateCurrent(AtmosTransportModel model)
    {
        var config = CreateConfig();
        using var simulation = new AtmosSimulation(config, ChunkSize, ChunkSize, ChunkSize, NumosLayouts.Get(model), TickRate);
        var stages = NumosLayouts.Get(model).Stages;
        var recorder = new Recorder();
        var runs = new Dictionary<string, int>();
        var world = simulation.World;
        var steps = world.Solvers.Steps.ToDictionary(step => step.Name);

        foreach (string stage in stages)
        {
            string name = stage;
            runs[name] = 0;
            world.Solvers.Register(
                ProbePrefix + name,
                context =>
                {
                    runs[name]++;
                    foreach (var probed in context.Simulations)
                        Check(context.Config, probed, name, recorder);
                },
                after: name,
                interval: steps[name].Interval);
        }

        Populate(simulation);

        for (int tick = 0; tick < Ticks; tick++)
            simulation.Tick();

        foreach (string stage in stages)
            Assert.That(runs[stage], Is.GreaterThan(2), $"{stage} probe ran too few times to mean anything");

        foreach (string stage in stages)
        {
            foreach (string field in Fields)
            {
                var (maxUlp, mismatches, samples) = recorder.Get(stage, field);
                TestContext.Out.WriteLine($"{model} {stage,-26} {field,-14} samples={samples} mismatches={mismatches} maxUlp={maxUlp}");
            }
        }

        Assert.Multiple(() =>
        {
            foreach (string stage in stages)
            {
                foreach (string field in Fields)
                {
                    var (maxUlp, mismatches, _) = recorder.Get(stage, field);
                    Assert.That(
                        maxUlp,
                        Is.Zero,
                        $"{model} {stage} left {field} stale or inexact ({mismatches} voxels differ)");
                }
            }
        });
    }

    private static void Check(AtmosConfigSnapshot config, AtmosSimulation simulation, string stage, Recorder recorder)
    {
        foreach (var handle in simulation.GetChunkHandles())
        {
            var chunk = simulation.Kernel.GetChunkForDangerousAccess(handle.Position);
            for (int active = 0; active < chunk.ActiveAirCount; active++)
            {
                ushort index = chunk.ActiveAirIndices[active];
                float totalMoles = AtmosSolverMath.GetTotalMoles(chunk, index);

                // Pure recomputation. CalculatePressureAtVoxel writes IsVacuum and can empty the voxel.
                bool expectedVacuum = totalMoles <= 0f;
                float expectedPressure = expectedVacuum
                    ? 0f
                    : AtmosSolverMath.CalculatePressure(config, totalMoles, chunk.Temperature[index]);

                float expectedHeat = AtmosSolverMath.CalculateHeatCapacityAtVoxel(config, chunk, index);

                recorder.Add(stage, "pressure", UlpDistance(expectedPressure, chunk.TotalPressure[index]));
                recorder.Add(stage, "heat-capacity", UlpDistance(expectedHeat, chunk.TotalHeatCapacity[index]));
                recorder.Add(stage, "is-vacuum", expectedVacuum == chunk.IsVacuum[index] ? 0 : long.MaxValue);
            }
        }
    }

    private static long UlpDistance(float expected, float actual)
    {
        if (BitConverter.SingleToInt32Bits(expected) == BitConverter.SingleToInt32Bits(actual))
            return 0;

        if (!float.IsFinite(expected) || !float.IsFinite(actual))
            return long.MaxValue;

        return Math.Abs(Ordered(expected) - Ordered(actual));

        static long Ordered(float value)
        {
            int bits = BitConverter.SingleToInt32Bits(value);
            return bits < 0 ? int.MinValue - (long)bits : bits;
        }
    }

    private static void Populate(AtmosSimulation simulation)
    {
        // Gas gradient and temperature gradient across x.
        var left = SimTestHelpers.CreateOpenChunk(simulation, default);
        // Hot hydrogen and oxygen pocket beside nitrogen, so the reaction stage has work to do.
        var middle = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        // A void chunk: every face toward it vents.
        SimTestHelpers.CreateOpenChunk(simulation, 2 * Int3.PosX, new VoxelClassification(VoxelClassification.RoomVoid));
        // A chunk with a solid pillar and water vapour.
        var upper = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosY);

        for (int z = 0; z < ChunkSize; z++)
        for (int y = 0; y < ChunkSize; y++)
        for (int x = 0; x < ChunkSize; x++)
        {
            float t = 280f + 40f * x + 10f * y;
            simulation.AddGasToVoxel(left, x, y, z, Nitrogen, 30f * (x + 1), t);
            simulation.AddGasToVoxel(left, x, y, z, Oxygen, 8f * (ChunkSize - x), t);

            bool hot = x < 2 && y < 2;
            float middleTemperature = hot ? 1500f : 300f;
            simulation.AddGasToVoxel(middle, x, y, z, Nitrogen, 40f, middleTemperature);
            if (x == 3 && y == 3)
                continue;

            simulation.AddGasToVoxel(middle, x, y, z, Hydrogen, hot ? 20f : 2f, middleTemperature);
            simulation.AddGasToVoxel(middle, x, y, z, Oxygen, hot ? 10f : 1f, middleTemperature);

            if (x == 1 && y == 1)
                simulation.SetVoxelClassification(upper, x, y, z, new VoxelClassification(VoxelClassification.RoomSolid));
            else
                simulation.AddGasToVoxel(upper, x, y, z, Water, 5f * (z + 1), 350f + 20f * z);
        }
    }

    private static AtmosConfig CreateConfig()
    {
        var hydrogen = new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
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

        return new AtmosConfig
            {
                GasRegistry = [hydrogen, oxygen, nitrogen, water],
                SolverConfigurations = [new GasReactionConfig(standardReactions: [hydrogenFire])]
            }
            .WithTransport(0, 0.02f, 0.168f)
            .WithPhaseChange(0, 20.4f, 904f, condensation: false)
            .WithTransport(1, 0.02f, 0.024f)
            .WithPhaseChange(1, 90.2f, 6_820f, condensation: false)
            .WithTransport(2, 0.02f, 0.024f)
            .WithTransport(3, 0.02f, 0.0245f)
            .WithPhaseChange(3, 373.15f, 40_657f);
    }

    private sealed class Recorder
    {
        private readonly Dictionary<(string Stage, string Field), (long MaxUlp, int Mismatches, int Samples)> _data = new();

        internal void Add(string stage, string field, long ulp)
        {
            _data.TryGetValue((stage, field), out var entry);
            _data[(stage, field)] = (Math.Max(entry.MaxUlp, ulp), entry.Mismatches + (ulp != 0 ? 1 : 0), entry.Samples + 1);
        }

        internal (long MaxUlp, int Mismatches, int Samples) Get(string stage, string field)
        {
            return _data.GetValueOrDefault((stage, field));
        }
    }
}