using System.Diagnostics;
using Numos.API;
using Numos.CoreSim;
using Numos.Serialization;
using Numos.Serialization.FileSystem;

namespace Numos.Workbench;

/// <summary>
///     A replay read from disk and rebuilt into a world, waiting to be installed.
/// </summary>
/// <param name="Path">The full path the replay came from.</param>
/// <param name="Document">The file contents.</param>
/// <param name="World">The rebuilt world. The holder owns it until <see cref="WorkbenchSession.InstallReplay" /> succeeds.</param>
/// <param name="Config">The configuration the world was built from.</param>
/// <param name="Timeline">The indexed timeline of the world.</param>
public sealed record LoadedReplay(
    string Path,
    NumosWorldReplayDocument Document,
    AtmosWorld World,
    AtmosConfig Config,
    AtmosWorldReplayTimeline Timeline) : IDisposable
{
    /// <summary>
    ///     Disposes the world. Call it when the replay is never installed.
    /// </summary>
    public void Dispose()
    {
        World.Dispose();
    }
}

/// <summary>
///     The exception that <see cref="WorkbenchSession.LoadReplay" /> throws when a replay file has host stages, or
///     catalog solvers that <see cref="AtmosSolverCatalog" /> does not contain.
/// </summary>
/// <remarks>
///     Register missing catalog solvers before loading the replay. Host stages require a host that registers the
///     same stages on the world.
/// </remarks>
public sealed class MissingSolversException : InvalidOperationException
{
    /// <summary>
    ///     Creates the exception.
    /// </summary>
    /// <param name="path">The replay file.</param>
    /// <param name="missingSolvers">The stage names that the session cannot create, in ordinal order.</param>
    public MissingSolversException(string path, IReadOnlyList<string> missingSolvers)
        : this(path, missingSolvers, [])
    {
    }

    internal MissingSolversException(
        string path,
        IReadOnlyList<string> missingCatalogSolvers,
        IReadOnlyList<string> hostStages)
        : base(Describe(path, missingCatalogSolvers, hostStages))
    {
        Path = path;
        MissingCatalogSolvers = missingCatalogSolvers;
        HostStages = hostStages;
        MissingSolvers = hostStages.Count == 0
            ? missingCatalogSolvers
            : missingCatalogSolvers.Concat(hostStages).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    ///     Gets the full path of the replay file.
    /// </summary>
    public string Path { get; }

    /// <summary>
    ///     Gets the names of the necessary solvers that <see cref="AtmosSolverCatalog" /> does not contain, and the
    ///     names of the host stages in the initial checkpoint of the replay, in ordinal order.
    /// </summary>
    public IReadOnlyList<string> MissingSolvers { get; }

    internal IReadOnlyList<string> MissingCatalogSolvers { get; }

    internal IReadOnlyList<string> HostStages { get; }

    private static string Describe(
        string path,
        IReadOnlyList<string> missingCatalogSolvers,
        IReadOnlyList<string> hostStages)
    {
        string message = $"Could not load replay '{path}'.";
        if (missingCatalogSolvers.Count > 0)
        {
            message += $" Missing catalog solvers: {string.Join(", ", missingCatalogSolvers)}. " +
                       "Register these solver assemblies in the build that opens the replay.";
        }

        if (hostStages.Count > 0)
        {
            message += $" Stages supplied by the recording host: {string.Join(", ", hostStages)}. " +
                       "Open the replay in a host that registers these stages on the world.";
        }

        return message;
    }
}

/// <summary>
///     A replay captured and ready to write. The capture is already done, so <see cref="Execute" /> can run on a
///     worker thread.
/// </summary>
public sealed class ReplaySaveJob
{
    private readonly NumosWorldReplayDocument _document;
    private readonly string _branchName;
    private readonly bool _overwrite;

    internal ReplaySaveJob(string path, NumosWorldReplayDocument document, string branchName, bool overwrite)
    {
        Path = path;
        _document = document;
        _branchName = branchName;
        _overwrite = overwrite;
    }

    /// <summary>
    ///     The full destination path.
    /// </summary>
    public string Path { get; }

    internal string BranchRange =>
        $"branch '{_branchName}' from tick {_document.Replay.Recording.Start.Tick} " +
        $"through tick {_document.Replay.Recording.Head.Tick}";

