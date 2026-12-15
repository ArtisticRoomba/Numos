using Numos.API;
using Numos.CoreSim;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

/// <summary>
///     Compares <see cref="PhaseChangeSolver" /> with an oracle that condenses one gas at a time.
/// </summary>
/// <remarks>
///     <para>
///         A configuration where only one gas has <see cref="GasPhaseChange.CondensationEnabled" /> runs only the
///         first-solve path of the solver. That path calculates the heat capacity of all other gases with no shared
///         sums. One run of such a configuration for each condensing gas, in ascending channel order, gives the
///         reference amounts. Each oracle configuration has the same registry, heat capacities, and channel order as
///         the full configuration. Only the condensation flags are different.
///     </para>
///     <para>
///         The full solver commits a voxel once, so all of its condensate leaves at the voxel's first temperature. The
///         oracle's own temperature lets each gas's condensate leave at the temperature after the gases before it. The
///         oracle therefore gives the reference temperature and pressure as
///         <c>T = T_0 + Σ n_c · ΔU_vap / C_after</c>, with each <c>ΔU_vap</c> taken at the temperature that gas saw.
///         The full solver must agree with it, with an error that is not more than the tolerance.
///     </para>
/// </remarks>
[TestFixture]
public sealed class PhaseChangeSolverTests
{
    private const float RateFactor = 0.8f;
    private const double RelativeTolerance = 1e-5;
    private const int FuzzSeed = 20261127;
    private const int VoxelCount = 16 * 16 * 16;

    // BuildChunk makes the channels in this order, so channel c holds gas FuzzChannelGasIds[c].
    // The order is not ascending, so a solver that processes gas IDs and not channels cannot agree with the oracle.
    private static readonly int[] FuzzChannelGasIds = [5, 0, 9, 2, 11, 7, 3, 10, 1, 6, 8, 4];

    // Condensing channels are between inert channels, adjacent to each other (2 and 3), and at the two ends of
    // the walk.
    private static readonly int[] FuzzCondensingChannels = [0, 2, 3, 6, 9, 11];

    [Test]
    public void Solve_MatchesOneGasAtATimeOracle()
    {
        Scenario scenario = CreateFuzzScenario(FuzzSeed);
        AtmosConfig config = CreateConfig(scenario, scenario.CondensingChannels);
        ChunkState chunk = Solve(scenario, config, int.MaxValue);
        ChunkState oracle = SolveOneGasAtATime(scenario, config, out int[] condensedCounts);

        var mismatches = new List<string>();
        double maxRelativeError = 0d;
        string maxErrorAt = "none";
        int exactVoxelCount = 0;
        int twoOrMoreCount = 0;
        int threeOrMoreCount = 0;
        for (ushort voxel = 0; voxel < chunk.VoxelCount; voxel++)
        {
            if (condensedCounts[voxel] >= 2)
                twoOrMoreCount++;

            if (condensedCounts[voxel] >= 3)
                threeOrMoreCount++;

            // A gas with not more moles than the condensation minimum does not get to the equilibrium solve. If not
            // more than one gas has more moles than the minimum, the voxel stays on the first-solve path and must agree
            // bit for bit.
            bool exact = CountCondensable(scenario, voxel) <= 1;
            if (exact)
                exactVoxelCount++;

            foreach ((string field, float expected, float actual, double bracket) in
                     ComparedFields(scenario, oracle, chunk, voxel))
            {
                if (!float.IsFinite(actual))
                {
                    mismatches.Add($"voxel {voxel} {field}: {actual} is not finite");
                    continue;
                }

                if (exact)
                {
                    if (BitConverter.SingleToInt32Bits(expected) != BitConverter.SingleToInt32Bits(actual))
                        mismatches.Add($"voxel {voxel} {field}: expected bits of {expected:R}, got {actual:R}");

                    continue;
                }

                if (Math.Abs((double)expected - actual) <= bracket)
                    continue;

                double error = RelativeError(expected, actual);
                if (error > maxRelativeError)
                {
                    maxRelativeError = error;
                    maxErrorAt = $"voxel {voxel} {field} ({expected:R} vs {actual:R})";
                }

                if (!(error <= RelativeTolerance))
                    mismatches.Add($"voxel {voxel} {field}: {expected:R} vs {actual:R}, relative error {error:E3}");
            }
        }

        TestContext.Out.WriteLine(
            $"max relative error {maxRelativeError:E3} at {maxErrorAt}; " +
            $"{exactVoxelCount} exact voxels, {twoOrMoreCount} with 2+ condensing gases, " +
            $"{threeOrMoreCount} with 3+");

        Assert.That(mismatches, Is.Empty, string.Join(Environment.NewLine, mismatches.Take(20)));

        // These assertions prevent a vacuous pass. Two condensing gases in one voxel run the shared-sum path, and a
        // third runs the prefix advance. The exact set must not be empty, or the bit-for-bit check shows nothing.
        Assert.That(twoOrMoreCount, Is.GreaterThan(100));
        Assert.That(threeOrMoreCount, Is.GreaterThan(50));
        Assert.That(exactVoxelCount, Is.GreaterThan(100));
    }

