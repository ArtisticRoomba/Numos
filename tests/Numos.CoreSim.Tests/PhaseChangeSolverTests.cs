using Numos.CoreSim.Solvers;

namespace Numos.CoreSim.Tests;

/// <summary>
///     Compares <see cref="PhaseChangeSolver" /> with an oracle that condenses one gas at a time.
/// </summary>
/// <remarks>
///     A configuration where only one gas has <see cref="GasProperties.CondensationEnabled" /> runs only the
///     first-solve path of the solver. That path calculates the heat capacity of all other gases with no shared sums.
///     One run of such a configuration for each condensing gas, in ascending channel order, gives the reference result.
///     The full solver must agree with it, with an error that is not more than the tolerance.
///     Each oracle configuration has the same registry, heat capacities, and channel order as the full configuration.
///     Only the condensation flags are different.
/// </remarks>
public sealed class PhaseChangeSolverTests
{
    private const float RateFactor = 0.8f;
    private const double RelativeTolerance = 1e-5;
    private const int FuzzSeed = 20261127;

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
        AtmosSolverConfigSnapshot config = CreateConfig(scenario, scenario.CondensingChannels);
        AtmosChunk chunk = BuildChunk(scenario, config);
        new PhaseChangeSolver().Solve(chunk, config, awakeChunkCount: int.MaxValue);
        AtmosChunk oracle = SolveOneGasAtATime(scenario, config, out int[] condensedCounts);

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
        AtmosSolverConfigSnapshot config = CreateConfig(scenario, scenario.CondensingChannels);
        AtmosChunk sequential = BuildChunk(scenario, config);
        AtmosChunk parallel = BuildChunk(scenario, config);

