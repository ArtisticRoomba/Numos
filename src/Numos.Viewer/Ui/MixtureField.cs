using Numos.Workbench;

namespace Numos.Viewer.Ui;

internal enum MixtureField
{
    PrimaryGas,
    Temperature,
    Pressure,
    Volume,
    Concentration
}

internal static class MixtureFieldData
{
    internal static int PrimaryGas(WorkbenchMixtureFrame mixture)
    {
        int id = -1;
        float largest = 0f;
        for (int i = 0; i < mixture.Gases.Count; i++)
        {
            var gas = mixture.Gases[i];
            if (gas.Moles > largest)
            {
                largest = gas.Moles;
                id = gas.GasId;
            }
        }

        return id;
    }

    internal static float Value(MixtureField field, WorkbenchMixtureFrame mixture, int gasId)
    {
        switch (field)
        {
            case MixtureField.Temperature:
                return mixture.Temperature;
            case MixtureField.Pressure:
                return mixture.Pressure * QuantityFormat.KilopascalsPerPascal;
            case MixtureField.Volume:
                return mixture.Volume;
            case MixtureField.Concentration:
                for (int i = 0; i < mixture.Gases.Count; i++)
                {
                    var gas = mixture.Gases[i];
                    if (gas.GasId == gasId)
                        return gas.Moles / mixture.Volume;
                }

                return 0f;
            default:
                throw new ArgumentOutOfRangeException(nameof(field));
        }
    }
}
