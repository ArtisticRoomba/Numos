using Numos.API;
using Numos.Maths;

namespace Numos.Workbench;

/// <summary>
///     One side of a rectangular face dock.
/// </summary>
/// <param name="Simulation">The simulation that owns the chunk.</param>
/// <param name="ChunkPosition">The chunk whose face is docked.</param>
/// <param name="Face">Which face of the chunk.</param>
public readonly record struct DockEndpoint(AtmosSimulationId Simulation, Int3 ChunkPosition, DockFace Face);

/// <summary>
///     Describes a dock between two chunk faces.
/// </summary>
/// <param name="First">The first face.</param>
/// <param name="Second">The second face.</param>
/// <param name="Rotation">Quarter turns applied to the second face. Only the two low bits count.</param>
/// <param name="FlipU">Whether to mirror the second face along its U axis after rotation.</param>
/// <param name="FlipV">Whether to mirror the second face along its V axis after rotation.</param>
/// <param name="Flags">The transport modes of each link.</param>
/// <param name="AreaFraction">
///     The open area of each link as a fraction of one voxel face, or <see langword="null" /> to follow the
///     configuration default.
/// </param>
public readonly record struct DockDefinition(
    DockEndpoint First,
    DockEndpoint Second,
    int Rotation,
    bool FlipU,
    bool FlipV,
    ExplicitLinkFlags Flags,
    float? AreaFraction = null);

