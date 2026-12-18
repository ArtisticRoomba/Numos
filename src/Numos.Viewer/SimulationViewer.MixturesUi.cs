using System.Globalization;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    /// <summary>
    ///     Draws the mixture table and the new-mixture form.
    /// </summary>
    /// <param name="inspecting">Whether editing is blocked.</param>
    /// <param name="focusNew">Whether to scroll to the new-mixture form and focus its first field.</param>
    private void DrawMixturesProperties(bool inspecting, bool focusNew)
    {
        if (ImGui.Button(Locale.GetString("mixture-show-chunks")))
            OpenMixtureViewport(false);

        if (_frame.Mixtures.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("mixtures-none"));
        else
            DrawMixtureTable();

        if (_document.MixtureFeedbackId == null)
            DrawFeedback(_document.MixtureFeedback);

        var draft = _document.Mixture;
        ImGui.SeparatorText(Locale.GetString("mixtures-new"));
        bool changed = false;
        ImGui.BeginDisabled(inspecting);
        MixtureFieldLabel("mixture-volume-field");
        FocusFormHere(focusNew);
        changed |= ImGui.InputFloat("##mixture-volume-field-new", ref draft.NewVolume, 0f, 0f, "%g");
        MixtureFieldLabel("temperature-k-label");
        changed |= ImGui.InputFloat(
            "##temperature-k-label-new-mixture",
            ref draft.NewTemperature,
            0f,
            0f,
            "%.2f");

        ImGui.EndDisabled();
        if (changed)
            _document.NewMixtureFeedback = null;

        DrawNewMixtureReaction();
        string? error = draft.ValidateNew();
        ImGui.BeginDisabled(inspecting || error != null);
        if (ImGui.Button(Locale.GetString("mixtures-create")))
            CreateProjectMixture(draft.NewVolume, draft.NewTemperature);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("mixtures-create-tooltip"));
        DrawValidation(error);
        DrawFeedback(_document.NewMixtureFeedback);
    }

    /// <summary>
    ///     Lists the mixtures with one row each. Clicking a row selects its node.
    /// </summary>
    private void DrawMixtureTable()
    {
        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders |
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.SizingFixedFit;

        bool wide = ImGui.GetContentRegionAvail().X >= 38f * ImGui.GetFontSize();
        GasMixtureId? clicked = null;
        using (var table = ImGuiExtensions.BeginTable("mixture-table", wide ? 5 : 2, flags))
        {
            if (!table.IsVisible)
                return;

            ImGui.TableSetupColumn(Locale.GetString("mixtures-column-mixture"), ImGuiTableColumnFlags.WidthStretch);
            if (wide)
            {
                ImGui.TableSetupColumn(Locale.GetString("mixtures-column-volume"));
                ImGui.TableSetupColumn(Locale.GetString("temperature"));
                ImGui.TableSetupColumn(Locale.GetString("pressure"));
            }

            ImGui.TableSetupColumn(Locale.GetString("total-amount"));
            ImGui.TableHeadersRow();

            foreach (var mixture in _frame.Mixtures)
            {
                ImGui.PushID(TreeNodeId.ForMixture(mixture.Id).Key);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                if (ImGui.Selectable(FormatMixtureName(mixture.Id), false, ImGuiSelectableFlags.SpanAllColumns))
                    clicked = mixture.Id;

                if (wide)
                {
                    ImGui.TableSetColumnIndex(1);
                    ImGuiExtensions.TextRightAligned(QuantityFormat.Format(mixture.Volume, "m³", 3));
                    ImGui.TableSetColumnIndex(2);
                    ImGuiExtensions.TextRightAligned(QuantityFormat.Temperature(mixture.Temperature));
                    ImGui.TableSetColumnIndex(3);
                    ImGuiExtensions.TextRightAligned(QuantityFormat.Pressure(mixture.Pressure));
                }

                ImGui.TableSetColumnIndex(wide ? 4 : 1);
                ImGuiExtensions.TextRightAligned(QuantityFormat.Amount(mixture.TotalMoles));
                ImGui.PopID();
            }
        }

        if (clicked is { } id)
            SelectTreeNode(TreeNodeId.ForMixture(id));
    }

    private void DrawMixtureProperties(TreeNode node, bool inspecting)
    {
        if (FindMixture(node.Mixture) is not { } mixture)
            return;

        var draft = _document.Mixture;
        if (draft.Load(mixture) && _document.MixtureFeedbackId != mixture.Id)
            _document.MixtureFeedback = null;

        if (ImGui.Button(Locale.GetString("mixture-inspect")))
            OpenMixtureViewport(true);

        DrawFeedback(_document.MixtureFeedback);

        DrawMixtureFillGroup(mixture.Id, draft, inspecting);
        DrawMixtureIgniteGroup(mixture.Id, draft, inspecting);

        if (ImGui.CollapsingHeader(Locale.GetString("mixture-edit-group")))
            DrawMixtureEditGroup(mixture.Id, draft, inspecting, mixture.TotalMoles > 0f);

        ImGui.Separator();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("mixture-release") + "..."))
            RequestReleaseMixture(mixture.Id);

        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws the volume and temperature fields with their Set buttons, then the gas fields with Add Gas, Set
    ///     Amount, and Clear Gas.
    /// </summary>
    private void DrawMixtureEditGroup(GasMixtureId id, MixtureDraft draft, bool inspecting, bool containsGas)
    {
        ImGui.BeginDisabled(inspecting);
        MixtureFieldLabel("mixture-volume-field");
        ImGui.InputFloat("##mixture-volume-field-edit", ref draft.Volume, 0f, 0f, "%g");
        ImGui.SameLine();
        string? volumeError = draft.ValidateEditVolume();
        ImGui.BeginDisabled(volumeError != null || !draft.VolumeChanged);
        if (ImGui.Button(Locale.GetString("mixture-set") + "##volume"))
            SetProjectMixtureVolume(id, draft.Volume);

        ImGui.EndDisabled();

        MixtureFieldLabel("temperature-k-label");
        ImGui.InputFloat("##temperature-k-label-edit", ref draft.Temperature, 0f, 0f, "%.2f");
        ImGui.SameLine();
        string? temperatureError = draft.ValidateEditTemperature();
        ImGui.BeginDisabled(temperatureError != null || !draft.TemperatureChanged);
        if (ImGui.Button(Locale.GetString("mixture-set") + "##temperature"))
            SetProjectMixtureTemperature(id, draft.Temperature);

        ImGui.EndDisabled();
        ImGui.BeginDisabled(!draft.IsEditDirty);
        if (ImGui.Button(Locale.GetString("mixture-revert")))
            draft.Revert();

        ImGui.EndDisabled();
        ImGui.EndDisabled();
        DrawValidation(volumeError ?? temperatureError);

        ImGui.Spacing();
        if (Gases.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("no-gas-registered"));
            return;
        }

        draft.GasId = Math.Clamp(draft.GasId, 0, Gases.Count - 1);
        ImGui.BeginDisabled(inspecting);
        DrawMixtureGasCombo(draft);
        MixtureFieldLabel("mixture-amount-field");
        ImGui.InputFloat("##mixture-amount-field-edit", ref draft.GasMoles, 0f, 0f, "%g");
        MixtureFieldLabel("temperature-k-label");
        ImGui.InputFloat("##temperature-k-label-gas", ref draft.GasTemperature, 0f, 0f, "%.2f");
        ImGui.EndDisabled();

        string? addError = draft.ValidateAddGas(Gases.Count);
        string? setError = draft.ValidateSetGas(Gases.Count);
        ImGui.BeginDisabled(inspecting);
        ImGui.BeginDisabled(addError != null);
        if (ImGui.Button(Locale.GetString("mixture-add-gas")))
            AddProjectMixtureGas(id, draft.GasId, draft.GasMoles, draft.GasTemperature);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("mixture-add-gas-tooltip"));
        ImGui.BeginDisabled(setError != null);
        if (ImGui.Button(Locale.GetString("mixture-set-amount")))
            SetProjectMixtureGas(id, draft.GasId, draft.GasMoles);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("mixture-set-amount-tooltip"));
        ImGui.BeginDisabled(!containsGas);
        if (ImGui.Button(Locale.GetString("common-clear-gas") + "..."))
            RequestClearMixture(id);

        ImGui.EndDisabled();
        ImGui.EndDisabled();

        // Every input that fails Set Amount also fails Add Gas. Zero fails only Add Gas, so its message comes second.
        DrawValidation(setError ?? addError);
    }

    private static void MixtureFieldLabel(string key, bool stretch = false)
    {
        float width = ImGui.GetContentRegionAvail().X;
        float start = ImGui.GetCursorPosX();
        string label = Locale.GetString(key);
        float column = MathF.Min(width * 0.46f, ImGui.GetFontSize() * 9f);
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(label);
        if (ImGui.CalcTextSize(label).X + ImGui.GetStyle().ItemInnerSpacing.X <= column)
            ImGui.SameLine(start + column);

        ImGui.SetNextItemWidth(stretch ? -1f : MathF.Min(width * 0.32f, NumericInputWidth));
    }

    private void DrawMixtureGasCombo(MixtureDraft draft)
    {
        MixtureFieldLabel("common-gas", true);
        if (!ImGui.BeginCombo("##mixture-gas", FormatGas(draft.GasId)))
            return;

        for (int gasId = 0; gasId < Gases.Count; gasId++)
        {
            bool selected = gasId == draft.GasId;
            if (ImGui.Selectable(FormatGas(gasId), selected))
                draft.GasId = gasId;

            if (selected)
                ImGui.SetItemDefaultFocus();
        }

        ImGui.EndCombo();
    }

    private void DrawMixtureFillGroup(GasMixtureId id, MixtureDraft draft, bool inspecting)
    {
        ImGui.SeparatorText(Locale.GetString("mixture-fill-group"));
        var reactions = _frame.Reactions;
        if (reactions.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("mixture-no-reactions"));
            return;
        }

        draft.FillReactionId = Math.Clamp(draft.FillReactionId, 0, reactions.Count - 1);
        ImGui.BeginDisabled(inspecting);
        MixtureFieldLabel("mixture-reaction-field", true);
        if (ImGui.BeginCombo("##fill-reaction", FormatReactionId(draft.FillReactionId)))
        {
            for (int reactionId = 0; reactionId < reactions.Count; reactionId++)
            {
                bool selected = reactionId == draft.FillReactionId;
                string label = FormatReactionChoice(
                    reactionId,
                    ReactionDefinitions.FormatEquation(reactions[reactionId], Gases));

                if (ImGui.Selectable(label, selected))
                    draft.FillReactionId = reactionId;

                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGui.EndDisabled();
        var reaction = reactions[draft.FillReactionId];
        DrawReactionEquation(reaction);
        ImGui.BeginDisabled(inspecting);
        MixtureFieldLabel("mixture-extent-field");
        ImGui.InputFloat("##mixture-extent-field-edit", ref draft.FillExtent, 0f, 0f, "%g");
        ImGui.EndDisabled();

        string? error = draft.ValidateFill(reactions.Count);
        if (error == null)
        {
            TextMuted(Locale.GetString("mixture-target-amounts"));
            using var preview = ImGuiExtensions.BeginWrappedDefinitionTable("fill-preview");
            if (preview.IsVisible)
            {
                foreach (var input in reaction.Inputs)
                {
                    ImGuiExtensions.DefinitionRow(
                        FormatGas(input.GasId),
                        QuantityFormat.Amount(input.Value * draft.FillExtent));
                }
            }
        }

        ImGui.BeginDisabled(inspecting || error != null);
        if (ImGui.Button(Locale.GetString("mixture-fill")))
            FillProjectMixture(id, draft.FillReactionId, draft.FillExtent, ReactionDefinitions.FormatEquation(reaction, Gases));

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("mixture-extent-tooltip"));
        DrawValidation(error);
    }

    /// <summary>
    ///     Draws the ignition fields and the Ignite button.
    /// </summary>
    private void DrawMixtureIgniteGroup(GasMixtureId id, MixtureDraft draft, bool inspecting)
    {
        ImGui.SeparatorText(Locale.GetString("mixture-ignite-group"));
        ImGui.BeginDisabled(inspecting);
        MixtureFieldLabel("temperature-k-label");
        ImGui.InputFloat(
            "##temperature-k-label-ignite",
            ref draft.IgnitionTemperature,
            0f,
            0f,
            "%.2f");

        MixtureFieldLabel("ignition-volume");
        ImGui.InputFloat("##ignition-volume-ignite", ref draft.IgnitionVolume, 0f, 0f, "%g");
        ImGui.EndDisabled();

        string? error = draft.ValidateIgnition();
        ImGui.BeginDisabled(inspecting || error != null);
        if (ImGui.Button(Locale.GetString("mixture-ignite")))
            IgniteProjectMixture(id, draft.IgnitionTemperature, draft.IgnitionVolume);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("mixture-ignite-tooltip"));
        if (_frame.HasProject && MixtureIgnitionWarning(_frame.SolverSteps) is { } warning)
            ImGuiExtensions.TextWrappedUnformatted(Locale.GetString(warning));
        DrawValidation(error);
    }

    internal static string? MixtureIgnitionWarning(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        foreach (var step in steps)
        {
            if (step.Name == NumosToolDefaults.ReactionStageName)
                return step.IsEnabled ? null : "mixture-reactions-disabled";
        }

        return "mixture-reactions-missing";
    }

    private WorkbenchMixtureFrame? FindMixture(GasMixtureId? id)
    {
        if (id is not { } value)
            return null;

        foreach (var mixture in _frame.Mixtures)
        {
            if (mixture.Id == value)
                return mixture;
        }

        return null;
    }

    /// <summary>
    ///     The name the tree gives a mixture. The number is the pool slot plus one.
    /// </summary>
    private static string FormatMixtureName(GasMixtureId id)
    {
        return Locale.GetString("tree-mixture", ("number", id.Slot + 1));
    }

    private static string FormatReactionChoice(int reactionId, string equation)
    {
        return string.Create(CultureInfo.InvariantCulture, $"#{reactionId}: {equation}");
    }

    /// <summary>
    ///     Shows the message of a validator's locale key beside the form, or nothing for valid input.
    /// </summary>
    private static void DrawValidation(string? key)
    {
        if (key != null)
            ImGuiExtensions.Feedback(Locale.GetString(key), true);
    }
}
