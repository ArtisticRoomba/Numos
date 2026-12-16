using System.Runtime.InteropServices;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;
using Numos.Solvers;

namespace Numos.API.Tests;

[TestFixture]
public sealed class AtmosWorldSolverLayoutTests
{
    private static readonly AtmosWorldSolverLayoutEntry[] LegacyLayout = NumosLayouts.Legacy.Stages
        .Select(static name => new AtmosWorldSolverLayoutEntry(name, true))
        .ToArray();

    [Test]
    public void SetLayout_RejectsBadListsAndChangesNothing()
    {
        using var world = new AtmosWorld(CreateConfig());
        world.Solvers.Register("custom/stage", static _ => { });
        var before = world.Solvers.Steps;
        var valid = before.Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled)).ToList();

        var duplicate = valid.Append(valid[0]).ToArray();
        var unknown = valid.Append(new AtmosWorldSolverLayoutEntry("not-a-stage", true)).ToArray();
        var missingCustom = valid.Where(static entry => entry.Name != "custom/stage").ToArray();
        var blank = valid.Append(new AtmosWorldSolverLayoutEntry(" ", true)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(() => world.Solvers.SetLayout(duplicate), Throws.ArgumentException.With.Message.Contain("more than once"));
            Assert.That(() => world.Solvers.SetLayout(unknown), Throws.ArgumentException.With.Message.Contain("not-a-stage"));
            Assert.That(() => world.Solvers.SetLayout(missingCustom), Throws.ArgumentException.With.Message.Contain("custom/stage"));
            Assert.That(() => world.Solvers.SetLayout(blank), Throws.ArgumentException.With.Message.Contain("blank"));
            Assert.That(world.Solvers.Steps, Is.EqualTo(before));
        });
    }

    [Test]
    public void SetLayout_RecordsOnlyAnActualChange()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Euler, 20);
        world.StartRecording();
        var current = world.Solvers.Steps
            .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
            .ToArray();

        Assert.That(world.Solvers.SetLayout(current), Is.False);
        Assert.That(world.Solvers.SetLayout(LegacyLayout), Is.True);
        var recording = world.StopRecording();

        var operation = (SetAtmosWorldSolverLayoutOperation)recording.Operations.Single().Operation;
        Assert.That(
            operation.Stages,
            Is.EqualTo(
                LegacyLayout.Select(static entry => entry with
                {
                    Interval = entry.Name is
                        NumosStages.Thermodynamics or NumosStages.ExplicitThermalTransport or NumosStages.ThermalBoundary
                        ? 2
                        : 1
                })),
            "The operation records the resolved interval of every stage.");
    }

    [Test]
    public void RecordedLayoutChange_ReplaysToTheLiveStateHash()
    {
        using var world = new AtmosWorld(CreateConfig());
        var simulation = world.CreateSimulation(4, 1, 1);
        var chunk = CreateOpenChunk(simulation, default);
        simulation.AddGasToVoxel(chunk, 0, 0, 8f, 320f);
        world.Tick();
        var checkpoint = world.CaptureCheckpoint();
        world.StartRecording();

        world.Tick();
        var legacy = LegacyLayout.ToArray();
        legacy[^1] = legacy[^1] with { Enabled = false };
        world.Solvers.SetLayout(legacy);
        world.Tick();
        world.Tick();
        world.Solvers.SetLayout(
            NumosLayouts.Get(AtmosTransportModel.Euler).Stages
                .Select(static name => new AtmosWorldSolverLayoutEntry(name, true))
                .ToArray());

        world.Tick();
        var recording = world.StopRecording();
        var live = world.ComputeStateHash();

        world.ReplayTo(checkpoint, recording.Operations, recording.Head);

        Assert.Multiple(() =>
        {
            Assert.That(world.ComputeStateHash(), Is.EqualTo(live));
            Assert.That(world.Solvers.Steps.First().Name, Is.EqualTo(NumosStages.EulerFlow));
        });
    }

    [Test]
    public void Registration_StaysRejectedWhileRecordingButSetLayoutWorks()
    {
        using var world = new AtmosWorld(CreateConfig());
        world.StartRecording();

        Assert.Multiple(() =>
        {
            Assert.That(() => world.Solvers.Register("custom/y", static _ => { }), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.ResetToDefaults(), Throws.InvalidOperationException);
            Assert.That(() => world.Solvers.SetLayout(LegacyLayout), Throws.Nothing);
        });
    }

    [Test]
    public void SetLayout_KeepsTheCustomSolverInstanceAcrossAReorder()
    {
        using var world = new AtmosWorld(CreateConfig());
        var solver = new CountingSolver();
        world.Solvers.Register("custom/counter", solver);
        var restoredBefore = solver.RestoredCount;
        world.Solvers.SetLayout(
            world.Solvers.Steps
                .Reverse()
                .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
                .ToArray());

        world.CreateSimulation(1, 1, 1);
        world.Tick();

        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Steps.First().Name, Is.EqualTo("custom/counter"));
            Assert.That(solver.SolveCount, Is.EqualTo(1));
            Assert.That(solver.RestoredCount, Is.EqualTo(restoredBefore));
        });
    }

    [Test]
    public void Restore_RequiresTheSameCustomStagesButAnyOrder()
    {
        using var source = new AtmosWorld(CreateConfig());
        source.CreateSimulation(1, 1, 1);
        source.Solvers.Register("custom/a", static _ => { });
        source.Solvers.SetLayout(
            source.Solvers.Steps.Reverse()
                .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
                .ToArray());

        var checkpoint = source.CaptureCheckpoint();

        using var matching = new AtmosWorld(CreateConfig());
        matching.CreateSimulation(1, 1, 1);
        matching.Solvers.Register("custom/a", static _ => { });
        matching.RestoreCheckpoint(checkpoint);

        using var other = new AtmosWorld(CreateConfig());
        other.CreateSimulation(1, 1, 1);
        other.Solvers.Register("custom/b", static _ => { });

        using var none = new AtmosWorld(CreateConfig());
        none.CreateSimulation(1, 1, 1);

        Assert.Multiple(() =>
        {
            Assert.That(
                matching.Solvers.Steps.Select(static step => step.Name),
                Is.EqualTo(source.Solvers.Steps.Select(static step => step.Name)));

            Assert.That(matching.ComputeStateHash(), Is.EqualTo(source.ComputeStateHash()));
            Assert.That(() => other.RestoreCheckpoint(checkpoint), Throws.ArgumentException.With.Message.Contain("custom"));
            Assert.That(() => none.RestoreCheckpoint(checkpoint), Throws.ArgumentException);
        });
    }

    [Test]
    public void ConvertTransportModel_SwapsOnlyTheTransportStages()
    {
        var euler = NumosLayouts.Get(AtmosTransportModel.Euler).Stages
            .Select(static name => new AtmosWorldSolverLayoutEntry(name, name != NumosStages.Thermodynamics))
            .ToArray();

        var legacy = NumosLayouts.ConvertTransportModel(euler, AtmosTransportModel.Legacy);
        var back = NumosLayouts.ConvertTransportModel(legacy, AtmosTransportModel.Euler);

        Assert.Multiple(() =>
        {
            Assert.That(
                legacy.Select(static entry => entry.Name),
                Is.EqualTo(NumosLayouts.Get(AtmosTransportModel.Legacy).Stages));

            Assert.That(legacy.Single(static entry => entry.Name == NumosStages.Thermodynamics).Enabled, Is.False);
            Assert.That(back, Is.EqualTo(euler));
        });
    }

    [Test]
    public void ConvertTransportModel_WithoutExplicitGasTransport_PutsBoundaryFlowAfterVacuumCleanup()
    {
        AtmosWorldSolverLayoutEntry[] euler =
        [
            new(NumosStages.EulerFlow, true),
            new(NumosStages.VacuumCleanup, true),
            new(NumosStages.Thermodynamics, true)
        ];

        var legacy = NumosLayouts.ConvertTransportModel(euler, AtmosTransportModel.Legacy);

        Assert.That(
            legacy.Select(static entry => entry.Name),
            Is.EqualTo(
                new[]
                {
                    NumosStages.Advection,
                    NumosStages.VacuumCleanup,
                    NumosStages.BoundaryFlow,
                    NumosStages.Thermodynamics
                }));
    }

    // derived-refresh is not a registered stage. A layout that names it must throw, and the per-stage setters must
    // report that no such stage exists.
    [Test]
    public void RemovedDerivedRefreshStage_IsRejectedByName()
    {
        const string removed = "derived-refresh";
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        var before = world.Solvers.Steps;
        var withRefresh = LegacyLayout.Prepend(new AtmosWorldSolverLayoutEntry(removed, true)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(AtmosSolverCatalog.TryGet(removed, out _), Is.False);
            Assert.That(
                () => world.Solvers.SetLayout(withRefresh),
                Throws.ArgumentException.With.Message.Contain($"'{removed}'"));

            Assert.That(world.Solvers.SetEnabled(removed, true), Is.False);
            Assert.That(world.Solvers.SetInterval(removed, 48), Is.False);
            Assert.That(world.Solvers.Steps, Is.EqualTo(before));
        });
    }

    [Test]
    public void RestoreCheckpoint_RejectsACatalogStageTheCatalogLacks()
    {
        using var source = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        source.CreateSimulation(1, 1, 1);
        var checkpoint = source.CaptureCheckpoint();

        // The test renames the first entry in place to make a checkpoint that names a stage that the catalog does not
        // have.
        Span<AtmosWorldSolverCheckpoint> solvers = WritableSolvers(checkpoint);
        Assert.That(solvers[0].Kind, Is.EqualTo(AtmosWorldSolverKind.Catalog));
        solvers[0] = solvers[0] with { Name = "derived-refresh" };

        using var target = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        var before = target.Solvers.Steps;
        Assert.Multiple(() =>
        {
            Assert.That(
                () => target.RestoreCheckpoint(checkpoint),
                Throws.ArgumentException.With.Message.Contain("'derived-refresh'").And.Message
                    .Contain("aren't in the solver catalog"));

            Assert.That(target.Solvers.Steps, Is.EqualTo(before));
        });
    }

    /// <summary>
    ///     A catalog entry names its solver type. A checkpoint whose entry names another type must fail before the
    ///     restore changes anything. Or else the layout would run the catalog's class on state that another class
    ///     saved.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void RestoreCheckpoint_RejectsACatalogEntryWithADifferentSolverType(bool stageInTarget)
    {
        using var source = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        source.CreateSimulation(1, 1, 1);
        var checkpoint = source.CaptureCheckpoint();

        Span<AtmosWorldSolverCheckpoint> solvers = WritableSolvers(checkpoint);
        Assert.That(solvers[0].Name, Is.EqualTo(NumosStages.Advection));
        solvers[0] = solvers[0] with { SolverType = "Other.Mod.AdvectionSolver" };

        using var target = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        if (!stageInTarget)
            target.Solvers.Unregister(NumosStages.Advection);

        var before = target.Solvers.Steps;
        Assert.Multiple(() =>
        {
            Assert.That(
                () => target.RestoreCheckpoint(checkpoint),
                Throws.ArgumentException.With.Message.Contain($"'{NumosStages.Advection}'").And.Message
                    .Contain("'Other.Mod.AdvectionSolver'"));

            Assert.That(target.Solvers.Steps, Is.EqualTo(before));
        });
    }

    /// <summary>
    ///     A host stage under a Numos stage name must not satisfy the catalog entry of that name. Or else the layout
    ///     would keep the host stage and run it in place of the Numos solver.
    /// </summary>
    [Test]
    public void RestoreCheckpoint_RejectsAHostStageInPlaceOfACatalogEntry()
    {
        using var source = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        source.CreateSimulation(1, 1, 1);
        var checkpoint = source.CaptureCheckpoint();

        using var target = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        target.Solvers.Unregister(NumosStages.GasReactions);
        target.Solvers.Register(NumosStages.GasReactions, static _ => { });
        var before = target.Solvers.Steps;
        Assert.Multiple(() =>
        {
            Assert.That(
                () => target.RestoreCheckpoint(checkpoint),
                Throws.ArgumentException.With.Message.Contain("as a catalog stage").And.Message
                    .Contain("host stage"));

            Assert.That(target.Solvers.Steps, Is.EqualTo(before));
        });
    }

    /// <summary>
    ///     Gives write access to the solver entries of a checkpoint. The snapshot exposes its array only read-only, so
    ///     the test writes through the span's reference.
    /// </summary>
    internal static Span<AtmosWorldSolverCheckpoint> WritableSolvers(AtmosWorldCheckpoint checkpoint)
    {
        var saved = ((StateArray<AtmosWorldSolverCheckpoint>)checkpoint.Solvers).Span;
        return MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(saved), saved.Length);
    }

    [Test]
    public void ReplayTo_RejectsARecordedLayoutThatNamesARemovedStage()
    {
        using var world = new AtmosWorld(CreateConfig(), NumosLayouts.Legacy, 20);
        world.CreateSimulation(1, 1, 1);
        var initial = world.CaptureCheckpoint();
        world.StartRecording();
        world.Solvers.SetLayout(
            LegacyLayout
                .Select(static entry => entry with { Enabled = entry.Name != NumosStages.GasReactions })
                .ToArray());

        var head = world.CaptureCheckpoint();
        var recorded = world.StopRecording().Operations.Single();
        var before = world.ComputeStateHash();

        // The forged change has the same position as the real layout change, with the removed stage in front. A
        // recording from a build that had the stage would hold it like this.
        var forged = recorded with
        {
            Operation = new SetAtmosWorldSolverLayoutOperation(
                LegacyLayout.Prepend(new AtmosWorldSolverLayoutEntry("derived-refresh", true)))
        };

        Assert.Multiple(() =>
        {
            Assert.That(
                () => world.ReplayTo(initial, [forged], head.Position),
                Throws.ArgumentException.With.Message.Contain("'derived-refresh'"));

            Assert.That(world.ComputeStateHash(), Is.EqualTo(before), "a failed replay puts the world back");
        });
    }

    [Test]
    public void LegacyWorld_RoundTripsThroughACheckpointAndARecording()
    {
        var config = CreateConfig();
        using var source = new AtmosWorld(config, NumosLayouts.Legacy, 20);
        var simulation = source.CreateSimulation(4, 1, 1);
        var chunk = CreateOpenChunk(simulation, Int3.Zero);
        simulation.AddGasToVoxel(chunk, 0, 0, 0, 0, 8f, 320f);
        var initial = source.CaptureCheckpoint();
        source.StartRecording();
        for (int tick = 0; tick < 4; tick++)
            source.Tick();

        var head = source.CaptureCheckpoint();
        var recording = source.StopRecording();

        using var target = new AtmosWorld(config, NumosLayouts.Legacy, 20);
        target.RestoreCheckpoint(head);
        using var replayed = new AtmosWorld(config, NumosLayouts.Legacy, 20);
        replayed.ReplayTo(initial, recording.Operations, head.Position);

        Assert.Multiple(() =>
        {
            Assert.That(
                head.Solvers.Select(static solver => solver.Name),
                Is.EqualTo(NumosLayouts.Get(AtmosTransportModel.Legacy).Stages));

            Assert.That(target.ComputeStateHash(), Is.EqualTo(head.ComputeStateHash()), "restored");
            Assert.That(replayed.ComputeStateHash(), Is.EqualTo(head.ComputeStateHash()), "replayed");
        });
    }

    [Test]
    public void DetectTransportModel_ReadsTheTransportStages()
    {
        static AtmosWorldSolverStep Step(string name, bool enabled = true)
        {
            return new AtmosWorldSolverStep(name, AtmosWorldSolverKind.Catalog, enabled, null, 1);
        }

        static AtmosWorldSolverStep[] Steps(AtmosTransportModel model)
        {
            return NumosLayouts.Get(model).Stages.Select(name => Step(name)).ToArray();
        }

        var both = Steps(AtmosTransportModel.Euler).Append(Step(NumosStages.Advection)).ToArray();
        var disabledEuler = new[] { Step(NumosStages.EulerFlow, false) };

        Assert.Multiple(() =>
        {
            Assert.That(
                NumosLayouts.DetectTransportModel(Steps(AtmosTransportModel.Euler)),
                Is.EqualTo(AtmosTransportModel.Euler));

            Assert.That(
                NumosLayouts.DetectTransportModel(Steps(AtmosTransportModel.Legacy)),
                Is.EqualTo(AtmosTransportModel.Legacy));

            Assert.That(NumosLayouts.DetectTransportModel(disabledEuler), Is.EqualTo(AtmosTransportModel.Euler));
            Assert.That(NumosLayouts.DetectTransportModel(both), Is.Null);
            Assert.That(NumosLayouts.DetectTransportModel([Step(NumosStages.Thermodynamics)]), Is.Null);
            Assert.That(() => NumosLayouts.DetectTransportModel(null!), Throws.ArgumentNullException);
        });
    }

    private static AtmosConfig CreateConfig()
    {
        return new AtmosConfig
        {
            GasRegistry = [new GasProperties { Name = "Air" }]
        }.WithTransport(0, 0.02f);
    }

    private static AtmosChunkHandle CreateOpenChunk(AtmosSimulation simulation, Int3 position)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        return chunk;
    }

    private sealed class CountingSolver : IAtmosWorldSolver
    {
        [NumosIgnore]
        public int SolveCount { get; private set; }
        [NumosIgnore]
        public int RestoredCount { get; private set; }

        public void Solve(AtmosWorldSolverContext context) => SolveCount++;

        public void OnRestored() => RestoredCount++;
    }
}