/// <summary>
///     What a solver pipeline edit did, with the message the session wrote to its log.
/// </summary>
/// <param name="Applied">
///     The edit's yes-or-no outcome. Each <see cref="WorkbenchSession" /> solver method documents what it means.
/// </param>
/// <param name="Message">The log message, which a front end can show beside the control that made the edit.</param>
/// <param name="Level">
///     The log level of the message. <see cref="WorkbenchLogLevel.Warn" /> marks a partial or failed edit.
/// </param>
public readonly record struct SolverEditResult(bool Applied, string Message, WorkbenchLogLevel Level);

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Gets a detached view of every link set, including pending ones.
    /// </summary>
    public IReadOnlyList<AtmosWorldLinkSetSnapshot> GetLinkSets()
    {
        return RequireWorld().GetLinkSets();
    }

    /// <summary>
    ///     Creates a portal between two cells. It activates at the next tick boundary.
    /// </summary>
    /// <param name="first">The first cell.</param>
    /// <param name="second">The second cell.</param>
    /// <param name="flags">The transport modes of the link.</param>
    /// <param name="areaFraction">
    ///     The open area as a fraction of one voxel face, or <see langword="null" /> for the configuration default.
    /// </param>
    /// <returns>The portal handle.</returns>
    public AtmosPortalHandle CreatePortal(
        AtmosCellRef first,
        AtmosCellRef second,
        ExplicitLinkFlags flags,
        float? areaFraction = null)
    {
        return Guard(
            "Could not create the portal",
            () =>
            {
                var world = RequireWorld();
                ThrowIfInspecting();
                var portal = world.CreatePortal(first, second, flags, areaFraction);
                Info($"Queued portal {portal.Links.Index + 1} between {DescribeEndpoint(first)} and {DescribeEndpoint(second)} " +
                     $"for {DescribeTransport(flags)}. {DescribeOpening(areaFraction, flags)} It activates on the next tick.");
                return portal;
            });
    }

    /// <summary>
    ///     Builds the per-voxel links of a dock without creating it.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     An endpoint has no chunks, or the faces do not match after rotation.
    /// </exception>
    public ExplicitLinkDefinition[] BuildDockLinks(DockDefinition dock)
    {
        RequireWorld();
        var firstSimulation = RequireSimulation(dock.First.Simulation);
        var secondSimulation = RequireSimulation(dock.Second.Simulation);
        if (firstSimulation.ChunkCount == 0 || secondSimulation.ChunkCount == 0)
            throw new InvalidOperationException("Each dock endpoint needs a chunk.");

        var firstDimensions = firstSimulation.ChunkDimensions;
        var secondDimensions = secondSimulation.ChunkDimensions;
        var firstSize = DockGeometry.GetFaceSize(firstDimensions, dock.First.Face);
        var secondSize = DockGeometry.GetFaceSize(secondDimensions, dock.Second.Face);
        bool quarterTurn = (dock.Rotation & 1) != 0;
        if (firstSize.Width != (quarterTurn ? secondSize.Height : secondSize.Width) ||
            firstSize.Height != (quarterTurn ? secondSize.Width : secondSize.Height))
            throw new InvalidOperationException("The selected faces do not have matching dimensions after rotation.");

        var firstChunk = new AtmosChunkHandle(dock.First.ChunkPosition);
        var secondChunk = new AtmosChunkHandle(dock.Second.ChunkPosition);
        var links = new ExplicitLinkDefinition[firstSize.Width * firstSize.Height];
        int destination = 0;
        for (int v = 0; v < firstSize.Height; v++)
        for (int u = 0; u < firstSize.Width; u++)
        {
            (int secondU, int secondV) = DockGeometry.RotateFace(u, v, secondSize, dock.Rotation);
            if (dock.FlipU) secondU = secondSize.Width - 1 - secondU;
            if (dock.FlipV) secondV = secondSize.Height - 1 - secondV;
            ushort firstIndex = DockGeometry.GetFaceVoxelIndex(firstDimensions, dock.First.Face, u, v);
            ushort secondIndex = DockGeometry.GetFaceVoxelIndex(secondDimensions, dock.Second.Face, secondU, secondV);
            links[destination++] = new ExplicitLinkDefinition(
                new AtmosCellRef(firstSimulation.Id, firstChunk, firstIndex),
                new AtmosCellRef(secondSimulation.Id, secondChunk, secondIndex),
                dock.Flags,
                dock.AreaFraction);
        }

        return links;
    }

    /// <summary>
    ///     Creates a rectangular face dock. It activates at the next tick boundary.
    /// </summary>
    /// <returns>The dock handle.</returns>
    public AtmosDockHandle CreateDock(DockDefinition dock)
    {
        return Guard(
            "Could not create the dock",
            () =>
            {
                var world = RequireWorld();
                ThrowIfInspecting();
                ExplicitLinkDefinition[] links = BuildDockLinks(dock);
                var handle = world.CreateDock(links);
                string count = links.Length == 1 ? "1 link" : $"{links.Length} links";
                Info($"Queued dock {handle.Links.Index + 1} between {DescribeDockEndpoint(dock.First)} and " +
                     $"{DescribeDockEndpoint(dock.Second)} ({count} for {DescribeTransport(dock.Flags)}). " +
                     $"{DescribeOpening(dock.AreaFraction, dock.Flags)}{DescribeDockOrientation(dock)} It activates on the next tick.");
                return handle;
            });
    }

    /// <summary>
    ///     Queues a link set (portal or dock) for removal at the next tick boundary.
    /// </summary>
    public void DestroyLinkSet(ExplicitLinkSetHandle handle)
    {
        string kind = "connection";
        try
        {
            var world = RequireWorld();
            kind = world.GetLinkSets().FirstOrDefault(set => set.Handle == handle)?.Kind switch
            {
                ExplicitLinkSetKind.Portal => "portal",
                ExplicitLinkSetKind.Dock => "dock",
                ExplicitLinkSetKind.Arbitrary => "link set",
                _ => kind
            };
            ThrowIfInspecting();
            world.DestroyLinks(handle);
            Info($"Queued removal of {kind} {handle.Index + 1} for the next tick.");
        }
        catch (Exception exception)
        {
            Failed($"Could not remove {kind} {handle.Index + 1}", exception);
            throw;
        }
    }

    private string DescribeEndpoint(AtmosCellRef cell)
    {
        if (cell.IsGasMixture)
        {
            int slot = cell.Chunk.Position.X * AtmosWorld.GasMixturePageSize + cell.LocalVoxelIndex;
            return FormatMixture(new GasMixtureId(slot, cell.Simulation.Generation));
        }

        return $"voxel {cell.LocalVoxelIndex} of chunk {FormatChunk(cell.Chunk.Position)} in '{GetSimulationName(cell.Simulation)}'";
    }

    private string DescribeDockEndpoint(DockEndpoint endpoint)
    {
        string face = endpoint.Face switch
        {
            DockFace.NegativeX => "-X",
            DockFace.PositiveX => "+X",
            DockFace.NegativeY => "-Y",
            DockFace.PositiveY => "+Y",
            DockFace.NegativeZ => "-Z",
            DockFace.PositiveZ => "+Z",
            _ => endpoint.Face.ToString()
        };
        return $"{face} face of chunk {FormatChunk(endpoint.ChunkPosition)} in '{GetSimulationName(endpoint.Simulation)}'";
    }

    private static string DescribeTransport(ExplicitLinkFlags flags) => flags switch
    {
        ExplicitLinkFlags.GasTransport => "gas flow",
        ExplicitLinkFlags.ThermalTransport => "heat conduction",
        _ => "gas flow and heat conduction"
    };

    private static string DescribeOpening(float? areaFraction, ExplicitLinkFlags flags)
    {
        bool carriesGas = (flags & ExplicitLinkFlags.GasTransport) != 0;
        string label = carriesGas ? "Opening area for gas flow" : "Stored opening area";
        if (areaFraction is not { } area)
            return $"{label} uses the configured default.";

        string opening = FormattableString.Invariant($"{label} is {area} of a voxel face.");
        return carriesGas && area == 0f ? $"{opening} Gas flow is blocked." : opening;
    }

    private static string DescribeDockOrientation(DockDefinition dock)
    {
        var orientation = new List<string>(3);
        int rotation = (dock.Rotation & 3) * 90;
        if (rotation != 0)
            orientation.Add($"rotation {rotation}°");
        if (dock.FlipU)
            orientation.Add("Flip U");
        if (dock.FlipV)
            orientation.Add("Flip V");

        return orientation.Count == 0 ? string.Empty : $" Second face ({string.Join(", ", orientation)}).";
    }

    /// <summary>
    ///     Lists the solver stages in execution order.
    /// </summary>
    public IReadOnlyList<AtmosWorldSolverStep> GetSolverSteps()
    {
        return RequireWorld().Solvers.Steps;
    }

    /// <summary>
    ///     Enables or disables a solver stage by name.
    /// </summary>
    /// <returns>
    ///     The logged message. <see cref="SolverEditResult.Applied" /> is <see langword="true" /> when the stage
    ///     exists.
    /// </returns>
    public SolverEditResult SetSolverEnabled(string name, bool enabled)
    {
        return Guard(
            $"Could not {(enabled ? "enable" : "disable")} solver stage '{name}'",
            () =>
            {
                var world = RequireWorld();
                ThrowIfInspecting();
                var before = world.Solvers.Steps.FirstOrDefault(step => step.Name == name);
                if (!world.Solvers.SetEnabled(name, enabled))
                    return SolverEdited(false, $"Could not change '{name}'. It is no longer in the pipeline.", WorkbenchLogLevel.Warn);

                string state = enabled ? "enabled" : "disabled";
                return SolverEdited(true, before.IsEnabled == enabled
                    ? $"Solver stage '{name}' is already {state}."
                    : $"{(enabled ? "Enabled" : "Disabled")} solver stage '{name}'.");
            });
    }

    /// <summary>
    ///     Sets how many ticks pass between runs of a solver stage.
    /// </summary>
    /// <param name="name">The stage name.</param>
    /// <param name="interval">Ticks between runs. Must be at least 1.</param>
    /// <returns>
    ///     The logged message. <see cref="SolverEditResult.Applied" /> is <see langword="true" /> when the stage
    ///     exists.
    /// </returns>
    /// <remarks>
    ///     Keep the interval of a stage equal to the interval of the stage that its
    ///     <see cref="AtmosSolverDescriptor.SharesIntervalWith" /> identifies.
    ///     <see cref="SolverPipelineEditor.GetWarnings" /> reports a mismatch.
    /// </remarks>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public SolverEditResult SetSolverInterval(string name, int interval)
    {
        return Guard(
            $"Could not set the interval for '{name}' to {SolverPipelineEditor.TickCount(interval)}",
            () =>
            {
                var world = RequireWorld();
                ThrowIfInspecting();
                var before = world.Solvers.Steps.FirstOrDefault(step => step.Name == name);
                if (!world.Solvers.SetInterval(name, interval))
                    return SolverEdited(false, $"Could not set the interval for '{name}'. It is no longer in the pipeline.",
                        WorkbenchLogLevel.Warn);

                return SolverEdited(true, before.Interval == interval
                    ? $"The interval for '{name}' is already {SolverPipelineEditor.TickCount(interval)}."
                    : SolverPipelineEditor.DescribeInterval(name, before.Interval, interval));
            });
    }

    /// <summary>
    ///     Sets the solver stages, their order, their intervals, and their enabled flags.
    /// </summary>
    /// <param name="stages">Every stage in the new order. See <see cref="AtmosWorldSolverPipeline.SetLayout" />.</param>
    /// <returns>
    ///     The logged message. <see cref="SolverEditResult.Applied" /> is <see langword="true" /> when the layout
    ///     changed and <see langword="false" /> when it already matched.
    /// </returns>
    /// <remarks>
    ///     An inserted stage's initialization can throw after the world installs the layout. The layout stays
    ///     installed and the call rethrows the initialization error.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The world rejected the layout. The pipeline stays unchanged and the log holds the reason.
    /// </exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public SolverEditResult SetSolverLayout(IReadOnlyList<AtmosWorldSolverLayoutEntry> stages)
    {
        return ApplySolverLayout(stages, null);
    }

    internal SolverEditResult ApplySolverLayout(IReadOnlyList<AtmosWorldSolverLayoutEntry> stages, string? transportPreset)
    {
        ArgumentNullException.ThrowIfNull(stages);
        string layout = transportPreset == null ? "requested solver layout" : $"{transportPreset} transport preset";
        return GuardSolverLayoutEdit(
            $"Could not apply the {layout}",
            $"Applied the {layout}.",
            (world, before) => ChangeSolverLayout(world, before, stages, transportPreset));
    }

    /// <summary>
    ///     Sets the stages, the order, the intervals, and the enabled flags to those of an
    ///     <see cref="AtmosSolverLayoutCatalog" /> layout.
    /// </summary>
    /// <returns>
    ///     The logged message. <see cref="SolverEditResult.Applied" /> is <see langword="true" /> when the pipeline
    ///     is back to its defaults and <see langword="false" /> when only the enabled flags could be restored.
    /// </returns>
    /// <param name="layoutName">
    ///     The name of the catalog layout to install, or <see langword="null" /> for the project's layout. The
    ///     project's layout is <see cref="LayoutName" /> when the catalog holds it. If the catalog does not hold it,
    ///     the layout is the Numos layout of the transport model that the stages run. When the stages run no model or
    ///     the two models, the layout is <see cref="AtmosSolverLayoutCatalog.Default" />.
    /// </param>
    /// <remarks>
    ///     A project timeline always records, and the world cannot remove host stages while it records. So in a project
    ///     with host stages, the method only enables each stage, and keeps the order, the intervals, and the other
    ///     stages.
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     The catalog has no layout named <paramref name="layoutName" />. The pipeline does not change.
    /// </exception>
    public SolverEditResult ResetSolvers(string? layoutName = null)
    {
        return GuardSolverLayoutEdit(
            "Could not reset the solvers",
            "Restored the solver pipeline defaults.",
            (world, before) =>
            {
                var layout = ResolveLayout(layoutName) ?? ProjectLayout(world);
                if (before.All(static step => step.Kind == AtmosWorldSolverKind.Catalog))
                {
                    bool changed = world.Solvers.SetLayout(
                        layout.Stages
                            .Select(name => new AtmosWorldSolverLayoutEntry(name, true, world.Solvers.GetDefaultInterval(name)))
                            .ToArray());

                    if (!changed)
                        return SolverEdited(true, $"The solver pipeline already matches the defaults for '{layout.Name}'.");
                }
                else if (!world.IsRecording)
                {
                    world.Solvers.ResetToLayout(layout);
                }
                else
                {
                    foreach (var step in before)
                    {
                        if (!step.IsEnabled)
                            world.Solvers.SetEnabled(step.Name, true);
                    }

                    string warning = $"Could not restore the '{layout.Name}' layout. Stages added by the host cannot be removed during recording.";
                    string enabled = SolverPipelineEditor.DescribeChanges(before, world.Solvers.Steps);
                    return SolverEdited(
                        false,
                        enabled.Length == 0 ? warning : $"{warning} {enabled}",
                        WorkbenchLogLevel.Warn);
                }

                string reset = $"Restored the solver pipeline defaults for '{layout.Name}'.";
                string changes = SolverPipelineEditor.DescribeChanges(before, world.Solvers.Steps);
                return SolverEdited(true, changes.Length == 0 ? reset : $"{reset} {changes}");
            });
    }

    private AtmosSolverLayout ProjectLayout(AtmosWorld world)
    {
        if (LayoutName != null && AtmosSolverLayoutCatalog.TryGet(LayoutName, out var layout))
            return layout;

        if (NumosToolDefaults.DetectLayout(world.Solvers.Steps) is { } detected)
            return detected;

        return AtmosSolverLayoutCatalog.Default ??
               throw new InvalidOperationException("No default solver layout is registered.");
    }

    private SolverEditResult ChangeSolverLayout(
        AtmosWorld world,
        IReadOnlyList<AtmosWorldSolverStep> before,
        IReadOnlyList<AtmosWorldSolverLayoutEntry> stages,
        string? transportPreset)
    {
        bool changed = world.Solvers.SetLayout(stages);
        if (!changed)
        {
            return SolverEdited(false, transportPreset == null
                ? "The requested solver stages, order, intervals and enabled states already match the pipeline."
                : $"The solver pipeline already matches the {transportPreset} transport preset.");
        }

        string changes = SolverPipelineEditor.DescribeChanges(before, world.Solvers.Steps);
        return SolverEdited(true, transportPreset == null ? changes : $"Applied the {transportPreset} transport preset. {changes}");
    }

    private SolverEditResult GuardSolverLayoutEdit(
        string rejected,
        string applied,
        Func<AtmosWorld, IReadOnlyList<AtmosWorldSolverStep>, SolverEditResult> edit)
    {
        AtmosWorld? world = null;
        IReadOnlyList<AtmosWorldSolverStep>? before = null;
        try
        {
            world = RequireWorld();
            ThrowIfInspecting();
            before = world.Solvers.Steps;
            return edit(world, before);
        }
        catch (Exception exception) when (before != null && world!.Solvers.Steps is { } after && !before.SequenceEqual(after))
        {
            DefinitionRevision++;
            string changes = SolverPipelineEditor.DescribeChanges(before, after);
            bool replacedAllStages = before.Any(static step => step.Kind == AtmosWorldSolverKind.Host) &&
                                     after.All(static step => step.Kind == AtmosWorldSolverKind.Catalog);
            var initialized = replacedAllStages
                ? after
                : after.Where(stage => before.All(old => old.Name != stage.Name)).ToArray();
            string failure = initialized.Count switch
            {
                1 => $"Initialization failed for '{initialized[0].Name}'",
                > 1 => "At least one stage failed to initialize",
                _ => "The solver edit ended with an error"
            };
            Failed($"{applied} {changes} {failure}", exception);
            throw;
        }
        catch (Exception exception)
        {
            Failed(rejected, exception);
            throw;
        }
    }

    private SolverEditResult SolverEdited(
        bool applied,
        string message,
        WorkbenchLogLevel level = WorkbenchLogLevel.Info)
    {
        DefinitionRevision++;
        WriteProjectLog(level, LogSource, message);
        return new SolverEditResult(applied, message, level);
    }
}
