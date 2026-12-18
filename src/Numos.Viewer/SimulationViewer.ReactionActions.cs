using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private void DrawReactionTestMenu(int reactionId, bool inspecting)
    {
        bool dirty = _document.Reaction.IsDirty;
        ImGui.BeginDisabled(inspecting || dirty);
        if (ImGui.Button(Locale.GetString("reaction-test-in-mixture")))
            ImGui.OpenPopup("test-mixture");

        ImGui.EndDisabled();
        if (dirty)
            TextMuted(Locale.GetString("reaction-unapplied"));

        if (!ImGui.BeginPopup("test-mixture"))
            return;

        if (ImGui.MenuItem(Locale.GetString("tree-menu-add-mixture"), null, false, !inspecting && !dirty))
        {
            _document.Mixture.FillReactionId = reactionId;
            FocusPropertiesForm(TreeNodeId.Mixtures, PropertiesForm.NewMixture);
            _document.TestReaction = _frame.Reactions[reactionId];
        }

        if (_frame.Mixtures.Count > 0)
            ImGui.Separator();

        foreach (var mixture in _frame.Mixtures)
        {
            if (ImGui.MenuItem(FormatMixtureName(mixture.Id), null, false, !inspecting && !dirty))
            {
                _document.Mixture.FillReactionId = reactionId;
                SelectTreeNode(TreeNodeId.ForMixture(mixture.Id));
            }
        }

        ImGui.EndPopup();
    }

    private void DrawNewMixtureReaction()
    {
        int index = _document.Mixture.FillReactionId;
        if (_document.TestReaction is { } reaction && (uint)index < (uint)_frame.Reactions.Count &&
            reaction.Equals(_frame.Reactions[index]))
        {
            DrawReactionEquation(reaction);
        }
    }

    private void RequestRemoveReaction(int reactionId)
    {
        if ((uint)reactionId < (uint)_frame.Reactions.Count)
            RequestReactionAction(new ReactionAction.Remove(reactionId, _frame.Reactions[reactionId], ReactionContext));
    }

    private void RequestReleaseMixture(GasMixtureId id)
    {
        RequestReactionAction(new ReactionAction.Release(id));
    }

    private void RequestClearMixture(GasMixtureId id)
    {
        RequestReactionAction(new ReactionAction.Clear(id));
    }

    private void RequestReactionAction(ReactionAction action)
    {
        if (IsEditingBlocked)
            return;

        _document.PendingReactionAction = action;
        _document.RequestReactionConfirmation = true;
    }

    private void DrawReactionConfirmation()
    {
        if (_document.PendingReactionAction is not { } action)
            return;

        var (title, body, button) = action switch
        {
            ReactionAction.Remove remove => (
                Locale.GetString("reaction-remove-title"),
                Locale.GetString("reaction-remove-body", ("id", remove.Id),
                    ("equation", ReactionDefinitions.FormatEquation(remove.Definition, Gases))),
                Locale.GetString("reaction-remove")),
            ReactionAction.Clear clear => (
                Locale.GetString("mixture-clear-title"),
                Locale.GetString("mixture-clear-body", ("number", clear.Id.Slot + 1)),
                Locale.GetString("common-clear-gas")),
            ReactionAction.Release release => (
                Locale.GetString("mixture-release-title"),
                Locale.GetString("mixture-release-body", ("number", release.Id.Slot + 1)),
                Locale.GetString("mixture-release")),
            _ => throw new InvalidOperationException()
        };

        string popup = title + "###reaction-confirmation";
        ImGuiExtensions.OpenPopupWhenRequested(popup, ref _document.RequestReactionConfirmation);
        ImGui.SetNextWindowSize(new Vector2(440, 0), ImGuiCond.Appearing);
        bool open = true;
        using var modal = ImGuiExtensions.BeginPopupModal(popup, ref open);
        if (!modal.IsVisible || !open)
            _document.PendingReactionAction = null;

        if (!modal.IsVisible)
            return;

        bool valid = action.IsCurrent(_frame.Reactions, _frame.Mixtures) &&
                     (action is not ReactionAction.Remove removal || removal.Context == ReactionContext);
        ImGuiExtensions.TextWrappedUnformatted(valid ? body : Locale.GetString("reaction-action-stale"));
        ImGui.Spacing();
        ImGui.BeginDisabled(!valid || IsEditingBlocked);
        bool confirmed = ImGui.Button(button);
        bool confirmFocused = ImGui.IsItemFocused() && ImGui.GetIO().NavVisible;
        ImGui.EndDisabled();
        ImGui.SameLine();
        if (ImGui.IsWindowAppearing())
            ImGui.SetKeyboardFocusHere();

        bool cancel = ImGui.Button(Locale.GetString("common-cancel"), new Vector2(120, 0));
        ImGui.SetItemDefaultFocus();
        bool enter = !ImGui.IsWindowAppearing() &&
                     (ImGui.IsKeyPressed(ImGuiKey.Enter, false) || ImGui.IsKeyPressed(ImGuiKey.KeypadEnter, false));
        if (cancel || (enter && !confirmFocused) || ImGui.IsKeyPressed(ImGuiKey.Escape, false) || !open)
        {
            _document.PendingReactionAction = null;
            ImGui.CloseCurrentPopup();
            return;
        }

        if (!confirmed)
            return;

        _document.PendingReactionAction = null;
        ImGui.CloseCurrentPopup();
        switch (action)
        {
            case ReactionAction.Remove remove:
                RemoveProjectReaction(remove.Id);
                break;
            case ReactionAction.Clear clear:
                ClearProjectMixture(clear.Id);
                break;
            case ReactionAction.Release release:
                ReleaseProjectMixture(release.Id);
                break;
        }
    }
}
