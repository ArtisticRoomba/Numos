using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Tests.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Legacy;

/// <summary>
///     <c>advection</c> and <c>boundary-flow</c> between voxels of unequal gas volume: bulk flow with the face volume
///     <c>V_f = o·V</c>, and species diffusion from each voxel's own concentration through the open fraction
///     <c>o</c>.
/// </summary>
[TestFixture]
public sealed class LegacyGasVolumeTests
{
    private const int TickRate = 960;
    private const int GasInterval = 48;
    private const int First = 0;
    private const int Second = 1;
    private const float Temperature = 300f;

    [Test]
    public void TheFaceCoefficient_IsTheMeanAndExactForEqualCells()
    {
        const float coefficient = AtmosPhysicalConstants.MolarGasConstant / 2.5f;
        Assert.Multiple(() =>
        {
            Assert.That(TransportPhysics.FacePressurePerMoleKelvin(coefficient, coefficient), Is.EqualTo(coefficient));
            Assert.That(TransportPhysics.FacePressurePerMoleKelvin(2f, 6f), Is.EqualTo(4f));
            Assert.That(TransportPhysics.FacePressurePerMoleKelvin(6f, 2f), Is.EqualTo(4f));
        });
    }

    /// <summary>
    ///     <see cref="GasVolumeMode.Delete" /> keeps the pressure, the temperature, and the mole fractions, so both
    ///     voxels hold the same concentration of each gas. Diffusion from the configured volume would send half as
    ///     much from the smaller voxel, and gas would drift into it.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EqualConcentrationsInUnequalVolumes_ExchangeNothing(bool acrossChunks)
    {
        using var world = CreateWorld(bulkFlowCoefficient: 0.125f, diffusivity: 0.5f, out AtmosConfig config);
        var pair = CreatePair(world, acrossChunks);
        foreach ((AtmosChunkHandle chunk, ushort voxel) in new[] { pair.A, pair.B })
        {
            pair.Simulation.AddGasToVoxel(chunk, voxel, First, 30f, Temperature);
            pair.Simulation.AddGasToVoxel(chunk, voxel, Second, 10f, Temperature);
        }

        pair.Simulation.SetVoxelGasVolume(pair.B.Chunk, pair.B.Voxel, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);
        Assert.That(Pressure(pair, pair.B), Is.EqualTo(Pressure(pair, pair.A)), "Delete keeps the pressure");

        world.Tick(4 * GasInterval);

        Assert.Multiple(() =>
        {
            Assert.That(Moles(pair, pair.A, First), Is.EqualTo(30f).Within(1e-5).Percent, "first gas in A");
            Assert.That(Moles(pair, pair.A, Second), Is.EqualTo(10f).Within(1e-5).Percent, "second gas in A");
            Assert.That(Moles(pair, pair.B, First), Is.EqualTo(15f).Within(1e-5).Percent, "first gas in B");
            Assert.That(Moles(pair, pair.B, Second), Is.EqualTo(5f).Within(1e-5).Percent, "second gas in B");
        });
    }

    /// <summary>
    ///     A holds the first gas and B the second at equal pressure and temperature, so bulk flow moves nothing. B has
    ///     the gas volume <c>s·V</c>, so the face is open over <c>o = s</c>, and the first gas that reaches B in one
    ///     gas step scales with <c>o</c>. Each side sends about 2.6% of its gas, under the cap.
    /// </summary>
    [TestCase(false, 0.5f)]
    [TestCase(false, 0.25f)]
    [TestCase(true, 0.5f)]
    [TestCase(true, 0.25f)]
    public void DiffusionAcrossAFace_ScalesWithTheOpenFraction(bool acrossChunks, float share)
    {
        float open = DiffusedFirstGas(acrossChunks, 1f);
        float narrowed = DiffusedFirstGas(acrossChunks, share);
        TestContext.Out.WriteLine($"first gas into B: {open:E4} mol at s = 1, {narrowed:E4} mol at s = {share}");
        Assert.That(open, Is.GreaterThan(0f), "the first gas crosses the open face");
        Assert.That(narrowed / open, Is.EqualTo(share).Within(1e-3).Percent, "rate over the open rate");
    }

