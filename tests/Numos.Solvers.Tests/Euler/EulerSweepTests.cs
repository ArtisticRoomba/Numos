using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

public class EulerSweepTests
{
    private const float Temperature = 293f;
    private const float AirMolarHeatCapacity = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;

    [Test]
    public void AirPlanes_FollowClassificationEditsInAReusedWorkspace()
    {
        using var world = new EulerTestWorld(new AtmosConfig(), new Int3(3, 3, 2));
        var chunk = world.AddChunk(default);
        var workspace = new EulerChunkWorkspace();

        void Check(bool[] xy, bool[] xz)
        {
            world.Run(context =>
            {
                workspace.Bind(EulerTestWorld.Chunk(context, default), context.TickConfig);
                if (!workspace.HasGeometryForBinding())
                    workspace.BuildGeometry();

                Assert.That(workspace.XYPlaneHasAir.Take(2), Is.EqualTo(xy));
                Assert.That(workspace.XZPlaneHasAir.Take(3), Is.EqualTo(xz));
            });
        }

        Check([true, true], [true, true, true]);
        world.Simulation.SetChunkClassification(chunk, VoxelClassification.RoomSolid);
        world.Simulation.SetVoxelClassification(chunk, 2, 2, 0, new VoxelClassification(1));
        world.Simulation.SetVoxelClassification(chunk, 0, 1, 1, VoxelClassification.RoomVoid);
        Check([true, false], [false, false, true]);
        world.Simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        Check([true, true], [true, true, true]);
    }

    [Test]
    public void Sweep_ClearsSkippedSlotsAcrossAxesAndVentsIntoTheVoid()
    {
        using var world = new EulerTestWorld(SimTestHelpers.CreateEulerConfig(), new Int3(1, 2, 2));
        var chunk = world.AddChunk(default, VoxelClassification.RoomSolid);
        world.Simulation.SetVoxelClassification(chunk, 0, 1, 0, new VoxelClassification(1));
        world.Simulation.SetVoxelClassification(chunk, 0, 1, 1, VoxelClassification.RoomVoid);
        world.Host(chunk).InjectGas(1, 0, 10f, Temperature);

        world.Run(context =>
        {
            var workspace = new EulerChunkWorkspace();
            workspace.Bind(EulerTestWorld.Chunk(context, default), context.TickConfig);
            workspace.BuildGeometry();
            workspace.Gather(context.TickConfig);

            // The air cell is in pencil 0 for X and Y and pencil 1 for Z. Only its +Z face vents.
            foreach (int axis in new[] { 0, 2, 1 })
            {
                int skipped = axis == 2 ? 0 : 1;
                workspace.PencilCounters[skipped] = new EulerSweepCounters
                {
                    ClampedVelocity = 1, NegativeMoles = 2, NonFiniteCells = 3
                };
                workspace.PencilSignalSpeed[skipped] = float.NaN;
                EulerSweep.RunPencils(workspace, axis, 0, 2, 2e-5f, 1f, context.TickConfig);
                Assert.That(workspace.PencilCounters[skipped], Is.EqualTo(default(EulerSweepCounters)));
                Assert.That(BitConverter.SingleToInt32Bits(workspace.PencilSignalSpeed[skipped]), Is.Zero);
                Assert.That(workspace.PencilSignalSpeed[1 - skipped], Is.Positive);
                Assert.That(workspace.Write.Species[0]![1], axis == 2 ? Is.LessThan(10f) : Is.EqualTo(10f));
            }
        });
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void Sweep_VacuumAirPlaneReceivesGasFromTheNextChunk(int axis)
    {
        using var world = new EulerTestWorld(SimTestHelpers.CreateEulerConfig(), new Int3(1, 1, 1));
        world.AddChunk(default);
        int direction = 2 * axis + 1;
        Int3 position = FaceDirections.Offsets[direction];
        world.Host(world.AddChunk(position)).InjectGas(0, 0, 10f, Temperature);

        world.Run(context =>
        {
            var empty = new EulerChunkWorkspace();
            var full = new EulerChunkWorkspace();
            empty.Bind(EulerTestWorld.Chunk(context, default), context.TickConfig);
            full.Bind(EulerTestWorld.Chunk(context, position), context.TickConfig);
            empty.NeighborChunks[direction] = full.Chunk;
            empty.NeighborWorkspaces[direction] = full;
            empty.BuildGeometry();
            full.BuildGeometry();
            empty.AddGasesOf(full, direction, context.TickConfig);
            empty.Gather(context.TickConfig);
            full.Gather(context.TickConfig);

            EulerSweep.RunPencils(empty, axis, 0, 1, 2e-5f, 1f, context.TickConfig);
            Assert.That(empty.Write.Species[0]![0], Is.Positive);
        });
    }

    [Test]
    public void Sweep_WritesANonFiniteSpeciesEntryAsZeroAndCountsTheCell()
    {
        var config = new AtmosConfig
        {
            VoxelVolume = 1f,
            GasRegistry =
            [
                new GasProperties
                {
                    Name = "Air",
                    MolarMass = 0.02897f,
                    MolarHeatCapacityAtConstantVolume = AirMolarHeatCapacity
                }
            ]
        };

        using var world = new EulerTestWorld(config, new Int3(3, 1, 1));
        var chunk = world.Host(world.AddChunk(default));
        float moles = AtmosPhysicalConstants.StandardAtmosphericPressure /
                      (AtmosPhysicalConstants.MolarGasConstant * Temperature);

        for (ushort x = 0; x < 3; x++)
            chunk.InjectGas(x, 0, moles, Temperature);

        var workspace = new EulerChunkWorkspace();
        world.Run(context =>
        {
            var tickConfig = context.TickConfig;
            var bound = EulerTestWorld.Chunk(context, default);
            workspace.Bind(bound, tickConfig);
            workspace.BuildGeometry();
            workspace.Gather(tickConfig);
            // The gather already derived the cell from a finite row, so the NaN enters only through the species update.
            workspace.Read.Species[0]![1] = float.NaN;

            EulerSweep.RunPencils(workspace, 0, 0, 1, 1e-3f, 1f, tickConfig);
        });

        float[] written = workspace.Write.Species[0]!;
        TestContext.Out.WriteLine(
            $"written: {string.Join(", ", written.Take(3))}; non-finite cells: {workspace.PencilCounters[0].NonFiniteCells}");

        Assert.Multiple(() =>
        {
            Assert.That(written[1], Is.Zero);
            Assert.That(written.Take(3).All(float.IsFinite), Is.True, "no non-finite species reaches the write buffer");
            Assert.That(workspace.PencilCounters[0].NonFiniteCells, Is.GreaterThanOrEqualTo(1));
            Assert.That(double.IsFinite(workspace.Write.HeatCapacity[1]), Is.True);
        });
    }
}