    /// <summary>
    ///     Writes the file atomically.
    /// </summary>
    /// <exception cref="IOException">The file exists and overwriting is off, or the write failed.</exception>
    public void Execute()
    {
        NumosReplayFile.Save(Path, _document, _overwrite);
    }
}

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Reads a replay file and rebuilds its world and timeline.
    /// </summary>
    /// <param name="path">The `.numos` file.</param>
    /// <param name="progress">Receives indexing progress. The import can call it from any thread.</param>
    /// <param name="cancellation">Cancels indexing.</param>
    /// <returns>A replay to pass to <see cref="InstallReplay" />. The caller disposes it if it is never installed.</returns>
    /// <remarks>
    ///     This method reads no session state, so it can run on a worker thread while the session ticks.
    /// </remarks>
    /// <exception cref="MissingSolversException">
    ///     The replay has host stages, or catalog solvers that <see cref="AtmosSolverCatalog" /> does not contain.
    /// </exception>
    public LoadedReplay LoadReplay(
        string path,
        IProgress<AtmosWorldReplayIndexProgress>? progress = null,
        CancellationToken cancellation = default)
    {
        string fullPath = path;
        long start = Stopwatch.GetTimestamp();
        AtmosWorld? world = null;
        try
        {
            fullPath = Path.GetFullPath(path);
            Log.Write(WorkbenchLogLevel.Info, ReplaySource, $"Loading replay '{fullPath}'.");
            var document = NumosReplayFile.Load(fullPath);
            var replay = document.Replay;
            // A host stage can have a name that the catalog holds, and the session has no host to register it.
            HashSet<string> hostStages = replay.InitialCheckpoint.Solvers
                .Where(static solver => solver.Kind == AtmosWorldSolverKind.Host)
                .Select(static solver => solver.Name)
                .ToHashSet(StringComparer.Ordinal);

            string[] requiredHostStages = replay.RequiredSolvers.Where(hostStages.Contains).ToArray();
            string[] missing = replay.RequiredSolvers
                .Where(name => !hostStages.Contains(name) && !AtmosSolverCatalog.TryGet(name, out _))
                .ToArray();

            if (missing.Length > 0 || requiredHostStages.Length > 0)
                throw new MissingSolversException(fullPath, missing, requiredHostStages);

            var config = new AtmosConfig(replay.InitialCheckpoint.Config);
            // Restore adopts the checkpoint's solver layout, so the world needs no matching transport model.
            world = new AtmosWorld(config);
            var timeline = AtmosWorldReplayTimeline.Import(world, replay, null, progress, cancellation);
            var result = new LoadedReplay(fullPath, document, world, config, timeline);
            world = null;
            Log.Write(
                WorkbenchLogLevel.Info,
                ReplaySource,
                $"Verified replay '{fullPath}' from tick {timeline.Start.Tick} through tick {timeline.Head.Tick} " +
                $"in {Stopwatch.GetElapsedTime(start).TotalSeconds:F2} s.");

            return result;
        }
        catch (OperationCanceledException)
        {
            Log.Write(WorkbenchLogLevel.Warn, ReplaySource, $"Cancelled loading replay '{fullPath}'.");
            throw;
        }
        catch (Exception exception)
        {
            Log.Write(
                WorkbenchLogLevel.Error,
                ReplaySource,
                exception is MissingSolversException
                    ? exception.Message
                    : $"Could not load replay '{fullPath}'. {exception.Message}",
                exception.ToString());

            throw;
        }
        finally
        {
            world?.Dispose();
        }
    }

    /// <summary>
    ///     Replaces the open project with a loaded replay.
    /// </summary>
    /// <param name="loaded">The replay. The session owns its world once this method returns normally.</param>
    /// <param name="prepare">
    ///     Runs against the replay's configuration before the old project closes. If it throws, the old project stays
    ///     open and the caller still owns <paramref name="loaded" />.
    /// </param>
    /// <param name="atHead">
    ///     When <see langword="true" />, the session moves to the head of the replay and continues its branch, so the
    ///     next <see cref="Tick" /> extends the branch. When <see langword="false" />, the session inspects the replay.
    /// </param>
    public void InstallReplay(LoadedReplay loaded, Action<AtmosConfig>? prepare = null, bool atHead = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(loaded);
        try
        {
            prepare?.Invoke(loaded.Config);
            string name = string.IsNullOrWhiteSpace(loaded.Document.Metadata.ProjectName)
                ? Path.GetFileNameWithoutExtension(loaded.Path)
                : loaded.Document.Metadata.ProjectName;

            Open(loaded.World, loaded.Config, name, loaded.Timeline, null);
            if (loaded.Document.SimulationNames is { Count: > 0 } storedNames)
            {
                foreach ((var id, string storedName) in storedNames)
                {
                    if (NormalizeSimulationName(storedName) is { } normalized)
                        _simulationNames[id] = normalized;
                }
            }
        }
        catch (Exception exception)
        {
            Failed($"Could not open replay '{loaded.Path}'", exception);
            throw;
        }

        if (atHead)
        {
            ReturnToHead();
            ContinueBranch();
        }

        ulong tick = loaded.Timeline.Position.Tick;
        string mode = loaded.Timeline.IsInspecting ? "for inspection" : "ready to continue";
        WriteProjectLog(WorkbenchLogLevel.Info, ReplaySource, $"Opened replay '{loaded.Path}' at tick {tick} {mode}.");
    }