    /// <summary>
    ///     The pair of <see cref="EqualConcentrationsInUnequalVolumes_ExchangeNothing" /> at a tenth of the moles and
    ///     <c>D = 5</c>, so <c>D·f·Δt</c> is about 2.6 and each side hits the <c>n/7</c> cap. Capped before the volume
    ///     scale, A and B send <c>(n_A/7)·o</c> and <c>(n_B/7)·2·o</c>, which are equal. Capped after it, B sends half
    ///     of what A sends, and gas drifts into B.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void EqualConcentrationsWithTheCapEngaged_ExchangeNothing(bool acrossChunks)
    {
        using var world = CreateWorld(bulkFlowCoefficient: 0.125f, diffusivity: 5f, out AtmosConfig config);
        var pair = CreatePair(world, acrossChunks);
        foreach ((AtmosChunkHandle chunk, ushort voxel) in new[] { pair.A, pair.B })
        {
            pair.Simulation.AddGasToVoxel(chunk, voxel, First, 3f, Temperature);
            pair.Simulation.AddGasToVoxel(chunk, voxel, Second, 1f, Temperature);
        }

        pair.Simulation.SetVoxelGasVolume(pair.B.Chunk, pair.B.Voxel, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);
        world.Tick(4 * GasInterval);

        TestContext.Out.WriteLine($"first gas in B: 1.5 -> {Moles(pair, pair.B, First):R} mol");
        Assert.Multiple(() =>
        {
            Assert.That(Moles(pair, pair.A, First), Is.EqualTo(3f).Within(1e-5).Percent, "first gas in A");
            Assert.That(Moles(pair, pair.A, Second), Is.EqualTo(1f).Within(1e-5).Percent, "second gas in A");
            Assert.That(Moles(pair, pair.B, First), Is.EqualTo(1.5f).Within(1e-5).Percent, "first gas in B");
            Assert.That(Moles(pair, pair.B, Second), Is.EqualTo(0.5f).Within(1e-5).Percent, "second gas in B");
        });
    }

    /// <summary>
    ///     At a bulk-flow coefficient of 0.5, one step closes <c>½·o·(1/s_A + 1/s_B)</c> of the pair's pressure
    ///     difference. The face converts with the face volume <c>V_f = o·V</c>, and the moles it moves change the two
    ///     pressures by <c>1/V_A</c> and <c>1/V_B</c>. That is <c>(1 + s)/2</c> for <c>s</c> beside a full voxel,
    ///     and the full-voxel share for two voxels of the same <c>s</c>. Inside a chunk the pair's conductance limiter
    ///     scales the share by <see cref="PairLimiter" />.
    /// </summary>
    [TestCase(false, 0.1f, 1f)]
    [TestCase(false, 1f, 0.1f)]
    [TestCase(false, 0.3f, 0.3f)]
    [TestCase(false, 1f, 1f)]
    [TestCase(true, 0.1f, 1f)]
    [TestCase(true, 1f, 0.1f)]
    [TestCase(true, 0.3f, 0.3f)]
    [TestCase(true, 1f, 1f)]
    public void OneStep_ClosesTheOpenShareOfTheDifference(bool acrossChunks, float shareA, float shareB)
    {
        const float coefficient = 0.5f;
        float expected = coefficient * MathF.Min(shareA, shareB) * (1f / shareA + 1f / shareB);
        if (!acrossChunks)
            expected *= PairLimiter(coefficient, shareA, shareB);

        float[] gaps = PressureGaps(acrossChunks, coefficient, shareA, shareB, excess: 0.01f, steps: 1, out _);
        float closed = 1f - gaps[1] / gaps[0];
        TestContext.Out.WriteLine($"closed {closed:F5} of {gaps[0]:F2} Pa, expected {expected:F5}");
        Assert.That(closed, Is.EqualTo(expected).Within(1e-3f));
    }

