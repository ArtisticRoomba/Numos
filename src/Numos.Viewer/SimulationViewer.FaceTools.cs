using ImGuiNET;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    /// <summary>
    ///     Draws one checkbox for each face in slot order, then the All and None buttons.
    /// </summary>
    /// <param name="id">The ImGui id prefix.</param>
    /// <param name="faces">The draft to edit.</param>
    /// <param name="wrap">
    ///     Puts the checkboxes in two rows of three, and puts the buttons on the next line when there is no space for
    ///     them, for a narrow pane.
    /// </param>
    /// <returns><see langword="true" /> when the draft changed.</returns>
    private static bool DrawBlockedFacesDraft(string id, ref VoxelFaces faces, bool wrap = false)
    {
        bool changed = false;
        for (int slot = 0; slot < VoxelFaceLabels.Faces.Count; slot++)
        {
            var (face, label) = VoxelFaceLabels.Faces[slot];
            if (slot > 0 && !(wrap && slot == 3))
                ImGui.SameLine();

            bool blocked = (faces & face) != 0;
            if (ImGui.Checkbox($"{label}##{id}-{slot}", ref blocked))
            {
                faces = blocked ? faces | face : faces & ~face;
                changed = true;
            }
        }

        string all = Locale.GetString("faces-all");
        SameLineIf(!wrap || FitsOnLine(ButtonWidth(all)));
        if (ImGui.Button($"{all}##{id}-all"))
        {
            faces = VoxelFaces.All;
            changed = true;
        }

        string none = Locale.GetString("faces-none");
        SameLineIf(!wrap || FitsOnLine(ButtonWidth(none)));
        if (ImGui.Button($"{none}##{id}-none"))
        {
            faces = VoxelFaces.None;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    ///     Draws a button after the last item when there is space for it on that line, or on the next line when there
    ///     is no space.
    /// </summary>
    /// <param name="label">The button label.</param>
    /// <param name="trailingWidth">The width of the items after the button on its line, such as a (?) marker.</param>
    /// <returns><see langword="true" /> when the button was clicked.</returns>
    private static bool WrappingButton(string label, float trailingWidth = 0f)
    {
        SameLineIf(FitsOnLine(ButtonWidth(label) + trailingWidth));
        return ImGui.Button(label);
    }

    private static void SameLineIf(bool condition)
    {
        if (condition)
            ImGui.SameLine();
    }

    /// <summary>
    ///     Returns <see langword="true" /> if an item <paramref name="width" /> wide has space after the last item on
    ///     its line. Call it before <see cref="ImGui.SameLine()" />, when the cursor is at the start of the next line.
    /// </summary>
    private static bool FitsOnLine(float width)
    {
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        return ImGui.GetItemRectMax().X + ImGui.GetStyle().ItemSpacing.X + width <= right;
    }

    /// <summary>
    ///     Returns the width of a button, without the part of the label after <c>##</c>.
    /// </summary>
    private static float ButtonWidth(string label)
    {
        return ImGui.CalcTextSize(label, true).X + ImGui.GetStyle().FramePadding.X * 2f;
    }

    /// <summary>
    ///     Draws the Set/Block/Unblock combo of the face tools.
    /// </summary>
    /// <returns><see langword="true" /> when the mode changed.</returns>
    private bool DrawBlockedFacesModeCombo(string id, float width)
    {
        bool changed = false;
        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo(id, GetBlockedFacesModeLabel(_blockedFacesEditMode)))
        {
            foreach (var mode in Enum.GetValues<BlockedFacesEditMode>())
            {
                bool selected = mode == _blockedFacesEditMode;
                if (ImGui.Selectable(GetBlockedFacesModeLabel(mode), selected))
                {
                    _blockedFacesEditMode = mode;
                    changed = true;
                }

                ImGuiExtensions.ItemTooltip(GetBlockedFacesModeTooltip(mode));
                if (selected)
                    ImGui.SetItemDefaultFocus();
            }

            ImGui.EndCombo();
        }

        ImGuiExtensions.ItemTooltip(Locale.GetString("blocked-faces-mode-tooltip"));
        return changed;
    }

    private static string GetBlockedFacesModeLabel(BlockedFacesEditMode mode)
    {
        return mode switch
        {
            BlockedFacesEditMode.Block => Locale.GetString("faces-mode-block"),
            BlockedFacesEditMode.Unblock => Locale.GetString("faces-mode-unblock"),
            _ => Locale.GetString("faces-mode-set")
        };
    }

    private static string GetBlockedFacesModeTooltip(BlockedFacesEditMode mode)
    {
        return mode switch
        {
            BlockedFacesEditMode.Block => Locale.GetString("faces-mode-block-tooltip"),
            BlockedFacesEditMode.Unblock => Locale.GetString("faces-mode-unblock-tooltip"),
            _ => Locale.GetString("faces-mode-set-tooltip")
        };
    }

    /// <summary>
    ///     Draws a logarithmic permeability slider and a preset list. The slider clamps the values that you type, so
    ///     <see cref="VoxelPermeability.IsValid" /> always returns true for the draft.
    /// </summary>
    /// <param name="id">The ImGui id prefix.</param>
    /// <param name="permeability">The draft to edit.</param>
    /// <param name="width">The width of the slider and of the preset list.</param>
    /// <param name="wrap">Puts the preset list on the next line when there is no space for it after the slider.</param>
    /// <returns><see langword="true" /> when the draft changed.</returns>
    private static bool DrawPermeabilityDraft(string id, ref float permeability, float width, bool wrap = false)
    {
        ImGui.SetNextItemWidth(width);
        bool changed = ImGui.SliderFloat(
            $"##{id}",
            ref permeability,
            VoxelFaceEdits.MinimumSliderPermeability,
            VoxelPermeability.Open,
            "%.3f",
            ImGuiSliderFlags.Logarithmic | ImGuiSliderFlags.AlwaysClamp);

        ImGuiExtensions.ItemTooltip(Locale.GetString("permeability-tooltip"));
        SameLineIf(!wrap || FitsOnLine(width));
        ImGui.SetNextItemWidth(width);
        if (ImGui.BeginCombo($"##{id}-preset", Locale.GetString("permeability-presets")))
        {
            foreach (var preset in VoxelFaceEdits.Presets)
            {
                string label = Locale.GetString(
                    preset.LabelKey,
                    ("value", VoxelFaceLabels.FormatPermeability(preset.Value)));

                if (ImGui.Selectable($"{label}##{id}-{preset.LabelKey}", preset.Value == permeability))
                {
                    permeability = preset.Value;
                    changed = true;
                }
            }

            ImGui.EndCombo();
        }

        return changed;
    }

    /// <summary>
    ///     Draws the controls that fill the faces and the permeability of the selected chunk.
    /// </summary>
    private void RenderChunkFaceActions(AtmosChunkHandle chunk, bool inspecting)
    {
        var draft = _document.Chunk;
        ImGui.SeparatorText(Locale.GetString("chunk-faces-section"));
        ImGui.BeginDisabled(inspecting);
        if (DrawBlockedFacesDraft("chunk-faces", ref draft.ToolBlockedFaces, wrap: true))
            _document.ChunkFeedback = null;

        if (ImGui.Button(Locale.GetString("fill-chunk-faces")))
            FillProjectChunkFaces(chunk, draft.ToolBlockedFaces);

        // The (?) marker comes after the button on its line, with ItemSpacing before it and 4 px of padding on each
        // side.
        float helpWidth = ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize("(?)").X + 8f;
        if (WrappingButton(Locale.GetString("clear-chunk-faces"), helpWidth))
            FillProjectChunkFaces(chunk, VoxelFaces.None);

        ImGui.EndDisabled();
        ImGuiExtensions.QuestionTooltip(Locale.GetString("chunk-faces-tooltip"));

        ImGui.BeginDisabled(inspecting);
        if (DrawPermeabilityDraft("chunk-permeability", ref draft.ToolPermeability, NumericInputWidth, wrap: true))
            _document.ChunkFeedback = null;

        if (ImGui.Button(Locale.GetString("fill-chunk-permeability")))
            FillProjectChunkPermeability(chunk, draft.ToolPermeability);

        if (WrappingButton(Locale.GetString("reset-chunk-permeability")))
            FillProjectChunkPermeability(chunk, VoxelPermeability.Open);

        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws the face and permeability edits of the Selected voxels section. They use the face tool values of the
    ///     toolbar. The faces button shows the faces in its label, and the text adjacent to the permeability button
    ///     shows the value.
    /// </summary>
    private void RenderSelectedVoxelFaceActions()
    {
        if (ImGui.Button(GetBlockedFacesActionLabel() + "##selected-voxels"))
            ApplyBlockedFaces(_selectedCells, _voxelBlockedFacesDraft, _blockedFacesEditMode);

        if (ImGui.Button(Locale.GetString("set-permeability-button") + "##selected-voxels"))
            ApplyPermeability(_selectedCells, _voxelPermeabilityDraft);

        ImGui.SameLine();
        TextMuted(VoxelFaceLabels.FormatPermeability(_voxelPermeabilityDraft));
    }

    private void FillProjectChunkFaces(AtmosChunkHandle chunk, VoxelFaces faces)
    {
        string label = FormatChunkPosition(chunk.Position);
        string facesLabel = VoxelFaceLabels.Format(faces, Locale.GetString("blocked-faces-none"));
        SendChunkRegionEdit(
            chunk,
            new RegionEdit(BlockedFaces: faces),
            edited => Locale.GetString(
                "message-project-fill-chunk-faces",
                ("position", label),
                ("faces", facesLabel),
                ("edited", edited)));
    }

    private void FillProjectChunkPermeability(AtmosChunkHandle chunk, float permeability)
    {
        string label = FormatChunkPosition(chunk.Position);
        string value = VoxelFaceLabels.FormatPermeability(permeability);
        SendChunkRegionEdit(
            chunk,
            new RegionEdit(Permeability: permeability),
            edited => Locale.GetString(
                "message-project-fill-chunk-permeability",
                ("position", label),
                ("value", value),
                ("edited", edited)));
    }

    /// <summary>
    ///     Applies <paramref name="edit" /> to all voxels of <paramref name="chunk" /> through
    ///     <see cref="WorkbenchSession.EditRegion" />. It shows the result adjacent to the chunk controls, with the
    ///     number of solid and void voxels that it did not edit.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <param name="edit">The edit. It must contain only values, because it runs on the host thread.</param>
    /// <param name="success">Builds the success line from the number of edited voxels.</param>
    private void SendChunkRegionEdit(AtmosChunkHandle chunk, RegionEdit edit, Func<long, string> success)
    {
        if (_simulation is not { } simulation)
            return;

        var id = simulation.Id;
        var box = VoxelFaceEdits.GetChunkBox(chunk.Position, simulation.ChunkDimensions);
        string label = FormatChunkPosition(chunk.Position);
        Send(
            session => session.EditRegion(box, edit, id),
            result =>
            {
                if (result.Exception is { } exception)
                {
                    _document.ChunkFeedback = new FeedbackMessage(
                        Locale.GetString(
                            "message-project-chunk-faces-failed",
                            ("position", label),
                            ("message", DescribeFailure(exception))),
                        true);

                    return;
                }

                var applied = result.Value!;
                long edited = applied.VoxelsEdited - applied.SolidOrVoidVoxelsSkipped;
                string text = success(edited);
                if (applied.SolidOrVoidVoxelsSkipped > 0)
                {
                    text += " " + Locale.GetString(
                        "face-edit-solid-or-void-skipped",
                        ("skipped", applied.SolidOrVoidVoxelsSkipped));
                }

                _document.ChunkFeedback = new FeedbackMessage(text, false);
            });
    }
}
