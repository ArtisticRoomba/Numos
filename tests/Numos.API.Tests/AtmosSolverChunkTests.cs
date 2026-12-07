using Numos.API.Dangerous;
using Numos.Collections;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosSolverChunkTests
{
    // The registry is process-wide and shared by every test in this assembly, so keys are namespaced to this fixture.
    private static readonly ChunkField<float> Exposure =
        ChunkField<float>.Register("tests/solver-chunk/exposure", rollback: true);

    private static readonly ChunkField<int> Counters =
        ChunkField<int>.Register("tests/solver-chunk/counters", rollback: true, length: 3);

    private static readonly ChunkField<int> Scratch =
        ChunkField<int>.Register("tests/solver-chunk/scratch");

    [Test]
    public void Register_SameDefinition_ReturnsSameInstance()
    {
        var again = ChunkField<float>.Register("tests/solver-chunk/exposure", rollback: true);

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.SameAs(Exposure));
            Assert.That(Exposure.Length, Is.Null);
            Assert.That(Counters.Length, Is.EqualTo(3));
            Assert.That(Scratch.Rollback, Is.False);
            Assert.That(
                () => ChunkField<float>.Register("tests/solver-chunk/exposure"),
                Throws.InvalidOperationException);
        });
    }

    [Test]
    public void Chunks_EnumerateInGridOrder()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 1, 1);
        simulation.CreateAndRegisterChunk(new Int3(1, 0, 0));
        simulation.CreateAndRegisterChunk(new Int3(0, 1, 0));
        simulation.CreateAndRegisterChunk(new Int3(0, 0, 0));
        simulation.CreateAndRegisterChunk(new Int3(-1, 2, 0));
        var enumerated = new List<AtmosChunkHandle>();
        var indexed = new List<AtmosChunkHandle>();

        world.Solvers.Register(
            "tests/solver-chunk/order",
            context =>
            {
                var chunks = context.Chunks(simulation);
                foreach (var chunk in chunks)
                    enumerated.Add(chunk.Handle);

                for (int index = 0; index < chunks.Count; index++)
                    indexed.Add(chunks[index].Handle);
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(enumerated, Is.EqualTo(simulation.GetChunkHandles()));
            Assert.That(indexed, Is.EqualTo(enumerated));
        });
    }

    [Test]
    public void View_ExposesChunkShapeAndFieldViews()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 3, 4);
        var handle = simulation.CreateAndRegisterChunk(new Int3(0, 0, 5));
        AtmosCellRef expectedCell = simulation.GetCellRef(handle, 7);
        Int3 perVoxelDimensions = default;
        Int3 fixedDimensions = default;
        int perVoxelSpan = -1;
        int fixedSpan = -1;
        AtmosCellRef cell = default;
        bool found = false;
        bool missing = true;

        world.Solvers.Register(
            "tests/solver-chunk/shape",
            context =>
            {
                var chunks = context.Chunks(simulation);
                found = chunks.TryGet(handle, out var chunk);
                missing = chunks.TryGet(new AtmosChunkHandle(Int3.PosX), out _);
                perVoxelDimensions = chunk.Get(Exposure).Dimensions;
                fixedDimensions = chunk.Get(Counters).Dimensions;
                perVoxelSpan = chunk.Get(Exposure).Length;
                fixedSpan = chunk.Get(Counters).Length;
                cell = chunk.GetCellRef(7);
                Assert.That(() => chunk.GetCellRef(24), Throws.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(chunk.Simulation, Is.SameAs(simulation));
                Assert.That(chunk.Position, Is.EqualTo(new Int3(0, 0, 5)));
                Assert.That(chunk.VoxelCount, Is.EqualTo(24));
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(missing, Is.False);
            Assert.That(perVoxelDimensions, Is.EqualTo(new Int3(2, 3, 4)));
            Assert.That(fixedDimensions, Is.EqualTo(new Int3(3, 1, 1)));
            Assert.That(perVoxelSpan, Is.EqualTo(24));
            Assert.That(fixedSpan, Is.EqualTo(3));
            Assert.That(cell, Is.EqualTo(expectedCell));
        });
    }

    [Test]
    public void VoxelIndexAndPosition_RoundTripInXFastestOrder()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 3, 4);
        simulation.CreateAndRegisterChunk(default);
        var positions = new List<Int3>();
        var indices = new List<int>();
        var fieldPositions = new List<Int3>();

        world.Solvers.Register(
            "tests/solver-chunk/voxel-index",
            context =>
            {
                var chunk = context.Chunks(simulation)[0];
                var field = chunk.Get(Exposure);
                for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
                {
                    Int3 position = chunk.GetVoxelPosition(voxel);
                    positions.Add(position);
                    indices.Add(chunk.GetVoxelIndex(position));
                    fieldPositions.Add(field.GetPosition(voxel));
                }

                Assert.That(chunk.GetVoxelIndex(new Int3(1, 2, 3)), Is.EqualTo(1 + 2 * 2 + 3 * 2 * 3));
                Assert.Throws<ArgumentOutOfRangeException>(() => chunk.GetVoxelPosition(-1));
                Assert.Throws<ArgumentOutOfRangeException>(() => chunk.GetVoxelPosition(24));
                Assert.Throws<ArgumentOutOfRangeException>(() => chunk.GetVoxelIndex(new Int3(2, 0, 0)));
                Assert.Throws<ArgumentOutOfRangeException>(() => chunk.GetVoxelIndex(new Int3(0, -1, 0)));
                Assert.Throws<ArgumentOutOfRangeException>(() => chunk.GetVoxelIndex(new Int3(0, 0, 4)));
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(indices, Is.EqualTo(Enumerable.Range(0, 24)));
            Assert.That(positions, Is.EqualTo(fieldPositions));
            Assert.That(positions[1], Is.EqualTo(new Int3(1, 0, 0)));
            Assert.That(positions[2], Is.EqualTo(new Int3(0, 1, 0)));
            Assert.That(positions[6], Is.EqualTo(new Int3(0, 0, 1)));
        });
    }

    [Test]
    public void ParallelWorkers_ShareOneArrayPerChunk()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(4, 4, 1);
        for (int x = 0; x < 4; x++)
            simulation.CreateAndRegisterChunk(new Int3(x, 0, 0));

        // The chunks are fresh, so the first touch of each array happens on the workers.
        var hits = ChunkField<int>.Register("tests/solver-chunk/parallel-hits");
        const int workers = 256;

        world.Solvers.Register(
            "tests/solver-chunk/parallel",
            context =>
            {
                var chunks = context.Chunks(simulation);
                Parallel.For(
                    0,
                    workers,
                    new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount },
                    index =>
                    {
                        Span<int> span = chunks[index % chunks.Count].Get(hits).AsSpan();
                        Interlocked.Increment(ref span[index % span.Length]);
                    });
            });

        world.Tick();

        int total = 0;
        foreach (var handle in simulation.GetChunkHandles())
        {
            Assert.That(simulation.TryGetChunkField(handle, hits, out ReadOnlyFlatArray<int> values), Is.True);
            Assert.That(values.Dimensions, Is.EqualTo(new Int3(4, 4, 1)));
            foreach (int value in values.AsSpan())
                total += value;
        }

        Assert.That(total, Is.EqualTo(workers));
    }

    [Test]
    public void DangerousGetChunkField_FromWorkerDuringTick_ThrowsInsteadOfBlocking()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var handle = simulation.CreateAndRegisterChunk(default);
        Exception? workerFailure = null;
        bool tickThreadSucceeded = false;

        world.Solvers.Register(
            "tests/solver-chunk/worker-facade",
            _ =>
            {
                tickThreadSucceeded = simulation.Dangerous().GetChunkField(handle, Scratch).Length == 1;
                workerFailure = Task.Run(() =>
                {
                    try
                    {
                        simulation.Dangerous().GetChunkField(handle, Scratch);
                        return null;
                    }
                    catch (Exception exception)
                    {
                        return exception;
                    }
                }).GetAwaiter().GetResult();
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(tickThreadSucceeded, Is.True);
            Assert.That(workerFailure, Is.TypeOf<InvalidOperationException>());
        });
    }

    [Test]
    public void TryGetChunkField_FromWorkerDuringTick_ThrowsInsteadOfBlocking()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        var handle = simulation.CreateAndRegisterChunk(default);
        Exception? workerFailure = null;
        bool tickThreadSucceeded = false;

        world.Solvers.Register(
            "tests/solver-chunk/worker-try-get",
            context =>
            {
                Assert.That(context.Chunks(simulation).TryGet(handle, out var chunk), Is.True);
                _ = chunk.Get(Scratch);
                tickThreadSucceeded = simulation.TryGetChunkField(handle, Scratch, out _);
                workerFailure = Task.Run(() =>
                {
                    try
                    {
                        simulation.TryGetChunkField(handle, Scratch, out _);
                        return null;
                    }
                    catch (Exception exception)
                    {
                        return exception;
                    }
                }).GetAwaiter().GetResult();
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(tickThreadSucceeded, Is.True);
            Assert.That(workerFailure, Is.TypeOf<InvalidOperationException>());
            Assert.That(workerFailure!.Message, Does.Contain(nameof(AtmosSimulation.TryGetChunkField)));
        });
    }

    [Test]
    public void TryGetChunkField_WithoutStorage_ReturnsFalseAndLeavesStateHashUnchanged()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 2, 1);
        var handle = simulation.CreateAndRegisterChunk(default);
        var before = world.ComputeStateHash();

        bool found = simulation.TryGetChunkField(handle, Exposure, out ReadOnlyFlatArray<float> values);
        bool foundFixed = simulation.TryGetChunkField(handle, Counters, out ReadOnlyFlatArray<int> counters);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(values.IsInitialized, Is.False);
            Assert.That(foundFixed, Is.False);
            Assert.That(counters.IsInitialized, Is.False);
            Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void TryGetChunkField_AfterSolverCreatesStorage_ReadsSolverValues()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 2, 1);
        var handle = simulation.CreateAndRegisterChunk(default);

        world.Solvers.Register(
            "tests/solver-chunk/try-get-seed",
            context =>
            {
                Assert.That(context.Chunks(simulation).TryGet(handle, out var chunk), Is.True);
                chunk.Get(Exposure)[new Int3(1, 1, 0)] = 4f;
                chunk.Get(Counters)[2] = 9;
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(simulation.TryGetChunkField(handle, Exposure, out ReadOnlyFlatArray<float> exposure), Is.True);
            Assert.That(exposure.Dimensions, Is.EqualTo(simulation.ChunkDimensions));
            Assert.That(exposure[new Int3(1, 1, 0)], Is.EqualTo(4f));
            Assert.That(simulation.TryGetChunkField(handle, Counters, out ReadOnlyFlatArray<int> counters), Is.True);
            Assert.That(counters.Dimensions, Is.EqualTo(new Int3(3, 1, 1)));
            Assert.That(counters[2], Is.EqualTo(9));
        });
    }

    [Test]
    public void TryGetChunkField_AfterDangerousWrite_ReadsTheSameValues()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 2, 1);
        var handle = simulation.CreateAndRegisterChunk(default);
        var before = world.ComputeStateHash();

        simulation.Dangerous().GetChunkField(handle, Exposure)[new Int3(0, 1, 0)] = 6f;

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.Not.EqualTo(before));
            Assert.That(simulation.TryGetChunkField(handle, Exposure, out ReadOnlyFlatArray<float> values), Is.True);
            Assert.That(values.Dimensions, Is.EqualTo(simulation.ChunkDimensions));
            Assert.That(values[new Int3(0, 1, 0)], Is.EqualTo(6f));
        });
    }

    [Test]
    public void TryGetChunkField_InvalidArguments_Throw()
    {
        var simulation = new AtmosSimulation(1, 1, 1);
        var handle = simulation.CreateAndRegisterChunk(default);

        Assert.Multiple(() =>
        {
            Assert.That(
                () => simulation.TryGetChunkField<float>(handle, null!, out _),
                Throws.ArgumentNullException);
            Assert.That(
                () => simulation.TryGetChunkField(new AtmosChunkHandle(Int3.PosY), Exposure, out _),
                Throws.TypeOf<KeyNotFoundException>());
        });

        simulation.Dispose();
        Assert.That(
            () => simulation.TryGetChunkField(handle, Exposure, out _),
            Throws.TypeOf<ObjectDisposedException>());
    }

    [Test]
    public void ViewsRetainedPastTheTick_Throw()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        simulation.CreateAndRegisterChunk(default);
        AtmosSolverChunk retained = default;
        AtmosSolverChunks retainedList = default;
        AtmosWorldSolverContext? retainedContext = null;

        world.Solvers.Register(
            "tests/solver-chunk/retained",
            context =>
            {
                retainedContext = context;
                retainedList = context.Chunks(simulation);
                retained = retainedList[0];
                Assert.That(retained.Get(Exposure).Length, Is.EqualTo(1));
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(() => retained.Get(Exposure), Throws.InvalidOperationException);
            Assert.That(() => retained.Get(Exposure).Length, Throws.InvalidOperationException);
            Assert.That(() => retained.VoxelCount, Throws.InvalidOperationException);
            Assert.That(() => retained.Simulation, Throws.InvalidOperationException);
            Assert.That(() => retainedList.Count, Throws.InvalidOperationException);
            Assert.That(() => retainedList.Simulation, Throws.InvalidOperationException);
            Assert.That(() => retainedList.GetEnumerator(), Throws.InvalidOperationException);
            Assert.That(() => retainedContext!.Chunks(simulation), Throws.InvalidOperationException);
            Assert.That(
                () => retainedContext!.TryGetChunk(simulation.GetCellRef(default, 0), out _),
                Throws.InvalidOperationException);

            Assert.That(retained.ToString(), Does.Contain("expired"));
        });
    }

    [Test]
    public void EnumeratorRetainedPastTheTick_YieldsViewsThatThrow()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        simulation.CreateAndRegisterChunk(default);
        AtmosSolverChunks.Enumerator retained = default;
        world.Solvers.Register("tests/solver-chunk/retained-enumerator", context =>
        {
            retained = context.Chunks(simulation).GetEnumerator();
        });

        world.Tick();

        // MoveNext leaves the tick check to GetEnumerator and to each view, so the stale view must still throw.
        Assert.That(retained.MoveNext(), Is.True);
        AtmosSolverChunk view = retained.Current;
        Assert.Multiple(() =>
        {
            Assert.That(() => view.IsAwake, Throws.InvalidOperationException);
            Assert.That(() => view.Get(Exposure), Throws.InvalidOperationException);
            Assert.That(retained.MoveNext(), Is.False);
            Assert.That(default(AtmosSolverChunks.Enumerator).MoveNext(), Is.False);
        });
    }

    [Test]
    public void TryGet_UntouchedRollbackField_ReturnsFalseAndLeavesTheStateHashAlone()
    {
        var untouched = ChunkField<float>.Register("tests/solver-chunk/try-get-untouched", rollback: true);
        using var looking = new AtmosWorld(new TestAtmosConfig());
        using var idle = new AtmosWorld(new TestAtmosConfig());
        var lookingSimulation = looking.CreateSimulation(2, 2, 2);
        var idleSimulation = idle.CreateSimulation(2, 2, 2);
        lookingSimulation.CreateAndRegisterChunk(default);
        idleSimulation.CreateAndRegisterChunk(default);
        bool found = true;
        bool has = true;
        FlatArray<float> values = new FlatArray<float>(new float[1]);

        looking.Solvers.Register(
            "tests/solver-chunk/try-get-untouched",
            context =>
            {
                var chunk = context.Chunks(lookingSimulation)[0];
                found = chunk.TryGet(untouched, out values);
                has = chunk.Has(untouched);
            });
        idle.Solvers.Register("tests/solver-chunk/try-get-untouched", _ => { });

        looking.Tick();
        idle.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.False);
            Assert.That(has, Is.False);
            Assert.That(values.Length, Is.Zero);
            Assert.That(
                lookingSimulation.TryGetChunkField(default, untouched, out _),
                Is.False);
            Assert.That(looking.ComputeStateHash(), Is.EqualTo(idle.ComputeStateHash()));
        });
    }

    [Test]
    public void TryGet_AfterGet_ViewsTheSameArrayWithChunkDimensions()
    {
        var perVoxel = ChunkField<float>.Register("tests/solver-chunk/try-get-per-voxel", rollback: true);
        var fixedLength = ChunkField<int>.Register("tests/solver-chunk/try-get-fixed", rollback: true, length: 3);
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 3, 4);
        simulation.CreateAndRegisterChunk(default);
        bool foundPerVoxel = false;
        bool foundFixed = false;
        bool hasPerVoxel = false;
        bool hasFixed = false;
        Int3 perVoxelDimensions = default;
        Int3 fixedDimensions = default;
        float viaGet = 0f;
        int viaTryGet = 0;

        world.Solvers.Register(
            "tests/solver-chunk/try-get-after-get",
            context =>
            {
                var chunk = context.Chunks(simulation)[0];
                chunk.Get(perVoxel)[new Int3(1, 2, 3)] = 4f;
                chunk.Get(fixedLength)[2] = 9;

                foundPerVoxel = chunk.TryGet(perVoxel, out var perVoxelView);
                foundFixed = chunk.TryGet(fixedLength, out var fixedView);
                hasPerVoxel = chunk.Has(perVoxel);
                hasFixed = chunk.Has(fixedLength);
                perVoxelDimensions = perVoxelView.Dimensions;
                fixedDimensions = fixedView.Dimensions;
                viaTryGet = fixedView[2];

                perVoxelView[new Int3(0, 1, 2)] = 7f;
                viaGet = chunk.Get(perVoxel)[new Int3(0, 1, 2)];
                fixedView[0] = 5;
                Assert.That(chunk.Get(fixedLength)[0], Is.EqualTo(5));
                Assert.That(chunk.Get(perVoxel)[new Int3(1, 2, 3)], Is.EqualTo(4f));
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(foundPerVoxel, Is.True);
            Assert.That(foundFixed, Is.True);
            Assert.That(hasPerVoxel, Is.True);
            Assert.That(hasFixed, Is.True);
            Assert.That(perVoxelDimensions, Is.EqualTo(new Int3(2, 3, 4)));
            Assert.That(fixedDimensions, Is.EqualTo(new Int3(3, 1, 1)));
            Assert.That(viaGet, Is.EqualTo(7f));
            Assert.That(viaTryGet, Is.EqualTo(9));
        });
    }

    [Test]
    public void TryGetAndHas_AfterTheTickOrOnDefault_Throw()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(1, 1, 1);
        simulation.CreateAndRegisterChunk(default);
        AtmosSolverChunk retained = default;

        world.Solvers.Register(
            "tests/solver-chunk/try-get-retained",
            context =>
            {
                retained = context.Chunks(simulation)[0];
                Assert.That(retained.Has(Exposure), Is.False);
                Assert.That(() => retained.TryGet<float>(null!, out _), Throws.TypeOf<ArgumentNullException>());
            });

        world.Tick();
        AtmosSolverChunk defaultChunk = default;

        Assert.Multiple(() =>
        {
            Assert.That(() => retained.TryGet(Exposure, out _), Throws.InvalidOperationException);
            Assert.That(() => retained.Has(Exposure), Throws.InvalidOperationException);
            Assert.That(() => defaultChunk.TryGet(Exposure, out _), Throws.InvalidOperationException);
            Assert.That(() => defaultChunk.Has(Exposure), Throws.InvalidOperationException);
        });
    }

    [Test]
    public void DefaultViews_Throw()
    {
        AtmosSolverChunk chunk = default;
        AtmosSolverChunks chunks = default;

        Assert.Multiple(() =>
        {
            Assert.That(() => chunk.Handle, Throws.InvalidOperationException);
            Assert.That(() => chunk.Get(Exposure).Length, Throws.InvalidOperationException);
            Assert.That(() => chunk.GetVoxelIndex(default), Throws.InvalidOperationException);
            Assert.That(() => chunk.GetVoxelPosition(0), Throws.InvalidOperationException);
            Assert.That(() => chunks.Count, Throws.InvalidOperationException);
            Assert.That(() => chunks.TryGet(default, out _), Throws.InvalidOperationException);
        });
    }

    [Test]
    public void Chunks_ForSimulationOutsideTheTick_Throws()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var otherWorld = new AtmosWorld(new TestAtmosConfig());
        world.CreateSimulation(1, 1, 1);
        var foreign = otherWorld.CreateSimulation(1, 1, 1);
        Exception? failure = null;

        world.Solvers.Register(
            "tests/solver-chunk/foreign",
            context =>
            {
                try
                {
                    context.Chunks(foreign);
                }
                catch (Exception exception)
                {
                    failure = exception;
                }
            });

        world.Tick();

        Assert.That(failure, Is.TypeOf<ArgumentException>());
    }

    [Test]
    public void TryGetChunk_ResolvesCartesianAndPortalNeighbors()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var station = world.CreateSimulation(1, 1, 1);
        var shuttle = world.CreateSimulation(2, 2, 1);
        var stationChunk = station.CreateAndRegisterChunk(default);
        var stationNeighbor = station.CreateAndRegisterChunk(Int3.PosX);
        var shuttleChunk = shuttle.CreateAndRegisterChunk(new Int3(3, 0, 0));
        station.SetChunkClassification(stationChunk, new VoxelClassification(1));
        station.SetChunkClassification(stationNeighbor, new VoxelClassification(1));
        shuttle.SetChunkClassification(shuttleChunk, new VoxelClassification(1));
        var source = station.GetCellRef(stationChunk, 0);
        var portalTarget = shuttle.GetCellRef(shuttleChunk, 3);
        world.CreatePortal(source, portalTarget, ExplicitLinkFlags.GasTransport);
        var resolved = new List<(AtmosSimulation Simulation, AtmosChunkHandle Handle, AtmosCellRef Cell)>();
        bool missingChunk = true;
        bool missingVoxel = true;

        world.Solvers.Register(
            "tests/solver-chunk/neighbors",
            context =>
            {
                foreach (var neighbor in context.Topology.GetNeighbors(source))
                {
                    Assert.That(context.TryGetChunk(neighbor.Cell, out var chunk), Is.True);
                    chunk.Get(Exposure)[neighbor.Cell.LocalVoxelIndex] = 5f;
                    resolved.Add((chunk.Simulation, chunk.Handle, chunk.GetCellRef(neighbor.Cell.LocalVoxelIndex)));
                }

                missingChunk = context.TryGetChunk(source with { Chunk = new AtmosChunkHandle(new Int3(9, 9, 9)) }, out _);
                missingVoxel = context.TryGetChunk(source with { LocalVoxelIndex = 1 }, out _);
            },
            AtmosNeighborSelection.All("tests/solver-chunk/neighbors-v1"));

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Count.EqualTo(2));
            Assert.That(
                resolved.Select(static item => item.Cell),
                Is.EquivalentTo(new[] { station.GetCellRef(stationNeighbor, 0), portalTarget }));

            Assert.That(resolved.Single(static item => item.Cell.LocalVoxelIndex == 3).Simulation, Is.SameAs(shuttle));
            Assert.That(shuttle.Dangerous().GetChunkField(shuttleChunk, Exposure)[3], Is.EqualTo(5f));
            Assert.That(missingChunk, Is.False);
            Assert.That(missingVoxel, Is.False);
        });
    }

    [Test]
    public void DangerousGetChunkField_SharesStorageWithSolverViews()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 1, 1);
        var handle = simulation.CreateAndRegisterChunk(default);
        simulation.Dangerous().GetChunkField(handle, Exposure)[new Int3(1, 0, 0)] = 3f;
        float seen = 0f;

        world.Solvers.Register(
            "tests/solver-chunk/shared",
            context =>
            {
                Assert.That(context.Chunks(simulation).TryGet(handle, out var chunk), Is.True);
                FlatArray<float> exposure = chunk.Get(Exposure);
                seen = exposure[new Int3(1, 0, 0)];
                exposure[0] = 11f;
            });

        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(seen, Is.EqualTo(3f));
            Assert.That(simulation.Dangerous().GetChunkField(handle, Exposure)[0], Is.EqualTo(11f));
            Assert.That(
                () => simulation.Dangerous().GetChunkField(new AtmosChunkHandle(Int3.PosY), Exposure),
                Throws.TypeOf<KeyNotFoundException>());
        });
    }

    [Test]
    public void RollbackFieldsWrittenThroughViews_RoundTripThroughCheckpoints()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var simulation = world.CreateSimulation(2, 2, 1);
        var handle = simulation.CreateAndRegisterChunk(default);

        world.Solvers.Register(
            "tests/solver-chunk/rollback",
            context =>
            {
                foreach (var chunk in context.Chunks(simulation))
                {
                    chunk.Get(Counters)[1]++;
                    chunk.Get(Exposure)[2] += 0.5f;
                    chunk.Get(Scratch)[0]++;
                }
            });

        world.Tick();
        var checkpoint = world.CaptureCheckpoint();
        world.Tick();
        world.Tick();
        Assert.That(simulation.Dangerous().GetChunkField(handle, Counters)[1], Is.EqualTo(3));

        world.RestoreCheckpoint(checkpoint);

        Assert.Multiple(() =>
        {
            Assert.That(simulation.Dangerous().GetChunkField(handle, Counters)[1], Is.EqualTo(1));
            Assert.That(simulation.Dangerous().GetChunkField(handle, Exposure)[2], Is.EqualTo(0.5f));
            Assert.That(simulation.Dangerous().GetChunkField(handle, Scratch)[0], Is.Zero);
            Assert.That(world.ComputeStateHash(), Is.EqualTo(checkpoint.ComputeStateHash()));
        });

        world.Tick();
        Assert.That(simulation.Dangerous().GetChunkField(handle, Counters)[1], Is.EqualTo(2));
    }
}