    /// <summary>
    ///     A 3×3×3 room with a pressure step in its centre voxel. With the gas volume <c>0.3·V</c> in every voxel,
    ///     each face has <c>V_f = V_i</c>, so every pressure moves as it does in a room of full voxels.
    /// </summary>
    [Test]
    public void AUniformlyFurnishedRoom_SettlesAtTheFullVoxelRate()
    {
        float[] full = RoomPressureChanges(share: 1f);
        float[] furnished = RoomPressureChanges(share: 0.3f);
        float largest = 0f;
        for (int voxel = 0; voxel < full.Length; voxel++)
            largest = MathF.Max(largest, MathF.Abs(furnished[voxel] - full[voxel]));

        TestContext.Out.WriteLine(
            $"centre change {full[RoomCentre]:F5} of the step at s = 1, {furnished[RoomCentre]:F5} at s = 0.3; " +
            $"largest difference {largest:E2}");
        Assert.Multiple(() =>
        {
            Assert.That(full[RoomCentre], Is.LessThan(-0.1f), "the centre voxel drains");
            Assert.That(largest, Is.LessThan(1e-3f), "change over the step, furnished against full");
        });
    }

    /// <summary>
    ///     A is squeezed to half its gas volume, which doubles its pressure. At a bulk-flow coefficient of 0.5 the face
    ///     volume <c>V_f = V/2</c> closes <c>½·½·(2 + 1) = 3/4</c> of the difference across a chunk face. Inside a
    ///     chunk the pair's limiter scales that by 2/3, to 1/2. The configured <c>R/V</c> would close 3/2 of it
    ///     across a chunk face, and the pressures would cross.
    /// </summary>
    [TestCase(false, 0.5f)]
    [TestCase(true, 0.25f)]
    public void CompressedVoxel_ClosesTheFaceVolumeShareWithoutOvershoot(bool acrossChunks, float remaining)
    {
        using var world = CreateWorld(bulkFlowCoefficient: 0.5f, diffusivity: 0f, out AtmosConfig config);
        var pair = CreatePair(world, acrossChunks);
        pair.Simulation.AddGasToVoxel(pair.A.Chunk, pair.A.Voxel, First, 40f, Temperature);
        pair.Simulation.AddGasToVoxel(pair.B.Chunk, pair.B.Voxel, First, 40f, Temperature);
        pair.Simulation.ChangeVoxelGasVolume(
            pair.A.Chunk, pair.A.Voxel, -0.5f * config.VoxelVolume, GasVolumeMode.Compress);

        float before = Pressure(pair, pair.A) - Pressure(pair, pair.B);
        Assert.That(before, Is.GreaterThan(0f), "the squeeze raises the pressure");

        world.Tick(GasInterval);

        float after = Pressure(pair, pair.A) - Pressure(pair, pair.B);
        float total = Moles(pair, pair.A, First) + Moles(pair, pair.B, First);
        TestContext.Out.WriteLine($"Δp {before:F1} -> {after:F3} Pa, {after / before:F5} remains");
        Assert.Multiple(() =>
        {
            Assert.That(after / before, Is.EqualTo(remaining).Within(1e-3f), "share of the difference left");
            Assert.That(total, Is.EqualTo(80f).Within(1e-5).Percent, "moles");
        });
    }

    /// <summary>
    ///     A voxel at a tenth of the voxel volume and twice the pressure of a full voxel beside it, at the largest
    ///     bulk-flow coefficient. <c>V_f ≤ min(V_A, V_B)</c> keeps each step's share at most <c>2k = 1</c>, so the
    ///     difference shrinks without changing sign.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AnOccupiedPair_SettlesWithoutOvershootAndConservesMoles(bool acrossChunks)
    {
        float[] gaps = PressureGaps(acrossChunks, 0.5f, 0.1f, 1f, excess: 1f, steps: 30, out float[] totals);
        float tolerance = 1e-4f * gaps[0];
        TestContext.Out.WriteLine($"Δp {gaps[0]:F1} -> {gaps[1]:F2} -> {gaps[2]:F2} ... {gaps[^1]:E2} Pa");
        Assert.Multiple(() =>
        {
            for (int step = 1; step < gaps.Length; step++)
            {
                Assert.That(gaps[step], Is.GreaterThan(-tolerance), $"overshoot at step {step}");
                Assert.That(gaps[step], Is.LessThanOrEqualTo(gaps[step - 1] + tolerance), $"growth at step {step}");
                Assert.That(totals[step], Is.EqualTo(totals[0]).Within(1e-4).Percent, $"moles at step {step}");
            }

            Assert.That(gaps[^1], Is.LessThan(tolerance), "equal pressure");
        });
    }

