using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Replay;
using Numos.Maths;
using Numos.Solvers;
using Numos.Solvers.Euler;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchSessionTests
{
    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "numos-workbench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, true);
    }

    private string _directory = null!;

    private static WorkbenchSession CreateSession(bool includeGases = true)
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 4, 4, 1, includeGases, TickRate: 20));
        return session;
    }

    private static SolverEditResult Preset(WorkbenchSession session, string layout)
    {
        Assert.That(session.TryApplyTransportPreset(layout, out var result), Is.True, layout);
        return result;
    }

    private static T? FindSolverConfiguration<T>(AtmosConfig config) where T : class, IAtmosSolverConfiguration
    {
        return config.SolverConfigurations.OfType<T>().FirstOrDefault();
    }

    [Test]
    public void CreateProject_OpensWorldWithDefaultsAndActiveSimulation()
    {
        using var session = CreateSession();

        Assert.Multiple(() =>
        {
            Assert.That(session.HasProject, Is.True);
            Assert.That(session.ProjectName, Is.EqualTo("Test"));
            Assert.That(session.Config!.GasRegistry.Count, Is.Positive);
            Assert.That(session.Simulations, Has.Count.EqualTo(1));
            Assert.That(session.ActiveSimulationId, Is.EqualTo(session.Simulations[0].Id));
            Assert.That(session.ChunkDimensions, Is.EqualTo(new Int3(4, 4, 1)));
            Assert.That(session.Timeline!.IsInspecting, Is.False);
            Assert.That(session.GetSimulationName(session.Simulations[0].Id), Is.EqualTo("Simulation 1"));
        });
    }

    [Test]
    public void CreateProject_KeepsOldProjectWhenPrepareThrows()
    {
        using var session = CreateSession();
        var world = session.World;

        Assert.Throws<InvalidOperationException>(() =>
            session.CreateProject(new WorkbenchProjectOptions("Other"), _ => throw new InvalidOperationException("no")));

        Assert.That(session.World, Is.SameAs(world));
        Assert.That(session.ProjectName, Is.EqualTo("Test"));
    }

    [Test]
    public void Operations_ThrowWithoutProject()
    {
        using var session = new WorkbenchSession();

        Assert.Throws<InvalidOperationException>(() => session.Tick());
        Assert.Throws<InvalidOperationException>(() => session.AddChunk(default));
    }

    [Test]
    public void ChunkAndVoxelOperations_EditTheActiveSimulation()
    {
        using var session = CreateSession();
        session.AddChunk(default, 1);
        session.SealChunk(default);
        session.WakeChunk(default);
        session.SleepChunk(default);
        session.FillChunk(default, 2);

        var cell = session.GetCell(default, 1, 1, 0);
        session.SetVoxelClassification(cell, 3);
        session.AddVoxelGas(cell, 1, 2f, 300f);
        session.SetVoxelTemperature(cell, 310f);
        var simulation = session.ActiveSimulation!;
        var snapshot = simulation.GetVoxelSnapshot(new AtmosChunkHandle(default), cell.LocalIndex);

        Assert.That(snapshot.RoomId, Is.EqualTo(3));

        Assert.That(session.ClearVoxelGas([cell, cell]), Is.EqualTo(1));
        Assert.That(session.ClearVoxelCells([cell]), Is.EqualTo(1));
        snapshot = simulation.GetVoxelSnapshot(new AtmosChunkHandle(default), cell.LocalIndex);
        Assert.That(snapshot.RoomId, Is.EqualTo(0));

        Assert.That(session.RemoveChunk(default), Is.True);
        Assert.That(session.RemoveChunk(default), Is.False);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.GetCell(default, 4, 0, 0));
    }

    [Test]
    public void VoxelEdits_AreBlockedWhileInspecting()
    {
        using var session = CreateSession();
        session.AddChunk(default);
        session.Tick(3);
        session.SeekTick(1);
        var cell = session.GetCell(default, 0, 0, 0);

        Assert.Throws<InvalidOperationException>(() => session.SetVoxelTemperature(cell, 300f));
        Assert.Throws<InvalidOperationException>(() => session.Tick());
    }

    [Test]
    public void Gas_AddRemoveValidatesAndKeepsRegistryStable()
    {
        using var session = CreateSession(false);
        int id = session.AddGas(new GasProperties { Name = "  Argon  ", MolarHeatCapacityAtConstantVolume = 12.5f });

        Assert.That(id, Is.EqualTo(0));
        Assert.That(session.Config!.GasRegistry[0].Name, Is.EqualTo("Argon"));
        Assert.Throws<ArgumentException>(() => session.AddGas(new GasProperties { Name = "Argon" }));
        Assert.Throws<ArgumentException>(() => session.AddGas(new GasProperties { Name = "" }));

        session.AddChunk(default);
        session.AddVoxelGas(session.GetCell(default, 0, 0, 0), 0, 1f, 300f);
        Assert.Throws<InvalidOperationException>(() => session.RemoveGas(0));

        session.RemoveChunk(default);
        session.RemoveGas(0);
        Assert.That(session.Config.GasRegistry.Count, Is.EqualTo(0));
    }

    [Test]
    public void Tick_AdvancesTheWorldAndLogsProgress()
    {
        using var session = CreateSession();
        session.AddChunk(default);
        var entries = new List<WorkbenchLogEntry>();
        session.Log.EntryWritten += entries.Add;

        long tick = session.Tick(25, 10);

        Assert.That(tick, Is.EqualTo(25));
        Assert.That(session.World!.TickCount, Is.EqualTo(25));
        Assert.That(entries.Count(entry => entry.Message.StartsWith("Tick ")), Is.EqualTo(2));
        Assert.That(entries.Last().Message, Does.StartWith("Advanced 25 ticks"));
        Assert.That(entries.Last().Tick, Is.EqualTo(25));
    }

    [Test]
    public void Session_WritesBannerAndFailuresToTheLog()
    {
        using var session = CreateSession();

        Assert.Throws<KeyNotFoundException>(() => session.SleepChunk(new Int3(9, 9, 9)));

        var entries = session.Log.Snapshot();
        Assert.That(entries[0].Message, Does.Contain("started"));
        Assert.That(entries.Last().Level, Is.EqualTo(WorkbenchLogLevel.Error));
        Assert.That(session.Log.UnseenErrorCount, Is.EqualTo(1));
    }

    [Test]
    public void SeekAndBranch_MoveTheTimelineAndBumpTheRevision()
    {
        using var session = CreateSession();
        session.AddChunk(default);
        session.Tick(5);
        long revision = session.TimelineRevision;

        session.SeekTick(2);
        Assert.Multiple(() =>
        {
            Assert.That(session.IsInspecting, Is.True);
            Assert.That(session.Timeline!.Position.Tick, Is.EqualTo(2));
            Assert.That(session.TimelineRevision, Is.GreaterThan(revision));
        });

        Assert.That(session.StepForward(), Is.EqualTo(TimelineStepResult.Seeked));
        Assert.That(session.Timeline!.Position.Tick, Is.EqualTo(3));

        var branch = session.CreateBranch();
        Assert.That(branch.Fork.Tick, Is.EqualTo(3));
        session.Tick(2);
        session.SelectBranch(0);
        Assert.That(session.Branches!.SelectedBranchId, Is.EqualTo(0));

        session.ReturnToHead();
        Assert.That(session.Timeline!.Position, Is.EqualTo(session.Timeline.Head));
        session.ContinueBranch();
        Assert.That(session.IsInspecting, Is.False);
        Assert.That(session.StepForward(), Is.EqualTo(TimelineStepResult.Ticked));
    }

    [Test]
    public void SeekTick_RestoresConfigIntoTheSameInstance()
    {
        using var session = CreateSession();
        session.AddChunk(default);
        session.Tick(1);
        var config = session.Config;
        session.ApplyConfigChange(c => c.GlobalTemperature = 350f, "set temperature");
        session.Tick(1);

        session.SeekTick(0);

        Assert.That(session.Config, Is.SameAs(config));
        Assert.That(session.Config!.GlobalTemperature, Is.Not.EqualTo(350f));
    }

    [Test]
    public void ApplyConfigChange_RestoresValuesWhenRejected()
    {
        using var session = CombustionFixture.CreateSession();
        var oxygen = session.Config!.GasRegistry[1];
        session.Config.GasRegistry.RemoveAt(1);
        session.ApplyConfigChange(c => c.GasRegistry.Add(oxygen), "restore");
        int errorsBefore = session.Log.UnseenErrorCount;

        Assert.Throws<ConfigurationRejectedException>(() =>
            session.ApplyConfigChange(c => c.GasRegistry.RemoveAt(0), "remove hydrogen"));

        Assert.Multiple(() =>
        {
            Assert.That(session.Config.GasRegistry.Count, Is.EqualTo(4));
            Assert.That(session.Log.UnseenErrorCount, Is.EqualTo(errorsBefore + 1));
            Assert.That(session.Log.Snapshot()[^1].Message, Does.StartWith("Could not remove hydrogen:")
                .And.Contain("a gas reaction still refers to a gas that would not be registered"));
        });
    }

    /// <summary>
    ///     If the world rejects a change, the session puts the solver configurations back to their previous values.
    ///     The fixture's combustion reaction uses hydrogen, so the world rejects a change that removes hydrogen.
    /// </summary>
    [Test]
    public void ApplyConfigChange_RestoresSolverConfigurationsWhenRejected()
    {
        using var session = CombustionFixture.CreateSession();
        var before = session.Config!.SolverConfigurations.ToList();

        Assert.Throws<ConfigurationRejectedException>(() => session.ApplyConfigChange(
            c =>
            {
                AtmosConfigSettings.SetSolverConfiguration(c, new GasTransportConfig { SleepDelay = 1f });
                AtmosConfigSettings.SetSolverConfiguration(c, new EulerFlowConfig { CourantNumber = 0.3f });
                c.GasRegistry.RemoveAt(0);
            },
            "remove hydrogen"));

        Assert.That(session.Config.SolverConfigurations, Is.EqualTo(before));
    }

    /// <summary>
    ///     Copying the applied configuration back into <see cref="WorkbenchSession.Config" /> keeps the gas transport
    ///     entry. <see cref="WorkbenchSession.SyncConfigFromWorld" /> hands the copy's list to the session config
    ///     before it copies the scalars, so a copy that removed the entry first lost it.
    /// </summary>
    [Test]
    public void SyncConfigFromWorld_KeepsTheGasTransportEntry()
    {
        using var session = CreateSession();
        var candidate = new AtmosConfig(session.World!.Config);
        AtmosConfigSettings.SetSolverConfiguration(candidate, new GasTransportConfig { SleepDelay = 1f });

        Assert.That(session.TryApplyConfiguration(candidate, out string? error), Is.True, error);
        float applied = FindSolverConfiguration<GasTransportConfig>(session.Config!)?.SleepDelay ?? -1f;
        session.SyncConfigFromWorld();
        float synced = FindSolverConfiguration<GasTransportConfig>(session.Config!)?.SleepDelay ?? -1f;

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.EqualTo(1f));
            Assert.That(synced, Is.EqualTo(1f));
        });
    }

    /// <summary>
    ///     Reset removes the gas transport and Euler settings, which tools can edit in full, and keeps the reactions.
    /// </summary>
    [Test]
    public void ResetConfiguration_RemovesScalarSolverConfigurationsAndKeepsTheReactions()
    {
        using var session = CombustionFixture.CreateSession();
        var euler = new EulerFlowConfig { CourantNumber = 0.3f };
        session.ApplyConfigChange(c =>
        {
            c.GlobalTemperature = 310f;
            AtmosConfigSettings.SetSolverConfiguration(c, new GasTransportConfig { SleepDelay = 1f });
            AtmosConfigSettings.SetSolverConfiguration(c, euler);
        });

        var reactions = FindSolverConfiguration<GasReactionConfig>(session.Config!);

        session.ResetConfiguration();

        var config = session.Config!;
        Assert.Multiple(() =>
        {
            Assert.That(config.GlobalTemperature, Is.EqualTo(AtmosConfigDefaults.GlobalTemperature));
            Assert.That(FindSolverConfiguration<GasTransportConfig>(config), Is.Null);
            Assert.That(
                session.World!.Config.TryGetSolverConfiguration(GasTransportConfig.ConfigurationKey, out GasTransportConfig? _),
                Is.False);

            Assert.That(FindSolverConfiguration<EulerFlowConfig>(config), Is.Null);
            Assert.That(reactions, Is.Not.Null);
            Assert.That(
                FindSolverConfiguration<GasReactionConfig>(config)!.StandardReactions,
                Is.EqualTo(reactions!.StandardReactions));
        });
    }

    /// <summary>
    ///     Reset puts the thermal settings back to their defaults, the same as the scalar settings.
    /// </summary>
    [Test]
    public void ResetConfiguration_ResetsThermalSettings()
    {
        using var session = CreateSession();
        session.ApplyConfigChange(c =>
            AtmosConfigSettings.SetSolverConfiguration(c, new ThermalConfig { ThermalConductance = 0.4f }));

        session.ResetConfiguration();

        Assert.Multiple(() =>
        {
            Assert.That(FindSolverConfiguration<ThermalConfig>(session.Config!), Is.Null);
            Assert.That(
                session.World!.Config.TryGetSolverConfiguration(ThermalConfig.ConfigurationKey, out ThermalConfig? _),
                Is.False);
        });
    }

    /// <summary>
    ///     Reset puts the flame and conductivity settings back to their defaults and keeps the reactions.
    /// </summary>
    [Test]
    public void ResetConfiguration_ResetsFlameSettingsAndKeepsTheReactions()
    {
        using var session = CombustionFixture.CreateSession();
        var current = FindSolverConfiguration<GasReactionConfig>(session.Config!)!;
        int reactionCount = current.Count;
        session.ApplyConfigChange(c => AtmosConfigSettings.SetSolverConfiguration(
            c,
            new GasReactionConfig(current) { FlameSpeedScale = 2f, DefaultThermalConductivity = 0.3f }));

        session.ResetConfiguration();

        var applied = session.World!.Config.TryGetSolverConfiguration(
            GasReactionConfig.ConfigurationKey,
            out GasReactionConfig? reactions)
            ? reactions
            : null;

        Assert.Multiple(() =>
        {
            Assert.That(reactionCount, Is.GreaterThan(0));
            Assert.That(applied, Is.Not.Null);
            Assert.That(applied!.Count, Is.EqualTo(reactionCount));
            Assert.That(applied.FlameSpeedScale, Is.EqualTo(GasReactionConfig.Default.FlameSpeedScale));
            Assert.That(applied.DefaultThermalConductivity, Is.EqualTo(GasReactionConfig.Default.DefaultThermalConductivity));
        });
    }

    /// <summary>
    ///     An edit that touches only the flame settings leaves the reactions of the applied entry alone.
    /// </summary>
    [Test]
    public void ApplyConfigChange_FlameEditKeepsTheReactions()
    {
        using var session = CombustionFixture.CreateSession();
        var current = FindSolverConfiguration<GasReactionConfig>(session.Config!)!;

        session.ApplyConfigChange(c => AtmosConfigSettings.SetSolverConfiguration(
            c,
            new GasReactionConfig(current) { IgnitionTransferEnabled = false }));

        var applied = FindSolverConfiguration<GasReactionConfig>(session.Config!)!;
        Assert.Multiple(() =>
        {
            Assert.That(applied.Count, Is.EqualTo(current.Count));
            Assert.That(applied.IgnitionTransferEnabled, Is.False);
        });
    }

    /// <summary>
    ///     Copying the applied configuration back into <see cref="WorkbenchSession.Config" /> keeps the thermal entry.
    /// </summary>
    [Test]
    public void SyncConfigFromWorld_KeepsTheThermalEntry()
    {
        using var session = CreateSession();
        var candidate = new AtmosConfig(session.World!.Config);
        AtmosConfigSettings.SetSolverConfiguration(candidate, new ThermalConfig { ThermalConductance = 0.4f });

        Assert.That(session.TryApplyConfiguration(candidate, out string? error), Is.True, error);
        session.SyncConfigFromWorld();

        Assert.That(
            FindSolverConfiguration<ThermalConfig>(session.Config!)?.ThermalConductance,
            Is.EqualTo(0.4f));
    }

    [Test]
    public void SaveReplay_ThenLoad_ReproducesTheStateHash()
    {
        string path = Path.Combine(_directory, "round-trip");
        AtmosWorldStateHash expected;
        using (var session = CreateSession(false))
        {
            session.AddGas(new GasProperties { Name = "Argon", MolarHeatCapacityAtConstantVolume = 12.5f });
            session.AddChunk(default);
            session.AddVoxelGas(session.GetCell(default, 0, 0, 0), 0, 5f, 300f);
            session.Tick(10);
            expected = session.World!.ComputeStateHash();
            Assert.That(session.SaveReplay(path), Is.EqualTo(path + ".numos"));
            Assert.Throws<IOException>(() => session.SaveReplay(path));
        }

        using var loader = new WorkbenchSession();
        var loaded = loader.LoadReplay(path + ".numos");
        loader.InstallReplay(loaded);

        Assert.That(loader.ProjectName, Is.EqualTo("Test"));
        Assert.That(loader.Simulations, Has.Count.EqualTo(1));
        Assert.That(loader.ActiveSimulationId, Is.Not.Null);
        Assert.That(
            loader.Log.Snapshot()[^1].Message,
            Is.EqualTo($"Opened replay '{path}.numos' at tick 0 for inspection."));
        loader.Timeline!.ReturnToHead();
        Assert.That(loader.World!.ComputeStateHash(), Is.EqualTo(expected));
    }

    [Test]
    public async Task WriteReplay_ReportsCapturedBranchAndRangeAfterSelectionChanges()
    {
        string path = Path.Combine(_directory, "branch.numos");
        using var session = CreateSession(false);
        session.Tick(5);
        session.SeekTick(2);
        var branch = session.CreateBranch();
        session.Tick(5);
        session.SeekTick(4);
        var save = session.PrepareReplaySave(path, throughCurrentPosition: true, overwrite: false);
        session.SelectBranch(0);

        await Task.Run(() => session.WriteReplay(save));
        Assert.That(
            session.Log.Snapshot()[^1].Message,
            Is.EqualTo($"Saved replay of branch '{branch.Name}' from tick 2 through tick 4 to '{path}'."));

        using var opened = new WorkbenchSession();
        opened.InstallReplay(opened.LoadReplay(path));
        Assert.That(opened.Log.Snapshot()[^1].Message, Is.EqualTo($"Opened replay '{path}' at tick 2 for inspection."));

        Assert.Throws<IOException>(() => session.WriteReplay(save));
        var failure = session.Log.Snapshot()[^1];
        Assert.Multiple(() =>
        {
            Assert.That(failure.Level, Is.EqualTo(WorkbenchLogLevel.Error));
            Assert.That(failure.Message,
                Does.StartWith($"Could not save replay of branch '{branch.Name}' from tick 2 through tick 4 to '{path}'."));
        });
    }

    [Test]
    public void TryApplyTransportPreset_SwapsTransportStagesAndKeepsTheRest()
    {
        using var session = CreateSession();
        session.SetSolverEnabled("thermodynamics", false);

        var toLegacy = Preset(session, NumosLayouts.Legacy.Name);
        var alreadyLegacy = Preset(session, NumosLayouts.Legacy.Name);
        var legacy = session.GetSolverSteps();
        var toEuler = Preset(session, NumosLayouts.Euler.Name);
        var euler = session.GetSolverSteps();

        Assert.Multiple(() =>
        {
            Assert.That(toLegacy.Applied, Is.True);
            Assert.That(toLegacy.Message, Does.StartWith("Applied the Legacy transport preset.")
                .And.Contain("Removed 'euler-flow'.").And.Contain("Added 'advection' at position 1"));
            Assert.That(toLegacy.Message, Does.Not.Contain("thermodynamics"));
            Assert.That(alreadyLegacy.Applied, Is.False);
            Assert.That(alreadyLegacy.Message, Does.Contain("already matches the Legacy transport preset"));
            Assert.That(toEuler.Applied, Is.True);
            Assert.That(toEuler.Message, Does.StartWith("Applied the Euler transport preset.")
                .And.Contain("Removed 'advection'.").And.Contain("Removed 'boundary-flow'.").And.Contain("Added 'euler-flow'"));
            Assert.That(
                legacy.Select(static step => step.Name),
                Is.EqualTo(NumosLayouts.Get(AtmosTransportModel.Legacy).Stages));

            Assert.That(legacy.Single(static step => step.Name == "thermodynamics").IsEnabled, Is.False);
            Assert.That(
                euler.Select(static step => step.Name),
                Is.EqualTo(NumosLayouts.Get(AtmosTransportModel.Euler).Stages));

            Assert.That(euler.Single(static step => step.Name == "thermodynamics").IsEnabled, Is.False);
        });
    }

    [Test]
    public void SetSolverLayout_ThrowsOnARejectionAndLogsTheReason()
    {
        using var session = CreateSession();
        var before = session.GetSolverSteps();

        Assert.Multiple(() =>
        {
            Assert.That(
                () => session.SetSolverLayout([new AtmosWorldSolverLayoutEntry("nope", true)]),
                Throws.ArgumentException.With.Message.Contain("nope"));

            Assert.That(session.GetSolverSteps(), Is.EqualTo(before));
            Assert.That(session.Log.Snapshot().Last().Level, Is.EqualTo(WorkbenchLogLevel.Error));
            Assert.That(session.Log.Snapshot().Last().Message, Does.StartWith("Could not apply the requested solver layout"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SolverEdit_ReportsInstalledStageWhenInitializationThrows(bool addOnly)
    {
        const string name = "numos-workbench-tests/failing-initialization";
        AtmosSolverCatalog.Register(new AtmosSolverDescriptor(name, typeof(FailingInitializationSolver),
            static () => new FailingInitializationSolver()));

        using var session = CreateSession();
        int operationsBefore = session.Timeline!.Operations.Count;
        int messagesBefore = session.Log.Snapshot().Length;
        long revisionBefore = session.DefinitionRevision;
        var layout = session.GetSolverSteps()
            .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled, step.Interval))
            .Append(new AtmosWorldSolverLayoutEntry(name, true, 5))
            .ToArray();

        var exception = Assert.Throws<InvalidOperationException>(() =>
        {
            if (addOnly)
                session.AddSolver(name, interval: 5);
            else
                session.SetSolverLayout(layout);
        });

        var messages = session.Log.Snapshot()[messagesBefore..];
        Assert.Multiple(() =>
        {
            Assert.That(exception, Is.SameAs(session.World!.Solvers.Get<FailingInitializationSolver>().Failure));
            Assert.That(session.GetSolverSteps().Single(step => step.Name == name).Interval, Is.EqualTo(5));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operationsBefore + 1));
            Assert.That(session.DefinitionRevision, Is.EqualTo(revisionBefore + 1));
            Assert.That(messages, Has.Length.EqualTo(1));
            Assert.That(messages[0].Level, Is.EqualTo(WorkbenchLogLevel.Error));
            Assert.That(messages[0].Message, Does.Contain($"Added '{name}'").And.Contain("interval 5 ticks")
                .And.Contain($"Initialization failed for '{name}'"));
        });
    }

    private sealed class FailingInitializationSolver : IAtmosWorldSolver
    {
        internal InvalidOperationException Failure { get; } = new("Could not initialize solver state.");

        public void OnRestored() => throw Failure;

        public void Solve(AtmosWorldSolverContext context) { }
    }

    [Test]
    public void ResetSolvers_WithAHostStage_ReportsTheRecordingBlockAndEnabledStages()
    {
        const string hostStage = "numos-workbench-tests/host-stage";
        using var session = CreateSession();
        var world = session.World!;
        world.StopRecording();
        world.Solvers.Register(hostStage, static _ => { });
        world.StartRecording();
        session.SetSolverEnabled(hostStage, false);

        var result = session.ResetSolvers(NumosLayouts.Euler.Name);

        Assert.Multiple(() =>
        {
            Assert.That(result.Applied, Is.False);
            Assert.That(result.Level, Is.EqualTo(WorkbenchLogLevel.Warn));
            Assert.That(result.Message, Does.StartWith("Could not restore the 'euler' layout. " +
                "Stages added by the host cannot be removed during recording.").And.Contain($"Enabled '{hostStage}'."));
            Assert.That(session.GetSolverSteps().Single(stage => stage.Name == hostStage).IsEnabled, Is.True);
        });
    }

    [Test]
    public void SetSolverLayout_ReportsWhetherTheLayoutChanged()
    {
        using var session = CreateSession();
        var current = session.GetSolverSteps()
            .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
            .ToArray();

        var reordered = current.ToArray();
        (reordered[0], reordered[1]) = (reordered[1], reordered[0]);
        var unchanged = session.SetSolverLayout(current);
        var swapped = session.SetSolverLayout(reordered);
        var repeat = session.SetSolverLayout(reordered);

        Assert.Multiple(() =>
        {
            Assert.That(unchanged.Applied, Is.False);
            Assert.That(swapped.Applied, Is.True);
            Assert.That(swapped.Message, Is.EqualTo($"Reordered '{reordered[0].Name}' to come before '{reordered[1].Name}'."));
            Assert.That(repeat.Applied, Is.False);
        });
    }

    [Test]
    public void LoadReplay_RestoresALegacyArchiveWithoutInferringTheModel()
    {
        string path = Path.Combine(_directory, "legacy-switch");
        AtmosWorldStateHash expected;
        using (var session = CreateSession(false))
        {
            session.AddGas(new GasProperties { Name = "Argon", MolarHeatCapacityAtConstantVolume = 12.5f });
            session.AddChunk(default);
            session.AddVoxelGas(session.GetCell(default, 0, 0, 0), 0, 5f, 300f);
            session.Tick(3);
            session.TryApplyTransportPreset(NumosLayouts.Legacy.Name, out _);
            session.Tick(5);
            expected = session.World!.ComputeStateHash();
            session.SaveReplay(path);
        }

        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"));
        loader.Timeline!.ReturnToHead();

        Assert.Multiple(() =>
        {
            Assert.That(loader.World!.ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(loader.GetSolverSteps().Select(static step => step.Name), Does.Contain("advection"));
        });
    }

    [Test]
    public void InstallReplay_AtHead_LetsTheSessionTickImmediately()
    {
        string path = Path.Combine(_directory, "at-head");
        using (var session = CreateSession(false))
        {
            session.AddChunk(default);
            session.Tick(5);
            session.SaveReplay(path);
        }

        using var loader = new WorkbenchSession();
        string fullPath = path + ".numos";
        loader.InstallReplay(loader.LoadReplay(fullPath), null, true);

        string[] messages = loader.Log.Snapshot()
            .Where(entry => entry.Source == "Replay")
            .Select(entry => entry.Message)
            .ToArray();
        Assert.That(messages, Has.Length.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(messages[0], Is.EqualTo($"Loading replay '{fullPath}'."));
            Assert.That(messages[1], Does.StartWith($"Verified replay '{fullPath}' from tick 0 through tick 5 in "));
            Assert.That(messages[2], Is.EqualTo($"Opened replay '{fullPath}' at tick 5 ready to continue."));
        });

        loader.Tick(3);

        Assert.Multiple(() =>
        {
            Assert.That(loader.World!.TickCount, Is.EqualTo(8));
            Assert.That(loader.Timeline!.IsInspecting, Is.False);
        });
    }

    [Test]
    public void Solvers_CanBeListedDisabledAndReset()
    {
        using var session = CreateSession();

        Assert.That(session.GetSolverSteps().Select(step => step.Name), Does.Contain("thermodynamics"));
        Assert.That(session.SetSolverEnabled("thermodynamics", false).Applied, Is.True);
        Assert.That(session.GetSolverSteps().Single(step => step.Name == "thermodynamics").IsEnabled, Is.False);
        Assert.That(session.SetSolverEnabled("missing", true).Applied, Is.False);

        session.SetSolverEnabled("thermodynamics", true);
        Assert.That(session.GetSolverSteps().All(step => step.IsEnabled), Is.True);
    }

    [Test]
    public void SimulationsAndTopology_CanBeCreatedAndRemoved()
    {
        using var session = CreateSession();
        var first = session.ActiveSimulation!;
        var second = session.AddSimulation(4, 4, 1, "Shuttle");
        session.AddChunk(default, 0, first.Id);
        session.AddChunk(default, 0, second.Id);

        Assert.That(session.ActiveSimulationId, Is.EqualTo(second.Id));
        Assert.That(session.GetSimulationName(second.Id), Is.EqualTo("Shuttle"));
        Assert.That(session.FindSimulation("shuttle"), Is.SameAs(second));

        var dock = session.CreateDock(
            new DockDefinition(
                new DockEndpoint(first.Id, default, DockFace.PositiveX),
                new DockEndpoint(second.Id, default, DockFace.NegativeX),
                2,
                true,
                true,
                ExplicitLinkFlags.GasTransport));

        Assert.That(session.Log.Snapshot()[^1].Message, Does.Contain($"Queued dock {dock.Links.Index + 1}")
            .And.Contain("+X face of chunk (0, 0, 0) in 'Simulation 1'")
            .And.Contain("-X face of chunk (0, 0, 0) in 'Shuttle'")
            .And.Contain("Opening area for gas flow uses the configured default.")
            .And.Contain("rotation 180°, Flip U, Flip V"));
        session.Tick();
        Assert.That(session.GetLinkSets(), Has.Count.EqualTo(1));
        session.DestroyLinkSet(dock.Links);
        Assert.That(session.Log.Snapshot()[^1].Message, Is.EqualTo($"Queued removal of dock {dock.Links.Index + 1} for the next tick."));
        session.Tick();
        Assert.That(session.GetLinkSets(), Is.Empty);

        var portal = session.CreatePortal(
            new AtmosCellRef(first.Id, new AtmosChunkHandle(default), 0),
            new AtmosCellRef(second.Id, new AtmosChunkHandle(default), 0),
            ExplicitLinkFlags.GasTransport,
            areaFraction: 0f);
        Assert.That(session.Log.Snapshot()[^1].Message,
            Does.Contain($"Queued portal {portal.Links.Index + 1}")
                .And.Contain("Opening area for gas flow is 0 of a voxel face. Gas flow is blocked."));
        session.DestroyLinkSet(portal.Links);
        Assert.That(session.Log.Snapshot()[^1].Message,
            Is.EqualTo($"Queued removal of portal {portal.Links.Index + 1} for the next tick."));

        Assert.That(session.RemoveSimulation(second.Id), Is.True);
        Assert.That(session.ActiveSimulationId, Is.EqualTo(first.Id));
    }

    [Test]
    public void CloseProject_RaisesClosingAndClearsState()
    {
        using var session = CreateSession();
        int closing = 0;
        session.ProjectClosing += () => closing++;

        session.CloseProject();

        Assert.That(closing, Is.EqualTo(1));
        Assert.That(session.HasProject, Is.False);
        Assert.That(session.ProjectName, Is.Null);
    }

    [Test]
    public void CreateProject_UsesTheRequestedTickRate()
    {
        using var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Rate", 2, 2, 1, false, TickRate: 960));

        Assert.That(session.World!.TickRate, Is.EqualTo(960));
    }

    [Test]
    public void AccumulatePlayback_RunsInRealTimeAtAnyRate()
    {
        using var slow = CreateSession(false);
        using var fast = new WorkbenchSession();
        fast.CreateProject(new WorkbenchProjectOptions("Fast", 2, 2, 1, false, TickRate: 960));

        Assert.Multiple(() =>
        {
            Assert.That(slow.AccumulatePlayback(0.5f), Is.EqualTo(10));
            Assert.That(fast.AccumulatePlayback(0.5f), Is.EqualTo(480));
            Assert.That(fast.AccumulatePlayback(0.001f), Is.EqualTo(0));
            Assert.That(fast.AccumulatePlayback(0.001f), Is.EqualTo(1));
        });
    }

    [Test]
    public void DefinitionRevision_ChangesOnDefinitionEditsButNotOnTicks()
    {
        using var session = CreateSession();
        session.AddChunk(default, 1);
        long start = session.DefinitionRevision;

        session.Tick(3);
        session.AddVoxelGas(session.GetCell(default, 0, 0, 0), 0, 1f, 300f);
        Assert.That(session.DefinitionRevision, Is.EqualTo(start));

        session.SetSolverEnabled("thermodynamics", false);
        long afterSolver = session.DefinitionRevision;
        session.ApplyConfigChange(c => c.GlobalTemperature = 310f);
        long afterConfig = session.DefinitionRevision;
        session.SetSimulationName(session.Simulations[0].Id, "Renamed");
        long afterName = session.DefinitionRevision;
        session.SeekTick(1);
        long afterSeek = session.DefinitionRevision;

        Assert.Multiple(() =>
        {
            Assert.That(afterSolver, Is.GreaterThan(start));
            Assert.That(afterConfig, Is.GreaterThan(afterSolver));
            Assert.That(afterName, Is.GreaterThan(afterConfig));
            Assert.That(afterSeek, Is.GreaterThan(afterName));
        });
    }

    [Test]
    public void DefinitionRevision_StaysPutWhenASeekKeepsTheConfig()
    {
        using var session = CreateSession();
        session.AddChunk(default, 1);
        session.Tick(6);
        long start = session.DefinitionRevision;
        long timeline = session.TimelineRevision;

        session.SeekTick(2);
        session.SeekTick(5);

        Assert.Multiple(() =>
        {
            Assert.That(session.TimelineRevision, Is.GreaterThan(timeline));
            Assert.That(session.DefinitionRevision, Is.EqualTo(start));
        });
    }

    [Test]
    public void DefinitionRevision_BumpsWhenASeekCrossesAConfigChange()
    {
        using var session = CreateSession();
        session.AddChunk(default, 1);
        session.Tick(3);
        session.ApplyConfigChange(c => c.GlobalTemperature = 310f);
        session.Tick(3);
        long head = session.DefinitionRevision;

        session.SeekTick(session.Timeline!.Position.Tick - 1);
        long withinSegment = session.DefinitionRevision;
        session.SeekTick(1);
        long acrossChange = session.DefinitionRevision;

        Assert.Multiple(() =>
        {
            Assert.That(withinSegment, Is.EqualTo(head));
            Assert.That(acrossChange, Is.GreaterThan(withinSegment));
        });
    }

    [Test]
    public void SolverEdits_ReturnTheMessageTheyLog()
    {
        using var session = CreateSession();

        var disabled = session.SetSolverEnabled("thermodynamics", false);
        var lastAfterDisable = session.Log.Snapshot()[^1];
        int before = session.GetSolverSteps().Single(static step => step.Name == "thermodynamics").Interval;
        var interval = session.SetSolverInterval("thermodynamics", 4);
        var missing = session.SetSolverInterval("missing", 4);
        var lastAfterMissing = session.Log.Snapshot()[^1];

        Assert.Multiple(() =>
        {
            Assert.That(disabled.Applied, Is.True);
            Assert.That(disabled.Message, Is.EqualTo(lastAfterDisable.Message));
            Assert.That(disabled.Level, Is.EqualTo(WorkbenchLogLevel.Info));
            Assert.That(interval.Message, Does.Contain($"from {before} ticks to 4 ticks."));
            Assert.That(missing.Applied, Is.False);
            Assert.That(missing.Message, Is.EqualTo(lastAfterMissing.Message));
            Assert.That(missing.Level, Is.EqualTo(WorkbenchLogLevel.Warn));
        });
    }

    [Test]
    public void TryApplyConfiguration_WithACandidateUpdatesTheLiveConfigOnlyOnSuccess()
    {
        using var session = CombustionFixture.CreateSession();
        var oxygen = session.Config!.GasRegistry[1];
        session.Config.GasRegistry.RemoveAt(1);
        session.ApplyConfigChange(c => c.GasRegistry.Add(oxygen), "restore");
        var live = session.Config;

        var accepted = new AtmosConfig(session.World!.Config) { GlobalTemperature = 305f };
        bool applied = session.TryApplyConfiguration(accepted, out string? acceptedError);
        accepted.GlobalTemperature = 1f;

        var rejected = new AtmosConfig(session.World.Config) { GlobalTemperature = 400f };
        rejected.GasRegistry.RemoveAt(0);
        bool rejectedApplied = session.TryApplyConfiguration(rejected, out string? rejectedError);

        Assert.Multiple(() =>
        {
            Assert.That(applied, Is.True);
            Assert.That(acceptedError, Is.Null);
            Assert.That(rejectedApplied, Is.False);
            Assert.That(rejectedError, Is.Not.Null);
            Assert.That(session.Config, Is.SameAs(live));
            Assert.That(session.Config.GlobalTemperature, Is.EqualTo(305f));
            Assert.That(session.Config.GasRegistry.Count, Is.EqualTo(4));
            Assert.That(session.World.Config.GlobalTemperature, Is.EqualTo(305f));
        });
    }

    [Test]
    public void IgniteVoxel_RecordsTheIgnitionAndIsBlockedWhileInspecting()
    {
        using var session = CreateSession();
        session.AddChunk(default, 1);
        var cell = session.GetCell(default, 1, 1, 0);
        session.Tick(2);

        session.IgniteVoxel(cell, 900f, 0.01f);
        int operations = session.Timeline!.Operations.Count;
        session.Tick(1);
        session.SeekTick(1);

        Assert.Multiple(() =>
        {
            Assert.That(operations, Is.GreaterThan(0));
            // An ignition records a wake and one write each for the source temperature and the source volume.
            var last = session.Timeline.Operations[operations - 1].Operation as AtmosWorldSimulationOperation;
            Assert.That(
                (last?.Operation as WriteChunkFieldOperation)?.Key,
                Is.EqualTo(ReactionIgnition.Fields.SourceVolume.Key));

            Assert.That(() => session.IgniteVoxel(cell, 900f, 0.01f), Throws.InvalidOperationException);
        });
    }

    private static ReactionDefinition LinearReaction()
    {
        return new ReactionDefinition
        {
            Kind = ReactionKind.Linear,
            Inputs = [new ReactionGasAmount(1, 1f), new ReactionGasAmount(2, 1f)],
            Outputs = [new ReactionGasAmount(3, 1f)],
            EnergyBalance = -10f,
            LowTemperature = 400f,
            HighTemperature = 800f,
            LowSpeed = 0.1f,
            HighSpeed = 1f
        };
    }

    private static int CountConfigOperations(WorkbenchSession session)
    {
        return session.Timeline!.Operations.Count(static entry => entry.Operation is SetAtmosWorldConfigOperation);
    }

    [Test]
    public void GetReactions_ListsTheConfiguredHydrogenFire()
    {
        using var session = CombustionFixture.CreateSession();

        var reactions = session.GetReactions();

        Assert.That(reactions, Has.Count.EqualTo(1));
        Assert.That(reactions[0].Kind, Is.EqualTo(ReactionKind.Standard));
        Assert.That(
            ReactionDefinitions.FormatEquation(reactions[0], session.Config!.GasRegistry.ToArray()),
            Is.EqualTo("2 Hydrogen + Oxygen -> 2 Water Vapour"));
    }

    [Test]
    public void ReactionEdits_EachRecordOneConfigOperationAndSurviveSeeks()
    {
        using var session = CombustionFixture.CreateSession();
        session.AddChunk(default, 1);
        session.Tick(2);
        var fire = session.GetReactions()[0];
        var slow = LinearReaction() with { HighSpeed = 0.5f };
        var standard = new ReactionDefinition
        {
            Kind = ReactionKind.Standard,
            Inputs = [new ReactionGasAmount(1, 1f)],
            Outputs = [new ReactionGasAmount(3, 1f)],
            ArrheniusFactor = 2f,
            ActivationEnergy = 1000f,
            Exponents = [new ReactionGasAmount(1, 1f)]
        };

        int before = CountConfigOperations(session);
        int linearId = session.AddReaction(LinearReaction());
        int afterAdd = CountConfigOperations(session);
        session.Tick(2);
        int slowId = session.AddReaction(slow);
        session.Tick(2);

        // Linear reactions come first, so turning reaction 0 into a standard one moves it behind the other linear one.
        int movedId = session.SetReaction(linearId, standard);
        int afterSet = CountConfigOperations(session);
        string changedReaction = session.Log.Snapshot()[^1].Message;
        session.Tick(2);
        var afterSetReactions = session.GetReactions();

        session.RemoveReaction(movedId);
        int afterRemove = CountConfigOperations(session);
        session.Tick(2);
        var head = session.GetReactions();

        session.SeekTick(3);
        var withAdded = session.GetReactions();
        session.SeekTick(1);
        var original = session.GetReactions();
        session.ReturnToHead();
        var returned = session.GetReactions();

        Assert.Multiple(() =>
        {
            Assert.That(linearId, Is.EqualTo(0));
            Assert.That(slowId, Is.EqualTo(1));
            Assert.That(movedId, Is.EqualTo(1));
            Assert.That(changedReaction, Does.Contain("Reaction 0 (now 1).")
                .And.Contain("Rate law changed from linear to standard.")
                .And.Contain("Activation energy set to 1000 J/mol."));
            Assert.That(afterAdd, Is.EqualTo(before + 1));
            Assert.That(afterSet, Is.EqualTo(afterAdd + 2));
            Assert.That(afterRemove, Is.EqualTo(afterSet + 1));
            Assert.That(afterSetReactions, Is.EqualTo(new[] { slow, standard, fire }));
            Assert.That(head, Is.EqualTo(new[] { slow, fire }));
            Assert.That(withAdded, Is.EqualTo(new[] { LinearReaction(), fire }));
            Assert.That(original, Is.EqualTo(new[] { fire }));
            Assert.That(returned, Is.EqualTo(head));
        });
    }

    [Test]
    public void ReactionEdits_RejectInvalidInputAndLeaveTheConfigUnchanged()
    {
        using var session = CombustionFixture.CreateSession();
        var configBefore = session.World!.Config;
        int operations = session.Timeline!.Operations.Count;

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => session.AddReaction(LinearReaction() with { Inputs = [] }));
            Assert.Throws<ArgumentException>(() => session.AddReaction(LinearReaction() with { HighTemperature = 400f }));
            Assert.Throws<ArgumentException>(() =>
                session.SetReaction(0, LinearReaction() with { Outputs = [new ReactionGasAmount(17, 1f)] }));

            Assert.Throws<ArgumentOutOfRangeException>(() => session.SetReaction(1, LinearReaction()));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.RemoveReaction(-1));
            Assert.That(session.World.Config, Is.SameAs(configBefore));
            Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
            Assert.That(session.GetReactions(), Has.Count.EqualTo(1));
            Assert.That(session.Log.Snapshot()[^1].Level, Is.EqualTo(WorkbenchLogLevel.Error));
        });
    }

    [Test]
    public void ReactionEdits_AreBlockedWhileInspecting()
    {
        using var session = CombustionFixture.CreateSession();
        session.AddChunk(default, 1);
        session.Tick(3);
        session.SeekTick(1);

        Assert.Multiple(() =>
        {
            Assert.That(session.GetReactions(), Has.Count.EqualTo(1));
            Assert.Throws<InvalidOperationException>(() => session.AddReaction(LinearReaction()));
            Assert.Throws<InvalidOperationException>(() => session.SetReaction(0, LinearReaction()));
            Assert.Throws<InvalidOperationException>(() => session.RemoveReaction(0));
        });
    }

    [Test]
    public void RemoveGas_StillFailsWhileAReactionNamesTheGas()
    {
        using var session = CombustionFixture.CreateSession();
        session.AddReaction(LinearReaction());

        Assert.Throws<ConfigurationRejectedException>(() => session.RemoveGas(2));
        Assert.That(session.Config!.GasRegistry.Count, Is.EqualTo(4));

        session.RemoveReaction(0);
        session.RemoveGas(2);
        Assert.That(session.Config.GasRegistry.Count, Is.EqualTo(3));
        Assert.That(session.GetReactions()[0].Inputs.Select(static amount => amount.GasId), Is.EqualTo(new[] { 0, 1 }));
    }
}
