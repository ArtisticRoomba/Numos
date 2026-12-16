using Numos.API.Dangerous;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;
using Numos.Serialization;
using Numos.Solvers.Transport;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosVoxelBoxEditTests
{
    private static readonly Int3 Dimensions = new(4, 4, 1);

    private static readonly ChunkField<float> VacuumCleared =
        ChunkField<float>.Register("tests/voxel-box/vacuum-cleared", rollback: true, clearOnVacuum: true);

    private static readonly ChunkField<float> VacuumKept =
        ChunkField<float>.Register("tests/voxel-box/vacuum-kept", rollback: true);

    private static AtmosSimulation CreateSimulation()
    {
        return new AtmosSimulation(
            new AtmosConfig
            {
                GasRegistry =
                [
                    new GasProperties { Name = "A", MolarMass = 0.029f },
                    new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 32f, MolarMass = 0.044f }
                ],
                SolverConfigurations = { new GasTransportConfig { SleepDelay = 0.5f } }
            }.WithTransport(0, 0.02f),
            Dimensions.X,
            Dimensions.Y,
            Dimensions.Z);
    }

    // Three chunks around the origin. The chunk at (1, 1, 0) is missing. One chunk sleeps, one has a solid voxel and
    // one holds gas, so every part of an edit meets a different starting state.
    private static void Populate(AtmosSimulation simulation)
    {
        var origin = simulation.CreateAndRegisterChunk(default);
        var east = simulation.CreateAndRegisterChunk(Int3.PosX);
        var north = simulation.CreateAndRegisterChunk(Int3.PosY);
        foreach (var chunk in new[] { origin, east, north })
            simulation.SetChunkClassification(chunk, new VoxelClassification(1));

        simulation.SetVoxelClassification(east, 5, VoxelClassification.RoomSolid);
        simulation.AddGasToVoxel(origin, 3, 0, 2f, 400f);
        simulation.AddGasToVoxel(origin, 6, 1, 1.5f, 250f);
        simulation.AddGasToVoxel(east, 9, 0, 0.5f, 310f);
        simulation.SleepChunk(north);
    }

    // This method makes the per-voxel calls that a box edit must agree with, in row order. For a box that includes a
    // full chunk, it uses the chunk-wide shortcut.
    private static void ApplyPerVoxel(AtmosSimulation simulation, Int3 min, Int3 max, in AtmosVoxelBoxEdit edit)
    {
        var positions = simulation.GetChunkHandles().Select(static handle => handle.Position)
            .OrderBy(static position => position.Z).ThenBy(static position => position.Y)
            .ThenBy(static position => position.X);

        foreach (var position in positions)
        {
            var chunk = new AtmosChunkHandle(position);
            var voxels = new List<ushort>();
            int x0 = Math.Max(min.X, position.X * Dimensions.X) - position.X * Dimensions.X;
            int x1 = Math.Min(max.X, (position.X + 1) * Dimensions.X - 1) - position.X * Dimensions.X;
            int y0 = Math.Max(min.Y, position.Y * Dimensions.Y) - position.Y * Dimensions.Y;
            int y1 = Math.Min(max.Y, (position.Y + 1) * Dimensions.Y - 1) - position.Y * Dimensions.Y;
            int z0 = Math.Max(min.Z, position.Z * Dimensions.Z) - position.Z * Dimensions.Z;
            int z1 = Math.Min(max.Z, (position.Z + 1) * Dimensions.Z - 1) - position.Z * Dimensions.Z;
            if (x0 > x1 || y0 > y1 || z0 > z1)
                continue;

            for (int z = z0; z <= z1; z++)
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
                voxels.Add((ushort)(Dimensions.X * (y + Dimensions.Y * z) + x));

            if (edit.Classification is { } classification)
            {
                if (voxels.Count == Dimensions.X * Dimensions.Y * Dimensions.Z)
                {
                    simulation.SetChunkClassification(chunk, classification);
                }
                else
                {
                    foreach (var voxel in voxels)
                        simulation.SetVoxelClassification(chunk, voxel, classification);
                }
            }

            Assert.That(simulation.TryGetChunkSnapshot(chunk, default, AtmosChunkSnapshotFields.VoxelClassification, out var snapshot));
            if (edit.ClearGas)
            {
                foreach (var voxel in voxels)
                {
                    if (!IsSolidOrVoid(snapshot, voxel))
                        simulation.GetVoxelGasMixture(chunk, voxel).Clear();
                }
            }

            if (edit.TemperatureK is { } temperature)
            {
                foreach (var voxel in voxels)
                    simulation.SetVoxelTemperature(chunk, voxel, temperature);
            }

            float gasTemperature = edit.GasTemperatureK ?? edit.TemperatureK ?? simulation.Config.DefaultTemperatureFallback;
            foreach (var gas in edit.Gases ?? [])
            {
                foreach (var voxel in voxels)
                    simulation.AddGasToVoxel(chunk, voxel, gas.GasId, gas.Moles, gasTemperature);
            }
        }
    }

    private static bool IsSolidOrVoid(AtmosChunkSnapshot snapshot, ushort voxel)
    {
        int room = snapshot.VoxelRoomMap[voxel];
        return room == VoxelClassification.RoomSolid || room == VoxelClassification.RoomVoid;
    }

    private static IEnumerable<TestCaseData> Edits()
    {
        yield return new TestCaseData(
            new AtmosVoxelBoxEdit
            {
                Classification = new VoxelClassification(1),
                ClearGas = true,
                TemperatureK = 301f,
                Gases = [new AtmosGasAmount(1, 0.5f), new AtmosGasAmount(0, 0.25f)],
                GasTemperatureK = 311f
            }).SetName("AllParts");

        yield return new TestCaseData(
            new AtmosVoxelBoxEdit
            {
                Gases = [new AtmosGasAmount(0, 1f)],
                GasTemperatureK = 280f
            }).SetName("GasOverExistingGas");

        yield return new TestCaseData(new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid, TemperatureK = 320f })
            .SetName("SolidWithTemperature");

        yield return new TestCaseData(new AtmosVoxelBoxEdit { ClearGas = true }).SetName("ClearOnly");
        yield return new TestCaseData(new AtmosVoxelBoxEdit { TemperatureK = 100f }).SetName("TemperatureOnly");
        yield return new TestCaseData(new AtmosVoxelBoxEdit { Gases = [new AtmosGasAmount(1, 2f)], TemperatureK = 350f })
            .SetName("GasDefaultsToVoxelTemperature");
    }

    private static readonly (Int3 Min, Int3 Max)[] Boxes =
    [
        (new Int3(-2, 1, 0), new Int3(6, 6, 0)),
        (new Int3(0, 0, 0), new Int3(7, 3, 0)),
        (new Int3(1, 1, 0), new Int3(2, 2, 0)),
        (new Int3(0, 0, 0), new Int3(3, 3, 0))
    ];

    [TestCaseSource(nameof(Edits))]
    public void EditVoxelBox_MatchesThePerVoxelCalls(AtmosVoxelBoxEdit edit)
    {
        foreach (var (min, max) in Boxes)
        {
            using var perVoxel = CreateSimulation();
            using var boxed = CreateSimulation();
            Populate(perVoxel);
            Populate(boxed);
            Assert.That(boxed.World.ComputeStateHash(), Is.EqualTo(perVoxel.World.ComputeStateHash()));

            var before = perVoxel.World.ComputeStateHash();
            ApplyPerVoxel(perVoxel, min, max, edit);
            Assert.That(perVoxel.World.ComputeStateHash(), Is.Not.EqualTo(before), "the edit must change the state");
            boxed.EditVoxelBox(min, max, edit);
            Assert.That(
                boxed.World.ComputeStateHash(),
                Is.EqualTo(perVoxel.World.ComputeStateHash()),
                $"box {min} to {max}");

            for (int tick = 0; tick < 5; tick++)
            {
                perVoxel.World.Tick();
                boxed.World.Tick();
            }

            Assert.That(boxed.World.ComputeStateHash(), Is.EqualTo(perVoxel.World.ComputeStateHash()));
        }
    }

    [Test]
    public void ClearGas_ResetsVacuumFieldsEvenWhenTheEditAddsGasBack()
    {
        using var simulation = CreateSimulation();
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.AddGasToVoxel(chunk, 0, 0, 2f, 300f);
        var cleared = simulation.Dangerous().GetChunkField(chunk, VacuumCleared);
        var kept = simulation.Dangerous().GetChunkField(chunk, VacuumKept);
        cleared.AsSpan().Fill(5f);
        kept.AsSpan().Fill(5f);

        simulation.EditVoxelBox(
            new Int3(0, 0, 0),
            new Int3(1, 0, 0),
            new AtmosVoxelBoxEdit { ClearGas = true, Gases = [new AtmosGasAmount(0, 1f)] });

        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetVoxelGasMixture(chunk, 0).TotalMoles, Is.EqualTo(1f));
            Assert.That(cleared[0], Is.Zero);
            Assert.That(cleared[1], Is.Zero);
            Assert.That(cleared[2], Is.EqualTo(5f));
            Assert.That(kept.ToArray(), Is.All.EqualTo(5f));
        });
    }

    [Test]
    public void EditVoxelBox_RecordsOneOperation()
    {
        using var simulation = CreateSimulation();
        Populate(simulation);
        simulation.World.StartRecording();
        var result = simulation.EditVoxelBox(
            new Int3(-2, 1, 0),
            new Int3(6, 6, 0),
            new AtmosVoxelBoxEdit
            {
                Classification = new VoxelClassification(1),
                TemperatureK = 301f,
                Gases = [new AtmosGasAmount(0, 0.25f)]
            });

        var recording = simulation.World.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(result.ChunksTouched, Is.EqualTo(3));
            Assert.That(recording.Operations, Has.Count.EqualTo(1));
            var wrapped = recording.Operations[0].Operation as AtmosWorldSimulationOperation;
            Assert.That(wrapped?.Operation, Is.InstanceOf<EditVoxelBoxOperation>());
        });
    }

    [Test]
    public void EditVoxelBox_ReplaysToTheLiveState()
    {
        using var simulation = CreateSimulation();
        var world = simulation.World;
        Populate(simulation);
        var initial = world.CaptureCheckpoint();
        world.StartRecording();
        simulation.EditVoxelBox(
            new Int3(-2, 1, 0),
            new Int3(6, 6, 0),
            new AtmosVoxelBoxEdit
            {
                Classification = new VoxelClassification(1),
                ClearGas = true,
                TemperatureK = 301f,
                Gases = [new AtmosGasAmount(1, 0.5f), new AtmosGasAmount(0, 0.25f)],
                GasTemperatureK = 311f
            });

        world.Tick();
        world.Tick();
        var head = world.CaptureCheckpoint();
        var recording = world.StopRecording();
        var liveHash = world.ComputeStateHash();

        world.ReplayTo(initial, recording.Operations, head.Position);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(liveHash));
    }

    [Test]
    public void EditVoxelBox_ReportsSkippedVoxelsAndLeavesMissingChunksAlone()
    {
        using var simulation = CreateSimulation();
        Populate(simulation);

        // The box covers 8 x 8 voxels. Chunks (0, 0), (1, 0), and (0, 1) hold 48 of them.
        var result = simulation.EditVoxelBox(
            new Int3(0, 0, 0),
            new Int3(7, 7, 0),
            new AtmosVoxelBoxEdit { TemperatureK = 280f });

        Assert.Multiple(() =>
        {
            Assert.That(result.VoxelsEdited, Is.EqualTo(48));
            Assert.That(result.VoxelsSkipped, Is.EqualTo(16));
            Assert.That(result.ChunksTouched, Is.EqualTo(3));
            Assert.That(simulation.GetChunkHandles(), Has.Length.EqualTo(3));
        });
    }

    private static IEnumerable<TestCaseData> InvalidEdits()
    {
        yield return new TestCaseData(new Int3(2, 0, 0), new Int3(1, 0, 0), new AtmosVoxelBoxEdit())
            .SetName("MinAboveMax");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { Gases = [new AtmosGasAmount(2, 1f)] })
            .SetName("UnknownGas");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { Gases = [new AtmosGasAmount(0, 0f)] })
            .SetName("ZeroMoles");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { Gases = [new AtmosGasAmount(0, float.NaN)] })
            .SetName("NonFiniteMoles");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { TemperatureK = float.PositiveInfinity })
            .SetName("NonFiniteTemperature");

        yield return new TestCaseData(new Int3(0, 0, 0), new Int3(1, 1, 0), new AtmosVoxelBoxEdit { TemperatureK = -1f })
            .SetName("NegativeTemperature");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { Gases = [new AtmosGasAmount(0, 1f)], GasTemperatureK = -5f })
            .SetName("NegativeGasTemperature");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { BlockedFaces = (VoxelFaces)0b1000_0000 })
            .SetName("ReservedFaceBit");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { TemperatureK = 300f, Displacement = (GasDisplacement)2 })
            .SetName("UnknownDisplacement");

        yield return new TestCaseData(
                new Int3(0, 0, 0),
                new Int3(1, 1, 0),
                new AtmosVoxelBoxEdit { TemperatureK = 300f, Displacement = GasDisplacement.Displace })
            .SetName("DisplaceWithoutClassification");
    }

    [TestCaseSource(nameof(InvalidEdits))]
    public void EditVoxelBox_RejectsAnInvalidEditBeforeChangingAnything(Int3 min, Int3 max, AtmosVoxelBoxEdit edit)
    {
        using var simulation = CreateSimulation();
        Populate(simulation);
        var before = simulation.World.ComputeStateHash();
        simulation.World.StartRecording();

        Assert.Throws<ArgumentException>(() => simulation.EditVoxelBox(min, max, edit));

        var recording = simulation.World.StopRecording();
        Assert.Multiple(() =>
        {
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(before));
            Assert.That(recording.Operations, Is.Empty);
        });
    }

    private const float CvA = 20.8f;
    private const float CvB = 32f;

    private static AtmosSimulation CreateDisplacementSimulation(Int3 dimensions, params Int3[] chunks)
    {
        var simulation = new AtmosSimulation(
            new AtmosConfig
            {
                GasRegistry =
                [
                    new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = CvA, MolarMass = 0.029f },
                    new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = CvB, MolarMass = 0.044f }
                ]
            },
            dimensions.X,
            dimensions.Y,
            dimensions.Z);

        int seed = 7;
        foreach (var position in chunks)
        {
            var chunk = simulation.CreateAndRegisterChunk(position);
            simulation.SetChunkClassification(chunk, new VoxelClassification(1));
            for (int index = 0; index < dimensions.X * dimensions.Y * dimensions.Z; index++)
            {
                seed = seed * 1103515245 + 12345;
                float temperature = 250f + (seed >>> 4 & 0x7F);
                simulation.AddGasToVoxel(chunk, (ushort)index, 0, 0.5f + (seed >>> 16 & 0xFF) / 128f, temperature);
                simulation.AddGasToVoxel(chunk, (ushort)index, 1, 0.25f + (seed >>> 8 & 0x7F) / 256f, temperature);
            }
        }

        return simulation;
    }

    private static (double A, double B, double Energy) Totals(AtmosSimulation simulation)
    {
        double a = 0d;
        double b = 0d;
        double energy = 0d;
        int voxels = simulation.ChunkDimensions.X * simulation.ChunkDimensions.Y * simulation.ChunkDimensions.Z;
        foreach (var chunk in simulation.GetChunkHandles())
        {
            for (int index = 0; index < voxels; index++)
            {
                var mixture = simulation.GetVoxelGasMixture(chunk, (ushort)index);
                double molesA = mixture.GetMoles(0);
                double molesB = mixture.GetMoles(1);
                a += molesA;
                b += molesB;
                energy += (molesA * CvA + molesB * CvB) * mixture.Temperature;
            }
        }

        return (a, b, energy);
    }

    private static void AssertConserved((double A, double B, double Energy) before, AtmosSimulation simulation)
    {
        var after = Totals(simulation);
        Assert.Multiple(() =>
        {
            Assert.That(after.A, Is.EqualTo(before.A).Within(before.A * 1e-6));
            Assert.That(after.B, Is.EqualTo(before.B).Within(before.B * 1e-6));
            Assert.That(after.Energy, Is.EqualTo(before.Energy).Within(before.Energy * 1e-6));
        });
    }

    private static float MolesA(AtmosSimulation simulation, Int3 chunk, int x, int y)
    {
        var dimensions = simulation.ChunkDimensions;
        return simulation.GetVoxelGasMixture(new AtmosChunkHandle(chunk), (ushort)(x + dimensions.X * y)).GetMoles(0);
    }

    // A box edit that ran chunk by chunk would push the gas of its first chunk into box voxels of the second chunk.
    // Then the second chunk would delete it. Pooled, the gas of all four box voxels reaches the eight voxels around the
    // box, on both sides of the chunk edge.
    [Test]
    public void Displace_AcrossAChunkEdge_PoolsTheWholeBoxAndConserves()
    {
        var dimensions = new Int3(4, 4, 1);
        using var simulation = CreateDisplacementSimulation(dimensions, Int3.Zero, Int3.PosX);
        var before = Totals(simulation);
        Int3[] receivers =
        [
            new(2, 1, 0), new(2, 2, 0), new(5, 1, 0), new(5, 2, 0),
            new(3, 0, 0), new(4, 0, 0), new(3, 3, 0), new(4, 3, 0)
        ];

        float[] receiverBefore = receivers.Select(r => GlobalMolesA(simulation, r)).ToArray();
        double pooled = 0d;
        for (int y = 1; y <= 2; y++)
        for (int x = 3; x <= 4; x++)
            pooled += GlobalMolesA(simulation, new Int3(x, y, 0));

        simulation.EditVoxelBox(
            new Int3(3, 1, 0),
            new Int3(4, 2, 0),
            new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace });

        AssertConserved(before, simulation);
        Assert.Multiple(() =>
        {
            for (int i = 0; i < receivers.Length; i++)
            {
                Assert.That(
                    GlobalMolesA(simulation, receivers[i]) - receiverBefore[i],
                    Is.EqualTo(pooled / receivers.Length).Within(pooled * 1e-5),
                    $"receiver {receivers[i]}");
            }

            for (int y = 1; y <= 2; y++)
            for (int x = 3; x <= 4; x++)
                Assert.That(GlobalMolesA(simulation, new Int3(x, y, 0)), Is.Zero);
        });
    }

    private static float GlobalMolesA(AtmosSimulation simulation, Int3 global)
    {
        var dimensions = simulation.ChunkDimensions;
        var chunk = new Int3(global.X / dimensions.X, global.Y / dimensions.Y, 0);
        return MolesA(simulation, chunk, global.X % dimensions.X, global.Y % dimensions.Y);
    }

    [Test]
    public void Displace_TwoByTwoByTwoBox_ConservesEachGasAndEnergy()
    {
        using var simulation = CreateDisplacementSimulation(new Int3(4, 4, 4), Int3.Zero);
        var before = Totals(simulation);

        var result = simulation.EditVoxelBox(
            new Int3(1, 1, 1),
            new Int3(2, 2, 2),
            new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace });

        Assert.That(result.VoxelsEdited, Is.EqualTo(8));
        AssertConserved(before, simulation);
    }

    // The box runs into the chunks at y = 1, which do not exist. Faces into them have no receiver. Thus the gas of the
    // four box voxels that exist goes to the six voxels around them in the existing chunks.
    [Test]
    public void Displace_BoxIntoMissingChunks_SharesOnlyAmongExistingVoxels()
    {
        using var simulation = CreateDisplacementSimulation(new Int3(4, 4, 1), Int3.Zero, Int3.PosX);
        var before = Totals(simulation);

        var result = simulation.EditVoxelBox(
            new Int3(2, 3, 0),
            new Int3(5, 4, 0),
            new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace });

        Assert.Multiple(() =>
        {
            Assert.That(result.VoxelsEdited, Is.EqualTo(4));
            Assert.That(result.VoxelsSkipped, Is.EqualTo(4));
            Assert.That(simulation.GetChunkHandles(), Has.Length.EqualTo(2));
        });

        AssertConserved(before, simulation);
    }

    // The gas parts run before the deposit and skip the box voxels, which are solid by then. A gas injection in the
    // same edit therefore adds nothing, and the receivers get only the displaced gas.
    [Test]
    public void Displace_WithOtherParts_LeavesTheReceiversToTheDeposit()
    {
        using var plain = CreateDisplacementSimulation(new Int3(4, 4, 1), Int3.Zero);
        using var combined = CreateDisplacementSimulation(new Int3(4, 4, 1), Int3.Zero);
        var solid = new AtmosVoxelBoxEdit
        {
            Classification = VoxelClassification.RoomSolid,
            Displacement = GasDisplacement.Displace
        };

        plain.EditVoxelBox(new Int3(1, 1, 0), new Int3(2, 2, 0), solid);
        combined.EditVoxelBox(
            new Int3(1, 1, 0),
            new Int3(2, 2, 0),
            solid with
            {
                BlockedFaces = VoxelFaces.PosX,
                Permeability = 0.5f,
                ClearGas = true,
                TemperatureK = 300f,
                Gases = [new AtmosGasAmount(0, 1f)]
            });

        for (int index = 0; index < 16; index++)
        {
            int x = index % 4;
            int y = index / 4;
            if (x is 1 or 2 && y is 1 or 2)
                continue;

            var expected = plain.GetVoxelGasMixture(new AtmosChunkHandle(Int3.Zero), (ushort)index);
            var actual = combined.GetVoxelGasMixture(new AtmosChunkHandle(Int3.Zero), (ushort)index);
            Assert.That(
                (actual.GetMoles(0), actual.GetMoles(1), actual.Temperature),
                Is.EqualTo((expected.GetMoles(0), expected.GetMoles(1), expected.Temperature)),
                $"voxel {index}");
        }
    }

    [Test]
    public void Displace_RoundTripsThroughANumosArchiveAndReplaysToTheHead()
    {
        using var simulation = CreateDisplacementSimulation(new Int3(4, 4, 1), Int3.Zero, Int3.PosX);
        var world = simulation.World;
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        simulation.EditVoxelBox(
            new Int3(3, 1, 0),
            new Int3(4, 2, 0),
            new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace });

        world.Tick();
        var archive = timeline.CaptureReplay();
        Assert.That(archive.UnsupportedFeatures, Is.Empty);

        var metadata = new NumosReplayMetadata("Box displacement", DateTimeOffset.UnixEpoch, "tests", "1", "1");
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, new NumosWorldReplayDocument(metadata, archive));
        stream.Position = 0;
        var restored = NumosWorldReplaySerializer.Deserialize(stream).Replay;

        var op = restored.Recording.Operations
            .Select(static entry => entry.Operation)
            .OfType<AtmosWorldSimulationOperation>()
            .Select(static entry => entry.Operation)
            .OfType<EditVoxelBoxOperation>()
            .Single();

        Assert.That(op.Displacement, Is.EqualTo(GasDisplacement.Displace));

        using var replayed = CreateDisplacementSimulation(new Int3(4, 4, 1));
        replayed.World.ReplayTo(restored.InitialCheckpoint, restored.Recording);
        Assert.That(replayed.World.ComputeStateHash(), Is.EqualTo(world.ComputeStateHash()));
    }
}