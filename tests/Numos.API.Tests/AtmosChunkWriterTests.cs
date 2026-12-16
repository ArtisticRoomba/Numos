using Numos.API.Dangerous;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosChunkWriterTests
{
    private const string StageName = "tests/chunk-writer/stage";
    private const ushort GasVoxel = 3;
    private const ushort EmptyVoxel = 5;
    private const ushort SolidVoxel = 7;

    private static readonly ChunkField<float> VacuumCleared =
        ChunkField<float>.Register("tests/chunk-writer/vacuum-cleared", rollback: true, clearOnVacuum: true);

    [Test]
    public void TestWorlds_StartWithCheckedCommits()
    {
        // The shared test setup turns on the AppContext switch, so every world in the suites checks its commits.
        using var world = new AtmosWorld(new TestAtmosConfig());

        Assert.That(world.Solvers.CheckedCommits, Is.True);
    }

    [Test]
    public void Apply_StoresMolesAndRebuildsTheCaches()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk view = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = view.BeginWrite([1]);
                int count = view.ActiveAirIndices.Length;
                var deltas = new float[count * view.ColumnCount];
                var energy = new double[count];
                int position = view.ActiveAirIndices.IndexOf(GasVoxel);
                deltas[position * view.ColumnCount + view.ColumnOf(1)] = 0.5f;
                energy[position] = 1000.0;
                writer.Apply(0, count, GasRows.Interleaved(deltas, view.ColumnCount, GasKey.Column), energy);

                done = writer.Complete();
            });

        world.Tick();

        var chunk = ChunkReadback.Read(simulation, handle);
        AtmosConfigSnapshot config = world.Config;
        float moles0 = chunk.GetGasChannel(0).Moles[GasVoxel];
        float moles1 = chunk.GetGasChannel(1).Moles[GasVoxel];
        float heatCapacity = 0f;
        heatCapacity += moles0 * config.GetMolarHeatCapacityAtConstantVolume(0);
        heatCapacity += moles1 * config.GetMolarHeatCapacityAtConstantVolume(1);
        float temperature = GasPhysics.TemperatureAfterHeat(320f, heatCapacity, 1000.0, config.DefaultTemperatureFallback);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(moles1, Is.EqualTo(0.5f));
            Assert.That(chunk.TotalHeatCapacity[GasVoxel], Is.EqualTo(heatCapacity));
            Assert.That(chunk.Temperature[GasVoxel], Is.EqualTo(temperature));
            Assert.That(chunk.TotalPressure[GasVoxel], Is.EqualTo(config.CalculatePressure(moles0 + moles1, temperature)));
            Assert.That(done.Repairs, Is.EqualTo(default(AtmosCommitRepairs)));
            Assert.That(done.VoxelsWritten, Is.EqualTo(1));
            Assert.That(world.Solvers.GetCommitDiagnostics(StageName), Is.EqualTo(done));
        }
    }

    [Test]
    public void ApplyThatDrainsAVoxel_LeavesVacuumAndKeepsTheTemperature()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context => { done = ApplyAt(context.Chunks(simulation)[0], GasVoxel, -2f, 0.0); });

        world.Tick();

        var chunk = ReadInStage(world, simulation, handle);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunk.GetGasChannel(0).Moles[GasVoxel], Is.Zero);
            Assert.That(chunk.IsVacuum[GasVoxel], Is.True);
            Assert.That(chunk.TotalPressure[GasVoxel], Is.Zero);
            Assert.That(chunk.Temperature[GasVoxel], Is.EqualTo(320f));
            Assert.That(done.VoxelsVacuumed, Is.EqualTo(1));
            Assert.That(done.Repairs, Is.EqualTo(default(AtmosCommitRepairs)));
        }
    }

    [Test]
    public void NegativeResultBeyondRounding_IsRepairedAndCountedWhenUnchecked()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        world.Solvers.CheckedCommits = false;
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context => done = ApplyAt(context.Chunks(simulation)[0], GasVoxel, -3f, 0.0));

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChunkReadback.Read(simulation, handle).GetGasChannel(0).Moles[GasVoxel], Is.Zero);
            Assert.That(done.Repairs.NegativeMoles, Is.EqualTo(1));
            Assert.That(done.MolesCreated, Is.EqualTo(1.0));
            Assert.That(world.Solvers.GetCommitDiagnostics(StageName).Repairs.NegativeMoles, Is.EqualTo(1));
        }
    }

    [Test]
    public void NegativeResultBesideAnotherGas_SumsTheRepairedMoles()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        world.Solvers.CheckedCommits = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk view = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = view.BeginWrite([1]);
                int count = view.ActiveAirIndices.Length;
                int columns = view.ColumnCount;
                var deltas = new float[count * columns];
                int position = view.ActiveAirIndices.IndexOf(GasVoxel);
                deltas[position * columns + view.ColumnOf(0)] = -3f;
                deltas[position * columns + view.ColumnOf(1)] = 0.5f;
                writer.Apply(0, count, GasRows.Interleaved(deltas, columns, GasKey.Column), new double[count]);
                writer.Complete();
            });

        world.Tick();

        // The repaired 0 goes into both sums, so the caches hold the other gas alone.
        var chunk = ChunkReadback.Read(simulation, handle);
        AtmosConfigSnapshot config = world.Config;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunk.GetGasChannel(0).Moles[GasVoxel], Is.Zero);
            Assert.That(chunk.TotalHeatCapacity[GasVoxel], Is.EqualTo(0.5f * config.GetMolarHeatCapacityAtConstantVolume(1)));
            Assert.That(chunk.TotalPressure[GasVoxel], Is.EqualTo(config.CalculatePressure(0.5f, 320f)));
            Assert.That(chunk.Temperature[GasVoxel], Is.EqualTo(320f));
        }
    }

    [Test]
    public void NegativeResultBeyondRounding_ThrowsWhenChecked()
    {
        using var world = CreateWorld(out var simulation, out _);
        world.Solvers.CheckedCommits = true;
        world.Solvers.Register(StageName, context => ApplyAt(context.Chunks(simulation)[0], GasVoxel, -3f, 0.0));

        Assert.That(
            () => world.Tick(),
            Throws.InvalidOperationException.With.Message.Contains(StageName)
                .And.Message.Contains($"voxel {GasVoxel}, gas 0"));
    }

    [Test]
    public void NegativeResultWithinRounding_IsCountedWhenChecked()
    {
        using var world = CreateWorld(out var simulation, out _);
        world.Solvers.CheckedCommits = true;
        AtmosCommitDiagnostics done = default;

        // 2 - 2.0000002 rounds to about -2.4e-7 mol, about 1.2e-7 of the voxel's gas. That is within 2^-19.
        world.Solvers.Register(
            StageName,
            context => done = ApplyAt(context.Chunks(simulation)[0], GasVoxel, -2.0000002f, 0.0));

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(done.Repairs.NegativeMoles, Is.EqualTo(1));
            Assert.That(done.VoxelsVacuumed, Is.EqualTo(1));
        }
    }

    [Test]
    public void HeatBelowZeroKelvin_StoresTheFallbackAndCountsTheEnergy()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        world.Solvers.CheckedCommits = false;
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                var heat = new double[chunk.VoxelCount];
                heat[GasVoxel] = -1e9;
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                writer.ApplyHeat(0, chunk.ActiveAirIndices.Length, heat);
                done = writer.Complete();
            });

        world.Tick();

        var chunk = ChunkReadback.Read(simulation, handle);
        float heatCapacity = chunk.TotalHeatCapacity[GasVoxel];
        float fallback = world.Config.DefaultTemperatureFallback;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunk.Temperature[GasVoxel], Is.EqualTo(fallback));
            Assert.That(done.Repairs.EnergyClamped, Is.EqualTo(1));
            Assert.That(
                done.EnergyCreated,
                Is.EqualTo((double)heatCapacity * fallback - ((double)heatCapacity * 320f - 1e9)).Within(1e-6).Percent);
        }
    }

    [Test]
    public void HeatIntoAVacuumVoxel_IsDroppedAndThrowsWhenChecked()
    {
        using var uncheckedWorld = CreateWorld(out var simulation, out var handle);
        uncheckedWorld.Solvers.CheckedCommits = false;
        AtmosCommitDiagnostics done = default;
        uncheckedWorld.Solvers.Register(StageName, context => done = HeatAt(context.Chunks(simulation)[0], EmptyVoxel));

        uncheckedWorld.Tick();

        using var checkedWorld = CreateWorld(out var checkedSimulation, out _);
        checkedWorld.Solvers.CheckedCommits = true;
        checkedWorld.Solvers.Register(StageName, context => HeatAt(context.Chunks(checkedSimulation)[0], EmptyVoxel));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(done.Repairs.HeatDropped, Is.EqualTo(1));
            Assert.That(ChunkReadback.Read(simulation, handle).Temperature[EmptyVoxel], Is.EqualTo(320f));
            Assert.That(() => checkedWorld.Tick(), Throws.InvalidOperationException);
        }
    }

    [Test]
    public void SetState_StoresTheRowsAndTemperatureFromInternalEnergy()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = chunk.BeginWrite([1]);
                var rows = new float[]?[2];
                rows[0] = new float[chunk.VoxelCount];
                rows[1] = new float[chunk.VoxelCount];
                rows[0]![GasVoxel] = 1.5f;
                rows[1]![GasVoxel] = 0.25f;
                var energy = new double[chunk.VoxelCount];
                energy[GasVoxel] = 12_000.0;
                writer.SetState(0, chunk.ActiveAirIndices.Length, GasRows.Columns(rows, GasKey.GasId), energy);
                done = writer.Complete();
            });

        world.Tick();

        var chunk = ReadInStage(world, simulation, handle);
        AtmosConfigSnapshot config = world.Config;
        float cv0 = config.GetMolarHeatCapacityAtConstantVolume(0);
        float cv1 = config.GetMolarHeatCapacityAtConstantVolume(1);
        double preciseHeatCapacity = 1.5 * cv0 + 0.25 * cv1;
        float temperature = (float)(12_000.0 / preciseHeatCapacity);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunk.GetGasChannel(1).Moles[GasVoxel], Is.EqualTo(0.25f));
            Assert.That(chunk.TotalHeatCapacity[GasVoxel], Is.EqualTo(1.5f * cv0 + 0.25f * cv1));
            Assert.That(chunk.Temperature[GasVoxel], Is.EqualTo(temperature));
            Assert.That(chunk.TotalPressure[GasVoxel], Is.EqualTo(config.CalculatePressure(1.75f, temperature)));
            // Every other air voxel got zero rows, so it is vacuum.
            Assert.That(chunk.IsVacuum[EmptyVoxel], Is.True);
            Assert.That(done.VoxelsWritten, Is.EqualTo(7));
            Assert.That(done.VoxelsVacuumed, Is.EqualTo(6));
            Assert.That(done.Repairs, Is.EqualTo(default(AtmosCommitRepairs)));
        }
    }

    [Test]
    public void SetStateWithNegativeEnergy_StoresTheFallbackAndThrowsWhenChecked()
    {
        foreach (bool isChecked in new[] { false, true })
        {
            using var world = CreateWorld(out var simulation, out var handle);
            world.Solvers.CheckedCommits = isChecked;
            AtmosCommitDiagnostics done = default;
            world.Solvers.Register(
                StageName,
                context => done = SetStateAt(context.Chunks(simulation)[0], [2f], -1.0));

            if (isChecked)
            {
                Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains(StageName));
                continue;
            }

            world.Tick();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    ChunkReadback.Read(simulation, handle).Temperature[GasVoxel],
                    Is.EqualTo(world.Config.DefaultTemperatureFallback));

                Assert.That(done.Repairs.EnergyClamped, Is.EqualTo(1));
                Assert.That(done.EnergyCreated, Is.Positive);
            }
        }
    }

    [Test]
    public void SetStateWithGasInARowWithoutChannel_ThrowsWhenChecked()
    {
        using var world = CreateWorld(out var simulation, out _);
        // Gas 1 has no channel and is not listed in BeginWrite, so the commit cannot store its row.
        world.Solvers.Register(
            StageName,
            context => SetStateAt(context.Chunks(simulation)[0], [2f, 0.5f], 10_000.0));

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains("no channel"));
    }

    [Test]
    public void SetState_RejectsAnInterleavedLayout()
    {
        using var world = CreateWorld(out var simulation, out _);
        bool threw = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk view = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = view.BeginWrite([]);
                int count = view.ActiveAirIndices.Length;
                try
                {
                    writer.SetState(0, count, GasRows.Interleaved(new float[count], 1, GasKey.Column), new double[8]);
                }
                catch (ArgumentException)
                {
                    threw = true;
                }

                writer.Complete();
            });

        world.Tick();

        Assert.That(threw, Is.True);
    }

    [Test]
    public void Writer_ThrowsAfterCompleteAndOnASecondOpen()
    {
        using var world = CreateWorld(out var simulation, out _);
        var failures = new List<string>();
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                AtmosChunkWriter copy = writer;
                if (!ThrowsInvalidOperation(() => chunk.BeginWrite([])))
                    failures.Add("a second open did not throw");

                writer.Complete();
                if (!ThrowsInvalidOperation(() => copy.ClearToVacuum(GasVoxel)))
                    failures.Add("a copy worked after Complete");

                if (!ThrowsInvalidOperation(() => writer.Complete()))
                    failures.Add("a second Complete did not throw");

                if (!ThrowsInvalidOperation(() => default(AtmosChunkWriter).ClearToVacuum(GasVoxel)))
                    failures.Add("the default writer worked");

                chunk.BeginWrite([]).Complete();
            });

        world.Tick();

        Assert.That(failures, Is.Empty);
    }

    [Test]
    public void StageThatLeavesAWriterOpen_Throws()
    {
        using var world = CreateWorld(out var simulation, out _);
        world.Solvers.Register(StageName, context => context.Chunks(simulation)[0].BeginWrite([]));

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains(StageName));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CompleteOnASleepingChunk_WakesIt(bool onWorker)
    {
        using var world = CreateWorld(out var simulation, out var handle);
        simulation.SleepChunk(handle);
        bool awakeInStage = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                if (onWorker)
                {
                    var worker = new Thread(() => ApplyAt(chunk, GasVoxel, 0.5f, 0.0));
                    worker.Start();
                    worker.Join();
                }
                else
                {
                    ApplyAt(chunk, GasVoxel, 0.5f, 0.0);
                }

                awakeInStage = chunk.IsAwake;
            });

        world.Tick();

        // The wake waits for the end of the stage on every thread.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(awakeInStage, Is.False);
            Assert.That(ChunkReadback.Read(simulation, handle).IsAwake, Is.True);
        }
    }

    [TestCase(false, 1e-9)]
    [TestCase(false, 100.0)]
    [TestCase(true, 100.0)]
    public void HeatIntoASleepingChunk_KeepsItAsleepWithCurrentCaches(bool onWorker, double joules)
    {
        // 100 J changes the temperature of the 2 mol voxel at 320 K, and 1e-9 J moves it by less than one float step.
        // Neither wakes the chunk. A wake on heat let two face-adjacent chunks with a temperature difference keep
        // waking each other. As a result, a 3×3×3 block after a blast never fell asleep.
        using var world = CreateWorld(out var simulation, out var handle);
        simulation.SleepChunk(handle);
        AtmosCommitDiagnostics done = default;
        float temperatureBefore = 0f;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                temperatureBefore = chunk.Temperature[GasVoxel];
                if (onWorker)
                {
                    var worker = new Thread(() => done = HeatAt(chunk, GasVoxel, joules));
                    worker.Start();
                    worker.Join();
                }
                else
                {
                    done = HeatAt(chunk, GasVoxel, joules);
                }
            });

        AtmosChunkVersion versionBefore = ChunkReadback.Read(simulation, handle).Version;
        world.Tick();

        var view = ChunkReadback.Read(simulation, handle);
        float moles = 0f;
        for (int channel = 0; channel < view.ActiveGasCount; channel++)
            moles += view.GetGasChannel(channel).Moles[GasVoxel];

        float temperature = view.Temperature[GasVoxel];
        using (Assert.EnterMultipleScope())
        {
            if (joules >= 1.0)
                Assert.That(temperature, Is.GreaterThan(temperatureBefore));
            else
                Assert.That(temperature, Is.EqualTo(temperatureBefore));

            Assert.That(view.TotalPressure[GasVoxel], Is.EqualTo(world.Config.CalculatePressure(moles, temperature)));
            Assert.That(done.VoxelsWritten, Is.EqualTo(1));
            Assert.That(view.IsAwake, Is.False);
            Assert.That(view.Version, Is.Not.EqualTo(versionBefore));
        }
    }

    [Test]
    public void ClearToVacuum_EmptiesTheVoxelAndLeavesASleepingChunkAsleep()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        simulation.SleepChunk(handle);
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                chunk.Get(VacuumCleared).AsSpan().Fill(4f);
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                writer.ClearToVacuum(GasVoxel);
                done = writer.Complete();
            });

        AtmosChunkVersion versionBefore = ChunkReadback.Read(simulation, handle).Version;
        world.Tick();

        var view = ReadInStage(world, simulation, handle);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.GetGasChannel(0).Moles[GasVoxel], Is.Zero);
            Assert.That(view.TotalHeatCapacity[GasVoxel], Is.Zero);
            Assert.That(view.TotalPressure[GasVoxel], Is.Zero);
            Assert.That(view.IsVacuum[GasVoxel], Is.True);
            Assert.That(view.Temperature[GasVoxel], Is.EqualTo(320f));
            Assert.That(simulation.Dangerous().GetChunkField(handle, VacuumCleared)[GasVoxel], Is.Zero);
            Assert.That(simulation.Dangerous().GetChunkField(handle, VacuumCleared)[EmptyVoxel], Is.EqualTo(4f));
            Assert.That(done.VoxelsWritten, Is.EqualTo(1));
            Assert.That(done.VoxelsVacuumed, Is.EqualTo(1));
            Assert.That(view.IsAwake, Is.False);
            Assert.That(view.Version, Is.Not.EqualTo(versionBefore));
        }
    }

    [Test]
    public void ClearToVacuum_RejectsAVoxelOutsideTheChunk()
    {
        using var world = CreateWorld(out var simulation, out _);
        bool threw = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk view = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = view.BeginWrite([]);
                threw = ThrowsOf<ArgumentOutOfRangeException>(() => writer.ClearToVacuum(8));
                writer.Complete();
            });

        world.Tick();

        Assert.That(threw, Is.True);
    }

    /// <summary>
    ///     A writer completed on a worker queues the wake of its sleeping chunk. The chunk stays asleep after the
    ///     <see cref="AtmosParallel.Run{TAction}" /> phase, as after a serial loop, and
    ///     <see cref="AtmosWorldSolverContext.RunQueuedWakes" /> wakes it. The bug: the end of the phase ran the queue,
    ///     so a phase and a serial loop left different chunks awake.
    /// </summary>
    [Test]
    public void AWakeQueuedInAPhase_WaitsForRunQueuedWakes()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        simulation.SleepChunk(handle);
        bool awakeInsideThePhase = true;
        bool awakeAfterThePhase = true;
        bool awakeAfterTheRun = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                AtmosParallel.Run(
                    1,
                    new RunBody(_ =>
                    {
                        var worker = new Thread(() => ApplyAt(chunk, GasVoxel, 0.5f, 0.0));
                        worker.Start();
                        worker.Join();
                        awakeInsideThePhase = chunk.IsAwake;
                    }));

                awakeAfterThePhase = chunk.IsAwake;
                context.RunQueuedWakes();
                awakeAfterTheRun = chunk.IsAwake;
            });

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(awakeInsideThePhase, Is.False);
            Assert.That(awakeAfterThePhase, Is.False);
            Assert.That(awakeAfterTheRun, Is.True);
        }
    }

    [Test]
    public void React_KeepsTheEnergyAndHeatOfAClosedSystem()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context => done = ReactAt(context.Chunks(simulation)[0], [1], GasVoxel, [-1f, 0.5f], 5000.0));

        world.Tick();

        // C_new·T_new = C_old·T + Q, which relative to T is ΔE′ = Q − Σ Δn·Cv·T, summed in channel order.
        var chunk = ChunkReadback.Read(simulation, handle);
        AtmosConfigSnapshot config = world.Config;
        float cv0 = config.GetMolarHeatCapacityAtConstantVolume(0);
        float cv1 = config.GetMolarHeatCapacityAtConstantVolume(1);
        double heat = 5000.0;
        heat -= (double)-1f * cv0 * 320f;
        heat -= (double)0.5f * cv1 * 320f;
        float heatCapacity = GasPhysics.AddHeatCapacity(GasPhysics.AddHeatCapacity(0f, 1f, cv0), 0.5f, cv1);
        float temperature = GasPhysics.TemperatureAfterHeat(320f, heatCapacity, heat, config.DefaultTemperatureFallback);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunk.GetGasChannel(0).Moles[GasVoxel], Is.EqualTo(1f));
            Assert.That(chunk.GetGasChannel(1).Moles[GasVoxel], Is.EqualTo(0.5f));
            Assert.That(chunk.TotalHeatCapacity[GasVoxel], Is.EqualTo(heatCapacity));
            Assert.That(chunk.Temperature[GasVoxel], Is.EqualTo(temperature));
            Assert.That(chunk.TotalPressure[GasVoxel], Is.EqualTo(config.CalculatePressure(1.5f, temperature)));
            Assert.That(done.VoxelsWritten, Is.EqualTo(1));
            Assert.That(done.Repairs, Is.EqualTo(default(AtmosCommitRepairs)));
        }
    }

    [Test]
    public void React_SnapsATinyResidueAndCountsIt()
    {
        using var world = CreateWorld(out var simulation, out var handle);
        simulation.AddGasToVoxel(handle, GasVoxel, 1, 1e-6f, 320f);
        float delta = -1e-6f + 5e-11f;
        float residue = 1e-6f + delta;
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context => done = ReactAt(context.Chunks(simulation)[0], [], GasVoxel, [0f, delta], 0.0));

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(residue, Is.GreaterThan(0f).And.LessThan(1e-10f));
            Assert.That(ChunkReadback.Read(simulation, handle).GetGasChannel(1).Moles[GasVoxel], Is.Zero);
            Assert.That(done.Repairs.TinyMolesSnapped, Is.EqualTo(1));
            Assert.That(done.MolesSnapped, Is.EqualTo((double)residue));
        }
    }

    [Test]
    public void ReactThatConsumesMoreThanTheVoxelHolds_ThrowsWhenCheckedAndCountsWhenNot()
    {
        using var world = CreateWorld(out var simulation, out _);
        world.Solvers.Register(
            StageName,
            context => ReactAt(context.Chunks(simulation)[0], [], GasVoxel, [-3f], 0.0));

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains("n + Δn"));

        using var uncheckedWorld = CreateWorld(out var uncheckedSimulation, out var uncheckedHandle);
        uncheckedWorld.Solvers.CheckedCommits = false;
        AtmosCommitDiagnostics done = default;
        uncheckedWorld.Solvers.Register(
            StageName,
            context => done = ReactAt(context.Chunks(uncheckedSimulation)[0], [], GasVoxel, [-3f], 0.0));

        uncheckedWorld.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadInStage(uncheckedWorld, uncheckedSimulation, uncheckedHandle).IsVacuum[GasVoxel], Is.True);
            Assert.That(done.Repairs.NegativeMoles, Is.EqualTo(1));
            Assert.That(done.MolesCreated, Is.EqualTo(1.0));
            Assert.That(done.VoxelsVacuumed, Is.EqualTo(1));
        }
    }

    [Test]
    public void ReactWithGasInAKeyWithoutChannel_ThrowsWhenChecked()
    {
        using var world = CreateWorld(out var simulation, out _);
        world.Solvers.Register(
            StageName,
            context => ReactAt(context.Chunks(simulation)[0], [], GasVoxel, [0f, 0.5f], 0.0));

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains("no channel"));
    }

    [Test]
    public void Apply_RejectsALayoutKeyedByGasId()
    {
        using var world = CreateWorld(out var simulation, out _);
        bool threw = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk view = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = view.BeginWrite([]);
                int count = view.ActiveAirIndices.Length;
                threw = ThrowsOf<ArgumentException>(() => writer.Apply(
                    0,
                    count,
                    GasRows.Interleaved(new float[count], 1, GasKey.GasId),
                    new double[count]));

                writer.Complete();
            });

        world.Tick();

        Assert.That(threw, Is.True);
    }

    [Test]
    public void PageReact_UsesTheCellsOwnVolume()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var mixture = world.CreateGasMixture(3f, 300f);
        mixture.AddGas(0, 1f, 300f);
        world.Solvers.Register(
            StageName,
            context => ReactAt(context.GasMixtures[0], [1], 0, [-0.5f, 0.25f], 0.0));

        world.Tick();

        AtmosConfigSnapshot config = world.Config;
        float cv0 = config.GetMolarHeatCapacityAtConstantVolume(0);
        float cv1 = config.GetMolarHeatCapacityAtConstantVolume(1);
        double heat = 0.0;
        heat -= (double)-0.5f * cv0 * 300f;
        heat -= (double)0.25f * cv1 * 300f;
        float heatCapacity = GasPhysics.AddHeatCapacity(GasPhysics.AddHeatCapacity(0f, 0.5f, cv0), 0.25f, cv1);
        float temperature = GasPhysics.TemperatureAfterHeat(300f, heatCapacity, heat, config.DefaultTemperatureFallback);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mixture.GetMoles(1), Is.EqualTo(0.25f));
            Assert.That(mixture.Temperature, Is.EqualTo(temperature));
            Assert.That(
                mixture.Pressure,
                Is.EqualTo(config.CalculatePressure(0.75f, temperature, AtmosPhysicalConstants.MolarGasConstant / 3f)));
        }
    }

    [Test]
    public void PageApply_UsesEachCellsOwnVolume()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var small = world.CreateGasMixture(2f, 300f);
        using var large = world.CreateGasMixture(7f, 300f);
        small.AddGas(0, 1f, 300f);
        large.AddGas(0, 1f, 300f);
        AtmosCommitDiagnostics done = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverGasMixturePage view = context.GasMixtures[0];
                AtmosChunkWriter writer = view.BeginWrite([]);
                int count = view.ActiveAirIndices.Length;
                var deltas = new float[count * view.ColumnCount];
                var energy = new double[count];
                foreach (ushort cell in (ReadOnlySpan<ushort>)[0, 1])
                {
                    int position = view.ActiveAirIndices.IndexOf(cell);
                    deltas[position * view.ColumnCount] = 0.5f;
                    energy[position] = 100.0;
                }

                writer.Apply(0, count, GasRows.Interleaved(deltas, view.ColumnCount, GasKey.Column), energy);
                done = writer.Complete();
            });

        world.Tick();

        AtmosConfigSnapshot config = world.Config;
        float heatCapacity = 1.5f * config.GetMolarHeatCapacityAtConstantVolume(0);
        float temperature = GasPhysics.TemperatureAfterHeat(300f, heatCapacity, 100.0, config.DefaultTemperatureFallback);
        float smallPressure = config.CalculatePressure(1.5f, temperature, AtmosPhysicalConstants.MolarGasConstant / 2f);
        float largePressure = config.CalculatePressure(1.5f, temperature, AtmosPhysicalConstants.MolarGasConstant / 7f);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(small.GetMoles(0), Is.EqualTo(1.5f));
            Assert.That(small.Temperature, Is.EqualTo(temperature));
            Assert.That(small.Pressure, Is.EqualTo(smallPressure));
            Assert.That(large.Pressure, Is.EqualTo(largePressure));
            Assert.That(done.VoxelsWritten, Is.EqualTo(2));
        }
    }

    [Test]
    public void PageWriter_SupportsOnlyApplyAndReact()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var mixture = world.CreateGasMixture(2f, 300f);
        mixture.AddGas(0, 1f, 300f);
        var failures = new List<string>();
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverGasMixturePage page = context.GasMixtures[0];
                AtmosChunkWriter writer = page.BeginWrite([]);
                var heat = new double[page.CellCount];
                if (!ThrowsOf<NotSupportedException>(() => writer.ApplyHeat(0, 1, heat)))
                    failures.Add("ApplyHeat did not throw");

                var rows = new float[]?[] { new float[page.CellCount] };
                if (!ThrowsOf<NotSupportedException>(() => writer.SetState(0, 1, GasRows.Columns(rows, GasKey.Column), heat)))
                    failures.Add("SetState did not throw");

                if (!ThrowsOf<NotSupportedException>(() => writer.ClearToVacuum(0)))
                    failures.Add("ClearToVacuum did not throw");

                writer.Complete();
            });

        world.Tick();

        Assert.That(failures, Is.Empty);
    }

    [Test]
    public void StageThatLeavesAPageWriterOpen_ThrowsAndTheNextStageCanOpenIt()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var mixture = world.CreateGasMixture(2f, 300f);
        world.Solvers.Register(StageName, context => context.GasMixtures[0].BeginWrite([]));

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains(StageName));

        // The failed stage's writer is closed, so a later stage can open the page again.
        world.Solvers.SetEnabled(StageName, false);
        bool opened = false;
        world.Solvers.Register(
            StageName + "/again",
            context =>
            {
                context.GasMixtures[0].BeginWrite([]).Complete();
                opened = true;
            });

        world.Tick();

        Assert.That(opened, Is.True);
    }

    [TestCase(0.5f, 0.25f, 1000.0, false, TestName = "VoxelApply_MatchesRangeApply(gas and heat)")]
    [TestCase(-2f, 0f, 0.0, false, TestName = "VoxelApply_MatchesRangeApply(drain to vacuum)")]
    [TestCase(-3f, 0.5f, 0.0, false, TestName = "VoxelApply_MatchesRangeApply(negative result)")]
    [TestCase(0.5f, 0f, 0.0, true, TestName = "VoxelApply_MatchesRangeApply(-0 column)")]
    [TestCase(0f, 0f, -1e9, false, TestName = "VoxelApply_MatchesRangeApply(below 0 K)")]
    [TestCase(0f, 0f, 0.0, true, TestName = "VoxelApply_MatchesRangeApply(nothing to do)")]
    public void VoxelApply_MatchesRangeApply(float delta0, float delta1, double energy, bool negativeZero)
    {
        (uint[] rangeBits, AtmosCommitDiagnostics rangeDone) =
            CommitGasVoxel(CommitMode.Range, delta0, delta1, energy, negativeZero);

        (uint[] voxelBits, AtmosCommitDiagnostics voxelDone) =
            CommitGasVoxel(CommitMode.Voxel, delta0, delta1, energy, negativeZero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(voxelBits, Is.EqualTo(rangeBits));
            Assert.That(voxelDone, Is.EqualTo(rangeDone));
        }
    }

    // The single-gas overload builds a column span with the delta in the gas's column and zero in the other columns.
    // Thus a fire stage that uses it stores the bits that a span commit stores.
    [TestCase(-2f, 0.0, false, TestName = "GasVoxelApply_MatchesSpanVoxelApply(drain to vacuum)")]
    [TestCase(-1f, 500.0, false, TestName = "GasVoxelApply_MatchesSpanVoxelApply(burn)")]
    [TestCase(0.5f, 1000.0, false, TestName = "GasVoxelApply_MatchesSpanVoxelApply(gas and heat)")]
    [TestCase(0.5f, 0.0, true, TestName = "GasVoxelApply_MatchesSpanVoxelApply(-0 column)")]
    [TestCase(0f, -1e9, false, TestName = "GasVoxelApply_MatchesSpanVoxelApply(below 0 K)")]
    public void GasVoxelApply_MatchesSpanVoxelApply(float delta0, double energy, bool negativeZero)
    {
        (uint[] spanBits, AtmosCommitDiagnostics spanDone) =
            CommitGasVoxel(CommitMode.Voxel, delta0, 0f, energy, negativeZero);

        (uint[] gasBits, AtmosCommitDiagnostics gasDone) =
            CommitGasVoxel(CommitMode.VoxelGas, delta0, 0f, energy, negativeZero);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gasBits, Is.EqualTo(spanBits));
            Assert.That(gasDone, Is.EqualTo(spanDone));
        }
    }

    [Test]
    public void VoxelApply_RejectsSolidVoxelsShortSpansAndPages()
    {
        using var world = CreateWorld(out var simulation, out _);
        using var mixture = world.CreateGasMixture(2f, 300f);
        var failures = new List<string>();
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk view = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = view.BeginWrite([1]);
                var deltas = new float[view.ColumnCount];
                if (!ThrowsOf<ArgumentException>(() => writer.ApplyVoxel(SolidVoxel, deltas, 0.0)))
                    failures.Add("a solid voxel did not throw");

                if (!ThrowsOf<ArgumentOutOfRangeException>(() => writer.ApplyVoxel(GasVoxel, deltas.AsSpan(1), 0.0)))
                    failures.Add("a short span did not throw");

                if (!ThrowsOf<ArgumentOutOfRangeException>(() => writer.ApplyVoxel(8, deltas, 0.0)))
                    failures.Add("a voxel outside the chunk did not throw");

                if (!ThrowsOf<ArgumentException>(() => writer.ApplyVoxel(GasVoxel, 2, 1f, 0.0)))
                    failures.Add("a gas without a column did not throw");

                if (!ThrowsOf<ArgumentException>(() => writer.ApplyVoxel(SolidVoxel, 0, 1f, 0.0)))
                    failures.Add("a solid voxel did not throw for the single-gas overload");

                writer.Complete();

                AtmosSolverGasMixturePage pageView = context.GasMixtures[0];
                AtmosChunkWriter page = pageView.BeginWrite([]);
                if (!ThrowsOf<NotSupportedException>(() => page.ApplyVoxel(0, new float[pageView.ColumnCount], 0.0)))
                    failures.Add("a page did not throw");

                page.Complete();
            });

        world.Tick();

        Assert.That(failures, Is.Empty);
    }

    /// <summary>
    ///     Commits one delta per gas and an energy to <see cref="GasVoxel" /> through <c>Apply</c> or one of the
    ///     <c>ApplyVoxel</c> overloads, unchecked. It returns the bits of the moles, temperature, heat capacity,
    ///     pressure, and vacuum flag of every voxel.
    /// </summary>
    private static (uint[] Bits, AtmosCommitDiagnostics Done) CommitGasVoxel(
        CommitMode mode, float delta0, float delta1, double energy, bool negativeZero)
    {
        using var world = CreateWorld(out var simulation, out _);
        world.Solvers.CheckedCommits = false;

        // The setup creates the channel of gas 1. For the -0 case it stores -0 there through SetState, which keeps
        // -0, with U = 320 K · C so the temperature stays 320 K exactly.
        world.Solvers.Register(
            "tests/chunk-writer/setup",
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                AtmosChunkWriter writer = chunk.BeginWrite([1]);
                if (negativeZero)
                {
                    float[]? gas0 = chunk.Moles(0).ToArray();
                    float[]? gas1 = new float[chunk.VoxelCount];
                    gas1[GasVoxel] = -0f;
                    var internalEnergy = new double[chunk.VoxelCount];
                    internalEnergy[GasVoxel] =
                        320.0 * ((double)gas0[GasVoxel] * context.Config.GetMolarHeatCapacityAtConstantVolume(0));

                    int position = chunk.ActiveAirIndices.IndexOf(GasVoxel);
                    writer.SetState(position, position + 1, GasRows.Columns([gas0, gas1], GasKey.GasId), internalEnergy);
                }

                writer.Complete();
            });

        AtmosCommitDiagnostics done = default;
        ChunkReadback? view = null;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(simulation)[0];
                done = Commit(chunk);
                view = ChunkReadback.Capture(chunk);
            });

        world.Tick();

        AtmosCommitDiagnostics Commit(AtmosSolverChunk chunk)
        {
            AtmosChunkWriter writer = chunk.BeginWrite([]);
            int columns = chunk.ColumnCount;
            var voxelDeltas = new float[columns];
            voxelDeltas[chunk.ColumnOf(0)] = delta0;
            voxelDeltas[chunk.ColumnOf(1)] = delta1;
            if (mode == CommitMode.VoxelGas)
            {
                Assert.That(delta1, Is.Zero, "The single-gas overload takes one gas.");
                writer.ApplyVoxel(GasVoxel, 0, delta0, energy);
            }
            else if (mode == CommitMode.Voxel)
            {
                writer.ApplyVoxel(GasVoxel, voxelDeltas, energy);
            }
            else
            {
                int count = chunk.ActiveAirIndices.Length;
                int position = chunk.ActiveAirIndices.IndexOf(GasVoxel);
                var deltas = new float[count * columns];
                var energies = new double[count];
                voxelDeltas.CopyTo(deltas, position * columns);
                energies[position] = energy;
                writer.Apply(0, count, GasRows.Interleaved(deltas, columns, GasKey.Column), energies);
            }

            return writer.Complete();
        }

        var bits = new List<uint>();
        for (int voxel = 0; voxel < view!.VoxelCount; voxel++)
        {
            for (int channel = 0; channel < view.ActiveGasCount; channel++)
                bits.Add(BitConverter.SingleToUInt32Bits(view.GetGasChannel(channel).Moles[voxel]));

            bits.Add(BitConverter.SingleToUInt32Bits(view.Temperature[voxel]));
            bits.Add(BitConverter.SingleToUInt32Bits(view.TotalHeatCapacity[voxel]));
            bits.Add(BitConverter.SingleToUInt32Bits(view.TotalPressure[voxel]));
            bits.Add(view.IsVacuum[voxel] ? 1u : 0u);
        }

        return (bits.ToArray(), done);
    }

    /// <summary>
    ///     Copies the chunk's state in a stage of one more tick, with the test's own stage off, so the vacuum flags
    ///     are readable.
    /// </summary>
    private static ChunkReadback ReadInStage(AtmosWorld world, AtmosSimulation simulation, AtmosChunkHandle handle)
    {
        world.Solvers.SetEnabled(StageName, false);
        ChunkReadback? state = null;
        world.Solvers.Register(
            "tests/chunk-writer/read",
            context =>
            {
                if (state == null && context.Chunks(simulation).TryGet(handle, out AtmosSolverChunk chunk))
                    state = ChunkReadback.Capture(chunk);
            });

        world.Tick();
        return state!;
    }

    private static AtmosCommitDiagnostics ApplyAt(AtmosSolverChunk chunk, ushort voxel, float delta, double energy)
    {
        AtmosChunkWriter writer = chunk.BeginWrite([]);
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        int columns = chunk.ColumnCount;
        int count = activeAir.Length;
        var deltas = new float[count * columns];
        var energies = new double[count];
        int position = activeAir.IndexOf(voxel);
        deltas[position * columns] = delta;
        energies[position] = energy;
        writer.Apply(0, count, GasRows.Interleaved(deltas, columns, GasKey.Column), energies);
        return writer.Complete();
    }

    /// <summary>
    ///     Reacts one voxel with the given delta per gas ID and the given heat, then completes the writer.
    /// </summary>
    private static AtmosCommitDiagnostics ReactAt(
        AtmosSolverChunk chunk, int[] newGases, ushort voxel, float[] deltaByGasId, double heat)
    {
        AtmosChunkWriter writer = chunk.BeginWrite(newGases);
        return ReactAt(writer, chunk.ActiveAirIndices, voxel, deltaByGasId, heat);
    }

    private static AtmosCommitDiagnostics ReactAt(
        AtmosSolverGasMixturePage page, int[] newGases, ushort voxel, float[] deltaByGasId, double heat)
    {
        AtmosChunkWriter writer = page.BeginWrite(newGases);
        return ReactAt(writer, page.ActiveAirIndices, voxel, deltaByGasId, heat);
    }

    private static AtmosCommitDiagnostics ReactAt(
        AtmosChunkWriter writer, ReadOnlySpan<ushort> activeAir, ushort voxel, float[] deltaByGasId, double heat)
    {
        int count = activeAir.Length;
        int stride = deltaByGasId.Length;
        var deltas = new float[count * stride];
        var heats = new double[count];
        int position = activeAir.IndexOf(voxel);
        deltaByGasId.CopyTo(deltas, position * stride);
        heats[position] = heat;
        writer.React(0, count, GasRows.Interleaved(deltas, stride, GasKey.GasId), heats);
        return writer.Complete();
    }

    /// <summary>
    ///     Sets <see cref="GasVoxel" /> to the given amount of each gas ID and the given internal energy, and leaves
    ///     every other air voxel empty.
    /// </summary>
    private static AtmosCommitDiagnostics SetStateAt(AtmosSolverChunk chunk, float[] molesByGasId, double energy)
    {
        AtmosChunkWriter writer = chunk.BeginWrite([]);
        var rows = new float[]?[molesByGasId.Length];
        for (int gasId = 0; gasId < rows.Length; gasId++)
        {
            rows[gasId] = new float[chunk.VoxelCount];
            rows[gasId]![GasVoxel] = molesByGasId[gasId];
        }

        var energies = new double[chunk.VoxelCount];
        energies[GasVoxel] = energy;
        writer.SetState(0, chunk.ActiveAirIndices.Length, GasRows.Columns(rows, GasKey.GasId), energies);
        return writer.Complete();
    }

    private static AtmosCommitDiagnostics HeatAt(AtmosSolverChunk chunk, ushort voxel, double joules = 100.0)
    {
        var heat = new double[chunk.VoxelCount];
        heat[voxel] = joules;
        AtmosChunkWriter writer = chunk.BeginWrite([]);
        writer.ApplyHeat(0, chunk.ActiveAirIndices.Length, heat);
        return writer.Complete();
    }

    private static bool ThrowsOf<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }

    private static bool ThrowsInvalidOperation(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static AtmosWorld CreateWorld(out AtmosSimulation simulation, out AtmosChunkHandle handle)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        simulation = world.CreateSimulation(2, 2, 2);
        handle = SimSetup.CreateOpenChunk(simulation, Int3.Zero);
        simulation.SetVoxelClassification(handle, SolidVoxel, VoxelClassification.RoomSolid);
        for (ushort voxel = 0; voxel < 8; voxel++)
            simulation.SetVoxelTemperature(handle, voxel, 320f);

        simulation.AddGasToVoxel(handle, GasVoxel, 0, 2f, 320f);
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        return world;
    }

    private enum CommitMode
    {
        Range,
        Voxel,
        VoxelGas,
    }

    private readonly struct RunBody(Action<int> body) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            body(index);
        }
    }
}