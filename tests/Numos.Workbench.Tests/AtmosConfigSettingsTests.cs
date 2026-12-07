using Numos.CoreSim;
using Numos.Solvers.Euler;
using Numos.Solvers.GasReactions;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class AtmosConfigSettingsTests
{
    [Test]
    public void SetSolverConfiguration_ReplacesOnlyTheMatchingType()
    {
        var reactions = new GasReactionConfig();
        var config = new AtmosConfig
        {
            SolverConfigurations = [new EulerFlowConfig(), reactions, new EulerFlowConfig { CourantNumber = 0.2f }]
        };

        var replacement = new EulerFlowConfig { CourantNumber = 0.4f };
        AtmosConfigSettings.SetSolverConfiguration(config, replacement);

        Assert.That(config.SolverConfigurations, Is.EqualTo(new IAtmosSolverConfiguration[] { reactions, replacement }));
    }
}
