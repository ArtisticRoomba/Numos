using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     Each kernel path outside <see cref="ChunkCommit" /> that stores or reports a grid voxel's pressure or volume uses
///     the voxel's own gas volume when the chunk has occupied volume, and the configured voxel volume for the other
///     voxels. Each test fills one 4x4x4 air chunk with gas, occupies a few voxels through
///     <see cref="AtmosChunk.SetHostOccupiedVolume" />, runs one path, and compares pressure bits with
///     <see cref="GasLaw.Pressure" />.
/// </summary>
[TestFixture]
public sealed class GasVolumeEnginePathTests
{
    private const int Size = 4;
    private const float HeavyCv = 20.8f;
    private const float LightCv = 12.5f;
    private const float VoxelVolume = 2.5f;
    private const float HostVolume = 0.75f;

    private static readonly ushort[] Occupied = [3, 21, 40];
    private static readonly ushort[] Probed = [3, 21, 40, 0, 22, 63];

    private static AtmosConfig CreateConfig(float voxelVolume = VoxelVolume)
    {
        var config = new AtmosConfig { VoxelVolume = voxelVolume };
        config.GasRegistry.Add(new GasProperties { Name = "Heavy", MolarHeatCapacityAtConstantVolume = HeavyCv });
        config.GasRegistry.Add(new GasProperties { Name = "Light", MolarHeatCapacityAtConstantVolume = LightCv });
        return config;
    }

    private static (AtmosKernel Kernel, AtmosChunk Chunk) CreateFilledChunk()
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.SetAtmosConfig(CreateConfig().CreateSnapshot());
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        chunk.Wake();
        Assert.That(chunk.ActiveAirCount, Is.EqualTo(chunk.VoxelCount));

        chunk.GetOrCreateGasChannel(0);
        chunk.GetOrCreateGasChannel(1);
        for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
        {
            chunk.ActiveGases[0].Moles[voxel] = 1f + 0.013f * voxel;
            chunk.ActiveGases[1].Moles[voxel] = 0.5f + 0.007f * (voxel % 17);
            chunk.Temperature[voxel] = 280f + 0.37f * voxel;
        }

        foreach (ushort voxel in Occupied)
            chunk.SetHostOccupiedVolume(voxel, HostVolume);

