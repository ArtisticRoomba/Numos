using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class ExplicitTransportSolverTests
{
    private const int TickRate = 960;

    [TestCase(NumosStages.ExplicitGasTransport, 20)]
    [TestCase(NumosStages.ExplicitThermalTransport, 10)]
    public void TheCatalogEntry_ComesFromNumosSolvers_WithExplicitLinksOnly(string name, int runsPerSecond)
    {
        Assert.That(AtmosSolverCatalog.TryGet(name, out var descriptor), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(descriptor!.SolverType.Assembly.GetName().Name, Is.EqualTo("Numos.Solvers"));
            Assert.That(descriptor.RunsPerSecond, Is.EqualTo(runsPerSecond));
            Assert.That(descriptor.Neighbors, Is.Not.Null);
            Assert.That(descriptor.Neighbors!.IncludeCartesian, Is.False);
        });
    }

    /// <summary>
    ///     The stages are catalog stages, so the step and the checkpoint report the descriptor's selection key and
    ///     the checkpoint names the solver type.
    /// </summary>
    [TestCase(AtmosTransportModel.Euler, NumosStages.ExplicitGasTransport, 2, 48)]
    [TestCase(AtmosTransportModel.Euler, NumosStages.ExplicitThermalTransport, 4, 96)]
    [TestCase(AtmosTransportModel.Legacy, NumosStages.ExplicitGasTransport, 2, 48)]
    [TestCase(AtmosTransportModel.Legacy, NumosStages.ExplicitThermalTransport, 5, 96)]
    public void TheStage_IsACatalogStepAtItsDefaultPosition(
        AtmosTransportModel model, string name, int position, int interval)
    {
        using var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Get(model), TickRate);
        Assert.That(AtmosSolverCatalog.TryGet(name, out var descriptor), Is.True);

        var step = world.Solvers.Steps[position];
        var saved = world.CaptureCheckpoint().Solvers[position];
        Assert.Multiple(() =>
        {
            Assert.That(step.Name, Is.EqualTo(name));
            Assert.That(step.Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog));
            Assert.That(step.Interval, Is.EqualTo(interval));
            Assert.That(step.NeighborSelectionKey, Is.EqualTo(descriptor!.Neighbors!.Key));
            Assert.That(saved.Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog));
            Assert.That(saved.SolverType, Is.EqualTo(descriptor.SolverType.FullName));
            Assert.That(saved.NeighborSelectionKey, Is.EqualTo(descriptor.Neighbors.Key));
        });
    }

    /// <summary>
    ///     A run at the default thermal interval must use the configured conductance bit for bit, and so must a run
    ///     before any stage starts (0 ticks).
    /// </summary>
    [TestCase(0L, 960, 1f)]
    [TestCase(0L, 20, 1f)]
    [TestCase(96L, 960, 1f)]
    [TestCase(144L, 960, 1.5f)]
    [TestCase(48L, 960, 0.5f)]
    [TestCase(2L, 20, 1f)]
    [TestCase(3L, 20, 1.5f)]
    public void TheThermalStepScale_CountsDefaultIntervals(long elapsedTicks, int tickRate, float expected)
    {
        Assert.That(
            BitConverter.SingleToInt32Bits(ThermalConduction.GetStepScale(elapsedTicks, tickRate)),
            Is.EqualTo(BitConverter.SingleToInt32Bits(expected)));
    }

    /// <summary>
    ///     The stage copies its links when its topology changes. A portal added after the first runs moves gas, and gas
    ///     stops moving once the portal is gone.
    /// </summary>
    [Test]
    public void ALinkAddedOrRemovedBetweenRuns_ChangesWhatTheStageMoves()
    {
        using var world = CreateWorld(out var source, out var target);
        world.Tick(48);
        Assert.That(target.TotalMoles, Is.Zero);

        var portal = world.CreatePortal(source.CellRef, target.CellRef, ExplicitLinkFlags.GasTransport);
        world.Tick(48);
        float moved = target.TotalMoles;

        world.DestroyPortal(portal);
        world.Tick(96);

        Assert.Multiple(() =>
        {
            Assert.That(moved, Is.GreaterThan(0f));
            Assert.That(target.TotalMoles, Is.EqualTo(moved));
        });
    }

    /// <summary>
    ///     A restore to a checkpoint from before the portal gives the stage a new topology without the link. Thus the
    ///     stage does not move gas through the link that it copied before the restore.
    /// </summary>
    [Test]
    public void ARestoreToAStateWithoutTheLink_StopsTheTransfer()
    {
        using var world = CreateWorld(out var source, out var target);
        var checkpoint = world.CaptureCheckpoint();
        world.CreatePortal(source.CellRef, target.CellRef, ExplicitLinkFlags.GasTransport);
        world.Tick(48);
        Assert.That(target.TotalMoles, Is.GreaterThan(0f));

        world.RestoreCheckpoint(checkpoint);
        world.Tick(96);

        Assert.That(target.TotalMoles, Is.Zero);
    }

    /// <summary>
    ///     Trace gas below the tracked-moles threshold crosses a portal into a chunk that has no channel for it. The
    ///     target must create the channel and keep the gas. If the target does not, it loses the gas at every run, but
    ///     its heat capacity and pressure still count the gas (bug B1).
    /// </summary>
    [Test]
    public void TraceGasIntoAChunkWithoutItsChannel_IsKeptAndMatchesARefresh()
    {
        const int air = 0;
        const int trace = 1;
        using var world = CreateLinkWorld(out var simulation, out var source, out var target);
        simulation.AddGasToVoxel(source, 0, air, 1f, 293f);
        simulation.AddGasToVoxel(source, 0, trace, 5e-4f, 293f);
        simulation.AddGasToVoxel(target, 0, air, 1f, 293f);
        world.CreatePortal(simulation.GetCellRef(source, 0), simulation.GetCellRef(target, 0));
        double traceBefore = SumGas(simulation, trace);

        world.Tick(5);

        var targetView = ChunkReadback.Read(simulation, target);
        float cachedHeatCapacity = targetView.TotalHeatCapacity[0];
        float cachedPressure = targetView.TotalPressure[0];
        double targetTrace = GasAt(targetView, trace, 0);
        (float[] expectedPressures, float[] expectedHeatCapacities) = targetView.ExpectedCaches(world.Config);
        float refreshedHeatCapacity = expectedHeatCapacities[0];
        float refreshedPressure = expectedPressures[0];
        double traceAfter = SumGas(simulation, trace);
        Assert.Multiple(() =>
        {
            // Rounding over 5 runs stays near 1e-11 mol. The lost trace was about 4.4e-7 mol per run.
            Assert.That(traceAfter, Is.EqualTo(traceBefore).Within(1e-9));
            Assert.That(targetTrace, Is.Positive);
            Assert.That(Bits(cachedHeatCapacity), Is.EqualTo(Bits(refreshedHeatCapacity)));
            Assert.That(Bits(cachedPressure), Is.EqualTo(Bits(refreshedPressure)));
        });
    }

    /// <summary>
    ///     A portal run between two awake chunks resets their sleep timers and leaves their active-air lists alone. A
    ///     wake per changed cell rebuilds the list and advances <see cref="AtmosSolverChunk.AirTopologyVersion" />, so
    ///     <c>euler-flow</c> rebuilds the face geometry of both chunks on its next run (bug B7).
    /// </summary>
    [Test]
    public void APortalRunBetweenAwakeChunks_KeepsTheAirTopologyVersion()
    {
        using var world = CreateLinkWorld(out var simulation, out var source, out var target);
        simulation.AddGasToVoxel(source, 0, 0, 40f, 293f);
        simulation.AddGasToVoxel(target, 0, 0, 20f, 293f);
        world.CreatePortal(simulation.GetCellRef(source, 0), simulation.GetCellRef(target, 0));
        ChunkReadback? sourceView = null;
        ChunkReadback? targetView = null;
        world.Solvers.Register(
            "tests/read-chunks",
            context =>
            {
                var chunks = context.Chunks(simulation);
                chunks.TryGet(source, out var sourceChunk);
                chunks.TryGet(target, out var targetChunk);
                sourceView = ChunkReadback.Capture(sourceChunk);
                targetView = ChunkReadback.Capture(targetChunk);
            });

        world.Tick();
        long versionBefore = sourceView!.AirTopologyVersion + targetView!.AirTopologyVersion;
        double targetBefore = GasAt(targetView, 0, 0);

        world.Tick(3);

        bool bothAwake = sourceView!.IsAwake && targetView!.IsAwake;
        double targetAfter = GasAt(targetView, 0, 0);
        long versionAfter = sourceView.AirTopologyVersion + targetView.AirTopologyVersion;
        Assert.Multiple(() =>
        {
            Assert.That(bothAwake, Is.True);
            Assert.That(targetAfter, Is.GreaterThan(targetBefore), "The portal must move gas.");
            Assert.That(versionAfter, Is.EqualTo(versionBefore));
        });
    }

    [TestCase(0)]
    [TestCase(256)]
    public void HeatStage_ConductsAcrossMixedCapabilityDockWithoutMovingGasOrWakingChunk(int gasCount)
    {
        var config = new AtmosConfig();
        for (int gasId = 0; gasId < gasCount; gasId++)
            config.GasRegistry.Add(CreateGas($"Gas{gasId}", 20.8f));

        using var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.ExplicitThermalTransport);

        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        var voxel = simulation.GetVoxelGasMixture(chunk, 0);
        simulation.SetVoxelTemperature(chunk, 0, 300f);
        using var hot = world.CreateGasMixture(1f, 400f);
        using var other = world.CreateGasMixture(1f, 250f);
        if (gasCount != 0)
        {
            voxel.AddGas("Gas0", 1f, 300f);
            hot.AddGas($"Gas{gasCount - 1}", 2f, 400f);
            hot.AddGas("Gas0", 1f, 400f);
            other.AddGas("Gas0", 1f, 250f);
        }

        world.CreateDock([new ExplicitLinkDefinition(hot.CellRef, simulation.GetCellRef(chunk, 0), AreaFraction: 0f)]);
        world.CreatePortal(hot.CellRef, other.CellRef, ExplicitLinkFlags.GasTransport);
        float hotTemperature = hot.Temperature;
        float voxelTemperature = voxel.Temperature;
        float otherTemperature = other.Temperature;
        world.Tick();
        simulation.SleepChunk(chunk);
        world.Tick(95);

        Assert.Multiple(() =>
        {
            Assert.That(world.ActiveLinkCount, Is.EqualTo(2));
            Assert.That(voxel.TotalMoles, Is.EqualTo(gasCount == 0 ? 0f : 1f));
            Assert.That(hot.TotalMoles, Is.EqualTo(gasCount == 0 ? 0f : 3f));
            Assert.That(other.Temperature, Is.EqualTo(otherTemperature));
            Assert.That(ChunkReadback.Read(simulation, chunk).IsAwake, Is.False);
            if (gasCount == 0)
            {
                Assert.That(voxel.Temperature, Is.EqualTo(voxelTemperature));
                Assert.That(hot.Temperature, Is.EqualTo(hotTemperature));
            }
            else
            {
                Assert.That(voxel.Temperature, Is.GreaterThan(voxelTemperature));
                Assert.That(hot.Temperature, Is.LessThan(hotTemperature));
            }
        });
    }

    /// <summary>
    ///     Builds an Euler world where only the gas transport stage runs, once per tick, with two 4³ air chunks that
    ///     share no face. The sleep delay is 1e6 s, so both chunks stay awake.
    /// </summary>
    private static AtmosWorld CreateLinkWorld(
        out AtmosSimulation simulation, out AtmosChunkHandle source, out AtmosChunkHandle target)
    {
        var config = new AtmosConfig
        {
            GasRegistry = [CreateGas("Air", 20.8f), CreateGas("Trace", 37.3f)],
            SolverConfigurations = { new GasTransportConfig { SleepDelay = 1e6f } }
        }.WithTransport(0, 0.02f).WithTransport(1, 0.02f);

        var world = new AtmosWorld(config, NumosLayouts.Euler, TickRate);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.ExplicitGasTransport);

        world.Solvers.SetInterval(NumosStages.ExplicitGasTransport, 1);
        simulation = world.CreateSimulation(4, 4, 4);
        source = simulation.CreateAndRegisterChunk(new Int3(0, 0, 0));
        target = simulation.CreateAndRegisterChunk(new Int3(3, 0, 0));
        simulation.SetChunkClassification(source, new VoxelClassification(1));
        simulation.SetChunkClassification(target, new VoxelClassification(1));
        return world;
    }

    private static GasProperties CreateGas(string name, float molarHeatCapacity)
    {
        return new GasProperties
        {
            Name = name,
            MolarHeatCapacityAtConstantVolume = molarHeatCapacity,
            MolarMass = 0.029f
        };
    }

    private static double SumGas(AtmosSimulation simulation, int gasId)
    {
        double sum = 0d;
        foreach (var handle in simulation.GetChunkHandles())
        {
            var view = ChunkReadback.Read(simulation, handle);
            for (int voxel = 0; voxel < view.VoxelCount; voxel++)
                sum += GasAt(view, gasId, voxel);
        }

        return sum;
    }

    private static double GasAt(ChunkReadback view, int gasId, int voxel)
    {
        for (int channel = 0; channel < view.ActiveGasCount; channel++)
        {
            if (view.GetGasChannel(channel).GasId == gasId)
                return view.GetGasChannel(channel).Moles[voxel];
        }

        return 0d;
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }

    /// <summary>
    ///     Two one-voxel simulations have no Cartesian link between them, so only an explicit link can move gas. Only
    ///     the gas transport stage runs.
    /// </summary>
    private static AtmosWorld CreateWorld(out Voxel source, out Voxel target)
    {
        var world = new AtmosWorld(new TestAtmosConfig(), NumosLayouts.Euler, TickRate);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.ExplicitGasTransport);

        source = CreateVoxel(world);
        target = CreateVoxel(world);
        source.Mixture.AddGas("TestGas0", 40f, 300f);
        return world;
    }

    private static Voxel CreateVoxel(AtmosWorld world)
    {
        var simulation = world.CreateSimulation(1, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.SetVoxelTemperature(chunk, 0, 300f);
        return new Voxel(world, simulation.GetCellRef(chunk, 0));
    }

    /// <summary>
    ///     Reads one voxel through its cell reference, which stays valid across a restore that a mixture handle does
    ///     not survive.
    /// </summary>
    private readonly record struct Voxel(AtmosWorld World, AtmosCellRef CellRef)
    {
        public IGasMixture Mixture
        {
            get
            {
                var id = CellRef.Simulation;
                return World.Simulations.Single(simulation => simulation.Id == id)
                    .GetVoxelGasMixture(CellRef.Chunk, CellRef.LocalVoxelIndex);
            }
        }

        public float TotalMoles => Mixture.TotalMoles;
    }
}