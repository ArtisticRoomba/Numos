using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     These tests cover the gas volume and <c>R/V_i</c> cache of a chunk. Each test starts from one 4x4x4 chunk at the
///     origin and writes the occupied volumes through the chunk setters.
/// </summary>
[TestFixture]
public sealed class GasVolumeCacheTests
{
    private const int Size = 4;

    private static AtmosKernel CreateKernel(AtmosConfig? config = null)
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        if (config != null)
            kernel.SetAtmosConfig(config.CreateSnapshot());

        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        return kernel;
    }

    private static AtmosChunk Chunk(AtmosKernel kernel)
    {
        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        return chunk;
    }

    // The world applies a configuration change in this order.
    private static void ChangeConfig(AtmosKernel kernel, AtmosConfig config)
    {
        var snapshot = config.CreateSnapshot();
        Assert.That(kernel.GetAtmosConfig().HasSameDerivedStateRule(snapshot), Is.False);
        kernel.SetAtmosConfig(snapshot);
        kernel.RefreshDerivedState();
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }

    private static float Coefficient(float gasVolume)
    {
        return AtmosPhysicalConstants.MolarGasConstant / gasVolume;
    }

    private static void AssertUnoccupied(AtmosChunk chunk, AtmosConfigSnapshot config, params int[] occupied)
    {
        for (int index = 0; index < chunk.VoxelCount; index++)
        {
            if (occupied.Contains(index))
                continue;

            Assert.That(Bits(chunk.GasVolumes![index]), Is.EqualTo(Bits(config.VoxelVolume)), $"voxel {index}");
            Assert.That(
                Bits(chunk.PressurePerMoleKelvin![index]),
                Is.EqualTo(Bits(config.PressurePerMoleKelvin)),
                $"voxel {index}");
        }
    }

    [Test]
    public void UnoccupiedVoxels_HoldTheBitsOfTheConfigCoefficient()
    {
        var kernel = CreateKernel(new AtmosConfig { VoxelVolume = 0.7f });
        var chunk = Chunk(kernel);
        ushort index = chunk.GetIndex(1, 2, 3);

        chunk.SetHostOccupiedVolume(index, 0.2f);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.HasOccupiedVolume, Is.True);
            AssertUnoccupied(chunk, kernel.GetAtmosConfig(), index);
        });
    }

    [Test]
    public void OccupiedVoxel_GivesTheGasConstantOverItsGasVolume()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel);
        ushort index = chunk.GetIndex(2, 2, 2);
        float expected = AtmosConfigDefaults.VoxelVolume - 0.25f - 0.125f;

        chunk.SetHostOccupiedVolume(index, 0.25f);
        chunk.SetStageOccupiedVolume(index, 0.125f);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes![index], Is.EqualTo(expected));
            Assert.That(Bits(chunk.PressurePerMoleKelvin![index]), Is.EqualTo(Bits(Coefficient(expected))));
            Assert.That(kernel.GetVoxelSnapshot(Int3.Zero, index).GasVolume, Is.EqualTo(expected));
        });
    }

    [TestCase(0.7f, 0.3f)]
    [TestCase(0.75f, 0.5f)]
    public void GasVolume_StopsAtTheFloor(float host, float stage)
    {
        var kernel = CreateKernel(new AtmosConfig { VoxelVolume = 2f, MinimumGasVolumeFraction = 0.25f });
        var chunk = Chunk(kernel);
        ushort index = chunk.GetIndex(0, 1, 2);

        chunk.SetHostOccupiedVolume(index, host * 2f);
        chunk.SetStageOccupiedVolume(index, stage * 2f);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes![index], Is.EqualTo(0.5f));
            Assert.That(Bits(chunk.PressurePerMoleKelvin![index]), Is.EqualTo(Bits(Coefficient(0.5f))));
            Assert.That(kernel.GetVoxelSnapshot(Int3.Zero, index).GasVolume, Is.EqualTo(0.5f));
        });
    }

    [Test]
    public void GateOffAndOn_ReusesTheArrays_AndRefillsAfterAConfigChange()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel);
        ushort first = chunk.GetIndex(1, 1, 1);
        ushort second = chunk.GetIndex(3, 0, 2);
        chunk.SetHostOccupiedVolume(first, 0.5f);
        float[] volumes = chunk.GasVolumes!;
        float[] coefficients = chunk.PressurePerMoleKelvin!;

        chunk.SetHostOccupiedVolume(first, 0f);
        Assert.That(chunk.HasOccupiedVolume, Is.False);

        ChangeConfig(kernel, new AtmosConfig { VoxelVolume = 2f, MinimumGasVolumeFraction = 0.5f });
        chunk.SetStageOccupiedVolume(second, 1.5f);

        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes, Is.SameAs(volumes));
            Assert.That(chunk.PressurePerMoleKelvin, Is.SameAs(coefficients));
            Assert.That(chunk.GasVolumes![second], Is.EqualTo(1f));
            Assert.That(Bits(chunk.PressurePerMoleKelvin![second]), Is.EqualTo(Bits(Coefficient(1f))));
            AssertUnoccupied(chunk, kernel.GetAtmosConfig(), second);
        });
    }

    [TestCase(VoxelClassification.RoomSolid)]
    [TestCase(VoxelClassification.RoomVoid)]
    public void VoxelClassification_ToSolidOrVoid_RefreshesTheVoxel(int roomId)
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel);
        ushort classified = chunk.GetIndex(1, 1, 1);
        ushort other = chunk.GetIndex(2, 1, 1);
        chunk.SetHostOccupiedVolume(classified, 0.75f);
        chunk.SetStageOccupiedVolume(other, 0.5f);

        kernel.SetVoxelClassification(Int3.Zero, classified, new VoxelClassification(roomId));

        Assert.Multiple(() =>
        {
            Assert.That(chunk.HasOccupiedVolume, Is.True);
            Assert.That(chunk.GasVolumes![other], Is.EqualTo(0.5f));
            AssertUnoccupied(chunk, kernel.GetAtmosConfig(), other);
        });
    }

    [Test]
    public void ChunkClassification_ToSolid_TurnsTheGateOff()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel);
        chunk.SetHostOccupiedVolume(chunk.GetIndex(1, 1, 1), 0.75f);

        kernel.SetChunkClassification(Int3.Zero, new VoxelClassification(VoxelClassification.RoomSolid));

        Assert.That(chunk.HasOccupiedVolume, Is.False);
    }

    [Test]
    public void EachWrite_RefreshesItsVoxel()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel);
        ushort first = chunk.GetIndex(0, 0, 0);
        ushort second = chunk.GetIndex(3, 3, 3);

        chunk.SetHostOccupiedVolume(first, 0.5f);
        chunk.SetHostOccupiedVolume(second, 0.75f);
        chunk.SetHostOccupiedVolume(second, 0.25f);
        chunk.SetStageOccupiedVolume(first, 0.25f);
        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes![first], Is.EqualTo(0.25f));
            Assert.That(chunk.GasVolumes[second], Is.EqualTo(0.75f));
            AssertUnoccupied(chunk, kernel.GetAtmosConfig(), first, second);
        });

        // The first voxel is unoccupied again while the gate stays on, so it takes the configuration's bits.
        chunk.SetHostOccupiedVolume(first, 0f);
        chunk.SetStageOccupiedVolume(first, 0f);
        Assert.That(chunk.HasOccupiedVolume, Is.True);
        AssertUnoccupied(chunk, kernel.GetAtmosConfig(), second);

        // A negative occupied volume gives more gas volume than the voxel.
        chunk.SetHostOccupiedVolume(second, -0.5f);
        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes![second], Is.EqualTo(1.5f));
            Assert.That(Bits(chunk.PressurePerMoleKelvin![second]), Is.EqualTo(Bits(Coefficient(1.5f))));
        });
    }

    [Test]
    public void ConfigChange_UpdatesAnOccupiedVacuumChunk()
    {
        var kernel = CreateKernel();
        var chunk = Chunk(kernel);
        ushort index = chunk.GetIndex(1, 2, 1);
        chunk.SetHostOccupiedVolume(index, 0.75f);
        Assert.That(chunk.ActiveGasCount, Is.Zero);

        ChangeConfig(kernel, new AtmosConfig { VoxelVolume = 2f });
        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes![index], Is.EqualTo(1.25f));
            Assert.That(Bits(chunk.PressurePerMoleKelvin![index]), Is.EqualTo(Bits(Coefficient(1.25f))));
            AssertUnoccupied(chunk, kernel.GetAtmosConfig(), index);
        });

        ChangeConfig(kernel, new AtmosConfig { VoxelVolume = 2f, MinimumGasVolumeFraction = 0.75f });
        Assert.Multiple(() =>
        {
            Assert.That(chunk.GasVolumes![index], Is.EqualTo(1.5f));
            Assert.That(Bits(chunk.PressurePerMoleKelvin![index]), Is.EqualTo(Bits(Coefficient(1.5f))));
            AssertUnoccupied(chunk, kernel.GetAtmosConfig(), index);
        });
    }

    [Test]
    public void Restore_BuildsTheCacheFromTheRestoredConfig()
    {
        var config = new AtmosConfig { VoxelVolume = 2f, MinimumGasVolumeFraction = 0.3f };
        var source = CreateKernel(config);
        var sourceChunk = Chunk(source);
        ushort floored = sourceChunk.GetIndex(1, 1, 1);
        ushort partial = sourceChunk.GetIndex(2, 3, 0);
        sourceChunk.SetHostOccupiedVolume(floored, 1.9f);
        sourceChunk.SetStageOccupiedVolume(partial, 0.5f);
        var checkpoint = source.CaptureCheckpoint();

        var target = CreateKernel(new AtmosConfig { VoxelVolume = 0.5f, MinimumGasVolumeFraction = 0.2f });
        Chunk(target).SetStageOccupiedVolume(5, 0.1f);

        // The world applies the checkpoint's configuration before the kernel installs the chunks.
        target.SetAtmosConfig(config.CreateSnapshot());
        target.RestoreCheckpoint(checkpoint, 0);
        var restored = Chunk(target);

        Assert.Multiple(() =>
        {
            Assert.That(restored, Is.Not.SameAs(sourceChunk));
            Assert.That(restored.GasVolumes![floored], Is.EqualTo(0.6f));
            Assert.That(restored.GasVolumes[partial], Is.EqualTo(1.5f));
            Assert.That(restored.GasVolumes, Is.EqualTo(sourceChunk.GasVolumes));
            Assert.That(
                restored.PressurePerMoleKelvin!.Select(Bits),
                Is.EqualTo(sourceChunk.PressurePerMoleKelvin!.Select(Bits)));

            AssertUnoccupied(restored, target.GetAtmosConfig(), floored, partial);
            Assert.That(
                target.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(checkpoint.ComputeStateHash()));
        });
    }

    // A reader that hoists the configuration out of a voxel loop must get the bits that the simulation uses, also
    // from values that the snapshot rules replace.
    [TestCase(2f, 0.3f)]
    [TestCase(-1f, 0.3f)]
    [TestCase(2f, float.NaN)]
    [TestCase(2f, 4f)]
    public void MinimumGasVolume_OfTheConfigMatchesTheSnapshot(float voxelVolume, float fraction)
    {
        var config = new AtmosConfig { VoxelVolume = voxelVolume, MinimumGasVolumeFraction = fraction };
        var snapshot = config.CreateSnapshot();

        Assert.Multiple(() =>
        {
            Assert.That(Bits(config.GetMinimumGasVolume()), Is.EqualTo(Bits(snapshot.MinimumGasVolume)));
            Assert.That(Bits(config.GetVoxelVolume()), Is.EqualTo(Bits(snapshot.GetVoxelVolume())));
        });
    }
}