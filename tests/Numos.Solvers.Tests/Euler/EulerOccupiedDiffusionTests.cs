using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     Species diffusion of the <c>euler-flow</c> stage through the faces of voxels with occupied volume, inside a
///     chunk and across a chunk face.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EulerOccupiedDiffusionTests
{
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;

    /// <summary>
    ///     A holds air and B the unit gas at equal pressure and temperature, so one tick moves gas only by diffusion.
    ///     B has the gas volume <c>s·V</c>, so the face is open over <c>o = s</c>. At 1 atm and <c>D = 0.5</c>, each
    ///     side sends about 2.5% of its gas, under the cap. The air that reaches B then scales with <c>o</c>.
    /// </summary>
    [TestCase(false, 0.5f)]
    [TestCase(false, 0.25f)]
    [TestCase(true, 0.5f)]
    [TestCase(true, 0.25f)]
    public void DiffusionAcrossAFace_ScalesWithTheOpenFraction(bool acrossChunks, float share)
    {
        float open = DiffusedAir(acrossChunks, 1f);
        float narrowed = DiffusedAir(acrossChunks, share);
        TestContext.Out.WriteLine($"air into B: {open:E4} mol at s = 1, {narrowed:E4} mol at s = {share}");
        Assert.That(open, Is.GreaterThan(0f), "air crosses the open face");
        Assert.That(narrowed / open, Is.EqualTo(share).Within(1e-3).Percent, "rate over the open rate");
    }

    /// <summary>
    ///     Both voxels hold the same concentration of each gas at 0.01 atm, and B has half the gas volume. The low
    ///     pressure raises <c>D·f·Δt</c> to about 2.5, so each side hits the <c>n/7</c> cap. Capped before the volume
    ///     scale, the two sides send <c>(n_A/7)·o</c> and <c>(n_B/7)·2·o</c>, which are equal. Capped after it, B
    ///     sends only half of what A sends, and gas drifts into B.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EqualConcentrationsWithTheCapEngaged_ExchangeNothing(bool acrossChunks)
    {
        var config = CreateConfig(diffusivity: 0.5f);
        using var simulation = CreatePair(config, acrossChunks, out var a, out var b);
        float moles = SimTestHelpers.MolesFor(config, 0.01f * Atmosphere, Temperature);
        foreach ((AtmosChunkHandle chunk, ushort voxel) in new[] { a, b })
        {
            simulation.AddGasToVoxel(chunk, voxel, SimTestHelpers.EulerAirGasName, 0.75f * moles, Temperature);
            simulation.AddGasToVoxel(chunk, voxel, SimTestHelpers.EulerUnitGasName, 0.25f * moles, Temperature);
        }

        simulation.SetVoxelGasVolume(b.Chunk, b.Voxel, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);
        float[] before = [Moles(simulation, a, SimTestHelpers.EulerAirGasId), Moles(simulation, b, SimTestHelpers.EulerAirGasId)];
        for (int tick = 0; tick < 5; tick++)
            simulation.Tick();

        float[] after = [Moles(simulation, a, SimTestHelpers.EulerAirGasId), Moles(simulation, b, SimTestHelpers.EulerAirGasId)];
        TestContext.Out.WriteLine($"air in B: {before[1]:R} -> {after[1]:R} mol, net {after[1] - before[1]:E3}");
        Assert.Multiple(() =>
        {
            Assert.That(after[0], Is.EqualTo(before[0]).Within(1e-4).Percent, "air in A");
            Assert.That(after[1], Is.EqualTo(before[1]).Within(1e-4).Percent, "air in B");
        });
    }

    /// <summary>
    ///     P at (3, 1, 1) has a tenth of the voxel volume and six open faces: four into its chunk, one into the
    ///     chunk at +x, and one into a void at (3, 1, 2). The other neighbours of the void are solid, so only P drains
    ///     into it. P starts with the unit gas and the room with air, at 1 atm. At <c>D = 50</c> every transfer of P
    ///     hits the cap, so P sends <c>(n/7)·10·0.1</c> through each face, 6/7 of its gas in total.
    /// </summary>
    /// <remarks>
    ///     The sweeps drain most of P into the void and refill it with air before diffusion runs. A run with
    ///     <c>D = 0</c> gives that state. The two runs differ only by diffusion, which conserves moles except for the
    ///     seventh of P that goes into the void.
    /// </remarks>
    [Test]
    public void NarrowVoxelAtLargeDiffusivity_StaysNonNegativeAndConservesMoles()
    {
        AtmosChunkSnapshot[] diffused = RunNarrowVoxel(diffusivity: 50f, out float diffusedTotal);
        AtmosChunkSnapshot[] swept = RunNarrowVoxel(diffusivity: 0f, out float sweptTotal);
        int p = Index(3, 1, 1);
        float drained = (SimTestHelpers.Moles(swept[0], SimTestHelpers.EulerAirGasId, p) +
                         SimTestHelpers.Moles(swept[0], SimTestHelpers.EulerUnitGasId, p)) / 7f;

        float least = float.PositiveInfinity;
        foreach (AtmosChunkSnapshot snapshot in diffused)
        {
            foreach (int gasId in new[] { SimTestHelpers.EulerAirGasId, SimTestHelpers.EulerUnitGasId })
            {
                for (int index = 0; index < snapshot.Temperature.Length; index++)
                    least = MathF.Min(least, SimTestHelpers.Moles(snapshot, gasId, index));
            }
        }

        TestContext.Out.WriteLine(
            $"P {7f * drained:R} -> {SimTestHelpers.Moles(diffused[0], SimTestHelpers.EulerAirGasId, p) + SimTestHelpers.Moles(diffused[0], SimTestHelpers.EulerUnitGasId, p):R} mol, " +
            $"least moles {least:R}; total {sweptTotal:R} -> {diffusedTotal:R}, " +
            $"drained {drained:R}");

        Assert.Multiple(() =>
        {
            Assert.That(least, Is.GreaterThanOrEqualTo(0f), "no negative moles");
            Assert.That(diffusedTotal, Is.EqualTo(sweptTotal - drained).Within(1e-5).Percent, "moles");
        });
    }

    private static float DiffusedAir(bool acrossChunks, float share)
    {
        var config = CreateConfig(diffusivity: 0.5f);
        using var simulation = CreatePair(config, acrossChunks, out var a, out var b);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        simulation.AddGasToVoxel(a.Chunk, a.Voxel, SimTestHelpers.EulerAirGasName, moles, Temperature);
        simulation.AddGasToVoxel(b.Chunk, b.Voxel, SimTestHelpers.EulerUnitGasName, moles, Temperature);
        if (share < 1f)
            simulation.SetVoxelGasVolume(b.Chunk, b.Voxel, share * config.VoxelVolume, GasVolumeMode.Delete);

        simulation.Tick();
        return Moles(simulation, b, SimTestHelpers.EulerAirGasId);
    }

    private static AtmosChunkSnapshot[] RunNarrowVoxel(float diffusivity, out float total)
    {
        const int size = 4;
        var config = CreateConfig(diffusivity);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, size, size, size, out var left);
        var right = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        var solid = new VoxelClassification(VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(left, 3, 1, 2, new VoxelClassification(VoxelClassification.RoomVoid));
        simulation.SetVoxelClassification(left, 2, 1, 2, solid);
        simulation.SetVoxelClassification(left, 3, 0, 2, solid);
        simulation.SetVoxelClassification(left, 3, 2, 2, solid);
        simulation.SetVoxelClassification(left, 3, 1, 3, solid);
        simulation.SetVoxelClassification(right, 0, 1, 2, solid);

        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        ushort p = Index(3, 1, 1);
        foreach (AtmosChunkHandle chunk in new[] { left, right })
        {
            for (ushort index = 0; index < size * size * size; index++)
            {
                if (simulation.GetVoxelSnapshot(chunk, index).RoomId is VoxelClassification.RoomSolid or VoxelClassification.RoomVoid)
                    continue;

                string gas = chunk == left && index == p ? SimTestHelpers.EulerUnitGasName : SimTestHelpers.EulerAirGasName;
                simulation.AddGasToVoxel(chunk, index, gas, moles, Temperature);
            }
        }

        simulation.SetVoxelGasVolume(left, p, 0.1f * config.VoxelVolume, GasVolumeMode.Delete);
        simulation.Tick();
        AtmosChunkSnapshot[] snapshots = [simulation.GetChunkSnapshot(left), simulation.GetChunkSnapshot(right)];
        total = SimTestHelpers.TotalMoles(snapshots);
        return snapshots;
    }

    private static AtmosConfig CreateConfig(float diffusivity)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
            config.GasRegistry.SetTransport(gasId, diffusivity);

        return config;
    }

    /// <summary>
    ///     Builds two air voxels side by side along x: two voxels of one chunk, or the voxels of two one-voxel chunks.
    /// </summary>
    private static AtmosSimulation CreatePair(
        AtmosConfig config, bool acrossChunks, out (AtmosChunkHandle Chunk, ushort Voxel) a,
        out (AtmosChunkHandle Chunk, ushort Voxel) b)
    {
        AtmosSimulation simulation = SimTestHelpers.CreateEulerSimulation(config, acrossChunks ? 1 : 2, 1, 1, out var first);
        a = (first, 0);
        b = acrossChunks ? (SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX), (ushort)0) : (first, (ushort)1);
        return simulation;
    }

    private static float Moles(AtmosSimulation simulation, (AtmosChunkHandle Chunk, ushort Voxel) cell, int gasId)
    {
        return SimTestHelpers.Moles(simulation.GetChunkSnapshot(cell.Chunk), gasId, cell.Voxel);
    }

    private static ushort Index(int x, int y, int z)
    {
        return (ushort)SimTestHelpers.Index(x, y, z, 4, 4);
    }
}
