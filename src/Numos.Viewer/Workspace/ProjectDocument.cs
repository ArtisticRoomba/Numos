using System.Globalization;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.SimDrawer;
using Numos.Viewer.Rendering.Viewport;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

internal sealed record ReactionEditResult(long Revision, int Id, ReactionDefinition Definition,
    TreeNodeId? Selection, FeedbackMessage Feedback, int? BranchId = null);

/// <summary>
///     The viewer's UI state for one open project: surfaces, drafts, feedback, pending removals, and timeline state.
/// </summary>
/// <remarks>
///     <para>
///         The viewer replaces the document whenever the frame's <see cref="Numos.Workbench.WorkbenchFrame.ProjectEpoch" />
///         changes, so nothing here outlives its project.
///     </para>
///     <para>
///         The editable values are fields, so ImGui widgets can take them by <see langword="ref" />. Program
///         preferences and the render caches of the active surface stay on the viewer.
///     </para>
/// </remarks>
internal sealed class ProjectDocument : IDisposable
{
    public readonly ChunkDraft Chunk = new();

    /// <summary>
    ///     The editable configuration copy. A callback that ends an apply must use the draft it began on, so a late
    ///     result from a closed project never counts against this one.
    /// </summary>
    public readonly ConfigDraft ConfigDraft = new();

    /// <summary>
    ///     The error that each Atmos configuration field shows, with the same keys as <see cref="ConfigTextDrafts" />.
    /// </summary>
    public readonly Dictionary<string, string> ConfigFieldErrors = [];

    /// <summary>
    ///     The text that the user typed in an Atmos configuration field and did not commit, with `key/member` as the
    ///     dictionary key. The key part is the solver configuration key or <see cref="ConfigLabels.AtmosKey" />.
    /// </summary>
    public readonly Dictionary<string, string> ConfigTextDrafts = new(StringComparer.Ordinal);

    public GasDraft Gas { get; private set; } = new();
    public readonly NewSimulationDraft NewSimulation = new();

    /// <summary>
    ///     The viewport pick that fills the endpoints of <see cref="Topology" />.
    /// </summary>
    public readonly PortalEndpointCapture PortalCapture = new();

    /// <summary>
    ///     The one selection.
    /// </summary>
    public readonly WorkspaceSelection Selection = new();
    public readonly SolverAddDraft SolverAdd = new();

    /// <summary>
    ///     The "Solver state" section of the selected stage.
    /// </summary>
    public readonly SolverStateDraft SolverState = new();
    /// <summary>
    ///     One surface per simulation in the frame, sorted by simulation id.
    /// </summary>
    public readonly List<SimulationSurface> Surfaces = [];

    public readonly TopologyDraft Topology = new();

    /// <summary>
    ///     The simulation tree, refreshed from each frame.
    /// </summary>
    public readonly SimulationTree Tree = new();

    /// <summary>
    ///     The simulation the viewer presents and edits. Every command names its simulation, so the session's active
    ///     simulation only follows it for the session's own defaults.
    /// </summary>
    public AtmosSimulationId? ActiveSimulationId;
    public FeedbackMessage? ChunkFeedback;
    public AtmosChunkHandle? ChunkPendingRemoval;
    public FeedbackMessage? ConfigurationFeedback;

    /// <summary>
    ///     A form Properties should open, scroll to, and focus the next time it draws the selected node.
    /// </summary>
    public PropertiesForm FocusForm;

    /// <summary>
    ///     Builder for the UI thread: the visualization list, snapshot field queries, and slices. Background builds
    ///     use one builder per surface, because one builder must not run two builds at once.
    /// </summary>
    public SimulationFrameBuilder? FrameBuilder;
    public FeedbackMessage? GasRegistryFeedback;
    public FeedbackMessage? InjectionFeedback;
    public FeedbackMessage? NewGasFeedback;

    /// <summary>
    ///     A simulation to activate once a frame lists it, such as one the viewer just asked the host to add.
    /// </summary>
    public AtmosSimulationId? PendingActiveSimulationId;

    /// <summary>
    ///     A scrub target that waits for the host to finish the previous seek.
    /// </summary>
    public long? PendingScrubTick;

    /// <summary>
    ///     The frame's configuration copy that <see cref="FrameBuilder" /> and the surface builders were made from.
    /// </summary>
    public AtmosConfig? PresentationConfig;

    /// <summary>
    ///     The timeline revision of the draw data on screen. A change means the timeline moved the world.
    /// </summary>
    public long PresentedTimelineRevision = long.MinValue;

