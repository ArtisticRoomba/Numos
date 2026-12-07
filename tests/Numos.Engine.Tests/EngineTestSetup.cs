using Numos.API;

namespace Numos.Engine.Tests;

/// <summary>
///     Registers the test layout before the first test runs. The layout does not become the default.
/// </summary>
[SetUpFixture]
public sealed class EngineTestSetup
{
    [OneTimeSetUp]
    public void RegisterLayout()
    {
        AtmosSolverLayoutCatalog.Register(EngineLayout.Layout);
    }
}
