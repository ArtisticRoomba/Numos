using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Solvers.GasReactions;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class ReactionIgnitionTests
{
    private static (AtmosWorld World, AtmosSimulation Simulation, AtmosChunkHandle Chunk) CreateWorld()
    {
        var world = new AtmosWorld(new AtmosConfig { GasRegistry = [new GasProperties { Name = "Fuel" }] });
        var simulation = world.CreateSimulation(4, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        simulation.SetVoxelClassification(chunk, 3, new VoxelClassification(VoxelClassification.RoomSolid));
        simulation.SleepChunk(chunk);
        return (world, simulation, chunk);
    }

    private static float Read(AtmosSimulation simulation, AtmosChunkHandle chunk, ChunkField<float> field, int voxel)
    {
        return simulation.TryGetChunkField(chunk, field, out var values) ? values[voxel] : 0f;
    }

    [Test]
    public void IgniteVoxel_WakesTheChunkAndMergesSourcesToTheHottestAndLargest()
    {
        var (world, simulation, chunk) = CreateWorld();
        using var _ = world;

        simulation.IgniteVoxel(chunk, 1, 900f, 0.02f);
        simulation.IgniteVoxel(chunk, 1, 0, 0, 1200f, 0.01f);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.True);
            Assert.That(Read(simulation, chunk, ReactionIgnition.Fields.SourceTemperature, 1), Is.EqualTo(1200f));
            Assert.That(Read(simulation, chunk, ReactionIgnition.Fields.SourceVolume, 1), Is.EqualTo(0.02f));
        });
    }

    [Test]
    public void IgniteVoxel_OnASolidVoxelChangesAndRecordsNothing()
    {
        var (world, simulation, chunk) = CreateWorld();
        using var _ = world;
        world.StartRecording();
        AtmosWorldStateHash before = world.ComputeStateHash();

        simulation.IgniteVoxel(chunk, 3, 900f, 0.01f);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
            Assert.That(world.StopRecording().Operations, Is.Empty);
        });
    }

    [Test]
    public void IgniteVoxel_RejectsInvalidSources()
    {
        var (world, simulation, chunk) = CreateWorld();
        using var _ = world;

        Assert.Multiple(() =>
        {
            Assert.That(() => simulation.IgniteVoxel(chunk, 1, -1f, 0.01f), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => simulation.IgniteVoxel(chunk, 1, 900f, 0f), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => simulation.IgniteVoxel(chunk, 4, 900f, 0.01f), Throws.TypeOf<ArgumentOutOfRangeException>());
            Assert.That(() => simulation.IgniteVoxel(chunk, 0, 1, 0, 900f, 0.01f), Throws.TypeOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void IgniteVoxel_ReplaysToTheRecordedState()
    {
        var (world, simulation, chunk) = CreateWorld();
        using var _ = world;
        var checkpoint = world.CaptureCheckpoint();
        world.StartRecording();

        simulation.IgniteVoxel(chunk, 1, 900f, 0.02f);
        world.Tick();
        simulation.IgniteVoxel(chunk, 2, 1200f, 0.01f);
        AtmosWorldStateHash expected = world.ComputeStateHash();
        var recording = world.StopRecording();

        Assert.That(
            recording.Operations.Select(static op => op.Operation)
                .OfType<AtmosWorldSimulationOperation>()
                .Select(static op => op.Operation.Code),
            Is.EqualTo(new[]
            {
                AtmosOperationCode.WakeChunk, AtmosOperationCode.WriteChunkField, AtmosOperationCode.WriteChunkField,
                AtmosOperationCode.WakeChunk, AtmosOperationCode.WriteChunkField, AtmosOperationCode.WriteChunkField
            }));

        world.ReplayTo(checkpoint, recording);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
    }
}