    /// <summary>
    ///     The "Push gas out" checkbox. It applies to all classification edits: the Paint room tool, Set classification
    ///     on the voxel selection, and the Fill and Seal actions of a chunk.
    /// </summary>
    public bool PushGasOut;
    public bool RemoveChunkModalOpen;
    public bool RemoveSimulationModalOpen;
    public bool RemoveTopologyModalOpen;
    public bool RequestRemoveChunk;
    public bool RequestRemoveSimulation;
    public bool RequestRemoveTopology;
    public bool RequestResetConfiguration;
    public ReactionAction? PendingReactionAction;
    public bool RequestReactionConfirmation;
    public ReactionDefinition? TestReaction;
    public bool ResetConfigurationModalOpen;
    private readonly Dictionary<(int, ReactionDefinition), ReactionDraft> _reactionDrafts = [];
    private IReadOnlyList<ReactionDefinition> _previousReactions = [];
    private IReadOnlyList<GasProperties> _previousGases = [];
    public ReactionDraft Reaction { get; private set; } = new();
    public bool ReactionApplyPending;
    public ReactionEditResult? PendingReactionResult;

    public bool TryBeginReactionEdit()
    {
        if (ReactionApplyPending)
            return false;

        ReactionApplyPending = true;
        return true;
    }

    internal void ResetCatalogDrafts()
    {
        ConfigDraft.Reset();
        Gas = new GasDraft();
        Reaction = new ReactionDraft();
        NewReaction.Reset();
        _reactionDrafts.Clear();
        PendingReactionAction = null;
        PendingReactionResult = null;
        RequestReactionConfirmation = false;
        ReactionApplyPending = false;
        TestReaction = null;
        Mixture.GasId = 0;
        Mixture.FillReactionId = 0;
        ReactionFeedback = NewReactionFeedback = GasRegistryFeedback = NewGasFeedback = null;
        if (Selection.Current?.Kind == TreeNodeKind.Gas)
            Selection.Select(TreeNodeId.Gases, Tree);
        else if (Selection.Current?.Kind == TreeNodeKind.Reaction)
            Selection.Select(TreeNodeId.Reactions, Tree);
    }

    public int? FinishReactionEdit(long revision, IReadOnlyList<ReactionDefinition> reactions, int? branchId = null)
    {
        if (PendingReactionResult is not { } result || revision < result.Revision)
            return null;

        PendingReactionResult = null;
        ReactionApplyPending = false;
        if (result.Revision != revision || result.BranchId != branchId || Selection.Current != result.Selection ||
            (uint)result.Id >= (uint)reactions.Count ||
            !result.Definition.Equals(reactions[result.Id]))
            return null;

        SelectReaction(result.Id, result.Definition);
        ReactionFeedback = result.Feedback;
        return result.Id;
    }

    public bool SelectReaction(int id, ReactionDefinition definition)
    {
        if (Reaction.LoadedId == id && definition.Equals(Reaction.Loaded))
            return false;

        if (Reaction.LoadedId is { } previous && Reaction.Loaded is { } original && Reaction.IsDirty)
            _reactionDrafts[(previous, original)] = Reaction;

        if (_reactionDrafts.Remove((id, definition), out var saved))
            Reaction = saved;
        else
        {
            Reaction = new ReactionDraft();
            Reaction.Load(id, definition);
        }

        return true;
    }

    public void SyncReactionDefinitions(IReadOnlyList<ReactionDefinition> reactions, IReadOnlyList<GasProperties> gases)
    {
        if (ReferenceEquals(_previousReactions, reactions) && ReferenceEquals(_previousGases, gases))
            return;

        if (Reaction.LoadedId is { } id && Reaction.Loaded is { } original &&
            ((uint)id >= (uint)reactions.Count || !original.Equals(reactions[id]) ||
             !Reaction.GasesMatch(_previousGases, gases)))
        {
            if (Reaction.IsDirty)
                _reactionDrafts[(id, original)] = Reaction;
            Reaction = new ReactionDraft();
        }
        if (!NewReaction.GasesMatch(_previousGases, gases))
            NewReaction.Reset();

        foreach (var (key, draft) in _reactionDrafts.ToArray())
        {
            var (previousId, definition) = key;
            if (!draft.GasesMatch(_previousGases, gases))
            {
                _reactionDrafts.Remove(key);
                continue;
            }

            if ((uint)previousId < (uint)reactions.Count && definition.Equals(reactions[previousId]))
                continue;

            if ((uint)previousId >= (uint)_previousReactions.Count || !definition.Equals(_previousReactions[previousId]) ||
                _previousReactions.Count(definition.Equals) != 1 || reactions.Count(definition.Equals) != 1)
                continue;

            int movedId = 0;
            while (!definition.Equals(reactions[movedId]))
                movedId++;
            _reactionDrafts.Remove(key);
            draft.MoveTo(movedId);
            _reactionDrafts[(movedId, definition)] = draft;
        }

        _previousReactions = reactions;
        _previousGases = gases;
    }

