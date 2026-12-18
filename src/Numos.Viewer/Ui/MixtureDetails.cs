using Numos.CoreSim;
using Numos.Workbench;

namespace Numos.Viewer.Ui;

internal readonly record struct MixtureDetails(double Energy, double HeatCapacity, double Mass, double Density)
{
    internal static MixtureDetails Calculate(WorkbenchMixtureFrame mixture, AtmosConfigSnapshot config)
    {
        double capacity = 0;
        double mass = 0;
        foreach (var gas in mixture.Gases)
        {
            capacity += (double)gas.Moles * config.GetMolarHeatCapacityAtConstantVolume(gas.GasId);
            mass += (double)gas.Moles * config.GetMolarMass(gas.GasId);
        }

        return new MixtureDetails(capacity * mixture.Temperature, capacity, mass, mass / mixture.Volume);
    }

    internal double? MolarMass(double totalMoles) => totalMoles > 0 ? Mass / totalMoles : null;

    internal static double PartialPressure(WorkbenchMixtureFrame mixture, double amount)
    {
        return mixture.TotalMoles > 0 ? amount / mixture.TotalMoles * mixture.Pressure : 0;
    }
}
