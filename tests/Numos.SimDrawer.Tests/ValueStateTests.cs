using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.SimDrawer.Tests;

[TestFixture]
public sealed class ValueStateTests
{
    [Test]
    public void NaNTemperature_IsInvalidAndCounted()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(new Int3(0, 0, 0), temperature: [float.NaN, 300f]);

        var frame = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Temperature, 1);

        var chunk = frame.Chunks[new Int3(0, 0, 0)];
        Assert.Multiple(() =>
        {
            Assert.That(chunk.GetCell(0).IsVisible, Is.True);
            Assert.That(chunk.GetCell(0).ValueState, Is.EqualTo(VisualizationValueState.Invalid));
            Assert.That(chunk.GetCell(0).Color, Is.EqualTo(VisualizationRegistry.InvalidColor));
            Assert.That(chunk.GetCell(1).ValueState, Is.EqualTo(VisualizationValueState.Normal));
            Assert.That(chunk.InvalidCellCount, Is.EqualTo(1));
            Assert.That(frame.InvalidCellCount, Is.EqualTo(1));
            Assert.That(frame.AboveRangeCellCount, Is.Zero);
            Assert.That(frame.BelowRangeCellCount, Is.Zero);
            Assert.That(frame.HasMissingData, Is.False);
        });
    }

    [Test]
    public void InfinitePressure_IsInvalid()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(new Int3(0, 0, 0), pressure: [float.PositiveInfinity, 100f]);

        var frame = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Pressure, 1);

        var cell = frame.Chunks[new Int3(0, 0, 0)].GetCell(0);
        Assert.Multiple(() =>
        {
            Assert.That(cell.ValueState, Is.EqualTo(VisualizationValueState.Invalid));
            Assert.That(cell.Color, Is.EqualTo(VisualizationRegistry.InvalidColor));
            Assert.That(frame.InvalidCellCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void FixedRange_CountsClippedCellsAndDrawsThemInTheEndColors()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(new Int3(0, 0, 0), temperature: [10f, 50f, 200f]);

        var clipped = builder.BuildSimulation(
            [snapshot],
            BuiltInVisualizationIds.Temperature,
            1,
            rangeOverride: new VisualizationRange(20f, 100f));
        var automatic = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Temperature, 2);

        var chunk = clipped.Chunks[new Int3(0, 0, 0)];
        var legend = clipped.Visualization.Legend.Entries;
        Assert.Multiple(() =>
        {
            Assert.That(chunk.GetCell(0).ValueState, Is.EqualTo(VisualizationValueState.BelowRange));
            Assert.That(chunk.GetCell(1).ValueState, Is.EqualTo(VisualizationValueState.Normal));
            Assert.That(chunk.GetCell(2).ValueState, Is.EqualTo(VisualizationValueState.AboveRange));
            Assert.That(chunk.GetCell(0).Color, Is.EqualTo(legend[0].Color));
            Assert.That(chunk.GetCell(2).Color, Is.EqualTo(legend[^1].Color));
            Assert.That(clipped.BelowRangeCellCount, Is.EqualTo(1));
            Assert.That(clipped.AboveRangeCellCount, Is.EqualTo(1));
            Assert.That(clipped.InvalidCellCount, Is.Zero);
            Assert.That(automatic.BelowRangeCellCount, Is.Zero);
            Assert.That(automatic.AboveRangeCellCount, Is.Zero);
        });
    }

    [Test]
    public void VelocityMapWithoutVelocityReader_HidesCellsAndFlagsMissingData()
    {
        var config = VelocitySnapshots.UnitMassConfig();
        var builder = new SimulationFrameBuilder(config);
        var snapshot = VelocitySnapshots.WithVelocity(
            CreateSnapshot(new Int3(0, 0, 0), gases: [VelocitySnapshots.UnitGas(2)]),
            config,
            velocityX: [1f, 2f]);

        var frame = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Speed, 1);

        var chunk = frame.Chunks[new Int3(0, 0, 0)];
        Assert.Multiple(() =>
        {
            Assert.That(chunk.VisibleCellCount, Is.Zero);
            Assert.That(chunk.HasMissingData, Is.True);
            Assert.That(chunk.InvalidCellCount, Is.Zero);
            Assert.That(frame.HasMissingData, Is.True);
            Assert.That(frame.InvalidCellCount, Is.Zero);
        });
    }

    [Test]
    public void ReusedChunk_KeepsItsCounts()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot(new Int3(0, 0, 0), temperature: [float.NaN, 300f]);
        snapshot.Version = new AtmosChunkVersion(1, 1);

        var first = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.Temperature, 1);
        var second = builder.BuildSimulation(
            [snapshot], BuiltInVisualizationIds.Temperature, 2, previousFrame: first);

        Assert.Multiple(() =>
        {
            Assert.That(second.Chunks[new Int3(0, 0, 0)], Is.SameAs(first.Chunks[new Int3(0, 0, 0)]));
            Assert.That(second.InvalidCellCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void RetainedChunk_IsLeftOutOfTheFrameCounts()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var focused = CreateSnapshot(new Int3(0, 0, 0), temperature: [10f, 50f]);
        var hidden = CreateSnapshot(new Int3(1, 0, 0), temperature: [200f]);

        var first = builder.BuildSimulation(
            [focused, hidden],
            BuiltInVisualizationIds.Temperature,
            1,
            rangeOverride: new VisualizationRange(20f, 100f));
        var second = builder.BuildSimulation(
            [focused, hidden],
            BuiltInVisualizationIds.Temperature,
            2,
            previousFrame: first,
            mappingScope: new HashSet<Int3> { focused.GridPosition },
            rangeOverride: new VisualizationRange(0f, 300f));

        // The hidden chunk keeps its colors and its above-range cell from the first range. Under the second range
        // nothing is clipped, so a frame that summed the retained chunk would report a clipped cell that is not.
        Assert.Multiple(() =>
        {
            Assert.That(second.Chunks[hidden.GridPosition], Is.SameAs(first.Chunks[hidden.GridPosition]));
            Assert.That(second.Chunks[hidden.GridPosition].AboveRangeCellCount, Is.EqualTo(1));
            Assert.That(first.AboveRangeCellCount, Is.EqualTo(1));
            Assert.That(first.BelowRangeCellCount, Is.EqualTo(1));
            Assert.That(second.AboveRangeCellCount, Is.Zero);
            Assert.That(second.BelowRangeCellCount, Is.Zero);
        });
    }

    [Test]
    public void CustomVisualization_ReportsNormalAndKeepsCellsWithoutVelocity()
    {
        var config = new AtmosConfig();
        var registry = VisualizationRegistry.CreateDefault(config);
        var custom = new FixedColorVisualization();
        registry.Register(custom);
        var builder = new SimulationFrameBuilder(config, registry);
        var snapshot = CreateSnapshot(new Int3(0, 0, 0), temperature: [float.NaN, 300f]);

        var frame = builder.BuildSimulation([snapshot], FixedColorVisualization.VisualizationId, 1);

        var chunk = frame.Chunks[new Int3(0, 0, 0)];
        bool visible = ((IVisualizationMethod)custom).TryGetColor(default(VoxelSample), out _, out var state);
        Assert.Multiple(() =>
        {
            Assert.That(visible, Is.True);
            Assert.That(state, Is.EqualTo(VisualizationValueState.Normal));
            Assert.That(chunk.VisibleCellCount, Is.EqualTo(2));
            Assert.That(chunk.GetCell(0).ValueState, Is.EqualTo(VisualizationValueState.Normal));
            Assert.That(frame.InvalidCellCount, Is.Zero);
            Assert.That(frame.HasMissingData, Is.False);
        });
    }

    private static AtmosChunkSnapshot CreateSnapshot(
        Int3 position,
        float[]? temperature = null,
        float[]? pressure = null,
        GasSnapshot[]? gases = null)
    {
        int count = temperature?.Length ?? pressure?.Length ?? gases?[0].Moles.Length ?? 1;
        return new AtmosChunkSnapshot
        {
            GridPosition = position,
            Dimensions = new Int3(count, 1, 1),
            TotalPressure = pressure ?? Enumerable.Repeat(100f, count).ToArray(),
            Temperature = temperature ?? Enumerable.Repeat(293.15f, count).ToArray(),
            VoxelRoomMap = Enumerable.Repeat(1, count).ToArray(),
            Gases = gases ?? [],
            SolverArrays = [],
            ActiveAirCount = count,
            ActiveGasCount = gases?.Length ?? 0
        };
    }

    private sealed class FixedColorVisualization : IVisualizationMethod
    {
        public const string VisualizationId = "test-fixed-color";

        public string Id => VisualizationId;

        public string DisplayName => "Fixed color";

        public bool TryGetColor(in VoxelSample sample, out ColorRgba color)
        {
            color = new ColorRgba(0.25f, 0.5f, 0.75f);
            return true;
        }

        public VisualizationLegend CreateLegend(IReadOnlyCollection<int> activeGasIds)
        {
            return new VisualizationLegend("Fixed color", "", VisualizationLegendKind.Categories, []);
        }
    }
}
