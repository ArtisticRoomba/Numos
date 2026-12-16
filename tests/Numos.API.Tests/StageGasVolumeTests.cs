using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.API.Tests;

/// <summary>
///     <see cref="AtmosChunkWriter.ChangeGasVolume" /> from a stage. Each test uses one 4x4x1 air chunk of 2.5 m³ voxels
///     with one diatomic gas, 1 mol at 300 K in each voxel, and runs its stage with the built-in stages off.
/// </summary>
[TestFixture]
public sealed class StageGasVolumeTests
{
    private const float V = 2.5f;
    private const float R = AtmosPhysicalConstants.MolarGasConstant;
    private const float Cv = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;
    private const int Air = 0;
    private const ushort Voxel = 5;
    private const ushort Neighbour = 6;

    // A half-volume shrink of 1 mol at 300 K.
    private static readonly double CompressedTemperature = 300.0 * Math.Pow(2.0, R / (double)Cv);

    private static AtmosSimulation CreateSimulation(out AtmosChunkHandle chunk)
    {
        var simulation = new AtmosSimulation(
            new AtmosConfig
            {
                VoxelVolume = V,
                GasRegistry = [new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = Cv }]
            },
            4,
            4,
            1);

        chunk = SimSetup.CreateOpenChunk(simulation, default);
        for (ushort voxel = 0; voxel < 16; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, Air, 1f, 300f);

        foreach (var step in simulation.World.Solvers.Steps.ToArray())
            simulation.World.Solvers.SetEnabled(step.Name, false);

