using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.API.Tests;

/// <summary>
///     The read-only members of <see cref="AtmosSolverChunk" /> and <see cref="AtmosSolverGasMixturePage" /> that the
///     built-in stages read in place of raw storage.
/// </summary>
[TestFixture]
public sealed class AtmosSolverChunkReadTests
{
    private const int Size = 3;

    /// <summary>
    ///     Runs <paramref name="read" /> once in a stage of a world whose built-in stages are all off.
    /// </summary>
    private static void InTick(AtmosSimulation simulation, AtmosChunkHandle handle, Action<AtmosSolverChunk> read)
    {
        var world = simulation.World;
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        bool ran = false;
        string stage = "tests/solver-chunk-read/" + Guid.NewGuid().ToString("N");
        world.Solvers.Register(
            stage,
            context =>
            {
                if (ran || !context.Chunks(simulation).TryGet(handle, out var chunk))
                    return;

                ran = true;
                read(chunk);
            });

        world.Tick();
        world.Solvers.SetEnabled(stage, false);
        Assert.That(ran, Is.True);
    }

    private static (AtmosSimulation Simulation, AtmosChunkHandle Handle) CreateChunk(int size = Size)
    {
        var simulation = new AtmosSimulation(new TestAtmosConfig(), size, size, size);
        return (simulation, SimSetup.CreateOpenChunk(simulation, default));
    }