    /// <summary>
    ///     A voxel at a tenth of the voxel volume beside a full voxel, at equal temperature and a 1% pressure step.
    ///     Legacy moves a set share of the difference per step and Euler moves gas at the speed of sound, so the two
    ///     models have their own time scales. Each settles the pair at <c>o·(1/s_A + 1/s_B)/2 = 0.55</c> of its rate
    ///     for two full voxels, so the test compares each model's time to halve the difference over its time for the
    ///     full pair. The two ratios agree within a factor of 1.5.
    /// </summary>
    /// <remarks>
    ///     The legacy pair is inside a chunk at a bulk-flow coefficient of 0.02, where the limiter does not engage.
    ///     The Euler voxels are 500 m cubes, so the difference halves over several 50 ms steps.
    /// </remarks>
    [Test]
    public void AFurnishedPair_SettlesAtTheRelativeRateOfEuler()
    {
        float legacyFull = HalvingSteps(PressureGaps(false, 0.02f, 1f, 1f, excess: 0.01f, steps: 200, out _));
        float legacyFurnished = HalvingSteps(PressureGaps(false, 0.02f, 0.1f, 1f, excess: 0.01f, steps: 200, out _));
        float eulerFull = HalvingSteps(EulerPressureGaps(1f, steps: 400));
        float eulerFurnished = HalvingSteps(EulerPressureGaps(0.1f, steps: 400));
        float legacy = legacyFurnished / legacyFull;
        float euler = eulerFurnished / eulerFull;
        TestContext.Out.WriteLine(
            $"steps to halve: legacy {legacyFull:F2} full, {legacyFurnished:F2} furnished ({legacy:F3}); " +
            $"Euler {eulerFull:F2} full, {eulerFurnished:F2} furnished ({euler:F3})");
        Assert.That(legacy / euler, Is.InRange(1f / 1.5f, 1.5f), "legacy ratio over the Euler ratio");
    }

    /// <summary>
    ///     The two voxels start at equal pressure with different gases, and B has half the gas volume. They settle on
    ///     equal concentrations, which at equal pressure and temperature are equal mole fractions.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SpeciesGradientInUnequalVolumes_RelaxesToEqualConcentration(bool acrossChunks)
    {
        using var world = CreateWorld(bulkFlowCoefficient: 0.125f, diffusivity: 0.5f, out AtmosConfig config);
        var pair = CreatePair(world, acrossChunks);
        pair.Simulation.AddGasToVoxel(pair.A.Chunk, pair.A.Voxel, First, 40f, Temperature);
        pair.Simulation.AddGasToVoxel(pair.B.Chunk, pair.B.Voxel, Second, 40f, Temperature);
        pair.Simulation.SetVoxelGasVolume(pair.B.Chunk, pair.B.Voxel, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);
        float firstTotal = Moles(pair, pair.A, First) + Moles(pair, pair.B, First);
        float secondTotal = Moles(pair, pair.A, Second) + Moles(pair, pair.B, Second);

        float gap = 1f;
        for (int step = 0; step < 400; step++)
        {
            world.Tick(GasInterval);
            float next = MathF.Abs(Fraction(pair, pair.A) - Fraction(pair, pair.B));
            Assert.That(next, Is.LessThanOrEqualTo(gap + 1e-6f), $"the gap grows at step {step}");
            gap = next;
        }

        TestContext.Out.WriteLine(
            $"x_first A {Fraction(pair, pair.A):F5}, B {Fraction(pair, pair.B):F5}; " +
            $"p A {Pressure(pair, pair.A):F2}, B {Pressure(pair, pair.B):F2}");
        Assert.Multiple(() =>
        {
            Assert.That(gap, Is.LessThan(1e-3f), "equal mole fractions");
            Assert.That(Pressure(pair, pair.B), Is.EqualTo(Pressure(pair, pair.A)).Within(1e-3).Percent, "pressure");
            Assert.That(
                Moles(pair, pair.A, First) + Moles(pair, pair.B, First), Is.EqualTo(firstTotal).Within(1e-4).Percent,
                "first gas");
            Assert.That(
                Moles(pair, pair.A, Second) + Moles(pair, pair.B, Second), Is.EqualTo(secondTotal).Within(1e-4).Percent,
                "second gas");
        });
    }