    public void AcceptReactionEdit(int id, ReactionDefinition expected, ReactionDraft draft)
    {
        _reactionDrafts.Remove((draft.LoadedId ?? id, expected));
        draft.Reset();
    }

    public readonly ReactionDraft NewReaction = new();

    public string? SimulationFeedback;
    public bool SimulationFeedbackIsError;

    public readonly MixtureDraft Mixture = new();
    public readonly MixtureViewportState MixtureView = new();
    public FeedbackMessage? NewMixtureFeedback;
    public GasMixtureId? MixtureFeedbackId;
    public FeedbackMessage? MixtureFeedback;
    public FeedbackMessage? NewReactionFeedback;
    public FeedbackMessage? ReactionFeedback;

    public AtmosSimulationId? SimulationPendingRemoval;
    public FeedbackMessage? SolverFeedback;

    /// <summary>
    ///     Tick reached by the last Step press. Cleared by Run and by anything else that moves the world away from that
    ///     tick, so the "Stepped to" line never describes a state the user is no longer looking at.
    /// </summary>
    public long? SteppedToTick;

    public string? TimelineError;

    /// <summary>
    ///     The first tick the timeline track shows.
    /// </summary>
    public long TimelineFirstTick;

    /// <summary>
    ///     The recorded operation the Timeline panel shows details for.
    /// </summary>
    public AtmosWorldRecordedOperation? TimelineOperation;
    public string? TopologyFeedback;
    public bool TopologyFeedbackIsError;
    public ExplicitLinkSetHandle? TopologyPendingRemoval;
    public FeedbackMessage? VoxelFeedback;

    /// <summary>
    ///     Gets what the classification edits do with the gas of air voxels that become solid, from
    ///     <see cref="PushGasOut" />.
    /// </summary>
    public GasDisplacement Displacement => PushGasOut ? GasDisplacement.Displace : GasDisplacement.Delete;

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
    NewGas,
    NewReaction,
    NewMixture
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
    public float AreaFraction = 1f;
    public int DockFirstChunk;
    public int DockFirstFace;
    public int DockFirstSimulation;
    public bool DockFlipU;
    public bool DockFlipV;
    public int DockRotation;
    public int DockSecondChunk;
    public int DockSecondFace;
    public int DockSecondSimulation;
    public bool Gas = true;
    public AtmosCellRef? PortalFirst;
    public AtmosCellRef? PortalSecond;
    public bool Thermal = true;
}

/// <summary>
///     The chunk forms of Properties: the new chunk, the fill classification, faces and permeability, and the
///     inject-by-coordinates voxel. All the forms edit the selected chunk node.
/// </summary>
internal sealed class ChunkDraft
{
    public int InjectionX;
    public int InjectionY;
    public int InjectionZ;
    public int NewRoomId = 1;
    public int NewX;
    public int NewY;
    public int NewZ;
    public VoxelFaces ToolBlockedFaces = VoxelFaces.All;
    public int ToolClassification;
    public float ToolPermeability = VoxelPermeability.Open;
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
    /// <summary>
    ///     The component key that the user selected in an add-component combo. The dictionary key is the gas id, as
    ///     invariant text.
    /// </summary>
    public readonly Dictionary<string, string> ComponentPicks = new(StringComparer.Ordinal);

    /// <summary>
    ///     The error that each component member field shows, with the same keys as <see cref="TextDrafts" />.
    /// </summary>
    public readonly Dictionary<string, string> FieldErrors = new(StringComparer.Ordinal);

    public readonly AtmosConfig NewComponents = CreateNewComponents();

    /// <summary>
    ///     The text that the user typed in a component member field and did not commit, with
    ///     <see cref="GetMemberDraftId" /> as the key.
    /// </summary>
    public readonly Dictionary<string, string> TextDrafts = new(StringComparer.Ordinal);
    public int LiquidId = -1;
    /// <summary>
    ///     The molar Cv as the user typed it, in J/(mol·K).
    /// </summary>
    public string MolarCvText =
        AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume.ToString("R", CultureInfo.InvariantCulture);
    public float MolarMass;
    public string Name = Locale.GetString("simulation-new-gas-name");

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
               float.IsFinite(molarCv) &&
               molarCv >= 0f;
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
///     The forms of the Mixtures and Mixture properties.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="Volume" /> and <see cref="Temperature" /> edit the selected mixture. <see cref="Load" /> keeps
///         each one equal to the frame until the user types into it, so a running world does not overwrite a value
///         being typed.
///     </para>
///     <para>
///         The defaults light the default hydrogen fire: 1 m³ at room temperature, an extent of 10 mol of reaction,
///         and a 0.01 m³ source at 1500 K.
///     </para>
///     <para>
///         The validators return a locale key, or <see langword="null" /> for valid input. <see cref="ValidationKeys" />
///         lists every key they can return.
///     </para>
/// </remarks>
internal sealed class MixtureDraft
{
    public const float DefaultVolume = 1f;
    public const float DefaultMoles = 10f;
    public const float DefaultExtent = 10f;
    public const float DefaultIgnitionTemperature = 1500f;
    public const float DefaultIgnitionVolume = 0.01f;

