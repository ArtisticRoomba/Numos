using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     Species rows are per chunk: a chunk only ever grows channels for gases that actually reach it, however many
///     gases the registry or the rest of the world carries.
/// </summary>
[TestFixture]
public sealed class EulerSpeciesRowTests
{
    private const int RegisteredGases = 8;
    private const int LeftGas = 2;
    private const int RightGas = 5;
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;

    [Test]
    public void WorkspaceMerge_KeepsRowsAndPropertiesInGasIdOrder()
    {
        const int highGasId = 103;
        const int direction = 0;
        var config = CreateConfig();
        config.DefaultMolarHeatCapacityAtConstantVolume += 3f;
        using var world = new EulerTestWorld(config, new Int3(2, 1, 1));
        var left = world.AddChunk(default);
        var right = world.AddChunk(Int3.PosX);
        world.AddChannels(left, 6, 4, 2);
        world.AddChannels(right, highGasId, 5, 4, 1);

        world.Run(context =>
        {
            TransportConfig tickConfig = context.TickConfig;
            TransportChunk leftChunk = EulerTestWorld.Chunk(context, left.Position);
            var target = new EulerChunkWorkspace();
            target.Bind(leftChunk, tickConfig);
            var neighbor = new EulerChunkWorkspace();
            neighbor.Bind(EulerTestWorld.Chunk(context, right.Position), tickConfig);
            AssertWorkspaceGases(target, tickConfig, 2, 4, 6);
            AssertWorkspaceGases(neighbor, tickConfig, 1, 4, 5, highGasId);

            float[] existingRead = target.Read.Species[4]!;
            float[] existingWrite = target.Write.Species[4]!;
            existingRead[0] = 1f;
            existingWrite[0] = 2f;
            target.AddGasesOf(neighbor, direction, tickConfig);
            AssertWorkspaceGases(target, tickConfig, 1, 2, 4, 5, 6, highGasId);
            Assert.That(target.Read.Species[4], Is.SameAs(existingRead));
            Assert.That(target.Write.Species[4], Is.SameAs(existingWrite));
            Assert.That(existingRead[0], Is.EqualTo(1f));
            Assert.That(existingWrite[0], Is.EqualTo(2f));
            Assert.That(target.Read.Species[3], Is.Null);
            Assert.That(target.Write.Species[3], Is.Null);
            Assert.That(target.MergedNeighborGasCount[direction], Is.EqualTo(neighbor.GasCount));

            float[] newRow = target.Read.Species[highGasId]!;
            newRow[0] = 3f;
            target.AddGasesOf(neighbor, direction, tickConfig);
            Assert.That(target.GasCount, Is.EqualTo(6));
            Assert.That(target.Read.Species[highGasId], Is.SameAs(newRow));
            Assert.That(newRow[0], Is.EqualTo(3f));

            neighbor.MergeSortedGasIds([4, 7], tickConfig);
            target.AddGasesOf(neighbor, direction, tickConfig);
            AssertWorkspaceGases(target, tickConfig, 1, 2, 4, 5, 6, 7, highGasId);
            Assert.That(target.MergedNeighborGasCount[direction], Is.EqualTo(neighbor.GasCount));
            Assert.That(target.Read.Species[7], Is.All.Zero);
            Assert.That(target.Write.Species[7], Is.All.Zero);
        });
    }

    [Test]
    public void EmptyWorkspace_CanMergeInEitherDirection()
    {
        using var world = new EulerTestWorld(CreateConfig(), new Int3(2, 1, 1));
        var left = world.AddChunk(default);
        var right = world.AddChunk(Int3.PosX);
        world.AddChannels(right, 5, 1);

        world.Run(context =>
        {
            TransportConfig tickConfig = context.TickConfig;
            var empty = new EulerChunkWorkspace();
            empty.Bind(EulerTestWorld.Chunk(context, left.Position), tickConfig);
            var neighbor = new EulerChunkWorkspace();
            neighbor.Bind(EulerTestWorld.Chunk(context, right.Position), tickConfig);
            empty.MergeSortedGasIds([], tickConfig);
            AssertWorkspaceGases(empty, tickConfig);

            neighbor.AddGasesOf(empty, 0, tickConfig);
            AssertWorkspaceGases(neighbor, tickConfig, 1, 5);
            empty.AddGasesOf(neighbor, 1, tickConfig);
            AssertWorkspaceGases(empty, tickConfig, 1, 5);
        });
    }