    /// <summary>
    ///     Both voxels of one chunk have permeability 0.5 and the gas volume <c>s·V</c> with <c>s = 0.5</c>, so the
    ///     chunk runs the gather with both the face factor <c>k = 0.5</c> and the open fraction <c>o = 0.5</c>. The
    ///     first gas is lighter than the reference, so <c>k_eff</c> of it is above <c>k</c>. The first gas that
    ///     reaches B in one gas step is the open rate times <c>k_eff·o</c>.
    /// </summary>
    [Test]
    public void DiffusionAcrossARestrictedFaceOfOccupiedVoxels_ScalesWithBothFactors()
    {
        const float firstMolarMass = 0.004f;
        float open = DiffusedFirstGas(false, 1f, firstMolarMass);
        float restricted = DiffusedFirstGas(false, 0.5f, firstMolarMass, permeability: 0.5f);
        float effective = TransportPhysics.EffectiveFaceFactor(
            0.5f, TransportPhysics.GrahamFactor(firstMolarMass, AtmosConfigDefaults.ReferenceMolarMass));
        TestContext.Out.WriteLine($"first gas into B: {open:E4} mol open, {restricted:E4} mol, k_eff = {effective}");

        Assert.Multiple(() =>
        {
            Assert.That(effective, Is.GreaterThan(0.5f).And.LessThan(1f), "k_eff of the light gas");
            Assert.That(open, Is.GreaterThan(0f), "the first gas crosses the open face");
            Assert.That(restricted / open, Is.EqualTo(effective * 0.5f).Within(1e-3).Percent, "rate over the open rate");
        });
    }

    /// <summary>
    ///     The pair of <see cref="DiffusionAcrossARestrictedFaceOfOccupiedVoxels_ScalesWithBothFactors" /> at
    ///     <c>D = 50</c>, where each side hits the <c>n/7</c> cap. Each gas keeps its total and no voxel goes below 0.
    /// </summary>
    [Test]
    public void RestrictedFacesOfOccupiedVoxels_AtLargeDiffusivity_ConserveMolesAndStayNonNegative()
    {
        const float firstMolarMass = 0.004f;
        using var world = CreateWorld(
            bulkFlowCoefficient: 0.125f, diffusivity: 50f, out AtmosConfig config, firstMolarMass);
        var pair = CreatePair(world, acrossChunks: false);
        pair.Simulation.AddGasToVoxel(pair.A.Chunk, pair.A.Voxel, First, 40f, Temperature);
        pair.Simulation.AddGasToVoxel(pair.B.Chunk, pair.B.Voxel, Second, 40f, Temperature);
        foreach ((AtmosChunkHandle chunk, ushort voxel) in new[] { pair.A, pair.B })
        {
            pair.Simulation.SetVoxelPermeability(chunk, voxel, 0.5f);
            pair.Simulation.SetVoxelGasVolume(chunk, voxel, 0.5f * config.VoxelVolume, GasVolumeMode.Delete);
        }

        float firstTotal = Moles(pair, pair.A, First) + Moles(pair, pair.B, First);
        float secondTotal = Moles(pair, pair.A, Second) + Moles(pair, pair.B, Second);
        var minimum = float.PositiveInfinity;
        for (int step = 0; step < 8; step++)
        {
            world.Tick(GasInterval);
            foreach (var cell in new[] { pair.A, pair.B })
            {
                minimum = MathF.Min(minimum, Moles(pair, cell, First));
                minimum = MathF.Min(minimum, Moles(pair, cell, Second));
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(minimum, Is.GreaterThanOrEqualTo(0f), "no voxel goes below 0");
            Assert.That(Moles(pair, pair.B, First), Is.GreaterThan(0f), "the first gas reaches B");
            Assert.That(
                Moles(pair, pair.A, First) + Moles(pair, pair.B, First), Is.EqualTo(firstTotal).Within(1e-4).Percent,
                "first gas");
            Assert.That(
                Moles(pair, pair.A, Second) + Moles(pair, pair.B, Second), Is.EqualTo(secondTotal).Within(1e-4).Percent,
                "second gas");
        });
    }

