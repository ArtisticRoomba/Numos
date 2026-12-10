using System.Numerics;
using ImGuiNET;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.SimDrawer;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private static readonly GasVolumeMode[] GasVolumeModes =
        [GasVolumeMode.Compress, GasVolumeMode.Displace, GasVolumeMode.Delete];

    private float _gasVolumeDraft = 0.5f;
    private GasVolumeMode _gasVolumeModeDraft = GasVolumeMode.Displace;

    /// <summary>
    ///     Draws the gas volume edits of the Selected voxels section: the volume, the mode, and the Set, Change and
    ///     Reset buttons. The volume's label moves above the field when the pane is too narrow for both on one line.
    /// </summary>
    private void RenderSelectedVoxelGasVolumeActions()
    {
        string label = Locale.GetString("gas-volume-draft-label");
        float labelWidth = ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(label).X;
        if (NumericInputWidth + labelWidth > ImGui.GetContentRegionAvail().X)
        {
            ImGui.TextUnformatted(label);
            label = "";
        }

        ImGui.SetNextItemWidth(NumericInputWidth);
        if (ImGui.InputFloat(
                label + "##selected-voxels",
                ref _gasVolumeDraft,
                0f,
                0f,
                "%.3f"))
        {
            if (!float.IsFinite(_gasVolumeDraft))
                _gasVolumeDraft = 0f;

            _document.VoxelFeedback = null;
        }

        if (_frame.ConfigSnapshot is { } config)
        {
            ImGuiExtensions.ItemTooltip(
                Locale.GetString(
                    "gas-volume-draft-tooltip",
                    ("voxel", QuantityFormat.Volume(config.VoxelVolume)),
                    ("minimum", QuantityFormat.Volume(config.VoxelVolume * config.MinimumGasVolumeFraction))));
        }

        if (DrawGasVolumeModeButtons())
            _document.VoxelFeedback = null;

        if (ImGui.Button(Locale.GetString("set-gas-volume-button") + "##selected-voxels"))
            ApplyGasVolume(_selectedCells, GasVolumeEditKind.Set, _gasVolumeDraft, _gasVolumeModeDraft);

        if (WrappingButton(Locale.GetString("change-gas-volume-button") + "##selected-voxels"))
            ApplyGasVolume(_selectedCells, GasVolumeEditKind.Change, _gasVolumeDraft, _gasVolumeModeDraft);

        ImGuiExtensions.ItemTooltip(Locale.GetString("change-gas-volume-tooltip"));
        if (WrappingButton(Locale.GetString("reset-gas-volume-button") + "##selected-voxels"))
            ApplyGasVolume(_selectedCells, GasVolumeEditKind.Reset, 0f, _gasVolumeModeDraft);

        ImGuiExtensions.ItemTooltip(Locale.GetString("reset-gas-volume-tooltip"));
    }

    /// <summary>
    ///     Draws one button for each <see cref="GasVolumeMode" />, with the selected mode in the active button color.
    ///     A button that does not fit on the line starts the next one.
    /// </summary>
    /// <returns><see langword="true" /> when the mode changed.</returns>
    private bool DrawGasVolumeModeButtons()
    {
        float padding = ImGui.GetStyle().FramePadding.X;
        float width = 0f;
        foreach (var each in GasVolumeModes)
            width = MathF.Max(width, ImGui.CalcTextSize(GetGasVolumeModeLabel(each)).X + 2f * padding);

        bool changed = false;
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, ImGui.GetStyle().ItemSpacing with { X = 0f });
        for (int index = 0; index < GasVolumeModes.Length; index++)
        {
            if (index > 0)
                SameLineIf(FitsOnLine(width));

            var mode = GasVolumeModes[index];
            bool active = mode == _gasVolumeModeDraft;
            if (active)
                ImGui.PushStyleColor(ImGuiCol.Button, ImGui.GetColorU32(ImGuiCol.ButtonActive));

            if (ImGui.Button($"{GetGasVolumeModeLabel(mode)}##gas-volume-mode-{index}", new Vector2(width, 0f)) &&
                !active)
            {
                _gasVolumeModeDraft = mode;
                changed = true;
            }

            if (active)
                ImGui.PopStyleColor();

            ImGuiExtensions.ItemTooltip(GetGasVolumeModeTooltip(mode));
        }

        ImGui.PopStyleVar();
        return changed;
    }

    private void ApplyGasVolume(
        IEnumerable<VoxelAddress> addresses,
        GasVolumeEditKind kind,
        float volume,
        GasVolumeMode mode)
    {
        string modeLabel = GetGasVolumeModeLabel(mode);
        string action = kind switch
        {
            GasVolumeEditKind.Change => Locale.GetString(
                "change-gas-volume-action",
                ("volume", QuantityFormat.Volume(volume)),
                ("mode", modeLabel)),
            GasVolumeEditKind.Set => Locale.GetString(
                "set-gas-volume-action",
                ("volume", QuantityFormat.Volume(volume)),
                ("mode", modeLabel)),
            _ => Locale.GetString("reset-gas-volume-action", ("mode", modeLabel))
        };

        ApplyFaceMutation(
            addresses,
            action,
            (session, cells, _, id) => VoxelGasVolumeEdits.Apply(session, cells, kind, volume, mode, id));
    }

    private static string GetGasVolumeModeLabel(GasVolumeMode mode)
    {
        return mode switch
        {
            GasVolumeMode.Displace => Locale.GetString("gas-volume-mode-displace"),
            GasVolumeMode.Delete => Locale.GetString("gas-volume-mode-delete"),
            _ => Locale.GetString("gas-volume-mode-compress")
        };
    }

    private static string GetGasVolumeModeTooltip(GasVolumeMode mode)
    {
        return mode switch
        {
            GasVolumeMode.Displace => Locale.GetString("gas-volume-mode-displace-tooltip"),
            GasVolumeMode.Delete => Locale.GetString("gas-volume-mode-delete-tooltip"),
            _ => Locale.GetString("gas-volume-mode-compress-tooltip")
        };
    }
}