    [Test]
    public void Solve_ParallelAndSequentialMatch()
    {
        Scenario scenario = CreateFuzzScenario(FuzzSeed);
        AtmosConfig config = CreateConfig(scenario, scenario.CondensingChannels);
        ChunkState sequential = Solve(scenario, config, int.MaxValue);
        // Zero is less than all worker counts, so this call always uses the per-voxel parallel branch.
        ChunkState parallel = Solve(scenario, config, 0);

        var mismatches = new List<string>();
        for (ushort voxel = 0; voxel < sequential.VoxelCount; voxel++)
        {
            foreach ((string field, float expected, float actual, _) in
                     ComparedFields(scenario, sequential, parallel, voxel))
            {
                if (BitConverter.SingleToInt32Bits(expected) != BitConverter.SingleToInt32Bits(actual))
                    mismatches.Add($"voxel {voxel} {field}: sequential {expected:R}, parallel {actual:R}");
            }
        }

        Assert.That(mismatches, Is.Empty, string.Join(Environment.NewLine, mismatches.Take(20)));
    }

    /// <summary>
    ///     Puts a dominant vapor adjacent to a trace inert gas, with a second condensing gas after the two.
    ///     The result must be finite and agree with the oracle, and the inert gas must keep its moles.
    ///     With a leading condensing gas, the dominant vapor also uses the shared-sum path.
    /// </summary>
    /// <remarks>
    ///     These ratios are too small to show a double-precision "total minus this gas" in float output. The design of
    ///     the solver prevents that subtraction, but this test does not show it.
    /// </remarks>
    [TestCase(false)]
    [TestCase(true)]
    public void Solve_DominantVaporNextToTraceGasMatchesOracle(bool leadingCondensingGas)
    {
        const ushort voxel = 0;
        const float traceMoles = 1e-6f;
        Scenario scenario = CreateTraceScenario(leadingCondensingGas, traceMoles);
        AtmosConfig config = CreateConfig(scenario, scenario.CondensingChannels);
        ChunkState chunk = Solve(scenario, config, int.MaxValue);
        ChunkState oracle = SolveOneGasAtATime(scenario, config, out int[] condensedCounts);

        int traceChannel = scenario.ChannelGasIds.Length - 2;
        int lastChannel = scenario.ChannelGasIds.Length - 1;
        Assert.Multiple(() =>
        {
            // Each condensing gas, also the gas after the trace gas, must condense, or the test does not get to the
            // shared-sum path.
            Assert.That(condensedCounts[voxel], Is.EqualTo(scenario.CondensingChannels.Length));
            Assert.That(chunk.Moles[lastChannel][voxel], Is.LessThan(scenario.Moles[voxel, lastChannel]));
            Assert.That(chunk.Moles[traceChannel][voxel], Is.EqualTo(traceMoles));

            foreach ((string field, float expected, float actual, double bracket) in
                     ComparedFields(scenario, oracle, chunk, voxel))
            {
                Assert.That(float.IsFinite(actual), Is.True, $"{field} is {actual}");
                if (Math.Abs((double)expected - actual) > bracket)
                {
                    Assert.That(
                        RelativeError(expected, actual),
                        Is.LessThanOrEqualTo(RelativeTolerance),
                        $"{field}: {expected:R} vs {actual:R}");
                }
            }
        });
    }