    private static float DiffusedFirstGas(
        bool acrossChunks, float share, float firstMolarMass = 0.029f, float permeability = 1f)
    {
        using var world = CreateWorld(
            bulkFlowCoefficient: 0.125f, diffusivity: 0.5f, out AtmosConfig config, firstMolarMass);
        var pair = CreatePair(world, acrossChunks);
        pair.Simulation.AddGasToVoxel(pair.A.Chunk, pair.A.Voxel, First, 40f, Temperature);
        pair.Simulation.AddGasToVoxel(pair.B.Chunk, pair.B.Voxel, Second, 40f, Temperature);
        if (share < 1f)
            pair.Simulation.SetVoxelGasVolume(pair.B.Chunk, pair.B.Voxel, share * config.VoxelVolume, GasVolumeMode.Delete);

        if (permeability < 1f)
        {
            // Both voxels at k = 0.5 and s = 0.5 give the face k = 0.5 and o = 0.5, the harmonic mean and the smaller
            // share. A keeps its concentration, so it sends the same first gas per unit of face.
            pair.Simulation.SetVoxelPermeability(pair.A.Chunk, pair.A.Voxel, permeability);
            pair.Simulation.SetVoxelPermeability(pair.B.Chunk, pair.B.Voxel, permeability);
            pair.Simulation.SetVoxelGasVolume(pair.A.Chunk, pair.A.Voxel, share * config.VoxelVolume, GasVolumeMode.Delete);
        }

        world.Tick(GasInterval);
        return Moles(pair, pair.B, First);
    }

    private const int RoomCentre = 13;

    /// <summary>
    ///     The conductance limiter's scale for an in-chunk pair at the bulk-flow coefficient
    ///     <paramref name="coefficient" />: <c>min(1, C_A / G_A, C_B / G_B)</c> of the technical documentation's
    ///     §6.2. At equal temperature,
    ///     <c>C_i</c> is proportional to <c>s_i</c>, and each of the face's two directed edges to <c>k·o</c>.
    /// </summary>
    private static float PairLimiter(float coefficient, float shareA, float shareB)
    {
        float edges = 2f * coefficient * MathF.Min(shareA, shareB);
        float limitA = shareA / (coefficient * shareA + edges);
        float limitB = shareB / (coefficient * shareB + edges);
        return MathF.Min(1f, MathF.Min(limitA, limitB));
    }

