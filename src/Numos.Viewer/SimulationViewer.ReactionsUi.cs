using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private static readonly ReactionKind[] ReactionKindChoices = [ReactionKind.Standard, ReactionKind.Linear];

    private void DrawReactionsProperties(bool inspecting, bool focusNew)
    {
        if (_frame.Reactions.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("reactions-none"));
        else
            DrawReactionTable();

        DrawFeedback(_document.ReactionFeedback);

        var draft = _document.NewReaction;
        if (focusNew)
            ImGui.SetNextItemOpen(true);

        var flags = _frame.Reactions.Count == 0 ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None;
        if (!ImGui.CollapsingHeader(Locale.GetString("reactions-new"), flags))
            return;

        if (DrawReactionEditor(draft, inspecting, focusNew))
            _document.NewReactionFeedback = null;

        ImGui.Spacing();
        string? error = draft.Validate(Gases.Count);
        ImGui.BeginDisabled(inspecting || error != null || _document.ReactionApplyPending);
        if (ImGui.Button(Locale.GetString("reactions-add")))
            AddProjectReaction(draft.ToDefinition());

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("reactions-add-tooltip"));
        SameLineIfReactionActionFits("reactions-reset-form");
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("reactions-reset-form")))
        {
            draft.Reset();
            _document.NewReactionFeedback = null;
        }

        ImGui.EndDisabled();
        DrawValidation(error);
        DrawFeedback(_document.NewReactionFeedback);
    }

    private void DrawReactionTable()
    {
        if (ImGui.GetContentRegionAvail().X >= 44 * ImGui.GetFontSize())
        {
            DrawWideReactionTable();
            return;
        }

        var reactions = _frame.Reactions;
        for (int reactionId = 0; reactionId < reactions.Count; reactionId++)
        {
            var reaction = reactions[reactionId];
            ImGui.PushID(reactionId);
            if (DrawReactionEquation(reaction, $"{FormatReactionId(reactionId)}  {FormatReactionKind(reaction.Kind)}"))
                SelectTreeNode(TreeNodeId.ForReaction(reactionId));

            ImGui.Separator();
            ImGui.PopID();
        }
    }

    private void DrawWideReactionTable()
    {
        const ImGuiTableFlags flags =
            ImGuiTableFlags.Borders |
            ImGuiTableFlags.RowBg |
            ImGuiTableFlags.SizingFixedFit;

        var reactions = _frame.Reactions;
        int? clicked = null;
        using (var table = ImGuiExtensions.BeginTable("reaction-table", 5, flags))
        {
            if (!table.IsVisible)
                return;

            ImGui.TableSetupColumn(Locale.GetString("reactions-column-id"));
            ImGui.TableSetupColumn(Locale.GetString("reactions-column-kind"));
            ImGui.TableSetupColumn(Locale.GetString("reactions-column-equation"), ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn(Locale.GetString("reactions-column-energy"));
            ImGui.TableSetupColumn(Locale.GetString("reactions-column-ignition"));
            ImGui.TableHeadersRow();

            for (int reactionId = 0; reactionId < reactions.Count; reactionId++)
            {
                var reaction = reactions[reactionId];
                ImGui.PushID(reactionId);
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                if (ImGui.Selectable(FormatReactionId(reactionId), false, ImGuiSelectableFlags.SpanAllColumns))
                    clicked = reactionId;

                ImGui.TableSetColumnIndex(1);
                ImGui.TextUnformatted(FormatReactionKind(reaction.Kind));
                ImGui.TableSetColumnIndex(2);
                DrawReactionEquation(reaction);
                ImGui.TableSetColumnIndex(3);
                ImGuiExtensions.TextRightAligned(QuantityFormat.Format(reaction.EnergyBalance, string.Empty));
                ImGui.TableSetColumnIndex(4);
                ImGui.TextUnformatted(FormatYesNo(reaction.RequiresIgnition));
                ImGui.PopID();
            }
        }

        if (clicked is { } id)
            SelectTreeNode(TreeNodeId.ForReaction(id));
    }

    private void DrawReactionProperties(TreeNode node, bool inspecting)
    {
        var reactions = _frame.Reactions;
        if (node.ReactionId is not { } reactionId || reactionId < 0 || reactionId >= reactions.Count)
            return;

        var definition = reactions[reactionId];
        if (_document.SelectReaction(reactionId, definition))
            _document.ReactionFeedback = null;

        var draft = _document.Reaction;
        inspecting |= _document.ReactionApplyPending;
        DrawReactionEquation(definition);
        using (var table = ImGuiExtensions.BeginWrappedDefinitionTable("reaction-summary"))
        {
            if (table.IsVisible)
            {
                ImGuiExtensions.DefinitionRow(Locale.GetString("reactions-column-kind"), FormatReactionKind(definition.Kind));
                ImGuiExtensions.DefinitionRow(
                    Locale.GetString("reactions-column-energy"),
                    QuantityFormat.Format(definition.EnergyBalance, string.Empty));
                ImGuiExtensions.DefinitionRow(Locale.GetString("reactions-column-ignition"), FormatYesNo(definition.RequiresIgnition));
            }
        }

        DrawReactionTestMenu(reactionId, inspecting);
        if (!ImGui.CollapsingHeader(Locale.GetString("reaction-edit")))
        {
            DrawFeedback(_document.ReactionFeedback);
            DrawRemoveReactionButton(reactionId, inspecting);
            return;
        }

        if (DrawReactionEditor(draft, inspecting, false))
            _document.ReactionFeedback = null;

        DrawFeedback(_document.ReactionFeedback);

        ImGui.Spacing();
        string? error = draft.Validate(Gases.Count);
        bool dirty = draft.IsDirty;
        ImGui.BeginDisabled(inspecting || error != null || !dirty);
        if (ImGui.Button(Locale.GetString("reaction-apply")))
            SetProjectReaction(reactionId, draft.ToDefinition());

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("reaction-apply-tooltip"));
        SameLineIfReactionActionFits("reaction-revert");
        ImGui.BeginDisabled(inspecting || !dirty);
        if (ImGui.Button(Locale.GetString("reaction-revert")))
        {
            draft.Reset();
            _document.ReactionFeedback = null;
        }

        ImGui.EndDisabled();

        DrawValidation(error);

        DrawRemoveReactionButton(reactionId, inspecting);
    }

    private void DrawRemoveReactionButton(int reactionId, bool inspecting)
    {
        ImGui.Separator();
        ImGui.BeginDisabled(inspecting);
        if (ImGui.Button(Locale.GetString("reaction-remove") + "..."))
            RequestRemoveReaction(reactionId);

        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws the fields of a reaction draft: kind, inputs, outputs, energy, ignition, and the rate of the kind.
    /// </summary>
    /// <param name="draft">The draft the fields edit.</param>
    /// <param name="inspecting">Whether editing is blocked.</param>
    /// <param name="focusFirst">Whether to scroll to the kind field and focus it.</param>
    /// <returns><see langword="true" /> when the user changed a field.</returns>
    private bool DrawReactionEditor(ReactionDraft draft, bool inspecting, bool focusFirst)
    {
        bool changed = false;
        ImGui.BeginDisabled(inspecting);
        ImGui.TextUnformatted(Locale.GetString("reaction-kind-field"));
        ImGuiExtensions.QuestionTooltip(Locale.GetString("reaction-kind-tooltip"));
        ImGui.SetNextItemWidth(-1f);
        FocusFormHere(focusFirst);
        changed |= DrawReactionKindCombo(draft);
        ImGui.EndDisabled();

        changed |= DrawReactionGasRows(
            draft.Inputs,
            "reaction-inputs",
            "reaction-column-coefficient",
            "reaction-add-input",
            inspecting);

        changed |= DrawReactionGasRows(
            draft.Outputs,
            "reaction-outputs",
            "reaction-column-coefficient",
            "reaction-add-output",
            inspecting);

        ImGui.Spacing();
        ImGui.BeginDisabled(inspecting);
        changed |= DrawReactionNumber("reaction-energy-field", ref draft.EnergyBalance, "%g", "reaction-energy-tooltip");
        ImGui.EndDisabled();

        ImGui.BeginDisabled(inspecting);
        changed |= ImGui.Checkbox(Locale.GetString("reaction-requires-ignition"), ref draft.RequiresIgnition);
        ImGui.EndDisabled();

        if (!ImGui.CollapsingHeader(Locale.GetString("reaction-rate-group")))
            return changed;

        changed |= draft.Kind == ReactionKind.Linear
            ? DrawLinearReactionRate(draft, inspecting)
            : DrawStandardReactionRate(draft, inspecting);

        return changed;
    }

    private static void SameLineIfReactionActionFits(string key)
    {
        var style = ImGui.GetStyle();
        float width = ImGui.CalcTextSize(Locale.GetString(key)).X + 2 * style.FramePadding.X + style.ItemSpacing.X;

        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (ImGui.GetItemRectMax().X + width <= right)
            ImGui.SameLine();
    }

    private static bool DrawReactionNumber(string key, ref float value, string format, string? help = null)
    {
        ImGuiExtensions.TextWrappedUnformatted(Locale.GetString(key));
        if (help != null)
            ImGuiExtensions.QuestionTooltip(Locale.GetString(help));

        ImGui.SetNextItemWidth(-1f);
        return ImGui.InputFloat($"##{key}", ref value, 0f, 0f, format);
    }

    private static bool DrawReactionKindCombo(ReactionDraft draft)
    {
        if (!ImGui.BeginCombo("##kind", FormatReactionKind(draft.Kind)))
            return false;

        bool changed = false;
        foreach (var kind in ReactionKindChoices)
        {
            bool selected = kind == draft.Kind;
            if (ImGui.Selectable(FormatReactionKind(kind), selected) && !selected)
            {
                draft.Kind = kind;
                changed = true;
            }

            if (selected)
                ImGui.SetItemDefaultFocus();
        }

        ImGui.EndCombo();
        return changed;
    }

    private bool DrawReactionGasRows(
        List<ReactionGasRow> rows,
        string titleKey,
        string valueKey,
        string addKey,
        bool inspecting)
    {
        ImGui.SeparatorText(Locale.GetString(titleKey));
        ImGui.PushID(titleKey);
        bool changed = false;
        int remove = -1;
        ImGui.BeginDisabled(inspecting);
        if (rows.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("none"));

        float width = ImGui.GetContentRegionAvail().X;
        float spacing = ImGui.GetStyle().ItemSpacing.X;
        float button = ImGui.GetFrameHeight();
        string valueLabel = Locale.GetString(valueKey);
        float valueWidth = Math.Max(ImGui.CalcTextSize(valueLabel).X, ImGui.GetFontSize() * 5f);
        float gasWidth = width - valueWidth - button - 2 * spacing;
        bool inline = gasWidth >= ImGui.GetFontSize() * 8f;
        if (rows.Count > 0 && inline)
        {
            float start = ImGui.GetCursorPosX();
            TextMuted(Locale.GetString("reaction-column-gas"));
            ImGui.SameLine(start + gasWidth + spacing);
            TextMuted(valueLabel);
        }

        for (int index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            ImGui.PushID(index);
            if (!inline)
                TextMuted(Locale.GetString("reaction-column-gas"));

            changed |= DrawReactionGasCombo(ref row.GasId, inline ? gasWidth : width);
            if (inline)
                ImGui.SameLine();
            else
                TextMuted(valueLabel);

            ImGui.SetNextItemWidth(inline ? valueWidth : Math.Max(1f, width - button - spacing));
            changed |= ImGui.InputFloat("##value", ref row.Value, 0f, 0f, "%g");
            ImGui.SameLine();
            if (ToolbarIconButton(Icons.X, "remove", Locale.GetString("remove"), button))
                remove = index;

            ImGui.PopID();
        }

        if (remove >= 0)
        {
            rows.RemoveAt(remove);
            changed = true;
        }

        ImGui.BeginDisabled(Gases.Count == 0);
        if (ImGui.Button(Locale.GetString(addKey)))
        {
            ReactionDraft.AddGasRow(rows, Gases.Count);
            changed = true;
        }

        ImGui.EndDisabled();
        ImGui.EndDisabled();
        ImGui.PopID();
        return changed;
    }

    /// <summary>
    ///     Draws a gas picker without a label. The picker shows the number for an unregistered nonnegative ID and
    ///     None for a negative ID.
    /// </summary>
    /// <param name="gasId">The row's gas id.</param>
    /// <param name="width">The item width. -1 fills the table cell.</param>
    private bool DrawReactionGasCombo(ref int gasId, float width = -1f)
    {
        if ((uint)gasId < (uint)Gases.Count)
        {
            var pos = ImGui.GetCursorScreenPos();
            var size = new Vector2(4f, ImGui.GetFrameHeight());
            ImGui.GetWindowDrawList().AddRectFilled(pos, pos + size, ImGui.GetColorU32(GetGasColor(gasId)));
            ImGui.Dummy(size);
            ImGui.SameLine(0f, 0f);
            if (width > 0)
                width = Math.Max(1f, width - size.X);
        }

        ImGui.SetNextItemWidth(width);
        if (!ImGui.BeginCombo("##gas", FormatGas(gasId)))
            return false;

        bool changed = false;
        for (int candidate = 0; candidate < Gases.Count; candidate++)
        {
            ImGuiExtensions.ColorSwatch(GetGasColor(candidate), ImGui.GetTextLineHeight());
            ImGui.SameLine();
            bool selected = candidate == gasId;
            if (ImGui.Selectable(FormatGas(candidate), selected) && !selected)
            {
                gasId = candidate;
                changed = true;
            }

            if (selected)
                ImGui.SetItemDefaultFocus();
        }

        ImGui.EndCombo();
        return changed;
    }

    private bool DrawStandardReactionRate(ReactionDraft draft, bool inspecting)
    {
        bool changed = false;
        ImGui.BeginDisabled(inspecting);
        changed |= DrawReactionNumber("reaction-arrhenius-field", ref draft.ArrheniusFactor, "%g", "reaction-arrhenius-tooltip");
        ImGui.EndDisabled();

        ImGui.BeginDisabled(inspecting);
        changed |= DrawReactionNumber("reaction-activation-field", ref draft.ActivationEnergy, "%g");
        ImGui.EndDisabled();

        changed |= DrawReactionGasRows(
            draft.Exponents,
            "reaction-exponents",
            "reaction-column-exponent",
            "reaction-add-exponent",
            inspecting);
        ImGuiExtensions.QuestionTooltip(Locale.GetString("reaction-exponents-tooltip"));

        return changed;
    }

    private bool DrawLinearReactionRate(ReactionDraft draft, bool inspecting)
    {
        bool changed = false;
        ImGui.BeginDisabled(inspecting);
        changed |= DrawReactionNumber("reaction-low-temperature", ref draft.LowTemperature, "%.2f", "reaction-linear-tooltip");
        ImGui.EndDisabled();

        ImGui.BeginDisabled(inspecting);
        changed |= DrawReactionNumber("reaction-low-speed", ref draft.LowSpeed, "%g");
        changed |= ImGui.Checkbox(Locale.GetString("reaction-low-strict"), ref draft.LowStrict);
        changed |= DrawReactionNumber("reaction-high-temperature", ref draft.HighTemperature, "%.2f");
        changed |= DrawReactionNumber("reaction-high-speed", ref draft.HighSpeed, "%g");
        changed |= ImGui.Checkbox(Locale.GetString("reaction-high-strict"), ref draft.HighStrict);
        ImGui.EndDisabled();

        ImGui.SeparatorText(Locale.GetString("reaction-speed-factors"));
        ImGui.BeginDisabled(inspecting);
        if (draft.SpeedFactors.Count == 0)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("none"));

        int remove = -1;
        for (int index = 0; index < draft.SpeedFactors.Count; index++)
        {
            ImGui.PushID(index);
            if (index > 0)
                ImGui.Spacing();

            changed |= DrawSpeedFactor(draft.SpeedFactors[index], out bool removed);
            if (removed)
                remove = index;

            ImGui.PopID();
        }

        if (remove >= 0)
        {
            draft.SpeedFactors.RemoveAt(remove);
            changed = true;
        }

        ImGui.BeginDisabled(Gases.Count == 0);
        if (ImGui.Button(Locale.GetString("reaction-add-speed-factor")))
        {
            draft.AddSpeedFactor();
            changed = true;
        }

        ImGui.EndDisabled();
        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("reaction-speed-factors-tooltip"));
        return changed;
    }

    private bool DrawSpeedFactor(ReactionSpeedFactorRow factor, out bool removed)
    {
        ImGui.Separator();
        ImGui.TextUnformatted(Locale.GetString("reaction-column-gas"));
        bool changed = DrawReactionGasCombo(ref factor.GasId);
        removed = ImGui.SmallButton(Locale.GetString("remove"));
        changed |= DrawSpeedFactorPoint(
            "low",
            "reaction-row-low",
            ref factor.LowBound,
            ref factor.LowFactor,
            ref factor.LowStrict);

        changed |= DrawSpeedFactorPoint(
            "high",
            "reaction-row-high",
            ref factor.HighBound,
            ref factor.HighFactor,
            ref factor.HighStrict);

        return changed;
    }

    private static bool DrawSpeedFactorPoint(
        string id,
        string labelKey,
        ref float concentration,
        ref float factor,
        ref bool strict)
    {
        bool changed = false;
        ImGui.PushID(id);
        ImGui.SeparatorText(Locale.GetString(labelKey));
        changed |= DrawReactionNumber("reaction-column-concentration", ref concentration, "%g");
        changed |= DrawReactionNumber("reaction-column-factor", ref factor, "%g");
        changed |= ImGui.Checkbox(Locale.GetString("reaction-column-strict"), ref strict);
        ImGui.PopID();
        return changed;
    }

    /// <summary>
    ///     The 0-based reaction id as the tree, the reaction table, and the mixture fill picker show it.
    /// </summary>
    private static string FormatReactionId(int reactionId)
    {
        return string.Create(CultureInfo.InvariantCulture, $"#{reactionId}");
    }

    private static string FormatReactionKind(ReactionKind kind)
    {
        return Locale.GetString(kind == ReactionKind.Linear ? "reaction-kind-linear" : "reaction-kind-standard");
    }
}