    [Test]
    public void ActiveAirAndVacuum_FollowTheClassificationAndTheGas()
    {
        var (simulation, handle) = CreateChunk();
        using var owner = simulation;
        simulation.SetVoxelClassification(handle, 4, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(handle, 5, VoxelClassification.RoomVoid);
        simulation.AddGasToVoxel(handle, 6, "TestGas0", 1f, 300f);
        ushort[] activeAir = [];
        bool[] vacuum = [];
        InTick(
            simulation,
            handle,
            chunk =>
            {
                activeAir = chunk.ActiveAirIndices.ToArray();
                vacuum = chunk.IsVacuum.ToArray();
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeAir, Has.Length.EqualTo(Size * Size * Size - 2));
            Assert.That(activeAir, Does.Not.Contain((ushort)4).And.Not.Contain((ushort)5));
            Assert.That(activeAir, Is.Ordered.Ascending);
            Assert.That(vacuum[6], Is.False);
            Assert.That(vacuum[7], Is.True);
        }
    }

    [Test]
    public void Columns_ListTheGasesInTheOrderTheChunkSawThem()
    {
        var (simulation, handle) = CreateChunk();
        using var owner = simulation;
        simulation.AddGasToVoxel(handle, 2, 1, 0.5f, 300f);
        simulation.AddGasToVoxel(handle, 3, 0, 2f, 300f);
        int count = -1;
        int[] gasIds = [];
        int[] columnOf = [];
        float[] moles = [];
        bool[] throws = [];
        InTick(
            simulation,
            handle,
            chunk =>
            {
                count = chunk.ColumnCount;
                gasIds = [chunk.GetColumnGasId(0), chunk.GetColumnGasId(1)];
                columnOf = [chunk.ColumnOf(0), chunk.ColumnOf(1), chunk.ColumnOf(2)];
                moles = [chunk.ColumnMoles(0)[2], chunk.ColumnMoles(1)[3], chunk.ColumnMoles(1)[2]];
                throws =
                [
                    ThrowsOf<ArgumentOutOfRangeException>(() => _ = chunk.ColumnMoles(2)),
                    ThrowsOf<ArgumentOutOfRangeException>(() => chunk.GetColumnGasId(-1))
                ];

                Assert.That(chunk.ColumnMoles(1).ToArray(), Is.EqualTo(chunk.Moles(0).ToArray()));
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(count, Is.EqualTo(2));
            Assert.That(gasIds, Is.EqualTo(new[] { 1, 0 }));
            Assert.That(columnOf, Is.EqualTo(new[] { 1, 0, -1 }));
            Assert.That(moles, Is.EqualTo(new[] { 0.5f, 2f, 0f }));
            Assert.That(throws, Is.All.True);
        }
    }

    [Test]
    public void Versions_MatchTheSnapshotAndTheAirTopologyFollowsTheRoomMap()
    {
        var (simulation, handle) = CreateChunk();
        using var owner = simulation;
        AtmosChunkVersion version = default;
        long airTopology = -1;
        InTick(
            simulation,
            handle,
            chunk =>
            {
                version = chunk.Version;
                airTopology = chunk.AirTopologyVersion;
            });

        Assert.That(version, Is.EqualTo(simulation.GetChunkSnapshot(handle).Version));

        simulation.SetVoxelClassification(handle, 0, VoxelClassification.RoomSolid);
        long changed = -1;
        InTick(simulation, handle, chunk => changed = chunk.AirTopologyVersion);
        Assert.That(changed, Is.GreaterThan(airTopology));
    }

    [Test]
    public void NeighborDirections_UseTheDocumentedOrder()
    {
        Assert.That(
            AtmosSolverChunk.NeighborDirections.ToArray(),
            Is.EqualTo(new[] { Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ }));
    }

    [Test]
    public void ResolveNeighbors_ClassifiesEachDirection()
    {
        var (simulation, handle) = CreateChunk();
        using var owner = simulation;
        simulation.SetVoxelClassification(handle, 2, 1, 1, VoxelClassification.RoomSolid);
        simulation.SetVoxelClassification(handle, 1, 2, 1, VoxelClassification.RoomVoid);
        ushort[] centerIndices = new ushort[AtmosSolverChunk.NeighborDirectionCount];
        var centerKinds = new AtmosVoxelNeighborKind[AtmosSolverChunk.NeighborDirectionCount];
        var cornerKinds = new AtmosVoxelNeighborKind[AtmosSolverChunk.NeighborDirectionCount];
        Array.Fill(cornerKinds, AtmosVoxelNeighborKind.Void);
        int centerCount = -1;
        int cornerCount = -1;
        int expectedVoid = -1;
        bool[] boundary = [];
        bool[] throws = [];
        InTick(
            simulation,
            handle,
            chunk =>
            {
                centerCount = chunk.ResolveNeighbors(new Int3(1, 1, 1), centerIndices, centerKinds);
                cornerCount = chunk.ResolveNeighbors(default, new ushort[6], cornerKinds);
                expectedVoid = chunk.GetVoxelIndex(new Int3(1, 2, 1));
                boundary = [chunk.IsBoundary(new Int3(1, 1, 1)), chunk.IsBoundary(new Int3(0, 1, 1)), chunk.IsBoundary(default)];
                throws =
                [
                    ThrowsOf<ArgumentException>(() => chunk.ResolveNeighbors(default, new ushort[5], new AtmosVoxelNeighborKind[6])),
                    ThrowsOf<ArgumentException>(() => chunk.ResolveNeighbors(default, new ushort[6], new AtmosVoxelNeighborKind[5]))
                ];
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(centerCount, Is.EqualTo(5));
            Assert.That(
                centerKinds,
                Is.EqualTo(
                    new[]
                    {
                        AtmosVoxelNeighborKind.Air, AtmosVoxelNeighborKind.Blocked, AtmosVoxelNeighborKind.Air,
                        AtmosVoxelNeighborKind.Void, AtmosVoxelNeighborKind.Air, AtmosVoxelNeighborKind.Air
                    }));

            Assert.That(centerIndices[3], Is.EqualTo((ushort)expectedVoid));

            // A corner's outward directions leave the chunk, and every slot is written over the earlier contents.
            Assert.That(cornerCount, Is.EqualTo(3));
            Assert.That(
                cornerKinds,
                Is.EqualTo(
                    new[]
                    {
                        AtmosVoxelNeighborKind.Blocked, AtmosVoxelNeighborKind.Air, AtmosVoxelNeighborKind.Blocked,
                        AtmosVoxelNeighborKind.Air, AtmosVoxelNeighborKind.Blocked, AtmosVoxelNeighborKind.Air
                    }));

            Assert.That(boundary, Is.EqualTo(new[] { false, true, true }));
            Assert.That(throws, Is.All.True);
        }
    }

    [Test]
    public void PageReads_ListTheAllocatedCellsTheirGasAndTheirVolume()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var other = world.CreateGasMixture(1f, 290f);
        using var canister = world.CreateGasMixture(3f, 350f);
        canister.AddGas("TestGas0", 2f, 350f);
        ushort cell = canister.CellRef.LocalVoxelIndex;
        ushort[] activeAir = [];
        float volume = -1f;
        float freeVolume = -1f;
        float moles = -1f;
        int columns = -1;
        int gasId = -1;
        world.Solvers.Register(
            "tests/solver-chunk-read/page",
            context =>
            {
                Assert.That(context.GasMixtures.TryGetPage(canister.CellRef, out var page), Is.True);
                activeAir = page.ActiveAirIndices.ToArray();
                volume = page.CellVolumes[cell];
                freeVolume = page.CellVolumes[200];
                columns = page.ColumnCount;
                gasId = page.GetColumnGasId(0);
                moles = page.ColumnMoles(0)[cell];
            });

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(activeAir, Is.EqualTo(new[] { other.CellRef.LocalVoxelIndex, cell }));
            Assert.That(volume, Is.EqualTo(3f));
            Assert.That(freeVolume, Is.Zero);
            Assert.That(columns, Is.EqualTo(1));
            Assert.That(gasId, Is.Zero);
            Assert.That(moles, Is.EqualTo(2f));
        }
    }

    [Test]
    public void DenseId_DiffersPerChunkAndHoldsAcrossAWrite()
    {
        using var simulation = new AtmosSimulation(new TestAtmosConfig(), 2, 2, 1);
        var first = SimSetup.CreateOpenChunk(simulation, default);
        var second = SimSetup.CreateOpenChunk(simulation, new Int3(1, 0, 0));
        int firstId = -1;
        int secondId = -1;
        int firstAfter = -1;
        InTick(simulation, first, chunk => firstId = chunk.DenseId);
        InTick(simulation, second, chunk => secondId = chunk.DenseId);
        simulation.AddGasToVoxel(first, 1, "TestGas0", 1f, 300f);
        InTick(simulation, first, chunk => firstAfter = chunk.DenseId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondId, Is.Not.EqualTo(firstId));
            Assert.That(firstAfter, Is.EqualTo(firstId));
        }
    }

