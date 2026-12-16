using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.API.Tests;

/// <summary>
///     The public gas volume calls of <see cref="AtmosSimulation" /> and the gas volume spans of
///     <see cref="AtmosSolverChunk" />. Each test uses one 4x4x1 air chunk of 2.5 m³ voxels with one diatomic gas, so a
///     <see cref="GasVolumeMode.Compress" /> shrink to half the volume heats the gas by <c>2^0.4</c>.
/// </summary>
[TestFixture]
public sealed class GasVolumeApiTests
{
    private const float V = 2.5f;
    private const float R = AtmosPhysicalConstants.MolarGasConstant;
    private const float Cv = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;
    private const int Air = 0;

    // (1, 1, 0) in a 4x4x1 chunk.
    private const ushort Voxel = 5;

    private static AtmosSimulation CreateSimulation(out AtmosChunkHandle chunk, bool fill = true)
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
        if (fill)
        {
            for (ushort voxel = 0; voxel < 16; voxel++)
                simulation.AddGasToVoxel(chunk, voxel, Air, 1f, 300f);
        }

        return simulation;
    }

    private static AtmosOperation[] Unwrap(AtmosWorldRecording recording)
    {
        return recording.Operations
            .Select(static entry => ((AtmosWorldSimulationOperation)entry.Operation).Operation)
            .ToArray();
    }

    private static float TotalMoles(AtmosSimulation simulation, AtmosChunkHandle chunk)
    {
        float total = 0f;
        for (ushort voxel = 0; voxel < 16; voxel++)
            total += simulation.GetVoxelGasMixture(chunk, voxel).TotalMoles;

        return total;
    }

    /// <summary>
    ///     Runs <paramref name="action" /> once in a stage of a world whose built-in stages are all off.
    /// </summary>
    private static void InTick(AtmosSimulation simulation, AtmosChunkHandle handle, Action<AtmosSolverChunk> action)
    {
        var world = simulation.World;
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        bool ran = false;
        string stage = "tests/gas-volume/" + Guid.NewGuid().ToString("N");
        world.Solvers.Register(
            stage,
            context =>
            {
                if (ran || !context.Chunks(simulation).TryGet(handle, out var chunk))
                    return;

                ran = true;
                action(chunk);
            });

        world.Tick();
        world.Solvers.SetEnabled(stage, false);
        Assert.That(ran, Is.True);
    }

    [Test]
    public void SetVoxelGasVolume_Compress_HeatsTheGasAdiabatically()
    {
        using var simulation = CreateSimulation(out var chunk);

        float reached = simulation.SetVoxelGasVolume(chunk, Voxel, V / 2f, GasVolumeMode.Compress);

        double temperature = 300.0 * Math.Pow(2.0, R / (double)Cv);
        double pressure = temperature * R / (V / 2.0);
        var voxel = simulation.GetVoxelSnapshot(chunk, Voxel);
        Assert.Multiple(() =>
        {
            Assert.That(reached, Is.EqualTo(V / 2f));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V / 2f));
            Assert.That(voxel.GasVolume, Is.EqualTo(V / 2f));
            Assert.That(voxel.Temperature, Is.EqualTo(temperature).Within(1e-3));
            Assert.That(voxel.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-5));
            Assert.That(simulation.GetVoxelGasMixture(chunk, Voxel).TotalMoles, Is.EqualTo(1f));
        });
    }

    [Test]
    public void ChangeVoxelGasVolume_Delete_AtCoordinates_KeepsThePressureAndRemovesTheShare()
    {
        using var simulation = CreateSimulation(out var chunk);
        float pressure = simulation.GetVoxelSnapshot(chunk, Voxel).Pressure;

        float applied = simulation.ChangeVoxelGasVolume(chunk, 1, 1, 0, -V / 2f, GasVolumeMode.Delete);

        var voxel = simulation.GetVoxelSnapshot(chunk, Voxel);
        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(-V / 2f));
            Assert.That(simulation.GetVoxelGasVolume(chunk, 1, 1, 0), Is.EqualTo(V / 2f));
            Assert.That(voxel.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(voxel.Temperature, Is.EqualTo(300f));
            Assert.That(simulation.GetVoxelGasMixture(chunk, Voxel).TotalMoles, Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(TotalMoles(simulation, chunk), Is.EqualTo(15.5f).Within(1e-4f));
        });
    }

    // The displaced half lands in the four voxels around the voxel, so the chunk keeps its moles. The reset pulls the
    // same gas back from them, so the voxel and its ring return to the pressure before the change.
    [Test]
    public void ChangeThenReset_Displace_PushesTheGasOutAndPullsItBack()
    {
        using var simulation = CreateSimulation(out var chunk);
        float pressure = simulation.GetVoxelSnapshot(chunk, Voxel).Pressure;

        float applied = simulation.ChangeVoxelGasVolume(chunk, Voxel, -V / 2f, GasVolumeMode.Displace);
        var shrunk = simulation.GetVoxelSnapshot(chunk, Voxel);
        float moles = TotalMoles(simulation, chunk);
        float pushed = simulation.GetVoxelGasMixture(chunk, 4).TotalMoles;
        float reached = simulation.ResetVoxelGasVolume(chunk, 1, 1, 0, GasVolumeMode.Displace);
        var reset = simulation.GetVoxelSnapshot(chunk, Voxel);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(-V / 2f));
            Assert.That(shrunk.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(moles, Is.EqualTo(16f).Within(1e-4f));
            Assert.That(pushed, Is.EqualTo(1.125f).Within(1e-6f));
            Assert.That(reached, Is.EqualTo(V));
            Assert.That(reset.GasVolume, Is.EqualTo(V));
            Assert.That(reset.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(reset.Temperature, Is.EqualTo(300f));
            Assert.That(simulation.GetVoxelGasMixture(chunk, Voxel).TotalMoles, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(simulation.GetVoxelGasMixture(chunk, 4).TotalMoles, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(TotalMoles(simulation, chunk), Is.EqualTo(moles).Within(1e-5f));
        });
    }

    [Test]
    public void SetVoxelGasVolume_StopsAtTheFloor_AndReturnsWhatItReached()
    {
        using var simulation = CreateSimulation(out var chunk);

        float reached = simulation.SetVoxelGasVolume(chunk, 1, 1, 0, 0f, GasVolumeMode.Compress);
        float applied = simulation.ChangeVoxelGasVolume(chunk, Voxel, -1f, GasVolumeMode.Compress);
        float grown = simulation.ChangeVoxelGasVolume(chunk, Voxel, 1f, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(reached, Is.EqualTo(V * 0.1f));
            Assert.That(applied, Is.Zero);
            Assert.That(grown, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V * 0.1f + 1f).Within(1e-6f));
        });
    }

    [Test]
    public void GetVoxelGasVolume_IsZeroForSolid_AndTheVoxelVolumeForOpenAirAndVoid()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V));
            Assert.That(simulation.GetVoxelGasVolume(chunk, 0), Is.Zero);
            Assert.That(simulation.GetVoxelGasVolume(chunk, 1, 0, 0), Is.EqualTo(V));
            Assert.That(simulation.GetVoxelSnapshot(chunk, 0).GasVolume, Is.Zero);
            Assert.That(simulation.GetVoxelSnapshot(chunk, 1).GasVolume, Is.EqualTo(V));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.GetVoxelGasVolume(chunk, 16));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.GetVoxelGasVolume(chunk, 4, 0, 0));
        });
    }

    [Test]
    public void VoxelGasMixture_HasTheGasVolume()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelGasVolume(chunk, Voxel, 1f, GasVolumeMode.Delete);

        var mixture = simulation.GetVoxelGasMixture(chunk, Voxel);
        using var clone = mixture.Clone();

        Assert.Multiple(() =>
        {
            Assert.That(mixture.Volume, Is.EqualTo(1f));
            Assert.That(clone.Volume, Is.EqualTo(1f));
            Assert.That(simulation.GetVoxelGasMixture(chunk, 4).Volume, Is.EqualTo(V));
        });
    }

    // A pooled mixture needs a positive volume, so the empty copies of a solid voxel take the full voxel volume.
    [Test]
    public void SolidVoxelMixture_ReadsNoVolume_AndItsCopiesAreEmptyWithTheVoxelVolume()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        var solid = simulation.GetVoxelGasMixture(chunk, 0);
        var snapshot = solid.GetSnapshot();
        using var clone = solid.Clone();
        using var removed = solid.RemoveRatio(0.5f);
        using var removedVolume = solid.RemoveVolume(1f);
        using var destination = simulation.World.CreateGasMixture(V, 300f);

        Assert.Multiple(() =>
        {
            Assert.That(solid.Volume, Is.Zero);
            Assert.That(solid.Pressure, Is.Zero);
            Assert.That(snapshot.Volume, Is.Zero);
            Assert.That(snapshot.Pressure, Is.Zero);
            Assert.That(snapshot.TotalMoles, Is.Zero);
            Assert.That(clone.Volume, Is.EqualTo(V));
            Assert.That(clone.TotalMoles, Is.Zero);
            Assert.That(removed.Volume, Is.EqualTo(V));
            Assert.That(removed.TotalMoles, Is.Zero);
            Assert.That(removedVolume.Volume, Is.EqualTo(V));
            Assert.That(removedVolume.TotalMoles, Is.Zero);
            Assert.That(solid.TransferRatioTo(destination, 1f), Is.Zero);
            Assert.Throws<InvalidOperationException>(() => solid.AddGas(Air, 1f, 300f));
            Assert.Throws<InvalidOperationException>(() => solid.SetMoles(Air, 1f));
            Assert.Throws<InvalidOperationException>(() => solid.Temperature = 300f);
            Assert.Throws<InvalidOperationException>(() => solid.Clear());
        });
    }

    [Test]
    public void VoidVoxelMixture_ReadsTheVoxelVolume()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomVoid);
        var space = simulation.GetVoxelGasMixture(chunk, 0);
        var snapshot = space.GetSnapshot();
        using var clone = space.Clone();

        Assert.Multiple(() =>
        {
            Assert.That(space.Volume, Is.EqualTo(V));
            Assert.That(snapshot.Volume, Is.EqualTo(V));
            Assert.That(snapshot.Pressure, Is.Zero);
            Assert.That(clone.Volume, Is.EqualTo(V));
            Assert.That(clone.TotalMoles, Is.Zero);
            Assert.Throws<InvalidOperationException>(() => space.AddGas(Air, 1f, 300f));
        });
    }

    // The op holds the request before the floor, so replay clamps it again. A request that leaves the stored value
    // records nothing.
    [Test]
    public void Calls_RecordTheRequestBeforeTheFloor_AndNothingWhenNothingChanges()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.World.StartRecording();

        simulation.SetVoxelGasVolume(chunk, Voxel, 0f, GasVolumeMode.Delete);
        simulation.SetVoxelGasVolume(chunk, Voxel, 0f, GasVolumeMode.Compress);
        simulation.ResetVoxelGasVolume(chunk, 4, GasVolumeMode.Displace);
        simulation.ChangeVoxelGasVolume(chunk, 6, 0f, GasVolumeMode.Compress);
        simulation.ChangeVoxelGasVolume(chunk, 1, 1, 0, 0.5f, GasVolumeMode.Compress);
        simulation.ResetVoxelGasVolume(chunk, Voxel, GasVolumeMode.Displace);

        AtmosOperation[] operations = Unwrap(simulation.World.StopRecording());
        float floorHost = V - 0f - simulation.Config.VoxelVolume * simulation.Config.MinimumGasVolumeFraction;
        Assert.That(
            operations,
            Is.EqualTo(
                new AtmosOperation[]
                {
                    new SetVoxelOccupiedVolumeOperation(default, Voxel, V, GasVolumeMode.Delete),
                    new SetVoxelOccupiedVolumeOperation(default, Voxel, floorHost - 0.5f, GasVolumeMode.Compress),
                    new SetVoxelOccupiedVolumeOperation(default, Voxel, 0f, GasVolumeMode.Displace)
                }));
    }

    // The tank is placed under Delete, so both voxels start at the same state. The entered voxel gives half its gas to
    // the left voxel, which gets half a voxel of room with it, so both keep the pressure and temperature.
    [Test]
    public void MoveVoxelOccupiedVolume_AtCoordinates_KeepsTheStateOfBothVoxels()
    {
        using var simulation = CreateSimulation(out var chunk);
        float pressure = simulation.GetVoxelSnapshot(chunk, 6).Pressure;
        simulation.SetVoxelGasVolume(chunk, Voxel, V / 2f, GasVolumeMode.Delete);
        float moles = TotalMoles(simulation, chunk);

        float moved = simulation.MoveVoxelOccupiedVolume(chunk, 1, 1, 0, chunk, 2, 1, 0, V);

        var left = simulation.GetVoxelSnapshot(chunk, Voxel);
        var entered = simulation.GetVoxelSnapshot(chunk, 6);
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(V / 2f));
            Assert.That(left.GasVolume, Is.EqualTo(V));
            Assert.That(entered.GasVolume, Is.EqualTo(V / 2f));
            Assert.That(left.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(entered.Pressure, Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(left.Temperature, Is.EqualTo(300f));
            Assert.That(entered.Temperature, Is.EqualTo(300f));
            Assert.That(simulation.GetVoxelGasMixture(chunk, Voxel).TotalMoles, Is.EqualTo(1f).Within(1e-6f));
            Assert.That(TotalMoles(simulation, chunk), Is.EqualTo(moles).Within(1e-5f));
        });
    }

    // The op holds the request before the clamps, so replay clamps it again. A move that applies 0 records nothing.
    [Test]
    public void MoveVoxelOccupiedVolume_RecordsTheRequest_AndNothingWhenItAppliesNothing()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelGasVolume(chunk, Voxel, V / 2f, GasVolumeMode.Delete);
        simulation.World.StartRecording();

        simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, Voxel, 1f);
        simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 6, 0f);
        simulation.MoveVoxelOccupiedVolume(chunk, 4, chunk, Voxel, 1f);
        float moved = simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 6, 10f);

        AtmosOperation[] operations = Unwrap(simulation.World.StopRecording());
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(V / 2f));
            Assert.That(
                operations,
                Is.EqualTo(new AtmosOperation[] { new MoveVoxelOccupiedVolumeOperation(default, Voxel, default, 6, 10f) }));
        });
    }

    [Test]
    public void MoveVoxelOccupiedVolume_RejectsBadInput_WithoutChangingOrRecording()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);
        simulation.SetVoxelGasVolume(chunk, Voxel, V / 2f, GasVolumeMode.Delete);
        var before = simulation.World.ComputeStateHash();
        simulation.World.StartRecording();

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 0, 1f));
            Assert.Throws<InvalidOperationException>(() => simulation.MoveVoxelOccupiedVolume(chunk, 1, chunk, 6, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 6, -1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 6, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 16, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.MoveVoxelOccupiedVolume(chunk, 1, 1, 0, chunk, 4, 1, 0, 1f));
            Assert.Throws<KeyNotFoundException>(() =>
                simulation.MoveVoxelOccupiedVolume(chunk, Voxel, new AtmosChunkHandle(Int3.PosX), 6, 1f));
        });

        var recording = simulation.World.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(recording.Operations, Is.Empty);
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void Calls_RejectBadInput_WithoutChangingOrRecording()
    {
        using var simulation = CreateSimulation(out var chunk);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);
        var before = simulation.World.ComputeStateHash();
        simulation.World.StartRecording();
        const GasVolumeMode undefined = (GasVolumeMode)3;

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => simulation.SetVoxelGasVolume(chunk, 0, 1f, GasVolumeMode.Delete));
            Assert.Throws<InvalidOperationException>(() => simulation.ChangeVoxelGasVolume(chunk, 1, -1f, GasVolumeMode.Compress));
            Assert.Throws<InvalidOperationException>(() => simulation.ResetVoxelGasVolume(chunk, 1, 0, 0, GasVolumeMode.Displace));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelGasVolume(
                chunk,
                Voxel,
                float.NaN,
                GasVolumeMode.Delete));

            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelGasVolume(
                chunk,
                Voxel,
                float.NegativeInfinity,
                GasVolumeMode.Delete));

            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.ChangeVoxelGasVolume(
                chunk,
                1,
                1,
                0,
                float.PositiveInfinity,
                GasVolumeMode.Compress));

            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelGasVolume(chunk, Voxel, 1f, undefined));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.ChangeVoxelGasVolume(chunk, Voxel, -1f, undefined));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.ResetVoxelGasVolume(chunk, Voxel, undefined));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelGasVolume(chunk, 16, 1f, GasVolumeMode.Delete));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelGasVolume(chunk, 0, 4, 0, 1f, GasVolumeMode.Delete));
        });

        var recording = simulation.World.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(recording.Operations, Is.Empty);
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    // A stage write would put a value in the host field that no recording holds, so every mode throws in a tick.
    [Test]
    public void Calls_ThrowInsideATick()
    {
        using var simulation = CreateSimulation(out var chunk);
        var thrown = new List<Type>();

        InTick(
            simulation,
            chunk,
            _ =>
            {
                foreach (var call in new Action[]
                         {
                             () => simulation.SetVoxelGasVolume(chunk, Voxel, 1f, GasVolumeMode.Compress),
                             () => simulation.ChangeVoxelGasVolume(chunk, 1, 1, 0, -1f, GasVolumeMode.Displace),
                             () => simulation.ResetVoxelGasVolume(chunk, Voxel, GasVolumeMode.Delete),
                             () => simulation.MoveVoxelOccupiedVolume(chunk, Voxel, chunk, 6, 0f)
                         })
                {
                    try
                    {
                        call();
                    }
                    catch (Exception exception)
                    {
                        thrown.Add(exception.GetType());
                    }
                }
            });

        Assert.Multiple(() =>
        {
            Assert.That(thrown, Is.EqualTo(Enumerable.Repeat(typeof(InvalidOperationException), 4)));
            Assert.That(simulation.GetVoxelGasVolume(chunk, Voxel), Is.EqualTo(V));
        });
    }

    [Test]
    public void SolverChunkSpans_FollowTheGate()
    {
        using var simulation = CreateSimulation(out var chunk);
        float coefficient = simulation.Config.PressurePerMoleKelvin;
        float[] openVolumes = [];
        float[] openCoefficients = [];
        float[] occupiedVolumes = [];
        float[] occupiedCoefficients = [];
        bool openGate = true;
        bool occupiedGate = false;

        InTick(
            simulation,
            chunk,
            solverChunk =>
            {
                openGate = solverChunk.HasOccupiedVolume;
                openVolumes = solverChunk.GasVolume.ToArray();
                openCoefficients = solverChunk.PressurePerMoleKelvin.ToArray();
            });

        simulation.SetVoxelGasVolume(chunk, Voxel, V / 2f, GasVolumeMode.Compress);
        InTick(
            simulation,
            chunk,
            solverChunk =>
            {
                occupiedGate = solverChunk.HasOccupiedVolume;
                occupiedVolumes = solverChunk.GasVolume.ToArray();
                occupiedCoefficients = solverChunk.PressurePerMoleKelvin.ToArray();
            });

        float[] expectedVolumes = Enumerable.Repeat(V, 16).ToArray();
        float[] expectedCoefficients = Enumerable.Repeat(coefficient, 16).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(openGate, Is.False);
            Assert.That(openVolumes, Is.EqualTo(expectedVolumes));
            Assert.That(openCoefficients, Is.EqualTo(expectedCoefficients));
            Assert.That(occupiedGate, Is.True);
        });

        float half = simulation.GetVoxelGasVolume(chunk, Voxel);
        expectedVolumes[Voxel] = V / 2f;
        expectedCoefficients[Voxel] = R / half;
        Assert.Multiple(() =>
        {
            Assert.That(occupiedVolumes, Is.EqualTo(expectedVolumes));
            Assert.That(occupiedCoefficients, Is.EqualTo(expectedCoefficients));
        });
    }
}