    public const string VolumeInvalidKey = "mixture-volume-invalid";
    public const string TemperatureInvalidKey = "mixture-temperature-invalid";
    public const string GasInvalidKey = "mixture-gas-invalid";
    public const string AddAmountInvalidKey = "mixture-add-amount-invalid";
    public const string SetAmountInvalidKey = "mixture-set-amount-invalid";
    public const string IgnitionInvalidKey = "ignition-positive-temperature-volume-required";
    public const string ReactionInvalidKey = "mixture-reaction-invalid";
    public const string ExtentInvalidKey = "mixture-extent-invalid";

    /// <summary>
    ///     Volume of a new mixture, in cubic metres (m³).
    /// </summary>
    public float NewVolume = DefaultVolume;

    /// <summary>
    ///     Temperature of a new mixture, in kelvins (K).
    /// </summary>
    public float NewTemperature = AtmosPhysicalConstants.RoomTemperature;

    /// <summary>
    ///     The volume to set on the selected mixture, in cubic metres (m³).
    /// </summary>
    public float Volume;

    /// <summary>
    ///     The temperature to set on the selected mixture, in kelvins (K).
    /// </summary>
    public float Temperature;

    public int GasId;

    /// <summary>
    ///     The amount to add or set, in moles (mol).
    /// </summary>
    public float GasMoles = DefaultMoles;

    /// <summary>
    ///     The temperature of added gas, in kelvins (K).
    /// </summary>
    public float GasTemperature = AtmosPhysicalConstants.RoomTemperature;

    public float IgnitionTemperature = DefaultIgnitionTemperature;

    /// <summary>
    ///     The volume the ignition source lights, in cubic metres (m³).
    /// </summary>
    public float IgnitionVolume = DefaultIgnitionVolume;

    public int FillReactionId;

    /// <summary>
    ///     The moles of reaction the fill prepares for.
    /// </summary>
    public float FillExtent = DefaultExtent;

    private float _frameVolume;
    private float _frameTemperature;
    private bool _reload;

    /// <summary>
    ///     Every locale key the validators can return.
    /// </summary>
    public static IReadOnlyList<string> ValidationKeys { get; } =
    [
        VolumeInvalidKey,
        TemperatureInvalidKey,
        GasInvalidKey,
        AddAmountInvalidKey,
        SetAmountInvalidKey,
        IgnitionInvalidKey,
        ReactionInvalidKey,
        ExtentInvalidKey
    ];

    /// <summary>
    ///     The mixture the last <see cref="Load" /> read, or <see langword="null" /> before the first one.
    /// </summary>
    public GasMixtureId? LoadedId { get; private set; }

    /// <summary>
    ///     Whether <see cref="Volume" /> or <see cref="Temperature" /> differs from its last frame or accepted edit
    ///     value.
    /// </summary>
    public bool IsEditDirty => VolumeChanged || TemperatureChanged;
    internal bool VolumeChanged => !Volume.Equals(_frameVolume);
    internal bool TemperatureChanged => !Temperature.Equals(_frameTemperature);

    internal void AcceptVolume(float value)
    {
        _frameVolume = value;
    }

    internal void AcceptTemperature(float value)
    {
        _frameTemperature = value;
    }

    /// <summary>
    ///     Brings the edit fields up to date with a frame of the selected mixture.
    /// </summary>
    /// <param name="mixture">The selected mixture as the frame shows it.</param>
    /// <returns><see langword="true" /> when the mixture is another one than the last call's.</returns>
    /// <remarks>
    ///     A field follows the frame when its value matches the last frame or accepted edit value. A switch to another
    ///     mixture or a call to <see cref="Revert" /> also copies the frame.
    /// </remarks>
    public bool Load(WorkbenchMixtureFrame mixture)
    {
        bool switched = LoadedId != mixture.Id;
        bool copy = switched || _reload;
        if (copy || Volume.Equals(_frameVolume))
            Volume = mixture.Volume;

        if (copy || Temperature.Equals(_frameTemperature))
            Temperature = mixture.Temperature;

        _frameVolume = mixture.Volume;
        _frameTemperature = mixture.Temperature;
        _reload = false;
        LoadedId = mixture.Id;
        return switched;
    }

