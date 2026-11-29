using Numos.API;
using Numos.Maths;

namespace Numos.CoreSim.IntegrationTests;

/// <summary>
///     The thermal stages give the same result in a fixed time span, for each interval that a host gives them.
/// </summary>
/// <remarks>
///     Each run applies one explicit step, so a longer interval is a larger step, and the curves are different by a
///     first-order error. The conduction tolerances are more than the measured residuals, 0.6 K at interval 48 and
///     1.24 K at 192. Without the scaling, those intervals stop 36 K and 26 K away from the default result.
///     Condensation decreases in the direction of a fixed equilibrium, so its scaled rate agrees with the default to
///     approximately 1e-6 mol.
/// </remarks>
[TestFixture]
public sealed class ThermalStageIntervalTests
{
    private const int TickRate = 960;
    private const int DefaultInterval = 96;
    private const string CondensableGasName = "Condensable";

    private static readonly string[] ThermalStages =
    [
        AtmosBuiltInSolvers.Thermodynamics,
        AtmosBuiltInSolvers.ExplicitThermalTransport,
        AtmosBuiltInSolvers.ThermalBoundary
    ];

    [TestCase(48, 1f)]
    [TestCase(192, 1.5f)]
    public void IntraChunkConduction_MatchesDefaultInterval(int interval, float toleranceKelvin)
    {
        (float hot, float cold) expected = RunIntraChunk(DefaultInterval);
        (float hot, float cold) actual = RunIntraChunk(interval);
        TestContext.Out.WriteLine($"intra 96: {expected}, {interval}: {actual}");

        AssertAgrees(actual, expected, toleranceKelvin);
    }

    [TestCase(48, 1f)]
    [TestCase(192, 1.5f)]
    public void CrossChunkConduction_MatchesDefaultInterval(int interval, float toleranceKelvin)
    {
        (float hot, float cold) expected = RunCrossChunk(DefaultInterval);
        (float hot, float cold) actual = RunCrossChunk(interval);
        TestContext.Out.WriteLine($"boundary 96: {expected}, {interval}: {actual}");

        AssertAgrees(actual, expected, toleranceKelvin);
    }

    [TestCase(48, 1f)]
    [TestCase(192, 1.5f)]
    public void PortalConduction_MatchesDefaultInterval(int interval, float toleranceKelvin)
    {
        (float hot, float cold) expected = RunPortal(DefaultInterval);
        (float hot, float cold) actual = RunPortal(interval);
        TestContext.Out.WriteLine($"portal 96: {expected}, {interval}: {actual}");

        AssertAgrees(actual, expected, toleranceKelvin);
    }

    [TestCase(48, 1e-4f)]
    [TestCase(192, 1e-4f)]
    public void Condensation_MatchesDefaultInterval(int interval, float toleranceMoles)
    {
        float expected = RunCondensation(DefaultInterval);
        float actual = RunCondensation(interval);
        TestContext.Out.WriteLine($"condensation 96: {expected}, {interval}: {actual}");

        Assert.That(actual, Is.EqualTo(expected).Within(toleranceMoles));
    }

    private static (float Hot, float Cold) RunIntraChunk(int interval)
    {
        using var simulation = SimTestHelpers.CreateLegacySimulation(CreateConductionConfig(), 2, 1, 1, TickRate);
        SetThermalInterval(simulation.World, interval);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        AddVoxel(simulation, chunk, 0, 600f);
        AddVoxel(simulation, chunk, 1, 300f);

        simulation.Tick(TickRate);

        var snapshot = simulation.GetChunkSnapshot(chunk);
        return (snapshot.Temperature[0], snapshot.Temperature[1]);
    }