    /// <summary>
    ///     Runs a pair at equal temperature with gas volumes <c>s_A·V</c> and <c>s_B·V</c>, and A at
    ///     <c>1 + excess</c> times the pressure of B. Returns <c>p_A − p_B</c> before the first gas step and after
    ///     each step, and the moles of the pair at the same times in <paramref name="totals" />.
    /// </summary>
    private static float[] PressureGaps(
        bool acrossChunks, float coefficient, float shareA, float shareB, float excess, int steps,
        out float[] totals)
    {
        using var world = CreateWorld(coefficient, diffusivity: 0f, out AtmosConfig config);
        var pair = CreatePair(world, acrossChunks);
        pair.Simulation.AddGasToVoxel(pair.A.Chunk, pair.A.Voxel, First, 40f * (1f + excess), Temperature);
        pair.Simulation.AddGasToVoxel(pair.B.Chunk, pair.B.Voxel, First, 40f, Temperature);
        foreach (var (cell, share) in new[] { (pair.A, shareA), (pair.B, shareB) })
        {
            if (share < 1f)
            {
                pair.Simulation.SetVoxelGasVolume(
                    cell.Chunk, cell.Voxel, share * config.VoxelVolume, GasVolumeMode.Delete);
            }
        }

        var gaps = new float[steps + 1];
        totals = new float[steps + 1];
        for (int step = 0; step <= steps; step++)
        {
            if (step > 0)
                world.Tick(GasInterval);

            gaps[step] = Pressure(pair, pair.A) - Pressure(pair, pair.B);
            totals[step] = Moles(pair, pair.A, First) + Moles(pair, pair.B, First);
        }

        return gaps;
    }

    /// <summary>
    ///     Runs three gas steps at a bulk-flow coefficient of 0.25 in a 3×3×3 room of gas volume <c>s·V</c>, with the
    ///     centre voxel 1% above the rest. Returns each voxel's pressure change over the starting step.
    /// </summary>
    private static float[] RoomPressureChanges(float share)
    {
        using var world = CreateWorld(bulkFlowCoefficient: 0.25f, diffusivity: 0f, out AtmosConfig config);
        AtmosSimulation simulation = world.CreateSimulation(3, 3, 3);
        AtmosChunkHandle chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        const int voxelCount = 27;
        for (ushort voxel = 0; voxel < voxelCount; voxel++)
        {
            simulation.AddGasToVoxel(chunk, voxel, First, voxel == RoomCentre ? 40.4f : 40f, Temperature);
            if (share < 1f)
                simulation.SetVoxelGasVolume(chunk, voxel, share * config.VoxelVolume, GasVolumeMode.Delete);
        }

        float[] before = simulation.GetChunkSnapshot(chunk).TotalPressure[..voxelCount];
        float step = before[RoomCentre] - before[0];
        world.Tick(3 * GasInterval);
        float[] after = simulation.GetChunkSnapshot(chunk).TotalPressure;
        var changes = new float[voxelCount];
        for (int voxel = 0; voxel < voxelCount; voxel++)
            changes[voxel] = (after[voxel] - before[voxel]) / step;

        return changes;
    }

    /// <summary>
    ///     Runs an Euler pair of 500 m voxels at 1 atm and 293 K, A with the gas volume <c>s·V</c> and 1% above B.
    ///     Returns <c>p_A − p_B</c> before the first 50 ms step and after each step.
    /// </summary>
    private static float[] EulerPressureGaps(float share, int steps)
    {
        const float eulerTemperature = 293f;
        AtmosConfig config = SimTestHelpers.CreateEulerConfig();
        config.VoxelVolume = 500f * 500f * 500f;
        using AtmosSimulation simulation = SimTestHelpers.CreateEulerSimulation(config, 2, 1, 1, out var chunk);
        float moles = SimTestHelpers.MolesFor(
            config, AtmosPhysicalConstants.StandardAtmosphericPressure, eulerTemperature);
        simulation.AddGasToVoxel(chunk, 0, SimTestHelpers.EulerAirGasName, 1.01f * moles, eulerTemperature);
        simulation.AddGasToVoxel(chunk, 1, SimTestHelpers.EulerAirGasName, moles, eulerTemperature);
        if (share < 1f)
            simulation.SetVoxelGasVolume(chunk, 0, share * config.VoxelVolume, GasVolumeMode.Delete);

        var gaps = new float[steps + 1];
        for (int step = 0; step <= steps; step++)
        {
            if (step > 0)
                simulation.Tick();

            float[] pressures = simulation.GetChunkSnapshot(chunk).TotalPressure;
            gaps[step] = pressures[0] - pressures[1];
        }

        return gaps;
    }