    /// <summary>
    ///     Makes the next <see cref="Load" /> copy the frame into both edit fields.
    /// </summary>
    public void Revert()
    {
        _reload = true;
    }

    public string? ValidateNew()
    {
        return ValidateVolume(NewVolume) ?? ValidateTemperature(NewTemperature);
    }

    public string? ValidateEditVolume()
    {
        return ValidateVolume(Volume);
    }

    public string? ValidateEditTemperature()
    {
        return ValidateTemperature(Temperature);
    }

    /// <summary>
    ///     Checks the add-gas fields. Added gas needs a positive amount.
    /// </summary>
    /// <param name="gasCount">The number of registered gases.</param>
    public string? ValidateAddGas(int gasCount)
    {
        if (GasId < 0 || GasId >= gasCount)
            return GasInvalidKey;

        if (!float.IsFinite(GasMoles) || GasMoles <= 0f)
            return AddAmountInvalidKey;

        return ValidateTemperature(GasTemperature);
    }

    /// <summary>
    ///     Checks the set-amount fields. Zero is valid and removes the gas.
    /// </summary>
    /// <param name="gasCount">The number of registered gases.</param>
    public string? ValidateSetGas(int gasCount)
    {
        if (GasId < 0 || GasId >= gasCount)
            return GasInvalidKey;

        return !float.IsFinite(GasMoles) || GasMoles < 0f ? SetAmountInvalidKey : null;
    }

    public string? ValidateIgnition()
    {
        return float.IsFinite(IgnitionTemperature) &&
               IgnitionTemperature > 0f &&
               float.IsFinite(IgnitionVolume) &&
               IgnitionVolume > 0f
            ? null
            : IgnitionInvalidKey;
    }

    /// <param name="reactionCount">The number of configured reactions.</param>
    public string? ValidateFill(int reactionCount)
    {
        if (FillReactionId < 0 || FillReactionId >= reactionCount)
            return ReactionInvalidKey;

        return !float.IsFinite(FillExtent) || FillExtent < 0f ? ExtentInvalidKey : null;
    }

    private static string? ValidateVolume(float volume)
    {
        return float.IsFinite(volume) && volume > 0f ? null : VolumeInvalidKey;
    }

    private static string? ValidateTemperature(float temperature)
    {
        return float.IsFinite(temperature) && temperature >= 0f ? null : TemperatureInvalidKey;
    }
}

/// <summary>
///     One gas row of a reaction's inputs, outputs, or exponents.
/// </summary>
internal sealed class ReactionGasRow
{
    public int GasId;

    /// <summary>
    ///     The coefficient in moles per mole of reaction, or the rate exponent.
    /// </summary>
    public float Value = 1f;
}

/// <summary>
///     One speed factor row of a linear reaction. It mirrors <see cref="ReactionSpeedFactor" />.
/// </summary>
internal sealed class ReactionSpeedFactorRow
{
    public int GasId;

    /// <summary>
    ///     The concentration at the line's lower point, in mol/m³.
    /// </summary>
    public float LowBound;

    /// <summary>
    ///     The concentration at the line's upper point, in mol/m³.
    /// </summary>
    public float HighBound = 1f;

    public float LowFactor = 1f;
    public float HighFactor = 1f;
    public bool LowStrict;
    public bool HighStrict;
}

/// <summary>
///     The fields of one reaction, for the reaction editor and the new-reaction form.
/// </summary>
/// <remarks>
///     <para>
///         The draft holds the fields of both kinds, so a switch of <see cref="Kind" /> and back keeps what was typed.
///         <see cref="ToDefinition" /> emits only the fields of <see cref="Kind" /> and sorts each list the way
///         <see cref="ReactionDefinitions.FromConfig" /> does. A draft loaded from a frame's definition therefore
///         equals that definition until the user changes a value.
///     </para>
///     <para>
///         The frame's definition holds zeros in the fields of the other kind. <see cref="Load" /> puts the defaults
///         of a new draft there instead, so a switch of kind starts from valid values.
///     </para>
///     <para>
///         A new draft is an inert standard reaction: one mole of gas 0 in, nothing out, and an Arrhenius factor of 0.
///     </para>
///     <para>
///         <see cref="Validate" /> checks the rules of <see cref="ReactionDefinitions.Validate" /> and returns a locale
///         key, or <see langword="null" /> for valid input. <see cref="ValidationKeys" /> lists every key it can return.
///     </para>
/// </remarks>
internal sealed class ReactionDraft
{
    public const float DefaultLowTemperature = 300f;
    public const float DefaultHighTemperature = 1000f;

