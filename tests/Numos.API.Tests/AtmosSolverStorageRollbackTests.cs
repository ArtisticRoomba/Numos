using Numos.API.Dangerous;
using Numos.Collections;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Replay;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosSolverStorageRollbackTests
{
    // The registry is process-wide and shared by every test in this assembly, so keys are namespaced to this fixture.
    private const string KeyPrefix = "tests/solver-storage-rollback/";

    private readonly static ChunkField<float> HeatExposure =
        ChunkField<float>.Register(KeyPrefix + "heat/exposure", true);

    private readonly static ChunkField<int> HeatCounts =
        ChunkField<int>.Register(KeyPrefix + "heat/counts", true, 3);

    private readonly static ChunkField<int> HeatScratch =
        ChunkField<int>.Register(KeyPrefix + "heat/scratch");

    private readonly static ChunkField<int> Later =
        ChunkField<int>.Register(KeyPrefix + "later", true);

    // B registers before A, so slot order and key order disagree.
    private readonly static ChunkField<int> OrderB =
        ChunkField<int>.Register(KeyPrefix + "order/b", true);

    private readonly static ChunkField<int> OrderA =
        ChunkField<int>.Register(KeyPrefix + "order/a", true);

    private readonly static ChunkField<SolverValue> Custom =
        ChunkField<SolverValue>.Register(KeyPrefix + "custom", true);

    private readonly static ChunkField<float> NegativeZero =
        ChunkField<float>.Register(KeyPrefix + "negative-zero", true);

    private readonly static ChunkField<int> Empty =
        ChunkField<int>.Register(KeyPrefix + "empty", true, 0);

    private readonly static ChunkField<int> Captured =
        ChunkField<int>.Register(KeyPrefix + "captured", true);

    private readonly static ChunkField<int> Transient =
        ChunkField<int>.Register(KeyPrefix + "transient");

    private readonly static ChunkField<int> Counter =
        ChunkField<int>.Register(KeyPrefix + "counter", true);

    private readonly static ChunkField<int> ReplayCount =
        ChunkField<int>.Register(KeyPrefix + "counter/count", true);

    private readonly static ChunkField<float> ReplayHistory =
        ChunkField<float>.Register(KeyPrefix + "counter/history", true);

    [Test]
    public void Checkpoint_RestoresCapturedArraysAndDetachesEveryCopy()
    {
        using var simulation = new AtmosSimulation(2, 3, 4);
        var chunk = simulation.CreateAndRegisterChunk(default);
        long baselineBytes = simulation.CaptureCheckpoint().PayloadBytes;
        FlatArray<float> flat = simulation.Dangerous().GetChunkField(chunk, HeatExposure);
        flat[new Int3(1, 2, 3)] = 42f;
        FlatArray<int> counters = simulation.Dangerous().GetChunkField(chunk, HeatCounts);
        counters[2] = 7;
        FlatArray<int> transient = simulation.Dangerous().GetChunkField(chunk, HeatScratch);
        transient[0] = 9;
        var checkpoint = simulation.CaptureCheckpoint();
        var snapshot = simulation.GetChunkSnapshot(chunk);
        IReadOnlyList<AtmosSolverArraySnapshot> saved = checkpoint.Chunks.Single().SolverArrays;
        float[] copy = saved.Single(array => array.Key == HeatExposure.Key).CopyValues<float>();
        copy[23] = -1;
        flat.Fill(99f);
        counters[2] = 99;

        Assert.Multiple(() =>
        {
            Assert.That(
                checkpoint.FormatVersion,
                Is.EqualTo(AtmosSimulationCheckpoint.CurrentFormatVersion));

            Assert.That(saved.Select(array => array.Key), Is.EqualTo(new[] { HeatCounts.Key, HeatExposure.Key }));
            Assert.That(
                snapshot.SolverArrays.Single(array => array.Key == HeatExposure.Key).CopyValues<float>()[23],
                Is.EqualTo(42f));

            Assert.That(saved.Single(array => array.Key == HeatExposure.Key).CopyValues<float>()[23], Is.EqualTo(42f));
            Assert.That(checkpoint.PayloadBytes - baselineBytes, Is.EqualTo(24 * 4 + 3 * 4));
            Assert.That(saved[0].ElementType, Is.EqualTo(typeof(int)));
            Assert.That(saved[0].Length, Is.EqualTo(3));
            Assert.That(() => saved[0].CopyValues<float>(), Throws.InvalidOperationException);
        });

        for (int attempt = 0; attempt < 3; attempt++)
        {
            simulation.RestoreCheckpoint(checkpoint);
            FlatArray<float> restored = simulation.Dangerous().GetChunkField(chunk, HeatExposure);
            FlatArray<int> restoredCounts = simulation.Dangerous().GetChunkField(chunk, HeatCounts);
            Assert.Multiple(() =>
            {
                Assert.That(restored.Dimensions, Is.EqualTo(new Int3(2, 3, 4)));
                Assert.That(restored[new Int3(1, 2, 3)], Is.EqualTo(42f));
                Assert.That(restoredCounts[2], Is.EqualTo(7));
                Assert.That(restoredCounts.AsSpan() == counters.AsSpan(), Is.False);
                Assert.That(simulation.Dangerous().GetChunkField(chunk, HeatScratch)[0], Is.Zero);
                Assert.That(simulation.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
            });

            restored.Fill(100f);
            restoredCounts[2] = 100;
        }
    }

    [Test]
    public void RestoreBeforeArrayCreation_RemovesFutureCapturedState()
    {
        using var simulation = new AtmosSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var checkpoint = simulation.CaptureCheckpoint();
        simulation.Dangerous().GetChunkField(chunk, Later)[0] = 42;

        simulation.RestoreCheckpoint(checkpoint);

        Assert.That(simulation.CaptureCheckpoint().Chunks[0].SolverArrays, Is.Empty);
        Assert.That(simulation.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        Assert.That(simulation.Dangerous().GetChunkField(chunk, Later)[0], Is.Zero);
    }

    [Test]
    public void HashAndRestore_UseOrdinalKeysAcrossSimulationsAndAllocationOrders()
    {
        using var first = new AtmosSimulation(1, 1, 1);
        using var second = new AtmosSimulation(1, 1, 1);
        var chunk = first.CreateAndRegisterChunk(default);
        second.CreateAndRegisterChunk(default);
        first.Dangerous().GetChunkField(chunk, OrderA)[0] = 7;
        first.Dangerous().GetChunkField(chunk, OrderB)[0] = 9;
        second.Dangerous().GetChunkField(chunk, OrderB)[0] = 9;
        // An equal but distinct key string resolves to the same field.
        ChunkField<int> sameA = ChunkField<int>.Register(new string((KeyPrefix + "order/a").ToCharArray()), true);
        Assert.That(sameA, Is.SameAs(OrderA));
        second.Dangerous().GetChunkField(chunk, sameA)[0] = 7;
        Assert.That(second.World.ComputeStateHash(), Is.EqualTo(first.World.ComputeStateHash()));

        second.Dangerous().GetChunkField(chunk, OrderA)[0] = 8;
        Assert.That(second.World.ComputeStateHash(), Is.Not.EqualTo(first.World.ComputeStateHash()));
        second.World.RestoreCheckpoint(first.World.CaptureCheckpoint());
        Assert.That(second.Dangerous().GetChunkField(chunk, OrderA)[0], Is.EqualTo(7));
        Assert.That(second.World.ComputeStateHash(), Is.EqualTo(first.World.ComputeStateHash()));
    }

    [Test]
    public void CapturedValues_PreserveCustomStructsAndFloatingPointBits()
    {
        using var simulation = new AtmosSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var expected = new SolverValue(12, BitConverter.Int32BitsToSingle(unchecked((int)0xffc00001)));
        simulation.Dangerous().GetChunkField(chunk, Custom)[0] = expected;
        simulation.Dangerous().GetChunkField(chunk, NegativeZero)[0] = -0f;
        simulation.Dangerous().GetChunkField(chunk, Empty);
        var checkpoint = simulation.CaptureCheckpoint();

        simulation.RestoreCheckpoint(checkpoint);

        var actual = simulation.Dangerous().GetChunkField(chunk, Custom)[0];
        Assert.That(actual.Count, Is.EqualTo(expected.Count));
        Assert.That(
            BitConverter.SingleToInt32Bits(actual.Exposure),
            Is.EqualTo(BitConverter.SingleToInt32Bits(expected.Exposure)));

        Assert.That(
            BitConverter.SingleToInt32Bits(simulation.Dangerous().GetChunkField(chunk, NegativeZero)[0]),
            Is.EqualTo(unchecked((int)0x80000000)));

        Assert.That(simulation.Dangerous().GetChunkField(chunk, Empty).Length, Is.Zero);
        Assert.That(checkpoint.Chunks[0].SolverArrays.Select(array => array.Key), Does.Contain(Empty.Key));
        Assert.That(simulation.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
    }

    [Test]
    public void RollbackPolicyAndReferenceElements_AreValidatedAtRegistration()
    {
        using var simulation = new AtmosSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        var hash = simulation.World.ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.That(() => ChunkField<int>.Register("  ", true), Throws.ArgumentException);
            Assert.That(
                () => ChunkField<string>.Register(KeyPrefix + "strings", true),
                Throws.ArgumentException);

            Assert.That(
                () => ChunkField<ReferenceValue>.Register(KeyPrefix + "references", true),
                Throws.ArgumentException);

            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(hash));
        });

        simulation.Dangerous().GetChunkField(chunk, Captured)[0] = 4;
        simulation.Dangerous().GetChunkField(chunk, Transient)[0] = 5;
        Assert.Multiple(() =>
        {
            Assert.That(() => ChunkField<int>.Register(Captured.Key), Throws.InvalidOperationException);
            Assert.That(
                () => ChunkField<int>.Register(Transient.Key, true),
                Throws.InvalidOperationException);

            Assert.That(simulation.Dangerous().GetChunkField(chunk, Captured)[0], Is.EqualTo(4));
            Assert.That(simulation.Dangerous().GetChunkField(chunk, Transient)[0], Is.EqualTo(5));
        });
    }

    /// <summary>
    ///     A <c>GetChunkField</c> call for a rollback field advances the revision, so a conditional snapshot at the
    ///     old version sees the write made through the array it returned. An array kept past a snapshot does not
    ///     advance it again, which is why the docs tell the host to call again for each batch of writes.
    /// </summary>
    [Test]
    public void ConditionalSnapshots_SeeWritesThroughEachDangerousCall()
    {
        using var simulation = new AtmosSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        FlatArray<int> kept = simulation.Dangerous().GetChunkField(chunk, Counter);
        var first = simulation.GetChunkSnapshot(chunk);
        simulation.Dangerous().GetChunkField(chunk, Counter)[0] = 42;

        Assert.That(
            simulation.TryGetChunkSnapshot(
                chunk,
                first.Version,
                AtmosChunkSnapshotFields.SolverArrays,
                out var updated),
            Is.True);

        Assert.That(updated.SolverArrays.Single().CopyValues<int>()[0], Is.EqualTo(42));
        Assert.That(updated.Version, Is.Not.EqualTo(first.Version));
        Assert.That(updated.HasFields(AtmosChunkSnapshotFields.SolverArrays), Is.True);
        Assert.That(updated.Temperature, Is.Empty);

        var batch = simulation.GetChangedChunkSnapshots(
            [new AtmosChunkSnapshotRequest(chunk.Position, first.Version, AtmosChunkSnapshotFields.SolverArrays)]);

        Assert.That(batch.ChangedChunks.Single().SolverArrays.Single().CopyValues<int>()[0], Is.EqualTo(42));

        kept[0] = 43;
        Assert.That(
            simulation.TryGetChunkSnapshot(chunk, updated.Version, AtmosChunkSnapshotFields.SolverArrays, out _),
            Is.False,
            "a write through a kept array does not advance the revision");

        simulation.TryGetChunkSnapshot(chunk, default, AtmosChunkSnapshotFields.Temperature, out var physicalOnly);
        Assert.That(physicalOnly.SolverArrays, Is.Empty);
    }

    [Test]
    public void StatefulSolver_ReplaysAndRecoversFromFailedReplayWithoutManualRollback()
    {
        using var simulation = new AtmosSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        bool failReplay = false;
        simulation.World.Solvers.Register(
            "counter-v1",
            context =>
            {
                var view = context.Chunks(simulation)[0];
                Span<int> counter = view.Get(ReplayCount).AsSpan();
                FlatArray<float> history = view.Get(ReplayHistory);
                counter[0]++;
                history[0] += counter[0];
                simulation.SetVoxelTemperature(chunk, 0, 300f + history[0]);
                if (simulation.IsReplaying && failReplay)
                    throw new InvalidOperationException("Replay failure after mutating captured arrays.");
            });

        simulation.Tick();
        simulation.Tick();
        var checkpoint = simulation.World.CaptureCheckpoint();
        simulation.World.StartRecording();
        simulation.Tick();
        simulation.Tick();
        simulation.Tick();
        var recording = simulation.World.StopRecording();
        var expected = simulation.World.ComputeStateHash();

        for (int attempt = 0; attempt < 3; attempt++)
        {
            simulation.World.ReplayTo(checkpoint, recording.Operations, expected.Position);
            Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(simulation.Dangerous().GetChunkField(chunk, ReplayCount)[0], Is.EqualTo(5));
            Assert.That(simulation.GetVoxelSnapshot(chunk, 0).Temperature, Is.EqualTo(315f));
        }

        failReplay = true;
        Assert.That(
            () => simulation.World.ReplayTo(checkpoint, recording.Operations, expected.Position),
            Throws.InvalidOperationException);

        Assert.That(simulation.World.ComputeStateHash(), Is.EqualTo(expected));
        Assert.That(simulation.Dangerous().GetChunkField(chunk, ReplayCount)[0], Is.EqualTo(5));
    }

    private readonly record struct SolverValue(int Count, float Exposure);

    private readonly record struct ReferenceValue(string Value);
}