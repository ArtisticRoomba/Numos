using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Testing;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     Static chunks that no source can reach skip the sweeps. The skip must change no bit anywhere.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EulerStaticChunkTests
{
    [TearDown]
    public void RestoreSwitches()
    {
        EulerFlowSolver.SkipStaticChunks = true;
    }

    private const int ChunkSize = 4;
    private const int FlatSize = 16;
    private const int FlatGridSize = 6;
    private const int DoorY = 8;
    private const int LineLength = 70;
    private const int HotStart = 30;
    private const int Ticks = 12;
    private const float Temperature = 293f;
    private const float HotTemperature = 400f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;
    private const float LowRoomPressure = 500f;
    private static readonly Int3 LowRoom = new(5, 5, 0);

    [Test]
    public void UniformGrid_IsNotSweptLeftBitwiseAloneAndFallsAsleepOnSchedule()
    {
        const int chunkCount = 3;
        var config = CreateConfig(48);
        config.WithGasTransport(t => new(t) { SleepDelay = 0.25f, SleepEpsilon = 3.5f });
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, ChunkSize, out var first);
        var chunks = new List<AtmosChunkHandle> { first };
        for (int index = 1; index < chunkCount; index++)
            chunks.Add(SimTestHelpers.CreateOpenChunk(simulation, index * Int3.PosX));

        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        foreach (var chunk in chunks)
            Fill(simulation, chunk, moles, 0f, Temperature);

        ulong before = GasDigest(simulation, chunks);
        simulation.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Zero, "no chunk is swept");
            Assert.That(GasDigest(simulation, chunks), Is.EqualTo(before), "gas untouched");
            Assert.That(chunks.All(chunk => simulation.GetChunkSnapshot(chunk).IsAwake), Is.True, "awake after one tick");
        });

        const int sleepDelayTicks = 5;
        for (int tick = 2; tick <= sleepDelayTicks; tick++)
            simulation.Tick();

        Assert.That(chunks.All(chunk => simulation.GetChunkSnapshot(chunk).IsAwake), Is.True, "awake at the threshold");
        simulation.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(chunks.All(chunk => !simulation.GetChunkSnapshot(chunk).IsAwake), Is.True, "asleep after the threshold");
            Assert.That(GasDigest(simulation, chunks), Is.EqualTo(before), "gas untouched");
        });
    }

    /// <summary>
    ///     A recorded host momentum write has to advance the chunk's revision. The static test keys its stored
    ///     interior pass on that revision, so without it the awake chunk stays skipped and never moves.
    /// </summary>
    /// <remarks>
    ///     Only <c>euler-flow</c> runs, so no other stage writes the chunk and hides the bug.
    /// </remarks>
    [Test]
    public void HostMomentumWrite_StartsAStaticAwakeChunkWithoutAWake()
    {
        var config = CreateConfig(48);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, ChunkSize, out var chunk);
        foreach (var step in simulation.World.Solvers.Steps.ToArray())
        {
            if (step.Name != NumosStages.EulerFlow)
                simulation.World.Solvers.SetEnabled(step.Name, false);
        }

        Fill(simulation, chunk, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), 0f, Temperature);
        ushort voxel = (ushort)SimTestHelpers.Index(1, 1, 1, ChunkSize, ChunkSize);

        // The first write creates the momentum storage, which advances the revision on its own. The write under test
        // has to find the storage already there.
        simulation.SetChunkData(chunk, EulerMomentum.Fields.X, voxel, 0f);
        simulation.Tick();
        Assert.Multiple(() =>
        {
            Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "the resting chunk is skipped");
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Zero, "no chunk is swept");
            Assert.That(simulation.GetChunkSnapshot(chunk).IsAwake, Is.True, "awake");
        });

        ulong before = GasDigest(simulation, [chunk]);
        simulation.SetChunkData(chunk, EulerMomentum.Fields.X, voxel, 0.5f);
        simulation.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(EulerFlowSolver.LastSkippedCount, Is.Zero, "the written chunk is swept");
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0), "substeps");
            Assert.That(GasDigest(simulation, [chunk]), Is.Not.EqualTo(before), "the gas moved");
        });
    }

    /// <summary>
    ///     A pulse at one end of a long line and a hotter, faster sea at the other. The chunks far from both are
    ///     skipped. The hot sea has the highest sound speed, so the shared time step shows whether skipped chunks
    ///     still count. Diffusion is on and chunks sleep during the run, so the hash covers both.
    /// </summary>
    [TestCase(1)]
    [TestCase(1 << 16)]
    [TestCase(null)]
    public void SkippingStaticChunks_ChangesNoBitInAnyTick(int? workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var skipping = CreateLine();
        using var sweeping = CreateLine();
        int skippedTotal = 0;
        for (int tick = 1; tick <= Ticks; tick++)
        {
            EulerFlowSolver.SkipStaticChunks = true;
            skipping.Tick();
            skippedTotal += EulerFlowSolver.LastSkippedCount;
            EulerFlowSolver.SkipStaticChunks = false;
            sweeping.Tick();
            Assert.Multiple(() =>
            {
                Assert.That(
                    skipping.GetLastFlowDiagnostics(),
                    Is.EqualTo(sweeping.GetLastFlowDiagnostics()),
                    $"diagnostics, tick {tick}");

                Assert.That(
                    skipping.CaptureCheckpoint().ComputeStateHash(),
                    Is.EqualTo(sweeping.CaptureCheckpoint().ComputeStateHash()),
                    $"state hash, tick {tick}");
            });
        }

        TestContext.Out.WriteLine($"chunks skipped over {Ticks} ticks: {skippedTotal}");
        Assert.That(skippedTotal, Is.GreaterThan(0), "the comparison skipped nothing");
    }

    [Test]
    public void SkippedChunksOutsideEveryReach_AreExactlyTheOnesBeyondTheBound()
    {
        // 48 substeps, 4-cell chunks: R = ceil(50 / 4) = 13 on every axis.
        // The pulse chunk is 0 and the hot sea starts at 30.
        using var simulation = CreateLine();
        simulation.Tick();
        int skipped = EulerFlowSolver.LastSkippedCount;
        // Skipped: chunks 14 and 15 (more than 13 from chunk 0 and from 29) and chunks 44 to 69 (more than 13 from 30).
        Assert.That(skipped, Is.EqualTo(28));
    }

    [TestCase(int.MaxValue)]
    [TestCase(int.MaxValue - 1)]
    public void Reach_MaximumSubstepCapsIncludeTheAdjacentChunk(int cap)
    {
        var config = SimTestHelpers.CreateEulerConfig(new EulerFlowConfig { MaxSubstepsPerSecond = cap });
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, 1, 1, out var source);
        var next = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        SimTestHelpers.FillRoom(simulation, source, ambient, Temperature);
        SimTestHelpers.FillRoom(simulation, next, ambient, Temperature);
        simulation.AddGasToVoxel(source, 1, 0, 0, SimTestHelpers.EulerAirGasName, 0.5f * ambient, Temperature);
        int tickRate = simulation.World.TickRate;
        simulation.World.Solvers.SetInterval(NumosStages.EulerFlow, tickRate);

        for (int tick = 0; tick < tickRate; tick++)
            simulation.Tick();

        Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Positive);
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.Zero);
    }

    [Test]
    public void Reach_OverlappingBoundedSourcesReachBeyondTheFirstBox()
    {
        const int chunkCount = 4;
        var config = CreateConfig(1);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, ChunkSize, out var first);
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int index = 0; index < chunkCount; index++)
        {
            var chunk = index == 0 ? first : SimTestHelpers.CreateOpenChunk(simulation, index * Int3.PosX);
            Fill(simulation, chunk, ambient, 0f, Temperature);
            if (index < 2)
                simulation.AddGasToVoxel(chunk, 1, 1, 1, SimTestHelpers.EulerAirGasName, 0.5f * ambient, Temperature);
        }

        simulation.Tick();

        // Each box extends one chunk along X. Source 0 visits source 1, whose box also covers chunk 2.
        Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(1), "only chunk 3 lies outside both boxes");
    }

    [TestCase(1, 2)]
    [TestCase(0, 1)]
    public void Reach_ExpandsOnlyFromNewlyWokenSources(int cap, int expectedSkipped)
    {
        const int width = 4;
        const int height = 2;
        const int chunkCount = 8;
        var config = SimTestHelpers.CreateEulerConfig(
            new EulerFlowConfig { MaxSubstepsPerSecond = cap * 20, WakePressureDelta = 0f });
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        float step = SimTestHelpers.MolesFor(config, Atmosphere + 0.03125f, Temperature);
        AtmosFlowDiagnostics? referenceDiagnostics = null;
        ulong? referenceHash = null;

        foreach (var (skip, workers) in new[] { (false, 1), (true, 1), (true, 4) })
        {
            using var workerScope = new AtmosWorkerCountScope(workers);
            EulerFlowSolver.SkipStaticChunks = skip;
            using var simulation = SimTestHelpers.CreateEulerSimulation(config, width, height, 1, out var source);
            var chunks = new AtmosChunkHandle[chunkCount];
            chunks[0] = source;
            for (int index = 0; index < chunkCount; index++)
            {
                if (index > 0)
                    chunks[index] = SimTestHelpers.CreateOpenChunk(simulation, new Int3(index, 0, 0));

                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    float moles = index == 0 && x == 1 ? 1.5f * ambient :
                        index is 2 or 4 && x == 0 ? step : ambient;
                    simulation.AddGasToVoxel(chunks[index], x, y, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);
                    if (index == chunkCount - 1 && x == 0)
                        simulation.SetVoxelBlockedFaces(chunks[index], x, y, 0, VoxelFaces.NegX);
                }
            }

            simulation.SleepChunk(chunks[2]);
            simulation.SleepChunk(chunks[4]);
            Assert.That(simulation.GetChunkSnapshot(chunks[2]).IsAwake, Is.False);
            Assert.That(simulation.GetChunkSnapshot(chunks[4]).IsAwake, Is.False);

            // The pressure steps pass the static check on chunks 1 and 3. Their resting scans wake
            // chunks 2 and 4, so each extends the bounded search by one source box.
            simulation.Tick();

            Assert.That(simulation.GetChunkSnapshot(chunks[2]).IsAwake, Is.True);
            Assert.That(simulation.GetChunkSnapshot(chunks[4]).IsAwake, Is.True);
            if (skip)
                Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(expectedSkipped));

            var diagnostics = simulation.GetLastFlowDiagnostics();
            if (cap > 0)
                Assert.That(diagnostics.Substeps, Is.EqualTo(cap));

            ulong hash = simulation.CaptureCheckpoint().ComputeStateHash();
            referenceDiagnostics ??= diagnostics;
            referenceHash ??= hash;
            Assert.That(diagnostics, Is.EqualTo(referenceDiagnostics.Value));
            Assert.That(hash, Is.EqualTo(referenceHash.Value));
        }
    }

    /// <summary>
    ///     An open 6x6 grid of flat 16x16x1 chunks, one disturbed. Each axis has its own reach, so the one-voxel Z
    ///     axis does not widen the box: at 20 Hz the cap is 16 substeps and <c>R = ceil(18 / 16) = 2</c>, at 960 Hz
    ///     it is 6 and <c>R = ceil(8 / 16) = 1</c>. The disturbed chunk is (1, 1), so the box holds 4x4 or 3x3 chunks.
    /// </summary>
    [TestCase(SimTestHelpers.PinnedTickRate, 20)]
    [TestCase(960, 27)]
    public void FlatOpenGrid_SkipsChunksOutsideThePerAxisBoxAndChangesNoBit(int tickRate, int expectedSkipped)
    {
        List<int> skipped = CompareSkipWithSweep(() => CreateFlatGrid(tickRate, walls: false, door: false), tickRate);
        Assert.That(skipped[0], Is.EqualTo(expectedSkipped), "skipped on the first call");
    }

    /// <summary>
    ///     The flat grid with every chunk sealed into its own room. No signal can leave the disturbed room, so the
    ///     reach search stops at its walls and every other room is skipped on every call.
    /// </summary>
    [TestCase(SimTestHelpers.PinnedTickRate)]
    [TestCase(960)]
    public void SealedRooms_SkipEveryRoomButTheDisturbedOneAndChangeNoBit(int tickRate)
    {
        List<int> skipped = CompareSkipWithSweep(() => CreateFlatGrid(tickRate, walls: true, door: false), tickRate);
        Assert.That(skipped, Is.All.EqualTo(FlatGridSize * FlatGridSize - 1));
    }

    /// <summary>
    ///     The sealed rooms with a one-voxel door from the disturbed room into chunk (2, 1). The search crosses the
    ///     door, so that room is swept from the first call.
    /// </summary>
    [TestCase(SimTestHelpers.PinnedTickRate)]
    [TestCase(960)]
    public void SealedRoomsWithADoor_SweepTheRoomBehindTheDoorAndChangeNoBit(int tickRate)
    {
        List<int> skipped = CompareSkipWithSweep(() => CreateFlatGrid(tickRate, walls: true, door: true), tickRate);
        Assert.That(skipped[0], Is.EqualTo(FlatGridSize * FlatGridSize - 2), "skipped on the first call");
    }

    /// <summary>
    ///     A 3x3x3 grid of 8^3 chunks, one corner disturbed. The cap is 6 substeps at 20 Hz and 2 at 960 Hz, so the
    ///     box is one chunk on each axis, and the stage sweeps 8 chunks.
    /// </summary>
    [TestCase(SimTestHelpers.PinnedTickRate)]
    [TestCase(960)]
    public void CubeGrid_SkipsChunksOutsideTheBoxAndChangesNoBit(int tickRate)
    {
        List<int> skipped = CompareSkipWithSweep(() => CreateCubeGrid(tickRate), tickRate);
        Assert.That(skipped[0], Is.EqualTo(19), "skipped on the first call");
    }

    [Test]
    public void TwoGasesAtEqualPressure_AreNotStaticAndKeepMixing()
    {
        const int width = 4;
        var config = CreateConfig(48);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, width, 2, 2, out var left);
        var right = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        foreach (var (chunk, gas) in new[] { (left, SimTestHelpers.EulerAirGasName), (right, SimTestHelpers.EulerUnitGasName) })
        {
            for (int z = 0; z < 2; z++)
            for (int y = 0; y < 2; y++)
            for (int x = 0; x < width; x++)
                simulation.AddGasToVoxel(chunk, x, y, z, gas, moles, Temperature);
        }

        for (int tick = 0; tick < 5; tick++)
        {
            simulation.Tick();
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0), $"swept on tick {tick + 1}");
        }

        var rightSnapshot = simulation.GetChunkSnapshot(right);
        Assert.That(SimTestHelpers.Moles(rightSnapshot, SimTestHelpers.EulerAirGasId, 0), Is.GreaterThan(0f), "air crossed the face");
    }

    [Test]
    public void GasNextToVoid_IsNeverStatic()
    {
        const int length = 6;
        var config = CreateConfig(48);
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, length, 1, 1, out var chunk);
        simulation.SetVoxelClassification(chunk, length - 1, 0, 0, VoxelClassification.RoomVoid);
        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int x = 0; x < length - 1; x++)
            simulation.AddGasToVoxel(chunk, x, 0, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);

        double previous = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(chunk));
        for (int tick = 0; tick < 5; tick++)
        {
            simulation.Tick();
            double total = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(chunk));
            Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0), $"swept on tick {tick + 1}");
            Assert.That(total, Is.LessThan(previous), $"gas drained on tick {tick + 1}");
            previous = total;
        }
    }

    /// <summary>
    ///     A void voxel behind a blocked face drains nothing. Thus it must not keep a uniform chunk from being static,
    ///     inside the chunk or across a chunk face. Clearing the mask advances the chunk version, so a void pass stored
    ///     at the blocked state runs again.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void VoidBehindABlockedFace_DoesNotStopAStaticChunk(bool acrossChunkFace)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        var dimensions = new Int3(3, 1, 1);
        using var world = new EulerTestWorld(config, dimensions);
        var chunk = world.AddChunk(default);
        int lastAir = acrossChunkFace ? 2 : 1;
        if (acrossChunkFace)
            world.AddChunk(Int3.PosX, VoxelClassification.RoomVoid);
        else
            world.Simulation.SetVoxelClassification(chunk, 2, 0, 0, VoxelClassification.RoomVoid);

        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int x = 0; x <= lastAir; x++)
            world.Simulation.AddGasToVoxel(chunk, x, 0, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);

        EulerStaticChunk.InteriorPass interior = default;

        bool Static()
        {
            bool result = false;
            world.Run(context => result = EulerStaticChunk.IsStatic(
                EulerTestWorld.Chunk(context, default),
                context,
                ref interior,
                out _,
                out _));

            return result;
        }

        bool openToVoid = Static();
        world.Simulation.SetVoxelBlockedFaces(chunk, lastAir, 0, 0, VoxelFaces.PosX);
        bool blocked = Static();
        world.Simulation.SetVoxelBlockedFaces(chunk, lastAir, 0, 0, VoxelFaces.None);
        bool reopened = Static();

        Assert.Multiple(() =>
        {
            Assert.That(openToVoid, Is.False, "an open face into void");
            Assert.That(blocked, Is.True, "the only face into void is blocked");
            Assert.That(reopened, Is.False, "the mask is cleared again");
        });
    }

    /// <summary>
    ///     The restricted faces that <see cref="CreateRestrictedRoom" /> puts into two chunks of air at rest.
    /// </summary>
    public enum RestrictedFaceScene
    {
        /// <summary>
        ///     One voxel with permeability 0.1, so its six faces have <c>k = 2/11</c>.
        /// </summary>
        PorousVoxel,

        /// <summary>
        ///     Two neighbouring voxels with permeability 0.1, so the face between them has <c>k = 0.1</c>.
        /// </summary>
        PorousPair,

        /// <summary>
        ///     One mask bit between two air voxels, so every other face of the chunk is a restricted face with
        ///     <c>k = 1</c>.
        /// </summary>
        BlockedFace,

        /// <summary>
        ///     A voxel with permeability 0.1 on each side of the chunk face.
        /// </summary>
        PorousAtChunkEdge,

        /// <summary>
        ///     A void voxel whose air neighbours block their faces toward it. One of them has permeability 0.1.
        /// </summary>
        BlockedTowardVoid
    }

    /// <summary>
    ///     A sweep over uniform air at rest keeps every bit when the chunk has restricted faces. A partly open face
    ///     adds an open part and a wall part of normal momentum. The sum must have the bits of <c>p·A</c>, the rate of
    ///     an open face. The sum <c>p·(k·A) + p·((1 − k)·A)</c> missed it by an ulp at some pressures, which gave a
    ///     voxel next to an open face momentum from nothing. The velocity floor is off, so that momentum would stay.
    /// </summary>
    [Test]
    public void UniformAirAtRest_KeepsEveryBitAcrossRestrictedFaces([Values] RestrictedFaceScene scene)
    {
        EulerFlowSolver.SkipStaticChunks = false;
        foreach (float pressure in RestPressures)
        {
            using var simulation = CreateRestrictedRoom(CreateRestConfig(velocityFloor: 0f), scene, pressure, out var chunks);
            ulong before = GasDigest(simulation, chunks);
            for (int tick = 1; tick <= 40; tick++)
            {
                simulation.Tick();
                Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0), $"swept at {pressure} Pa, tick {tick}");
            }

            Assert.Multiple(() =>
            {
                Assert.That(GasDigest(simulation, chunks), Is.EqualTo(before), $"gas at {pressure} Pa");
                AssertAtRest(simulation, chunks, $"{pressure} Pa");
            });
        }
    }

    /// <summary>
    ///     Skipping the static chunks of a room with restricted faces changes no bit. The skipping copy never sweeps
    ///     the room, so the hashes differ if a sweep over resting gas moves any bit. A separate chunk with a lump of
    ///     gas keeps <c>euler-flow</c> sweeping in both copies. Without it, the stage does not advance its own state in
    ///     the skipping copy.
    /// </summary>
    [Test]
    public void RestrictedFacesAtRest_SkipAndSweepGiveTheSameState([Values] RestrictedFaceScene scene)
    {
        foreach (float pressure in RestPressures)
        {
            using var skipping = CreateRestrictedRoomBesideALump(scene, pressure);
            using var sweeping = CreateRestrictedRoomBesideALump(scene, pressure);
            for (int tick = 1; tick <= 20; tick++)
            {
                EulerFlowSolver.SkipStaticChunks = true;
                skipping.Tick();
                int skipped = EulerFlowSolver.LastSkippedCount;
                EulerFlowSolver.SkipStaticChunks = false;
                sweeping.Tick();
                Assert.Multiple(() =>
                {
                    Assert.That(skipped, Is.EqualTo(2), $"both room chunks skipped at {pressure} Pa, tick {tick}");
                    Assert.That(
                        skipping.GetLastFlowDiagnostics().Substeps,
                        Is.GreaterThan(0),
                        $"the lump is swept at {pressure} Pa, tick {tick}");

                    Assert.That(
                        skipping.CaptureCheckpoint().ComputeStateHash(),
                        Is.EqualTo(sweeping.CaptureCheckpoint().ComputeStateHash()),
                        $"state hash at {pressure} Pa, tick {tick}");
                });
            }
        }
    }

    /// <summary>
    ///     A momentum below the velocity floor next to the restricted faces makes its chunk sweep once. The motion is
    ///     too small to move a bit of the gas, and the floor stops it. Thus both chunks are static again on the next
    ///     tick. The floor is low, so the momentum that a porous face could give resting gas stays above it and keeps
    ///     the chunk moving.
    /// </summary>
    [Test]
    public void TinyDisturbanceNextToRestrictedFaces_SettlesBackToStatic([Values] RestrictedFaceScene scene)
    {
        foreach (float pressure in RestPressures)
        {
            using var simulation = CreateRestrictedRoom(CreateRestConfig(velocityFloor: 1e-6f), scene, pressure, out var chunks);
            ushort voxel = (ushort)SimTestHelpers.Index(RestrictedVoxel.X, RestrictedVoxel.Y, RestrictedVoxel.Z, ChunkSize, ChunkSize);
            simulation.Tick();
            ulong before = GasDigest(simulation, chunks);
            simulation.SetChunkData(chunks[0], EulerMomentum.Fields.Y, voxel, 1e-8f);
            simulation.Tick();
            Assert.That(EulerFlowSolver.LastSkippedCount, Is.LessThan(2), $"the disturbed chunk is swept at {pressure} Pa");

            for (int tick = 0; tick < 10; tick++)
            {
                simulation.Tick();
                Assert.That(EulerFlowSolver.LastSkippedCount, Is.EqualTo(2), $"static again at {pressure} Pa, tick {tick}");
            }

            Assert.Multiple(() =>
            {
                Assert.That(GasDigest(simulation, chunks), Is.EqualTo(before), $"gas at {pressure} Pa");
                AssertAtRest(simulation, chunks, $"{pressure} Pa");
            });
        }
    }

    /// <summary>
    ///     At 960 Hz <c>euler-flow</c> runs alone on tick 32, and the gas stages run after it on tick 48. A stage
    ///     advances only the revisions of the chunks it writes, so on both ticks only the swept chunk moves.
    /// </summary>
    [Test]
    public void SkippedChunks_KeepTheirRevisions_OnTheEulerAndTheGasStageTicks()
    {
        using var simulation = CreateFlatGrid(960, walls: true, door: false);
        AtmosChunkHandle[] chunks = simulation.GetChunkHandles();
        var disturbed = new Int3(1, 1, 0);
        TickTo(simulation, 16);
        AtmosChunkVersion[] beforeEuler = Versions(simulation, chunks);
        TickTo(simulation, 32);
        int skipped = EulerFlowSolver.LastSkippedCount;
        AtmosChunkVersion[] afterEuler = Versions(simulation, chunks);
        TickTo(simulation, 48);
        AtmosChunkVersion[] afterGas = Versions(simulation, chunks);

        Assert.Multiple(() =>
        {
            Assert.That(skipped, Is.EqualTo(FlatGridSize * FlatGridSize - 1), "every sealed room is skipped");
            Assert.That(chunks.All(chunk => simulation.GetChunkSnapshot(chunk).IsAwake), Is.True, "nothing sleeps");
            for (int index = 0; index < chunks.Length; index++)
            {
                bool swept = chunks[index].Position == disturbed;
                Assert.That(
                    afterEuler[index] != beforeEuler[index],
                    Is.EqualTo(swept),
                    $"revision of {chunks[index].Position} on the euler-flow tick");

                Assert.That(
                    afterGas[index] != afterEuler[index],
                    Is.EqualTo(swept),
                    $"revision of {chunks[index].Position} on the gas stage tick");
            }
        });
    }

    /// <summary>
    ///     Advances a chunk's revision and leaves its state as it is, through a writer that counts one voxel as
    ///     written. A chunk with a vacuum voxel clears it to vacuum again. Any other chunk sets the state of its first
    ///     air voxel to what it holds: the same moles, and <c>U = T · C</c>. It sums <c>C</c> in double as the commit
    ///     does, so <c>U / C</c> rounds back to <c>T</c>.
    /// </summary>
    /// <returns><see langword="false" /> for a chunk with no air voxel, which keeps its revision.</returns>
    private static bool MarkChanged(AtmosSolverChunk chunk, AtmosConfigSnapshot config)
    {
        int vacuum = chunk.IsVacuum.IndexOf(true);
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        if (vacuum < 0 && activeAir.IsEmpty)
            return false;

        AtmosChunkWriter writer = chunk.BeginWrite([]);
        if (vacuum >= 0)
        {
            writer.ClearToVacuum((ushort)vacuum);
            writer.Complete();
            return true;
        }

        ushort voxel = activeAir[0];
        int columns = chunk.ColumnCount;
        var rows = new float[]?[columns];
        double heatCapacity = 0d;
        for (int column = 0; column < columns; column++)
        {
            rows[column] = chunk.ColumnMoles(column).ToArray();
            float moles = rows[column]![voxel];
            if (moles > 0f)
                heatCapacity += (double)moles * config.GetMolarHeatCapacityAtConstantVolume(chunk.GetColumnGasId(column));
        }

        var energy = new double[chunk.VoxelCount];
        energy[voxel] = chunk.Temperature[voxel] * heatCapacity;
        writer.SetState(0, 1, GasRows.Columns(rows, GasKey.Column), energy);
        writer.Complete();
        return true;
    }

    /// <summary>
    ///     The stage reuses a chunk's static test while its revision holds. A custom stage right after
    ///     <c>euler-flow</c> advances every chunk's revision on every call, so that copy rescans every chunk.
    ///     The two must agree bit for bit over 3 s of the default 960 Hz pipeline. During that time, rooms fall asleep
    ///     and vacuum cleanup empties a low-pressure room.
    /// </summary>
    /// <remarks>
    ///     The reuse is exact only if <c>euler-flow</c> marks every chunk it writes. So after every call, any chunk
    ///     whose snapshot changed since the call before must also have a new revision. The settle period is 32
    ///     ticks, so settle passes also land on ticks where <c>euler-flow</c> runs alone.
    /// </remarks>
    [Test]
    public void ReusedStaticTest_MatchesARescanOnEveryCall()
    {
        using var reusing = CreateStation();
        using var rescanning = CreateStation();
        int visited = 0;
        int marked = 0;
        rescanning.World.Solvers.Register(
            "test/mark-every-chunk",
            context =>
            {
                foreach (var simulation in context.Simulations)
                {
                    foreach (var chunk in context.Chunks(simulation))
                    {
                        visited++;
                        marked += MarkChanged(chunk, context.Config) ? 1 : 0;
                    }
                }
            },
            after: NumosStages.EulerFlow,
            interval: 16);

        AtmosChunkHandle[] chunks = reusing.GetChunkHandles();
        AtmosChunkSnapshot[] previous = chunks.Select(chunk => reusing.GetChunkSnapshot(chunk)).ToArray();
        int calls = 0;
        int heldRevisions = 0;
        int skippedTotal = 0;
        for (int tick = 1; tick <= 3 * 960; tick++)
        {
            EulerFlowSolver.LastSkippedCount = -1;
            reusing.Tick();
            int reusedSkips = EulerFlowSolver.LastSkippedCount;
            EulerFlowSolver.LastSkippedCount = -1;
            rescanning.Tick();
            int rescannedSkips = EulerFlowSolver.LastSkippedCount;
            if (reusedSkips < 0 && rescannedSkips < 0)
                continue;

            calls++;
            skippedTotal += reusedSkips;
            var current = chunks.Select(chunk => reusing.GetChunkSnapshot(chunk)).ToArray();
            for (int index = 0; index < chunks.Length; index++)
            {
                bool held = current[index].Version == previous[index].Version;
                if (held && current[index].IsAwake)
                    heldRevisions++;

                if (held)
                {
                    Assert.That(
                        SnapshotDigest(current[index]),
                        Is.EqualTo(SnapshotDigest(previous[index])),
                        $"{chunks[index].Position} changed without a new revision, tick {tick}");
                }
            }

            previous = current;
            Assert.Multiple(() =>
            {
                Assert.That(reusedSkips, Is.EqualTo(rescannedSkips), $"skipped count, tick {tick}");
                Assert.That(
                    reusing.GetLastFlowDiagnostics(),
                    Is.EqualTo(rescanning.GetLastFlowDiagnostics()),
                    $"diagnostics, tick {tick}");

                Assert.That(
                    reusing.CaptureCheckpoint().ComputeStateHash(),
                    Is.EqualTo(rescanning.CaptureCheckpoint().ComputeStateHash()),
                    $"state hash, tick {tick}");
            });
        }

        int asleep = previous.Count(snapshot => !snapshot.IsAwake);
        double lowRoomMoles = SimTestHelpers.TotalMoles(previous[Array.FindIndex(chunks, chunk => chunk.Position == LowRoom)]);
        TestContext.Out.WriteLine($"calls: {calls}, skipped: {skippedTotal}, awake revisions held: {heldRevisions}, asleep: {asleep}");
        Assert.Multiple(() =>
        {
            Assert.That(calls, Is.EqualTo(3 * 60), "euler-flow calls");
            Assert.That(skippedTotal, Is.GreaterThan(0), "the comparison skipped nothing");
            Assert.That(heldRevisions, Is.GreaterThan(0), "no static test was reused");
            Assert.That(asleep, Is.InRange(1, chunks.Length - 1), "some rooms sleep and some stay awake");
            Assert.That(marked, Is.EqualTo(visited), "the rescanning world marked every chunk");
            Assert.That(lowRoomMoles, Is.Zero, "vacuum cleanup emptied the low-pressure room");
        });
    }

    /// <summary>
    ///     A chunk that <c>euler-flow</c> skips as static on tick 48 is then emptied by <c>vacuum-cleanup</c>, which
    ///     runs on the same tick. Its sleep timer stays at zero, so only the cleanup can advance its revision.
    /// </summary>
    [Test]
    public void VacuumCleanupOfASkippedChunk_AdvancesItsRevision()
    {
        var config = CreateConfig(16, settlePeriod: 1f / 30f);
        config.WithGasTransport(t => new(t) { VacuumThreshold = LowRoomPressure * 2f });
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, 1, out var chunk, tickRate: 960);
        float moles = SimTestHelpers.MolesFor(config, LowRoomPressure, Temperature);
        for (int y = 0; y < ChunkSize; y++)
        for (int x = 0; x < ChunkSize; x++)
            simulation.AddGasToVoxel(chunk, x, y, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);

        TickTo(simulation, 47);
        var before = simulation.GetChunkSnapshot(chunk);
        TickTo(simulation, 48);
        int skipped = EulerFlowSolver.LastSkippedCount;
        var after = simulation.GetChunkSnapshot(chunk);

        Assert.Multiple(() =>
        {
            Assert.That(skipped, Is.EqualTo(1), "the chunk is skipped as static");
            Assert.That(SimTestHelpers.TotalMoles(before), Is.GreaterThan(0f), "gas before vacuum-cleanup runs");
            Assert.That(SimTestHelpers.TotalMoles(after), Is.Zero, "emptied by vacuum-cleanup");
            Assert.That(after.SleepTimer(), Is.EqualTo(before.SleepTimer()), "sleep timer");
            Assert.That(after.Version, Is.Not.EqualTo(before.Version), "revision");
        });
    }

    /// <summary>
    ///     A direct temperature write marks a static chunk changed. The next call, with no stage between, must
    ///     test the chunk again and sweep it rather than reuse the pass from the call before.
    /// </summary>
    [Test]
    public void ExternalWriteBetweenEulerCalls_MakesTheChunkNonStatic()
    {
        using var skipping = CreateFlatGrid(960, walls: true, door: false);
        using var sweeping = CreateFlatGrid(960, walls: true, door: false);
        var target = skipping.GetChunkHandles().Single(chunk => chunk.Position == new Int3(4, 4, 0));
        foreach (var simulation in new[] { skipping, sweeping })
        {
            EulerFlowSolver.SkipStaticChunks = ReferenceEquals(simulation, skipping);
            TickTo(simulation, 31);
            simulation.SetVoxelTemperature(target, 5, 5, 0, HotTemperature);
        }

        EulerFlowSolver.SkipStaticChunks = true;
        skipping.Tick();
        int skipped = EulerFlowSolver.LastSkippedCount;
        EulerFlowSolver.SkipStaticChunks = false;
        sweeping.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(skipping.TickCount, Is.EqualTo(32), "tick 32 runs euler-flow alone");
            Assert.That(skipped, Is.EqualTo(FlatGridSize * FlatGridSize - 2), "the written room is swept");
            Assert.That(
                skipping.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(sweeping.CaptureCheckpoint().ComputeStateHash()),
                "state hash");
        });
    }

    /// <summary>
    ///     A custom stage writes momentum in place into a static room that already has zeroed momentum storage. An
    ///     in-place field write does not advance the revision. The next <c>euler-flow</c> call must still sweep the
    ///     room, so the static test cannot reuse its cached pass for the momentum.
    /// </summary>
    [Test]
    public void MomentumWrittenByACustomStage_MakesTheChunkNonStatic()
    {
        using var skipping = CreateFlatGrid(960, walls: true, door: false);
        using var sweeping = CreateFlatGrid(960, walls: true, door: false);
        var target = skipping.GetChunkHandles().Single(chunk => chunk.Position == new Int3(4, 4, 0));
        foreach (var simulation in new[] { skipping, sweeping })
        {
            EulerFlowSolver.SkipStaticChunks = ReferenceEquals(simulation, skipping);
            simulation.SetChunkData(target, EulerMomentum.Fields.X, 0, 0f);
            TickTo(simulation, 30);
            simulation.World.Solvers.Register(
                "test/push",
                context =>
                {
                    if (context.TickCount != 31)
                        return;

                    foreach (var each in context.Simulations)
                    {
                        if (context.Chunks(each).TryGet(target, out var chunk) &&
                            chunk.TryGet(EulerMomentum.Fields.X, out var momentum))
                            momentum[5 + 5 * FlatSize] = 1f;
                    }
                });

            TickTo(simulation, 31);
        }

        EulerFlowSolver.SkipStaticChunks = true;
        skipping.Tick();
        int skipped = EulerFlowSolver.LastSkippedCount;
        EulerFlowSolver.SkipStaticChunks = false;
        sweeping.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(skipping.TickCount, Is.EqualTo(32), "tick 32 runs euler-flow alone");
            Assert.That(skipped, Is.EqualTo(FlatGridSize * FlatGridSize - 2), "the pushed room is swept");
            Assert.That(
                skipping.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(sweeping.CaptureCheckpoint().ComputeStateHash()),
                "state hash");
        });
    }

    /// <summary>
    ///     The flat grid at 960 Hz with the default pipeline and sleep on. Columns 0 to 2 are open into each other
    ///     and columns 3 to 5 are sealed rooms. Chunk (1, 1) holds the pressure block, so the open side stays awake
    ///     and the sealed rooms fall asleep after <see cref="Numos.Solvers.Transport.GasTransportConfig.SleepDelay" />.
    ///     The sealed room at <see cref="LowRoom" /> has a gas pressure less than the vacuum threshold.
    /// </summary>
    private static AtmosSimulation CreateStation()
    {
        var config = CreateConfig(16, settlePeriod: 1f / 30f);
        config.WithGasTransport(t => new(t)
        {
            SleepDelay = 1f,
            SleepEpsilon = 3.5f,
            VacuumThreshold = LowRoomPressure * 2f
        });

        var simulation = SimTestHelpers.CreateEulerSimulation(
            config,
            FlatSize,
            FlatSize,
            1,
            out var first,
            exactGasDynamics: false,
            tickRate: 960);

        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int gridY = 0; gridY < FlatGridSize; gridY++)
        for (int gridX = 0; gridX < FlatGridSize; gridX++)
        {
            var position = new Int3(gridX, gridY, 0);
            var chunk = position == default ? first : SimTestHelpers.CreateOpenChunk(simulation, position);
            bool disturbed = gridX == 1 && gridY == 1;
            bool walls = gridX >= FlatGridSize / 2;
            for (int y = 0; y < FlatSize; y++)
            for (int x = 0; x < FlatSize; x++)
            {
                if (walls && (x == 0 || y == 0))
                {
                    simulation.SetVoxelClassification(chunk, x, y, 0, VoxelClassification.RoomSolid);
                    continue;
                }

                float moles = disturbed && x is >= 4 and < 12 && y is >= 4 and < 12 ? 1.5f * ambient : ambient;
                if (position == LowRoom)
                    moles = SimTestHelpers.MolesFor(config, LowRoomPressure, Temperature);

                simulation.AddGasToVoxel(chunk, x, y, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);
            }
        }

        return simulation;
    }

    /// <summary>
    ///     FNV-1a over every snapshot field a chunk revision covers.
    /// </summary>
    private static ulong SnapshotDigest(AtmosChunkSnapshot snapshot)
    {
        ulong hash = 14695981039346656037UL;

        void Add(int value)
        {
            hash = (hash ^ (uint)value) * 1099511628211UL;
        }

        void AddAll(float[] values)
        {
            foreach (float value in values)
                Add(BitConverter.SingleToInt32Bits(value));
        }

        AddAll(snapshot.TotalPressure);
        AddAll(snapshot.Temperature);
        AddAll(snapshot.TotalHeatCapacity);
        var momentum = snapshot.Momentum();
        AddAll(momentum.X);
        AddAll(momentum.Y);
        AddAll(momentum.Z);
        foreach (var gas in snapshot.Gases)
        {
            Add(gas.GasId);
            AddAll(gas.Moles);
        }

        foreach (int room in snapshot.VoxelRoomMap)
            Add(room);

        Add(snapshot.ActiveAirCount);
        Add(snapshot.ActiveGasCount);
        Add(snapshot.IsAwake ? 1 : 0);
        return hash;
    }

    private static void TickTo(AtmosSimulation simulation, long tick)
    {
        while (simulation.TickCount < tick)
            simulation.Tick();
    }

    private static AtmosChunkVersion[] Versions(AtmosSimulation simulation, AtmosChunkHandle[] chunks)
    {
        var versions = new AtmosChunkVersion[chunks.Length];
        for (int index = 0; index < chunks.Length; index++)
        {
            simulation.TryGetChunkSnapshot(chunks[index], default, AtmosChunkSnapshotFields.None, out var snapshot);
            versions[index] = snapshot.Version;
        }

        return versions;
    }

    /// <summary>
    ///     Ticks a skipping and a sweeping copy side by side for 0.3 s and compares the diagnostics and the state
    ///     hash after every tick. That is 6 <c>euler-flow</c> calls at 20 Hz and 18 at 960 Hz.
    /// </summary>
    /// <returns>The skipped count of every call the skipping copy made, in order.</returns>
    private static List<int> CompareSkipWithSweep(Func<AtmosSimulation> create, int tickRate)
    {
        using var skipping = create();
        using var sweeping = create();
        var skipped = new List<int>();
        int ticks = 3 * tickRate / 10;
        for (int tick = 1; tick <= ticks; tick++)
        {
            EulerFlowSolver.SkipStaticChunks = true;
            EulerFlowSolver.LastSkippedCount = -1;
            skipping.Tick();
            if (EulerFlowSolver.LastSkippedCount >= 0)
                skipped.Add(EulerFlowSolver.LastSkippedCount);

            EulerFlowSolver.SkipStaticChunks = false;
            sweeping.Tick();
            Assert.Multiple(() =>
            {
                Assert.That(
                    skipping.GetLastFlowDiagnostics(),
                    Is.EqualTo(sweeping.GetLastFlowDiagnostics()),
                    $"diagnostics, tick {tick}");

                Assert.That(
                    skipping.CaptureCheckpoint().ComputeStateHash(),
                    Is.EqualTo(sweeping.CaptureCheckpoint().ComputeStateHash()),
                    $"state hash, tick {tick}");
            });
        }

        TestContext.Out.WriteLine($"skipped per call: {string.Join(", ", skipped)}");
        Assert.That(skipped, Is.Not.Empty, "euler-flow never ran");
        return skipped;
    }

    /// <summary>
    ///     A 6x6 grid of flat chunks of <see cref="FlatSize" /> squared voxels, filled with air at rest. Chunk (1, 1)
    ///     has a +50% pressure block in its middle that touches no chunk face.
    /// </summary>
    /// <param name="tickRate">The world tick rate. The cap is 320 substeps per second.</param>
    /// <param name="walls">Whether solid voxels on <c>x = 0</c> and <c>y = 0</c> seal every chunk into a room.</param>
    /// <param name="door">Whether one wall voxel of chunk (2, 1) is air, joining its room to the disturbed one.</param>
    private static AtmosSimulation CreateFlatGrid(int tickRate, bool walls, bool door)
    {
        var config = CreateConfig(16);
        var simulation = SimTestHelpers.CreateEulerSimulation(config, FlatSize, FlatSize, 1, out var first, tickRate: tickRate);
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int gridY = 0; gridY < FlatGridSize; gridY++)
        for (int gridX = 0; gridX < FlatGridSize; gridX++)
        {
            var position = new Int3(gridX, gridY, 0);
            var chunk = position == default ? first : SimTestHelpers.CreateOpenChunk(simulation, position);
            bool disturbed = gridX == 1 && gridY == 1;
            bool doorway = door && gridX == 2 && gridY == 1;
            for (int y = 0; y < FlatSize; y++)
            for (int x = 0; x < FlatSize; x++)
            {
                bool solid = walls && (x == 0 || y == 0) && !(doorway && x == 0 && y == DoorY);
                if (solid)
                {
                    simulation.SetVoxelClassification(chunk, x, y, 0, VoxelClassification.RoomSolid);
                    continue;
                }

                float moles = disturbed && x is >= 4 and < 12 && y is >= 4 and < 12 ? 1.5f * ambient : ambient;
                simulation.AddGasToVoxel(chunk, x, y, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);
            }
        }

        return simulation;
    }

    /// <summary>
    ///     A 3x3x3 grid of 8^3 chunks filled with air at rest, with a +50% pressure block in the middle of chunk
    ///     (0, 0, 0) that touches no chunk face. The cap is 120 substeps per second.
    /// </summary>
    private static AtmosSimulation CreateCubeGrid(int tickRate)
    {
        const int size = 8;
        const int gridSize = 3;
        var config = CreateConfig(6);
        var simulation = SimTestHelpers.CreateEulerSimulation(config, size, size, size, out var first, tickRate: tickRate);
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        for (int gridZ = 0; gridZ < gridSize; gridZ++)
        for (int gridY = 0; gridY < gridSize; gridY++)
        for (int gridX = 0; gridX < gridSize; gridX++)
        {
            var position = new Int3(gridX, gridY, gridZ);
            var chunk = position == default ? first : SimTestHelpers.CreateOpenChunk(simulation, position);
            for (int z = 0; z < size; z++)
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                bool block = position == default && x is >= 2 and < 6 && y is >= 2 and < 6 && z is >= 2 and < 6;
                simulation.AddGasToVoxel(chunk, x, y, z, SimTestHelpers.EulerAirGasName, block ? 1.5f * ambient : ambient, Temperature);
            }
        }

        return simulation;
    }

    private static AtmosSimulation CreateLine()
    {
        var config = CreateConfig(48);
        config.WithGasTransport(t => new(t) { SleepDelay = 0.5f, SleepEpsilon = 3.5f });
        var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, ChunkSize, out var first);
        float ambient = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        float hot = SimTestHelpers.MolesFor(config, Atmosphere, HotTemperature);
        for (int index = 0; index < LineLength; index++)
        {
            var chunk = index == 0 ? first : SimTestHelpers.CreateOpenChunk(simulation, index * Int3.PosX);
            if (index >= HotStart)
            {
                Fill(simulation, chunk, 0.8f * hot, 0.2f * hot, HotTemperature);
                continue;
            }

            Fill(simulation, chunk, ambient, 0f, Temperature);
            if (index == 0)
                simulation.AddGasToVoxel(chunk, 0, 1, 1, SimTestHelpers.EulerAirGasName, 0.5f * ambient, Temperature);
        }

        return simulation;
    }

    /// <summary>
    ///     Pressures for the rooms with restricted faces. Each one picks other roundings for the face split, so
    ///     together they cover a split that misses <c>p·A</c>.
    /// </summary>
    private static readonly float[] RestPressures =
        [Atmosphere, 0.93f * Atmosphere, 1.07f * Atmosphere, 50000.5f, 0.31f * Atmosphere, 2.3f * Atmosphere];

    /// <summary>
    ///     A voxel of the first chunk on its face toward the second chunk. The scenes restrict the faces of this voxel
    ///     and of the voxel next to it inside the chunk.
    /// </summary>
    private static readonly Int3 RestrictedVoxel = new(ChunkSize - 1, 1, 2);

    private static AtmosConfig CreateRestConfig(float velocityFloor = 0.005f)
    {
        var config = SimTestHelpers.CreateEulerConfig(new EulerFlowConfig { VelocityFloor = velocityFloor });
        config.WithGasTransport(t => new(t) { SleepDelay = 1000f });
        return config;
    }

    /// <summary>
    ///     Two <see cref="ChunkSize" />-cubed chunks along X, filled with air at <paramref name="pressure" />, with the
    ///     restricted faces of <paramref name="scene" /> around <see cref="RestrictedVoxel" />.
    /// </summary>
    private static AtmosSimulation CreateRestrictedRoom(
        AtmosConfig config, RestrictedFaceScene scene, float pressure, out AtmosChunkHandle[] chunks)
    {
        var simulation = SimTestHelpers.CreateEulerSimulation(config, ChunkSize, ChunkSize, ChunkSize, out var first);
        chunks = [first, SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX)];
        Int3 voxel = RestrictedVoxel;
        Int3 inner = voxel - Int3.PosX;
        if (scene == RestrictedFaceScene.BlockedTowardVoid)
            simulation.SetVoxelClassification(first, inner.X, inner.Y, inner.Z, VoxelClassification.RoomVoid);

        float moles = SimTestHelpers.MolesFor(config, pressure, Temperature);
        foreach (var chunk in chunks)
        {
            for (int z = 0; z < ChunkSize; z++)
            for (int y = 0; y < ChunkSize; y++)
            for (int x = 0; x < ChunkSize; x++)
            {
                if (scene == RestrictedFaceScene.BlockedTowardVoid && chunk.Equals(first) && new Int3(x, y, z) == inner)
                    continue;

                simulation.AddGasToVoxel(chunk, x, y, z, SimTestHelpers.EulerAirGasName, moles, Temperature);
            }
        }

        switch (scene)
        {
            case RestrictedFaceScene.PorousVoxel:
                simulation.SetVoxelPermeability(first, inner.X, inner.Y, inner.Z, 0.1f);
                break;
            case RestrictedFaceScene.PorousPair:
                simulation.SetVoxelPermeability(first, inner.X, inner.Y, inner.Z, 0.1f);
                simulation.SetVoxelPermeability(first, inner.X - 1, inner.Y, inner.Z, 0.1f);
                break;
            case RestrictedFaceScene.BlockedFace:
                simulation.SetVoxelBlockedFaces(first, inner.X, inner.Y, inner.Z, VoxelFaces.NegY);
                break;
            case RestrictedFaceScene.PorousAtChunkEdge:
                simulation.SetVoxelPermeability(first, voxel.X, voxel.Y, voxel.Z, 0.1f);
                simulation.SetVoxelPermeability(chunks[1], 0, voxel.Y, voxel.Z, 0.1f);
                break;
            case RestrictedFaceScene.BlockedTowardVoid:
                simulation.SetVoxelBlockedFaces(first, voxel.X, voxel.Y, voxel.Z, VoxelFaces.NegX);
                simulation.SetVoxelPermeability(first, voxel.X, voxel.Y, voxel.Z, 0.1f);
                simulation.SetVoxelBlockedFaces(first, inner.X - 1, inner.Y, inner.Z, VoxelFaces.PosX);
                simulation.SetVoxelBlockedFaces(first, inner.X, inner.Y - 1, inner.Z, VoxelFaces.PosY);
                simulation.SetVoxelBlockedFaces(first, inner.X, inner.Y + 1, inner.Z, VoxelFaces.NegY);
                simulation.SetVoxelBlockedFaces(first, inner.X, inner.Y, inner.Z - 1, VoxelFaces.PosZ);
                simulation.SetVoxelBlockedFaces(first, inner.X, inner.Y, inner.Z + 1, VoxelFaces.NegZ);
                break;
        }

        return simulation;
    }

    private static AtmosSimulation CreateRestrictedRoomBesideALump(RestrictedFaceScene scene, float pressure)
    {
        var config = CreateRestConfig();
        var simulation = CreateRestrictedRoom(config, scene, pressure, out _);
        var lump = SimTestHelpers.CreateOpenChunk(simulation, 3 * Int3.PosX);
        Fill(simulation, lump, SimTestHelpers.MolesFor(config, Atmosphere, Temperature), 0f, Temperature);
        simulation.AddGasToVoxel(
            lump,
            1,
            1,
            1,
            SimTestHelpers.EulerAirGasName,
            SimTestHelpers.MolesFor(config, Atmosphere, Temperature),
            Temperature);

        return simulation;
    }

    private static void AssertAtRest(AtmosSimulation simulation, AtmosChunkHandle[] chunks, string label)
    {
        for (int c = 0; c < chunks.Length; c++)
        {
            var velocity = simulation.GetChunkSnapshot(chunks[c]).Velocity();
            for (int index = 0; index < velocity.X.Length; index++)
            {
                Assert.That(
                    velocity.X[index] == 0f && velocity.Y[index] == 0f && velocity.Z[index] == 0f,
                    Is.True,
                    $"velocity of chunk {c} at {index}, {label}: ({velocity.X[index]}, {velocity.Y[index]}, {velocity.Z[index]})");
            }
        }
    }

    private static AtmosConfig CreateConfig(int substepCap, float settlePeriod = 0.05f)
    {
        var config = SimTestHelpers.CreateEulerConfig(
            new EulerFlowConfig { MaxSubstepsPerSecond = substepCap * 20, SettlePeriod = settlePeriod });

        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
            config.GasRegistry.SetTransport(gasId, 0.02f);

        return config;
    }

    private static void Fill(
        AtmosSimulation simulation, AtmosChunkHandle chunk, float airMoles, float unitMoles, float temperature)
    {
        for (int z = 0; z < ChunkSize; z++)
        for (int y = 0; y < ChunkSize; y++)
        for (int x = 0; x < ChunkSize; x++)
        {
            simulation.AddGasToVoxel(chunk, x, y, z, SimTestHelpers.EulerAirGasName, airMoles, temperature);
            if (unitMoles > 0f)
                simulation.AddGasToVoxel(chunk, x, y, z, SimTestHelpers.EulerUnitGasName, unitMoles, temperature);
        }
    }

    /// <summary>
    ///     FNV-1a over the gas, temperature, pressure, and velocity bits of every chunk, without the sleep state.
    /// </summary>
    private static ulong GasDigest(AtmosSimulation simulation, IEnumerable<AtmosChunkHandle> chunks)
    {
        ulong hash = 14695981039346656037UL;

        void Add(float value)
        {
            hash = (hash ^ (uint)BitConverter.SingleToInt32Bits(value)) * 1099511628211UL;
        }

        foreach (var chunk in chunks)
        {
            var snapshot = simulation.GetChunkSnapshot(chunk);
            for (int index = 0; index < snapshot.Temperature.Length; index++)
            {
                Add(snapshot.Temperature[index]);
                Add(snapshot.TotalPressure[index]);
                Add(snapshot.Velocity().X[index]);
                foreach (var gas in snapshot.Gases)
                    Add(gas.Moles[index]);
            }
        }

        return hash;
    }
}