        var solver = new PhaseChangeSolver();
        solver.Solve(sequential, config, awakeChunkCount: int.MaxValue);
        // Zero is less than all worker counts, so this call always uses the per-voxel parallel branch.
        solver.Solve(parallel, config, awakeChunkCount: 0);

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
    ///     the solver prevents that subtraction, but this test does not show that.
    /// </remarks>
    [TestCase(false)]
    [TestCase(true)]
    public void Solve_DominantVaporNextToTraceGasMatchesOracle(bool leadingCondensingGas)
    {
        const ushort voxel = 0;
        const float traceMoles = 1e-6f;
        Scenario scenario = CreateTraceScenario(leadingCondensingGas, traceMoles);
        AtmosSolverConfigSnapshot config = CreateConfig(scenario, scenario.CondensingChannels);
        AtmosChunk chunk = BuildChunk(scenario, config);
        new PhaseChangeSolver().Solve(chunk, config, awakeChunkCount: int.MaxValue);
        AtmosChunk oracle = SolveOneGasAtATime(scenario, config, out int[] condensedCounts);

        int traceChannel = scenario.ChannelGasIds.Length - 2;
        int lastChannel = scenario.ChannelGasIds.Length - 1;
        Assert.Multiple(() =>
        {
            // Each condensing gas, also the gas after the trace gas, must condense, or the test does not get to the
            // shared-sum path.
            Assert.That(condensedCounts[voxel], Is.EqualTo(scenario.CondensingChannels.Length));
            Assert.That(chunk.ActiveGases[lastChannel].Moles[voxel], Is.LessThan(scenario.Moles[voxel, lastChannel]));
            Assert.That(chunk.ActiveGases[traceChannel].Moles[voxel], Is.EqualTo(traceMoles));

            foreach ((string field, float expected, float actual, double bracket) in
                     ComparedFields(scenario, oracle, chunk, voxel))
            {
                Assert.That(float.IsFinite(actual), Is.True, $"{field} is {actual}");
                if (Math.Abs((double)expected - actual) > bracket)
                {
                    Assert.That(RelativeError(expected, actual), Is.LessThanOrEqualTo(RelativeTolerance),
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
        for (int gasId = 0; gasId < gasCount; gasId++)
        {
            gases[gasId] = new GasProperties
            {
                Name = $"Gas{gasId}",
                MolarHeatCapacityAtConstantVolume = 12f + random.NextSingle() * 48f,
                BoilingPoint = 150f + random.NextSingle() * 300f,
                MolarEnthalpyOfVaporization = 5_000f + random.NextSingle() * 40_000f,
                DiffusionCoefficient = 0.02f
            };
        }

        int voxelCount = new AtmosChunk().VoxelCount;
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

        return new Scenario(gases, FuzzChannelGasIds, FuzzCondensingChannels, temperatures, moles);
    }

    private static Scenario CreateTraceScenario(bool leadingCondensingGas, float traceMoles)
    {
        var gases = new List<GasProperties>();
        var channelMoles = new List<float>();
        if (leadingCondensingGas)
        {
            gases.Add(new GasProperties
            {
                Name = "Lead", MolarHeatCapacityAtConstantVolume = 25f, BoilingPoint = 300f,
                MolarEnthalpyOfVaporization = 20_000f
            });
            channelMoles.Add(5f);
        }

        gases.Add(new GasProperties
        {
            Name = "Vapor", MolarHeatCapacityAtConstantVolume = 28f, BoilingPoint = 373.15f,
            MolarEnthalpyOfVaporization = 40_657f
        });
        channelMoles.Add(1e6f);
        gases.Add(new GasProperties { Name = "Trace", MolarHeatCapacityAtConstantVolume = 20.8f });
        channelMoles.Add(traceMoles);
        gases.Add(new GasProperties
        {
            Name = "Second", MolarHeatCapacityAtConstantVolume = 33f, BoilingPoint = 800f,
            MolarEnthalpyOfVaporization = 50_000f
        });
        channelMoles.Add(1_000f);

        int gasCount = gases.Count;
        int voxelCount = new AtmosChunk().VoxelCount;
        var temperatures = new float[voxelCount];
        var moles = new float[voxelCount, gasCount];
        temperatures[0] = 200f;
        for (int channel = 0; channel < gasCount; channel++)
            moles[0, channel] = channelMoles[channel];

        int[] channelGasIds = Enumerable.Range(0, gasCount).ToArray();
        int[] condensingChannels = channelGasIds.Where(channel => channel != gasCount - 2).ToArray();
        return new Scenario(gases.ToArray(), channelGasIds, condensingChannels, temperatures, moles);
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
            if (scenario.Moles[voxel, channel] > AtmosSolverConstants.MinimumMolesForCondensation)
                count++;
        }

        return count;
    }

    private static AtmosSolverConfigSnapshot CreateConfig(Scenario scenario, IReadOnlyCollection<int> condensingChannels)
    {
        var config = new AtmosConfig { CondensationRateFactor = RateFactor };
        for (int gasId = 0; gasId < scenario.Gases.Length; gasId++)
        {
            int channel = Array.IndexOf(scenario.ChannelGasIds, gasId);
            config.GasRegistry.Add(scenario.Gases[gasId] with { CondensationEnabled = condensingChannels.Contains(channel) });
        }

        var snapshot = new AtmosSolverConfigSnapshot();
        snapshot.Capture(config.CreateSnapshot());
        return snapshot;
    }

    private static AtmosChunk BuildChunk(Scenario scenario, AtmosSolverConfigSnapshot config)
    {
        var chunk = new AtmosChunk();
        int gasCount = scenario.ChannelGasIds.Length;
        foreach (int gasId in scenario.ChannelGasIds)
            chunk.GetOrCreateGasChannel(gasId);

        for (ushort voxel = 0; voxel < chunk.VoxelCount; voxel++)
        {
            for (int channel = 0; channel < gasCount; channel++)
            {
                float moles = scenario.Moles[voxel, channel];
                if (moles == 0f)
                    continue;

                int gasId = scenario.ChannelGasIds[channel];
                chunk.InjectGasToVoxel(
                    voxel, gasId, moles, scenario.Temperatures[voxel],
                    config.GetMolarHeatCapacityAtConstantVolume(gasId), config.PressurePerMoleKelvin);
            }
        }

        chunk.RebuildActiveAirIndices();
        for (int channel = 0; channel < gasCount; channel++)
            Assert.That(chunk.ActiveGases[channel].GasId, Is.EqualTo(scenario.ChannelGasIds[channel]));

        return chunk;
    }

    /// <summary>
    ///     Condenses the scenario one gas at a time, each with a configuration where only that gas condenses.
    /// </summary>
    /// <param name="condensedCounts">The number of gases in each voxel that have less moles after the solve.</param>
    private static AtmosChunk SolveOneGasAtATime(
        Scenario scenario, AtmosSolverConfigSnapshot fullConfig, out int[] condensedCounts)
    {
        AtmosChunk chunk = BuildChunk(scenario, fullConfig);
        condensedCounts = new int[chunk.VoxelCount];
        var solver = new PhaseChangeSolver();
        var before = new float[chunk.VoxelCount];
        foreach (int channel in scenario.CondensingChannels)
        {
            AtmosSolverConfigSnapshot config = CreateConfig(scenario, [channel]);
            AssertSameChannelLayout(fullConfig, config);

            Array.Copy(chunk.ActiveGases[channel].Moles, before, chunk.VoxelCount);
            solver.Solve(chunk, config, awakeChunkCount: int.MaxValue);
            for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
            {
                if (chunk.ActiveGases[channel].Moles[voxel] != before[voxel])
                    condensedCounts[voxel]++;
            }
        }

        return chunk;
    }

    private static void AssertSameChannelLayout(AtmosSolverConfigSnapshot expected, AtmosSolverConfigSnapshot actual)
    {
        Assert.That(actual.GasPropertyCount, Is.EqualTo(expected.GasPropertyCount));
        for (int gasId = 0; gasId < expected.GasPropertyCount; gasId++)
        {
            Assert.That(
                actual.GetMolarHeatCapacityAtConstantVolume(gasId),
                Is.EqualTo(expected.GetMolarHeatCapacityAtConstantVolume(gasId)));

            Assert.That(expected.TryGetGasProperties(gasId, out GasProperties expectedGas), Is.True);
            Assert.That(actual.TryGetGasProperties(gasId, out GasProperties actualGas), Is.True);
            Assert.That(actualGas with { CondensationEnabled = false },
                Is.EqualTo(expectedGas with { CondensationEnabled = false }));
        }
    }

    /// <remarks>
    ///     The equilibrium solve stops when its bracket is not more than <c>max(1e-7 mol, n0 / 2^23)</c> wide. A heat
    ///     capacity with a small difference can stop it at a different point in that bracket. The moles of a condensing
    ///     channel thus get that width as an absolute bound, which is important for a vapor with almost no moles. All
    ///     other fields get zero.
    /// </remarks>
    private static IEnumerable<(string Field, float Expected, float Actual, double Bracket)> ComparedFields(
        Scenario scenario, AtmosChunk expected, AtmosChunk actual, ushort voxel)
    {
        for (int channel = 0; channel < scenario.ChannelGasIds.Length; channel++)
        {
            double bracket = scenario.CondensingChannels.Contains(channel)
                ? Math.Max(1e-7d, scenario.Moles[voxel, channel] / (double)(1 << 23))
                : 0d;

            yield return ($"channel {channel} moles", expected.ActiveGases[channel].Moles[voxel],
                actual.ActiveGases[channel].Moles[voxel], bracket);
        }

        yield return ("temperature", expected.Temperature[voxel], actual.Temperature[voxel], 0d);
        yield return ("heat capacity", expected.TotalHeatCapacity[voxel], actual.TotalHeatCapacity[voxel], 0d);
        yield return ("pressure", expected.TotalPressure[voxel], actual.TotalPressure[voxel], 0d);
        yield return ("vacuum", expected.IsVacuum[voxel] ? 1f : 0f, actual.IsVacuum[voxel] ? 1f : 0f, 0d);
    }

    // Zero against zero is not an error, so empty channels and vacuum voxels compare with no error.
    private static double RelativeError(float expected, float actual)
    {
        if (expected == actual)
            return 0d;

        double scale = Math.Max(Math.Abs((double)expected), Math.Abs((double)actual));
        return Math.Abs((double)expected - actual) / scale;
    }

    /// <param name="Gases">
    ///     Gas properties indexed by gas ID. <see cref="CreateConfig" /> sets the condensation flags for each
    ///     configuration.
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
        int[] ChannelGasIds,
        int[] CondensingChannels,
        float[] Temperatures,
        float[,] Moles);
}
