using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class PermeabilityApiTests
{
    private static AtmosSimulation CreateSimulation()
    {
        return new AtmosSimulation(
            new AtmosConfig { GasRegistry = [new GasProperties { Name = "A", MolarMass = 0.029f }] }.WithTransport(0, 0.02f),
            4,
            4,
            1);
    }

    private static AtmosOperation[] Unwrap(AtmosWorldRecording recording)
    {
        return recording.Operations
            .Select(static entry => ((AtmosWorldSimulationOperation)entry.Operation).Operation)
            .ToArray();
    }

    [Test]
    public void SetVoxelPermeability_RecordsEveryCall()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.World.StartRecording();

        simulation.SetVoxelPermeability(chunk, 5, 0.4f);
        simulation.SetVoxelPermeability(chunk, 1, 1, 0, 0.4f);

        AtmosOperation[] operations = Unwrap(simulation.World.StopRecording());
        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetPermeability(chunk, 5), Is.EqualTo(0.4f));
            Assert.That(simulation.GetVoxelSnapshot(chunk, 5).Permeability, Is.EqualTo(0.4f));
            Assert.That(
                operations,
                Is.EqualTo(
                    new[]
                    {
                        new SetVoxelPermeabilityOperation(default, 5, 0.4f),
                        new SetVoxelPermeabilityOperation(default, 5, 0.4f)
                    }));
        });
    }

    [Test]
    public void SetVoxelPermeability_RejectsNonAirVoxelsAndInvalidValuesWithoutRecording()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);
        var before = simulation.World.ComputeStateHash();
        simulation.World.StartRecording();

        Assert.Multiple(() =>
        {
            Assert.Throws<InvalidOperationException>(() => simulation.SetVoxelPermeability(chunk, 0, 0.5f));
            Assert.Throws<InvalidOperationException>(() => simulation.SetVoxelPermeability(chunk, 1, 0.5f));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelPermeability(chunk, 2, 0f));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelPermeability(chunk, 2, float.NaN));
            Assert.Throws<ArgumentOutOfRangeException>(() => simulation.SetVoxelPermeability(chunk, 2, 1.25f));
            Assert.Throws<ArgumentException>(() => simulation.EditVoxelBox(
                Int3.Zero,
                Int3.Zero,
                new AtmosVoxelBoxEdit { Permeability = float.Epsilon }));
        });

        var recording = simulation.World.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(recording.Operations, Is.Empty);
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void EditVoxelBox_CountsAVoxelThatBothFacePartsSkipOnce()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetVoxelClassification(chunk, 0, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(chunk, 1, VoxelClassification.RoomVoid);

        var result = simulation.EditVoxelBox(
            new Int3(0, 0, 0),
            new Int3(3, 0, 0),
            new AtmosVoxelBoxEdit { BlockedFaces = VoxelFaces.NegY, Permeability = 0.5f });

        Assert.Multiple(() =>
        {
            Assert.That(result.SolidOrVoidVoxelsSkipped, Is.EqualTo(2));
            Assert.That(simulation.GetPermeability(chunk, 0), Is.EqualTo(VoxelPermeability.Open));
            Assert.That(simulation.GetPermeability(chunk, 2), Is.EqualTo(0.5f));
            Assert.That(simulation.GetBlockedFaces(chunk, 3), Is.EqualTo(VoxelFaces.NegY));
        });
    }

    [Test]
    public void GetFaceFactor_CrossesChunkEdges_AndIsZeroAtAnUnregisteredChunk()
    {
        using var simulation = CreateSimulation();
        var left = simulation.CreateAndRegisterChunk(Int3.Zero);
        var right = simulation.CreateAndRegisterChunk(Int3.PosX);
        simulation.SetVoxelPermeability(left, 3, 1, 0, 0.5f);
        simulation.SetVoxelPermeability(right, 0, 1, 0, 0.2f);
        simulation.SetVoxelBlockedFaces(right, 0, 2, 0, VoxelFaces.NegX);
        float expected = VoxelPermeability.FaceFactor(0.5f, 0.2f);

        Assert.Multiple(() =>
        {
            // (3, 1, 0) is index 7 in the left chunk, and (0, 1, 0) is index 4 in the right one.
            Assert.That(simulation.GetFaceFactor(left, 7, VoxelFaces.PosX), Is.EqualTo(expected));
            Assert.That(simulation.GetFaceFactor(right, 4, VoxelFaces.NegX), Is.EqualTo(expected));
            Assert.That(simulation.GetFaceFactor(left, 11, VoxelFaces.PosX), Is.Zero);
            Assert.That(simulation.GetFaceFactor(left, 7, VoxelFaces.NegX), Is.EqualTo(VoxelPermeability.FaceFactor(1f, 0.5f)));
            // Nothing is registered at -X, +Y or -Z of the left chunk.
            Assert.That(simulation.GetFaceFactor(left, 4, VoxelFaces.NegX), Is.Zero);
            Assert.That(simulation.GetFaceFactor(left, 15, VoxelFaces.PosY), Is.Zero);
            Assert.That(simulation.GetFaceFactor(left, 5, VoxelFaces.NegZ), Is.Zero);
            Assert.Throws<ArgumentException>(() => simulation.GetFaceFactor(left, 5, VoxelFaces.None));
            Assert.Throws<ArgumentException>(() => simulation.GetFaceFactor(left, 5, VoxelFaces.All));
        });
    }

    [Test]
    public void SolverChunk_ExposesTheFaceDataAndTheFaceRule()
    {
        using var simulation = CreateSimulation();
        var world = simulation.World;
        var left = simulation.CreateAndRegisterChunk(Int3.Zero);
        var right = simulation.CreateAndRegisterChunk(Int3.PosX);
        var openRight = simulation.CreateAndRegisterChunk(new Int3(1, 1, 0));
        simulation.SetVoxelPermeability(left, 3, 1, 0, 0.5f);
        simulation.SetVoxelBlockedFaces(left, 1, 1, 0, VoxelFaces.PosX);
        simulation.SetVoxelPermeability(right, 0, 1, 0, 0.2f);

        bool leftRestricted = false, openRestricted = true;
        float blocked = -1f, interior = -1f, crossChunk = -1f, storedPermeability = -1f;
        var storedMask = VoxelFaces.None;
        bool edgeThrew = false;
        world.Solvers.Register(
            "tests/permeability/face-rule",
            context =>
            {
                var chunks = context.Chunks(context.Simulations[0]);
                Assert.That(chunks.TryGet(left, out var leftView), Is.True);
                Assert.That(chunks.TryGet(right, out var rightView), Is.True);
                Assert.That(chunks.TryGet(openRight, out var openView), Is.True);
                leftRestricted = leftView.HasRestrictedFaces;
                openRestricted = openView.HasRestrictedFaces;
                storedMask = leftView.BlockedFaces[5];
                storedPermeability = leftView.Permeability[7];
                blocked = leftView.GetFaceFactor(5, 1);
                interior = leftView.GetFaceFactor(7, 0);
                crossChunk = leftView.GetFaceFactor(7, 1, rightView, 4);
                try
                {
                    leftView.GetFaceFactor(7, 1);
                }
                catch (ArgumentOutOfRangeException)
                {
                    edgeThrew = true;
                }
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(leftRestricted, Is.True);
            Assert.That(openRestricted, Is.False);
            Assert.That(storedMask, Is.EqualTo(VoxelFaces.PosX));
            Assert.That(storedPermeability, Is.EqualTo(0.5f));
            Assert.That(blocked, Is.Zero);
            Assert.That(interior, Is.EqualTo(VoxelPermeability.FaceFactor(1f, 0.5f)));
            Assert.That(crossChunk, Is.EqualTo(VoxelPermeability.FaceFactor(0.5f, 0.2f)));
            Assert.That(crossChunk, Is.EqualTo(simulation.GetFaceFactor(left, 7, VoxelFaces.PosX)));
            Assert.That(edgeThrew, Is.True);
        });
    }

    [Test]
    public void FaceEdits_ReplayToTheLiveState()
    {
        using var simulation = CreateSimulation();
        var world = simulation.World;
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.AddGasToVoxel(chunk, 0, 0, 2f, 300f);
        var initial = world.CaptureCheckpoint();
        world.StartRecording();

        simulation.SetVoxelPermeability(chunk, 1, 0, 0, 0.3f);
        world.Tick();
        simulation.EditVoxelBox(
            new Int3(0, 1, 0),
            new Int3(3, 1, 0),
            new AtmosVoxelBoxEdit { Classification = new VoxelClassification(2), Permeability = 0.7f });

        simulation.SetVoxelClassification(chunk, 2, 1, 0, VoxelClassification.RoomSolid);
        world.Tick();

        var head = world.CaptureCheckpoint();
        var recording = world.StopRecording();
        var liveHash = world.ComputeStateHash();

        world.ReplayTo(initial, recording.Operations, head.Position);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(liveHash));
            Assert.That(simulation.GetPermeability(chunk, 1), Is.EqualTo(0.3f));
            Assert.That(simulation.GetPermeability(chunk, 4), Is.EqualTo(0.7f));
            Assert.That(simulation.GetPermeability(chunk, 6), Is.EqualTo(VoxelPermeability.Open));
        });
    }
}