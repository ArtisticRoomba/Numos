using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

public class GasReactionTests
{
    private static AtmosConfig CreateStaleChannelConfig(bool withInert, float minimumFlameSpeed = 0.01f)
    {
        var fuel = new GasProperties { Name = "Fuel" };
        var product = new GasProperties { Name = "Product" };
        var burn = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 1f },
            new Dictionary<GasProperties, float> { [product] = 1f },
            20_000f, 800f, 2000f, 1f, 4f, true, false, new HashSet<LinearGasReaction.LinearSpeedFactor>(),
            requiresIgnition: true);
        var config = new AtmosConfig
        {
            GasRegistry = [fuel, product],
            SolverConfigurations = [new GasReactionConfig([burn]) { MinimumFlameSpeed = minimumFlameSpeed }]
        };
        if (withInert)
            config.GasRegistry.Add(new GasProperties { Name = "Inert" });
        return config;
    }

    [TestCase(1)]
    [TestCase(int.MaxValue)]
    public void RemovedGasSkipsOnlyTheVoxelThatHoldsIt(int awakeChunkCount)
    {
        using var harness = new SingleChunkHarness(CreateStaleChannelConfig(true), 2, 1, 1);
        harness.Seed([2, 0], (voxel, gas) => gas == 1 ? 10f : voxel, _ => 293f);
        harness.World.SetAtmosConfig(CreateStaleChannelConfig(false));
        harness.Simulation.IgniteVoxel(harness.Chunk, 0, 1500f, 0.1f);
        harness.Simulation.IgniteVoxel(harness.Chunk, 1, 1500f, 0.1f);
        var before = harness.Capture();
        harness.Run((context, chunk) =>
        {
            float[] feedback = [0f];
            new ReactionSolver().ProcessChunk(chunk, ReactionTables.Create(context.Config), 0.05f, feedback, awakeChunkCount);
            Assert.That(feedback[0], Is.Positive);
            Assert.That(chunk.Get(ReactionIgnition.Fields.SourceTemperature)[1], Is.EqualTo(1500f));
            Assert.That(chunk.Get(ReactionIgnition.Fields.SourceVolume)[1], Is.EqualTo(0.1f));
            Assert.That(chunk.Get(ReactionIgnition.Fields.Percent)[1], Is.Zero);
        });

        var after = harness.Capture();
        Assert.That(after.ChannelGasIds, Is.EqualTo(new[] { 2, 0, 1 }));
        Assert.That(after.Moles[2][0], Is.Positive);
        Assert.That(after.Moles[2][1], Is.Zero);
        Assert.That(after.Moles[0][1], Is.EqualTo(before.Moles[0][1]));
        Assert.That(after.Moles[1][1], Is.EqualTo(before.Moles[1][1]));
        Assert.That(after.Temperature[1], Is.EqualTo(before.Temperature[1]));
        Assert.That(after.Pressure[1], Is.EqualTo(before.Pressure[1]));
        Assert.That(after.HeatCapacity[1], Is.EqualTo(before.HeatCapacity[1]));
    }

    [Test]
    public void OnlyDonorsWithoutRemovedGasSeedNeighbors(
        [Values] bool acrossChunks, [Values] bool distantFire, [Values] bool holdsRemovedGas)
    {
        using var world = new AtmosWorld(CreateStaleChannelConfig(true, 0f), NumosLayouts.Euler, 20);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.GasReactions);

        var simulation = world.CreateSimulation(5, 1, 1);
        var donor = simulation.CreateAndRegisterChunk(default);
        var receiver = acrossChunks ? simulation.CreateAndRegisterChunk(new Int3(1, 0, 0)) : donor;
        ushort donorVoxel = acrossChunks ? (ushort)4 : (ushort)0;
        ushort receiverVoxel = acrossChunks ? (ushort)0 : (ushort)1;
        simulation.SetChunkClassification(donor, new VoxelClassification(0));
        if (acrossChunks)
            simulation.SetChunkClassification(receiver, new VoxelClassification(0));
        simulation.AddGasToVoxel(donor, donorVoxel, "Fuel", 10f, 1500f);
        simulation.AddGasToVoxel(donor, holdsRemovedGas ? donorVoxel : (ushort)2, "Inert", 2f, 1500f);
        simulation.AddGasToVoxel(receiver, receiverVoxel, "Fuel", 10f, 293f);
        simulation.SetVoxelBlockedFaces(donor, donorVoxel, VoxelFaces.PosX);
        simulation.IgniteVoxel(donor, donorVoxel, 1500f, 1f);
        if (distantFire)
        {
            simulation.AddGasToVoxel(receiver, 4, "Fuel", 10f, 1500f);
            simulation.IgniteVoxel(receiver, 4, 1500f, 1f);
        }

        world.Tick();
        Assert.That(simulation.TryGetChunkField(donor, ReactionIgnition.Fields.Percent, out var donorPercents), Is.True);
        Assert.That(donorPercents[donorVoxel], Is.EqualTo(1f));
        Assert.That(simulation.TryGetChunkField(receiver, ReactionIgnition.Fields.Percent, out var receiverPercents), Is.True);
        Assert.That(receiverPercents[receiverVoxel], Is.Zero);

        simulation.SetVoxelBlockedFaces(donor, donorVoxel, VoxelFaces.None);
        world.SetAtmosConfig(CreateStaleChannelConfig(false, 0f));
        world.Tick();

        Assert.That(simulation.TryGetChunkField(receiver, ReactionIgnition.Fields.Percent, out receiverPercents), Is.True);
        Assert.That(receiverPercents[receiverVoxel], Is.EqualTo(holdsRemovedGas ? 0f : new GasReactionConfig().TransferSeedFraction));
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public void MixtureReactsAndReplaysOnPageWithRemovedGas(bool releaseHolder, bool keepInertGas)
    {
        var full = CreateStaleChannelConfig(true);
        using var world = new AtmosWorld(full, NumosLayouts.Euler, 20);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        var holder = world.CreateGasMixture(1f, 293f);
        holder.SetMoles("Inert", 2f);
        if (releaseHolder)
            holder.Dispose();
        else
        {
            if (!keepInertGas)
                holder.SetMoles("Inert", 0f);
            holder.SetMoles("Fuel", 10f);
            holder.Ignite(1500f, 0.1f);
        }

        world.SetAtmosConfig(CreateStaleChannelConfig(false));
        using var tank = world.CreateGasMixture(1f, 293f);
        tank.SetMoles("Fuel", 10f);
        tank.Ignite(1500f, 0.1f);
        world.Tick();
        Assert.That(tank.GetMoles("Product"), Is.Positive);
        if (!releaseHolder)
        {
            if (keepInertGas)
                Assert.That(holder.GetMoles("Fuel"), Is.EqualTo(10f));
            else
                Assert.That(holder.GetMoles("Product"), Is.EqualTo(tank.GetMoles("Product")));
            world.SetAtmosConfig(full);
            world.Tick();
            Assert.That(holder.GetMoles("Product"), Is.Positive);
            holder.Dispose();
        }

        var recording = world.StopRecording();
        var expected = world.ComputeStateHash();
        using var replica = new AtmosWorld(full, NumosLayouts.Euler, 20);
        replica.ReplayTo(start, recording.Operations, recording.Head);
        Assert.That(replica.ComputeStateHash(), Is.EqualTo(expected));
    }

    /// <summary>
    ///     Adds gas at a temperature to voxels 0 to <paramref name="voxelCount" /> - 1 through one writer, as gas that
    ///     arrives from outside.
    /// </summary>
    private static void InjectInStage(
        AtmosWorldSolverContext context, AtmosSolverChunk chunk, int voxelCount, int gasId, float moles,
        float temperature)
    {
        AtmosChunkWriter writer = chunk.BeginWrite([gasId]);
        float cv = context.Config.GetMolarHeatCapacityAtConstantVolume(gasId);
        for (ushort voxel = 0; voxel < voxelCount; voxel++)
        {
            double excess = (double)moles * cv * (temperature - chunk.Temperature[voxel]);
            writer.ApplyVoxel(voxel, gasId, moles, excess);
        }

        writer.Complete();
    }

    [Test]
    public void SolverGasMappings_FollowReactionChangesAndGasRegistryReordering()
    {
        var first = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 10f };
        var second = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 10f };
        var third = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 10f };
        var toSecond = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [first] = 1f },
            new Dictionary<GasProperties, float> { [second] = 2f },
            0f,
            0.25f,
            0f,
            new Dictionary<GasProperties, float> { [first] = 1f });

        var toThird = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [first] = 1f },
            new Dictionary<GasProperties, float> { [third] = 3f },
            0f,
            0.5f,
            0f,
            new Dictionary<GasProperties, float> { [first] = 2f });

        AtmosConfigSnapshot[] configurations =
        [
            new AtmosConfig
            {
                GasRegistry = [first, second, third],
                SolverConfigurations = [new GasReactionConfig(standardReactions: [toSecond])]
            }.CreateSnapshot(),
            new AtmosConfig
            {
                GasRegistry = [first, second, third],
                SolverConfigurations = [new GasReactionConfig(standardReactions: [toThird])]
            }.CreateSnapshot(),
            new AtmosConfig
            {
                GasRegistry = [third, first, second],
                SolverConfigurations = [new GasReactionConfig(standardReactions: [toThird, toSecond])]
            }.CreateSnapshot(),
            new AtmosConfig
            {
                GasRegistry = [third, first, second],
                SolverConfigurations = [new GasReactionConfig(standardReactions: [toSecond])]
            }.CreateSnapshot()
        ];

        var solver = new ReactionSolver();
        foreach (var config in configurations)
        {
            // Repeat each configuration to exercise both creation and reuse of its gas attachments.
            for (int iteration = 0; iteration < 2; iteration++)
            {
                using var harness = new SingleChunkHarness(new AtmosConfig(config), 1, 1, 1);
                int sourceId = config.GasRegistry.GasIdToIndex("A");
                harness.Simulation.AddGasToVoxel(harness.Chunk, 0, sourceId, 10f, 300f);

                float deltaTime = 0f;
                float[] actualProducts = new float[config.GasPropertyCount];
                harness.Run((context, chunk) =>
                {
                    deltaTime = context.DeltaTime;
                    solver.Solve(context);
                    for (int gasId = 0; gasId < actualProducts.Length; gasId++)
                        actualProducts[gasId] = chunk.Moles(gasId).IsEmpty ? 0f : chunk.Moles(gasId)[0];
                });

                var reactions = GasReactionConfig.Get(config);
                float[] expectedProducts = new float[config.GasPropertyCount];
                if (reactions.StandardReactions.Contains(toSecond))
                    expectedProducts[config.GasRegistry.GasIdToIndex("B")] = 2f * (0.25f * 10f * deltaTime);

                if (reactions.StandardReactions.Contains(toThird))
                    expectedProducts[config.GasRegistry.GasIdToIndex("C")] = 3f * (0.5f * 100f * deltaTime);

                for (int gasId = 0; gasId < expectedProducts.Length; gasId++)
                {
                    if (gasId == sourceId)
                        continue;

                    Assert.That(actualProducts[gasId], Is.EqualTo(expectedProducts[gasId]));
                }
            }
        }
    }

    [Test]
    public void FeedbackReduction_UsesVoxelCountInsteadOfPooledArrayCapacity()
    {
        var config = new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "A" }],
            SolverConfigurations =
            [
                new GasReactionConfig(
                    standardReactions:
                    [
                        new StandardGasReaction(
                            new Dictionary<GasProperties, float>(),
                            new Dictionary<GasProperties, float>(),
                            0f,
                            0f,
                            0f,
                            new Dictionary<GasProperties, float>())
                    ])
            ]
        }.CreateSnapshot();

        using var harness = new SingleChunkHarness(new AtmosConfig(config), 3, 1, 1);
        float[] feedback = [0f];
        var solver = new ReactionSolver();
        harness.Run((context, chunk) => Assert.That(
            () => solver.ProcessChunk(chunk, ReactionTables.Create(context.Config), 0.1f, feedback),
            Throws.Nothing));

        Assert.That(feedback, Is.EqualTo(new[] { 0f }));
    }

    [Test]
    public void RateFactors_HaveStableOrderAcrossMappingsAndWorkerScheduling()
    {
        GasProperties[] gases = Enumerable.Range(0, 8)
            .Select(index => new GasProperties { Name = $"Gas{index}" }).ToArray();

        float[] molarity = [0.77f, 1.3f, 0.91f, 2.7f, 1.11f, 0.49f, 1.03f, 3.01f];
        KeyValuePair<GasProperties, float>[] forward = gases.Select((gas, index) => KeyValuePair.Create(gas, 0.1f + index * 0.13f))
            .ToArray();

        LinearGasReaction.LinearSpeedFactor[] factors = gases.Select((gas, index) => new LinearGasReaction.LinearSpeedFactor(
            gas,
            0f,
            10f,
            0.9f + index * 0.07f,
            1.01f + index * 0.08f,
            false,
            false)).ToArray();

        factors = [.. factors, new LinearGasReaction.LinearSpeedFactor(gases[0], 0f, 5f, 0.8f, 1.2f, false, false)];

        var first = new AtmosConfig
        {
            GasRegistry = [.. gases],
            SolverConfigurations =
            [
                new GasReactionConfig(
                    [
                        new LinearGasReaction(
                            new Dictionary<GasProperties, float>(),
                            new Dictionary<GasProperties, float>(),
                            0f,
                            200f,
                            500f,
                            0.3f,
                            0.9f,
                            false,
                            false,
                            factors.ToHashSet())
                    ],
                    [
                        new StandardGasReaction(
                            new Dictionary<GasProperties, float>(),
                            new Dictionary<GasProperties, float>(),
                            0f,
                            1.3f,
                            5f,
                            forward.ToDictionary())
                    ])
            ],
        }.CreateSnapshot();

        var second = new AtmosConfig
        {
            GasRegistry = [.. gases.Reverse()],
            SolverConfigurations =
            [
                new GasReactionConfig(
                    [
                        new LinearGasReaction(
                            new Dictionary<GasProperties, float>(),
                            new Dictionary<GasProperties, float>(),
                            0f,
                            200f,
                            500f,
                            0.3f,
                            0.9f,
                            false,
                            false,
                            factors.Reverse().ToHashSet())
                    ],
                    [
                        new StandardGasReaction(
                            new Dictionary<GasProperties, float>(),
                            new Dictionary<GasProperties, float>(),
                            0f,
                            1.3f,
                            5f,
                            forward.Reverse().ToDictionary())
                    ])
            ]
        }.CreateSnapshot();

        Dictionary<GasProperties, float> gasMolarities =
            gases.Select((gas, index) => KeyValuePair.Create(gas, molarity[index])).ToDictionary();

        var definitions = GasReactionConfig.Get(first);
        float[] expected =
        [
            definitions.LinearReactions[0].GetReactionSpeed(gasMolarities, 320f),
            definitions.StandardReactions[0].GetReactionSpeed(gasMolarities, 320f)
        ];

        var secondTables = ReactionTables.Create(second);
        Parallel.For(
            0,
            100,
            _ =>
            {
                float temperature = 320f;
                float ignitionPercent = 0f;
                float ignitedVolumeTemp = 0f;
                float[] feedback = new float[2];
                ReactionSolver.ProcessVoxel(
                    1f,
                    molarity.Reverse().ToArray(),
                    ref temperature,
                    ref ignitionPercent,
                    ref ignitedVolumeTemp,
                    feedback,
                    secondTables,
                    gases.Length);

                Assert.That(
                    feedback.Select(BitConverter.SingleToInt32Bits),
                    Is.EqualTo(expected.Select(BitConverter.SingleToInt32Bits)));
            });
    }

    private static float[] ReactOnce(GasRegistry gases, GasReactionConfig reactions, float[] mixture)
    {
        var config = new AtmosConfig { GasRegistry = gases, SolverConfigurations = [reactions] }.CreateSnapshot();
        float temperature = 300f;
        float ignition = 0f;
        float flameTemperature = 0f;
        float[] feedback = new float[reactions.Count];
        ReactionSolver.ProcessVoxel(
            1f, mixture, ref temperature, ref ignition, ref flameTemperature, feedback, ReactionTables.Create(config), gases.Count);
        return feedback;
    }

    [Test]
    public void GrossConsumptionScalesEveryDeclaredInputIncludingZero()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var returnsInput = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [a] = 2f },
            new Dictionary<GasProperties, float> { [a] = 2f },
            0f, 200f, 400f, 1f, 1f, false, false, new HashSet<LinearGasReaction.LinearSpeedFactor>());
        var listsInput = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [a] = 0f },
            new Dictionary<GasProperties, float> { [b] = 1f },
            0f, 1f, 0f, new Dictionary<GasProperties, float>());
        float[] mixture = [0f, 1f];

        var feedback = ReactOnce([b, a], new GasReactionConfig([returnsInput], [listsInput]), mixture);

        Assert.That(feedback, Is.EqualTo(new[] { 0.5f, 0.5f }));
        Assert.That(mixture, Is.EqualTo(new[] { 0.5f, 1f }));
    }

    [Test]
    public void NetChangesRoundProductsBeforeAdditionAndPreserveZeroSigns()
    {
        var fuel = new GasProperties { Name = "Fuel" };
        var listed = new GasProperties { Name = "Listed" };
        var omitted = new GasProperties { Name = "Omitted" };
        var first = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 0.1f },
            new Dictionary<GasProperties, float> { [listed] = -0f, [omitted] = -0f },
            0f, 10f, 0f, new Dictionary<GasProperties, float>());
        var second = new StandardGasReaction(
            new Dictionary<GasProperties, float>(),
            new Dictionary<GasProperties, float> { [listed] = -0f },
            0f, 1f, 0f, new Dictionary<GasProperties, float>());
        float[] mixture = [1f, -0f, -0f];

        ReactOnce([fuel, listed, omitted], new GasReactionConfig(standardReactions: [first, second]), mixture);

        // A fused multiply-add leaves a residual for 1 - 0.1f * 10. The second reaction adds an implicit
        // +0 to Omitted, so Listed is the only gas that keeps its negative zero.
        Assert.That(mixture.Select(BitConverter.SingleToInt32Bits), Is.EqualTo(new[] { 0, int.MinValue, 0 }));
    }

    [Test]
    public void AbsentRateGasGivesZeroExtentEvenForAnInfiniteOutputCoefficient()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var active = new StandardGasReaction(
            new Dictionary<GasProperties, float>(), new Dictionary<GasProperties, float> { [a] = 1f },
            0f, 1f, 0f, new Dictionary<GasProperties, float>());
        var inactive = new StandardGasReaction(
            new Dictionary<GasProperties, float>(), new Dictionary<GasProperties, float> { [a] = float.PositiveInfinity },
            0f, 1f, 0f, new Dictionary<GasProperties, float> { [b] = -1f });
        float[] mixture = [1f, 0f];

        var feedback = ReactOnce([a, b], new GasReactionConfig(standardReactions: [active, inactive]), mixture);

        Assert.That(feedback, Is.EqualTo(new[] { 1f, 0f }));
        Assert.That(mixture[0], Is.NaN);
    }

    [TestCase(0f)]
    [TestCase(-1f)]
    public void OverflowRequiresPositiveInputMoles(float coefficient)
    {
        var gas = new GasProperties { Name = "Gas" };
        var reaction = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [gas] = coefficient },
            new Dictionary<GasProperties, float> { [gas] = 1f },
            0f, 1f, 0f, new Dictionary<GasProperties, float> { [gas] = -20f });
        float[] mixture = [1e-8f];

        var feedback = ReactOnce([gas], new GasReactionConfig(standardReactions: [reaction]), mixture);

        Assert.That(feedback[0], Is.Zero);
        Assert.That(mixture[0], Is.EqualTo(1e-8f));
    }

    [Test]
    public void RandomReactionMatrix()
    {
        Random random = new(42);
        List<GasProperties> gases = [];
        for (int i = 0; i < 16; i++)
        {
            // These two draws keep the random sequence that the baseline was recorded with. The reaction solver reads
            // no phase-change data, so the gases need none.
            _ = random.NextSingle();
            _ = random.NextSingle();
            gases.Add(
                new GasProperties
                {
                    Name = ((char)('a' + i)).ToString(),
                    MolarHeatCapacityAtConstantVolume = random.NextSingle() * 10000
                });
        }

        GasProperties[] gasArray = gases.ToArray();
        List<StandardGasReaction> standardReactions = [];
        for (int i = 0; i < 16 * 2; i++)
        {
            Dictionary<GasProperties, float> input = [];
            int inputCounts = random.Next(3) + 2;
            while (inputCounts > 0)
            {
                if (input.TryAdd(random.GetItems(gasArray, 1)[0], random.NextSingle()))
                    inputCounts--;
            }

            Dictionary<GasProperties, float> output = [];
            int outputCounts = random.Next(1) + 1;

            while (outputCounts > 0)
            {
                if (output.TryAdd(random.GetItems(gasArray, 1)[0], random.NextSingle()))
                    outputCounts--;
            }

            float energyBalance = random.Next(200) - 100;
            float arrheniusFactor = 1;
            float activationEnergy = random.Next(10);
            Dictionary<GasProperties, float> speedFactors = [];

            foreach (var gas in input.Keys)
            {
                speedFactors.Add(gas, random.NextSingle() - 0.5f + random.Next(5) - 2);
            }

            standardReactions.Add(
                new StandardGasReaction(input, output, energyBalance, arrheniusFactor, activationEnergy, speedFactors));
        }

        var config = new AtmosConfig
        {
            GasRegistry = [.. gases],
            SolverConfigurations = [new GasReactionConfig(standardReactions: standardReactions)]
        };

        var solver = new ReactionSolver();
        using var harness = new SingleChunkHarness(config);
        float[] totalReactions = new float[standardReactions.Count];
        float[] gasSums = new float[gases.Count];
        float temperature0 = 0f;
        var injections = new UnitInjections(64, gases.Count);
        for (ushort i = 0; i < 64; i++)
        {
            for (int j = 0; j < gases.Count; j++)
                injections.Add(i, j, Math.Max(0, random.NextSingle() * 10 - 3), random.Next(500));
        }

        injections.Seed(harness);
        harness.Run((context, solverChunk) =>
        {
            var tables = ReactionTables.Create(context.Config);
            for (float i = 0; i < 10; i += 0.125f)
                solver.ProcessChunk(solverChunk, tables, 0.125f, totalReactions);

            // The loop sums the moles of each gas and makes sure that no voxel holds NaN.
            for (int channel = 0; channel < solverChunk.ColumnCount; channel++)
            {
                float[] moles = solverChunk.ColumnMoles(channel).ToArray();
                Assert.That(moles.Any(float.IsNaN), Is.False);
                gasSums[solverChunk.GetColumnGasId(channel)] = moles.Sum();
            }

            temperature0 = solverChunk.Temperature[0];
        });

        Assert.That(totalReactions.All(e => !float.IsNaN(e)));
        float totalReactionSum = totalReactions.Sum();
        Assert.That(totalReactionSum > 0);

        // The baseline pins the numeric outcome of this fixed-seed scenario, so a change to the material limiter or
        // the reaction-application math that moves results shows up here even when the new result still looks
        // plausible and has no NaNs.
        Baseline.Verify(
            new BaselineValues()
                .Float("totalReactionSum", totalReactionSum, BaselineTolerance.Ulps(4))
                .Floats("gasMoleSums", gasSums, BaselineTolerance.Ulps(4))
                .Float("temperature0", temperature0, BaselineTolerance.Ulps(4)));
    }

    [Test]
    public void MixingWater()
    {
        var hydrogen = new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume = 14303.571f
        };

        var oxygen = new GasProperties
        {
            Name = "Oxygen",
            MolarHeatCapacityAtConstantVolume = 918.12f
        };

        var water = new GasProperties
        {
            Name = "Water",
            MolarHeatCapacityAtConstantVolume = 36500f
        };

        var waterSynthesis = new StandardGasReaction(
            new Dictionary<GasProperties, float>
                { { hydrogen, 2 }, { oxygen, 1 } },
            new Dictionary<GasProperties, float>
            {
                { water, 2 }
            },
            // Per mole of O2, the reactant normalized to one: 2 * 285.8 kJ/mol of water formed.
            UnitConversions.FromKilojoulePerMole(571.6f),
            1.8e13f,
            UnitConversions.FromKilojoulePerMole(146.4f),
            new Dictionary<GasProperties, float>
            {
                { hydrogen, 1 },
                { oxygen, 0.5f }
            });

        var config = new AtmosConfig
        {
            GasRegistry = [hydrogen, oxygen, water],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [waterSynthesis])]
        };

        var solver = new ReactionSolver();
        using var harness = new SingleChunkHarness(config);
        float[] feedback = [0];
        // Seed an ignition-temperature spark. The reaction has a real activation energy (146.4 kJ/mol), so at room
        // temperature it does not proceed at any meaningful rate.
        var injections = new UnitInjections(64, 2);
        for (ushort i = 0; i < 64; i++)
        {
            injections.Add(i, 0, 0.001f, 900);
            injections.Add(i, 1, 0.002f, 900);
        }

        injections.Seed(harness);
        harness.Run((context, solverChunk) =>
        {
            Assert.That(solverChunk.ColumnCount, Is.EqualTo(2));
            var tables = ReactionTables.Create(context.Config);
            for (int r = 0; r < 100; r++)
            {
                solver.ProcessChunk(solverChunk, tables, 1, feedback);
                InjectInStage(context, solverChunk, 64, 0, 0.000005f, 293);
                InjectInStage(context, solverChunk, 64, 1, 0.000002f, 293);
            }

            Assert.That(solverChunk.ColumnCount, Is.EqualTo(3));
            // This assertion is a regression guard. A broken energy-temperature round trip once sent this temperature
            // to ~7.9e23 K, then to NaN when the reaction fired. The temperature did not settle on a plausible flame
            // temperature.
            Assert.That(solverChunk.Temperature[0], Is.InRange(1f, 5000f));
        });

        Assert.That(feedback[0] > 0);
    }

    /// <summary>
    ///     <see cref="ReactionSolver.ProcessChunk{TCells}" /> picks between a parallel and a fully sequential
    ///     write-back based on <c>awakeChunkCount</c>. This test reruns the <see cref="MixingWater" /> scenario once on
    ///     each branch. Water synthesis creates a gas channel that the chunk did not start with. The two chunks must
    ///     end bit-identical. The parallel branch's channel pre-create pass keeps the channel-append order the same as
    ///     the sequential branch. That order sets the floating-point summation order of every later commit.
    /// </summary>
    [Test]
    public void ProcessChunk_ParallelWriteBackMatchesSequential_WhenReactionCreatesANewChannel()
    {
        var hydrogen = new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume = 14303.571f
        };

        var oxygen = new GasProperties
        {
            Name = "Oxygen",
            MolarHeatCapacityAtConstantVolume = 918.12f
        };

        var water = new GasProperties
        {
            Name = "Water",
            MolarHeatCapacityAtConstantVolume = 36500f
        };

        var waterSynthesis = new StandardGasReaction(
            new Dictionary<GasProperties, float>
                { { hydrogen, 2 }, { oxygen, 1 } },
            new Dictionary<GasProperties, float>
            {
                { water, 2 }
            },
            // Per mole of O2, the reactant normalized to one: 2 * 285.8 kJ/mol of water formed.
            UnitConversions.FromKilojoulePerMole(571.6f),
            1.8e13f,
            UnitConversions.FromKilojoulePerMole(146.4f),
            new Dictionary<GasProperties, float>
            {
                { hydrogen, 1 },
                { oxygen, 0.5f }
            });

        var config = new AtmosConfig
        {
            GasRegistry = [hydrogen, oxygen, water],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [waterSynthesis])]
        };

        // awakeChunkCount >= worker count always takes the sequential branch. A count of 1 takes the parallel branch
        // only when there are two or more workers. With one worker, the two runs take the same branch.
        ChunkState RunIgnitedChunk(int awakeChunkCount, float[] feedback)
        {
            var solver = new ReactionSolver();
            using var harness = new SingleChunkHarness(config);
            var injections = new UnitInjections(64, 2);
            for (ushort i = 0; i < 64; i++)
            {
                injections.Add(i, 0, 0.001f, 900);
                injections.Add(i, 1, 0.002f, 900);
            }

            injections.Seed(harness);
            harness.Run((context, solverChunk) =>
            {
                var tables = ReactionTables.Create(context.Config);
                for (int r = 0; r < 100; r++)
                {
                    solver.ProcessChunk(solverChunk, tables, 1, feedback, awakeChunkCount);
                    InjectInStage(context, solverChunk, 64, 0, 0.000005f, 293);
                    InjectInStage(context, solverChunk, 64, 1, 0.000002f, 293);
                }
            });

            return harness.Capture();
        }

        float[] sequentialFeedback = [0];
        float[] parallelFeedback = [0];
        ChunkState sequentialChunk = RunIgnitedChunk(int.MaxValue, sequentialFeedback);
        ChunkState parallelChunk = RunIgnitedChunk(1, parallelFeedback);

        Assert.That(parallelChunk.ChannelGasIds, Is.EqualTo(sequentialChunk.ChannelGasIds), "channel order diverged");
        Assert.That(parallelFeedback[0], Is.EqualTo(sequentialFeedback[0]));

        for (ushort i = 0; i < 64; i++)
        {
            Assert.That(parallelChunk.Temperature[i], Is.EqualTo(sequentialChunk.Temperature[i]), $"voxel {i} temperature");
            for (int g = 0; g < sequentialChunk.ChannelGasIds.Length; g++)
            {
                Assert.That(
                    parallelChunk.Moles[g][i],
                    Is.EqualTo(sequentialChunk.Moles[g][i]),
                    $"voxel {i} gas {sequentialChunk.ChannelGasIds[g]} moles");
            }
        }
    }

    [Test]
    public void MaterialLimiter_SignedInputCanCreateANewOverdraw()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var c = new GasProperties { Name = "C" };
        var reactions = new GasReactionConfig(standardReactions:
        [
            UnitReaction((a, 2f), (b, -2f)),
            UnitReaction((b, 3f)),
            UnitReaction((c, 1.5f))
        ]);

        // A and C start overdrawn. Limiting A reduces the supply of B, so both reactions that list B must scale.
        var feedback = ReactOnce([a, b, c], reactions, [1f, 1f, 1f]);

        Assert.That(feedback, Is.EqualTo(new[] { 0.25f, 0.5f, 2f / 3f }));
    }

    [Test]
    public void MaterialLimiter_RecomputesTheDemandHiddenByALargeConsumer()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var reactions = new GasReactionConfig(standardReactions:
        [
            UnitReaction((a, 2e20f), (b, 1e20f)),
            UnitReaction((b, 2f))
        ]);

        var feedback = ReactOnce([a, b], reactions, [0f, 1f]);

        Assert.That(feedback, Is.EqualTo(new[] { 0f, 0.5f }));
    }

    [Test]
    public void MaterialLimiter_RechecksAGasWhenScalingLeavesADeficit()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var reactions = new GasReactionConfig(standardReactions: [UnitReaction((a, 13f)), UnitReaction((b, 2f))]);

        // In float, 13 * (7 / 13) rounds to one step above 7, so A needs a second reduction.
        var feedback = ReactOnce([a, b], reactions, [7f, 1f]);

        Assert.That(feedback, Is.EqualTo(new[] { MathF.BitDecrement(7f / 13f), 0.5f }));
    }

    [TestCase(7, true)]
    [TestCase(8, false)]
    public void MaterialLimiter_IndependentGasesShareTheIterationBudget(int count, bool expected)
    {
        var gases = Enumerable.Range(0, count).Select(i => new GasProperties { Name = $"G{i}" }).ToArray();
        var reactions = new GasReactionConfig(standardReactions: gases.Select(gas => UnitReaction((gas, 3.096757f))));
        var config = new AtmosConfig { GasRegistry = [.. gases], SolverConfigurations = [reactions] }.CreateSnapshot();
        float[] mixture = Enumerable.Repeat(2.8902717f, count).ToArray();
        float[] extents = Enumerable.Repeat(5.9327445f, count).ToArray();
        var limiter = new ReactionLimiter(mixture, extents, ReactionTables.Create(config), false, 1f);

        // Each gas needs three reductions. Seven leave iteration 22 for confirmation. Eight use all 24.
        bool accepted = limiter.TryLimit(0f);

        Assert.That(accepted, Is.EqualTo(expected));
        if (accepted)
            Assert.That(extents.Select(BitConverter.SingleToInt32Bits), Is.All.EqualTo(0x3f6eee32));
    }

    [Test]
    public void MaterialLimiter_EnergyScalingCanOverdrawAnEarlierGas()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var supply = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [a] = -1f },
            new Dictionary<GasProperties, float> { [b] = 1f },
            -2f, 200f, 400f, 1f, 1f, false, false, new HashSet<LinearGasReaction.LinearSpeedFactor>());
        var demand = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [a] = 2f },
            new Dictionary<GasProperties, float> { [b] = 1f },
            0f, 1f, 0f, new Dictionary<GasProperties, float>());
        var reactions = new GasReactionConfig([supply], [demand, UnitReaction((b, 2f))]);
        var config = new AtmosConfig { GasRegistry = [a, b], SolverConfigurations = [reactions] }.CreateSnapshot();
        var tables = ReactionTables.Create(config);
        float[] extents = [1f, 1f, 1f];
        var limiter = new ReactionLimiter([1f, 1f], extents, tables, false, 1f);

        // Only B starts overdrawn. The energy limit halves the supply of A, so A must be checked again.
        Assert.That(tables.HasIndependentGasLimits, Is.True);
        Assert.That(limiter.TryLimit(1f), Is.True);
        Assert.That(extents, Is.EqualTo(new[] { 1f / 3f, 2f / 3f, 0.5f }));
    }

    [Test]
    public void MaterialLimiter_ZeroInputMakesTheOrderOfReductionsMatter([Values] bool linear)
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var consumeB = UnitReaction((b, 4f));
        var reactions = linear
            ? new GasReactionConfig([new LinearGasReaction(
                new Dictionary<GasProperties, float> { [a] = 2f, [b] = 0f }, new Dictionary<GasProperties, float>(),
                0f, 200f, 400f, 1f, 1f, false, false, new HashSet<LinearGasReaction.LinearSpeedFactor>())], [consumeB])
            : new GasReactionConfig(standardReactions: [UnitReaction((a, 2f), (b, 0f)), consumeB]);

        // B has the larger deficit. Scaling both reactions by 1/4 also resolves A's deficit.
        var feedback = ReactOnce([a, b], reactions, [1f, 1f]);

        Assert.That(feedback, Is.EqualTo(new[] { 0.25f, 0.25f }));
    }

    [Test]
    public void MaterialLimiter_EqualDeficitsUseTheLowerGasId()
    {
        var a = new GasProperties { Name = "A" };
        var b = new GasProperties { Name = "B" };
        var reactions = new GasReactionConfig(standardReactions:
        [
            UnitReaction((a, 1f), (b, 1f)),
            UnitReaction((a, 1f)),
            UnitReaction((b, 1f))
        ]);

        var feedback = ReactOnce([a, b], reactions, [1f, 1f]);
        var reversed = ReactOnce([b, a], reactions, [1f, 1f]);

        Assert.That(
            feedback.Select(BitConverter.SingleToInt32Bits), Is.EqualTo(new[] { 0x3eaaaaab, 0x3f000000, 0x3f2aaaab }));
        Assert.That(reversed, Is.EqualTo(new[] { feedback[0], feedback[2], feedback[1] }));
    }

    private static StandardGasReaction UnitReaction(params (GasProperties Gas, float Coefficient)[] inputs)
    {
        return new StandardGasReaction(
            inputs.ToDictionary(static entry => entry.Gas, static entry => entry.Coefficient),
            new Dictionary<GasProperties, float>(), 0f, 1f, 0f, new Dictionary<GasProperties, float>());
    }

    [Test]
    public void MaterialLimiter_DoesNotThrottleAReactionThatOnlyProducesTheScarceGas()
    {
        var a = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 10f };
        var b = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 10f };
        var c = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 10f };
        var d = new GasProperties { Name = "D", MolarHeatCapacityAtConstantVolume = 10f };

        // Consumes the scarce gas A (alongside abundant B).
        var consumesA = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { a, 1 }, { b, 1 } },
            new Dictionary<GasProperties, float> { { d, 1 } },
            0f,
            10f,
            0f,
            new Dictionary<GasProperties, float> { { a, 1 }, { b, 1 } });

        // Only produces A (consumes abundant C). Must not be throttled just because A is scarce elsewhere.
        var producesA = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { c, 1 } },
            new Dictionary<GasProperties, float> { { a, 1 } },
            0f,
            10f,
            0f,
            new Dictionary<GasProperties, float> { { c, 1 } });

        var config = new AtmosConfig
        {
            GasRegistry = [a, b, c, d],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [consumesA, producesA])]
        };

        var solver = new ReactionSolver();
        using var harness = new SingleChunkHarness(config);
        float[] feedback = [0, 0];
        var injections = new UnitInjections(1, 3);
        injections.Add(0, 0, 0.001f, 293); // A: scarce
        injections.Add(0, 1, 1000f, 293); // B: abundant
        injections.Add(0, 2, 1000f, 293); // C: abundant
        injections.Seed(harness);
        harness.Run((context, solverChunk) =>
            solver.ProcessChunk(solverChunk, ReactionTables.Create(context.Config), 1, feedback));

        // A's scarcity must only throttle the reaction that consumes it (consumesA). producesA only adds A to the mixture,
        // so it can't be responsible for depleting it.
        Assert.That(feedback[1], Is.GreaterThan(10f));
    }

    [Test]
    public void MaterialLimiter_ConvergesAcrossIterationsForIndependentlyScarceGases()
    {
        var a = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 10f };
        var b = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 10f };
        var d = new GasProperties { Name = "D", MolarHeatCapacityAtConstantVolume = 10f };
        var e = new GasProperties { Name = "E", MolarHeatCapacityAtConstantVolume = 10f };

        // Would consume 20 mol of A (only 5 available) and produce D. Unrelated to B/R2.
        var consumesA = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { a, 1f } },
            new Dictionary<GasProperties, float> { { d, 1f } },
            0f,
            20f,
            0f,
            new Dictionary<GasProperties, float>());

        // Would consume 8 mol of B (only 2 available) and produce E. Unrelated to A/R1.
        var consumesB = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { b, 1f } },
            new Dictionary<GasProperties, float> { { e, 1f } },
            0f,
            8f,
            0f,
            new Dictionary<GasProperties, float>());

        var config = new AtmosConfig
        {
            GasRegistry = [a, b, d, e],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [consumesA, consumesB])]
        }.CreateSnapshot();

        // Limiting A leaves B overdrawn, so the limiter must scale both reactions separately.
        float[] mixture = [5f, 2f, 0f, 0f];
        float temperature = 300f;
        float[] feedback = [0f, 0f];
        float ignitionPercent = 0f;
        float ignitedVolumeTemp = 0f;

        ReactionSolver.ProcessVoxel(
            1f,
            mixture,
            ref temperature,
            ref ignitionPercent,
            ref ignitedVolumeTemp,
            feedback,
            ReactionTables.Create(config),
            4);

        Assert.Multiple(() =>
        {
            // Every value here is an exact power-of-two fraction (0.25) of exact integers, so the result is bit-exact, not
            // approximate.
            Assert.That(mixture[0], Is.EqualTo(0f), "A should be exactly exhausted, not overdrawn");
            Assert.That(mixture[1], Is.EqualTo(0f), "B should be exactly exhausted, not overdrawn");
            Assert.That(mixture[2], Is.EqualTo(5f), "D should reflect R1's clamped speed (20 -> 5)");
            Assert.That(mixture[3], Is.EqualTo(2f), "E should reflect R2's clamped speed (8 -> 2)");
            Assert.That(feedback[0], Is.EqualTo(5f), "R1 should be scaled from 20 to 5 by A's scarcity");
            Assert.That(feedback[1], Is.EqualTo(2f), "R2 should be scaled from 8 to 2 by B's scarcity");
            // No reaction here carries an energy balance, and total heat capacity is unchanged (same total moles, uniform per-gas
            // heat capacity). Temperature must therefore be exactly conserved.
            Assert.That(temperature, Is.EqualTo(300f));
        });
    }

    /// <summary>
    ///     Negative exponents on trace gases blow the rate up past float range (-3) or past double range (-20). Either way the
    ///     reaction is effectively instantaneous and must saturate, so the material limiter consumes all of A. The rate must
    ///     not be dropped as a non-finite speed.
    /// </summary>
    [TestCase(-3f)]
    [TestCase(-20f)]
    public void MaterialLimiter_SaturatesOverflowingRate(float exponent)
    {
        var a = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 10f };
        var b = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 10f };
        var c = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 10f };

        var reaction = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { a, 1f } },
            new Dictionary<GasProperties, float> { { b, 1f } },
            0f,
            1f,
            0f,
            new Dictionary<GasProperties, float> { { a, exponent }, { c, exponent } });

        var config = new AtmosConfig
        {
            GasRegistry = [a, b, c],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [reaction])]
        }.CreateSnapshot();

        float[] mixture = [1e-8f, 0f, 1e-8f];
        float temperature = 300f;
        float[] feedback = [0f];
        float ignitionPercent = 0f;
        float ignitedVolumeTemp = 0f;

        ReactionSolver.ProcessVoxel(
            1f,
            mixture,
            ref temperature,
            ref ignitionPercent,
            ref ignitedVolumeTemp,
            feedback,
            ReactionTables.Create(config),
            3);

        Assert.Multiple(() =>
        {
            Assert.That(mixture[0], Is.EqualTo(0f).Within(1e-12f), "A should be consumed");
            Assert.That(mixture[1], Is.EqualTo(1e-8f).Within(1e-12f), "B should receive all of A");
            Assert.That(mixture[2], Is.EqualTo(1e-8f), "C only sets the rate and is never consumed");
            Assert.That(feedback[0], Is.EqualTo(1e-8f).Within(1e-12f));
        });
    }

    /// <summary>
    ///     A reaction with no consumed input has nothing to limit it. An overflowing rate must be dropped, not saturated into
    ///     an enormous amount of product.
    /// </summary>
    [Test]
    public void OverflowingRateWithoutInputs_IsDropped()
    {
        var b = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 10f };
        var c = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 10f };

        var reaction = new StandardGasReaction(
            new Dictionary<GasProperties, float>(),
            new Dictionary<GasProperties, float> { { b, 1f } },
            0f,
            1f,
            0f,
            new Dictionary<GasProperties, float> { { c, -20f } });

        var config = new AtmosConfig
        {
            GasRegistry = [b, c],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [reaction])]
        }.CreateSnapshot();

        float[] mixture = [0f, 1e-8f];
        float temperature = 300f;
        float[] feedback = [0f];
        float ignitionPercent = 0f;
        float ignitedVolumeTemp = 0f;
        ReactionSolver.ProcessVoxel(
            1f,
            mixture,
            ref temperature,
            ref ignitionPercent,
            ref ignitedVolumeTemp,
            feedback,
            ReactionTables.Create(config),
            2);

        Assert.Multiple(() =>
        {
            Assert.That(mixture[0], Is.EqualTo(0f));
            Assert.That(feedback[0], Is.EqualTo(0f));
            Assert.That(temperature, Is.EqualTo(300f));
        });
    }

    [Test]
    public void MaterialLimiter_AccumulatesGrossConsumptionInDoublePrecision()
    {
        // A single reaction wants to consume far more of A than is available, so the limiter must clamp it. Three more
        // reactions each nibble an additional 0.03 mol of A. At this magnitude (~1e6), float32's ULP is 0.0625. Summing three
        // 0.03 terms sequentially in float32 rounds each one away, because each addition is below half a ULP. A float-only
        // rewrite of the consumption accumulator would then see exactly 1,000,000 consumed against exactly 1,000,000
        // available. It would conclude nothing is overdrawn and skip clamping the big reaction. Accumulating in double (the
        // documented contract) sees about 1,000,000.09 consumed against 1,000,000 available, and clamps it.
        var a = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 10f };

        var bigConsumer = new StandardGasReaction(
            new Dictionary<GasProperties, float> { { a, 1f } },
            new Dictionary<GasProperties, float>(),
            0f,
            1_000_000f,
            0f,
            new Dictionary<GasProperties, float>());

        StandardGasReaction MakeTinyConsumer() =>
            new(
                new Dictionary<GasProperties, float> { { a, 0.03f } },
                new Dictionary<GasProperties, float>(),
                0f,
                1f,
                0f,
                new Dictionary<GasProperties, float>());

        var config = new AtmosConfig
        {
            GasRegistry = [a],
            SolverConfigurations =
                [new GasReactionConfig(standardReactions: [bigConsumer, MakeTinyConsumer(), MakeTinyConsumer(), MakeTinyConsumer()])]
        }.CreateSnapshot();

        float[] mixture = [1_000_000f];
        float temperature = 300f;
        float[] feedback = [0f, 0f, 0f, 0f];
        float ignitionPercent = 0f;
        float ignitedVolumeTemp = 0f;
        ReactionSolver.ProcessVoxel(
            1f,
            mixture,
            ref temperature,
            ref ignitionPercent,
            ref ignitedVolumeTemp,
            feedback,
            ReactionTables.Create(config),
            1);

        Assert.Multiple(() =>
        {
            // The decisive check: the big reaction must be throttled. A float-only accumulator would leave it at exactly
            // 1,000,000 (unclamped) because it can't see the three 0.03 terms.
            Assert.That(feedback[0], Is.LessThan(1_000_000f).And.GreaterThan(0f));
            // Secondary sanity check: A shouldn't be driven meaningfully negative by the clamp.
            Assert.That(mixture[0], Is.GreaterThanOrEqualTo(-0.1f).And.LessThanOrEqualTo(0.1f));
        });
    }

    /// <summary>
    ///     Builds a sleeping 8×8×4 chunk with Inert, Ox, and Product, and Fuel only when <paramref name="withFuel" />
    ///     is set. The reaction Fuel + Ox → 2 Product has a linear rate with no speed factors, so its rate does not
    ///     depend on how much Fuel there is.
    /// </summary>
    private static (AtmosWorld World, AtmosSimulation Simulation, AtmosChunkHandle Chunk, int RunTicks) CreateSleepingReactor(
        bool withFuel)
    {
        var inert = new GasProperties { Name = "Inert", MolarHeatCapacityAtConstantVolume = 20.786f };
        var fuel = new GasProperties { Name = "Fuel", MolarHeatCapacityAtConstantVolume = 25.31f };
        var ox = new GasProperties { Name = "Ox", MolarHeatCapacityAtConstantVolume = 21.73f };
        var product = new GasProperties { Name = "Product", MolarHeatCapacityAtConstantVolume = 30.97f };
        var burn = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 1f, [ox] = 1f },
            new Dictionary<GasProperties, float> { [product] = 2f },
            60_000f,
            100f,
            2000f,
            5f,
            5f,
            false,
            false,
            new HashSet<LinearGasReaction.LinearSpeedFactor>());

        var config = new AtmosConfig
        {
            GasRegistry = [inert, fuel, ox, product],
            SolverConfigurations = [new GasReactionConfig([burn]), new GasTransportConfig { SleepDelay = 1e6f }]
        };

        var world = new AtmosWorld(config);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.GasReactions);

        int runTicks = world.Solvers.Steps.Single(step => step.Name == NumosStages.GasReactions).Interval;
        AtmosSimulation simulation = world.CreateSimulation(8, 8, 4);
        AtmosChunkHandle chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        var random = new Random(3);
        for (ushort voxel = 0; voxel < 256; voxel++)
        {
            float temperature = 300f + 40f * random.NextSingle();
            simulation.AddGasToVoxel(chunk, voxel, 0, 30f + random.NextSingle(), temperature);
            simulation.AddGasToVoxel(chunk, voxel, 2, 3f + random.NextSingle(), temperature);
            if (withFuel)
                simulation.AddGasToVoxel(chunk, voxel, 1, 3f + random.NextSingle(), temperature);
            else
                simulation.AddGasToVoxel(chunk, voxel, 3, 2f, temperature);
        }

        simulation.SleepChunk(chunk);
        return (world, simulation, chunk, runTicks);
    }

    /// <summary>
    ///     With no Fuel, the limiter scales the reaction to zero, so the moles do not change and no heat is released.
    ///     The sleeping chunk must keep its temperature, pressure, and revision. This guards against the write-back
    ///     that recomputed every reacted voxel's temperature as <c>E / C</c>. That write-back drifted the temperature
    ///     of a sleeping chunk by rounding on every run and left its pressure stale.
    /// </summary>
    [Test]
    public void SpentMixtureInSleepingChunk_IsNotRewritten()
    {
        var (world, simulation, chunk, runTicks) = CreateSleepingReactor(withFuel: false);
        using (world)
        {
            ChunkReadback before = ChunkReadback.Read(simulation, chunk);
            float[] temperatures = before.Temperature;
            float[] pressures = before.TotalPressure;

            // The first run creates the chunk's ReactionIgnition storage, which advances the revision once per field.
            // The revision is compared from the second run on.
            for (int tick = 0; tick < runTicks; tick++)
                world.Tick();

            AtmosChunkVersion version = ChunkReadback.Read(simulation, chunk).Version;
            for (int tick = 0; tick < 3 * runTicks; tick++)
                world.Tick();

            ChunkReadback after = ChunkReadback.Read(simulation, chunk);
            bool awake = after.IsAwake;
            AtmosChunkVersion versionAfter = after.Version;
            float[] temperaturesAfter = after.Temperature;
            float[] pressuresAfter = after.TotalPressure;
            Assert.Multiple(() =>
            {
                Assert.That(awake, Is.False);
                Assert.That(versionAfter, Is.EqualTo(version));
                Assert.That(temperaturesAfter, Is.EqualTo(temperatures).AsCollection);
                Assert.That(pressuresAfter, Is.EqualTo(pressures).AsCollection);
            });
        }
    }

    /// <summary>
    ///     A sleeping chunk whose reactions change its gas wakes after the run, and its caches match its new moles and
    ///     temperature.
    /// </summary>
    [Test]
    public void ReactingSleepingChunk_WakesWithCurrentCaches()
    {
        var (world, simulation, chunk, runTicks) = CreateSleepingReactor(withFuel: true);
        using (world)
        {
            for (int tick = 0; tick < runTicks; tick++)
                world.Tick();

            ChunkReadback view = ChunkReadback.Read(simulation, chunk);
            Assert.That(view.IsAwake, Is.True);

            float[] pressures = view.TotalPressure;
            float[] heatCapacities = view.TotalHeatCapacity;
            (float[] refreshedPressures, float[] refreshedHeatCapacities) = view.ExpectedCaches(world.Config);
            Assert.Multiple(() =>
            {
                Assert.That(refreshedPressures, Is.EqualTo(pressures).AsCollection);
                Assert.That(refreshedHeatCapacities, Is.EqualTo(heatCapacities).AsCollection);
            });
        }
    }

    /// <summary>
    ///     The reactions in a closed chunk change its energy <c>Σ C·T</c> by exactly the heat that they release,
    ///     <c>Σ EnergyBalance · count</c>. A + B → C changes both the mole count and the heat capacity, so the
    ///     write-back must account for the heat capacity that the reacted gas takes away.
    /// </summary>
    [Test]
    public void ClosedChunk_EnergyChangesByReactionHeat()
    {
        var a = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 20f };
        var b = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 30f };
        var c = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 45f };
        const float energyBalance = 40_000f;
        var combine = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [a] = 1f, [b] = 1f },
            new Dictionary<GasProperties, float> { [c] = 1f },
            energyBalance,
            0.05f,
            0f,
            new Dictionary<GasProperties, float> { [a] = 1f, [b] = 1f });

        var config = new AtmosConfig
        {
            GasRegistry = [a, b, c],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [combine])]
        };

        var solver = new ReactionSolver();
        using var harness = new SingleChunkHarness(config, 4, 4, 4);
        var random = new Random(7);
        for (ushort voxel = 0; voxel < 64; voxel++)
        {
            float temperature = 280f + 60f * random.NextSingle();
            harness.Simulation.AddGasToVoxel(harness.Chunk, voxel, 0, 20f + 10f * random.NextSingle(), temperature);
            harness.Simulation.AddGasToVoxel(harness.Chunk, voxel, 1, 20f + 10f * random.NextSingle(), temperature);
        }

        double energyBefore = Energy(harness.Capture());
        double heat = 0d;
        for (int run = 0; run < 4; run++)
        {
            float[] count = [0f];
            harness.Run((context, chunk) => solver.ProcessChunk(chunk, ReactionTables.Create(context.Config), 0.05f, count));
            heat += (double)energyBalance * count[0];
        }

        double energyAfter = Energy(harness.Capture());
        Assert.Multiple(() =>
        {
            // A small heat would pass whatever the write-back does with it.
            Assert.That(heat, Is.GreaterThan(0.1 * energyBefore));
            Assert.That(energyAfter - energyBefore, Is.EqualTo(heat).Within(1e-6 * energyBefore));
        });

        static double Energy(ChunkState state)
        {
            double energy = 0d;
            for (int voxel = 0; voxel < state.Temperature.Length; voxel++)
                energy += (double)state.HeatCapacity[voxel] * state.Temperature[voxel];

            return energy;
        }
    }

    /// <summary>
    ///     A reaction heat that overflows float reaches the commit as an infinite energy. The voxel must keep its
    ///     temperature, and the commit counts the repair. This guards against the write-back that stored the infinite
    ///     temperature. Checked mode would throw for the infinite energy, so the test turns it off.
    /// </summary>
    [Test]
    public void OverflowingReactionHeat_KeepsTheTemperature()
    {
        var a = new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 20f };
        var b = new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 30f };
        var c = new GasProperties { Name = "C", MolarHeatCapacityAtConstantVolume = 45f };
        var combine = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [a] = 1f, [b] = 1f },
            new Dictionary<GasProperties, float> { [c] = 1f },
            float.MaxValue,
            0.5f,
            0f,
            new Dictionary<GasProperties, float> { [a] = 1f, [b] = 1f });

        var config = new AtmosConfig
        {
            GasRegistry = [a, b, c],
            SolverConfigurations = [new GasReactionConfig(standardReactions: [combine])]
        };

        var solver = new ReactionSolver();
        using var harness = new SingleChunkHarness(config, 4, 4, 4);
        for (ushort voxel = 0; voxel < 64; voxel++)
        {
            harness.Simulation.AddGasToVoxel(harness.Chunk, voxel, 0, 20f, 300f);
            harness.Simulation.AddGasToVoxel(harness.Chunk, voxel, 1, 20f, 300f);
        }

        harness.World.Solvers.CheckedCommits = false;
        float[] count = [0f];
        harness.Run((context, chunk) => solver.ProcessChunk(chunk, ReactionTables.Create(context.Config), 0.05f, count));
        AtmosCommitDiagnostics commits = harness.World.Solvers.GetCommitDiagnostics("tests/single-chunk-harness");
        ChunkState after = harness.Capture();

        Assert.Multiple(() =>
        {
            // Each voxel reacts more than one mole, so its heat is above float.MaxValue.
            Assert.That(count[0], Is.GreaterThan(64f));
            Assert.That(commits.Repairs.NonFiniteEnergy, Is.EqualTo(64));
            for (int voxel = 0; voxel < 64; voxel++)
                Assert.That(after.Temperature[voxel], Is.EqualTo(300f), $"voxel {voxel}");
        });
    }

    /// <summary>
    ///     Builds the gas and temperatures of a unit injection: each addition blends the voxel temperature with a molar
    ///     heat capacity of 1. The scenarios below were written against those values, and the pinned baseline depends
    ///     on the blended temperatures they give. <see cref="Seed" /> then writes the result into the chunk.
    /// </summary>
    private sealed class UnitInjections(int voxelCount, int gasCount)
    {
        private readonly float[] _heatCapacity = new float[voxelCount];
        private readonly float[,] _moles = new float[voxelCount, gasCount];
        private readonly float[] _temperature = new float[voxelCount];

        internal void Add(int voxel, int gasId, float moles, float temperature)
        {
            _moles[voxel, gasId] += moles;
            float currentHeatCapacity = _heatCapacity[voxel];
            float incomingHeatCapacity = moles * 1f;
            float newHeatCapacity = currentHeatCapacity + incomingHeatCapacity;
            float currentTemperature = _temperature[voxel];
            _temperature[voxel] = currentHeatCapacity > 0f && newHeatCapacity > 0f
                ? currentTemperature == temperature
                    ? currentTemperature
                    : currentTemperature + (temperature - currentTemperature) * incomingHeatCapacity / newHeatCapacity
                : temperature;

            _heatCapacity[voxel] = newHeatCapacity;
        }

        /// <summary>
        ///     Gives voxels 0 to 63 room IDs 0 to 63, then writes every gas in ID order and each injected voxel's
        ///     temperature. The other voxels keep the temperature they have.
        /// </summary>
        internal void Seed(SingleChunkHarness harness)
        {
            for (ushort voxel = 0; voxel < 64; voxel++)
                harness.Simulation.SetVoxelClassification(harness.Chunk, voxel, new VoxelClassification(voxel));

            float[] stored = harness.Capture().Temperature;
            harness.Seed(
                Enumerable.Range(0, gasCount).ToArray(),
                (voxel, gas) => voxel < voxelCount ? _moles[voxel, gas] : 0f,
                voxel => voxel < voxelCount && _heatCapacity[voxel] > 0f ? _temperature[voxel] : stored[voxel]);
        }
    }
}