    private static Scenario CreateFuzzScenario(int seed)
    {
        var random = new Random(seed);
        int gasCount = FuzzChannelGasIds.Length;
        var gases = new GasProperties[gasCount];
        var phaseChanges = new GasPhaseChange[gasCount];
        for (int gasId = 0; gasId < gasCount; gasId++)
        {
            float heatCapacity = 12f + random.NextSingle() * 48f;
            float boilingPoint = 150f + random.NextSingle() * 300f;
            float enthalpy = 5_000f + random.NextSingle() * 40_000f;
            gases[gasId] = new GasProperties { Name = $"Gas{gasId}", MolarHeatCapacityAtConstantVolume = heatCapacity };
            phaseChanges[gasId] =
                new GasPhaseChange { BoilingPoint = boilingPoint, MolarEnthalpyOfVaporization = enthalpy };
        }

        const int voxelCount = VoxelCount;
        var temperatures = new float[voxelCount];
        var moles = new float[voxelCount, gasCount];
        for (int voxel = 0; voxel < voxelCount; voxel++)
        {
            temperatures[voxel] = 80f + random.NextSingle() * 370f;
            double kind = random.NextDouble();
            for (int channel = 0; channel < gasCount; channel++)
            {
                moles[voxel, channel] = random.NextDouble() < 0.1
                    ? 0f
                    : LogUniform(random, -6d, 6d);
            }

            if (kind < 0.55)
                continue;

            int[] condensing = FuzzCondensingChannels;
            if (kind < 0.7)
            {
                // This voxel has one condensing gas that is at least a billion times larger than each other gas.
                int dominant = condensing[random.Next(condensing.Length)];
                for (int channel = 0; channel < gasCount; channel++)
                    moles[voxel, channel] = LogUniform(random, -6d, -3d);

                moles[voxel, dominant] = LogUniform(random, 6d, 6.5d);
            }
            else if (kind < 0.85)
            {
                // This voxel has a dominant vapor in one of the first two condensing channels. The other condensing
                // gases are smaller.
                int dominantSlot = random.Next(2);
                for (int slot = 0; slot < condensing.Length; slot++)
                {
                    moles[voxel, condensing[slot]] = slot == dominantSlot
                        ? LogUniform(random, 5d, 6.5d)
                        : LogUniform(random, 0d, 3d);
                }
            }
            else
            {
                // Only one condensing gas can get to the solve, so the voxel must agree with the oracle bit for bit.
                int single = condensing[random.Next(condensing.Length)];
                foreach (int channel in condensing)
                    moles[voxel, channel] = random.NextDouble() < 0.3 ? 0f : LogUniform(random, -6d, -2.5d);

                moles[voxel, single] = LogUniform(random, -1d, 4d);
            }
        }

        return new Scenario(gases, phaseChanges, FuzzChannelGasIds, FuzzCondensingChannels, temperatures, moles);
    }

    private static Scenario CreateTraceScenario(bool leadingCondensingGas, float traceMoles)
    {
        var gases = new List<GasProperties>();
        var phaseChanges = new List<GasPhaseChange>();
        var channelMoles = new List<float>();
        if (leadingCondensingGas)
        {
            gases.Add(new GasProperties { Name = "Lead", MolarHeatCapacityAtConstantVolume = 25f });
            phaseChanges.Add(new GasPhaseChange { BoilingPoint = 300f, MolarEnthalpyOfVaporization = 20_000f });
            channelMoles.Add(5f);
        }

        gases.Add(new GasProperties { Name = "Vapor", MolarHeatCapacityAtConstantVolume = 28f });
        phaseChanges.Add(new GasPhaseChange { BoilingPoint = 373.15f, MolarEnthalpyOfVaporization = 40_657f });
        channelMoles.Add(1e6f);
        gases.Add(new GasProperties { Name = "Trace", MolarHeatCapacityAtConstantVolume = 20.8f });
        phaseChanges.Add(default);
        channelMoles.Add(traceMoles);
        gases.Add(new GasProperties { Name = "Second", MolarHeatCapacityAtConstantVolume = 33f });
        phaseChanges.Add(new GasPhaseChange { BoilingPoint = 800f, MolarEnthalpyOfVaporization = 50_000f });
        channelMoles.Add(1_000f);

        int gasCount = gases.Count;
        const int voxelCount = VoxelCount;
        var temperatures = new float[voxelCount];
        var moles = new float[voxelCount, gasCount];
        temperatures[0] = 200f;
        for (int channel = 0; channel < gasCount; channel++)
            moles[0, channel] = channelMoles[channel];

        int[] channelGasIds = Enumerable.Range(0, gasCount).ToArray();
        int[] condensingChannels = channelGasIds.Where(channel => channel != gasCount - 2).ToArray();
        return new Scenario(gases.ToArray(), phaseChanges.ToArray(), channelGasIds, condensingChannels, temperatures, moles);
    }

    private static float LogUniform(Random random, double minExponent, double maxExponent)
    {
        return (float)Math.Pow(10d, minExponent + random.NextDouble() * (maxExponent - minExponent));
    }

    private static int CountCondensable(Scenario scenario, int voxel)
    {
        int count = 0;
        foreach (int channel in scenario.CondensingChannels)
        {
            if (scenario.Moles[voxel, channel] > PhaseChangeSolver.MinimumMolesForCondensation)
                count++;
        }

        return count;
    }