    /// <summary>
    ///     Returns the steps until <c>|gap|</c> first falls to half its start, interpolated between the two samples
    ///     around the crossing.
    /// </summary>
    private static float HalvingSteps(float[] gaps)
    {
        float half = 0.5f * MathF.Abs(gaps[0]);
        for (int step = 1; step < gaps.Length; step++)
        {
            float previous = MathF.Abs(gaps[step - 1]);
            float current = MathF.Abs(gaps[step]);
            if (current <= half)
                return step - 1 + (previous - half) / (previous - current);
        }

        Assert.Fail($"the difference does not halve in {gaps.Length - 1} steps");
        return float.NaN;
    }

    /// <summary>
    ///     Builds a legacy world where only <c>advection</c> and <c>boundary-flow</c> run, with two gases of equal
    ///     heat capacity. The second gas has the molar mass of air, and the first <paramref name="firstMolarMass" />.
    ///     The sleep delay is 1e6 s.
    /// </summary>
    private static AtmosWorld CreateWorld(
        float bulkFlowCoefficient, float diffusivity, out AtmosConfig config, float firstMolarMass = 0.029f)
    {
        config = new AtmosConfig
        {
            GasRegistry =
            [
                CreateGas("First", firstMolarMass),
                CreateGas("Second")
            ],
            SolverConfigurations =
            {
                new GasTransportConfig { SleepDelay = 1e6f, BulkFlowCoefficient = bulkFlowCoefficient }
            }
        }.WithTransport(First, diffusivity).WithTransport(Second, diffusivity);

        var world = new AtmosWorld(config, NumosLayouts.Legacy, TickRate);
        foreach (var step in world.Solvers.Steps)
        {
            world.Solvers.SetEnabled(
                step.Name, step.Name is NumosStages.Advection or NumosStages.BoundaryFlow);
        }

        return world;
    }

    /// <summary>
    ///     Builds two air voxels side by side along x: two voxels of one chunk, or the voxels of two one-voxel chunks.
    /// </summary>
    private static Pair CreatePair(AtmosWorld world, bool acrossChunks)
    {
        AtmosSimulation simulation = world.CreateSimulation(acrossChunks ? 1 : 2, 1, 1);
        AtmosChunkHandle a = simulation.CreateAndRegisterChunk(default);
        AtmosChunkHandle b = acrossChunks ? simulation.CreateAndRegisterChunk(new Int3(1, 0, 0)) : a;
        simulation.SetChunkClassification(a, new VoxelClassification(1));
        simulation.SetChunkClassification(b, new VoxelClassification(1));
        return new Pair(simulation, (a, 0), (b, acrossChunks ? (ushort)0 : (ushort)1));
    }

    private static float Pressure(Pair pair, (AtmosChunkHandle Chunk, ushort Voxel) cell)
    {
        return pair.Simulation.GetChunkSnapshot(cell.Chunk).TotalPressure[cell.Voxel];
    }

    private static float Moles(Pair pair, (AtmosChunkHandle Chunk, ushort Voxel) cell, int gasId)
    {
        AtmosChunkSnapshot snapshot = pair.Simulation.GetChunkSnapshot(cell.Chunk);
        foreach (var gas in snapshot.Gases)
        {
            if (gas.GasId == gasId)
                return gas.Moles[cell.Voxel];
        }

        return 0f;
    }

    private static float Fraction(Pair pair, (AtmosChunkHandle Chunk, ushort Voxel) cell)
    {
        float first = Moles(pair, cell, First);
        return first / (first + Moles(pair, cell, Second));
    }

    private static GasProperties CreateGas(string name, float molarMass = 0.029f)
    {
        return new GasProperties { Name = name, MolarHeatCapacityAtConstantVolume = 20.8f, MolarMass = molarMass };
    }

    private sealed record Pair(
        AtmosSimulation Simulation,
        (AtmosChunkHandle Chunk, ushort Voxel) A,
        (AtmosChunkHandle Chunk, ushort Voxel) B);
}
