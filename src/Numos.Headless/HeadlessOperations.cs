using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Headless.Diagnostics;
using Numos.Headless.Protocol;
using Numos.SimDrawer;
using Numos.Workbench;

namespace Numos.Headless;

/// <summary>
///     Runs protocol operations against one <see cref="WorkbenchSession" />.
/// </summary>
/// <remarks>
///     Each operation reads its request properties, calls the session, and shapes the result.
/// </remarks>
internal sealed partial class HeadlessOperations
{
    private const int MaximumTicksPerRequest = 1_000_000;
    private const int MaximumSamplePoints = 100_000;
    private const int VoxelClassificationUnassigned = 0;

    // Project and simulations.

    private const int DefaultLogEntries = 200;
    private const int MaximumLogEntries = 5000;

    private const int MaximumInlineValues = 65_536;

    /// <summary>
    ///     The operations, with the operation name as the key. Each handler is a static delegate, so the dispatch uses
    ///     no reflection.
    /// </summary>
    private static readonly Dictionary<string, Command> Commands = CreateCommands();

    private readonly WorkbenchSession _session;

    internal HeadlessOperations(WorkbenchSession session)
    {
        _session = session;
    }

    /// <summary>
    ///     Gets the names of all operations in the command table.
    /// </summary>
    internal static IReadOnlyCollection<string> OperationNames => Commands.Keys;

    /// <summary>
    ///     Gets the request properties that an operation reads, other than `protocolVersion`, `id`, and `op`.
    /// </summary>
    /// <returns>The property names, or <see langword="null" /> when no operation has that name.</returns>
    internal static IReadOnlyList<string>? GetOperationProperties(string operation)
    {
        return Commands.TryGetValue(operation, out var command) ? command.Properties : null;
    }

    /// <summary>
    ///     Runs one request.
    /// </summary>
    /// <param name="request">The request that the serializer decoded from <paramref name="root" />.</param>
    /// <param name="root">
    ///     The request JSON. The check for properties that the operation does not read gets the property names from it.
    /// </param>
    /// <exception cref="HeadlessRequestException">
    ///     The operation is unknown, the request contains a property that the operation does not read, or the
    ///     operation must have a project and no project is open.
    /// </exception>
    /// <remarks>
    ///     <see cref="HeadlessRequest" /> is one flat type, so the command table has a list of the properties that each
    ///     operation reads. A property outside the list is an error, even when its value is <c>null</c>. That check
    ///     runs before the project check.
    /// </remarks>
    internal CommandExecution Execute(HeadlessRequest request, JsonElement root)
    {
        string op = request.Op!;
        if (!Commands.TryGetValue(op, out var command))
        {
            throw new HeadlessRequestException(
                "unknownOperation",
                $"Unknown operation '{op}'. See docs/headless_runner.md for supported operations.");
        }

        RejectForeignProperties(command, root);
        if (command.NeedsProject && !_session.HasProject)
        {
            throw new HeadlessRequestException(
                "simulationNotCreated",
                "Create a project with createProject before running this operation.");
        }

        return command.Handler(this, request);
    }

