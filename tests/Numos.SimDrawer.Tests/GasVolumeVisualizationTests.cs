using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.SimDrawer.Tests;

[TestFixture]
public sealed class GasVolumeVisualizationTests
{
    [Test]
    public void GetRequiredSnapshotFields_AddsTheOccupiedVolumes()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());

        Assert.Multiple(() =>
        {
            Assert.That(
                builder.GetRequiredSnapshotFields(BuiltInVisualizationIds.GasVolume),
                Is.EqualTo(AtmosChunkSnapshotFields.VoxelClassification | AtmosChunkSnapshotFields.OccupiedVolume));

            Assert.That(
                builder.GetRequiredSnapshotFields(BuiltInVisualizationIds.Density),
                Is.EqualTo(
                    AtmosChunkSnapshotFields.VoxelClassification |
                    AtmosChunkSnapshotFields.Gases |
                    AtmosChunkSnapshotFields.OccupiedVolume));

            Assert.That(
                builder.GetRequiredSnapshotFields(BuiltInVisualizationIds.Temperature) &
                AtmosChunkSnapshotFields.OccupiedVolume,
                Is.EqualTo(AtmosChunkSnapshotFields.None));
        });
    }

    [Test]
    public void BuildSimulation_SpansTheGasVolumesAndHidesSolids()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig { VoxelVolume = 2f });
        var snapshot = CreateSnapshot([0.8f, 0f, 0f], [0.2f, 0f, 0f], [1, 1, VoxelClassification.RoomSolid]);

        var frame = builder.BuildSimulation([snapshot], BuiltInVisualizationIds.GasVolume, 1);
        var chunk = frame.Chunks.Values.Single();

        Assert.Multiple(() =>
        {
            Assert.That(frame.Visualization.DisplayName, Is.EqualTo("Gas volume"));
            Assert.That(frame.Visualization.Range.Minimum, Is.EqualTo(1f));
            Assert.That(frame.Visualization.Range.Maximum, Is.EqualTo(2f));
            Assert.That(chunk.GetCell(0).IsVisible, Is.True);
            Assert.That(chunk.GetCell(1).IsVisible, Is.True);
            Assert.That(chunk.GetCell(0).Color, Is.Not.EqualTo(chunk.GetCell(1).Color));
            Assert.That(chunk.GetCell(2).IsVisible, Is.False);
        });
    }

    [Test]
    public void BuildSimulation_RejectsASnapshotWithoutTheOccupiedVolumes()
    {
        var builder = new SimulationFrameBuilder(new AtmosConfig());
        var snapshot = CreateSnapshot([], [], [1, 1, 1]);

        Assert.Throws<ArgumentException>(() =>
            builder.BuildSimulation([snapshot], BuiltInVisualizationIds.GasVolume, 1));
    }

    private static AtmosChunkSnapshot CreateSnapshot(float[] host, float[] stage, int[] rooms)
    {
        return new AtmosChunkSnapshot
        {
            GridPosition = Int3.Zero,
            Dimensions = new Int3(3, 1, 1),
            TotalPressure = [],
            Temperature = [],
            VoxelRoomMap = rooms,
            Gases = [],
            HostOccupiedVolume = host,
            StageOccupiedVolume = stage,
            ActiveAirCount = 3
        };
    }
}