    public const string InputsRequiredKey = "reaction-inputs-required";
    public const string GasInvalidKey = "reaction-gas-invalid";
    public const string GasDuplicateKey = "reaction-gas-duplicate";
    public const string AmountInvalidKey = "reaction-amount-invalid";
    public const string ValueInvalidKey = "reaction-value-invalid";
    public const string TemperaturesEqualKey = "reaction-temperatures-equal";
    public const string FactorBoundsEqualKey = "reaction-factor-bounds-equal";
    public const string FactorDuplicateKey = "reaction-factor-duplicate";

    public ReactionKind Kind;
    public readonly List<ReactionGasRow> Inputs = [];
    public readonly List<ReactionGasRow> Outputs = [];

    /// <summary>
    ///     Energy released per mole of reaction, in J/mol. A negative value absorbs energy.
    /// </summary>
    public float EnergyBalance;

    public bool RequiresIgnition;
    public float ArrheniusFactor;

    /// <summary>
    ///     The molar activation energy of a standard reaction, in J/mol.
    /// </summary>
    public float ActivationEnergy;

    public readonly List<ReactionGasRow> Exponents = [];

    /// <summary>
    ///     The temperature of a linear reaction's lower rate point, in kelvins (K).
    /// </summary>
    public float LowTemperature;

    /// <summary>
    ///     The temperature of a linear reaction's upper rate point, in kelvins (K).
    /// </summary>
    public float HighTemperature;

    /// <summary>
    ///     The rate at <see cref="LowTemperature" />, in mol/(m³·s).
    /// </summary>
    public float LowSpeed;

    /// <summary>
    ///     The rate at <see cref="HighTemperature" />, in mol/(m³·s).
    /// </summary>
    public float HighSpeed;

    public bool LowStrict;
    public bool HighStrict;
    public readonly List<ReactionSpeedFactorRow> SpeedFactors = [];

    public ReactionDraft()
    {
        SetTemplate();
    }

    /// <summary>
    ///     Every locale key <see cref="Validate" /> can return.
    /// </summary>
    public static IReadOnlyList<string> ValidationKeys { get; } =
    [
        InputsRequiredKey,
        GasInvalidKey,
        GasDuplicateKey,
        AmountInvalidKey,
        ValueInvalidKey,
        TemperaturesEqualKey,
        FactorBoundsEqualKey,
        FactorDuplicateKey
    ];

    /// <summary>
    ///     The reaction id the draft stands for, or <see langword="null" /> before the first <see cref="Load" />.
    /// </summary>
    public int? LoadedId { get; private set; }

    public void MoveTo(int id) => LoadedId = id;

    public bool GasesMatch(IReadOnlyList<GasProperties> previous, IReadOnlyList<GasProperties> current)
    {
        bool Matches(int id) => (uint)id < (uint)previous.Count && (uint)id < (uint)current.Count &&
                                previous[id].Name == current[id].Name;
        return Inputs.All(row => Matches(row.GasId)) && Outputs.All(row => Matches(row.GasId)) &&
               Exponents.All(row => Matches(row.GasId)) && SpeedFactors.All(row => Matches(row.GasId)) &&
               (Loaded is not { } loaded || (loaded.Inputs.All(row => Matches(row.GasId)) &&
                loaded.Outputs.All(row => Matches(row.GasId)) && loaded.Exponents.All(row => Matches(row.GasId)) &&
                loaded.SpeedFactors.All(row => Matches(row.GasId))));
    }

    /// <summary>
    ///     The definition the fields are compared against, or <see langword="null" /> before the first
    ///     <see cref="Load" />.
    /// </summary>
    public ReactionDefinition? Loaded { get; private set; }

    /// <summary>
    ///     Whether <see cref="ToDefinition" /> differs from <see cref="Loaded" />. A draft that loaded nothing is never
    ///     dirty.
    /// </summary>
    public bool IsDirty => Loaded != null && !ToDefinition().Equals(Loaded);

    /// <summary>
    ///     Copies a definition into every field.
    /// </summary>
    /// <param name="reactionId">The reaction id of <paramref name="definition" />.</param>
    /// <param name="definition">The definition, with lists sorted as <see cref="ReactionDefinitions.FromConfig" /> sorts them.</param>
    public void Load(int reactionId, ReactionDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        LoadedId = reactionId;
        Loaded = definition;
        CopyFrom(definition);
    }