    private static (float Hot, float Cold) RunCrossChunk(int interval)
    {
        using var simulation = SimTestHelpers.CreateLegacySimulation(CreateConductionConfig(), 1, 1, 1, TickRate);
        SetThermalInterval(simulation.World, interval);
        var hot = SimSetup.CreateOpenChunk(simulation, default);
        var cold = SimSetup.CreateOpenChunk(simulation, Int3.PosX);
        AddVoxel(simulation, hot, 0, 600f);
        AddVoxel(simulation, cold, 0, 300f);

        simulation.Tick(TickRate);

        return (simulation.GetChunkSnapshot(hot).Temperature[0], simulation.GetChunkSnapshot(cold).Temperature[0]);
    }

    private static (float Hot, float Cold) RunPortal(int interval)
    {
        using var world = new AtmosWorld(CreateConductionConfig(), AtmosTransportModel.Legacy, TickRate);
        SetThermalInterval(world, interval);
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var hot = SimSetup.CreateOpenChunk(first, default);
        var cold = SimSetup.CreateOpenChunk(second, default);
        AddVoxel(first, hot, 0, 600f);
        AddVoxel(second, cold, 0, 300f);
        world.CreatePortal(first.GetCellRef(hot, 0), second.GetCellRef(cold, 0), ExplicitLinkFlags.ThermalTransport);

        world.Tick(TickRate);

        return (first.GetVoxelSnapshot(hot, 0).Temperature, second.GetVoxelSnapshot(cold, 0).Temperature);
    }

    /// <summary>
    ///     Returns the remaining vapor after one second. The low rate factor keeps the remaining condensable vapor of
    ///     the default run more than the cutoff. When it is not more than the cutoff, the solver condenses all of it
    ///     immediately.
    /// </summary>
    private static float RunCondensation(int interval)
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.CondensationRateFactor = 0.2f;
        config.GasRegistry =
        [
            new GasProperties
            {
                Name = CondensableGasName,
                MolarHeatCapacityAtConstantVolume = 5f,
                BoilingPoint = 200f,
                CondensationEnabled = true,
                MolarEnthalpyOfVaporization = AtmosPhysicalConstants.MolarGasConstant * 200f + 10f,
                LiquidId = 12,
                DiffusionCoefficient = 0f
            }
        ];

        using var simulation = SimTestHelpers.CreateLegacySimulation(config, 1, 1, 1, TickRate);
        SetThermalInterval(simulation.World, interval);
        var chunk = SimSetup.CreateOpenChunk(simulation, default);
        simulation.SetVoxelTemperature(chunk, 0, 0, 0, 200f);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, CondensableGasName, 10f, 200f);

        simulation.Tick(TickRate);

        return SimMetrics.Moles(simulation.GetChunkSnapshot(chunk), 0, 0);
    }

    /// <summary>
    ///     With two moles in each voxel at Cv = 1, each voxel holds 2 J/K, so the 0.05 J/K conductance stays much
    ///     less than the equilibrium cap. Bulk flow is off, so only heat moves.
    /// </summary>
    private static AtmosConfig CreateConductionConfig()
    {
        var config = SimConfigs.CreateDeterministicConfig();
        config.BulkFlowCoefficient = 0f;
        config.ThermalConductance = 0.05f;
        return config;
    }

    private static void AddVoxel(AtmosSimulation simulation, AtmosChunkHandle chunk, int x, float temperature)
    {
        simulation.SetVoxelTemperature(chunk, x, 0, 0, temperature);
        simulation.AddGasToVoxel(chunk, x, 0, 0, SimConfigs.FirstGasName, 2f, temperature);
    }

    private static void SetThermalInterval(AtmosWorld world, int interval)
    {
        foreach (string stage in ThermalStages)
            Assert.That(world.Solvers.SetInterval(stage, interval), Is.True);
    }

    private static void AssertAgrees((float Hot, float Cold) actual, (float Hot, float Cold) expected, float tolerance)
    {
        Assert.Multiple(() =>
        {
            Assert.That(actual.Hot, Is.EqualTo(expected.Hot).Within(tolerance), "hot voxel");
            Assert.That(actual.Cold, Is.EqualTo(expected.Cold).Within(tolerance), "cold voxel");
        });
    }
}
