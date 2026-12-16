using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.API.Tests;

/// <summary>
///     Classification and box edits made from a delegate solver during a tick. A displacing edit to solid throws,
///     because its deposit writes chunks that a stage can hold open. Every other edit runs.
/// </summary>
[TestFixture]
public sealed class AtmosClassificationTickTests
{
    private const int Size = 4;
    private const string Stage = "tests/classification-tick/probe";
    private static readonly AtmosChunkHandle Left = new(Int3.Zero);
    private static readonly AtmosChunkHandle Right = new(Int3.PosX);

    private static AtmosSimulation CreateSimulation()
    {
        var simulation = new AtmosSimulation(
            new AtmosConfig
            {
                GasRegistry = [new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 20.8f, MolarMass = 0.029f }]
            },
            Size,
            Size,
            1);

        foreach (var handle in new[] { Left, Right })
        {
            simulation.CreateAndRegisterChunk(handle.Position);
            simulation.SetChunkClassification(handle, new VoxelClassification(1));
            for (int index = 0; index < Size * Size; index++)
                simulation.AddGasToVoxel(handle, (ushort)index, 0, 1f + index / 8f, 290f + index);
        }

        foreach (var step in simulation.World.Solvers.Steps.ToArray())
            simulation.World.Solvers.SetEnabled(step.Name, false);

        return simulation;
    }

    // Registers a stage that calls each edit once, on the first tick, and keeps what each one threw.
    private static EditProbe RegisterEdits(AtmosSimulation simulation, params Action[] edits)
    {
        var probe = new EditProbe(new Exception?[edits.Length]);
        simulation.World.Solvers.Register(
            Stage,
            _ =>
            {
                if (probe.Ran)
                    return;

                probe.Ran = true;
                for (int index = 0; index < edits.Length; index++)
                {
                    try
                    {
                        edits[index]();
                    }
                    catch (Exception exception)
                    {
                        probe.Caught[index] = exception;
                    }
                }
            });

        return probe;
    }

    private sealed class EditProbe(Exception?[] caught)
    {
        public Exception?[] Caught { get; } = caught;

        public bool Ran { get; set; }
    }

    [Test]
    public void DeleteEdits_FromADelegateSolver_Run()
    {
        using var simulation = CreateSimulation();
        AtmosCellRef[] cells = [simulation.GetCellRef(Right, 5), simulation.GetCellRef(Right, 6)];

        var probe = RegisterEdits(
            simulation,
            () => simulation.SetVoxelClassification(Left, 5, VoxelClassification.RoomSolid),
            () => simulation.SetVoxelClassification(Left, 6, VoxelClassification.RoomSolid, GasDisplacement.Delete),
            () => simulation.SetVoxelClassification(cells, VoxelClassification.RoomSolid, GasDisplacement.Delete),
            () => simulation.SetVoxelClassification(Left, 9, new VoxelClassification(2), GasDisplacement.Displace),
            () => simulation.EditVoxelBox(new Int3(0, 3, 0), new Int3(7, 3, 0), new AtmosVoxelBoxEdit { TemperatureK = 400f }));

        simulation.World.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(probe.Ran, Is.True);
            Assert.That(probe.Caught, Has.All.Null);
            Assert.That(simulation.GetVoxelSnapshot(Left, 5).RoomId, Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(simulation.GetVoxelSnapshot(Left, 5).Gases.Sum(static gas => gas.Moles), Is.Zero);
            Assert.That(simulation.GetVoxelSnapshot(Left, 6).RoomId, Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(simulation.GetVoxelSnapshot(Right, 5).RoomId, Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(simulation.GetVoxelSnapshot(Right, 6).RoomId, Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(simulation.GetVoxelSnapshot(Left, 9).RoomId, Is.EqualTo(2));
            Assert.That(simulation.GetVoxelSnapshot(Right, 13).Temperature, Is.EqualTo(400f));
        });
    }

    [Test]
    public void DisplacingEditsToSolid_FromADelegateSolver_ThrowAndChangeNothing()
    {
        using var simulation = CreateSimulation();
        using var idle = CreateSimulation();
        AtmosCellRef[] cells = [simulation.GetCellRef(Right, 5), simulation.GetCellRef(Right, 6)];
        var solid = VoxelClassification.RoomSolid;

        var probe = RegisterEdits(
            simulation,
            () => simulation.SetVoxelClassification(Left, 5, solid, GasDisplacement.Displace),
            () => simulation.SetVoxelClassification(Left, 1, 1, 0, solid, GasDisplacement.Displace),
            () => simulation.SetVoxelClassification(cells, solid, GasDisplacement.Displace),
            () => simulation.SetChunkClassification(Left, solid, GasDisplacement.Displace),
            () => simulation.SetChunkBoundaryClassification(Right, solid, GasDisplacement.Displace),
            () => simulation.EditVoxelBox(
                new Int3(1, 1, 0),
                new Int3(5, 2, 0),
                new AtmosVoxelBoxEdit { Classification = solid, Displacement = GasDisplacement.Displace }));

        RegisterEdits(idle);

        simulation.World.StartRecording();
        simulation.World.Tick();
        var recording = simulation.World.StopRecording();
        idle.World.StartRecording();
        idle.World.Tick();
        idle.World.StopRecording();

        var edits = recording.Operations
            .Select(static entry => entry.Operation)
            .OfType<AtmosWorldSimulationOperation>()
            .Select(static entry => entry.Operation)
            .Where(static operation => operation is SetVoxelClassificationOperation
                or SetVoxelSetClassificationOperation
                or SetChunkClassificationOperation
                or SetChunkBoundaryClassificationOperation
                or EditVoxelBoxOperation);

        Assert.Multiple(() =>
        {
            Assert.That(probe.Ran, Is.True);
            Assert.That(probe.Caught, Has.All.InstanceOf<InvalidOperationException>());
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(idle.World.ComputeStateHash()));
            Assert.That(edits, Is.Empty);
        });
    }
}