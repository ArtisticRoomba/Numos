using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosSimulationSuspensionTests
{
    [Test]
    public void ResumeBetweenRuns_UsesTheNextWorldIntervalEvenAfterEveryGridSatOut()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var grid = world.CreateSimulation();
        var runs = new List<(long Tick, long Elapsed, int Count)>();
        world.Solvers.Register("observer", context =>
        {
            runs.Add((context.TickCount, context.ElapsedTicks, context.Simulations.Count));
            Assert.That(context.DeltaTime, Is.EqualTo(3f / world.TickRate));
            foreach (var participant in context.Simulations)
                context.Get<TickTally>(participant).Ticks++;
        }, interval: 3);

        Assert.That(grid.IsSuspended, Is.False);
        world.Tick(3);

        grid.SetSuspended(true);
        var paused = grid.CaptureCheckpoint().ComputeStateHash();
        grid.Tick(7);

        Assert.That(grid.TickCount, Is.EqualTo(10));
        Assert.That(grid.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(paused));
        grid.SetSuspended(false);
        grid.Tick();
        grid.Tick();

        Assert.That(runs, Is.EqualTo(new[] { (3L, 3L, 1), (6L, 3L, 0), (9L, 3L, 0), (12L, 3L, 1) }));
        Assert.That(grid.GetComponent<TickTally>().Ticks, Is.EqualTo(2));
    }

    [Test]
    public void SuspendedMiddleGrid_HasNoSolverViewsOrCallbackWrites()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var paused = world.CreateSimulation(1, 1, 1);
        var last = world.CreateSimulation(1, 1, 1);
        var a = SimSetup.CreateOpenChunk(first, default);
        var b = SimSetup.CreateOpenChunk(paused, default);
        var c = SimSetup.CreateOpenChunk(last, default);
        var field = ChunkField<int>.Register("tests/suspension/count", rollback: true);
        var key = new SolverDataKey<object>("tests/suspension/cache", static _ => new object());
        var voxel = paused.GetVoxelGasMixture(b, 0);
        var cell = paused.GetCellRef(b, 0);
        using var tank = world.CreateGasMixture(1f);
        tank.SetMoles(0, 3f);
        first.AddGasToVoxel(a, 0, 0, 5f, 300f);
        last.WakeChunk(c);
        paused.SetSuspended(true);
        voxel.SetMoles(0, 2f);
        paused.GetComponent<TickTally>().Ticks = 7;
        paused.SetChunkData(b, field, 0, 4);
        ulong before = paused.CaptureCheckpoint().ComputeStateHash();

        world.Solvers.Register("observer", context =>
        {
            Assert.That(context.Simulations, Is.EqualTo(new[] { first, last }));
            Assert.That(context.AwakeChunkCount, Is.EqualTo(2));
            Assert.That(context.TryGetChunk(cell, out _), Is.False);
            Assert.That(context.TryGetTransferCell(cell, out _), Is.False);
            Assert.That(() => context.Chunks(paused), Throws.ArgumentException);
            Assert.That(() => context.Get<TickTally>(paused), Throws.ArgumentException);
            Assert.That(() => context.TryGet<TickTally>(paused, out _), Throws.ArgumentException);
            Assert.That(() => paused.SetSuspended(false), Throws.InvalidOperationException);
            Assert.That(() => paused.GetComponent<TickTally>(), Throws.InvalidOperationException);
            Assert.That(() => paused.TryGetComponentState(TickTally.Key, out _, out _),
                Throws.InvalidOperationException);
            Assert.That(() => paused.TryGetChunkField(b, field, out _), Throws.InvalidOperationException);
            Assert.That(() => paused.RemoveComponent<TickTally>(), Throws.InvalidOperationException);
            Assert.That(() => paused.GetSolverData(key), Throws.InvalidOperationException);
            Assert.That(() => paused.SetChunkData(b, field, 0, 9), Throws.InvalidOperationException);
            Assert.That(() => paused.SetVoxelClassification(b, 0, new VoxelClassification(2)),
                Throws.InvalidOperationException);
            Assert.That(() => paused.EditVoxelBox(default, default, new AtmosVoxelBoxEdit { ClearGas = true }),
                Throws.InvalidOperationException);
            Assert.That(() => paused.AddGasToVoxel(b, 0, 0, 1f, 300f), Throws.InvalidOperationException);
            Assert.That(() => paused.SleepChunk(b), Throws.InvalidOperationException);
            Assert.That(() => paused.CreateAndRegisterChunk(Int3.PosX), Throws.InvalidOperationException);
            Assert.That(() => paused.UnregisterChunk(b), Throws.InvalidOperationException);
            Assert.That(() => voxel.SetMoles(0, 8f), Throws.InvalidOperationException);
            Assert.That(() => voxel.TransferTo(tank, 1f), Throws.InvalidOperationException);
            Assert.That(() => tank.TransferTo(voxel, 1f), Throws.InvalidOperationException);

            Assert.That(context.TryGetTransferCell(first.GetCellRef(a, 0), out var from), Is.True);
            Assert.That(context.TryGetTransferCell(last.GetCellRef(c, 0), out var to), Is.True);
            var transfers = context.BeginTransfers();
            transfers.Move(from, to, 0, 1f);
            transfers.Apply();
        });

        world.Tick();
        Assert.That(world.Simulations, Is.EqualTo(new[] { first, paused, last }));
        Assert.That(paused.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
        Assert.That(tank.TotalMoles, Is.EqualTo(3f));
        Assert.That(last.GetVoxelGasMixture(c, 0).TotalMoles, Is.EqualTo(1f));
        Assert.That(tank.TransferTo(voxel, 1f), Is.EqualTo(1f));
        Assert.That(voxel.TotalMoles, Is.EqualTo(3f));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PortalCreatedDuringSuspension_WakesOnlyWhenBothEndpointsCanRun(bool removeBeforeResume)
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var first = world.CreateSimulation(1, 1, 1);
        var second = world.CreateSimulation(1, 1, 1);
        var a = SimSetup.CreateOpenChunk(first, default);
        var b = SimSetup.CreateOpenChunk(second, default);
        first.SleepChunk(a);
        second.SleepChunk(b);
        first.SetSuspended(true);
        var portal = world.CreatePortal(first.GetCellRef(a, 0), second.GetCellRef(b, 0));
        world.Tick();
        Assert.That(world.ActiveLinkCount, Is.EqualTo(1));
        CheckAwake(false);

        second.SetSuspended(true);
        first.SetSuspended(false);
        CheckAwake(false);
        if (removeBeforeResume)
            world.DestroyPortal(portal);

        long links = world.LinkSetCollectionRevision;
        ulong topology = world.TopologyVersion;
        second.SetSuspended(false);
        Assert.That(world.LinkSetCollectionRevision, Is.EqualTo(links));
        Assert.That(world.TopologyVersion, Is.EqualTo(topology));
        CheckAwake(!removeBeforeResume);
        world.Tick();
        Assert.That(world.ActiveLinkCount, Is.EqualTo(removeBeforeResume ? 0 : 1));
        CheckAwake(!removeBeforeResume);

        void CheckAwake(bool expected)
        {
            Assert.That(first.GetChunkSnapshot(a).IsAwake, Is.EqualTo(expected));
            Assert.That(second.GetChunkSnapshot(b).IsAwake, Is.EqualTo(expected));
        }
    }

    [Test]
    public void RemovingOneEndpointBeforeResume_LeavesEveryPeerOfTheDockAsleepOnReplay()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var grid = world.CreateSimulation(1, 1, 1);
        var peer = world.CreateSimulation(1, 1, 1);
        var a = SimSetup.CreateOpenChunk(grid, default);
        var b = SimSetup.CreateOpenChunk(grid, Int3.PosX);
        var c = SimSetup.CreateOpenChunk(peer, default);
        world.CreateDock(
        [
            new ExplicitLinkDefinition(grid.GetCellRef(a, 0), peer.GetCellRef(c, 0), ExplicitLinkFlags.All),
            new ExplicitLinkDefinition(grid.GetCellRef(b, 0), peer.GetCellRef(c, 0), ExplicitLinkFlags.All)
        ]);
        grid.SetSuspended(true);
        world.Tick();
        peer.SleepChunk(c);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        grid.UnregisterChunk(a);
        grid.SetSuspended(false);
        world.Tick();
        var recording = world.StopRecording();
        Assert.That(peer.GetChunkSnapshot(c).IsAwake, Is.False);
        var head = world.ComputeStateHash();

        world.ReplayTo(start, recording);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(head));
        Assert.That(world.GetLinkSets(), Is.Empty);
    }

    [Test]
    public void RestoreHook_CannotChangeTheRestoredSuspensionState()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var grid = world.CreateSimulation(1, 1, 1);
        world.Solvers.Register("restore", new ResumeOnRestore(grid));
        grid.SetSuspended(true);
        var saved = world.CaptureCheckpoint();
        grid.SetSuspended(false);

        world.RestoreCheckpoint(saved);

        Assert.That(grid.IsSuspended, Is.True);
    }

    private sealed class ResumeOnRestore(AtmosSimulation grid) : IAtmosWorldSolver
    {
        public void Solve(AtmosWorldSolverContext context)
        {
        }

        public void OnRestored()
        {
            Assert.That(() => grid.SetSuspended(false), Throws.InvalidOperationException);
        }
    }

    [Test]
    public void DestroySuspendedGrid_RemovesItsLinksAndLeavesItsReplacementActive()
    {
        using var world = new AtmosWorld(SimConfigs.CreateNoTransportConfig());
        var grid = world.CreateSimulation(1, 1, 1);
        var other = world.CreateSimulation(1, 1, 1);
        var a = SimSetup.CreateOpenChunk(grid, default);
        var b = SimSetup.CreateOpenChunk(other, default);
        world.CreatePortal(grid.GetCellRef(a, 0), other.GetCellRef(b, 0));
        world.Tick();
        grid.SetSuspended(true);
        grid.Dispose();
        Assert.That(() => grid.SetSuspended(false), Throws.TypeOf<ObjectDisposedException>());
        var replacement = world.CreateSimulation(1, 1, 1);
        Assert.That(replacement.IsSuspended, Is.False);
        world.Solvers.Register("observer", context =>
            Assert.That(context.Simulations, Is.EqualTo(new[] { replacement, other })));
        world.Tick();
        Assert.That(world.GetLinkSets(), Is.Empty);
    }
}