    [Test]
    public void TryGetPage_RejectsAReleasedMixtureAndAReusedSlot()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        var released = world.CreateGasMixture(3f, 350f);
        var staleCell = released.CellRef;
        released.Dispose();
        using var replacement = world.CreateGasMixture(5f, 350f);
        bool foundStale = true;
        float volume = -1f;
        world.Solvers.Register(
            "tests/solver-chunk-read/reused-slot",
            context =>
            {
                foundStale = context.GasMixtures.TryGetPage(staleCell, out _);
                Assert.That(context.GasMixtures.TryGetPage(replacement.CellRef, out var page), Is.True);
                volume = page.CellVolumes[replacement.CellRef.LocalVoxelIndex];
            });

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement.CellRef.LocalVoxelIndex, Is.EqualTo(staleCell.LocalVoxelIndex));
            Assert.That(foundStale, Is.False);
            Assert.That(volume, Is.EqualTo(5f));
        }
    }

    [Test]
    public void PageReads_OnAnExpiredOrDefaultView_Throw()
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        using var canister = world.CreateGasMixture(3f, 350f);
        AtmosSolverGasMixturePage retained = default;
        world.Solvers.Register("tests/solver-chunk-read/retained-page", context => retained = context.GasMixtures[0]);

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => retained.CellVolumes.Length, Throws.InvalidOperationException);
            Assert.That(() => retained.ColumnCount, Throws.InvalidOperationException);
            Assert.That(() => default(AtmosSolverGasMixturePage).ActiveAirIndices.Length, Throws.InvalidOperationException);
        }
    }

    [Test]
    public void Reads_OnAnExpiredOrDefaultView_Throw()
    {
        var (simulation, handle) = CreateChunk();
        using var owner = simulation;
        AtmosSolverChunk kept = default;
        InTick(simulation, handle, chunk => kept = chunk);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => kept.ColumnCount, Throws.InvalidOperationException);
            Assert.That(() => kept.ActiveAirIndices.Length, Throws.InvalidOperationException);
            Assert.That(() => default(AtmosSolverChunk).Version, Throws.InvalidOperationException);
            Assert.That(() => default(AtmosSolverChunk).ColumnMoles(0).Length, Throws.InvalidOperationException);
        }
    }

    private static bool ThrowsOf<TException>(Action action)
        where TException : Exception
    {
        try
        {
            action();
            return false;
        }
        catch (TException)
        {
            return true;
        }
    }
}