    private static AtmosConfig CreateConfig(Scenario scenario, IReadOnlyCollection<int> condensingChannels)
    {
        var config = new AtmosConfig().WithThermal(t => new(t) { CondensationRateFactor = RateFactor });
        for (int gasId = 0; gasId < scenario.Gases.Length; gasId++)
        {
            int channel = Array.IndexOf(scenario.ChannelGasIds, gasId);
            config.GasRegistry.Add(scenario.Gases[gasId]);
            config.GasRegistry.SetComponent(
                gasId,
                scenario.PhaseChanges[gasId] with { CondensationEnabled = condensingChannels.Contains(channel) });
        }

        return config;
    }

    /// <summary>
    ///     Builds the scenario in a new world and runs one pass with <paramref name="awakeChunkCount" />.
    /// </summary>
    private static ChunkState Solve(Scenario scenario, AtmosConfig config, int awakeChunkCount)
    {
        using var harness = new SingleChunkHarness(config);
        BuildChunk(scenario, harness);
        harness.Run((context, chunk) =>
            PhaseChangeSolver.Solve(new GridPhaseChangeCells(chunk), Tables(context), awakeChunkCount, 1f));

        return harness.Capture();
    }

    /// <summary>
    ///     Writes the scenario's gas and temperatures into the chunk, with the channels in the scenario's order.
    /// </summary>
    private static void BuildChunk(Scenario scenario, SingleChunkHarness harness)
    {
        harness.Seed(
            scenario.ChannelGasIds,
            (voxel, channel) => scenario.Moles[voxel, channel],
            voxel => scenario.Temperatures[voxel]);

        Assert.That(harness.Capture().ChannelGasIds, Is.EqualTo(scenario.ChannelGasIds));
    }

    /// <summary>
    ///     Condenses the scenario one gas at a time, each with a configuration where only that gas condenses. It then
    ///     puts the latent heat of every gas on the first temperature of the voxel.
    /// </summary>
    /// <param name="scenario">The initial gas quantities, temperatures, and phase change data.</param>
    /// <param name="fullConfig">The configuration with all of the scenario's condensing channels enabled.</param>
    /// <param name="condensedCounts">The number of gases in each voxel that have less moles after the solve.</param>
    /// <remarks>
    ///     A voxel where not more than one gas condenses keeps the oracle's own state. The latent heat of a gas is
    ///     <c>n_c · ΔU_vap</c>, with <c>n_c</c> the moles it lost. A rounding of <c>n_c</c> is inside the tolerance of
    ///     a voxel with two or more condensing gases.
    /// </remarks>
    private static ChunkState SolveOneGasAtATime(
        Scenario scenario, AtmosConfig fullConfig, out int[] condensedCounts)
    {
        using var harness = new SingleChunkHarness(fullConfig);
        BuildChunk(scenario, harness);
        AtmosConfigSnapshot snapshot = fullConfig.CreateSnapshot();
        condensedCounts = new int[VoxelCount];
        var latentHeat = new double[VoxelCount];
        foreach (int channel in scenario.CondensingChannels)
        {
            AtmosConfig config = CreateConfig(scenario, [channel]);
            AssertSameChannelLayout(snapshot, config.CreateSnapshot());
            harness.World.SetAtmosConfig(config);

            ChunkState before = harness.Capture();
            harness.Run((context, chunk) =>
                PhaseChangeSolver.Solve(new GridPhaseChangeCells(chunk), Tables(context), int.MaxValue, 1f));

            float[] after = harness.Capture().Moles[channel];
            float enthalpy = scenario.PhaseChanges[scenario.ChannelGasIds[channel]].MolarEnthalpyOfVaporization;
            for (int voxel = 0; voxel < VoxelCount; voxel++)
            {
                if (after[voxel] == before.Moles[channel][voxel])
                    continue;

                condensedCounts[voxel]++;
                float temperature = snapshot.GetValidatedTemp(before.Temperature[voxel]);
                float internalEnergy = MathF.Max(0f, enthalpy - AtmosPhysicalConstants.MolarGasConstant * temperature);
                latentHeat[voxel] += (double)(before.Moles[channel][voxel] - after[voxel]) * internalEnergy;
            }
        }

        ChunkState result = harness.Capture();
        for (int voxel = 0; voxel < VoxelCount; voxel++)
        {
            float heatCapacity = result.HeatCapacity[voxel];
            if (condensedCounts[voxel] < 2 || !(heatCapacity > 0f))
                continue;

            float totalMoles = 0f;
            foreach (float[] moles in result.Moles)
                totalMoles += moles[voxel];

            float temperature = GasPhysics.TemperatureAfterHeat(
                snapshot.GetValidatedTemp(scenario.Temperatures[voxel]),
                heatCapacity,
                latentHeat[voxel],
                snapshot.DefaultTemperatureFallback);

            result.Temperature[voxel] = temperature;
            result.Pressure[voxel] = snapshot.CalculatePressure(totalMoles, temperature);
        }

        return result;
    }

