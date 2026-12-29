using System.Globalization;
using System.Numerics;
using System.Text;
using ImGuiNET;
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private bool _closeCreateProjectModal;
    private bool _closeProjectModalOpen;
    private string? _createProjectError;
    private bool _createProjectModalOpen;
    private bool _createProjectPending;

    private float _ignitionTemperature = 2000f;
    private float _ignitionVolume = 1e-3f;
    private int _gasSourceDraft;
    private string _gasCatalogPath = string.Empty;

    private int _injectionGasId;
    private float _injectionMoles = 1f;
    private float _injectionTemperature = AtmosPhysicalConstants.RoomTemperature;
    private int _newProjectTickRateDraft = AtmosWorld.DefaultTickRate;

    private int _projectChunkDepthDraft = 1;
    private int _projectChunkHeightDraft = AtmosChunkConstants.DefaultHeight;
    private int _projectChunkWidthDraft = AtmosChunkConstants.DefaultWidth;
    private string? _projectLayoutDraft;

    private string _projectNameDraft = "Untitled Simulation";
    private bool _requestOpenCloseProject;

    private bool _requestOpenCreateProject;
    private int _voxelClassificationDraft;

    /// <summary>
    ///     Draws the "Push gas out" checkbox for <see cref="ProjectDocument.PushGasOut" />.
    /// </summary>
    /// <param name="id">The ImGui id suffix. It must be unique for each position of the checkbox in one window.</param>
    /// <returns><see langword="true" /> if the user changed the checkbox.</returns>
    private bool DrawPushGasOutCheckbox(string id)
    {
        bool changed = ImGui.Checkbox($"{Locale.GetString("push-gas-out")}##push-gas-out-{id}", ref _document.PushGasOut);
        ImGuiExtensions.ItemTooltip(Locale.GetString("push-gas-out-tooltip"));
        return changed;
    }

    /// <summary>
    ///     Draws <see cref="DrawPushGasOutCheckbox" /> after the last item, or on the next line when there is no space
    ///     for it.
    /// </summary>
    /// <inheritdoc cref="DrawPushGasOutCheckbox" />
    private bool DrawPushGasOutCheckboxSameLine(string id)
    {
        var style = ImGui.GetStyle();
        float width = ImGui.GetFrameHeight() +
                      style.ItemInnerSpacing.X +
                      ImGui.CalcTextSize(Locale.GetString("push-gas-out")).X;

        SameLineIf(FitsOnLine(width));
        return DrawPushGasOutCheckbox(id);
    }

    private void RequestCreateProject()
    {
        _projectNameDraft = !_frame.HasProject
            ? Locale.GetString("common-untitled-simulation")
            : Locale.GetString("project-name-copy", ("projectName", _frame.ProjectName));

        var dimensions = (_simulation ?? (_frame.Simulations.Count > 0 ? _frame.Simulations[0] : null))
                         ?.ChunkDimensions ??
                         default;

        _projectChunkWidthDraft = dimensions.X > 0 ? dimensions.X : AtmosChunkConstants.DefaultWidth;
        _projectChunkHeightDraft = dimensions.Y > 0 ? dimensions.Y : AtmosChunkConstants.DefaultHeight;
        _projectChunkDepthDraft = dimensions.Z > 0 ? dimensions.Z : 1;
        _gasSourceDraft = 0;
        _gasCatalogPath = string.Empty;
        _projectLayoutDraft = AtmosSolverLayoutCatalog.Default?.Name;
        _newProjectTickRateDraft = _frame.HasProject ? _frame.TickRate : AtmosWorld.DefaultTickRate;
        _createProjectError = null;
        _closeCreateProjectModal = false;
        _requestOpenCreateProject = true;
        _createProjectModalOpen = true;
    }

    private void RequestCloseProject()
    {
        if (!_frame.HasProject)
            return;

        _requestOpenCloseProject = true;
        _closeProjectModalOpen = true;
    }

    private void DrawCreateProjectModal()
    {
        ImGuiExtensions.OpenPopupWhenRequested(Locale.GetString("create-simulation"), ref _requestOpenCreateProject);

        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(
            viewport.Pos + viewport.Size * 0.5f,
            ImGuiCond.Appearing,
            new Vector2(0.5f, 0.5f));

        ImGui.SetNextWindowSize(new Vector2(520, 0), ImGuiCond.Appearing);
        string title = Locale.GetString("create-simulation");
        using var modal = _createProjectPending
            ? ImGuiExtensions.BeginPopupModal(title)
            : ImGuiExtensions.BeginPopupModal(title, ref _createProjectModalOpen);
        if (!modal.IsVisible)
            return;

        if (_closeCreateProjectModal)
        {
            _closeCreateProjectModal = false;
            _createProjectModalOpen = false;
            ImGui.CloseCurrentPopup();
            return;
        }

        ImGui.BeginDisabled(_createProjectPending);
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();

        ImGui.InputText(Locale.GetString("project-name"), ref _projectNameDraft, 128);
        ImGui.Separator();
        ImGui.TextUnformatted(Locale.GetString("chunk-dimensions"));
        ImGuiExtensions.QuestionTooltip(Locale.GetString("chunk-dimensions-description"));

        ImGui.SetNextItemWidth(NumericInputWidth);
        ImGui.InputInt(Locale.GetString("width-project-chunk"), ref _projectChunkWidthDraft);
        ImGui.SetNextItemWidth(NumericInputWidth);
        ImGui.InputInt(Locale.GetString("height-project-chunk"), ref _projectChunkHeightDraft);
        ImGui.SetNextItemWidth(NumericInputWidth);
        ImGui.InputInt(Locale.GetString("depth-project-chunk"), ref _projectChunkDepthDraft);

        ImGui.Separator();
        RenderLayoutCombo();
        ImGui.SetNextItemWidth(NumericInputWidth);
        ImGui.InputInt(Locale.GetString("new-project-tick-rate") + "##new-project", ref _newProjectTickRateDraft, 0, 0);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("new-project-tick-rate-description"));

        ImGui.Separator();
        string[] sources = [Locale.GetString("catalog-built-in"), Locale.GetString("catalog-empty"), Locale.GetString("catalog-yaml")];
        ImGui.Combo(Locale.GetString("catalog-source"), ref _gasSourceDraft, sources, sources.Length);
        if (_gasSourceDraft == 2)
        {
            ImGui.InputText(Locale.GetString("replay-file-path-label"), ref _gasCatalogPath, 4096);
            ImGui.SameLine();
            if (ImGui.Button(Locale.GetString("common-browse")) && PickCatalogPath(false) is { } path)
                _gasCatalogPath = path;
        }

        if (_frame.HasProject)
        {
            int branchCount = _frame.Timeline?.Branches.Count ?? 0;
            ImGui.Spacing();
            ImGuiExtensions.TextColoredUnformatted(
                ViewerTheme.Caution,
                branchCount > 1
                    ? Locale.GetString("create-project-discard-branches", ("branchCount", branchCount))
                    : Locale.GetString("create-project-close-current"));
        }

        if (!string.IsNullOrWhiteSpace(_createProjectError))
        {
            ImGui.Spacing();
            ImGuiExtensions.Feedback(_createProjectError, true);
        }

        ImGui.Spacing();

        // The host creates the project. The modal stays open until it answers, so a rejected option can be fixed.
        ImGui.BeginDisabled(IsBusy || (_gasSourceDraft == 2 && string.IsNullOrWhiteSpace(_gasCatalogPath)));
        if (ImGui.Button(Locale.GetString("create"), new Vector2(120, 0)))
        {
            if (TimelineTiming.DescribeTickRateError(_newProjectTickRateDraft) is { } tickRateError)
            {
                _createProjectError = tickRateError;
            }
            else
            {
                _createProjectError = null;
                CreateSimulationProject(
                    _projectNameDraft,
                    _projectChunkWidthDraft,
                    _projectChunkHeightDraft,
                    _projectChunkDepthDraft,
                    _gasSourceDraft == 0,
                    _gasSourceDraft == 2 ? _gasCatalogPath : null,
                    _projectLayoutDraft,
                    _newProjectTickRateDraft);
            }
        }

        ImGui.EndDisabled();

        ImGui.SameLine();
        if (ImGui.Button(Locale.GetString("common-cancel"), new Vector2(120, 0)))
        {
            _createProjectModalOpen = false;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws the combo that selects the catalog layout for the stage list of a new project. Later, the Solvers
    ///     properties change the stages.
    /// </summary>
    private void RenderLayoutCombo()
    {
        string[] names = [.. AtmosSolverLayoutCatalog.Names];
        string[] labels = names.Select(ConfigLabels.GetLayoutLabel).ToArray();
        int index = Array.IndexOf(names, _projectLayoutDraft);
        if (ImGui.Combo(Locale.GetString("solver-layout"), ref index, labels, labels.Length) && index >= 0)
            _projectLayoutDraft = names[index];

        ImGuiExtensions.QuestionTooltip(Locale.GetString("solver-layout-description"));
    }

    private void DrawCloseProjectModal()
    {
        ImGuiExtensions.OpenPopupWhenRequested(Locale.GetString("close-simulation-project"), ref _requestOpenCloseProject);

        ImGui.SetNextWindowSize(new Vector2(430, 0), ImGuiCond.Appearing);
        using var modal = ImGuiExtensions.BeginPopupModal(Locale.GetString("close-simulation-project"), ref _closeProjectModalOpen);
        if (!modal.IsVisible)
            return;

        int branchCount = _frame.Timeline?.Branches.Count ?? 0;
        string branchWarning = branchCount > 1
            ? " " + Locale.GetString("close-project-branches-warning", ("branchCount", branchCount))
            : string.Empty;

        ImGuiExtensions.TextWrappedUnformatted(
            Locale.GetString("close-project-confirmation", ("projectName", _frame.ProjectName), ("branchWarning", branchWarning)));

        ImGui.Spacing();
        ImGui.BeginDisabled(IsBusy);
        bool close = ImGui.Button(Locale.GetString("close-project"), new Vector2(140, 0));
        ImGui.EndDisabled();
        if (close)
        {
            Send(static session =>
            {
                session.CloseProject();
                return true;
            });

            _closeProjectModalOpen = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SameLine();
        if (ImGui.Button(Locale.GetString("common-cancel"), new Vector2(120, 0)))
        {
            _closeProjectModalOpen = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SetItemDefaultFocus();
    }

    private void RequestRemoveChunk(AtmosChunkHandle chunk)
    {
        _document.ChunkPendingRemoval = chunk;
        _document.RequestRemoveChunk = true;
        _document.RemoveChunkModalOpen = true;
    }

    private void DrawRemoveChunkModal()
    {
        ImGuiExtensions.OpenPopupWhenRequested(Locale.GetString("remove-chunk-tools"), ref _document.RequestRemoveChunk);
        ImGui.SetNextWindowSize(new Vector2(440, 0), ImGuiCond.Appearing);
        using var modal = ImGuiExtensions.BeginPopupModal(Locale.GetString("remove-chunk-tools"), ref _document.RemoveChunkModalOpen);
        if (!modal.IsVisible)
            return;

        if (_simulation == null ||
            _document.ChunkPendingRemoval is not { } chunk ||
            !_liveChunkPositions.Contains(chunk.Position))
        {
            ImGuiExtensions.TextWrappedUnformatted(Locale.GetString("selected-chunk-no-longer-exists"));
            if (ImGui.Button(Locale.GetString("common-close"), new Vector2(120, 0)))
            {
                _document.RemoveChunkModalOpen = false;
                _document.ChunkPendingRemoval = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.SetItemDefaultFocus();
            return;
        }

        ImGuiExtensions.TextWrappedUnformatted(
            Locale.GetString("remove-chunk-confirmation", ("chunkPosition", FormatChunkPosition(chunk.Position))));

        ImGui.Spacing();
        ImGui.BeginDisabled(IsEditingBlocked);
        if (ImGui.Button(Locale.GetString("remove-chunk"), new Vector2(140, 0)))
        {
            RemoveProjectChunk(chunk);
            _document.ChunkPendingRemoval = null;
            _document.RemoveChunkModalOpen = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Locale.GetString("common-cancel"), new Vector2(120, 0)))
        {
            _document.ChunkPendingRemoval = null;
            _document.RemoveChunkModalOpen = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SetItemDefaultFocus();
    }

    private void RequestResetConfiguration()
    {
        _document.RequestResetConfiguration = true;
        _document.ResetConfigurationModalOpen = true;
    }

    private void DrawResetConfigurationModal()
    {
        ImGuiExtensions.OpenPopupWhenRequested(
            Locale.GetString("reset-atmosphere-settings-configuration"),
            ref _document.RequestResetConfiguration);

        ImGui.SetNextWindowSize(new Vector2(440, 0), ImGuiCond.Appearing);
        using var modal = ImGuiExtensions.BeginPopupModal(
            Locale.GetString("reset-atmosphere-settings-configuration"),
            ref _document.ResetConfigurationModalOpen);

        if (!modal.IsVisible)
            return;

        ImGuiExtensions.TextWrappedUnformatted(Locale.GetString("reset-atmosphere-settings-confirmation"));

        ImGui.Spacing();
        ImGui.BeginDisabled(_document.ConfigDraft.Value == null || IsEditingBlocked);
        if (ImGui.Button(Locale.GetString("reset"), new Vector2(120, 0)))
        {
            ResetConfigurationValues();
            _document.ResetConfigurationModalOpen = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.Button(Locale.GetString("common-cancel"), new Vector2(120, 0)))
        {
            _document.ResetConfigurationModalOpen = false;
            ImGui.CloseCurrentPopup();
        }

        ImGui.SetItemDefaultFocus();
    }

    /// <summary>
    ///     Draws the shared read-only notice while the Timeline is inspecting history.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> when the caller should disable its editing controls, which is also the case while
    ///     the host is busy.
    /// </returns>
    private bool DrawInspectionNotice()
    {
        if (_frame.Timeline is not { IsInspecting: true } timeline)
            return IsBusy;

        ImGuiExtensions.ReadOnlyNotice(Locale.GetString("read-only-inspection-notice", ("tick", timeline.Position.Tick)));

        return true;
    }

    private void SetProjectMessage(string message, bool isError)
    {
        WriteMessage(isError ? WorkbenchLogLevel.Error : WorkbenchLogLevel.Info, "Simulation", message);
    }

    private static void DrawFeedback(FeedbackMessage? feedback)
    {
        ImGuiExtensions.Feedback(feedback?.Message, feedback?.IsError == true);
    }

    /// <summary>
    ///     Draws the new chunk form for the active simulation.
    /// </summary>
    /// <param name="inspecting">Whether editing is blocked.</param>
    /// <param name="focus">Whether to scroll to the form and focus its first field.</param>
    private void RenderNewChunkForm(bool inspecting, bool focus = false)
    {
        ImGui.SeparatorText(Locale.GetString("new-chunk"));
        bool newChunkChanged = false;
        ImGui.BeginDisabled(inspecting);
        FocusFormHere(focus);
        ImGui.SetNextItemWidth(NumericInputWidth);
        newChunkChanged |= ImGui.InputInt(Locale.GetString("new-chunk-x"), ref _document.Chunk.NewX);
        ImGui.SetNextItemWidth(NumericInputWidth);
        newChunkChanged |= ImGui.InputInt(Locale.GetString("new-chunk-y"), ref _document.Chunk.NewY);
        newChunkChanged |= ImGui.InputInt(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("new-chunk-z"), NumericInputWidth, withHelp: true),
            ref _document.Chunk.NewZ);
        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("chunk-grid-position-tooltip"));

        ImGui.BeginDisabled(inspecting);
        newChunkChanged |= ImGui.InputInt(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("initial-room-id"), NumericInputWidth, withHelp: true),
            ref _document.Chunk.NewRoomId);
        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("new-chunk-classification-tooltip"));

        if (newChunkChanged)
            _document.ChunkFeedback = null;

        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("add-chunk"), new Vector2(120, 0)))
            AddProjectChunk(new Int3(_document.Chunk.NewX, _document.Chunk.NewY, _document.Chunk.NewZ), _document.Chunk.NewRoomId);

        ImGui.EndDisabled();
        DrawFeedback(_document.ChunkFeedback);
    }

    private void MoveCameraToToolChunk(Int3 position)
    {
        if (_drawData != null && _drawData.Chunks.TryGetValue(position, out var chunkData))
            MoveCameraToChunk(chunkData);
    }

    private void RenderSelectedChunkActions(bool inspecting)
    {
        if (GetSelectedChunkPosition() is not { } position || !_liveChunkPositions.Contains(position))
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("select-chunk-to-act"));
            return;
        }

        var chunk = new AtmosChunkHandle(position);
        ImGui.BeginDisabled(_drawData?.Chunks.ContainsKey(position) != true);
        if (ImGui.Button(Locale.GetString("move-camera-chunk-action")))
            MoveCameraToToolChunk(position);

        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("unsleep-chunk-action")))
            UnsleepProjectChunk(chunk);

        ImGui.EndDisabled();

        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("seal-with-walls-chunk-action")))
            SealProjectChunk(chunk);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("seal-with-walls-tooltip"));

        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("remove-chunk-action")))
            RequestRemoveChunk(chunk);

        ImGui.EndDisabled();

        ImGui.Spacing();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.InputInt(
                ImGuiExtensions.PlaceFieldLabel(Locale.GetString("classification-chunk-fill"), NumericInputWidth, withHelp: true),
                ref _document.Chunk.ToolClassification))
            _document.ChunkFeedback = null;

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("common-classification-values-description"));

        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("fill-selected-chunk")))
            FillProjectChunk(chunk, _document.Chunk.ToolClassification);

        if (DrawPushGasOutCheckboxSameLine("chunk"))
            _document.ChunkFeedback = null;

        ImGui.EndDisabled();
        RenderChunkFaceActions(chunk, inspecting);
    }

    /// <summary>
    ///     Draws the gas registry table and the add-gas form.
    /// </summary>
    /// <param name="inspecting">Whether editing is blocked.</param>
    /// <param name="focusNewGas">Whether to scroll to the add-gas form and focus its first field.</param>
    private void RenderProjectGasControls(bool inspecting, bool focusNewGas = false)
    {
        if (Gases.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("blank-gas-registry"));
        else
            RenderGasRegistryTable();

        DrawFeedback(_document.GasRegistryFeedback);

        var draft = _document.Gas;
        ImGui.SeparatorText(Locale.GetString("add-gas-definition"));
        bool formChanged = false;
        ImGui.BeginDisabled(inspecting);
        FocusFormHere(focusNewGas);
        formChanged |= ImGui.InputText(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("new-gas-name"), ImGui.CalcItemWidth()), ref draft.Name, 64);
        formChanged |= ImGui.InputText(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("new-gas-molar-cv"), NumericInputWidth),
            ref draft.MolarCvText,
            32,
            ImGuiInputTextFlags.CharsScientific);

        bool cvValid = draft.TryGetMolarCv(out float molarCv);
        ImGuiExtensions.Feedback(cvValid ? null : Locale.GetString("new-gas-molar-cv-error"), true);

        formChanged |= ImGui.InputInt(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("new-gas-liquid-id"), NumericInputWidth, withHelp: true),
            ref draft.LiquidId);
        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("new-gas-liquid-id-tooltip"));

        ImGui.BeginDisabled(inspecting);
        formChanged |= ImGui.InputFloat(
            ImGuiExtensions.PlaceFieldLabel(Locale.GetString("new-gas-molar-mass"), NumericInputWidth, withHelp: true),
            ref draft.MolarMass,
            0f,
            0f,
            "%.6f");
        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("new-gas-molar-mass-tooltip"));

        formChanged |= RenderGasComponents(NewGasId, AtmosConfigEditor.GetGasComponents(draft.NewComponents, 0), inspecting);
        if (formChanged)
            _document.NewGasFeedback = null;

        ImGui.Spacing();
        ImGui.BeginDisabled(inspecting || !cvValid);
        if (ImGui.Button(Locale.GetString("add-gas"), new Vector2(120, 0)))
        {
            AddProjectGas(
                new GasProperties
                {
                    Name = draft.Name,
                    MolarHeatCapacityAtConstantVolume = molarCv,
                    LiquidId = draft.LiquidId,
                    MolarMass = draft.MolarMass
                },
                [.. draft.NewComponents.GasRegistry.GetComponents(0)]);
        }

        ImGui.EndDisabled();
        DrawFeedback(_document.NewGasFeedback);
    }

    private void RenderGasRegistryTable()
    {
        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders |
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.SizingFixedFit;

        var registry = Gases;
        string cvHeading = Locale.GetString("gas-cv-column");
        float padding = ImGui.GetStyle().CellPadding.X * 2f;
        float preferredWidth = ImGui.CalcTextSize(cvHeading).X + ImGui.CalcTextSize("00 00000000").X +
                               ImGui.GetTextLineHeight() + 4f * padding;
        bool showCv = ImGui.GetContentRegionAvail().X >= preferredWidth;
        using (var table = ImGuiExtensions.BeginTable("GasRegistry##configuration", showCv ? 4 : 3, flags))
        {
            if (!table.IsVisible)
                return;

            ImGui.TableSetupColumn(Locale.GetString("gas-id-column"));
            ImGui.TableSetupColumn("##colour");
            ImGui.TableSetupColumn(Locale.GetString("gas-name-column"), ImGuiTableColumnFlags.WidthStretch);
            if (showCv)
                ImGui.TableSetupColumn(cvHeading);
            ImGui.TableHeadersRow();

            float swatchSize = ImGui.GetTextLineHeight();
            for (int gasId = 0; gasId < registry.Count; gasId++)
            {
                var gas = registry[gasId];
                ImGui.PushID(gasId);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                ImGuiExtensions.TextRightAligned(gasId.ToString(CultureInfo.InvariantCulture));

                // ColorForGasId also colours the viewport, Legend and makeup bar, so each gas has one colour.
                ImGui.TableSetColumnIndex(1);
                ImGuiExtensions.ColorSwatch(GetGasColor(gasId), swatchSize);

                ImGui.TableSetColumnIndex(2);
                if (ImGuiExtensions.SelectableText(gas.Name ?? string.Empty))
                    SelectTreeNode(TreeNodeId.ForGas(gasId));

                if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip))
                    ImGuiExtensions.TooltipUnformatted(FormatGasDetails(gasId, gas));

                if (showCv)
                {
                    ImGui.TableSetColumnIndex(3);
                    ImGuiExtensions.TextRightAligned(QuantityFormat.Format(gas.MolarHeatCapacityAtConstantVolume, string.Empty));
                }

                ImGui.PopID();
            }
        }
    }

    /// <summary>
    ///     Lists the gas definition and each member of each component of the gas, one item on each line.
    /// </summary>
    private string FormatGasDetails(int gasId, GasProperties gas)
    {
        var text = new StringBuilder(
            Locale.GetString(
                "gas-details",
                ("name", gas.Name ?? string.Empty),
                ("liquid-id", gas.LiquidId.ToString(CultureInfo.InvariantCulture)),
                ("molar-mass", QuantityFormat.Format(gas.MolarMass, "kg/mol", 6))));

        if (_document.ConfigDraft.Value is not { } config || gasId >= config.GasRegistry.Count)
            return text.ToString();

        foreach (var component in AtmosConfigEditor.GetGasComponents(config, gasId))
        {
            string title = ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, component.Key);
            foreach (var member in component.Members)
            {
                text.Append('\n').Append(title).Append(": ")
                    .Append(ConfigLabels.GetLabel(ConfigLabelKind.GasComponent, component.Key, member))
                    .Append(" = ").Append(FormatMemberValue(member));
            }
        }

        return text.ToString();
    }

    private static string FormatMemberValue(WorkbenchStateMember member)
    {
        return ConfigLabels.GetUnit(member) is { } unit ? $"{member.Text} {unit}" : member.Text;
    }

    /// <summary>
    ///     Draws one section for each component, with a remove button and an editor for each member. Then it draws a
    ///     combo that adds a registered component that the gas does not have.
    /// </summary>
    /// <param name="gasId">The registered gas, or <see cref="NewGasId" /> for the add-gas form.</param>
    /// <param name="components">The components that the gas has.</param>
    /// <param name="inspecting"><see langword="true" /> if editing is blocked.</param>
    /// <returns><see langword="true" /> if the method made an edit.</returns>
    private bool RenderGasComponents(int gasId, IReadOnlyList<WorkbenchComponentState> components, bool inspecting)
    {
        var draft = _document.Gas;
        bool changed = false;
        ImGui.PushID(gasId);
        foreach (var component in components)
        {
            string key = component.Key;
            string title = ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, key);
            ImGui.PushID(key);
            ImGui.SeparatorText(title);
            ImGui.BeginDisabled(inspecting);
            if (ImGui.SmallButton(Locale.GetString("gas-component-remove")))
                changed |= RemoveGasComponent(gasId, key, title);

            ImGui.EndDisabled();
            foreach (var member in component.Members)
            {
                ImGui.PushID(member.Name);
                ImGui.TextUnformatted(ConfigLabels.GetLabelWithUnit(ConfigLabelKind.GasComponent, key, member));
                if (ConfigLabels.GetTooltip(ConfigLabelKind.GasComponent, key, member) is { } tooltip)
                    ImGuiExtensions.QuestionTooltip(tooltip);

                string draftId = GasDraft.GetMemberDraftId(gasId, key, member.Name);
                bool rejected = draft.FieldErrors.ContainsKey(draftId);
                ImGui.SetNextItemWidth(-1f);
                if (RenderStateMemberEditor(
                        member,
                        draft.TextDrafts,
                        draftId,
                        inspecting,
                        rejected,
                        out string? value,
                        out bool reverted))
                    changed |= SetGasComponentMember(gasId, key, member, draftId, value);
                else if (reverted)
                    draft.FieldErrors.Remove(draftId);

                ImGuiExtensions.Feedback(draft.FieldErrors.GetValueOrDefault(draftId), true);
                ImGui.PopID();
            }

            ImGui.PopID();
        }

        if (components.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("gas-components-none"));

        string[] missing = AtmosConfigEditor.GetGasComponentKeys().Where(key => components.All(component => component.Key != key))
            .ToArray();

        if (missing.Length > 0)
        {
            string pickId = gasId.ToString(CultureInfo.InvariantCulture);
            string pick = draft.ComponentPicks.TryGetValue(pickId, out string? picked) && missing.Contains(picked)
                ? picked
                : missing[0];

            string addLabel = Locale.GetString("gas-component-add");
            var style = ImGui.GetStyle();
            ImGui.BeginDisabled(inspecting);
            ImGui.SetNextItemWidth(-(ImGui.CalcTextSize(addLabel).X + style.FramePadding.X * 2f + style.ItemSpacing.X));
            if (ImGui.BeginCombo("##add-component", ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, pick)))
            {
                foreach (string key in missing)
                {
                    if (ImGui.Selectable(ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, key) + "##" + key, key == pick))
                        draft.ComponentPicks[pickId] = pick = key;

                    ImGuiExtensions.ItemTooltip(key);
                }

                ImGui.EndCombo();
            }

            ImGui.SameLine();
            if (ImGui.Button(addLabel))
                changed |= AddGasComponent(gasId, pick);

            ImGui.EndDisabled();
        }

        ImGui.PopID();
        return changed;
    }

    /// <summary>
    ///     Draws the inject-by-coordinates form. It injects into the selected chunk node.
    /// </summary>
    private void RenderProjectInjectionControls(bool inspecting)
    {
        var injectionChunk = GetSelectedChunkPosition() is { } chosen && _liveChunkPositions.Contains(chosen)
            ? chosen
            : (Int3?)null;

        bool inputChanged = false;
        ImGui.BeginDisabled(inspecting);
        if (_selectedCell.HasValue &&
            _drawData != null &&
            _drawData.Chunks.TryGetValue(_selectedCell.Value.Chunk.Position, out var selectedChunk) &&
            selectedChunk.Identity == _selectedCell.Value.Chunk)
        {
            if (ImGui.Button(Locale.GetString("use-selected-cell")))
            {
                var coordinates = selectedChunk.GetCoordinates(_selectedCell.Value.LocalIndex);
                SelectChunk(selectedChunk.ChunkPosition);
                injectionChunk = selectedChunk.ChunkPosition;
                _document.Chunk.InjectionX = coordinates.X;
                _document.Chunk.InjectionY = coordinates.Y;
                _document.Chunk.InjectionZ = coordinates.Z;
                inputChanged = true;
            }
        }

        ImGui.SetNextItemWidth(NumericInputWidth);
        inputChanged |= ImGui.InputInt(Locale.GetString("injection-voxel-x"), ref _document.Chunk.InjectionX);
        ImGui.SetNextItemWidth(NumericInputWidth);
        inputChanged |= ImGui.InputInt(Locale.GetString("injection-voxel-y"), ref _document.Chunk.InjectionY);
        ImGui.SetNextItemWidth(NumericInputWidth);
        inputChanged |= ImGui.InputInt(Locale.GetString("injection-voxel-z"), ref _document.Chunk.InjectionZ);
        ImGui.EndDisabled();

        if (ImGui.Button(Locale.GetString("move-camera-to-voxel"), new Vector2(180, 0)) &&
            injectionChunk.HasValue &&
            _drawData != null &&
            _drawData.Chunks.TryGetValue(injectionChunk.Value, out var cameraChunk))
        {
            MoveCameraToVoxel(cameraChunk, _document.Chunk.InjectionX, _document.Chunk.InjectionY, _document.Chunk.InjectionZ);
        }

        bool canInject = Gases.Count > 0;
        if (canInject)
        {
            _injectionGasId = Math.Clamp(_injectionGasId, 0, Gases.Count - 1);
            ImGui.BeginDisabled(inspecting);
            if (ImGui.BeginCombo(Locale.GetString("injection-gas"), FormatGas(_injectionGasId)))
            {
                for (int gasId = 0; gasId < Gases.Count; gasId++)
                {
                    bool selected = gasId == _injectionGasId;
                    if (ImGui.Selectable(FormatGas(gasId), selected))
                    {
                        _injectionGasId = gasId;
                        inputChanged = true;
                    }

                    if (selected)
                        ImGui.SetItemDefaultFocus();
                }

                ImGui.EndCombo();
            }

            ImGui.EndDisabled();
        }
        else
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("no-gas-registered"));
        }

        ImGui.BeginDisabled(inspecting);
        ImGui.SetNextItemWidth(NumericInputWidth);
        inputChanged |= ImGui.InputFloat(Locale.GetString("injection-amount"), ref _injectionMoles);
        ImGui.SetNextItemWidth(NumericInputWidth);
        inputChanged |= ImGui.InputFloat(Locale.GetString("injection-temperature"), ref _injectionTemperature);

        ImGui.BeginDisabled(!canInject || !injectionChunk.HasValue);
        if (ImGui.Button(Locale.GetString("inject-gas"), new Vector2(120, 0)) &&
            injectionChunk.HasValue)
        {
            InjectProjectGas(
                new AtmosChunkHandle(injectionChunk.Value),
                _document.Chunk.InjectionX,
                _document.Chunk.InjectionY,
                _document.Chunk.InjectionZ,
                _injectionGasId,
                _injectionMoles,
                _injectionTemperature);
        }

        ImGui.EndDisabled();
        ImGui.EndDisabled();

        if (inputChanged)
            _document.InjectionFeedback = null;

        DrawFeedback(_document.InjectionFeedback);
    }

    private void ClearConfigurationDrafts()
    {
        _document.ConfigTextDrafts.Clear();
        _document.ConfigFieldErrors.Clear();
    }
}