    private static void RejectForeignProperties(Command command, JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            string name = property.Name;
            if (name is "protocolVersion" or "id" or "op")
                continue;

            // The serializer compares names case-sensitively, so this check does the same.
            if (Array.IndexOf(command.Properties, name) < 0)
            {
                throw new HeadlessRequestException(
                    "invalidRequest",
                    $"The '{command.Name}' operation does not take the '{name}' property.");
            }
        }
    }

    /// <summary>
    ///     Builds the command table. To add an operation, add one row here and one handler method.
    /// </summary>
    /// <remarks>
    ///     A row has a list of the properties that its handler, and the helpers that it calls, read from the request.
    ///     If a row does not have a property that the handler reads, correct scripts get an error. The operation
    ///     accepts and ignores a property that nothing reads.
    /// </remarks>
    private static Dictionary<string, Command> CreateCommands()
    {
        var commands = new Dictionary<string, Command>(StringComparer.Ordinal);

        void Add(string name, string[] properties, CommandHandler handler)
        {
            commands.Add(name, new Command(name, false, properties, handler));
        }

        void AddProject(string name, string[] properties, CommandHandler handler)
        {
            commands.Add(name, new Command(name, true, properties, handler));
        }

        // These operations run without a project.
        Add("hello", [], static (o, _) => o.Hello());
        Add("getLog", ["afterSequence", "maxEntries", "minLevel"], static (o, r) => o.GetLog(r));
        Add(
            "createProject",
            [
                "name", "chunkDimensions", "includeDefaultGases", "gasCatalogPath", "config", "solverConfig",
                "gases", "layout", "tickRate"
            ],
            static (o, r) => o.CreateProject(r));

        Add("listLayouts", [], static (_, _) => ListLayouts());
        Add("closeProject", [], static (o, _) => o.CloseProject());
        Add("loadReplay", ["path", "atHead"], static (o, r) => o.LoadReplay(r));
        Add("exit", [], static (o, _) => o.Exit());

        // These operations must have an open project.
        AddProject("importGasCatalog", ["path"], static (o, r) => o.ImportGasCatalog(r));
        AddProject("exportGasCatalog", ["path", "overwrite"], static (o, r) => o.ExportGasCatalog(r));
        AddProject("addSimulation", ["chunkDimensions", "name", "activate"], static (o, r) => o.AddSimulation(r));
        AddProject("removeSimulation", ["simulation"], static (o, r) => o.RemoveSimulation(r));
        AddProject("selectSimulation", ["simulation"], static (o, r) => o.SelectSimulation(r));
        AddProject("listSimulations", [], static (o, _) => o.ListSimulations());
        AddProject("addChunk", ["simulation", "position", "classification"], static (o, r) => o.AddChunk(r));
        AddProject("removeChunk", ["simulation", "position"], static (o, r) => o.RemoveChunk(r));
        AddProject("sealChunk", ["simulation", "position", "displacement"], static (o, r) => o.SealChunk(r));
        AddProject("wakeChunk", ["simulation", "position"], static (o, r) => o.WakeChunk(r));
        AddProject("sleepChunk", ["simulation", "position"], static (o, r) => o.SleepChunk(r));
        AddProject(
            "fillChunk",
            ["simulation", "position", "classification", "displacement"],
            static (o, r) => o.FillChunk(r));

        AddProject(
            "setVoxelClassification",
            ["simulation", "position", "voxel", "classification", "displacement"],
            static (o, r) => o.SetVoxelClassification(r));

        AddProject(
            "setVoxelBlockedFaces",
            ["simulation", "position", "voxel", "blockedFaces"],
            static (o, r) => o.SetVoxelBlockedFaces(r));

        AddProject(
            "setVoxelPermeability",
            ["simulation", "position", "voxel", "permeability"],
            static (o, r) => o.SetVoxelPermeability(r));

        AddProject(
            "changeGasVolume",
            ["simulation", "position", "voxel", "gasVolumeChangeM3", "mode"],
            static (o, r) => o.ChangeGasVolume(r));

        AddProject(
            "setGasVolume",
            ["simulation", "position", "voxel", "gasVolumeM3", "mode"],
            static (o, r) => o.SetGasVolume(r));

        AddProject(
            "resetGasVolume",
            ["simulation", "position", "voxel", "mode"],
            static (o, r) => o.ResetGasVolume(r));

        AddProject(
            "moveOccupiedVolume",
            ["simulation", "from", "to", "volumeM3"],
            static (o, r) => o.MoveOccupiedVolume(r));

        AddProject(
            "setVoxelTemperature",
            ["simulation", "position", "voxel", "temperatureK"],
            static (o, r) => o.SetVoxelTemperature(r));

        AddProject(
            "setChunkField",
            ["simulation", "position", "key", "voxel", "index", "value"],
            static (o, r) => o.SetChunkField(r));

        AddProject(
            "injectGas",
            ["simulation", "position", "voxel", "gasId", "moles", "temperatureK", "vent"],
            static (o, r) => o.InjectGas(r));

        AddProject("clearVoxelGas", ["simulation", "position", "voxel"], static (o, r) => o.ClearVoxelGas(r));
        AddProject(
            "editRegion",
            [
                "simulation", "min", "max", "createChunks", "classification", "blockedFaces", "permeability",
                "clearGas", "temperatureK", "gas", "gasTemperatureK", "velocity", "displacement"
            ],
            static (o, r) => o.EditRegion(r));

        AddProject(
            "sampleVoxels",
            ["simulation", "points", "fields", "schlierenReference"],
            static (o, r) => o.SampleVoxels(r));

        AddProject(
            "exportField",
            ["simulation", "fields", "region", "slice", "path", "format", "schlierenReference"],
            static (o, r) => o.ExportField(r));

        AddProject(
            "renderSlice",
            ["simulation", "axis", "index", "path", "visualization", "scale", "range", "levels", "schlierenReference"],
            static (o, r) => o.RenderSlice(r));

        AddProject("addGas", ["gas"], static (o, r) => o.AddGas(r));
        AddProject("removeGas", ["gasId"], static (o, r) => o.RemoveGas(r));
        AddProject("updateGas", ["gasId", "components", "removeComponents"], static (o, r) => o.UpdateGas(r));
        AddProject("listGases", [], static (o, _) => o.ListGases());
        AddProject("updateConfig", ["config", "solverConfig"], static (o, r) => o.UpdateConfig(r));
        AddProject("getConfig", [], static (o, _) => o.GetConfig());
        AddProject("describeConfig", [], static (o, _) => o.DescribeConfig());
        AddProject("resetSolverConfig", ["key"], static (o, r) => o.ResetSolverConfig(r));
        AddProject("listSolvers", [], static (o, _) => o.ListSolvers());
        AddProject("setSolverEnabled", ["solver", "enabled"], static (o, r) => o.SetSolverEnabled(r));
        AddProject("setSolverInterval", ["solver", "interval"], static (o, r) => o.SetSolverInterval(r));
        AddProject("resetSolvers", ["layout"], static (o, r) => o.ResetSolvers(r));
        AddProject("setSolverLayout", ["stages"], static (o, r) => o.SetSolverLayout(r));
        AddProject("applyTransportPreset", ["layout"], static (o, r) => o.ApplyTransportPreset(r));
        AddProject("listSolverCatalog", [], static (o, _) => o.ListSolverCatalog());
        AddProject("addSolver", ["name", "before", "after", "interval"], static (o, r) => o.AddSolver(r));
        AddProject("removeSolver", ["name"], static (o, r) => o.RemoveSolver(r));
        AddProject("getSolverState", ["solver"], static (o, r) => o.GetSolverState(r));
        AddProject("setSolverState", ["solver", "member", "value"], static (o, r) => o.SetSolverState(r));
        AddProject("getSimulationComponents", ["simulation"], static (o, r) => o.GetSimulationComponents(r));
        AddProject(
            "setSimulationComponentState",
            ["simulation", "key", "member", "value"],
            static (o, r) => o.SetSimulationComponentState(r));

        AddProject("createPortal", ["first", "second", "flags", "areaFraction"], static (o, r) => o.CreatePortal(r));
        AddProject(
            "createDock",
            ["first", "second", "flags", "areaFraction", "rotation", "flipU", "flipV"],
            static (o, r) => o.CreateDock(r));

        AddProject("destroyLinkSet", ["linkSet"], static (o, r) => o.DestroyLinkSet(r));
        AddProject("listLinkSets", [], static (o, _) => o.ListLinkSets());
        AddProject(
            "tick",
            ["count", "seconds", "progressInterval", "probes", "simulation"],
            static (o, r) => o.Tick(r));

        AddProject("stepForward", [], static (o, _) => o.StepForward());
        AddProject("seekTick", ["tick"], static (o, r) => o.SeekTick(r));
        AddProject("returnToHead", [], static (o, _) => o.ReturnToHead());
        AddProject("createBranch", [], static (o, _) => o.CreateBranch());
        AddProject("selectBranch", ["branchId", "tick"], static (o, r) => o.SelectBranch(r));
        AddProject("continueBranch", [], static (o, _) => o.ContinueBranch());
        AddProject("listBranches", [], static (o, _) => o.ListBranches());
        AddProject("timelineInfo", [], static (o, _) => o.TimelineInformation());
        AddProject("verifyDeterminism", ["ticks"], static (o, r) => o.VerifyDeterminism(r));
        AddProject("saveReplay", ["path", "throughCurrentPosition", "overwrite"], static (o, r) => o.SaveReplay(r));
        AddProject(
            "observe",
            ["simulation", "position", "voxel", "includeVoxels", "onlyGasBearingVoxels", "maxIssueLocations"],
            static (o, r) => o.Observe(r));

        AddProject("igniteVoxel", ["simulation", "position", "voxel", "temperatureK", "volumeM3"], static (o, r) => o.IgniteVoxel(r));
        AddProject("createMixture", ["volumeM3", "temperatureK"], static (o, r) => o.CreateMixture(r));
        AddProject("releaseMixture", ["mixture"], static (o, r) => o.ReleaseMixture(r));
        AddProject("clearMixture", ["mixture"], static (o, r) => o.ClearMixture(r));
        AddProject("listMixtures", [], static (o, _) => o.ListMixtures());
        AddProject("setMixtureVolume", ["mixture", "volumeM3"], static (o, r) => o.SetMixtureVolume(r));
        AddProject("setMixtureTemperature", ["mixture", "temperatureK"], static (o, r) => o.SetMixtureTemperature(r));
        AddProject("addMixtureGas", ["mixture", "gasId", "moles", "temperatureK"], static (o, r) => o.AddMixtureGas(r));
        AddProject("setMixtureGas", ["mixture", "gasId", "moles"], static (o, r) => o.SetMixtureGas(r));
        AddProject("fillMixtureFromReaction", ["mixture", "reactionId", "extent"], static (o, r) => o.FillMixtureFromReaction(r));
        AddProject("igniteMixture", ["mixture", "temperatureK", "volumeM3"], static (o, r) => o.IgniteMixture(r));
        AddProject("listReactions", [], static (o, _) => o.ListReactions());
        AddProject("addReaction", ["reaction"], static (o, r) => o.AddReaction(r));
        AddProject("setReaction", ["reactionId", "reaction"], static (o, r) => o.SetReaction(r));
        AddProject("removeReaction", ["reactionId"], static (o, r) => o.RemoveReaction(r));

        return commands;
    }

    internal SessionState? GetState()
    {
        if (!_session.HasProject)
            return null;

        var simulation = _session.ActiveSimulation;
        return new SessionState
        {
            Project = _session.ProjectName!,
            Simulation = simulation == null ? null : _session.GetSimulationName(simulation.Id),
            SimulationId = simulation?.Id.Index,
            SimulationCount = _session.Simulations.Count,
            Tick = _session.World!.TickCount,
            TickRate = _session.World.TickRate,
            SimulatedTime = _session.World.SimulatedTime,
            ChunkCount = simulation?.ChunkCount ?? 0,
            GasCount = _session.Config!.GasRegistry.Count,
            Inspecting = _session.IsInspecting
        };
    }

    private CommandExecution GetLog(HeadlessRequest request)
    {
        long after = request.AfterSequence ?? 0;
        int maximum = request.MaxEntries ?? DefaultLogEntries;
        if (maximum < 1 || maximum > MaximumLogEntries)
        {
            throw new HeadlessRequestException(
                "invalidProperty",
                $"maxEntries must be from 1 to {MaximumLogEntries}.");
        }

        var minimum = request.MinLevel switch
        {
            null => WorkbenchLogLevel.Debug,
            "debug" => WorkbenchLogLevel.Debug,
            "info" => WorkbenchLogLevel.Info,
            "warn" => WorkbenchLogLevel.Warn,
            "error" => WorkbenchLogLevel.Error,
            "fatal" => WorkbenchLogLevel.Fatal,
            _ => throw new HeadlessRequestException(
                "invalidProperty",
                "minLevel must be debug, info, warn, error, or fatal.")
        };

        var snapshot = _session.Log.Snapshot();
        var entries = new List<LogEntryInfo>();
        bool more = false;
        foreach (var entry in snapshot)
        {
            if (entry.Sequence <= after || entry.Level < minimum)
                continue;

            if (entries.Count == maximum)
            {
                more = true;
                break;
            }

            entries.Add(
                new LogEntryInfo
                {
                    Sequence = entry.Sequence,
                    Timestamp = entry.Timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
                    Level = entry.Level.ToString().ToLowerInvariant(),
                    Tick = entry.Tick,
                    Branch = entry.Branch,
                    Source = entry.Source,
                    Message = entry.Message
                });
        }

        return Result(
            new CommandResult
            {
                Log = new LogInfo
                {
                    Entries = [.. entries],
                    LatestSequence = snapshot.Length == 0 ? 0 : snapshot[^1].Sequence,
                    More = more
                }
            });
    }

    private CommandExecution Hello()
    {
        return Result(
            new CommandResult
            {
                Hello = new HelloInfo
                {
                    Protocol = HeadlessCommandHost.ProtocolVersion,
                    Host = _session.Host.Name,
                    HostVersion = _session.Host.Version,
                    CoreSimVersion = CoreSimBuildInfo.PackageVersion
                }
            });
    }

    private CommandExecution CreateProject(HeadlessRequest request)
    {
        var dimensions = Require(request.ChunkDimensions, "chunkDimensions");
        var options = new WorkbenchProjectOptions(
            request.Name,
            dimensions.X,
            dimensions.Y,
            dimensions.Z,
            request.IncludeDefaultGases ?? false,
            ParseLayout(request),
            ParseTickRate(request.TickRate) ?? AtmosWorld.DefaultTickRate);

        GasCatalog? catalog = null;
        if (request.GasCatalogPath is { } path)
        {
            if (request.IncludeDefaultGases == true || request.Gases != null)
                throw new HeadlessRequestException(
                    "invalidRequest", "gasCatalogPath conflicts with includeDefaultGases:true or gases.");

            catalog = GasCatalogYaml.Load(RequirePath(path, "gasCatalogPath"));
        }

        var edits = ReadConfigEdits(request);
        var gases = new List<(GasProperties Gas, GasComponentEntry[] Components)>();
        foreach (var gas in request.Gases ?? [])
        {
            if (gas == null)
                throw new HeadlessRequestException("invalidGas", "The gases array cannot contain null entries.");

            var properties = gas.ToProperties();
            gases.Add((properties, ReadGasComponents(gas, properties.Name)));
        }

        // The edits change the configuration before the session starts the timeline, so the timeline records no change.
        _session.CreateProject(
            options,
            config =>
            {
                catalog?.ApplyTo(config);
                AtmosConfigEditor.Apply(config, edits);
                foreach ((GasProperties properties, GasComponentEntry[] components) in gases)
                {
                    int gasId = config.GasRegistry.Count;
                    config.GasRegistry.Add(properties);
                    foreach (GasComponentEntry component in components)
                        config.GasRegistry.SetComponent(gasId, component);
                }
            });

        return new CommandExecution();
    }

    private CommandExecution ImportGasCatalog(HeadlessRequest request)
    {
        string path = Path.GetFullPath(RequirePath(request));
        _session.ReplaceGasCatalog(GasCatalogYaml.Load(path), path);
        return Result(new CommandResult { Path = path });
    }

    private CommandExecution ExportGasCatalog(HeadlessRequest request)
    {
        string path = Path.GetFullPath(RequirePath(request));
        var config = new AtmosConfig(_session.World!.Config);
        GasCatalogYaml.Save(path, GasCatalog.FromConfig(config), request.Overwrite ?? false);
        return Result(new CommandResult { Path = path });
    }

    private static int? ParseTickRate(int? value)
    {
        if (value is not { } rate)
            return null;

        if (!AtmosWorld.IsValidTickRate(rate))
            throw new HeadlessRequestException("invalidRequest", "tickRate must be a multiple of 20 from 20 to 100000.");

        return rate;
    }

    /// <returns>A registered layout name, or <see langword="null" /> when the request has no layout name.</returns>
    /// <exception cref="HeadlessRequestException">No layout has the name.</exception>
    private static string? ParseLayout(HeadlessRequest request)
    {
        if (request.Layout is not { } name)
            return null;

        if (!AtmosSolverLayoutCatalog.TryGet(name, out _))
        {
            throw new HeadlessRequestException(
                "unknownLayout",
                $"No solver layout named '{name}' is registered. Send listLayouts for the names.");
        }

        return name;
    }

    private static CommandExecution ListLayouts()
    {
        return Result(
            new CommandResult
            {
                Layouts = [.. AtmosSolverLayoutCatalog.Names],
                DefaultLayout = AtmosSolverLayoutCatalog.Default?.Name
            });
    }

    private CommandExecution CloseProject()
    {
        _session.CloseProject();
        return new CommandExecution();
    }

    private CommandExecution AddSimulation(HeadlessRequest request)
    {
        var dimensions = Require(request.ChunkDimensions, "chunkDimensions");
        var simulation = _session.AddSimulation(
            dimensions.X,
            dimensions.Y,
            dimensions.Z,
            request.Name,
            request.Activate ?? true);

        return Result(
            new CommandResult
            {
                SimulationId = simulation.Id.Index,
                SimulationName = _session.GetSimulationName(simulation.Id)
            });
    }

    private CommandExecution RemoveSimulation(HeadlessRequest request)
    {
        var id = RequireSimulationId(request.Simulation);
        bool removed = _session.RemoveSimulation(id);
        return Result(new CommandResult { Changed = removed });
    }

    private CommandExecution SelectSimulation(HeadlessRequest request)
    {
        var id = RequireSimulationId(request.Simulation);
        _session.SetActiveSimulation(id);
        return Result(
            new CommandResult
            {
                SimulationId = id.Index,
                SimulationName = _session.GetSimulationName(id)
            });
    }

    private CommandExecution ListSimulations()
    {
        var simulations = _session.Simulations
            .Select(simulation => new SimulationInfo
            {
                Id = simulation.Id.Index,
                Name = _session.GetSimulationName(simulation.Id),
                Active = simulation.Id == _session.ActiveSimulationId,
                ChunkDimensions = Coordinate.From(simulation.ChunkDimensions),
                ChunkCount = simulation.ChunkCount
            })
            .ToArray();

        return Result(new CommandResult { Simulations = simulations });
    }

    // Chunks and voxels.

    private CommandExecution AddChunk(HeadlessRequest request)
    {
        var position = Require(request.Position, "position");
        _session.AddChunk(
            position.ToInt3(),
            request.Classification ?? VoxelClassificationUnassigned,
            ResolveSimulation(request.Simulation));

        return Result(new CommandResult { Position = position });
    }

    private CommandExecution RemoveChunk(HeadlessRequest request)
    {
        var position = Require(request.Position, "position");
        bool changed = _session.RemoveChunk(position.ToInt3(), ResolveSimulation(request.Simulation));
        return Result(new CommandResult { Position = position, Changed = changed });
    }

    private CommandExecution SealChunk(HeadlessRequest request)
    {
        var position = Require(request.Position, "position");
        _session.SealChunk(
            position.ToInt3(),
            ResolveSimulation(request.Simulation),
            ParseDisplacement(request.Displacement));

        return Result(new CommandResult { Position = position });
    }

    private CommandExecution WakeChunk(HeadlessRequest request)
    {
        _session.WakeChunk(Require(request.Position, "position").ToInt3(), ResolveSimulation(request.Simulation));
        return new CommandExecution();
    }

    private CommandExecution SleepChunk(HeadlessRequest request)
    {
        _session.SleepChunk(Require(request.Position, "position").ToInt3(), ResolveSimulation(request.Simulation));
        return new CommandExecution();
    }

    private CommandExecution FillChunk(HeadlessRequest request)
    {
        var position = Require(request.Position, "position");
        int classification = Require(request.Classification, "classification");
        _session.FillChunk(
            position.ToInt3(),
            classification,
            ResolveSimulation(request.Simulation),
            ParseDisplacement(request.Displacement));

        return Result(new CommandResult { Position = position });
    }

    private VoxelCell Cell(HeadlessRequest request)
    {
        var position = Require(request.Position, "position");
        var voxel = Require(request.Voxel, "voxel");
        return _session.GetCell(
            position.ToInt3(),
            voxel.X,
            voxel.Y,
            voxel.Z,
            ResolveSimulation(request.Simulation));
    }

    private CommandExecution SetVoxelClassification(HeadlessRequest request)
    {
        var cell = Cell(request);
        _session.SetVoxelClassification(
            cell,
            Require(request.Classification, "classification"),
            ResolveSimulation(request.Simulation),
            ParseDisplacement(request.Displacement));

        return new CommandExecution();
    }

    private CommandExecution SetVoxelBlockedFaces(HeadlessRequest request)
    {
        var cell = Cell(request);
        var faces = ParseBlockedFaces(Require(request.BlockedFaces, "blockedFaces"));
        var simulation = ResolveSimulation(request.Simulation);
        RequireAirVoxel(cell, simulation);
        _session.SetVoxelBlockedFaces(cell, faces, simulation);
        return new CommandExecution();
    }

    private CommandExecution SetVoxelPermeability(HeadlessRequest request)
    {
        var cell = Cell(request);
        float permeability = ParsePermeability(Require(request.Permeability, "permeability"));
        var simulation = ResolveSimulation(request.Simulation);
        RequireAirVoxel(cell, simulation);
        _session.SetVoxelPermeability(cell, permeability, simulation);
        return new CommandExecution();
    }

    private CommandExecution ChangeGasVolume(HeadlessRequest request)
    {
        var cell = Cell(request);
        float change = Require(request.GasVolumeChangeM3, "gasVolumeChangeM3");
        var mode = ParseGasVolumeMode(request.Mode);
        var simulation = ResolveSimulation(request.Simulation);
        RequireAirVoxel(cell, simulation);
        float applied = _session.ChangeVoxelGasVolume(cell, change, mode, simulation);
        return Result(
            new CommandResult
            {
                GasVolumeChangeM3 = applied,
                GasVolumeM3 = _session.GetVoxelGasVolume(cell, simulation)
            });
    }

    private CommandExecution SetGasVolume(HeadlessRequest request)
    {
        var cell = Cell(request);
        float gasVolume = Require(request.GasVolumeM3, "gasVolumeM3");
        var mode = ParseGasVolumeMode(request.Mode);
        var simulation = ResolveSimulation(request.Simulation);
        RequireAirVoxel(cell, simulation);
        return Result(new CommandResult { GasVolumeM3 = _session.SetVoxelGasVolume(cell, gasVolume, mode, simulation) });
    }

    private CommandExecution ResetGasVolume(HeadlessRequest request)
    {
        var cell = Cell(request);
        var mode = ParseGasVolumeMode(request.Mode);
        var simulation = ResolveSimulation(request.Simulation);
        RequireAirVoxel(cell, simulation);
        return Result(new CommandResult { GasVolumeM3 = _session.ResetVoxelGasVolume(cell, mode, simulation) });
    }

    private CommandExecution MoveOccupiedVolume(HeadlessRequest request)
    {
        var simulation = ResolveSimulation(request.Simulation);
        var from = Cell(Require(request.From, "from"), "from", simulation);
        var to = Cell(Require(request.To, "to"), "to", simulation);
        float volume = Require(request.VolumeM3, "volumeM3");
        RequireAirVoxel(from, simulation);
        RequireAirVoxel(to, simulation);
        return Result(new CommandResult { VolumeM3 = _session.MoveVoxelOccupiedVolume(from, to, volume, simulation) });
    }

    private VoxelCell Cell(VoxelReference reference, string property, AtmosSimulationId? simulation)
    {
        var position = Require(reference.Position, property + ".position");
        var voxel = Require(reference.Voxel, property + ".voxel");
        return _session.GetCell(position.ToInt3(), voxel.X, voxel.Y, voxel.Z, simulation);
    }

    private static GasVolumeMode ParseGasVolumeMode(string? mode)
    {
        return mode switch
        {
            null => throw Missing("mode"),
            "compress" => GasVolumeMode.Compress,
            "displace" => GasVolumeMode.Displace,
            "delete" => GasVolumeMode.Delete,
            _ => throw new HeadlessRequestException(
                "invalidValue",
                $"mode must be \"compress\", \"displace\" or \"delete\", not \"{mode}\".")
        };
    }

    private void RequireAirVoxel(VoxelCell cell, AtmosSimulationId? simulation)
    {
        var classification = new VoxelClassification(_session.GetVoxelFaceData(cell, simulation).Classification);
        if (classification.IsSolid || classification.IsVoid)
        {
            throw new HeadlessRequestException(
                "voxelNotAir",
                $"Voxel {cell.LocalIndex} of chunk {cell.ChunkPosition} is {(classification.IsSolid ? "solid" : "void")}. " +
                "Only air voxels hold blocked faces, permeability and occupied volume.");
        }
    }

    private static VoxelFaces ParseBlockedFaces(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetInt32(out int mask):
                if (mask < 0 || mask > (int)VoxelFaces.All)
                {
                    throw new HeadlessRequestException(
                        "invalidValue",
                        $"blockedFaces must be a mask from 0 to {(int)VoxelFaces.All}, not {mask}.");
                }

                return (VoxelFaces)mask;
            case JsonValueKind.Array:
                var faces = VoxelFaces.None;
                foreach (var item in value.EnumerateArray())
                {
                    int slot = item.ValueKind == JsonValueKind.String
                        ? Array.IndexOf(VoxelFaceNames.Names, item.GetString())
                        : -1;

                    if (slot < 0)
                    {
                        throw new HeadlessRequestException(
                            "invalidValue",
                            $"blockedFaces names must be {string.Join(", ", VoxelFaceNames.Names)}, not {item.GetRawText()}.");
                    }

                    faces |= VoxelFaceDirections.FromSlot(slot);
                }

                return faces;
            default:
                throw new HeadlessRequestException(
                    "invalidValue",
                    "blockedFaces must be an integer mask or an array of face names.");
        }
    }

    private static float ParsePermeability(float permeability)
    {
        if (!VoxelPermeability.IsValid(permeability))
        {
            throw new HeadlessRequestException(
                "invalidValue",
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"permeability must be a normal number above 0 and at most 1, not {permeability:G9}."));
        }

        return permeability;
    }

    private static GasDisplacement ParseDisplacement(string? displacement)
    {
        return displacement switch
        {
            null or "delete" => GasDisplacement.Delete,
            "displace" => GasDisplacement.Displace,
            _ => throw new HeadlessRequestException(
                "invalidValue",
                $"displacement must be \"delete\" or \"displace\", not \"{displacement}\".")
        };
    }

    private CommandExecution SetVoxelTemperature(HeadlessRequest request)
    {
        var cell = Cell(request);
        _session.SetVoxelTemperature(cell, Require(request.TemperatureK, "temperatureK"), ResolveSimulation(request.Simulation));
        return new CommandExecution();
    }

    private CommandExecution InjectGas(HeadlessRequest request)
    {
        var cell = Cell(request);
        int gasId = Require(request.GasId, "gasId");
        RequireRegisteredGas(gasId);
        float moles = Require(request.Moles, "moles");
        float temperature = Require(request.TemperatureK, "temperatureK");
        _session.AddVoxelGas(cell, gasId, moles, temperature, ResolveSimulation(request.Simulation), request.Vent ?? false);
        return new CommandExecution();
    }

    private CommandExecution ClearVoxelGas(HeadlessRequest request)
    {
        _session.ClearVoxelGas(Cell(request), ResolveSimulation(request.Simulation));
        return new CommandExecution();
    }

    private void RequireRegisteredGas(int gasId)
    {
        if (gasId < 0 || gasId >= _session.Config!.GasRegistry.Count)
            throw new HeadlessRequestException("gasNotFound", $"No gas is registered with ID {gasId}.");
    }

    // Regions and sampling.

    private static VoxelBox Box(HeadlessRequest request)
    {
        var min = Require(request.Min, "min");
        var max = Require(request.Max, "max");
        return new VoxelBox(min.ToInt3(), max.ToInt3());
    }

    private CommandExecution EditRegion(HeadlessRequest request)
    {
        var box = Box(request);
        if (!box.IsValid)
            throw new HeadlessRequestException("invalidRegion", "Region max must be at least min on every axis.");

        var displacement = ParseDisplacement(request.Displacement);
        if (displacement == GasDisplacement.Displace && request.Classification == null)
        {
            throw new HeadlessRequestException(
                "invalidValue",
                "displacement \"displace\" needs a classification.");
        }

        RegionGas[] gases = [];
        if (request.Gas is { } gasElement)
        {
            var parsed = gasElement.Deserialize(HeadlessJsonContext.Default.RegionGasRequestArray);
            if (parsed == null)
                throw new HeadlessRequestException("invalidRequest", "The 'gas' property must be an array.");

            gases = parsed.Select(gas => new RegionGas(
                    gas?.GasId ?? throw new HeadlessRequestException("missingProperty", "Every region gas needs a 'gasId'."),
                    gas.Moles,
                    gas.PartialPressurePa))
                .ToArray();
        }

        var edit = new RegionEdit(
            request.CreateChunks ?? false,
            request.Classification,
            request.ClearGas ?? false,
            request.TemperatureK,
            gases,
            request.GasTemperatureK,
            ParseVelocity(request.Velocity),
            request.BlockedFaces is { ValueKind: not JsonValueKind.Null } faces ? ParseBlockedFaces(faces) : null,
            request.Permeability is { } permeability ? ParsePermeability(permeability) : null,
            displacement);

        var result = _session.EditRegion(box, edit, ResolveSimulation(request.Simulation));
        return Result(
            new CommandResult
            {
                Region = new RegionEditInfo
                {
                    VoxelsEdited = result.VoxelsEdited,
                    VoxelsSkipped = result.VoxelsSkipped,
                    ChunksTouched = result.ChunksTouched,
                    ChunksCreated = result.ChunksCreated,
                    MolesPerVoxel = result.MolesPerVoxel.ToArray(),
                    VelocityVoxels = result.VelocityVoxels,
                    SolidOrVoidVoxelsSkipped = result.SolidOrVoidVoxelsSkipped
                }
            });
    }

    private static Vector3? ParseVelocity(VelocityRequest? velocity)
    {
        if (velocity == null)
            return null;

        float x = Require(velocity.X, "velocity.x");
        float y = Require(velocity.Y, "velocity.y");
        float z = Require(velocity.Z, "velocity.z");
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            throw new HeadlessRequestException(
                "invalidRequest",
                "velocity components must be finite numbers in m/s.");
        }

        return new Vector3(x, y, z);
    }

    private static WorkbenchFieldOptions ParseFieldOptions(float? schlierenReference, string property)
    {
        if (schlierenReference is { } reference && (!float.IsFinite(reference) || reference <= 0f))
            throw new HeadlessRequestException("invalidRequest", $"{property} must be a positive number in kg/m4.");

        return new WorkbenchFieldOptions(schlierenReference);
    }

    private CommandExecution SampleVoxels(HeadlessRequest request)
    {
        var points = Require(request.Points, "points");
        string[] fields = RequireFields(request);
        if (points.Length > MaximumSamplePoints)
        {
            throw new HeadlessRequestException(
                "invalidRequest",
                $"points can hold at most {MaximumSamplePoints} entries. Use exportField for larger extents.");
        }

        float[] flat = _session.SampleVoxels(
            points.Select(static point => point.ToInt3()).ToArray(),
            fields,
            ResolveSimulation(request.Simulation),
            ParseFieldOptions(request.SchlierenReference, "schlierenReference"));

        float[][] rows = new float[points.Length][];
        for (int row = 0; row < rows.Length; row++)
            rows[row] = flat.AsSpan(row * fields.Length, fields.Length).ToArray();

        return Result(
            new CommandResult
            {
                Samples = new SampleInfo { Fields = fields, Points = points, Values = rows }
            });
    }

    private string[] RequireFields(HeadlessRequest request)
    {
        return RequireFields(request.Fields, "fields");
    }

    private string[] RequireFields(string[]? names, string property)
    {
        string[] fields = Require(names, property);
        if (fields.Length == 0)
            throw new HeadlessRequestException("missingProperty", $"The '{property}' property needs at least one name.");

        foreach (string name in fields)
        {
            if (!_session.Fields.TryResolve(name, out _))
            {
                throw new HeadlessRequestException(
                    "fieldNotFound",
                    $"Unknown field '{name}'. Known fields: {string.Join(", ", _session.Fields.Names)}, moles:<gasId>, schlieren:<k>.");
            }
        }

        return fields;
    }

    private static SliceAxis ParseAxis(string? text, string property)
    {
        return (text ?? throw Missing(property)).Trim().ToLowerInvariant() switch
        {
            "x" => SliceAxis.X,
            "y" => SliceAxis.Y,
            "z" => SliceAxis.Z,
            _ => throw new HeadlessRequestException("invalidRequest", $"{property} must be x, y, or z.")
        };
    }

    private CommandExecution ExportField(HeadlessRequest request)
    {
        string[] fields = RequireFields(request);
        var simulation = ResolveSimulation(request.Simulation);
        string format = (request.Format ?? "npy").ToLowerInvariant();
        if (format is not ("npy" or "json"))
            throw new HeadlessRequestException("invalidRequest", "format must be npy or json.");

        if ((request.Region == null) == (request.Slice == null))
            throw new HeadlessRequestException("invalidRequest", "Give exactly one of region and slice.");

        string? path = format == "npy" ? RequirePath(request) : null;
        var options = ParseFieldOptions(request.SchlierenReference, "schlierenReference");
        IReadOnlyList<FieldExport> exports;
        if (request.Region is { } region)
        {
            var box = new VoxelBox(
                Require(region.Min, "region.min").ToInt3(),
                Require(region.Max, "region.max").ToInt3());

            if (!box.IsValid)
                throw new HeadlessRequestException("invalidRegion", "Region max must be at least min on every axis.");

            CheckInlineSize(format, box.VoxelCount);
            exports = path == null
                ? _session.ReadRegion(box, fields, simulation, options)
                : _session.ExportRegion(box, fields, path, simulation, options);
        }
        else
        {
            var slice = request.Slice!;
            var axis = ParseAxis(slice.Axis, "slice.axis");
            int index = Require(slice.Index, "slice.index");
            if (path == null)
            {
                var box = _session.GetSliceBox(axis, index, simulation);
                CheckInlineSize(format, box.VoxelCount);
                exports = _session.ReadRegion(box, fields, simulation, options);
                int[] shape = WorkbenchSession.GetSliceShape(axis, box);
                exports = exports.Select(export => export with { Shape = shape }).ToArray();
            }
            else
            {
                exports = _session.ExportSlice(axis, index, fields, path, simulation, options);
            }
        }

        return Result(
            new CommandResult
            {
                Export = new ExportInfo
                {
                    Format = format,
                    Files = exports
                        .Select(export => new ExportFileInfo
                        {
                            Field = export.Field,
                            Unit = export.Unit,
                            Path = export.Path,
                            Shape = export.Shape,
                            Min = export.Minimum,
                            Max = export.Maximum,
                            Values = format == "json" ? export.Values : null
                        })
                        .ToArray()
                }
            });
    }

    private static void CheckInlineSize(string format, long voxelCount)
    {
        if (format == "json" && voxelCount > MaximumInlineValues)
        {
            throw new HeadlessRequestException(
                "invalidRequest",
                $"format json holds at most {MaximumInlineValues} values per field. Use npy for larger extents.");
        }
    }

    private CommandExecution RenderSlice(HeadlessRequest request)
    {
        var axis = ParseAxis(request.Axis, "axis");
        int index = Require(request.Index, "index");
        string path = RequirePath(request);
        int scale = request.Scale ?? 1;
        if (scale < 1)
            throw new HeadlessRequestException("invalidRequest", "scale must be at least 1.");

        VisualizationRange? range = null;
        if (request.Range is { } requested)
        {
            float minimum = Require(requested.Min, "range.min");
            float maximum = Require(requested.Max, "range.max");
            if (!float.IsFinite(minimum) || !float.IsFinite(maximum) || maximum <= minimum)
                throw new HeadlessRequestException("invalidRequest", "range must be finite with max above min.");

            range = new VisualizationRange(minimum, maximum, request.Levels ?? 256);
        }

        var image = _session.RenderSlice(
            axis,
            index,
            request.Visualization ?? BuiltInVisualizationIds.Pressure,
            range,
            scale,
            request.Levels ?? 256,
            ResolveSimulation(request.Simulation),
            ParseFieldOptions(request.SchlierenReference, "schlierenReference"));

        string fullPath = Path.GetFullPath(path);
        PngEncoder.WriteFile(fullPath, image.Width, image.Height, image.Rgba);
        return Result(
            new CommandResult
            {
                Render = new RenderInfo
                {
                    Path = fullPath,
                    Width = image.Width,
                    Height = image.Height,
                    RangeMin = image.RangeMinimum,
                    RangeMax = image.RangeMaximum
                }
            });
    }

    // Gases and configuration.

    private CommandExecution AddGas(HeadlessRequest request)
    {
        var element = Require(request.Gas, "gas");
        var definition = element.Deserialize(HeadlessJsonContext.Default.GasDefinition) ??
                         throw new HeadlessRequestException("invalidGas", "The 'gas' property must be an object.");

        var gas = definition.ToProperties();
        int gasId = _session.AddGas(gas, ReadGasComponents(definition, gas.Name));
        return Result(new CommandResult { GasId = gasId });
    }

    private CommandExecution RemoveGas(HeadlessRequest request)
    {
        int gasId = Require(request.GasId, "gasId");
        RequireRegisteredGas(gasId);
        _session.RemoveGas(gasId);
        return new CommandExecution();
    }

    private CommandExecution ListGases()
    {
        return Result(new CommandResult { Gases = SimulationStateAnalyzer.CreateConfigurationReport(_session.Config!).Gases });
    }

    private CommandExecution GetConfig()
    {
        return Result(new CommandResult { Config = SimulationStateAnalyzer.CreateConfigurationReport(_session.Config!) });
    }

    // Solvers and topology.

    private CommandExecution ListSolvers()
    {
        return Result(new CommandResult { Solvers = SolverReports() });
    }

    private SolverStepReport[] SolverReports()
    {
        return _session.GetSolverSteps()
            .Select(static step => new SolverStepReport(
                step.Name,
                step.IsEnabled,
                step.Kind == AtmosWorldSolverKind.Catalog ? "catalog" : "host",
                step.Interval))
            .ToArray();
    }

    private CommandExecution SetSolverEnabled(HeadlessRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Solver))
            throw Missing("solver");

        bool enabled = Require(request.Enabled, "enabled");
        if (!_session.SetSolverEnabled(request.Solver, enabled).Applied)
        {
            throw new HeadlessRequestException(
                "solverNotFound",
                $"No solver stage named '{request.Solver}' is registered.");
        }

        return Result(new CommandResult { Changed = true });
    }

    private CommandExecution SetSolverInterval(HeadlessRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Solver))
            throw Missing("solver");

        int interval = Require(request.Interval, "interval");
        if (interval < 1)
            throw new HeadlessRequestException("invalidRequest", "interval must be at least 1.");

        // SetInterval reports whether the stage exists, not whether its interval changed.
        string name = request.Solver;
        bool unchanged = _session.World!.Solvers.Steps.Any(step => step.Name == name && step.Interval == interval);
        if (!_session.SetSolverInterval(name, interval).Applied)
        {
            throw new HeadlessRequestException(
                "solverNotFound",
                $"No solver stage named '{request.Solver}' is registered.");
        }

        return Result(new CommandResult { Changed = !unchanged });
    }

    private CommandExecution ResetSolvers(HeadlessRequest request)
    {
        bool full = _session.ResetSolvers(ParseLayout(request)).Applied;
        return Result(new CommandResult { Changed = full });
    }

    private CommandExecution SetSolverLayout(HeadlessRequest request)
    {
        if (request.Stages is not { } stages)
            throw Missing("stages");

        var layout = new AtmosWorldSolverLayoutEntry[stages.Length];
        for (int index = 0; index < stages.Length; index++)
        {
            string property = $"stages[{index}]";
            if (stages[index] is not { } stage || string.IsNullOrWhiteSpace(stage.Name))
                throw Missing(property + ".name");

            layout[index] = new AtmosWorldSolverLayoutEntry(
                stage.Name,
                Require(stage.Enabled, property + ".enabled"),
                stage.Interval ?? 0);
        }

        return Result(new CommandResult { Changed = _session.SetSolverLayout(layout).Applied });
    }

    private CommandExecution ApplyTransportPreset(HeadlessRequest request)
    {
        string layout = ParseLayout(request) ?? throw Missing("layout");
        if (_session.TryApplyTransportPreset(layout, out var result))
            return Result(new CommandResult { Changed = result.Applied });

        string names = string.Join(" or ", NumosToolDefaults.TransportPresetLayouts.Select(static name => $"'{name}'"));
        throw new HeadlessRequestException("unknownLayout", $"applyTransportPreset takes the {names} layout, not '{layout}'.");
    }

    private AtmosCellRef CellRef(LinkEndpoint endpoint, string property)
    {
        var simulationId = ResolveSimulation(endpoint.Simulation) ??
                           _session.ActiveSimulationId ??
                           throw new HeadlessRequestException("simulationNotCreated", "The project has no active simulation.");

        var position = Require(endpoint.Position, property + ".position");
        var voxel = Require(endpoint.Voxel, property + ".voxel");
        var cell = _session.GetCell(position.ToInt3(), voxel.X, voxel.Y, voxel.Z, simulationId);
        return new AtmosCellRef(simulationId, new AtmosChunkHandle(cell.ChunkPosition), cell.LocalIndex);
    }

    private static ExplicitLinkFlags ParseFlags(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return ExplicitLinkFlags.All;

        return text.Trim().ToLowerInvariant() switch
        {
            "all" => ExplicitLinkFlags.All,
            "gas" => ExplicitLinkFlags.GasTransport,
            "thermal" => ExplicitLinkFlags.ThermalTransport,
            "none" => ExplicitLinkFlags.None,
            _ => throw new HeadlessRequestException(
                "invalidRequest",
                $"flags must be one of all, gas, thermal, none. Received '{text}'.")
        };
    }

    private static float? ParseAreaFraction(float? value)
    {
        if (value is { } fraction && (!float.IsFinite(fraction) || fraction < 0f || fraction > 1f))
            throw new HeadlessRequestException("invalidRequest", "areaFraction must be a number from 0 to 1.");

        return value;
    }

    private CommandExecution CreatePortal(HeadlessRequest request)
    {
        var first = CellRef(Require(request.First, "first"), "first");
        var second = CellRef(Require(request.Second, "second"), "second");
        var portal = _session.CreatePortal(first, second, ParseFlags(request.Flags), ParseAreaFraction(request.AreaFraction));
        return Result(new CommandResult { LinkSet = ToInfo(portal.Links) });
    }

    private DockEndpoint DockEnd(LinkEndpoint endpoint, string property)
    {
        var simulationId = ResolveSimulation(endpoint.Simulation) ??
                           _session.ActiveSimulationId ??
                           throw new HeadlessRequestException("simulationNotCreated", "The project has no active simulation.");

        var position = Require(endpoint.Position, property + ".position");
        string faceText = endpoint.Face ?? throw Missing(property + ".face");
        if (!Enum.TryParse<DockFace>(faceText, true, out var face))
        {
            throw new HeadlessRequestException(
                "invalidRequest",
                $"{property}.face must be one of negativeX, positiveX, negativeY, positiveY, negativeZ, positiveZ.");
        }

        return new DockEndpoint(simulationId, position.ToInt3(), face);
    }

    private CommandExecution CreateDock(HeadlessRequest request)
    {
        var dock = new DockDefinition(
            DockEnd(Require(request.First, "first"), "first"),
            DockEnd(Require(request.Second, "second"), "second"),
            request.Rotation ?? 0,
            request.FlipU ?? false,
            request.FlipV ?? false,
            ParseFlags(request.Flags),
            ParseAreaFraction(request.AreaFraction));

        var handle = _session.CreateDock(dock);
        return Result(new CommandResult { LinkSet = ToInfo(handle.Links) });
    }

    private CommandExecution DestroyLinkSet(HeadlessRequest request)
    {
        var handle = Require(request.LinkSet, "linkSet");
        _session.DestroyLinkSet(
            new ExplicitLinkSetHandle(
                Require(handle.Index, "linkSet.index"),
                Require(handle.Generation, "linkSet.generation")));

        return new CommandExecution();
    }

    private CommandExecution ListLinkSets()
    {
        var sets = _session.GetLinkSets()
            .Select(set => new LinkSetInfo
            {
                Handle = ToInfo(set.Handle),
                Kind = set.Kind.ToString(),
                State = set.State.ToString(),
                LinkCount = set.Links.Count,
                Flags = set.Links.Count == 0 ? ExplicitLinkFlags.None.ToString() : set.Links[0].Flags.ToString(),
                AreaFraction = set.Links.Count == 0 ? null : set.Links[0].AreaFraction
            })
            .ToArray();

        return Result(new CommandResult { LinkSets = sets });
    }

    private static LinkSetHandleInfo ToInfo(ExplicitLinkSetHandle handle)
    {
        return new LinkSetHandleInfo { Index = handle.Index, Generation = handle.Generation };
    }

    // Time and timeline.

    /// <summary>
    ///     Reads the tick count from `count`, or converts `seconds` at the world's current tick rate.
    /// </summary>
    private int ResolveTickCount(HeadlessRequest request)
    {
        if (request.Count.HasValue == request.Seconds.HasValue)
            throw new HeadlessRequestException("invalidTickCount", "Give exactly one of count and seconds.");

        if (request.Seconds is { } seconds)
        {
            double ticks = Math.Round(seconds * _session.World!.TickRate, MidpointRounding.AwayFromZero);
            if (!double.IsFinite(ticks) || ticks < 1d || ticks > MaximumTicksPerRequest)
            {
                throw new HeadlessRequestException(
                    "invalidTickCount",
                    $"seconds must convert to between 1 and {MaximumTicksPerRequest} ticks at {_session.World!.TickRate} Hz.");
            }

            return (int)ticks;
        }

        int count = request.Count!.Value;
        if (count <= 0 || count > MaximumTicksPerRequest)
        {
            throw new HeadlessRequestException(
                "invalidTickCount",
                $"count must be between 1 and {MaximumTicksPerRequest}.");
        }

        return count;
    }

    private CommandExecution Tick(HeadlessRequest request)
    {
        int count = ResolveTickCount(request);
        int? progressInterval = request.ProgressInterval;
        if (request.Probes is not { } probes)
        {
            _session.Tick(count, progressInterval);
            return Result(new CommandResult { TicksExecuted = count });
        }

        int every = probes.Every ?? 1;
        if (every < 1)
            throw new HeadlessRequestException("invalidRequest", "probes.every must be at least 1.");

        string[] fields = RequireFields(probes.Fields, "probes.fields");
        var points = Require(probes.Points, "probes.points")
            .Select(point => new ProbePoint(
                point?.Name ?? throw Missing("probes.points.name"),
                Require(point.Voxel, "probes.points.voxel").ToInt3()))
            .ToArray();

        if (points.Length == 0)
            throw new HeadlessRequestException("missingProperty", "probes.points needs at least one entry.");

        using var recorder = _session.CreateProbeRecorder(
            points,
            fields,
            RequirePath(probes.Path, "probes.path"),
            ResolveSimulation(request.Simulation),
            ParseFieldOptions(probes.SchlierenReference, "probes.schlierenReference"));

        recorder.Record();
        _session.Tick(
            count,
            progressInterval,
            done =>
            {
                if (done % every == 0 || done == count)
                    recorder.Record();
            });

        return Result(
            new CommandResult
            {
                TicksExecuted = count,
                Probes = new ProbeInfo
                {
                    Path = recorder.Path,
                    Rows = recorder.Rows,
                    Columns = 2 + points.Length * fields.Length
                }
            });
    }

    private CommandExecution StepForward()
    {
        var moved = _session.StepForward();
        return Result(new CommandResult { Moved = moved.ToString() });
    }

    private CommandExecution SeekTick(HeadlessRequest request)
    {
        long tick = Require(request.Tick, "tick");
        if (tick < 0)
            throw new HeadlessRequestException("invalidRequest", "tick must be at least 0.");

        _session.SeekTick((ulong)tick);
        return new CommandExecution();
    }

    private CommandExecution ReturnToHead()
    {
        _session.ReturnToHead();
        return new CommandExecution();
    }

    private CommandExecution CreateBranch()
    {
        var branch = _session.CreateBranch();
        return Result(new CommandResult { Branch = ToInfo(branch) });
    }

    private CommandExecution SelectBranch(HeadlessRequest request)
    {
        int id = Require(request.BranchId, "branchId");
        if (_session.Branches!.Branches.All(branch => branch.Id != id))
            throw new HeadlessRequestException("branchNotFound", $"No branch has ID {id}.");

        _session.SelectBranch(id, request.Tick is { } tick && tick >= 0 ? (ulong)tick : null);
        return new CommandExecution();
    }

    private CommandExecution ContinueBranch()
    {
        _session.ContinueBranch();
        return new CommandExecution();
    }

    private CommandExecution ListBranches()
    {
        return Result(new CommandResult { Branches = BranchInfos() });
    }

    private BranchInfo[] BranchInfos()
    {
        return _session.Branches!.Branches.Select(ToInfo).ToArray();
    }

    private static BranchInfo ToInfo(ReplayBranchInfo branch)
    {
        return new BranchInfo
        {
            Id = branch.Id,
            Name = branch.Name,
            ParentId = branch.ParentId,
            ForkTick = branch.Fork.Tick,
            HeadTick = branch.Head.Tick,
            Selected = branch.IsSelected
        };
    }

    private CommandExecution TimelineInformation()
    {
        var timeline = _session.Timeline!;
        var info = new TimelineInfo
        {
            StartTick = timeline.Start.Tick,
            HeadTick = timeline.Head.Tick,
            PositionTick = timeline.Position.Tick,
            PositionTime = timeline.TimeAt(timeline.Position.Tick),
            HeadTime = timeline.TimeAt(timeline.Head.Tick),
            Inspecting = timeline.IsInspecting,
            Verified = timeline.IsVerified,
            SelectedBranchId = _session.Branches!.SelectedBranchId,
            Branches = BranchInfos(),
            Checkpoints = timeline.Checkpoints
                .Select(static point => new CheckpointInfo
                {
                    Tick = point.Hash.Position.Tick,
                    Hash = FormatHash(point.Hash.Digest)
                })
                .ToArray(),
            StateHash = FormatHash(_session.World!.ComputeStateHash().Digest)
        };

        return Result(new CommandResult { Timeline = info });
    }

    private CommandExecution VerifyDeterminism(HeadlessRequest request)
    {
        int ticks = Require(request.Ticks, "ticks");
        if (ticks <= 0 || ticks > MaximumTicksPerRequest)
        {
            throw new HeadlessRequestException(
                "invalidTickCount",
                $"ticks must be between 1 and {MaximumTicksPerRequest}.");
        }

        var report = _session.VerifyDeterminism(ticks);
        return Result(
            new CommandResult
            {
                TicksExecuted = ticks,
                Determinism = new DeterminismInfo
                {
                    Deterministic = report.IsDeterministic,
                    StartTick = report.Start.Tick,
                    EndTick = report.End.Tick,
                    FirstHash = FormatHash(report.FirstRun.Digest),
                    SecondHash = FormatHash(report.SecondRun.Digest),
                    Differences = report.Differences
                        .Select(static difference => new StateDifferenceInfo
                        {
                            Path = difference.Path,
                            Detail = difference.Detail
                        })
                        .ToArray()
                }
            });
    }

    private static string FormatHash(ulong digest)
    {
        return digest.ToString("x16", CultureInfo.InvariantCulture);
    }

    // Replay files and observation.

    private CommandExecution SaveReplay(HeadlessRequest request)
    {
        string path = RequirePath(request);
        string saved = _session.SaveReplay(
            path,
            request.ThroughCurrentPosition ?? false,
            request.Overwrite ?? false);

        return Result(new CommandResult { Path = saved });
    }

    private CommandExecution LoadReplay(HeadlessRequest request)
    {
        string path = RequirePath(request);
        var loaded = _session.LoadReplay(path);
        try
        {
            _session.InstallReplay(loaded, null, request.AtHead ?? false);
        }
        catch
        {
            loaded.Dispose();
            throw;
        }

        return Result(new CommandResult { Path = loaded.Path });
    }

    private static string RequirePath(HeadlessRequest request)
    {
        return RequirePath(request.Path, "path");
    }

    private static string RequirePath(string? path, string property)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw Missing(property);

        return path;
    }

    private CommandExecution Observe(HeadlessRequest request)
    {
        var simulation = RequireTarget(request.Simulation);
        if (request.Voxel != null && request.Position == null)
            throw new HeadlessRequestException("missingProperty", "voxel requires a chunk position.");

        var options = new SimulationObservationOptions
        {
            Chunk = request.Position,
            Voxels = request.Voxel == null
                ? null
                : [new VoxelSelection(request.Position!, request.Voxel)],
            // A local voxel is an exact probe. It takes precedence over a simultaneous dense-output flag.
            IncludeVoxels = request.Voxel == null && (request.IncludeVoxels ?? false),
            OnlyGasBearingVoxels = request.OnlyGasBearingVoxels ?? false,
            MaxIssueLocations = request.MaxIssueLocations ?? SimulationObservationOptions.DefaultMaxIssueLocations
        };

        var observation = SimulationStateAnalyzer.Analyze(simulation, _session.Config!, options);
        return new CommandExecution(
            new CommandResult { StateHash = FormatHash(_session.World!.ComputeStateHash().Digest) },
            observation);
    }

    private CommandExecution Exit()
    {
        _session.CloseProject();
        return new CommandExecution(ExitRequested: true);
    }

    // Shared helpers.

    private static CommandExecution Result(CommandResult result)
    {
        return new CommandExecution(result);
    }

    private AtmosSimulationId? ResolveSimulation(JsonElement? element)
    {
        if (element is not { } value || value.ValueKind == JsonValueKind.Null)
            return null;

        AtmosSimulation? match = null;
        switch (value.ValueKind)
        {
            case JsonValueKind.Number when value.TryGetInt32(out int index):
                match = _session.Simulations.FirstOrDefault(simulation => simulation.Id.Index == index);
                break;
            case JsonValueKind.String:
                string name = value.GetString()!;
                match = _session.FindSimulation(name);
                if (match == null && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                    match = _session.Simulations.FirstOrDefault(simulation => simulation.Id.Index == parsed);

                break;
            default:
                throw new HeadlessRequestException("invalidRequest", "simulation must be a name or a numeric id.");
        }

        return match?.Id ??
               throw new HeadlessRequestException("simulationNotFound", $"No simulation matches {value}.");
    }

    private AtmosSimulationId RequireSimulationId(JsonElement? element)
    {
        return ResolveSimulation(element) ?? throw Missing("simulation");
    }

    private AtmosSimulation RequireTarget(JsonElement? element)
    {
        var id = ResolveSimulation(element) ?? _session.ActiveSimulationId;
        if (id is { } value && _session.TryGetSimulation(value, out var simulation))
            return simulation!;

        throw new HeadlessRequestException("simulationNotCreated", "The project has no active simulation.");
    }

    private static T Require<T>(T? value, string property) where T : class
    {
        return value ?? throw Missing(property);
    }

    private static T Require<T>(T? value, string property) where T : struct
    {
        return value ?? throw Missing(property);
    }

    private static HeadlessRequestException Missing(string property)
    {
        return new HeadlessRequestException("missingProperty", $"The '{property}' property is required.");
    }

    /// <summary>
    ///     The name, the project condition, the request properties, and the handler of one protocol operation.
    /// </summary>
    /// <param name="Name">The `op` value that selects the operation.</param>
    /// <param name="NeedsProject">
    ///     <see langword="true" /> if the operation cannot run without an open project.
    /// </param>
    /// <param name="Properties">
    ///     The request properties that the handler reads, other than `protocolVersion`, `id`, and `op`.
    /// </param>
    /// <param name="Handler">The delegate that runs the operation.</param>
    private sealed record Command(string Name, bool NeedsProject, string[] Properties, CommandHandler Handler);

    private delegate CommandExecution CommandHandler(HeadlessOperations operations, HeadlessRequest request);
}

internal sealed record CommandExecution(
    CommandResult? Result = null,
    SimulationStateReport? Observation = null,
    bool ExitRequested = false);
