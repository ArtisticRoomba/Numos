using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     The kernel's gas volume calls store a voxel's host occupied volume and apply the rule of a
///     <see cref="GasVolumeMode" /> to the voxel's gas. Each test starts from a 4x4x4 chunk at the origin and, for most
///     tests, its six face neighbours, all air, with two gases of different heat capacity.
/// </summary>
[TestFixture]
public sealed class GasVolumeChangeTests
{
    private const int Size = 4;
    private const float AirCv = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;
    private const float LightCv = 12.5f;
    private const float VoxelVolume = 2.5f;

    private static readonly Int3[] Neighbors = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ];
    private static readonly Int3[] AllChunks = [Int3.Zero, .. Neighbors];
    private static readonly GasVolumeMode[] Modes = [GasVolumeMode.Compress, GasVolumeMode.Displace, GasVolumeMode.Delete];

    private static AtmosConfigSnapshot CreateConfig(float minimumGasVolumeFraction = 0.1f)
    {
        var config = new AtmosConfig
        {
            VoxelVolume = VoxelVolume,
            MinimumGasVolumeFraction = minimumGasVolumeFraction
        };
        config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = AirCv });
        config.GasRegistry.Add(new GasProperties { Name = "Light", MolarHeatCapacityAtConstantVolume = LightCv });
        return config.CreateSnapshot();
    }

    private static AtmosKernel CreateKernel(bool withNeighbors = true)
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.SetAtmosConfig(CreateConfig());
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        if (withNeighbors)
        {
            foreach (var neighbor in Neighbors)
                kernel.CreateAndRegisterChunk(neighbor, Size, Size, Size);
        }

        return kernel;
    }

    private static AtmosChunk Chunk(AtmosKernel kernel, Int3 position)
    {
        Assert.That(kernel.TryGetChunk(position, out var chunk), Is.True);
        return chunk;
    }

    private static ushort Index(int x, int y, int z) => (ushort)(x + Size * (y + Size * z));

    private static int Bits(float value) => BitConverter.SingleToInt32Bits(value);

    // Every voxel gets a different amount of the two gases at a different temperature. Thus a share that lands in the
    // wrong voxel or at the wrong temperature changes the totals.
    private static void FillEverything(AtmosKernel kernel)
    {
        int seed = 1;
        foreach (var position in AllChunks)
        {
            if (!kernel.TryGetChunk(position, out _))
                continue;

            for (int index = 0; index < Size * Size * Size; index++)
            {
                seed = seed * 1103515245 + 12345;
                float air = 0.5f + (seed >>> 16 & 0xFF) / 128f;
                float light = 0.25f + (seed >>> 8 & 0x7F) / 256f;
                float temperature = 250f + (seed >>> 4 & 0x7F);
                kernel.AddGasToVoxel(position, (ushort)index, 0, air, temperature);
                kernel.AddGasToVoxel(position, (ushort)index, 1, light, temperature);
            }
        }
    }

    private static (double Air, double Light, double Energy) Totals(AtmosKernel kernel)
    {
        double air = 0d;
        double light = 0d;
        double energy = 0d;
        foreach (var position in AllChunks)
        {
            if (!kernel.TryGetChunk(position, out var chunk))
                continue;

            for (int channel = 0; channel < chunk.ActiveGasCount; channel++)
            {
                var gas = chunk.ActiveGases[channel];
                double cv = gas.GasId == 0 ? AirCv : LightCv;
                for (int index = 0; index < chunk.VoxelCount; index++)
                {
                    double moles = gas.Moles[index];
                    if (gas.GasId == 0) air += moles;
                    else light += moles;

                    energy += moles * cv * chunk.Temperature[index];
                }
            }
        }

        return (air, light, energy);
    }

    private static void AssertConserved((double Air, double Light, double Energy) before, AtmosKernel kernel)
    {
        var after = Totals(kernel);
        Assert.Multiple(() =>
        {
            Assert.That(after.Air, Is.EqualTo(before.Air).Within(before.Air * 1e-6));
            Assert.That(after.Light, Is.EqualTo(before.Light).Within(before.Light * 1e-6));
            Assert.That(after.Energy, Is.EqualTo(before.Energy).Within(before.Energy * 1e-6));
        });
    }

    private static float Moles(AtmosKernel kernel, Int3 position, ushort index, int gasId)
    {
        var chunk = Chunk(kernel, position);
        int channel = chunk.FindGasChannel(gasId);
        return channel < 0 ? 0f : chunk.ActiveGases[channel].Moles[index];
    }

    private static float Pressure(AtmosKernel kernel, ushort index) => Chunk(kernel, Int3.Zero).TotalPressure[index];

    private static float Temperature(AtmosKernel kernel, ushort index) => Chunk(kernel, Int3.Zero).Temperature[index];

    // Surrounds the corner voxel (0, 0, 0) of a chunk without neighbours with the three classifications given, so it
    // has no receiver unless one of them is air or void.
    private static AtmosKernel CreateCornerKernel(int around)
    {
        var kernel = CreateKernel(withNeighbors: false);
        foreach (ushort index in new[] { Index(1, 0, 0), Index(0, 1, 0), Index(0, 0, 1) })
            kernel.SetVoxelClassification(Int3.Zero, index, new VoxelClassification(around));

        kernel.AddGasToVoxel(Int3.Zero, Index(0, 0, 0), 0, 2f, 300f);
        kernel.AddGasToVoxel(Int3.Zero, Index(0, 0, 0), 1, 0.5f, 300f);
        return kernel;
    }

    // 300 K · 2^0.4 for a diatomic ideal gas at half the volume. The pressure gains the factor 2 of the volume.
    [Test]
    public void Compress_FollowsTheIsentrope_AndComesBack()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort index = Index(1, 1, 1);
        kernel.AddGasToVoxel(Int3.Zero, index, 0, 1f, 300f);
        float pressure = Pressure(kernel, index);

        float reached = kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(reached, Is.EqualTo(VoxelVolume / 2f));
            Assert.That(Moles(kernel, Int3.Zero, index, 0), Is.EqualTo(1f));
            Assert.That(Temperature(kernel, index), Is.EqualTo(395.85f).Within(0.01f));
            Assert.That(Pressure(kernel, index) / pressure, Is.EqualTo(2.639f).Within(1e-3f));
        });

        float back = kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(back, Is.EqualTo(VoxelVolume));
            Assert.That(Temperature(kernel, index), Is.EqualTo(300f).Within(300f * 1e-6f));
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(Chunk(kernel, Int3.Zero).HasOccupiedVolume, Is.False);
        });

        // A host occupied volume of -float.MaxValue is finite, but the next change overflows it.
        kernel.SetVoxelGasVolume(Int3.Zero, index, float.MaxValue, GasVolumeMode.Delete);
        float host = Chunk(kernel, Int3.Zero).HostOccupiedVolume[index];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            kernel.ChangeVoxelGasVolume(Int3.Zero, index, float.MaxValue, GasVolumeMode.Delete));
        Assert.That(Chunk(kernel, Int3.Zero).HostOccupiedVolume[index], Is.EqualTo(host));
    }

    [Test]
    public void Writes_ClampAtTheFloor_WithBothFieldsCounted()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = Index(1, 2, 3);
        const float floor = VoxelVolume * 0.1f;
        chunk.SetStageOccupiedVolume(index, VoxelVolume / 2f);

        float reached = kernel.SetVoxelGasVolume(Int3.Zero, index, 0f, GasVolumeMode.Delete);
        float noRoom = kernel.ChangeVoxelGasVolume(Int3.Zero, index, -VoxelVolume, GasVolumeMode.Delete);
        float grown = kernel.ChangeVoxelGasVolume(Int3.Zero, index, 0.5f, GasVolumeMode.Delete);

        Assert.Multiple(() =>
        {
            Assert.That(reached, Is.EqualTo(floor).Within(1e-6f));
            Assert.That(chunk.HostOccupiedVolume[index], Is.EqualTo(VoxelVolume / 2f - floor - 0.5f).Within(1e-6f));
            Assert.That(noRoom, Is.EqualTo(0f).Within(1e-6f));
            Assert.That(grown, Is.EqualTo(0.5f).Within(1e-6f));
            Assert.That(chunk.GetGasVolume(index), Is.EqualTo(floor + 0.5f).Within(1e-6f));
            Assert.That(chunk.StageOccupiedVolume[index], Is.EqualTo(VoxelVolume / 2f));
        });
    }

    // A larger floor in a later configuration leaves the stored field under it. A write then never takes more volume
    // from the voxel, but it can give volume back.
    [Test]
    public void BelowTheFloorAfterAConfigChange_GrowsButNeverShrinks()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = Index(2, 2, 2);
        kernel.SetVoxelGasVolume(Int3.Zero, index, 0.15f * VoxelVolume, GasVolumeMode.Delete);
        float host = chunk.HostOccupiedVolume[index];
        kernel.SetAtmosConfig(CreateConfig(minimumGasVolumeFraction: 0.2f));
        kernel.RefreshDerivedState();
        Assert.That(chunk.GetGasVolume(index), Is.EqualTo(0.2f * VoxelVolume).Within(1e-6f));

        float shrink = kernel.ChangeVoxelGasVolume(Int3.Zero, index, -0.1f, GasVolumeMode.Delete);
        Assert.Multiple(() =>
        {
            Assert.That(shrink, Is.Zero);
            Assert.That(Bits(chunk.HostOccupiedVolume[index]), Is.EqualTo(Bits(host)));
        });

        float stillUnder = kernel.ChangeVoxelGasVolume(Int3.Zero, index, 0.05f, GasVolumeMode.Delete);
        float grow = kernel.ChangeVoxelGasVolume(Int3.Zero, index, 0.25f, GasVolumeMode.Delete);
        Assert.Multiple(() =>
        {
            Assert.That(stillUnder, Is.Zero);
            Assert.That(grow, Is.EqualTo(0.15f * VoxelVolume + 0.3f - 0.2f * VoxelVolume).Within(1e-6f));
            Assert.That(chunk.HostOccupiedVolume[index], Is.EqualTo(host - 0.3f).Within(1e-6f));
        });
    }

    [Test]
    public void Delete_KeepsPressureAndTemperature_AndRemovesTheShareThatNoLongerFits()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ushort index = Index(1, 2, 1);
        float air = Moles(kernel, Int3.Zero, index, 0);
        float light = Moles(kernel, Int3.Zero, index, 1);
        float temperature = Temperature(kernel, index);
        float pressure = Pressure(kernel, index);
        float neighbor = Moles(kernel, Int3.Zero, Index(2, 2, 1), 0);

        kernel.SetVoxelGasVolume(Int3.Zero, index, 0.25f * VoxelVolume, GasVolumeMode.Delete);

        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, index, 0), Is.EqualTo(air * 0.25f).Within(air * 1e-6f));
            Assert.That(Moles(kernel, Int3.Zero, index, 1), Is.EqualTo(light * 0.25f).Within(light * 1e-6f));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(temperature)));
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(Moles(kernel, Int3.Zero, Index(2, 2, 1), 0), Is.EqualTo(neighbor));
        });
    }

    [Test]
    public void Displace_ConservesGasAndEnergy_KeepsTheSource_AndWakesTheReceiverChunk()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        foreach (var position in AllChunks)
            kernel.SleepChunk(position);

        var before = Totals(kernel);
        ushort index = Index(0, 1, 2);
        float air = Moles(kernel, Int3.Zero, index, 0);
        float temperature = Temperature(kernel, index);
        float pressure = Pressure(kernel, index);
        float across = Moles(kernel, Int3.NegX, Index(Size - 1, 1, 2), 0);

        kernel.SetVoxelGasVolume(Int3.Zero, index, 0.4f * VoxelVolume, GasVolumeMode.Displace);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, index, 0), Is.EqualTo(air * 0.4f).Within(air * 1e-6f));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(temperature)));
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(
                Moles(kernel, Int3.NegX, Index(Size - 1, 1, 2), 0),
                Is.EqualTo(across + air * 0.6f / 6f).Within(1e-5f));
            Assert.That(Chunk(kernel, Int3.Zero).IsAwake, Is.True);
            Assert.That(Chunk(kernel, Int3.NegX).IsAwake, Is.True);
            Assert.That(Chunk(kernel, Int3.PosY).IsAwake, Is.False);
        });
    }

    // Displace without a receiver keeps the gas in the voxel, so it ends in the state that Compress gives.
    [Test]
    public void Displace_WithoutAReceiver_Compresses()
    {
        var displaced = CreateCornerKernel(VoxelClassification.RoomSolid);
        var compressed = CreateCornerKernel(VoxelClassification.RoomSolid);
        ushort index = Index(0, 0, 0);
        float air = Moles(displaced, Int3.Zero, index, 0);

        displaced.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Displace);
        compressed.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(Moles(displaced, Int3.Zero, index, 0), Is.EqualTo(air));
            Assert.That(Temperature(displaced, index), Is.GreaterThan(300f));
            Assert.That(
                displaced.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(compressed.CaptureCheckpoint().ComputeStateHash()));
        });
    }

    [Test]
    public void Displace_IntoVoid_DiscardsTheShareThatNoLongerFits()
    {
        var kernel = CreateCornerKernel(VoxelClassification.RoomVoid);
        ushort index = Index(0, 0, 0);
        float air = Moles(kernel, Int3.Zero, index, 0);
        float pressure = Pressure(kernel, index);

        kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Displace);

        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, index, 0), Is.EqualTo(air / 2f).Within(air * 1e-6f));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(300f)));
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(Totals(kernel).Air, Is.EqualTo(air / 2f).Within(air * 1e-6f));
        });
    }

    [Test]
    public void GrowthUnderDelete_KeepsMolesAndTemperature()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ushort index = Index(1, 1, 2);
        kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Compress);
        var before = Totals(kernel);
        float air = Moles(kernel, Int3.Zero, index, 0);
        float temperature = Temperature(kernel, index);
        float pressure = Pressure(kernel, index);

        float change = kernel.ChangeVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Delete);

        Assert.Multiple(() =>
        {
            Assert.That(change, Is.EqualTo(VoxelVolume / 2f));
            Assert.That(Bits(Moles(kernel, Int3.Zero, index, 0)), Is.EqualTo(Bits(air)));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(temperature)));
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure / 2f).Within(pressure * 1e-6f));
            Assert.That(Totals(kernel), Is.EqualTo(before));
        });
    }

    [Test]
    public void Reset_LeavesTheStageOccupiedVolume()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = Index(3, 0, 1);
        chunk.SetStageOccupiedVolume(index, 0.25f * VoxelVolume);
        kernel.SetVoxelGasVolume(Int3.Zero, index, 0.3f * VoxelVolume, GasVolumeMode.Compress);

        float reached = kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Compress);

        Assert.Multiple(() =>
        {
            Assert.That(reached, Is.EqualTo(0.75f * VoxelVolume));
            Assert.That(Bits(chunk.HostOccupiedVolume[index]), Is.Zero);
            Assert.That(chunk.StageOccupiedVolume[index], Is.EqualTo(0.25f * VoxelVolume));
        });
    }

    [Test]
    public void ReclassificationToSolid_ResetsTheFields_AndTheCacheFollows()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = Index(1, 1, 1);
        kernel.AddGasToVoxel(Int3.Zero, index, 0, 1f, 300f);
        kernel.SetVoxelGasVolume(Int3.Zero, index, 0.5f * VoxelVolume, GasVolumeMode.Compress);
        Assert.That(chunk.HasOccupiedVolume, Is.True);

        kernel.SetVoxelClassification(Int3.Zero, index, VoxelClassification.RoomSolid);
        Assert.Multiple(() =>
        {
            Assert.That(chunk.HostOccupiedVolume[index], Is.Zero);
            Assert.That(chunk.HasOccupiedVolume, Is.False);
            Assert.That(chunk.GetGasVolume(index), Is.EqualTo(VoxelVolume));
            Assert.That(chunk.PressurePerMoleKelvin![index], Is.EqualTo(kernel.GetAtmosConfig().PressurePerMoleKelvin));
            Assert.Throws<InvalidOperationException>(() =>
                kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume, GasVolumeMode.Delete));
        });

        kernel.SetVoxelClassification(Int3.Zero, index, new VoxelClassification(0));
        Assert.That(chunk.GetGasVolume(index), Is.EqualTo(VoxelVolume));
    }

    // A host moves a displacer from A to B: it releases A, which pulls gas from its ring, then displaces B. A has room
    // again, so it takes part of what B pushes out.
    [Test]
    public void MovingDisplacer_ConservesGas_AndTheReleasedVoxelReceivesPartOfTheNextPush()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ushort a = Index(1, 1, 1);
        ushort b = Index(2, 1, 1);
        kernel.SetVoxelGasVolume(Int3.Zero, a, VoxelVolume / 2f, GasVolumeMode.Displace);
        var before = Totals(kernel);

        kernel.ResetVoxelGasVolume(Int3.Zero, a, GasVolumeMode.Displace);
        float released = Moles(kernel, Int3.Zero, a, 0);
        float pushed = Moles(kernel, Int3.Zero, b, 0) / 2f;
        kernel.SetVoxelGasVolume(Int3.Zero, b, VoxelVolume / 2f, GasVolumeMode.Displace);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, a, 0), Is.EqualTo(released + pushed / 6f).Within(1e-5f));
            Assert.That(Chunk(kernel, Int3.Zero).HostOccupiedVolume[a], Is.Zero);
        });
    }

    private const float RoomAir = 1.6f;
    private const float RoomLight = 0.4f;
    private const float RoomTemperature = 293.15f;

    private static void FillUniform(AtmosKernel kernel)
    {
        foreach (var position in AllChunks)
        {
            if (!kernel.TryGetChunk(position, out var chunk))
                continue;

            for (int index = 0; index < chunk.VoxelCount; index++)
            {
                kernel.AddGasToVoxel(position, (ushort)index, 0, RoomAir, RoomTemperature);
                kernel.AddGasToVoxel(position, (ushort)index, 1, RoomLight, RoomTemperature);
            }
        }
    }

    private static Dictionary<(Int3 Position, int Index), int[]> SnapshotBits(AtmosKernel kernel)
    {
        var bits = new Dictionary<(Int3, int), int[]>();
        foreach (var position in AllChunks)
        {
            if (!kernel.TryGetChunk(position, out var chunk))
                continue;

            for (int index = 0; index < chunk.VoxelCount; index++)
            {
                int[] values = new int[chunk.ActiveGasCount + 2];
                for (int channel = 0; channel < chunk.ActiveGasCount; channel++)
                    values[channel] = Bits(chunk.ActiveGases[channel].Moles[index]);

                values[^2] = Bits(chunk.Temperature[index]);
                values[^1] = Bits(chunk.TotalPressure[index]);
                bits[(position, index)] = values;
            }
        }

        return bits;
    }

    private static void AssertBitsKeptOutside(
        Dictionary<(Int3 Position, int Index), int[]> before, AtmosKernel kernel, params (Int3, int)[] changed)
    {
        var after = SnapshotBits(kernel);
        var allowed = changed.ToHashSet();
        var moved = before.Keys.Where(key => !allowed.Contains(key) && !before[key].SequenceEqual(after[key])).ToArray();
        Assert.That(moved, Is.Empty);
    }

    // The first ring of an interior voxel of the chunk at the origin.
    private static (Int3, int)[] InteriorRing(int x, int y, int z)
    {
        return
        [
            (Int3.Zero, Index(x - 1, y, z)), (Int3.Zero, Index(x + 1, y, z)), (Int3.Zero, Index(x, y - 1, z)),
            (Int3.Zero, Index(x, y + 1, z)), (Int3.Zero, Index(x, y, z - 1)), (Int3.Zero, Index(x, y, z + 1))
        ];
    }

    // Removing a 0.3·V table under Displace takes back the gas that the table pushed out. The voxel returns to the
    // room's pressure, temperature and moles bit for bit here, so the refill does not heat it. Only the voxel and its
    // first ring change.
    [Test]
    public void DisplaceGrowth_AfterADisplaceShrink_RestoresTheRoom()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        ushort index = Index(1, 2, 1);
        var ring = InteriorRing(1, 2, 1);
        float pressure = Pressure(kernel, index);
        var original = SnapshotBits(kernel);

        kernel.SetVoxelGasVolume(Int3.Zero, index, 0.7f * VoxelVolume, GasVolumeMode.Displace);
        var before = Totals(kernel);
        kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Displace);

        AssertConserved(before, kernel);
        AssertBitsKeptOutside(original, kernel, [(Int3.Zero, index), .. ring]);
        Assert.Multiple(() =>
        {
            Assert.That(Bits(Pressure(kernel, index)), Is.EqualTo(Bits(pressure)));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(RoomTemperature)));
            Assert.That(Bits(Moles(kernel, Int3.Zero, index, 0)), Is.EqualTo(Bits(RoomAir)));
            Assert.That(Bits(Moles(kernel, Int3.Zero, index, 1)), Is.EqualTo(Bits(RoomLight)));
            foreach (var (_, neighbor) in ring)
            {
                Assert.That(Bits(Temperature(kernel, (ushort)neighbor)), Is.EqualTo(Bits(RoomTemperature)));
                Assert.That(Moles(kernel, Int3.Zero, (ushort)neighbor, 0), Is.EqualTo(RoomAir).Within(RoomAir * 1e-6f));
            }
        });
    }

    // A 0.6·V tank moves across a chunk face with the two documented calls. Every pull takes room gas at the room's
    // temperature, so no voxel heats. Without the pull, each released voxel sat at 0.4 of the room's pressure and its
    // refill by flow compressed the gas in it.
    [Test]
    public void MovingTank_UnderDisplace_KeepsEveryTemperature()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        (Int3 Position, ushort Index)[] path =
        [
            (Int3.Zero, Index(0, 1, 2)), (Int3.Zero, Index(1, 1, 2)), (Int3.Zero, Index(2, 1, 2)),
            (Int3.Zero, Index(3, 1, 2)), (Int3.PosX, Index(0, 1, 2)), (Int3.PosX, Index(1, 1, 2))
        ];
        const float tank = 0.6f * VoxelVolume;
        var before = Totals(kernel);
        float roomPressure = Chunk(kernel, Int3.Zero).TotalPressure[Index(2, 2, 2)];
        kernel.ChangeVoxelGasVolume(path[0].Position, path[0].Index, -tank, GasVolumeMode.Displace);
        float largestChange = 0f;
        float lowestReleased = float.MaxValue;
        for (int step = 1; step < path.Length; step++)
        {
            var (from, fromIndex) = path[step - 1];
            kernel.ResetVoxelGasVolume(from, fromIndex, GasVolumeMode.Displace);
            lowestReleased = Math.Min(lowestReleased, Chunk(kernel, from).TotalPressure[fromIndex] / roomPressure);
            kernel.ChangeVoxelGasVolume(path[step].Position, path[step].Index, -tank, GasVolumeMode.Displace);
            foreach (var position in AllChunks)
            {
                var chunk = Chunk(kernel, position);
                for (int index = 0; index < chunk.VoxelCount; index++)
                    largestChange = Math.Max(largestChange, Math.Abs(chunk.Temperature[index] - RoomTemperature));
            }
        }

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(largestChange, Is.Zero);
            Assert.That(lowestReleased, Is.GreaterThan(0.999f));
        });
    }

    // Compress leaves the voxel at 2^1.4 of its ring, so a Displace reset finds no neighbour at or above its pressure.
    // It pulls nothing and keeps its moles.
    [Test]
    public void DisplaceGrowth_AboveTheRing_PullsNothing()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        ushort index = Index(2, 1, 1);
        kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Compress);
        var original = SnapshotBits(kernel);
        float air = Moles(kernel, Int3.Zero, index, 0);
        float light = Moles(kernel, Int3.Zero, index, 1);
        float temperature = Temperature(kernel, index);

        kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Displace);

        AssertBitsKeptOutside(original, kernel, (Int3.Zero, index));
        Assert.Multiple(() =>
        {
            Assert.That(Bits(Moles(kernel, Int3.Zero, index, 0)), Is.EqualTo(Bits(air)));
            Assert.That(Bits(Moles(kernel, Int3.Zero, index, 1)), Is.EqualTo(Bits(light)));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(temperature)));
        });
    }

    // The corner voxel has three suppliers. Growing from the floor wants 9 times its gas, 0.3 of the room's moles from
    // each supplier, so the cap holds each to a quarter. The voxel ends at 0.1 + 3 · 0.25 = 0.85 of the room.
    [Test]
    public void DisplaceGrowth_FromTheFloor_TakesAtMostAQuarterFromEachSupplier()
    {
        var kernel = CreateKernel(withNeighbors: false);
        FillUniform(kernel);
        ushort index = Index(0, 0, 0);
        (Int3, int)[] ring = [(Int3.Zero, Index(1, 0, 0)), (Int3.Zero, Index(0, 1, 0)), (Int3.Zero, Index(0, 0, 1))];
        float pressure = Pressure(kernel, index);
        kernel.SetVoxelGasVolume(Int3.Zero, index, 0f, GasVolumeMode.Delete);
        var original = SnapshotBits(kernel);
        var before = Totals(kernel);

        kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Displace);

        AssertConserved(before, kernel);
        AssertBitsKeptOutside(original, kernel, [(Int3.Zero, index), .. ring]);
        Assert.Multiple(() =>
        {
            foreach (var (_, neighbor) in ring)
            {
                Assert.That(
                    Moles(kernel, Int3.Zero, (ushort)neighbor, 0), Is.EqualTo(0.75f * RoomAir).Within(RoomAir * 1e-6f));
                Assert.That(
                    Moles(kernel, Int3.Zero, (ushort)neighbor, 1), Is.EqualTo(0.75f * RoomLight).Within(RoomLight * 1e-6f));
            }

            Assert.That(Moles(kernel, Int3.Zero, index, 0), Is.EqualTo(0.85f * RoomAir).Within(RoomAir * 1e-5f));
            Assert.That(Pressure(kernel, index), Is.EqualTo(0.85f * pressure).Within(pressure * 1e-5f));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(RoomTemperature)));
        });
    }

    // A void or vacuum neighbour gives nothing, so a voxel with only those keeps its moles and temperature.
    [TestCase(VoxelClassification.RoomVoid)]
    [TestCase(0)]
    public void DisplaceGrowth_WithoutASupplier_KeepsMolesAndTemperature(int around)
    {
        var kernel = CreateCornerKernel(around);
        ushort index = Index(0, 0, 0);
        kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Delete);
        var original = SnapshotBits(kernel);
        float air = Moles(kernel, Int3.Zero, index, 0);
        float temperature = Temperature(kernel, index);
        float pressure = Pressure(kernel, index);

        kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Displace);

        AssertBitsKeptOutside(original, kernel, (Int3.Zero, index));
        Assert.Multiple(() =>
        {
            Assert.That(Bits(Moles(kernel, Int3.Zero, index, 0)), Is.EqualTo(Bits(air)));
            Assert.That(Bits(Temperature(kernel, index)), Is.EqualTo(Bits(temperature)));
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure / 2f).Within(pressure * 1e-6f));
        });
    }

    // The one supplier beside a void and a vacuum neighbour gives the whole want, because only suppliers count in Σw.
    [Test]
    public void DisplaceGrowth_BesideVoidAndVacuum_PullsEverythingFromTheSupplier()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort index = Index(0, 0, 0);
        ushort vacuum = Index(0, 1, 0);
        ushort supplier = Index(0, 0, 1);
        kernel.SetVoxelClassification(Int3.Zero, Index(1, 0, 0), new VoxelClassification(VoxelClassification.RoomVoid));
        kernel.AddGasToVoxel(Int3.Zero, index, 0, 2f, 300f);
        kernel.AddGasToVoxel(Int3.Zero, supplier, 0, 20f, 300f);
        float pressure = Pressure(kernel, index);
        kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Delete);
        var before = Totals(kernel);

        kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Displace);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, index, 0), Is.EqualTo(2f).Within(1e-5f));
            Assert.That(Moles(kernel, Int3.Zero, supplier, 0), Is.EqualTo(19f).Within(1e-5f));
            Assert.That(Chunk(kernel, Int3.Zero).IsVacuum[vacuum], Is.True);
            Assert.That(Pressure(kernel, index), Is.EqualTo(pressure).Within(pressure * 1e-6f));
        });
    }

    [Test]
    public void DisplaceGrowth_PullsAcrossAChunkFace_AndWakesTheSupplierChunk()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        ushort index = Index(0, 1, 2);
        ushort across = Index(Size - 1, 1, 2);
        kernel.SetVoxelGasVolume(Int3.Zero, index, VoxelVolume / 2f, GasVolumeMode.Displace);
        foreach (var position in AllChunks)
            kernel.SleepChunk(position);

        float pushed = Moles(kernel, Int3.NegX, across, 0);
        var before = Totals(kernel);
        kernel.ResetVoxelGasVolume(Int3.Zero, index, GasVolumeMode.Displace);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(pushed, Is.GreaterThan(RoomAir));
            Assert.That(Moles(kernel, Int3.NegX, across, 0), Is.EqualTo(RoomAir).Within(RoomAir * 1e-6f));
            Assert.That(Chunk(kernel, Int3.NegX).IsAwake, Is.True);
            Assert.That(Chunk(kernel, Int3.Zero).IsAwake, Is.True);
            Assert.That(Chunk(kernel, Int3.PosY).IsAwake, Is.False);
        });
    }

    // The voxel holds 1e-39 mol and grows by one float step, so it wants about 1e-46 mol, which each supplier's share
    // rounds to 0. The pull then has suppliers but an empty pool. The deposit still opened a commit on each supplier
    // chunk with zero deltas and advanced its revision once more. The change must end as a Delete growth does.
    [Test]
    public void DisplaceGrowth_ThatPullsNothing_LeavesTheSuppliersAsADeleteGrowthDoes()
    {
        var displaced = CreatePullUnderflow(out ushort index);
        var deleted = CreatePullUnderflow(out _);

        float displacedChange =
            displaced.ChangeVoxelGasVolume(Int3.Zero, index, VoxelVolume * 1e-7f, GasVolumeMode.Displace);
        float deletedChange = deleted.ChangeVoxelGasVolume(Int3.Zero, index, VoxelVolume * 1e-7f, GasVolumeMode.Delete);

        Assert.Multiple(() =>
        {
            Assert.That(displacedChange, Is.GreaterThan(0f));
            Assert.That(Bits(displacedChange), Is.EqualTo(Bits(deletedChange)));
            Assert.That(
                displaced.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(deleted.CaptureCheckpoint().ComputeStateHash()));
            foreach (var position in AllChunks)
            {
                Assert.That(Chunk(displaced, position).IsAwake, Is.EqualTo(Chunk(deleted, position).IsAwake));
                Assert.That(
                    Chunk(displaced, position).Version.Revision,
                    Is.EqualTo(Chunk(deleted, position).Version.Revision),
                    position.ToString());
            }
        });
    }

    // The voxel on the -x face of the centre chunk holds 1e-39 mol of air, a little under the voxel volume. Every other
    // voxel holds the room's gas, and every chunk sleeps.
    private static AtmosKernel CreatePullUnderflow(out ushort index)
    {
        var kernel = CreateKernel();
        index = Index(0, 1, 2);
        foreach (var position in AllChunks)
        {
            for (ushort voxel = 0; voxel < Size * Size * Size; voxel++)
            {
                if (position == Int3.Zero && voxel == index)
                    continue;

                kernel.AddGasToVoxel(position, voxel, 0, RoomAir, RoomTemperature);
                kernel.AddGasToVoxel(position, voxel, 1, RoomLight, RoomTemperature);
            }
        }

        kernel.AddGasToVoxel(Int3.Zero, index, 0, 1e-39f, RoomTemperature);
        kernel.ChangeVoxelGasVolume(Int3.Zero, index, -VoxelVolume * 1e-7f, GasVolumeMode.Delete);
        foreach (var position in AllChunks)
            kernel.SleepChunk(position);

        return kernel;
    }

    [Test]
    public void EveryMode_ThrowsDuringATick_BeforeAnyChange()
    {
        var kernel = CreateKernel();
        var idle = CreateKernel();
        FillEverything(kernel);
        FillEverything(idle);
        ushort index = Index(1, 1, 1);
        kernel.BeginWorldTick(1, 20);
        try
        {
            Assert.Multiple(() =>
            {
                foreach (var mode in Modes)
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        kernel.ChangeVoxelGasVolume(Int3.Zero, index, -1f, mode));
                    Assert.Throws<InvalidOperationException>(() =>
                        kernel.SetVoxelGasVolume(Int3.Zero, index, 1f, mode));
                    Assert.Throws<InvalidOperationException>(() =>
                        kernel.ResetVoxelGasVolume(Int3.Zero, index, mode));
                }
            });
        }
        finally
        {
            kernel.CompleteWorldTick();
        }

        idle.BeginWorldTick(1, 20);
        idle.CompleteWorldTick();
        Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(idle.CaptureCheckpoint().ComputeStateHash()));
    }

    [Test]
    public void InvalidArguments_Throw()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort index = Index(1, 1, 1);
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.ChangeVoxelGasVolume(Int3.Zero, index, float.NaN, GasVolumeMode.Delete));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.SetVoxelGasVolume(Int3.Zero, index, float.PositiveInfinity, GasVolumeMode.Delete));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.ResetVoxelGasVolume(Int3.Zero, index, (GasVolumeMode)3));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.ResetVoxelGasVolume(Int3.Zero, (ushort)(Size * Size * Size), GasVolumeMode.Delete));
            Assert.That(Chunk(kernel, Int3.Zero).HasOccupiedVolume, Is.False);
        });

        // A host occupied volume of -float.MaxValue is finite, but the next change overflows it.
        kernel.SetVoxelGasVolume(Int3.Zero, index, float.MaxValue, GasVolumeMode.Delete);
        float host = Chunk(kernel, Int3.Zero).HostOccupiedVolume[index];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            kernel.ChangeVoxelGasVolume(Int3.Zero, index, float.MaxValue, GasVolumeMode.Delete));
        Assert.That(Chunk(kernel, Int3.Zero).HostOccupiedVolume[index], Is.EqualTo(host));
    }

    // A -0 in a field would hash differently from +0 for the same state.
    [Test]
    public void NegativeZero_IsStoredAsPositiveZero()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var chunk = Chunk(kernel, Int3.Zero);
        ushort index = Index(0, 3, 0);
        chunk.SetHostOccupiedVolume(index, 0.5f);

        Assert.Multiple(() =>
        {
            Assert.That(Bits(chunk.ClampOccupiedVolume(index, OccupiedVolumeField.Stage, -0f)), Is.Zero);
            Assert.That(chunk.SetHostOccupiedVolume(index, -0f), Is.True);
            Assert.That(Bits(chunk.HostOccupiedVolume[index]), Is.Zero);
            Assert.That(chunk.SetStageOccupiedVolume(index, -0f), Is.False);
            Assert.That(Bits(chunk.StageOccupiedVolume[index]), Is.Zero);
            Assert.That(chunk.HasOccupiedVolume, Is.False);
        });
    }

    // A writer holds the chunk's per-voxel coefficients while the chunk has occupied volume. A change that turns the
    // gate on or off inside one writer must switch the coefficient that the later calls of that writer read.
    [Test]
    public void GateOnAndOff_InsideOneWriter_KeepsLaterPressuresCurrent([Values] bool asleep)
    {
        var kernel = CreateKernel(withNeighbors: false);
        FillEverything(kernel);
        var chunk = Chunk(kernel, Int3.Zero);
        if (asleep)
            kernel.SleepChunk(Int3.Zero);

        var config = kernel.GetAtmosConfig();
        ushort index = Index(2, 1, 3);
        var commit = new ChunkCommit();
        chunk.OpenWriter = commit;
        commit.Open(chunk, null, config, "tests/gas-volume", isChecked: false);
        commit.CaptureColumns();
        try
        {
            float applied = commit.ChangeVolume(index, OccupiedVolumeField.Stage, 0.75f * VoxelVolume, GasVolumeMode.Compress);
            Assert.That(applied, Is.EqualTo(0.75f * VoxelVolume));
            Assert.That(chunk.HasOccupiedVolume, Is.True);
            Assert.That(commit.BitsChanged, Is.True);

            commit.ApplyVoxel(index, [0.5f, 0f], 0d, out _);
            AssertPressure(chunk, index, AtmosPhysicalConstants.MolarGasConstant / (0.25f * VoxelVolume));

            commit.ChangeVolume(index, OccupiedVolumeField.Stage, 0f, GasVolumeMode.Compress);
            Assert.That(chunk.HasOccupiedVolume, Is.False);
            commit.ApplyVoxel(index, [0.5f, 0f], 0d, out _);
            AssertPressure(chunk, index, config.PressurePerMoleKelvin);
        }
        finally
        {
            commit.Close();
            chunk.OpenWriter = null;
        }
    }

    // The room holds the same gas everywhere, and the tank is placed under Delete, so both voxels of the move start at
    // the room's pressure and temperature. The entered voxel loses the share that no longer fits at its own state, and
    // the left voxel gains the same share of room with it, so both keep the room's state. Only the two voxels change.
    [Test]
    public void Move_BetweenEqualStates_KeepsPressureAndTemperatureOfBoth()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        float pressure = Pressure(kernel, Index(2, 2, 2));
        kernel.ChangeVoxelGasVolume(Int3.Zero, from, -0.6f * VoxelVolume, GasVolumeMode.Delete);
        var original = SnapshotBits(kernel);
        var before = Totals(kernel);

        float moved = kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, 0.6f * VoxelVolume);

        AssertConserved(before, kernel);
        AssertBitsKeptOutside(original, kernel, (Int3.Zero, from), (Int3.Zero, to));
        var chunk = Chunk(kernel, Int3.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(0.6f * VoxelVolume));
            Assert.That(chunk.HostOccupiedVolume[from], Is.Zero);
            Assert.That(chunk.HostOccupiedVolume[to], Is.EqualTo(0.6f * VoxelVolume));
            Assert.That(Bits(Temperature(kernel, from)), Is.EqualTo(Bits(RoomTemperature)));
            Assert.That(Bits(Temperature(kernel, to)), Is.EqualTo(Bits(RoomTemperature)));
            // The Delete shrink stores the pressure from n · V_new / V_old, which rounds by a few ulps.
            Assert.That(Pressure(kernel, to), Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(Pressure(kernel, from), Is.EqualTo(pressure).Within(pressure * 1e-6f));
            Assert.That(Moles(kernel, Int3.Zero, from, 0), Is.EqualTo(RoomAir).Within(RoomAir * 1e-6f));
            Assert.That(Moles(kernel, Int3.Zero, from, 1), Is.EqualTo(RoomLight).Within(RoomLight * 1e-6f));
        });
    }

    // Half of the entered voxel's gas leaves at its own temperature. The left voxel mixes it in at constant volume, so
    // its temperature is the heat-capacity-weighted mean of the two.
    [Test]
    public void Move_BetweenUnequalStates_ConservesMolesAndEnergy_AndMixesTheTemperature()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ushort from = Index(1, 1, 1);
        ushort to = Index(1, 2, 1);
        kernel.SetVoxelGasVolume(Int3.Zero, from, VoxelVolume / 2f, GasVolumeMode.Delete);
        float[] fromMoles = [Moles(kernel, Int3.Zero, from, 0), Moles(kernel, Int3.Zero, from, 1)];
        float[] toMoles = [Moles(kernel, Int3.Zero, to, 0), Moles(kernel, Int3.Zero, to, 1)];
        float fromTemperature = Temperature(kernel, from);
        float toTemperature = Temperature(kernel, to);
        float toPressure = Pressure(kernel, to);
        double fromCapacity = fromMoles[0] * (double)AirCv + fromMoles[1] * (double)LightCv;
        double inCapacity = (toMoles[0] * (double)AirCv + toMoles[1] * (double)LightCv) / 2d;
        double mixed = (fromCapacity * fromTemperature + inCapacity * toTemperature) / (fromCapacity + inCapacity);
        var original = SnapshotBits(kernel);
        var before = Totals(kernel);

        float moved = kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, VoxelVolume);

        AssertConserved(before, kernel);
        AssertBitsKeptOutside(original, kernel, (Int3.Zero, from), (Int3.Zero, to));
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(VoxelVolume / 2f));
            Assert.That(Math.Abs(fromTemperature - toTemperature), Is.GreaterThan(1f));
            Assert.That(Temperature(kernel, from), Is.EqualTo(mixed).Within(1e-3));
            Assert.That(Bits(Temperature(kernel, to)), Is.EqualTo(Bits(toTemperature)));
            Assert.That(Pressure(kernel, to), Is.EqualTo(toPressure).Within(toPressure * 1e-6f));
            for (int gas = 0; gas < 2; gas++)
            {
                Assert.That(Moles(kernel, Int3.Zero, to, gas), Is.EqualTo(toMoles[gas] / 2f).Within(toMoles[gas] * 1e-6f));
                Assert.That(
                    Moles(kernel, Int3.Zero, from, gas),
                    Is.EqualTo(fromMoles[gas] + toMoles[gas] / 2f).Within(toMoles[gas] * 1e-6f));
            }
        });
    }

    // The left voxel holds 0.3·V, so a request of 0.8·V moves 0.3·V. A voxel already at 0.8·V keeps 0.1·V for its gas,
    // so only 0.1·V of room is left in it.
    [Test]
    public void Move_ClampsToTheHostOccupiedVolumeOfTheLeftVoxel_AndTheFloorOfTheEnteredVoxel()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        ushort full = Index(2, 2, 1);
        kernel.ChangeVoxelGasVolume(Int3.Zero, from, -0.3f * VoxelVolume, GasVolumeMode.Delete);
        kernel.ChangeVoxelGasVolume(Int3.Zero, full, -0.8f * VoxelVolume, GasVolumeMode.Delete);

        float first = kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, 0.8f * VoxelVolume);
        float second = kernel.MoveVoxelOccupiedVolume(Int3.Zero, to, Int3.Zero, full, 0.3f * VoxelVolume);

        var chunk = Chunk(kernel, Int3.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(0.3f * VoxelVolume));
            Assert.That(second, Is.EqualTo(0.1f * VoxelVolume).Within(1e-6f));
            Assert.That(chunk.GetGasVolume(full), Is.EqualTo(0.1f * VoxelVolume).Within(1e-6f));
            Assert.That(chunk.HostOccupiedVolume[from], Is.Zero);
            Assert.That(chunk.HostOccupiedVolume[to], Is.EqualTo(0.2f * VoxelVolume).Within(1e-6f));
        });
    }

    // Nothing leaves a vacuum voxel, so the left voxel only gains room and its pressure falls with it.
    [Test]
    public void Move_IntoAVacuumVoxel_MovesOnlyTheRoom()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        kernel.AddGasToVoxel(Int3.Zero, from, 0, 2f, 300f);
        kernel.SetVoxelGasVolume(Int3.Zero, from, VoxelVolume / 2f, GasVolumeMode.Delete);
        float pressure = Pressure(kernel, from);
        float moles = Moles(kernel, Int3.Zero, from, 0);

        float moved = kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, VoxelVolume);

        var chunk = Chunk(kernel, Int3.Zero);
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(VoxelVolume / 2f));
            Assert.That(chunk.IsVacuum[to], Is.True);
            Assert.That(chunk.HostOccupiedVolume[to], Is.EqualTo(VoxelVolume / 2f));
            Assert.That(chunk.GetGasVolume(from), Is.EqualTo(VoxelVolume));
            Assert.That(Bits(Moles(kernel, Int3.Zero, from, 0)), Is.EqualTo(Bits(moles)));
            Assert.That(Temperature(kernel, from), Is.EqualTo(300f));
            Assert.That(Pressure(kernel, from), Is.EqualTo(pressure / 2f).Within(pressure * 1e-6f));
        });
    }

    // A vacuum voxel that the object leaves receives the gas at the entered voxel's temperature. Its own half of the
    // voxel was empty, so it ends at half the entered voxel's pressure.
    [Test]
    public void Move_FromAVacuumVoxel_GivesItTheGasThatNoLongerFits()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        kernel.SetVoxelGasVolume(Int3.Zero, from, VoxelVolume / 2f, GasVolumeMode.Delete);
        kernel.AddGasToVoxel(Int3.Zero, to, 0, 2f, 280f);
        kernel.AddGasToVoxel(Int3.Zero, to, 1, 1f, 280f);
        float pressure = Pressure(kernel, to);
        var before = Totals(kernel);

        float moved = kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, VoxelVolume / 2f);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(VoxelVolume / 2f));
            Assert.That(Moles(kernel, Int3.Zero, from, 0), Is.EqualTo(1f));
            Assert.That(Moles(kernel, Int3.Zero, from, 1), Is.EqualTo(0.5f));
            Assert.That(Temperature(kernel, from), Is.EqualTo(280f).Within(1e-4f));
            Assert.That(Pressure(kernel, from), Is.EqualTo(pressure / 2f).Within(pressure * 1e-6f));
            Assert.That(Pressure(kernel, to), Is.EqualTo(pressure).Within(pressure * 1e-6f));
        });
    }

    [Test]
    public void Move_AcrossAChunkFace_WakesTheSleepingChunk()
    {
        var kernel = CreateKernel();
        FillUniform(kernel);
        ushort from = Index(0, 1, 2);
        ushort to = Index(Size - 1, 1, 2);
        kernel.ChangeVoxelGasVolume(Int3.Zero, from, -0.5f * VoxelVolume, GasVolumeMode.Delete);
        foreach (var position in AllChunks)
            kernel.SleepChunk(position);

        var before = Totals(kernel);
        float moved = kernel.MoveVoxelOccupiedVolume(Int3.Zero, 0, 1, 2, Int3.NegX, Size - 1, 1, 2, VoxelVolume);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.EqualTo(0.5f * VoxelVolume));
            Assert.That(Chunk(kernel, Int3.NegX).HostOccupiedVolume[to], Is.EqualTo(0.5f * VoxelVolume));
            Assert.That(Chunk(kernel, Int3.Zero).HostOccupiedVolume[from], Is.Zero);
            Assert.That(Chunk(kernel, Int3.NegX).IsAwake, Is.True);
            Assert.That(Chunk(kernel, Int3.Zero).IsAwake, Is.True);
            Assert.That(Chunk(kernel, Int3.PosY).IsAwake, Is.False);
        });
    }

    [Test]
    public void Move_ThrowsDuringATick_AndOnBadInput_BeforeAnyChange()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var idle = CreateKernel(withNeighbors: false);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        ushort solid = Index(3, 3, 3);
        ushort hole = Index(0, 3, 3);
        foreach (var target in new[] { kernel, idle })
        {
            FillEverything(target);
            target.SetVoxelClassification(Int3.Zero, solid, VoxelClassification.RoomSolid);
            target.SetVoxelClassification(Int3.Zero, hole, VoxelClassification.RoomVoid);
            target.ChangeVoxelGasVolume(Int3.Zero, from, -1f, GasVolumeMode.Delete);
        }

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, solid, 1f));
            Assert.Throws<InvalidOperationException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, hole, Int3.Zero, to, 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, -0.5f));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, float.PositiveInfinity));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, (ushort)(Size * Size * Size), 1f));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, 1, 1, 1, Int3.Zero, Size, 1, 1, 1f));
            Assert.Throws<KeyNotFoundException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.PosX, to, 1f));
        });

        kernel.BeginWorldTick(1, 20);
        try
        {
            Assert.Throws<InvalidOperationException>(() =>
                kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, 1f));
        }
        finally
        {
            kernel.CompleteWorldTick();
        }

        idle.BeginWorldTick(1, 20);
        idle.CompleteWorldTick();
        Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(idle.CaptureCheckpoint().ComputeStateHash()));
    }

    // A move of a voxel to itself, of 0, or from a voxel without host occupied volume changes no bit.
    [Test]
    public void Move_ThatAppliesNothing_ChangesNothing()
    {
        var kernel = CreateKernel(withNeighbors: false);
        FillEverything(kernel);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        kernel.ChangeVoxelGasVolume(Int3.Zero, from, -1f, GasVolumeMode.Delete);
        var hash = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.That(kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, from, 1f), Is.Zero);
            Assert.That(kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, 0f), Is.Zero);
            Assert.That(kernel.MoveVoxelOccupiedVolume(Int3.Zero, to, Int3.Zero, from, 1f), Is.Zero);
            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(hash));
        });
    }

    // The target's sum toHost + volume rounds. A move under half a float step of the target's host occupied volume
    // left the target's bits as they were, but the source lost the volume and the call reported it as moved. A move
    // of the source's whole host occupied volume that rounds up in the target would take the source below 0.
    [Test]
    public void Move_ThatRoundsAwayInTheTarget_ChangesNothing()
    {
        var kernel = CreateKernel(withNeighbors: false);
        FillEverything(kernel);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        ushort small = Index(1, 2, 1);
        kernel.ChangeVoxelGasVolume(Int3.Zero, from, -0.5f, GasVolumeMode.Delete);
        kernel.ChangeVoxelGasVolume(Int3.Zero, to, -2f, GasVolumeMode.Delete);
        kernel.ChangeVoxelGasVolume(Int3.Zero, small, -0.75f * (MathF.BitIncrement(2f) - 2f), GasVolumeMode.Delete);
        var hash = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.That(kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, 1e-7f), Is.Zero);
            Assert.That(kernel.MoveVoxelOccupiedVolume(Int3.Zero, small, Int3.Zero, to, 1f), Is.Zero);
            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(hash));
        });
    }

    // The target gains exactly the returned volume, and the source loses it within the rounding of one subtraction.
    [TestCase(0.7f, 1.3f, 0.1234567f)]
    [TestCase(0.3f, -0.6f, 0.2999999f)]
    [TestCase(1e-3f, 2.1f, 1e-3f)]
    public void Move_ConservesTheHostOccupiedVolume(float fromHost, float toHost, float volume)
    {
        var kernel = CreateKernel(withNeighbors: false);
        FillEverything(kernel);
        ushort from = Index(1, 1, 1);
        ushort to = Index(2, 1, 1);
        kernel.ChangeVoxelGasVolume(Int3.Zero, from, -fromHost, GasVolumeMode.Delete);
        kernel.ChangeVoxelGasVolume(Int3.Zero, to, -toHost, GasVolumeMode.Delete);
        var chunk = Chunk(kernel, Int3.Zero);
        Assert.That(Bits(chunk.HostOccupiedVolume[from]), Is.EqualTo(Bits(fromHost)));
        Assert.That(Bits(chunk.HostOccupiedVolume[to]), Is.EqualTo(Bits(toHost)));

        float moved = kernel.MoveVoxelOccupiedVolume(Int3.Zero, from, Int3.Zero, to, volume);

        float fromAfter = chunk.HostOccupiedVolume[from];
        float toAfter = chunk.HostOccupiedVolume[to];
        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.GreaterThan(0f));
            Assert.That(fromAfter, Is.GreaterThanOrEqualTo(0f));
            Assert.That(Bits(toAfter - toHost), Is.EqualTo(Bits(moved)));
            Assert.That(
                (double)fromAfter + toAfter,
                Is.EqualTo((double)fromHost + toHost).Within(0.5 * (MathF.BitIncrement(fromHost) - fromHost)));
        });
    }

    private static void AssertPressure(AtmosChunk chunk, ushort index, float coefficient)
    {
        float moles = 0f;
        for (int channel = 0; channel < chunk.ActiveGasCount; channel++)
            moles += chunk.ActiveGases[channel].Moles[index];

        float expected = GasLaw.Pressure(moles, chunk.Temperature[index], coefficient);
        Assert.That(Bits(chunk.TotalPressure[index]), Is.EqualTo(Bits(expected)));
    }
}
