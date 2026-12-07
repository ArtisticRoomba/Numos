using Numos.CoreSim;

namespace Numos.Tests;

internal sealed partial class TestAtmosConfig
{
    // Each gas diffuses at the GasTransportConfig default, like a gas ID outside the registry.
    partial void AttachNumosComponents()
    {
        for (int gasId = 0; gasId < GasRegistry.Count; gasId++)
            GasRegistry.SetTransport(gasId, NumosGasComponents.DefaultDiffusionCoefficient);
    }
}