        DerivedStateRefresh.RefreshChunk(chunk, kernel.GetAtmosConfig());
        Assert.That(chunk.HasOccupiedVolume, Is.True);
        return (kernel, chunk);
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }

    private static float GasVolume(AtmosKernel kernel, int voxel)
    {
        float voxelVolume = kernel.GetAtmosConfig().VoxelVolume;
        return Occupied.Contains((ushort)voxel) ? voxelVolume - HostVolume : voxelVolume;
    }

    private static float TotalMoles(AtmosChunk chunk, int voxel)
    {
        float moles = 0f;
        for (int gas = 0; gas < chunk.ActiveGasCount; gas++)
            moles += chunk.ActiveGases[gas].Moles[voxel];

        return moles;
    }

    /// <summary>
    ///     Returns <c>n · T · R/V_i</c> from the voxel's stored moles and temperature, and checks that an occupied
    ///     voxel's value differs from the one with the configured volume.
    /// </summary>
    private static float ExpectedPressure(AtmosKernel kernel, AtmosChunk chunk, int voxel)
    {
        float moles = TotalMoles(chunk, voxel);
        float temperature = chunk.Temperature[voxel];
        float expected = GasLaw.Pressure(moles, temperature, AtmosPhysicalConstants.MolarGasConstant / GasVolume(kernel, voxel));

        if (Occupied.Contains((ushort)voxel))
        {
            float scalar = GasLaw.Pressure(moles, temperature, kernel.GetAtmosConfig().PressurePerMoleKelvin);
            Assert.That(Bits(expected), Is.Not.EqualTo(Bits(scalar)), $"voxel {voxel}");
        }

        return expected;
    }

    private static void AssertStoredPressures(AtmosKernel kernel, AtmosChunk chunk, IEnumerable<ushort> voxels)
    {
        Assert.Multiple(() =>
        {
            foreach (ushort voxel in voxels)
            {
                Assert.That(chunk.IsVacuum[voxel], Is.False, $"voxel {voxel}");
                Assert.That(
                    Bits(chunk.TotalPressure[voxel]),
                    Is.EqualTo(Bits(ExpectedPressure(kernel, chunk, voxel))),
                    $"voxel {voxel}");
            }
        });
    }

    [Test]
    public void RefreshAfterAConfigChange_UsesEachVoxelsGasVolume()
    {
        var (kernel, chunk) = CreateFilledChunk();
        AssertStoredPressures(kernel, chunk, Enumerable.Range(0, chunk.VoxelCount).Select(index => (ushort)index));

        kernel.SetAtmosConfig(CreateConfig(3f).CreateSnapshot());
        kernel.RefreshDerivedState();

        AssertStoredPressures(kernel, chunk, Enumerable.Range(0, chunk.VoxelCount).Select(index => (ushort)index));
    }

    [Test]
    public void HostInjection_UsesEachVoxelsGasVolume([Values] bool vent)
    {
        var (kernel, chunk) = CreateFilledChunk();
        foreach (ushort voxel in Probed)
        {
            if (vent)
                kernel.VentGasToVoxel(Int3.Zero, voxel, 1, 0.3f, 330f);
            else
                kernel.AddGasToVoxel(Int3.Zero, voxel, 1, 0.3f, 330f);
        }

        AssertStoredPressures(kernel, chunk, Probed);
    }

    [Test]
    public void VoxelBoxEdit_TemperatureAndGasFill_UseEachVoxelsGasVolume()
    {
        var (kernel, chunk) = CreateFilledChunk();
        kernel.EditVoxelBox(
            new EditVoxelBoxOperation(
                Int3.Zero,
                new Int3(Size - 1, Size - 1, Size - 1),
                AtmosVoxelBoxParts.Temperature,
                default,
                VoxelFaces.None,
                1f,
                290f,
                0f,
                []));

        AssertStoredPressures(kernel, chunk, Probed);

        kernel.EditVoxelBox(
            new EditVoxelBoxOperation(
                Int3.Zero,
                new Int3(Size - 1, Size - 1, Size - 1),
                AtmosVoxelBoxParts.None,
                default,
                VoxelFaces.None,
                1f,
                0f,
                315f,
                [new AtmosGasAmount(0, 0.4f)]));

        AssertStoredPressures(kernel, chunk, Probed);
    }

    [Test]
    public void SetVoxelTemperature_UsesEachVoxelsGasVolume()
    {
        var (kernel, chunk) = CreateFilledChunk();
        foreach (ushort voxel in Probed)
            kernel.SetVoxelTemperature(Int3.Zero, voxel, 305f + voxel);

        AssertStoredPressures(kernel, chunk, Probed);
    }

    [Test]
    public void VoxelMixtureReads_UseEachVoxelsGasVolume()
    {
        var (kernel, chunk) = CreateFilledChunk();
        long generation = chunk.Version.Generation;
        Assert.Multiple(() =>
        {
            foreach (ushort voxel in Probed)
            {
                float expected = ExpectedPressure(kernel, chunk, voxel);
                float volume = GasVolume(kernel, voxel);
                VoxelGasMixtureState state = kernel.CaptureVoxelMixture(Int3.Zero, generation, voxel);

                Assert.That(
                    Bits(kernel.GetVoxelMixtureVolume(Int3.Zero, generation, voxel)),
                    Is.EqualTo(Bits(volume)),
                    $"voxel {voxel}");

                Assert.That(
                    Bits(kernel.GetVoxelMixturePressure(Int3.Zero, generation, voxel)),
                    Is.EqualTo(Bits(expected)),
                    $"voxel {voxel}");

                Assert.That(Bits(state.Volume), Is.EqualTo(Bits(volume)), $"voxel {voxel}");
                Assert.That(Bits(state.Pressure), Is.EqualTo(Bits(expected)), $"voxel {voxel}");
            }
        });
    }

    [Test]
    public void VoxelMixtureWrites_UseEachVoxelsGasVolume()
    {
        var (kernel, chunk) = CreateFilledChunk();
        long generation = chunk.Version.Generation;
        ushort[] voxels = Probed;

        foreach (ushort voxel in voxels)
            kernel.SetVoxelMixtureMoles(Int3.Zero, generation, voxel, 0, 1.25f + voxel * 0.01f);

        AssertStoredPressures(kernel, chunk, voxels);

        foreach (ushort voxel in voxels)
            kernel.AdjustVoxelMixtureMoles(Int3.Zero, generation, voxel, 1, -0.125f);

        AssertStoredPressures(kernel, chunk, voxels);

        foreach (ushort voxel in voxels)
            kernel.AddVoxelMixtureGas(Int3.Zero, generation, voxel, 1, 0.2f, 350f);

        AssertStoredPressures(kernel, chunk, voxels);

        foreach (ushort voxel in voxels)
            kernel.SetVoxelMixtureTemperature(Int3.Zero, generation, voxel, 275f);

        AssertStoredPressures(kernel, chunk, voxels);

        foreach (ushort voxel in voxels)
        {
            var prepared = kernel.PrepareVoxelMixture(Int3.Zero, generation, voxel, 320f, [new(0, 0.9f)]);
            kernel.ReplaceVoxelMixture(Int3.Zero, generation, voxel, prepared);
        }

        AssertStoredPressures(kernel, chunk, voxels);
    }
}