    [Test]
    public void Bind_SortsChannelsAndClearsPooledRows()
    {
        const int highGasId = 103;
        using var world = new EulerTestWorld(CreateConfig(), new Int3(2, 1, 1));
        var left = world.AddChunk(default);
        world.AddChannels(left, 6, 4, 2);

        world.Run(context =>
        {
            TransportConfig tickConfig = context.TickConfig;
            TransportChunk leftChunk = EulerTestWorld.Chunk(context, left.Position);
            var target = new EulerChunkWorkspace();
            target.Bind(leftChunk, tickConfig);
            AtmosSolverChunk view = leftChunk.Solver;
            Span<int> order = stackalloc int[3];
            EulerChunkWorkspace.GetGasOrder(in view, order);
            Assert.That(order.ToArray(), Is.EqualTo(new[] { 2, 1, 0 }));

            var neighbor = new EulerChunkWorkspace();
            neighbor.Bind(leftChunk, tickConfig);
            neighbor.MergeSortedGasIds([1, highGasId], tickConfig);
            target.AddGasesOf(neighbor, 0, tickConfig);
            AssertWorkspaceGases(target, tickConfig, 1, 2, 4, 6, highGasId);
            foreach (EulerChunkState buffer in new[] { target.Read, target.Write })
            {
                foreach (int gasId in target.GasIds.AsSpan(0, target.GasCount))
                    Array.Fill(buffer.Species[gasId]!, 1f);
            }

            target.Bind(leftChunk, tickConfig);
            AssertWorkspaceGases(target, tickConfig, 2, 4, 6);
            Assert.That(target.MergedNeighborGasCount, Is.All.EqualTo(-1));
            Assert.That(target.Read.Species[highGasId], Is.Null);
            Assert.That(target.Write.Species[highGasId], Is.Null);
            foreach (int gasId in new[] { 2, 4, 6 })
            {
                Assert.That(target.Read.Species[gasId], Is.All.Zero);
                Assert.That(target.Write.Species[gasId], Is.All.Zero);
            }
        });
    }

    private static void AssertWorkspaceGases(EulerChunkWorkspace workspace, TransportConfig config, params int[] gasIds)
    {
        Assert.That(workspace.GasIds.AsSpan(0, workspace.GasCount).ToArray(), Is.EqualTo(gasIds));
        Assert.That(workspace.GasCount, Is.EqualTo(gasIds.Length));
        for (int position = 0; position < gasIds.Length; position++)
        {
            int gasId = gasIds[position];
            Assert.That(workspace.MolarMass[position], Is.EqualTo(config.GetMolarMass(gasId)));
            Assert.That(workspace.HeatCapacity[position], Is.EqualTo(config.GetMolarHeatCapacityAtConstantVolume(gasId)));
            int rowLength = workspace.Chunk.VoxelCount + EulerChunkWorkspace.RowPadding;
            Assert.That(workspace.Read.Species[gasId], Has.Length.EqualTo(rowLength));
            Assert.That(workspace.Write.Species[gasId], Has.Length.EqualTo(rowLength));
        }
    }

