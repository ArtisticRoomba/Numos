using System.Globalization;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Viewer.Rendering.Viewport;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

/// <summary>
///     The viewer's UI state for one open project: surfaces, drafts, feedback, pending removals, and timeline state.
/// </summary>
/// <remarks>
///     <para>
///         The viewer replaces the document whenever the frame's <see cref="Numos.Workbench.WorkbenchFrame.ProjectEpoch" />
///         changes, so nothing here outlives its project. <see cref="Dispose" /> frees the surfaces' GPU resources and
///         must run on the UI thread.
///     </para>
///     <para>
///         The editable values are fields, so ImGui widgets can take them by <see langword="ref" />. Program
///         preferences and the render caches of the active surface stay on the viewer.
///     </para>
/// </remarks>
internal sealed class ProjectDocument : IDisposable
{
    /// <summary>
    ///     One surface per simulation in the frame, sorted by simulation id.
    /// </summary>
    public readonly List<SimulationSurface> Surfaces = [];

    /// <summary>
    ///     Builder for the UI thread: the visualization list, snapshot field queries, and slices. Background builds
    ///     use one builder per surface, because one builder must not run two builds at once.
    /// </summary>
    public SimulationFrameBuilder? FrameBuilder;

    /// <summary>
    ///     The frame's configuration copy that <see cref="FrameBuilder" /> and the surface builders were made from.
    /// </summary>
    public AtmosConfig? PresentationConfig;

    /// <summary>
    ///     The timeline revision of the draw data on screen. A change means the timeline moved the world.
    /// </summary>
    public long PresentedTimelineRevision = long.MinValue;

    /// <summary>
    ///     The simulation the viewer presents and edits. Every command names its simulation, so the session's active
    ///     simulation only follows it for the session's own defaults.
    /// </summary>
    public AtmosSimulationId? ActiveSimulationId;

    /// <summary>
    ///     A simulation to activate once a frame lists it, such as one the viewer just asked the host to add.
    /// </summary>
    public AtmosSimulationId? PendingActiveSimulationId;

    /// <summary>
    ///     The editable configuration copy. A callback that ends an apply must use the draft it began on, so a late
    ///     result from a closed project never counts against this one.
    /// </summary>
    public readonly ConfigDraft ConfigDraft = new();

    /// <summary>
    ///     The text that the user typed in an Atmos configuration field and did not commit, with `key/member` as the
    ///     dictionary key. The key part is the solver configuration key or <see cref="ConfigLabels.AtmosKey" />.
    /// </summary>
    public readonly Dictionary<string, string> ConfigTextDrafts = new(StringComparer.Ordinal);

    /// <summary>
    ///     The error that each Atmos configuration field shows, with the same keys as <see cref="ConfigTextDrafts" />.
    /// </summary>
    public readonly Dictionary<string, string> ConfigFieldErrors = [];

    public readonly TopologyDraft Topology = new();

    /// <summary>
    ///     The viewport pick that fills the endpoints of <see cref="Topology" />.
    /// </summary>
    public readonly PortalEndpointCapture PortalCapture = new();

    public readonly ChunkDraft Chunk = new();

    /// <summary>
    ///     The "Push gas out" checkbox. It applies to all classification edits: the Paint room tool, Set classification
    ///     on the voxel selection, and the Fill and Seal actions of a chunk.
    /// </summary>
    public bool PushGasOut;

    public readonly GasDraft Gas = new();

    /// <summary>
    ///     Gets what the classification edits do with the gas of air voxels that become solid, from
    ///     <see cref="PushGasOut" />.
    /// </summary>
    public GasDisplacement Displacement => PushGasOut ? GasDisplacement.Displace : GasDisplacement.Delete;
    public readonly NewSimulationDraft NewSimulation = new();
    public readonly SolverAddDraft SolverAdd = new();

    /// <summary>
    ///     The "Solver state" section of the selected stage.
    /// </summary>
    public readonly SolverStateDraft SolverState = new();

    /// <summary>
    ///     The simulation tree, refreshed from each frame.
    /// </summary>
    public readonly SimulationTree Tree = new();

    /// <summary>
    ///     The one selection. It also stands for the chunk, link set, and solver stage the older panels act on.
    /// </summary>
    public readonly WorkspaceSelection Selection = new();

    /// <summary>
    ///     A form Properties should open, scroll to, and focus the next time it draws the selected node.
    /// </summary>
    public PropertiesForm FocusForm;

    public string? SimulationFeedback;
    public bool SimulationFeedbackIsError;
    public string? TopologyFeedback;
    public bool TopologyFeedbackIsError;
    public FeedbackMessage? ChunkFeedback;
    public FeedbackMessage? VoxelFeedback;
    public FeedbackMessage? InjectionFeedback;
    public FeedbackMessage? GasRegistryFeedback;
    public FeedbackMessage? NewGasFeedback;
    public FeedbackMessage? ConfigurationFeedback;
    public FeedbackMessage? SolverFeedback;

    public AtmosSimulationId? SimulationPendingRemoval;
    public bool RemoveSimulationModalOpen;
    public bool RequestRemoveSimulation;
    public ExplicitLinkSetHandle? TopologyPendingRemoval;
    public bool RemoveTopologyModalOpen;
    public bool RequestRemoveTopology;
    public AtmosChunkHandle? ChunkPendingRemoval;
    public bool RemoveChunkModalOpen;
    public bool RequestRemoveChunk;
    public bool ResetConfigurationModalOpen;
    public bool RequestResetConfiguration;

