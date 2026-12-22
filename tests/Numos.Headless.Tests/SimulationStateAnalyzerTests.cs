using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Headless.Diagnostics;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class SimulationStateAnalyzerTests
{
    [Test]
    public void Analyze_UsesDraftGasNamesAndEnergyWithCapturedVelocityAndVolume()
    {
        var gas = new GasProperties { Name = "Applied", MolarMass = 1f, MolarHeatCapacityAtConstantVolume = 2f };
        var applied = new AtmosConfig { GasRegistry = [gas], DefaultTemperatureFallback = 250f, VoxelVolume = 2f };
        var draft = new AtmosConfig
        {
            GasRegistry = [gas with { Name = "Draft", MolarMass = 2f, MolarHeatCapacityAtConstantVolume = 6f }],
            DefaultTemperatureFallback = 400f,
            VoxelVolume = 10f
        };

        using var simulation = new AtmosSimulation(applied, 1, 1, 1);
        var first = simulation.CreateAndRegisterChunk(Int3.Zero);
        var second = simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.SetChunkClassification(first, new VoxelClassification(1));
        simulation.SetChunkClassification(second, new VoxelClassification(1));
        simulation.SetVoxelGasVolume(first, 0, 1f, GasVolumeMode.Compress);
        simulation.GetVoxelGasMixture(first, 0).AddGas(0, 5f, 300f);
        simulation.GetVoxelGasMixture(second, 0).AddGas(0, 2f, 300f);
        simulation.SetVoxelTemperature(second, 0, float.NaN);
        simulation.WriteChunkData(first, EulerMomentum.Fields.X, [5f]);

        var options = new SimulationObservationOptions { IncludeVoxels = true, MaxIssueLocations = 1 };
        var draftReport = SimulationStateAnalyzer.Analyze(simulation, draft, options);
        var appliedReport = SimulationStateAnalyzer.Analyze(simulation, applied, options);
        var firstChunk = draftReport.Chunks[0];
        var secondChunk = draftReport.Chunks[1];

        Assert.Multiple(() =>
        {
            Assert.That(draftReport.Config.Gases[0].Name, Is.EqualTo("Draft"));
            Assert.That(draftReport.Global.Gases, Is.EqualTo(new[] { new GasTotalReport(0, "Draft", 7d) }));
            Assert.That(firstChunk.Summary.Gases, Is.EqualTo(new[] { new GasTotalReport(0, "Draft", 5d) }));
            Assert.That(firstChunk.Voxels[0].Gases, Is.EqualTo(new[] { new VoxelGasReport(0, "Draft", 5f) }));
            Assert.That(firstChunk.Voxels[0].GasVolumeM3, Is.EqualTo(1f));
            Assert.That(firstChunk.Voxels[0].VelocityMps, Is.EqualTo(new FloatVector(1f, 0f, 0f)));
            Assert.That(firstChunk.Voxels[0].SensibleEnergyJ, Is.EqualTo(9000d));
            Assert.That(secondChunk.Voxels[0].SensibleEnergyJ, Is.EqualTo(4800d));
            Assert.That(firstChunk.Summary.SensibleEnergyJ, Is.EqualTo(9000d));
            Assert.That(secondChunk.Summary.SensibleEnergyJ, Is.EqualTo(4800d));
            Assert.That(draftReport.Global.SensibleEnergyJ, Is.EqualTo(13800d));
            Assert.That(appliedReport.Global.Gases, Is.EqualTo(new[] { new GasTotalReport(0, "Applied", 7d) }));
            Assert.That(appliedReport.Global.SensibleEnergyJ, Is.EqualTo(4000d));
            Assert.That(secondChunk.Voxels[0].TemperatureK, Is.NaN);
            Assert.That(draftReport.Global.Anomalies.NonFiniteTemperatureCount, Is.EqualTo(1));
            Assert.That(secondChunk.Summary.Anomalies.NonFiniteTemperatureCount, Is.EqualTo(1));
            Assert.That(draftReport.IssueLocations, Has.Length.EqualTo(1));
            Assert.That(draftReport.IssueLocations[0].Kind, Is.EqualTo("nonFiniteTemperature"));
            Assert.That(draftReport.IssueLocationsTruncated, Is.False);
        });
    }

    [Test]
    public void Analyze_AccumulatesGlobalTotalsInVoxelOrder()
    {
        var gas = new GasProperties { Name = "Gas", MolarHeatCapacityAtConstantVolume = 1f };
        var config = new AtmosConfig { GasRegistry = [gas] };
        const float large = 1L << 55;

        using var simulation = new AtmosSimulation(config, 2, 1, 1);
        var first = simulation.CreateAndRegisterChunk(Int3.Zero);
        var second = simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.SetChunkClassification(first, new VoxelClassification(1));
        simulation.SetChunkClassification(second, new VoxelClassification(1));
        simulation.GetVoxelGasMixture(first, 0).AddGas(0, large, 1f);
        simulation.GetVoxelGasMixture(second, 0).AddGas(0, 4f, 1f);
        simulation.GetVoxelGasMixture(second, 1).AddGas(0, 4f, 1f);

        var report = SimulationStateAnalyzer.Analyze(simulation, config);

        // Each addition of 4 rounds back to 2^55 in double precision. The chunk subtotal of 8 would survive.
        Assert.Multiple(() =>
        {
            Assert.That(report.Chunks[1].Summary.TotalMoles, Is.EqualTo(8d));
            Assert.That(report.Global.TotalMoles, Is.EqualTo((double)large));
            Assert.That(report.Global.Gases[0].Moles, Is.EqualTo((double)large));
            Assert.That(report.Global.SensibleEnergyJ, Is.EqualTo((double)large));
        });
    }
}
