using ImGuiNET;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private void DrawMixtureDetails(WorkbenchMixtureFrame mixture, bool preview = false)
    {
        ImGui.SeparatorText(FormatMixtureName(mixture.Id));
        int pageSize = _frame.MixturePageSize;
        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("mixture-details-location",
            ("chunk", mixture.Id.Slot / pageSize), ("cell", mixture.Id.Slot % pageSize)));

        var summary = GasAmounts.GetGasSummary(mixture.Gases);
        using (var table = ImGuiExtensions.BeginWrappedDefinitionTable("mixture-readout"))
        {
            if (table.IsVisible)
            {
                MixtureDetailRow("temperature", QuantityFormat.Temperature(mixture.Temperature));
                MixtureDetailRow("pressure", QuantityFormat.Pressure(mixture.Pressure));
                MixtureDetailRow("gas-volume", QuantityFormat.Volume(mixture.Volume));
                MixtureDetailRow("total-amount", QuantityFormat.Amount(mixture.TotalMoles));
                MixtureDetailRow("primary-gas", FormatGas(summary.PrimaryGasId));
                if (_mixtureField == MixtureField.Concentration && (uint)_mixtureFieldGas < (uint)Gases.Count)
                {
                    float concentration = MixtureFieldData.Value(_mixtureField, mixture, _mixtureFieldGas);
                    ImGuiExtensions.DefinitionRow(MixtureFieldLabel(_mixtureField, _mixtureFieldGas),
                        QuantityFormat.Format(concentration, "mol/m³", 3));
                }
                MixtureDetailRow("mixture-details-concentration",
                    QuantityFormat.Format((double)mixture.TotalMoles / mixture.Volume, "mol/m³", 3));
                if (!preview && _frame.ConfigSnapshot is { } config)
                {
                    var properties = MixtureDetails.Calculate(mixture, config);
                    MixtureDetailRow("mixture-details-energy", QuantityFormat.Format(properties.Energy, "J"));
                    MixtureDetailRow("mixture-details-capacity", QuantityFormat.Format(properties.HeatCapacity, "J/K"));
                    MixtureDetailRow("mixture-details-mass", QuantityFormat.Format(properties.Mass, "kg", 3));
                    if (properties.MolarMass(mixture.TotalMoles) is { } molarMass)
                        MixtureDetailRow("mixture-details-molar-mass", QuantityFormat.Format(molarMass * 1000, "g/mol", 3));
                    MixtureDetailRow("mixture-details-density", QuantityFormat.Format(properties.Density, "kg/m³", 3));
                }
            }
        }

        DrawGasMakeupBar(mixture.Gases, summary);
        if (!preview && summary.GasCount > 0)
        {
            ImGui.SeparatorText(Locale.GetString("mixture-details-partial"));
            using var table = ImGuiExtensions.BeginWrappedDefinitionTable("mixture-partial-pressures");
            if (table.IsVisible)
            {
                foreach (var gas in mixture.Gases)
                {
                    double pressure = MixtureDetails.PartialPressure(mixture, gas.Moles);
                    ImGuiExtensions.DefinitionRow(FormatGas(gas.GasId), QuantityFormat.Pressure(pressure));
                }
            }
        }
    }

    private static void MixtureDetailRow(string key, string value)
    {
        ImGuiExtensions.DefinitionRow(Locale.GetString(key), value);
    }
}
