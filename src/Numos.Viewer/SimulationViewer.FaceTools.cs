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
        if (DrawChunkFacesDraft(ref draft.ToolBlockedFaces))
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
        if (DrawPermeabilityDraft("chunk-permeability", ref draft.ToolPermeability, NumericInputWidth, true))
            _document.ChunkFeedback = null;

        if (ImGui.Button(Locale.GetString("fill-chunk-permeability")))
            FillProjectChunkPermeability(chunk, draft.ToolPermeability);

        if (WrappingButton(Locale.GetString("reset-chunk-permeability")))
            FillProjectChunkPermeability(chunk, VoxelPermeability.Open);

        ImGui.EndDisabled();
    }

    /// <summary>
    ///     Draws the net for the chunk faces draft, with the All, None and Invert buttons in a column to its right when
    ///     the column fits, or in a row under it.
    /// </summary>
    /// <returns><see langword="true" /> when the draft changed.</returns>
    private static bool DrawChunkFacesDraft(ref VoxelFaces faces)
    {
        bool changed = VoxelFacePicker.DrawNet("chunk-faces", ref faces, null);
        var style = ImGui.GetStyle();
        float column = 0f;
        foreach (string key in (ReadOnlySpan<string>)["faces-all", "faces-none", "faces-invert"])
            column = MathF.Max(column, ImGui.CalcTextSize(Locale.GetString(key)).X);

        bool vertical = FitsOnLine(column + style.FramePadding.X * 2f);
        SameLineIf(vertical);
        if (vertical)
            ImGui.BeginGroup();

        changed |= VoxelFacePicker.DrawQuickButtons("chunk-faces-quick", ref faces, vertical);
        if (vertical)
            ImGui.EndGroup();

        return changed;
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
                    text += " " +
                            Locale.GetString(
                                "face-edit-solid-or-void-skipped",
                                ("skipped", applied.SolidOrVoidVoxelsSkipped));
                }

                _document.ChunkFeedback = new FeedbackMessage(text, false);
            });
    }
}