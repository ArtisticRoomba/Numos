using Numos.API;
using Numos.Solvers;

namespace Numos.CoreSim.IntegrationTests;

[TestFixture]
public sealed class SimulationConstructorTests
{
    /// <summary>
    ///     A simulation that owns its world disposes it when the constructor throws, because the caller never gets a
    ///     simulation to dispose. A simulation that does not own the world leaves it alone.
    /// </summary>
    [Test]
    public void AFailedConstructor_DisposesTheWorldOnlyWhenTheSimulationOwnsIt()
    {
        using var shared = new AtmosWorld(new AtmosConfig(), NumosLayouts.Euler);
        var owned = new AtmosWorld(new AtmosConfig(), NumosLayouts.Euler);

        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(
                    () => new AtmosSimulation(shared, false, 0, 1, 1),
                    Throws.TypeOf<ArgumentOutOfRangeException>());

                Assert.That(() => shared.CreateSimulation(1, 1, 1).Dispose(), Throws.Nothing);

                Assert.That(
                    () => new AtmosSimulation(owned, true, 0, 1, 1),
                    Throws.TypeOf<ArgumentOutOfRangeException>());

                Assert.That(() => owned.CreateSimulation(1, 1, 1), Throws.TypeOf<ObjectDisposedException>());
            });
        }
        finally
        {
            owned.Dispose();
        }
    }
}