    /// <summary>
    ///     The recorded operation the Timeline panel shows details for.
    /// </summary>
    public AtmosWorldRecordedOperation? TimelineOperation;

    public string? TimelineError;

    /// <summary>
    ///     A scrub target that waits for the host to finish the previous seek.
    /// </summary>
    public long? PendingScrubTick;

    /// <summary>
    ///     The first tick the timeline track shows.
    /// </summary>
    public long TimelineFirstTick;

    /// <summary>
    ///     Tick reached by the last Step press. Cleared by Run and by anything else that moves the world away from that
    ///     tick, so the "Stepped to" line never describes a state the user is no longer looking at.
    /// </summary>
    public long? SteppedToTick;

    /// <summary>
    ///     Disposes every surface. Call it on the UI thread, because the surfaces own GPU resources.
    /// </summary>
    public void Dispose()
    {
        foreach (var surface in Surfaces)
            surface.Dispose();

        Surfaces.Clear();
    }
}

/// <summary>
///     A form that a tree context menu item such as "Add Chunk..." asks Properties to focus.
/// </summary>
internal enum PropertiesForm
{
    None,
    NewSimulation,
    NewChunk,
    NewPortal,
    NewDock,
    NewSolverStage,
    NewGas
}

/// <summary>
///     A command outcome shown beside the control that sent it.
/// </summary>
internal readonly record struct FeedbackMessage(string Message, bool IsError);

/// <summary>
///     The new portal and new dock forms of the Topology properties.
/// </summary>
internal sealed class TopologyDraft
{
    public AtmosCellRef? PortalFirst;
    public AtmosCellRef? PortalSecond;
    public float AreaFraction = 1f;
    public bool Gas = true;
    public bool Thermal = true;
    public int DockFirstSimulation;
    public int DockFirstChunk;
    public int DockFirstFace;
    public int DockSecondSimulation;
    public int DockSecondChunk;
    public int DockSecondFace;
    public int DockRotation;
    public bool DockFlipU;
    public bool DockFlipV;
}

/// <summary>
///     The chunk forms of Properties: the new chunk, the fill classification, faces and permeability, and the
///     inject-by-coordinates voxel. All the forms edit the selected chunk node.
/// </summary>
internal sealed class ChunkDraft
{
    public int NewX;
    public int NewY;
    public int NewZ;
    public int NewRoomId = 1;
    public int ToolClassification;
    public VoxelFaces ToolBlockedFaces = VoxelFaces.All;
    public float ToolPermeability = VoxelPermeability.Open;
    public int InjectionX;
    public int InjectionY;
    public int InjectionZ;
}

/// <summary>
///     The add-gas form of the Gases properties and the component editors of the gas nodes.
/// </summary>
/// <remarks>
///     The components of the new gas are on a placeholder gas, id 0, of <see cref="NewComponents" />, so
///     <see cref="AtmosConfigEditor" /> parses each member edit and validates its range before the gas exists.
/// </remarks>
internal sealed class GasDraft
{
    public string Name = Locale.GetString("simulation-new-gas-name");
    /// <summary>
    ///     The molar Cv as the user typed it, in J/(mol·K).
    /// </summary>
    public string MolarCvText =
        AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume.ToString("R", CultureInfo.InvariantCulture);
    public int LiquidId = -1;
    public float MolarMass;

    public readonly AtmosConfig NewComponents = CreateNewComponents();

    /// <summary>
    ///     The component key that the user selected in an add-component combo. The dictionary key is the gas id, as
    ///     invariant text.
    /// </summary>
    public readonly Dictionary<string, string> ComponentPicks = new(StringComparer.Ordinal);

    /// <summary>
    ///     The text that the user typed in a component member field and did not commit, with
    ///     <see cref="GetMemberDraftId" /> as the key.
    /// </summary>
    public readonly Dictionary<string, string> TextDrafts = new(StringComparer.Ordinal);

    /// <summary>
    ///     The error that each component member field shows, with the same keys as <see cref="TextDrafts" />.
    /// </summary>
    public readonly Dictionary<string, string> FieldErrors = new(StringComparer.Ordinal);

    /// <summary>
    ///     Builds the key of a component member field: the gas id, the component key, and the member name, with `/`
    ///     between them. The gas id is -1 for the new gas.
    /// </summary>
    public static string GetMemberDraftId(int gasId, string key, string member)
    {
        return $"{gasId}/{key}/{member}";
    }

    /// <summary>
    ///     Parses <see cref="MolarCvText" /> as an invariant number.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> if the text is a finite number of at least 0. <see cref="WorkbenchSession.AddGas" />
    ///     accepts these values.
    /// </returns>
    public bool TryGetMolarCv(out float molarCv)
    {
        return float.TryParse(MolarCvText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out molarCv) &&
               float.IsFinite(molarCv) && molarCv >= 0f;
    }

    private static AtmosConfig CreateNewComponents()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "new-gas" });
        foreach (var entry in NumosToolDefaults.CreateNewGasComponents())
            config.GasRegistry.SetComponent(0, entry);

        return config;
    }
}

/// <summary>
///     The chunk dimensions of the add-simulation form.
/// </summary>
internal sealed class NewSimulationDraft
{
    public int Width = AtmosChunkConstants.DefaultWidth;
    public int Height = AtmosChunkConstants.DefaultHeight;
    public int Depth = 1;
}

/// <summary>
///     The add-stage form of the solver pipeline.
/// </summary>
internal sealed class SolverAddDraft
{
    /// <summary>
    ///     The stage picked to add, or <see langword="null" /> before a pick.
    /// </summary>
    public string? StageName;
}
