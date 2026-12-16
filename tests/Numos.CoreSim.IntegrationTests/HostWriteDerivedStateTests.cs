using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;
using Numos.Solvers;

namespace Numos.CoreSim.IntegrationTests;

/// <summary>
///     Every host write leaves <see cref="AtmosChunk.TotalPressure" />, <see cref="AtmosChunk.TotalHeatCapacity" />
///     and <see cref="AtmosChunk.IsVacuum" /> bit-equal to what <see cref="DerivedStateRefresh.RefreshChunk" />
///     computes from the moles and temperatures. A replay of the write leaves the same bits.
/// </summary>
[TestFixture]
public sealed class HostWriteDerivedStateTests
{
    private const int Air = 0;
    private const int Oxygen = 1;
    private const int Carbon = 2;
    private const int Size = 4;

    private static readonly GasVolumeMode[] GasVolumeModes =
        [GasVolumeMode.Compress, GasVolumeMode.Displace, GasVolumeMode.Delete];

    // Voxel 0 of the second chunk stays empty.
    private const ushort Empty = 0;

    private static IEnumerable<TestCaseData> Writes()
    {
        yield return Case(
            "AddGasToVoxel, first channel",
            static (s, c) => ForEachVoxel(c, v => s.AddGasToVoxel(c, v, Carbon, 0.37f + 0.013f * v, 310f)));

        yield return Case(
            "AddGasToVoxel, middle channel",
            static (s, c) => ForEachVoxel(c, v => s.AddGasToVoxel(c, v, Air, 1.9f + 0.07f * v, 290f)));

        yield return Case(
            "AddGasToVoxel, new channel",
            static (s, c) => ForEachVoxel(c, v => s.AddGasToVoxel(c, v, 3, 0.11f * (v + 1), 330f)));

        yield return Case("AddGasToVoxel, 0 K into an empty voxel", static (s, _) => s.AddGasToVoxel(Second(s), Empty, Air, 2f, 0f));
        yield return Case(
            "VentGasToVoxel",
            static (s, c) => ForEachVoxel(c, v => s.VentGasToVoxel(c, v, Carbon, 0.29f + 0.011f * v, 305f)));

        yield return Case("SetVoxelTemperature", static (s, c) => ForEachVoxel(c, v => s.SetVoxelTemperature(c, v, 250f + 7.3f * v)));
        yield return Case("SetVoxelTemperature, empty voxel", static (s, _) => s.SetVoxelTemperature(Second(s), Empty, 410f));
        yield return Case(
            "SetVoxelClassification, solid",
            static (s, c) => s.SetVoxelClassification(c, 5, new VoxelClassification(VoxelClassification.RoomSolid)));

        yield return Case(
            "SetVoxelClassification, solid then air",
            static (s, c) =>
            {
                s.SetVoxelClassification(c, 5, new VoxelClassification(VoxelClassification.RoomSolid));
                s.SetVoxelClassification(c, 5, new VoxelClassification(1));
            });

        yield return Case(
            "SetChunkBoundaryClassification, void",
            static (s, c) => s.SetChunkBoundaryClassification(c, new VoxelClassification(VoxelClassification.RoomVoid)));

        yield return Case(
            "EditVoxelBox, gases",
            static (s, _) => s.EditVoxelBox(
                new Int3(1, 0, 0),
                new Int3(Size + 2, Size - 1, Size - 1),
                new AtmosVoxelBoxEdit
                    { Gases = [new AtmosGasAmount(Carbon, 0.41f), new AtmosGasAmount(Air, 1.3f)], GasTemperatureK = 280f }));

        yield return Case(
            "EditVoxelBox, temperature",
            static (s, _) => s.EditVoxelBox(
                new Int3(1, 0, 0),
                new Int3(Size + 2, Size - 1, Size - 1),
                new AtmosVoxelBoxEdit { TemperatureK = 333f }));

        yield return Case(
            "EditVoxelBox, clear gas",
            static (s, _) => s.EditVoxelBox(new Int3(1, 0, 0), new Int3(2, 1, 1), new AtmosVoxelBoxEdit { ClearGas = true }));

        yield return Case(
            "EditVoxelBox, solid",
            static (s, _) => s.EditVoxelBox(
                new Int3(1, 0, 0),
                new Int3(2, 1, 1),
                new AtmosVoxelBoxEdit { Classification = new VoxelClassification(VoxelClassification.RoomSolid) }));

        yield return Case(
            "Voxel mixture, temperature",
            static (s, c) => ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).Temperature = 260f + 3.1f * v));

        yield return Case(
            "Voxel mixture, temperature of an empty voxel",
            static (s, _) => s.GetVoxelGasMixture(Second(s), Empty).Temperature = 260f);

        yield return Case(
            "Voxel mixture, SetMoles",
            static (s, c) => ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).SetMoles(Carbon, 0.9f + 0.03f * v)));

        yield return Case(
            "Voxel mixture, AdjustMoles",
            static (s, c) => ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).AdjustMoles(Air, -0.4f - 0.01f * v)));

        yield return Case(
            "Voxel mixture, AddGas",
            static (s, c) => ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).AddGas(Carbon, 0.33f + 0.02f * v, 345f)));

        yield return Case("Voxel mixture, Clear", static (s, c) => s.GetVoxelGasMixture(c, 3).Clear());
        yield return Case(
            "Voxel mixture, Remove",
            static (s, c) => ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).Remove(0.17f + 0.01f * v)));

        yield return Case(
            "Voxel mixture, RemoveRatio",
            static (s, c) => ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).RemoveRatio(0.37f)));

        yield return Case(
            "Voxel mixture, TransferTo a pooled mixture",
            static (s, c) =>
            {
                var tank = s.World.CreateGasMixture(0.5f, 300f);
                ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).TransferTo(tank, 0.21f));
            });

        yield return Case(
            "Pooled mixture, TransferTo a voxel",
            static (s, c) =>
            {
                var tank = s.World.CreateGasMixture(0.5f, 300f);
                tank.AddGas(Oxygen, 30f, 350f);
                tank.AddGas(Carbon, 20f, 350f);
                ForEachVoxel(c, v => tank.TransferTo(s.GetVoxelGasMixture(c, v), 0.43f));
            });

        yield return Case(
            "Pooled mixture out of ID order, both ways",
            static (s, c) =>
            {
                var tank = s.World.CreateGasMixture(0.5f, 300f);
                tank.AddGas(Carbon, 20f, 350f);
                tank.AddGas(Oxygen, 30f, 350f);
                ForEachVoxel(c, v => s.GetVoxelGasMixture(c, v).TransferTo(tank, 0.21f));
                ForEachVoxel(c, v => tank.TransferTo(s.GetVoxelGasMixture(c, v), 0.43f));
                tank.Remove(1.7f).Dispose();
            });

        yield return Case(
            "SetVoxelGasVolume, each mode",
            static (s, c) => ForEachVoxel(c, v => s.SetVoxelGasVolume(c, v, 0.3f + 0.01f * v, GasVolumeModes[v % 3])));

        yield return Case(
            "ChangeVoxelGasVolume, then ResetVoxelGasVolume",
            static (s, c) =>
            {
                ForEachVoxel(c, v => s.ChangeVoxelGasVolume(c, v, -0.55f + 0.002f * v, GasVolumeModes[v % 3]));
                ForEachVoxel(c, v => s.ResetVoxelGasVolume(c, v, GasVolumeModes[(v + 1) % 3]));
            });

        yield return Case(
            "SetAtmosConfig, heat capacity",
            static (s, _) =>
            {
                var config = CreateConfig();
                config.GasRegistry.Replace(Air, config.GasRegistry[Air] with { MolarHeatCapacityAtConstantVolume = 24.9f });
                s.World.SetAtmosConfig(config);
            });

        yield return Case(
            "SetAtmosConfig, voxel volume",
            static (s, _) =>
            {
                var config = CreateConfig();
                config.VoxelVolume = 3.7f;
                s.World.SetAtmosConfig(config);
            });
    }

    [TestCaseSource(nameof(Writes))]
    public void HostWrite_LeavesDerivedStateAsARefreshDoes(Action<AtmosSimulation, AtmosChunkHandle> write)
    {
        using var simulation = CreatePopulated(out var chunk);
        var world = simulation.World;
        var initial = world.CaptureCheckpoint();
        world.StartRecording();
        write(simulation, chunk);
        var head = world.CaptureCheckpoint();
        var recording = world.StopRecording();

        AssertCachesMatchRefresh(simulation, "live");

        world.ReplayTo(initial, recording.Operations, head.Position);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(head.ComputeStateHash()), "replayed state hash");
        AssertCachesMatchRefresh(world.Simulations[0], "replayed");
    }

    [Test]
    public void ConfigChangeQueuedByAStage_LeavesDerivedStateAsARefreshDoes()
    {
        using var simulation = CreatePopulated(out _);
        var config = CreateConfig();
        config.VoxelVolume = 3.7f;
        simulation.World.Solvers.Register("test/set-config", context => context.World.SetAtmosConfig(config));

        simulation.World.Tick();

        Assert.That(simulation.World.Config.VoxelVolume, Is.EqualTo(3.7f));
        AssertCachesMatchRefresh(simulation, "after the tick");
    }

    [Test]
    public void RestoreCheckpoint_LeavesDerivedStateAsARefreshDoes()
    {
        using var simulation = CreatePopulated(out _);
        var world = simulation.World;
        var checkpoint = world.CaptureCheckpoint();
        using var other = CreatePopulated(out _);
        other.World.RestoreCheckpoint(checkpoint);

        AssertCachesMatchRefresh(other.World.Simulations[0], "restored");
    }

    [Test]
    public void GridRestoreUnderAnotherConfig_LeavesDerivedStateAsARefreshDoes()
    {
        using var simulation = CreatePopulated(out _);
        var checkpoint = simulation.CaptureCheckpoint();
        var config = CreateConfig();
        config.VoxelVolume = 3.7f;
        simulation.World.SetAtmosConfig(config);

        // The grid checkpoint carries the caches of the old voxel volume, and no configuration.
        simulation.RestoreCheckpoint(checkpoint);

        AssertCachesMatchRefresh(simulation, "restored");
    }

    // The saved world and the target world have different voxel volumes and floors, so a restore that kept the
    // target's gas volume inputs would compute other pressures and fail the hash.
    [Test]
    public void RestoreWithOccupiedVolume_IntoAWorldWithAnotherConfig_GivesTheSavedPressures()
    {
        using var simulation = CreatePopulated(out var chunk);
        ForEachVoxel(chunk, v => simulation.SetVoxelGasVolume(chunk, v, 0.15f + 0.01f * v, GasVolumeModes[v % 3]));
        var saved = simulation.World.CaptureCheckpoint();
        var sink = new StateBinarySink();
        NumosState.Write(ref sink, saved);
        var reader = new StateReader(sink.WrittenSpan);
        var decoded = NumosState.Read<AtmosWorldCheckpoint>(ref reader, saved.Config.GasRegistry);

        using var other = CreatePopulated(out _);
        var config = CreateConfig();
        config.VoxelVolume = 3.7f;
        config.MinimumGasVolumeFraction = 0.5f;
        other.World.SetAtmosConfig(config);
        other.World.RestoreCheckpoint(decoded);
        var restored = other.World.Simulations[0];

        var expected = new List<(float GasVolume, float Pressure)>();
        var actual = new List<(float GasVolume, float Pressure)>();
        ForEachVoxel(
            chunk,
            v =>
            {
                var before = simulation.GetVoxelSnapshot(chunk, v);
                var after = restored.GetVoxelSnapshot(chunk, v);
                expected.Add((before.GasVolume, before.Pressure));
                actual.Add((after.GasVolume, after.Pressure));
            });

        Assert.Multiple(() =>
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(other.World.ComputeStateHash(), Is.EqualTo(saved.ComputeStateHash()));
        });

        AssertCachesMatchRefresh(restored, "restored");
    }

    private static TestCaseData Case(string name, Action<AtmosSimulation, AtmosChunkHandle> write)
    {
        return new TestCaseData(write).SetArgDisplayNames(name);
    }

    private static void ForEachVoxel(AtmosChunkHandle chunk, Action<ushort> write)
    {
        for (ushort voxel = 0; voxel < Size * Size * Size; voxel++)
            write(voxel);
    }

    private static AtmosChunkHandle Second(AtmosSimulation simulation)
    {
        return simulation.GetChunkHandles().Single(static handle => handle.Position == Int3.PosX);
    }

    /// <summary>
    ///     Two chunks. Each voxel of the first receives carbon, air, and then oxygen, so the channel order differs from
    ///     the gas ID order. The amounts and temperatures vary by voxel, so a rounding difference shows somewhere.
    ///     The second chunk holds air in every voxel but <see cref="Empty" />.
    /// </summary>
    private static AtmosSimulation CreatePopulated(out AtmosChunkHandle chunk)
    {
        var simulation = new AtmosSimulation(CreateConfig(), Size, Size, Size, NumosLayouts.Legacy, 960);
        chunk = SimTestHelpers.CreateOpenChunk(simulation, default);
        var second = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        for (ushort voxel = 0; voxel < Size * Size * Size; voxel++)
        {
            float temperature = 270f + 1.7f * voxel;
            simulation.AddGasToVoxel(chunk, voxel, Carbon, 0.7f + 0.031f * voxel, temperature);
            simulation.AddGasToVoxel(chunk, voxel, Air, 3.1f + 0.057f * voxel, temperature);
            simulation.AddGasToVoxel(chunk, voxel, Oxygen, 0.9f + 0.019f * voxel, temperature);
            if (voxel != Empty)
                simulation.AddGasToVoxel(second, voxel, Air, 2.3f + 0.041f * voxel, 300f);
        }

        return simulation;
    }

    private static AtmosConfig CreateConfig()
    {
        return new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 20.786f },
                new GasProperties { Name = "Oxygen", MolarHeatCapacityAtConstantVolume = 21.13f },
                new GasProperties { Name = "Carbon", MolarHeatCapacityAtConstantVolume = 28.46f },
                new GasProperties { Name = "Trace", MolarHeatCapacityAtConstantVolume = 37.1f }
            ]
        };
    }

    /// <summary>
    ///     Copies the caches of every chunk, refreshes the chunk, and requires the refresh to change no bit.
    /// </summary>
    private static void AssertCachesMatchRefresh(AtmosSimulation simulation, string when)
    {
        AtmosConfigSnapshot snapshot = simulation.Config;
        var mismatches = new List<string>();
        foreach (var handle in simulation.GetChunkHandles())
        {
            var chunk = simulation.Kernel.GetChunkForDangerousAccess(handle.Position);
            float[] pressures = chunk.TotalPressure.AsSpan().ToArray();
            float[] heatCapacities = chunk.TotalHeatCapacity.AsSpan().ToArray();
            bool[] vacuum = chunk.IsVacuum.AsSpan().ToArray();
            DerivedStateRefresh.RefreshChunk(chunk, snapshot);
            for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
            {
                if (BitConverter.SingleToInt32Bits(pressures[voxel]) != BitConverter.SingleToInt32Bits(chunk.TotalPressure[voxel]))
                    mismatches.Add(
                        $"{handle.Position} voxel {voxel} pressure {pressures[voxel]:R}, refresh {chunk.TotalPressure[voxel]:R}");

                if (BitConverter.SingleToInt32Bits(heatCapacities[voxel]) !=
                    BitConverter.SingleToInt32Bits(chunk.TotalHeatCapacity[voxel]))
                    mismatches.Add(
                        $"{handle.Position} voxel {voxel} heat capacity {heatCapacities[voxel]:R}, refresh {chunk.TotalHeatCapacity[voxel]:R}");

                if (vacuum[voxel] != chunk.IsVacuum[voxel])
                    mismatches.Add($"{handle.Position} voxel {voxel} vacuum {vacuum[voxel]}, refresh {chunk.IsVacuum[voxel]}");
            }
        }

        Assert.That(mismatches, Is.Empty, $"{when}: {mismatches.Count} cache values differ from a refresh");
    }
}