    /// <summary>
    ///     Sets every field back to <see cref="Loaded" />, or to the defaults of a new draft when nothing was loaded.
    /// </summary>
    public void Reset()
    {
        if (Loaded != null)
            CopyFrom(Loaded);
        else
            SetTemplate();
    }

    /// <summary>
    ///     Builds the definition the fields describe. It holds only the fields of <see cref="Kind" />, and its lists are
    ///     sorted by gas id.
    /// </summary>
    public ReactionDefinition ToDefinition()
    {
        if (Kind == ReactionKind.Linear)
        {
            return new ReactionDefinition
            {
                Kind = Kind,
                Inputs = ToAmounts(Inputs),
                Outputs = ToAmounts(Outputs),
                EnergyBalance = EnergyBalance,
                RequiresIgnition = RequiresIgnition,
                LowTemperature = LowTemperature,
                HighTemperature = HighTemperature,
                LowSpeed = LowSpeed,
                HighSpeed = HighSpeed,
                LowStrict = LowStrict,
                HighStrict = HighStrict,
                SpeedFactors = SpeedFactors
                    .Select(static row => new ReactionSpeedFactor(
                        row.GasId,
                        row.LowBound,
                        row.HighBound,
                        row.LowFactor,
                        row.HighFactor,
                        row.LowStrict,
                        row.HighStrict))
                    .OrderBy(static factor => factor.GasId)
                    .ThenBy(static factor => factor.LowBound)
                    .ThenBy(static factor => factor.HighBound)
                    .ThenBy(static factor => factor.LowFactor)
                    .ThenBy(static factor => factor.HighFactor)
                    .ThenBy(static factor => factor.LowStrict)
                    .ThenBy(static factor => factor.HighStrict)
                    .ToArray()
            };
        }

        return new ReactionDefinition
        {
            Kind = Kind,
            Inputs = ToAmounts(Inputs),
            Outputs = ToAmounts(Outputs),
            EnergyBalance = EnergyBalance,
            RequiresIgnition = RequiresIgnition,
            ArrheniusFactor = ArrheniusFactor,
            ActivationEnergy = ActivationEnergy,
            Exponents = ToAmounts(Exponents)
        };
    }

    /// <summary>
    ///     Checks the fields of <see cref="Kind" />.
    /// </summary>
    /// <param name="gasCount">The number of registered gases.</param>
    /// <remarks>
    ///     A gas can appear once in the inputs, once in the outputs, and once in the exponents. Speed factors can
    ///     repeat a gas.
    /// </remarks>
    public string? Validate(int gasCount)
    {
        if (Inputs.Count == 0)
            return InputsRequiredKey;

        bool linear = Kind == ReactionKind.Linear;
        if (!GasIdsValid(Inputs, gasCount) ||
            !GasIdsValid(Outputs, gasCount) ||
            (linear
                ? SpeedFactors.Any(row => row.GasId < 0 || row.GasId >= gasCount)
                : !GasIdsValid(Exponents, gasCount)))
        {
            return GasInvalidKey;
        }

        if (HasDuplicate(Inputs) || HasDuplicate(Outputs) || (!linear && HasDuplicate(Exponents)))
            return GasDuplicateKey;

        if (!AmountsValid(Inputs) || !AmountsValid(Outputs))
            return AmountInvalidKey;

        if (!float.IsFinite(EnergyBalance))
            return ValueInvalidKey;

        if (!linear)
        {
            return float.IsFinite(ArrheniusFactor) &&
                   float.IsFinite(ActivationEnergy) &&
                   Exponents.All(static row => float.IsFinite(row.Value))
                ? null
                : ValueInvalidKey;
        }

        if (!float.IsFinite(LowTemperature) ||
            !float.IsFinite(HighTemperature) ||
            !float.IsFinite(LowSpeed) ||
            !float.IsFinite(HighSpeed) ||
            SpeedFactors.Any(static row => !float.IsFinite(row.LowBound) ||
                                           !float.IsFinite(row.HighBound) ||
                                           !float.IsFinite(row.LowFactor) ||
                                           !float.IsFinite(row.HighFactor)))
        {
            return ValueInvalidKey;
        }

        if (LowTemperature == HighTemperature)
            return TemperaturesEqualKey;

        if (SpeedFactors.Any(static row => row.LowBound == row.HighBound))
            return FactorBoundsEqualKey;

        return SpeedFactors.Count > 1 && SpeedFactors.DistinctBy(static row =>
            (row.GasId, row.LowBound, row.HighBound, row.LowFactor, row.HighFactor, row.LowStrict, row.HighStrict))
            .Count() != SpeedFactors.Count ? FactorDuplicateKey : null;
    }