    private static void AssertSameChannelLayout(AtmosConfigSnapshot expected, AtmosConfigSnapshot actual)
    {
        Assert.That(actual.GasPropertyCount, Is.EqualTo(expected.GasPropertyCount));
        for (int gasId = 0; gasId < expected.GasPropertyCount; gasId++)
        {
            Assert.That(
                actual.GetMolarHeatCapacityAtConstantVolume(gasId),
                Is.EqualTo(expected.GetMolarHeatCapacityAtConstantVolume(gasId)));

            Assert.That(expected.TryGetGasProperties(gasId, out GasProperties expectedGas), Is.True);
            Assert.That(actual.TryGetGasProperties(gasId, out GasProperties actualGas), Is.True);
            Assert.That(actualGas, Is.EqualTo(expectedGas));
            Assert.That(
                actual.GetGasComponents<GasPhaseChange>().TryGet(gasId, out GasPhaseChange actualPhaseChange) &&
                expected.GetGasComponents<GasPhaseChange>().TryGet(gasId, out GasPhaseChange expectedPhaseChange) &&
                actualPhaseChange with { CondensationEnabled = false } ==
                expectedPhaseChange with { CondensationEnabled = false },
                Is.True);
        }
    }

    /// <remarks>
    ///     The equilibrium solve stops when its bracket is not more than <c>max(1e-7 mol, n0 / 2^23)</c> wide. A heat
    ///     capacity with a small difference can stop it at a different point in that bracket. The moles of a condensing
    ///     channel thus get that width as an absolute bound, which is important for a vapor with almost no moles. All
    ///     other fields get zero.
    /// </remarks>
    private static IEnumerable<(string Field, float Expected, float Actual, double Bracket)> ComparedFields(
        Scenario scenario, ChunkState expected, ChunkState actual, int voxel)
    {
        for (int channel = 0; channel < scenario.ChannelGasIds.Length; channel++)
        {
            double bracket = scenario.CondensingChannels.Contains(channel)
                ? Math.Max(1e-7d, scenario.Moles[voxel, channel] / (double)(1 << 23))
                : 0d;

            yield return ($"channel {channel} moles", expected.Moles[channel][voxel], actual.Moles[channel][voxel],
                bracket);
        }

        yield return ("temperature", expected.Temperature[voxel], actual.Temperature[voxel], 0d);
        yield return ("heat capacity", expected.HeatCapacity[voxel], actual.HeatCapacity[voxel], 0d);
        yield return ("pressure", expected.Pressure[voxel], actual.Pressure[voxel], 0d);
        yield return ("vacuum", expected.IsVacuum[voxel] ? 1f : 0f, actual.IsVacuum[voxel] ? 1f : 0f, 0d);
    }

    private static TransportConfig Tables(AtmosWorldSolverContext context)
    {
        TransportConfig? cache = null;
        return TransportConfig.Get(ref cache, context.Config);
    }

    // Zero against zero is not an error, so empty channels and vacuum voxels compare with no error.
    private static double RelativeError(float expected, float actual)
    {
        if (expected == actual)
            return 0d;

        double scale = Math.Max(Math.Abs((double)expected), Math.Abs((double)actual));
        return Math.Abs((double)expected - actual) / scale;
    }

    /// <param name="Gases">Gas properties indexed by gas ID.</param>
    /// <param name="PhaseChanges">
    ///     Phase change components indexed by gas ID. <see cref="CreateConfig" /> copies them and sets the
    ///     condensation flags for each configuration.
    /// </param>
    /// <param name="ChannelGasIds">
    ///     The gas ID in each chunk channel, in the order that <see cref="BuildChunk" /> makes the channels.
    /// </param>
    /// <param name="CondensingChannels">
    ///     The channels with a gas that condenses in the full configuration, in ascending order.
    /// </param>
    /// <param name="Temperatures">The temperature of each voxel at the start.</param>
    /// <param name="Moles">The moles at the start, indexed by voxel and then channel.</param>
    private sealed record Scenario(
        GasProperties[] Gases,
        GasPhaseChange[] PhaseChanges,
        int[] ChannelGasIds,
        int[] CondensingChannels,
        float[] Temperatures,
        float[,] Moles);
}