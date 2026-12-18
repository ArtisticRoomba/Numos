using System.Numerics;
using ImGuiNET;
using Numos.SimDrawer;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private MixtureField _mixtureField;
    private int _mixtureFieldGas;
    private readonly WeakReference<IReadOnlyList<WorkbenchMixtureFrame>> _countedMixtures = new(null!);
    private (MixtureField Field, int Gas) _countedField;
    private (int Above, int Below, int Invalid) _mixtureRangeCounts;

    private void DrawMixtureFieldPicker()
    {
        if (_mixtureField == MixtureField.Concentration && _mixtureFieldGas >= Gases.Count)
            _mixtureField = MixtureField.PrimaryGas;

        ImGui.TextUnformatted(Locale.GetString("mixture-field-show"));
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Min(150f, ImGui.GetContentRegionAvail().X));
        if (!ImGui.BeginCombo("##mixture-field", MixtureFieldLabel()))
            return;

        foreach (var field in Enum.GetValues<MixtureField>())
        {
            if (field == MixtureField.Concentration)
                continue;
            if (ImGui.Selectable(MixtureFieldLabel(field, 0), field == _mixtureField))
                _mixtureField = field;
        }

        for (int i = 0; i < Gases.Count; i++)
        {
            ImGui.PushID(i);
            if (ImGui.Selectable(MixtureFieldLabel(MixtureField.Concentration, i),
                    _mixtureField == MixtureField.Concentration && i == _mixtureFieldGas))
            {
                _mixtureField = MixtureField.Concentration;
                _mixtureFieldGas = i;
            }
            ImGui.PopID();
        }
        ImGui.EndCombo();
    }

    private string MixtureFieldLabel() => MixtureFieldLabel(_mixtureField, _mixtureFieldGas);

    private string MixtureFieldLabel(MixtureField field, int gasId) => field switch
    {
        MixtureField.PrimaryGas => Locale.GetString("primary-gas"),
        MixtureField.Temperature => Locale.GetString("temperature"),
        MixtureField.Pressure => Locale.GetString("pressure"),
        MixtureField.Volume => Locale.GetString("gas-volume"),
        _ => Locale.GetString("mixture-field-concentration", ("gas", FormatGas(gasId)))
    };

    private (float Maximum, string Unit) MixtureScale() => _mixtureField switch
    {
        MixtureField.Temperature => (1200f, "K"),
        MixtureField.Pressure => (300f, "kPa"),
        MixtureField.Volume => (10f, "m³"),
        _ => (100f, "mol/m³")
    };

    private string MixtureFieldValue(WorkbenchMixtureFrame mixture)
    {
        if (_mixtureField == MixtureField.PrimaryGas)
        {
            int id = MixtureFieldData.PrimaryGas(mixture);
            return id >= 0 ? FormatGas(id) : Locale.GetString("vacuum");
        }

        return QuantityFormat.Format(MixtureFieldData.Value(_mixtureField, mixture, _mixtureFieldGas), MixtureScale().Unit);
    }

    private uint MixtureCellColor(WorkbenchMixtureFrame mixture)
    {
        if (mixture.TotalMoles <= 0f && _mixtureField == MixtureField.PrimaryGas)
            return ImGui.ColorConvertFloat4ToU32(ViewerTheme.ViewportBackground);
        if (_mixtureField == MixtureField.PrimaryGas)
            return ImGui.ColorConvertFloat4ToU32(GetGasColor(MixtureFieldData.PrimaryGas(mixture)));

        float value = MixtureFieldData.Value(_mixtureField, mixture, _mixtureFieldGas);
        return MixtureScalarColor(value);
    }

    private uint MixtureScalarColor(float value)
    {
        float maximum = MixtureScale().Maximum;
        float normalized = Math.Clamp(value / maximum, 0f, 1f);
        Vector4 color = _mixtureField == MixtureField.Concentration ? GetGasColor(_mixtureFieldGas) : Vector4.One;
        color = Vector4.Lerp(new Vector4(0f, 0f, 0f, 1f), color, normalized);
        if (!float.IsFinite(value))
        {
            var invalid = VisualizationRegistry.InvalidColor;
            color = new Vector4(invalid.R, invalid.G, invalid.B, invalid.A);
        }
        else if (_mixtureField != MixtureField.Concentration && _document.FrameBuilder is { } builder)
        {
            string id = _mixtureField switch
            {
                MixtureField.Temperature => BuiltInVisualizationIds.Temperature,
                MixtureField.Volume => BuiltInVisualizationIds.GasVolume,
                _ => BuiltInVisualizationIds.Pressure
            };
            var method = builder.Visualizations.GetRequired(id);
            float scale = _mixtureField == MixtureField.Pressure ? 1000f : 1f;
            var sample = new VoxelSample
            {
                Temperature = value, GasVolume = value, Pressure = value * scale,
                Range = new VisualizationRange(0f, maximum * scale)
            };
            if (method.TryGetColor(sample, out var mapped))
                color = new Vector4(mapped.R, mapped.G, mapped.B, mapped.A);
        }
        return ImGui.ColorConvertFloat4ToU32(color);
    }

    private void DrawMixtureLegend()
    {
        ImGui.TextUnformatted(MixtureFieldLabel());
        var draw = ImGui.GetWindowDrawList();
        if (_mixtureField == MixtureField.PrimaryGas)
        {
            for (int i = 0; i < Gases.Count; i++)
            {
                ImGuiExtensions.ColorSwatch(GetGasColor(i), ImGui.GetFontSize());
                ImGui.SameLine();
                ImGui.TextUnformatted(FormatGas(i));
            }
        }
        else
        {
            var (maximum, unit) = MixtureScale();
            ImGui.TextUnformatted($"{Locale.GetString("mixture-field-fixed")}  0–{maximum:g} {unit}");
            var pos = ImGui.GetCursorScreenPos();
            float width = Math.Max(1f, ImGui.GetContentRegionAvail().X);
            float height = ImGui.GetFontSize();
            for (int i = 0; i < 64; i++)
                draw.AddRectFilled(pos + new Vector2(i * width / 64, 0), pos + new Vector2((i + 1) * width / 64, height),
                    MixtureScalarColor(i * maximum / 63));
            ImGui.Dummy(new Vector2(width, height));
            DrawMixtureRangeCounts(maximum);
        }

        DrawMixtureSlotKey(true);
        DrawMixtureSlotKey(false);
    }

    private void DrawMixtureRangeCounts(float maximum)
    {
        var mixtures = _frame.Mixtures;
        if (!_countedMixtures.TryGetTarget(out var previous) || !ReferenceEquals(previous, mixtures)
            || _countedField != (_mixtureField, _mixtureFieldGas))
        {
            _countedMixtures.SetTarget(mixtures);
            _countedField = (_mixtureField, _mixtureFieldGas);
            _mixtureRangeCounts = default;
            for (int i = 0; i < mixtures.Count; i++)
            {
                float value = MixtureFieldData.Value(_mixtureField, mixtures[i], _mixtureFieldGas);
                if (!float.IsFinite(value))
                    _mixtureRangeCounts.Invalid++;
                else if (value > maximum)
                    _mixtureRangeCounts.Above++;
                else if (value < 0f)
                    _mixtureRangeCounts.Below++;
            }
        }

        var (above, below, invalid) = _mixtureRangeCounts;
        if (above + below > 0)
        {
            string counts = Locale.GetString("legend-clipped-cells", ("above", above), ("below", below));
            ImGui.TextUnformatted($"{Locale.GetString("legend-clipped-label")}  {counts}");
        }
        if (invalid > 0)
            ImGui.TextUnformatted(Locale.GetString("legend-invalid-cells", ("count", invalid)));
    }

    private static void DrawMixtureSlotKey(bool vacuum)
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetFontSize());
        var draw = ImGui.GetWindowDrawList();
        draw.AddRect(pos, pos + size, ImGui.ColorConvertFloat4ToU32(ViewerTheme.StructuralLine));
        if (vacuum)
            draw.AddCircle(pos + size / 2, size.X * 0.28f, ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText));
        ImGui.Dummy(size);
        ImGui.SameLine();
        ImGui.TextUnformatted(Locale.GetString(vacuum ? "vacuum" : "mixture-free-slot"));
    }
}
