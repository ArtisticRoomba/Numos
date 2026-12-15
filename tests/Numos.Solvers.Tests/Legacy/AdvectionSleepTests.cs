using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Legacy;

[TestFixture]
public sealed class AdvectionSleepTests
{
    /// <summary>
    ///     Two gases at the same pressure and temperature fill the two halves of one chunk. The pressure stays uniform,
    ///     so the sleep score is quiet and <c>advection</c> asks for sleep once the delay passes, at tick 528.
    ///     Diffusion moves gas after that decision in the same run, and this cancels the request. The test prevents a
    ///     return of the bug where the chunk went to sleep while diffusion continued, and the mixing front stopped at
    ///     0.989 to 0.011.
    /// </summary>
    [Test]
    public void AChunkThatDiffusionStillChanges_StaysAwakeAndKeepsMixing()
    {
        var config = new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "A", MolarHeatCapacityAtConstantVolume = 20.8f },
                new GasProperties { Name = "B", MolarHeatCapacityAtConstantVolume = 20.8f }
            ],
            SolverConfigurations = { new GasTransportConfig { SleepDelay = 0.5f } }
        }.WithTransport(0, 0.02f).WithTransport(1, 0.02f);

        using var world = new AtmosWorld(config, NumosLayouts.Legacy, 960);
        var simulation = world.CreateSimulation(8, 8, 4);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        float moles = AtmosPhysicalConstants.StandardAtmosphericPressure /
                      (AtmosPhysicalConstants.MolarGasConstant * 293f);

        for (int z = 0; z < 4; z++)
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 8; x++)
            simulation.AddGasToVoxel(chunk, x, y, z, x < 4 ? 0 : 1, moles, 293f);

        for (int tick = 0; tick < 2 * world.TickRate; tick++)
            world.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        float a = snapshot.Gases.Single(static gas => gas.GasId == 0).Moles[3];
        float b = snapshot.Gases.Single(static gas => gas.GasId == 1).Moles[3];
        Assert.Multiple(() =>
        {
            Assert.That(snapshot.IsAwake, Is.True);
            Assert.That(a / (a + b), Is.LessThan(0.98f), "the front at x = 3 moved past where it froze");
        });
    }
}