        return simulation;
    }

    /// <summary>
    ///     Runs <paramref name="action" /> once in a stage, in one tick.
    /// </summary>
    private static void InTick(
        AtmosSimulation simulation, AtmosChunkHandle handle, Action<AtmosWorldSolverContext, AtmosSolverChunk> action)
    {
        AtmosWorld world = simulation.World;
        bool ran = false;
        string stage = "tests/stage-gas-volume/" + Guid.NewGuid().ToString("N");
        world.Solvers.Register(
            stage,
            context =>
            {
                if (ran || !context.Chunks(simulation).TryGet(handle, out AtmosSolverChunk chunk))
                    return;

                ran = true;
                action(context, chunk);
            });

        world.Tick();
        world.Solvers.SetEnabled(stage, false);
        Assert.That(ran, Is.True);
    }

    private static float ChangeInStage(AtmosSimulation simulation, AtmosChunkHandle handle, ushort voxel, float change)
    {
        float applied = float.NaN;
        InTick(
            simulation,
            handle,
            (_, chunk) =>
            {
                AtmosChunkWriter writer = chunk.BeginWrite([]);
                applied = writer.ChangeGasVolume(voxel, change);
                writer.Complete();
            });

        return applied;
    }

    private static double Moles(AtmosSimulation simulation, AtmosChunkHandle chunk, ushort voxel)
    {
        return simulation.GetVoxelGasMixture(chunk, voxel).TotalMoles;
    }

    // The internal energy C · T of the chunk, in J.
    private static double Energy(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        double energy = 0.0;
        for (ushort voxel = 0; voxel < 16; voxel++)
            energy += Moles(simulation, chunk, voxel) * Cv * simulation.GetVoxelSnapshot(chunk, voxel).Temperature;

        return energy;
    }

    // The stored pressure of each voxel, and the pressure from its moles, temperature and the coefficient given.
    private static (float Stored, float Expected)[] Pressures(
        AtmosSolverChunk chunk, AtmosConfigSnapshot config, ReadOnlySpan<float> coefficients)
    {
        var pressures = new (float, float)[chunk.VoxelCount];
        ReadOnlySpan<float> moles = chunk.Moles(Air);
        for (int voxel = 0; voxel < pressures.Length; voxel++)
        {
            pressures[voxel] = (chunk.Pressure[voxel],
                config.CalculatePressure(moles[voxel], chunk.Temperature[voxel], coefficients[voxel]));
        }

        return pressures;
    }

    [Test]
    public void ChangeGasVolume_CompressesInPlace()
    {
        using var simulation = CreateSimulation(out var chunk);
        float applied = float.NaN;
        AtmosCommitDiagnostics done = default;

        InTick(
            simulation,
            chunk,
            (_, solverChunk) =>
            {
                AtmosChunkWriter writer = solverChunk.BeginWrite([]);
                applied = writer.ChangeGasVolume(Voxel, -V / 2f);
                done = writer.Complete();
            });

        double pressure = CompressedTemperature * R / (V / 2.0);
        var voxel = simulation.GetVoxelSnapshot(chunk, Voxel);
        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(-V / 2f));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V / 2f));
            Assert.That(voxel.Temperature, Is.EqualTo(CompressedTemperature).Within(1e-3));
            Assert.That(voxel.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-5));
            Assert.That(Moles(simulation, chunk, Voxel), Is.EqualTo(1.0));
            Assert.That(done.VoxelsWritten, Is.EqualTo(1), "the change advances the revision");
        });
    }

    // The batch reads the source temperature when a record takes from it, so the records go after the writer and
    // carry the compressed gas at its new temperature.
    [Test]
    public void CompressThenMoveOut_InOneStage_ConservesMolesAndEnergy()
    {
        using var simulation = CreateSimulation(out var chunk);
        const float moved = 0.25f;

        InTick(
            simulation,
            chunk,
            (context, solverChunk) =>
            {
                AtmosChunkWriter writer = solverChunk.BeginWrite([]);
                writer.ChangeGasVolume(Voxel, -V / 2f);
                writer.Complete();

                AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
                transfers.Move(new AtmosTransferCell(solverChunk, Voxel), new AtmosTransferCell(solverChunk, Neighbour), Air, moved);
                transfers.Apply();
            });

        double compressedEnergy = 15.0 * Cv * 300.0 + Cv * CompressedTemperature;
        double neighbourTemperature = (300.0 + moved * CompressedTemperature) / (1.0 + moved);
        double pressure = (1.0 - moved) * CompressedTemperature * R / (V / 2.0);
        double total = 0.0;
        for (ushort voxel = 0; voxel < 16; voxel++)
            total += Moles(simulation, chunk, voxel);

        Assert.Multiple(() =>
        {
            Assert.That(total, Is.EqualTo(16.0).Within(1e-5));
            Assert.That(Energy(simulation, chunk), Is.EqualTo(compressedEnergy).Within(compressedEnergy * 1e-6));
            Assert.That(Moles(simulation, chunk, Voxel), Is.EqualTo(1.0 - moved).Within(1e-6));
            Assert.That(Moles(simulation, chunk, Neighbour), Is.EqualTo(1.0 + moved).Within(1e-6));
            Assert.That(simulation.GetVoxelSnapshot(chunk, Voxel).Temperature, Is.EqualTo(CompressedTemperature).Within(1e-3));
            Assert.That(
                simulation.GetVoxelSnapshot(chunk, Neighbour).Temperature,
                Is.EqualTo(neighbourTemperature).Within(1e-3));

            Assert.That(simulation.GetVoxelSnapshot(chunk, Voxel).Pressure, Is.EqualTo(pressure).Within(pressure * 1e-5));
        });
    }

    // A writer holds the chunk's coefficient array from its open. A change that turns the gate on must switch it, or
    // the later commits of the same writer store the changed voxel's pressure from the full voxel volume.
    [Test]
    public void GateTurningOn_MidWriter_LaterCommitsUseThePerVoxelCoefficient()
    {
        using var simulation = CreateSimulation(out var chunk);
        AtmosConfigSnapshot config = simulation.Config;
        bool gateBefore = true;
        bool gateAfter = false;
        float staleCoefficient = 0f;
        float coefficient = 0f;
        var afterHeat = Array.Empty<(float Stored, float Expected)>();
        var afterApply = Array.Empty<(float Stored, float Expected)>();
        var afterSetState = Array.Empty<(float Stored, float Expected)>();

        InTick(
            simulation,
            chunk,
            (_, solverChunk) =>
            {
                ReadOnlySpan<float> stale = solverChunk.PressurePerMoleKelvin;
                gateBefore = solverChunk.HasOccupiedVolume;
                ReadOnlySpan<ushort> activeAir = solverChunk.ActiveAirIndices;
                int count = activeAir.Length;
                AtmosChunkWriter writer = solverChunk.BeginWrite([]);
                writer.ChangeGasVolume(Voxel, -V / 2f);
                gateAfter = solverChunk.HasOccupiedVolume;
                staleCoefficient = stale[Voxel];
                ReadOnlySpan<float> coefficients = solverChunk.PressurePerMoleKelvin;
                coefficient = coefficients[Voxel];

                var heat = new double[solverChunk.VoxelCount];
                Array.Fill(heat, 50.0);
                writer.ApplyHeat(0, count, heat);
                afterHeat = Pressures(solverChunk, config, coefficients);

                var deltas = new float[count];
                Array.Fill(deltas, 0.125f);
                writer.Apply(0, count, GasRows.Interleaved(deltas, 1, GasKey.Column), new double[count]);
                afterApply = Pressures(solverChunk, config, coefficients);

                var moles = new float[]?[] { solverChunk.ColumnMoles(0).ToArray() };
                var energy = new double[solverChunk.VoxelCount];
                for (int voxel = 0; voxel < energy.Length; voxel++)
                    energy[voxel] = moles[0]![voxel] * (double)Cv * (290.0 + voxel);

                writer.SetState(0, count, GasRows.Columns(moles, GasKey.Column), energy);
                afterSetState = Pressures(solverChunk, config, coefficients);
                writer.Complete();
            });

        Assert.Multiple(() =>
        {
            Assert.That(gateBefore, Is.False);
            Assert.That(gateAfter, Is.True);
            Assert.That(staleCoefficient, Is.EqualTo(config.PressurePerMoleKelvin), "a span read before the change");
            Assert.That(coefficient, Is.EqualTo(R / (V / 2f)));
            foreach (var pressures in new[] { afterHeat, afterApply, afterSetState })
                Assert.That(pressures.Select(static p => p.Stored), Is.EqualTo(pressures.Select(static p => p.Expected)));
        });
    }

    [Test]
    public void GateTurningOff_MidWriter_LaterCommitsUseTheConfiguredCoefficient()
    {
        using var simulation = CreateSimulation(out var chunk);
        AtmosConfigSnapshot config = simulation.Config;
        ChangeInStage(simulation, chunk, Voxel, -V / 2f);
        bool gateBefore = false;
        bool gateAfter = true;
        float applied = 0f;
        var afterHeat = Array.Empty<(float Stored, float Expected)>();

        InTick(
            simulation,
            chunk,
            (_, solverChunk) =>
            {
                gateBefore = solverChunk.HasOccupiedVolume;
                int count = solverChunk.ActiveAirIndices.Length;
                AtmosChunkWriter writer = solverChunk.BeginWrite([]);
                applied = writer.ChangeGasVolume(Voxel, V / 2f);
                gateAfter = solverChunk.HasOccupiedVolume;

                var heat = new double[solverChunk.VoxelCount];
                Array.Fill(heat, 50.0);
                writer.ApplyHeat(0, count, heat);
                var uniform = new float[solverChunk.VoxelCount];
                Array.Fill(uniform, config.PressurePerMoleKelvin);
                afterHeat = Pressures(solverChunk, config, uniform);
                writer.Complete();
            });

        Assert.Multiple(() =>
        {
            Assert.That(gateBefore, Is.True);
            Assert.That(gateAfter, Is.False);
            Assert.That(applied, Is.EqualTo(V / 2f));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V));
            Assert.That(afterHeat.Select(static p => p.Stored), Is.EqualTo(afterHeat.Select(static p => p.Expected)));
        });
    }

    [Test]
    public void ChangeGasVolume_StopsAtTheFloor_WithTheHostShare()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelGasVolume(chunk, Voxel, V / 2f, GasVolumeMode.Compress);
        float floor = V * simulation.Config.MinimumGasVolumeFraction;

        float applied = ChangeInStage(simulation, chunk, Voxel, -0.6f * V);
        float second = ChangeInStage(simulation, chunk, Voxel, -1f);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(floor - V / 2f).Within(1e-6));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(floor).Within(1e-6));
            Assert.That(second, Is.Zero);
            Assert.That(Moles(simulation, chunk, Voxel), Is.EqualTo(1.0));
        });
    }

    [Test]
    public void HostReset_LeavesTheStageShare()
    {
        using var simulation = CreateSimulation(out var chunk);
        ChangeInStage(simulation, chunk, Voxel, -V / 2f);
        simulation.ChangeVoxelGasVolume(chunk, Voxel, -0.5f, GasVolumeMode.Compress);

        float reset = simulation.ResetVoxelGasVolume(chunk, Voxel, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(reset, Is.EqualTo(V / 2f));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V / 2f));
        });
    }

    [Test]
    public void Reclassification_ClearsTheStageShare()
    {
        using var simulation = CreateSimulation(out var chunk);
        ChangeInStage(simulation, chunk, Voxel, -V / 2f);
        bool gate = true;

        simulation.SetVoxelClassification(chunk, Voxel, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, Voxel, new VoxelClassification(0));
        InTick(simulation, chunk, (_, solverChunk) => gate = solverChunk.HasOccupiedVolume);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V));
            Assert.That(gate, Is.False);
        });
    }

    [Test]
    public void ChangeGasVolume_RejectsBadCalls_WithoutChangingTheVoxel()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);
        var thrown = new List<Type?>();
        AtmosChunkWriter kept = default;

        InTick(
            simulation,
            chunk,
            (_, solverChunk) =>
            {
                AtmosChunkWriter writer = solverChunk.BeginWrite([]);
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(0, -1f)));
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(1, -1f)));
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(Voxel, float.NaN)));
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(Voxel, float.NegativeInfinity)));
                // The first change is finite. The second gives an occupied volume of -infinity.
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(2, float.MaxValue)));
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(2, float.MaxValue)));
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(16, -1f)));
                writer.Complete();
                thrown.Add(ThrownBy(() => writer.ChangeGasVolume(Voxel, -1f)));
                kept = solverChunk.BeginWrite([]);
                kept.Complete();
            });

        thrown.Add(ThrownBy(() => kept.ChangeGasVolume(Voxel, -1f)));

        Assert.Multiple(() =>
        {
            Assert.That(
                thrown,
                Is.EqualTo(
                    new Type?[]
                    {
                        typeof(ArgumentException), typeof(ArgumentException),
                        typeof(ArgumentOutOfRangeException), typeof(ArgumentOutOfRangeException),
                        null, typeof(ArgumentOutOfRangeException), typeof(ArgumentOutOfRangeException),
                        typeof(InvalidOperationException), typeof(InvalidOperationException)
                    }));

            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V));
        });
    }

    [Test]
    public void ChangeGasVolume_OnAPageWriter_Throws()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var mixture = world.CreateGasMixture(2f, 300f);
        mixture.AddGas(0, 1f, 300f);
        Type? thrown = null;
        world.Solvers.Register(
            "tests/stage-gas-volume/page",
            context =>
            {
                AtmosChunkWriter writer = context.GasMixtures[0].BeginWrite([]);
                thrown = ThrownBy(() => writer.ChangeGasVolume(0, -0.5f));
                writer.Complete();
            });

        world.Tick();

        Assert.That(thrown, Is.EqualTo(typeof(NotSupportedException)));
    }

    private static Type? ThrownBy(Action action)
    {
        try
        {
            action();
            return null;
        }
        catch (Exception exception)
        {
            return exception.GetType();
        }
    }
}