    /// <summary>
    ///     Adds a row with a value of 1 for the lowest gas id that <paramref name="rows" /> does not hold yet. When
    ///     every gas is there, the row takes gas 0.
    /// </summary>
    /// <param name="rows">The inputs, outputs, or exponents.</param>
    /// <param name="gasCount">The number of registered gases.</param>
    public static void AddGasRow(List<ReactionGasRow> rows, int gasCount)
    {
        int gasId = 0;
        while (gasId < gasCount && rows.Exists(row => row.GasId == gasId))
            gasId++;

        rows.Add(new ReactionGasRow { GasId = gasId < gasCount ? gasId : 0 });
    }

    /// <summary>
    ///     Adds a speed factor for gas 0 that leaves the rate unchanged: a factor of 1 from 0 to 1 mol/m³.
    /// </summary>
    public void AddSpeedFactor()
    {
        SpeedFactors.Add(new ReactionSpeedFactorRow());
    }

    private void CopyFrom(ReactionDefinition definition)
    {
        Kind = definition.Kind;
        CopyRows(definition.Inputs, Inputs);
        CopyRows(definition.Outputs, Outputs);
        EnergyBalance = definition.EnergyBalance;
        RequiresIgnition = definition.RequiresIgnition;
        if (definition.Kind == ReactionKind.Linear)
        {
            LowTemperature = definition.LowTemperature;
            HighTemperature = definition.HighTemperature;
            LowSpeed = definition.LowSpeed;
            HighSpeed = definition.HighSpeed;
            LowStrict = definition.LowStrict;
            HighStrict = definition.HighStrict;
            SpeedFactors.Clear();
            foreach (var factor in definition.SpeedFactors)
            {
                SpeedFactors.Add(
                    new ReactionSpeedFactorRow
                    {
                        GasId = factor.GasId,
                        LowBound = factor.LowBound,
                        HighBound = factor.HighBound,
                        LowFactor = factor.LowFactor,
                        HighFactor = factor.HighFactor,
                        LowStrict = factor.LowStrict,
                        HighStrict = factor.HighStrict
                    });
            }

            SetStandardDefaults();
        }
        else
        {
            ArrheniusFactor = definition.ArrheniusFactor;
            ActivationEnergy = definition.ActivationEnergy;
            CopyRows(definition.Exponents, Exponents);
            SetLinearDefaults();
        }
    }

    private void SetTemplate()
    {
        Kind = ReactionKind.Standard;
        Inputs.Clear();
        Inputs.Add(new ReactionGasRow());
        Outputs.Clear();
        EnergyBalance = 0f;
        RequiresIgnition = false;
        SetStandardDefaults();
        SetLinearDefaults();
    }

    private void SetStandardDefaults()
    {
        ArrheniusFactor = 0f;
        ActivationEnergy = 0f;
        Exponents.Clear();
    }

    private void SetLinearDefaults()
    {
        LowTemperature = DefaultLowTemperature;
        HighTemperature = DefaultHighTemperature;
        LowSpeed = 0f;
        HighSpeed = 0f;
        LowStrict = false;
        HighStrict = false;
        SpeedFactors.Clear();
    }

    private static void CopyRows(IReadOnlyList<ReactionGasAmount> source, List<ReactionGasRow> rows)
    {
        rows.Clear();
        foreach (var amount in source)
            rows.Add(new ReactionGasRow { GasId = amount.GasId, Value = amount.Value });
    }

    private static ReactionGasAmount[] ToAmounts(List<ReactionGasRow> rows)
    {
        return rows
            .Select(static row => new ReactionGasAmount(row.GasId, row.Value))
            .OrderBy(static amount => amount.GasId)
            .ToArray();
    }

    private static bool GasIdsValid(List<ReactionGasRow> rows, int gasCount)
    {
        return rows.TrueForAll(row => row.GasId >= 0 && row.GasId < gasCount);
    }

    private static bool HasDuplicate(List<ReactionGasRow> rows)
    {
        for (int i = 1; i < rows.Count; i++)
        {
            for (int j = 0; j < i; j++)
            {
                if (rows[i].GasId == rows[j].GasId)
                    return true;
            }
        }

        return false;
    }

    private static bool AmountsValid(List<ReactionGasRow> rows)
    {
        return rows.TrueForAll(static row => float.IsFinite(row.Value) && row.Value > 0f);
    }
}

/// <summary>
///     The chunk dimensions of the add-simulation form.
/// </summary>
internal sealed class NewSimulationDraft
{
    public int Depth = 1;
    public int Height = AtmosChunkConstants.DefaultHeight;
    public int Width = AtmosChunkConstants.DefaultWidth;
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