    [Test]
    public void NeighboursHoldingDifferentGases_OnlyGrowChannelsForWhatCrosses()
    {
        const int size = 4;
        var config = CreateConfig();
        var simulation = new AtmosSimulation(config, size, size, size, tickRate: SimTestHelpers.PinnedTickRate);
        using var _ = simulation;
        simulation.World.Solvers.ResetToLayout(NumosLayouts.Euler);
        var left = SimTestHelpers.CreateOpenChunk(simulation, default);
        var right = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        // A third chunk the left one never touches: its gas must not leak into anyone's channel list.
        var bystander = SimTestHelpers.CreateOpenChunk(simulation, 3 * Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        Fill(simulation, left, size, $"Gas{LeftGas}", moles);
        Fill(simulation, right, size, $"Gas{RightGas}", moles);
        Fill(simulation, bystander, size, "Gas7", moles);
        double initialLeftGas = TotalMoles(simulation, LeftGas, left, right);
        double initialRightGas = TotalMoles(simulation, RightGas, left, right);

        for (int tick = 0; tick < 10; tick++)
            simulation.Tick();

        var leftSnapshot = simulation.GetChunkSnapshot(left);
        var rightSnapshot = simulation.GetChunkSnapshot(right);
        var bystanderSnapshot = simulation.GetChunkSnapshot(bystander);
        TestContext.Out.WriteLine(
            $"left channels: {string.Join(",", leftSnapshot.Gases.Select(gas => gas.GasId))}; " +
            $"right channels: {string.Join(",", rightSnapshot.Gases.Select(gas => gas.GasId))}; " +
            $"bystander channels: {string.Join(",", bystanderSnapshot.Gases.Select(gas => gas.GasId))}");

        Assert.Multiple(() =>
        {
            // Channels are listed in creation order, so only the set is pinned.
            Assert.That(leftSnapshot.Gases.Select(gas => gas.GasId), Is.EquivalentTo(new[] { LeftGas, RightGas }));
            Assert.That(rightSnapshot.Gases.Select(gas => gas.GasId), Is.EquivalentTo(new[] { LeftGas, RightGas }));
            Assert.That(bystanderSnapshot.Gases.Select(gas => gas.GasId), Is.EquivalentTo(new[] { 7 }));
            foreach (var snapshot in new[] { leftSnapshot, rightSnapshot, bystanderSnapshot })
            {
                foreach (var gas in snapshot.Gases)
                {
                    Assert.That(gas.Moles.Max(), Is.GreaterThan(0f), $"channel {gas.GasId} holds nothing");
                }
            }

            Assert.That(TotalMoles(simulation, LeftGas, left, right), Is.EqualTo(initialLeftGas).Within(1e-4).Percent);
            Assert.That(TotalMoles(simulation, RightGas, left, right), Is.EqualTo(initialRightGas).Within(1e-4).Percent);
        });
    }

    [Test]
    public void GasIdBeyondTheRegistry_IsCarriedAcrossChunkFaces()
    {
        const int width = 4;
        const int strayGasId = 5;
        const float strayMoles = 0.5f;
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, width, 1, 1, out var first);
        var second = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        var third = SimTestHelpers.CreateOpenChunk(simulation, 2 * Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        foreach (var chunk in new[] { first, second, third })
        {
            for (int x = 0; x < width; x++)
                simulation.AddGasToVoxel(chunk, x, 0, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);
        }

        // A channel for an id the registry never saw, which a restored checkpoint can carry. The merge lists it in the
        // middle chunk, whose sweep then reads the first chunk's rows with it. That chunk's table only ever grew
        // to the registry size.
        AddExtraChannel(simulation, third, strayGasId, strayMoles);
        double initialStray = TotalMoles(simulation, strayGasId, first, second, third);

        Assert.That(
            () =>
            {
                for (int tick = 0; tick < 5; tick++)
                    simulation.Tick();
            },
            Throws.Nothing);

        var secondSnapshot = simulation.GetChunkSnapshot(second);
        TestContext.Out.WriteLine(
            $"stray gas: {initialStray:E6} -> {TotalMoles(simulation, strayGasId, first, second, third):E6}; " +
            $"second chunk holds {TotalMoles(simulation, strayGasId, second):E3}; {simulation.GetLastFlowDiagnostics()}");

        Assert.Multiple(() =>
        {
            Assert.That(TotalMoles(simulation, strayGasId, first, second, third), Is.EqualTo(initialStray).Within(1e-4).Percent);
            Assert.That(secondSnapshot.Gases.Select(gas => gas.GasId), Does.Contain(strayGasId), "the stray gas crossed the face");
        });
    }

    /// <summary>
    ///     Gives every air voxel of one chunk <paramref name="moles" /> of <paramref name="gasId" /> through a writer
    ///     in a stage that runs on one tick. The registry can know the id or not.
    /// </summary>
    private static void AddExtraChannel(AtmosSimulation simulation, AtmosChunkHandle target, int gasId, float moles)
    {
        bool added = false;
        simulation.World.Solvers.Register(
            "tests/extra-channel",
            context =>
            {
                if (added || !context.Chunks(simulation).TryGet(target, out var chunk))
                    return;

                added = true;
                var writer = chunk.BeginWrite([gasId]);
                int count = chunk.ActiveAirIndices.Length;
                int columns = chunk.ColumnCount;
                float[] deltas = new float[count * columns];
                int column = chunk.ColumnOf(gasId);
                for (int position = 0; position < count; position++)
                    deltas[position * columns + column] = moles;

                writer.Apply(0, count, GasRows.Interleaved(deltas, columns, GasKey.Column), new double[count]);
                writer.Complete();
            });

        simulation.Tick();
        Assert.That(added, Is.True);
    }

    /// <summary>
    ///     The Euler test configuration with eight diffusing gases instead of two.
    /// </summary>
    private static AtmosConfig CreateConfig()
    {
        var config = new AtmosConfig
        {
            DefaultTemperatureFallback = AtmosPhysicalConstants.RoomTemperature,
            DefaultMolarHeatCapacityAtConstantVolume =
                AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            VoxelVolume = 1f,
            SolverConfigurations =
            {
                new GasTransportConfig { VacuumThreshold = 0f, SleepDelay = float.MaxValue, SleepEpsilon = 0f }
            }
        };

        for (int gasId = 0; gasId < RegisteredGases; gasId++)
        {
            config.GasRegistry.AddGas(
                new GasProperties
                {
                    Name = $"Gas{gasId}",
                    MolarMass = SimTestHelpers.EulerAirMolarMass + 0.004f * gasId,
                    MolarHeatCapacityAtConstantVolume =
                        AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume
                },
                0.02f);
        }

        config.SolverConfigurations.Add(new EulerFlowConfig { MaxSubstepsPerSecond = 0 });
        return config;
    }

    private static void Fill(AtmosSimulation simulation, AtmosChunkHandle chunk, int size, string gas, float moles)
    {
        for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, gas, moles, Temperature);
    }

    private static double TotalMoles(AtmosSimulation simulation, int gasId, params AtmosChunkHandle[] chunks)
    {
        double total = 0d;
        foreach (var chunk in chunks)
        {
            var snapshot = simulation.GetChunkSnapshot(chunk);
            for (int index = 0; index < snapshot.Temperature.Length; index++)
                total += SimTestHelpers.Moles(snapshot, gasId, index);
        }

        return total;
    }
}