    /// <summary>
    ///     Captures the selected branch for saving. Run on the session's thread.
    /// </summary>
    /// <param name="path">The destination. `.numos` is appended when missing.</param>
    /// <param name="throughCurrentPosition">
    ///     Save only up to the inspected position instead of the whole branch.
    /// </param>
    /// <param name="overwrite">Whether an existing file may be replaced.</param>
    /// <returns>A job whose <see cref="ReplaySaveJob.Execute" /> writes the file.</returns>
    public ReplaySaveJob PrepareReplaySave(string path, bool throughCurrentPosition, bool overwrite)
    {
        string fullPath = path;
        string? branchName = null;
        ReplaySaveJob? job = null;
        try
        {
            RequireWorld();
            var branches = Branches!;
            branchName = branches.SelectedBranchName;
            fullPath = ReplayPaths.Normalize(path);
            var replay = branches.CaptureSelectedBranch(throughCurrentPosition);
            var metadata = new NumosReplayMetadata(
                ProjectName ?? Path.GetFileNameWithoutExtension(fullPath),
                DateTimeOffset.UtcNow,
                Host.Name,
                Host.Version,
                CoreSimBuildInfo.PackageVersion,
                CoreSimBuildInfo.GitCommit ?? CoreSimBuildInfo.SourceReference);

            Dictionary<AtmosSimulationId, string>? names = _simulationNames.Count == 0
                ? null
                : new Dictionary<AtmosSimulationId, string>(_simulationNames);

            job = new ReplaySaveJob(fullPath, new NumosWorldReplayDocument(metadata, replay, names), branchName, overwrite);
            replay.EnsurePortable();
            return job;
        }
        catch (Exception exception)
        {
            string target = job != null
                ? $"a replay of {job.BranchRange}"
                : branchName != null ? $"a replay of branch '{branchName}'" : "a replay";
            Failed($"Could not prepare {target} for '{fullPath}'", exception);
            throw;
        }
    }

    /// <summary>
    ///     Captures the selected branch and writes it to disk.
    /// </summary>
    /// <param name="path">The destination. `.numos` is appended when missing.</param>
    /// <param name="throughCurrentPosition">Save only up to the inspected position.</param>
    /// <param name="overwrite">Whether an existing file may be replaced.</param>
    /// <returns>The full path written.</returns>
    public string SaveReplay(string path, bool throughCurrentPosition = false, bool overwrite = false)
    {
        var job = PrepareReplaySave(path, throughCurrentPosition, overwrite);
        WriteReplay(job, Log);
        return job.Path;
    }

    /// <summary>
    ///     Writes a prepared job and logs the result. Safe to call from a worker thread.
    /// </summary>
    /// <param name="job">The job from <see cref="PrepareReplaySave" />.</param>
    /// <param name="throughCurrentPosition">The job supplies its captured range. This argument has no effect.</param>
    public void WriteReplay(ReplaySaveJob job, bool throughCurrentPosition = false)
    {
        WriteReplay(job, Log);
    }

    internal static void WriteReplay(ReplaySaveJob job, WorkbenchLog log)
    {
        ArgumentNullException.ThrowIfNull(job);
        string destination = $"replay of {job.BranchRange} to '{job.Path}'";
        try
        {
            job.Execute();
            log.Write(
                WorkbenchLogLevel.Info,
                ReplaySource,
                $"Saved {destination}.");
        }
        catch (Exception exception)
        {
            log.Write(
                WorkbenchLogLevel.Error,
                ReplaySource,
                $"Could not save {destination}. {exception.Message}",
                exception.ToString());

            throw;
        }
    }
}
