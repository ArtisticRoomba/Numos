using Numos.API;
using Numos.Collections;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;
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
        return simulation.TryGetChunkField(chunk, field, out ReadOnlyFlatArray<float> values) ? values[voxel] : 0f;
    }

    /// <summary>
    ///     A fully ignited voxel seeds a flame kernel in its +X neighbour across an open face and across a face at half
    ///     permeability. A blocked face stops the flame, whichever voxel stores the mask, in one chunk and across a
    ///     chunk edge.
    /// </summary>
    [Test]
    public void TransferIgnition_DoesNotCrossABlockedFace(
        [Values(false, true)] bool acrossChunks, [Values("open", "partial", "donor", "receiver")] string face)
    {
        using var world = new AtmosWorld(new AtmosConfig { GasRegistry = [new GasProperties { Name = "Fuel" }] });
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, false);

        var simulation = world.CreateSimulation(acrossChunks ? 1 : 2, 1, 1);
        var donor = simulation.CreateAndRegisterChunk(default);
        var receiver = acrossChunks ? simulation.CreateAndRegisterChunk(new Int3(1, 0, 0)) : donor;
        ushort donorVoxel = 0;
        ushort receiverVoxel = acrossChunks ? (ushort)0 : (ushort)1;
        simulation.SetChunkClassification(donor, new VoxelClassification(0));
        simulation.SetChunkClassification(receiver, new VoxelClassification(0));
        simulation.SetChunkData(donor, ReactionIgnition.Fields.Percent, donorVoxel, 1f);
        simulation.SetChunkData(donor, ReactionIgnition.Fields.IgnitedVolumeTemperature, donorVoxel, 1500f);
        if (face == "partial")
            simulation.SetVoxelPermeability(receiver, receiverVoxel, 0.5f);
        else if (face == "donor")
            simulation.SetVoxelBlockedFaces(donor, donorVoxel, VoxelFaces.PosX);
        else if (face == "receiver")
            simulation.SetVoxelBlockedFaces(receiver, receiverVoxel, VoxelFaces.NegX);

        simulation.WakeChunk(receiver);
        world.Solvers.Register(
            "tests/transfer-ignition",
            context =>
            {
                var chunks = context.Chunks(simulation);
                int index = 0;
                while (chunks[index].Position != receiver.Position)
                    index++;

                ReactionSolver.TransferIgnition(chunks, index, ReactionTables.Create(context.Config));
            });

        world.Tick();

        float seed = new GasReactionConfig().TransferSeedFraction;
        float expected = face is "open" or "partial" ? seed : 0f;
        Assert.That(Read(simulation, receiver, ReactionIgnition.Fields.Percent, receiverVoxel), Is.EqualTo(expected));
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
        var before = world.ComputeStateHash();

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
        var expected = world.ComputeStateHash();
        var recording = world.StopRecording();

        Assert.That(
            recording.Operations.Select(static op => op.Operation)
                .OfType<AtmosWorldSimulationOperation>()
                .Select(static op => op.Operation.Code),
            Is.EqualTo(
                new[]
                {
                    AtmosOperationCode.WakeChunk, AtmosOperationCode.WriteChunkField, AtmosOperationCode.WriteChunkField,
                    AtmosOperationCode.WakeChunk, AtmosOperationCode.WriteChunkField, AtmosOperationCode.WriteChunkField
                }));

        world.ReplayTo(checkpoint, recording);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(expected));
    }
}