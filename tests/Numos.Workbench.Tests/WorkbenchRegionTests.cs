using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;
using Numos.SimDrawer;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchRegionTests
{
    private static WorkbenchSession CreateSession(int width = 4, int height = 2, int depth = 1)
    {
        var session = new WorkbenchSession();
        session.CreateProject(
            new WorkbenchProjectOptions("Regions", width, height, depth, false, TickRate: 20),
            config =>
            {
                config.VoxelVolume = 8.31446262f;
                config.GasRegistry.Add(new GasProperties { Name = "Air", MolarHeatCapacityAtConstantVolume = 1f });
            });

        return session;
    }

    [Test]
    public void CreateProject_AppliesEditsMadeByPrepare()
    {
        using var session = CreateSession();

        Assert.Multiple(() =>
        {
            Assert.That(session.World!.Config.GasRegistry.Count, Is.EqualTo(1));
            Assert.That(session.World.Config.VoxelVolume, Is.EqualTo(8.31446262f).Within(1e-6f));
        });
    }

    [Test]
    public void PartialPressureToMoles_FollowsTheIdealGasLaw()
    {
        using var session = CreateSession();

        // n = pV / (RT) with R = 8.31446262 and V = 8.31446262 gives n = p / T.
        Assert.Multiple(() =>
        {
            Assert.That(session.PartialPressureToMoles(6000f, 300f), Is.EqualTo(20f).Within(1e-3f));
            Assert.That(session.PartialPressureToMoles(0f, 300f), Is.Zero);
            Assert.Throws<ArgumentOutOfRangeException>(() => session.PartialPressureToMoles(-1f, 300f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.PartialPressureToMoles(1f, 0f));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.PartialPressureToMoles(float.NaN, 300f));
        });
    }

    [Test]
    public void EditRegion_CreatesChunksAndEditsNegativeGlobalCoordinates()
    {
        using var session = CreateSession();

        var result = session.EditRegion(
            new VoxelBox(new Int3(-3, -1, 0), new Int3(4, 2, 0)),
            new RegionEdit(true, 1, false, 300f, [new RegionGas(0, 2f)]));

        float[] moles = session.ReadBox(
            new VoxelBox(new Int3(-4, -2, 0), new Int3(5, 3, 0)),
            ["totalMoles"])[0];

        // The box is 8 x 4 x 1. Chunks are 4 x 2 x 1, so the box spans 3 x 3 chunks.
        Assert.Multiple(() =>
        {
            Assert.That(result.VoxelsEdited, Is.EqualTo(32));
            Assert.That(result.ChunksCreated, Is.EqualTo(9));
            Assert.That(result.ChunksTouched, Is.EqualTo(9));
            Assert.That(session.ActiveSimulation!.ChunkCount, Is.EqualTo(9));
            Assert.That(moles.Count(static value => value == 2f), Is.EqualTo(32));
            Assert.That(moles.Sum(static value => float.IsNaN(value) ? 0 : value), Is.EqualTo(64f).Within(1e-3f));
        });
    }

    [Test]
    public void EditRegion_WithoutCreateChunks_SkipsVoxelsOutsideChunks()
    {
        using var session = CreateSession();
        session.AddChunk(new Int3(0, 0, 0), 1);

        var result = session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(7, 1, 0)),
            new RegionEdit(Classification: 1));

        Assert.Multiple(() =>
        {
            Assert.That(result.VoxelsEdited, Is.EqualTo(8));
            Assert.That(result.VoxelsSkipped, Is.EqualTo(8));
            Assert.That(result.ChunksCreated, Is.Zero);
        });
    }

    [Test]
    public void EditRegion_ClipsOccupiedPressureAndVelocityToTheBox()
    {
        using var session = CreateSession(width: 8);
        var near = new Int3(-1, 0, 0);
        var far = new Int3((1 << 29) - 1, 0, 0);
        session.AddChunk(near, 1);
        var farHandle = session.AddChunk(far, 1);
        var simulation = session.ActiveSimulation!;
        float halfVolume = simulation.Config.VoxelVolume / 2f;
        session.SetVoxelGasVolume(session.GetCell(near, 7, 0, 0), halfVolume, GasVolumeMode.Delete);
        session.SetVoxelGasVolume(session.GetCell(far, 7, 0, 0), halfVolume, GasVolumeMode.Delete);
        var farMixture = simulation.GetVoxelGasMixture(farHandle, 7);
        farMixture.AddGas(0, 25f, 300f);
        var box = new VoxelBox(new Int3(-1, 0, 0), Int3.Zero);

        var result = session.EditRegion(
            box, new RegionEdit(Gases: [new RegionGas(0, PartialPressurePa: 3000f)], GasTemperatureK: 300f,
                Velocity: Vector3.UnitX));
        float[][] fields = session.ReadBox(box, ["moles:0", "pressure", "velocityX"]);
        var velocity = session.Fields.Resolve("velocityX");
        Assert.That(simulation.TryGetChunkSnapshot(farHandle, default, velocity.Required, out var snapshot), Is.True);

        Assert.Multiple(() =>
        {
            Assert.That(result.ChunksTouched, Is.EqualTo(1));
            Assert.That(result.VoxelsSkipped, Is.EqualTo(1));
            Assert.That(result.VelocityVoxels, Is.EqualTo(1));
            Assert.That(fields[0][0], Is.EqualTo(5f).Within(1e-3f));
            Assert.That(fields[1][0], Is.EqualTo(3000f).Within(1e-2f));
            Assert.That(fields[2][0], Is.EqualTo(1f).Within(1e-6f));
            Assert.That(fields[0][1], Is.NaN);
            Assert.That(farMixture.GetMoles(0), Is.EqualTo(25f));
            Assert.That(velocity.Sample(in snapshot, 7), Is.Zero);
        });
    }

    [Test]
    public void RegionEditAndRead_IncludeMaximumCoordinateWithUnitChunks()
    {
        using var session = CreateSession(1, 1, 1);
        var point = new Int3(int.MaxValue, int.MaxValue, int.MaxValue);
        var box = new VoxelBox(point, point);
        session.Fields.Register(new WorkbenchField("edgeTemperature", "K", "temperature",
            static (in input, values) => values[0] = float.IsNaN(input.Source[14]) ? input.Source[13] : -1f));

        var result = session.EditRegion(box, new RegionEdit(CreateChunks: true, TemperatureK: 312f));
        float[][] read = session.ReadBox(box, ["temperature", "edgeTemperature"]);
        float[] sampled = session.SampleVoxels([point], ["edgeTemperature"]);

        Assert.Multiple(() =>
        {
            Assert.That(result.ChunksCreated, Is.EqualTo(1));
            Assert.That(result.VoxelsEdited, Is.EqualTo(1));
            Assert.That(read[0], Is.EqualTo(new[] { 312f }));
            Assert.That(read[1], Is.EqualTo(new[] { 312f }));
            Assert.That(sampled, Is.EqualTo(new[] { 312f }));
        });
    }

    [TestCase(int.MinValue)]
    [TestCase(int.MaxValue)]
    public void Slice_IncludesTheLastRepresentableChunk(int coordinate)
    {
        using var session = CreateSession(1, 1, 1);
        session.AddChunk(new Int3(coordinate, 0, 0), 1);
        var handle = session.AddChunk(new Int3(coordinate, 1, 0), 1);
        session.ActiveSimulation!.AddGasToVoxel(handle, 0, 0, 2f, 300f);

        var image = session.RenderSlice(SliceAxis.X, coordinate, "schlieren");
        Assert.That(image.Height, Is.EqualTo(2));
        Assert.That(image.Rgba[0], Is.Zero);
    }

    [TestCase(SliceAxis.X, (1 << 29) + 16)]
    [TestCase(SliceAxis.Y, -(1 << 29) - 16)]
    [TestCase(SliceAxis.Z, (1 << 29) + 16)]
    public void Slice_OnlyRequiresRepresentableBoundsInItsPlane(SliceAxis axis, int remote)
    {
        using var session = CreateSession(8, 8, 8);
        session.AddChunk(Int3.Zero, 1);
        var box = session.GetSliceBox(axis, 0);
        var image = session.RenderSlice(axis, 0, "pressure");
        var position = axis switch
        {
            SliceAxis.X => new Int3(remote, 0, 0),
            SliceAxis.Y => new Int3(0, remote, 0),
            _ => new Int3(0, 0, remote)
        };
        session.AddChunk(position, 1);

        Assert.That(session.GetSliceBox(axis, 0), Is.EqualTo(box));
        Assert.That(session.RenderSlice(axis, 0, "pressure").Rgba, Is.EqualTo(image.Rgba));
        Assert.Throws<OverflowException>(() => session.GetChunkBounds());
        var other = axis == SliceAxis.X ? SliceAxis.Y : SliceAxis.X;
        Assert.Throws<OverflowException>(() => session.GetSliceBox(other, 0));
    }

    [Test]
    public void GlobalBounds_DoNotWrapDistantChunksOntoTheOrigin()
    {
        using var session = CreateSession(8, 1, 1);
        session.AddChunk(new Int3(1 << 29, 0, 0), 1);
        Assert.Throws<OverflowException>(() => session.GetChunkBounds());
        var row = new VoxelBox(new Int3(int.MinValue, 0, 0), new Int3(int.MaxValue, 0, 0));
        Assert.That(row.VoxelCount, Is.EqualTo(1L << 32));
        Assert.Throws<OverflowException>(() => _ = row.Size);
    }

    [TestCase(int.MinValue, int.MaxValue, 0)]
    [TestCase(int.MinValue, int.MaxValue, int.MaxValue)]
    [TestCase(0, 1_000_000, 0)]
    public void EditRegion_RejectsOversizeCreationBeforeCreatingChunks(int minX, int maxX, int maxOther)
    {
        using var session = CreateSession(1, 1, 1);
        var box = new VoxelBox(new Int3(minX, -maxOther, -maxOther), new Int3(maxX, maxOther, maxOther));

        Assert.Throws<InvalidOperationException>(() => session.EditRegion(box, new RegionEdit(CreateChunks: true)));
        Assert.That(session.ActiveSimulation!.ChunkCount, Is.Zero);
    }

    [Test]
    public void ReadBox_RejectsExtentsThatOverflowTheVoxelCount()
    {
        using var session = CreateSession(1, 1, 1);
        var box = new VoxelBox(new Int3(int.MinValue, int.MinValue, 0), new Int3(int.MaxValue, int.MaxValue, 0));

        Assert.Throws<OverflowException>(() => _ = box.VoxelCount);
        Assert.Throws<ArgumentException>(() => session.ReadBox(box, ["temperature"]));
    }

    [Test]
    public void EditRegion_WritesOneSummaryLogLine()
    {
        using var session = CreateSession();
        int before = session.Log.Snapshot().Length;

        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)),
            new RegionEdit(true, 1, false, 300f, [new RegionGas(0, 1f)]));

        WorkbenchLogEntry[] added = session.Log.Snapshot().Skip(before).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(added, Has.Length.EqualTo(1));
            Assert.That(added[0].Message, Does.Contain("8 voxels"));
        });
    }

    [Test]
    public void EditRegion_ReportsAppliedAndSkippedVoxelsPerOperation()
    {
        using var session = CreateSession();
        session.SetSimulationName(session.ActiveSimulationId!.Value, "Chamber A");
        session.AddChunk(Int3.Zero, 1);
        session.SetVoxelClassification(session.GetCell(Int3.Zero, 0, 0, 0), VoxelClassification.RoomSolid);
        session.SetVoxelClassification(session.GetCell(Int3.Zero, 1, 0, 0), VoxelClassification.RoomVoid);

        session.EditRegion(
            new VoxelBox(Int3.Zero, new Int3(4, 0, 0)),
            new RegionEdit(Permeability: 0.1f, TemperatureK: 300f, Gases: [new RegionGas(0, 0f)], Velocity: Vector3.UnitX));
        string message = session.Log.Snapshot()[^1].Message;

        Assert.Multiple(() =>
        {
            Assert.That(message, Does.Contain("Region (0, 0, 0) to (4, 0, 0) in 'Chamber A'"));
            Assert.That(message, Does.Contain("Permeability (0.1) applied to 2 voxels. Skipped 2 voxels (solid or void)."));
            Assert.That(message, Does.Contain("Set temperature to 300 K for 4 voxels."));
            Assert.That(message, Does.Contain("Gas injection skipped for 4 voxels. All gas amounts were zero."));
            Assert.That(message, Does.Contain("Velocity skipped for 4 voxels."));
            Assert.That(message, Does.Contain("Skipped 1 voxel outside chunks."));
        });
    }

    [Test]
    public void EditRegion_RecordsOneBoxOperationAndTheMomentumOfEachChunk()
    {
        using var session = CreateSession();
        session.AddChunk(new Int3(0, 0, 0), 1);
        session.AddChunk(new Int3(1, 0, 0), 1);
        int before = session.Timeline!.Operations.Count;

        var result = session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(7, 1, 0)),
            new RegionEdit(false, 1, true, 300f, [new RegionGas(0, 1f)], null, new Vector3(2f, 0f, 0f)));

        AtmosWorldRecordedOperation[] added = session.Timeline.Operations.Skip(before).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result.VoxelsEdited, Is.EqualTo(16));
            Assert.That(result.VelocityVoxels, Is.EqualTo(16));
            Assert.That(added[0].Operation, Is.InstanceOf<AtmosWorldSimulationOperation>());
            Assert.That(
                ((AtmosWorldSimulationOperation)added[0].Operation).Operation,
                Is.InstanceOf<EditVoxelBoxOperation>());

            // Each chunk gets a wake and one write per momentum axis.
            Assert.That(
                added.Skip(1).Select(static op => ((AtmosWorldSimulationOperation)op.Operation).Operation.Code),
                Is.EqualTo(
                    Enumerable.Repeat(
                        new[]
                        {
                            AtmosOperationCode.WakeChunk, AtmosOperationCode.WriteChunkField,
                            AtmosOperationCode.WriteChunkField, AtmosOperationCode.WriteChunkField
                        },
                        2).SelectMany(static codes => codes)));
        });
    }

    [Test]
    public void EditRegion_PartialClassificationKeepsOtherVoxels()
    {
        using var session = CreateSession();
        session.EditRegion(new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)), new RegionEdit(true, 1));
        session.EditRegion(new VoxelBox(new Int3(1, 0, 0), new Int3(2, 0, 0)), new RegionEdit(Classification: -2));

        float[] classes = session.ReadBox(new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)), ["classification"])[0];

        Assert.That(classes, Is.EqualTo(new float[] { 1, -2, -2, 1, 1, 1, 1, 1 }));
    }

    [Test]
    public void EditRegion_RejectsInvalidInput()
    {
        using var session = CreateSession();
        var box = new VoxelBox(new Int3(0, 0, 0), new Int3(1, 1, 0));

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                session.EditRegion(new VoxelBox(new Int3(1, 0, 0), new Int3(0, 0, 0)), new RegionEdit()));

            Assert.Throws<ArgumentException>(() =>
                session.EditRegion(box, new RegionEdit(true, Gases: [new RegionGas(0, 1f, 1f)])));

            Assert.Throws<ArgumentException>(() =>
                session.EditRegion(box, new RegionEdit(true, Gases: [new RegionGas(5, 1f)])));

            Assert.Throws<ArgumentOutOfRangeException>(() =>
                session.EditRegion(box, new RegionEdit(true, Gases: [new RegionGas(0, null, 100f)], GasTemperatureK: 0f)));
        });
    }

    [Test]
    public void EditRegion_IsBlockedWhileInspectingHistory()
    {
        using var session = CreateSession();
        session.EditRegion(new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)), new RegionEdit(true, 1));
        session.Tick(3);
        session.SeekTick(1);

        Assert.Throws<InvalidOperationException>(() =>
            session.EditRegion(new VoxelBox(new Int3(0, 0, 0), new Int3(1, 1, 0)), new RegionEdit(Classification: 1)));
    }

    [Test]
    public void ReadBox_ReturnsCOrderZYXAndNaNForMissingChunks()
    {
        using var session = CreateSession(2, 2, 2);
        session.AddChunk(new Int3(0, 0, 0), 1);
        for (int z = 0; z < 2; z++)
        for (int y = 0; y < 2; y++)
        for (int x = 0; x < 2; x++)
        {
            session.SetVoxelTemperature(session.GetCell(new Int3(0, 0, 0), x, y, z), 100f + x + 10f * y + 100f * z);
        }

        float[] values = session.ReadBox(new VoxelBox(new Int3(0, 0, 0), new Int3(2, 1, 1)), ["temperature"])[0];

        // Shape (z, y, x) = (2, 2, 3). Column x = 2 lies outside the only chunk.
        Assert.That(
            values.Select(static value => float.IsNaN(value) ? -1f : value).ToArray(),
            Is.EqualTo(new float[] { 100, 101, -1, 110, 111, -1, 200, 201, -1, 210, 211, -1 }));
    }

    [Test]
    public void SampleVoxels_ReadsGasFieldsAndTreatsSolidAsNaN()
    {
        using var session = CreateSession();
        session.EditRegion(
            new VoxelBox(new Int3(0, 0, 0), new Int3(3, 1, 0)),
            new RegionEdit(true, 1, false, 300f, [new RegionGas(0, null, 3000f)], 300f));

        session.SetVoxelClassification(session.GetCell(new Int3(0, 0, 0), 3, 1, 0), -2);
        float[] values = session.SampleVoxels(
            [new Int3(0, 0, 0), new Int3(3, 1, 0), new Int3(40, 0, 0)],
            ["pressure", "moles:0", "classification"]);

        Assert.Multiple(() =>
        {
            Assert.That(values[0], Is.EqualTo(3000f).Within(1f));
            Assert.That(values[1], Is.EqualTo(10f).Within(1e-3f));
            Assert.That(values[2], Is.EqualTo(1f));
            Assert.That(float.IsNaN(values[3]), Is.True);
            Assert.That(values[5], Is.EqualTo(-2f));
            Assert.That(float.IsNaN(values[6]), Is.True);
            Assert.That(float.IsNaN(values[8]), Is.True);
        });
    }

    [Test]
    public void FieldRegistry_AcceptsCustomFieldsAndUnknownNamesThrow()
    {
        using var session = CreateSession();
        session.Fields.Register(
            new WorkbenchField(
                "answer",
                "",
                AtmosChunkSnapshotFields.None,
                static (in snapshot, index) => 42f));

        session.AddChunk(new Int3(0, 0, 0), 1);
        float[] values = session.SampleVoxels([new Int3(0, 0, 0)], ["ANSWER"]);

        Assert.Multiple(() =>
        {
            Assert.That(values[0], Is.EqualTo(42f));
            Assert.Throws<KeyNotFoundException>(() => session.SampleVoxels([new Int3(0, 0, 0)], ["notAField"]));
            Assert.That(session.Fields.TryResolve("moles:x", out _), Is.False);
        });
    }

    [Test]
    public void ResetSolvers_RestoresTheDefaultLayoutWhileTheWorldRecords()
    {
        using var session = CreateSession();
        session.SetSolverEnabled("boundary-flow", false);

        bool full = session.ResetSolvers().Applied;

        Assert.Multiple(() =>
        {
            Assert.That(full, Is.True);
            Assert.That(session.GetSolverSteps().All(static step => step.IsEnabled), Is.True);
        });
    }

    /// <summary>
    ///     The reset sent entries without an interval, and such an entry keeps the interval of a stage that the world
    ///     holds. Thus a changed interval stayed after the reset. At 20 Hz the thermal stages run at an interval of
    ///     2 ticks.
    /// </summary>
    [Test]
    public void ResetSolvers_PutsAChangedIntervalBackOnItsDefaultWhileTheWorldRecords()
    {
        using var session = CreateSession();
        session.SetSolverInterval("thermodynamics", 8);
        Assert.That(session.World!.IsRecording, Is.True);

        bool full = session.ResetSolvers().Applied;

        Assert.Multiple(() =>
        {
            Assert.That(full, Is.True);
            Assert.That(session.GetSolverSteps().Single(static step => step.Name == "thermodynamics").Interval, Is.EqualTo(2));
            Assert.That(session.World.Solvers.GetDefaultInterval("thermodynamics"), Is.EqualTo(2));
        });
    }
}
