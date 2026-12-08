using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.Solvers.Tests.Euler;

[TestFixture]
public sealed class EulerClassificationWakeTests
{
    private const int Size = 4;
    private const float Temperature = 293f;

    // Two sleeping chunks hold different pressures behind a wall in the origin's +X column. Opening the wall is the
    // only host edit, so the chunks equalize only if the classification edit wakes them. They stayed asleep with the
    // pressure step in place when classification edits woke nothing.
    [Test]
    public void OpeningAWallBetweenTwoSleepingChunks_EqualizesTheirPressure()
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, Size, Size, 1, out var west);
        var east = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        const float atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;
        float high = SimTestHelpers.MolesFor(config, 2f * atmosphere, Temperature);
        float low = SimTestHelpers.MolesFor(config, atmosphere, Temperature);
        for (int y = 0; y < Size; y++)
        {
            simulation.SetVoxelClassification(west, Size - 1, y, 0, VoxelClassification.RoomSolid);
            for (int x = 0; x < Size; x++)
            {
                if (x < Size - 1)
                    simulation.AddGasToVoxel(west, x, y, 0, SimTestHelpers.EulerAirGasName, high, Temperature);

                simulation.AddGasToVoxel(east, x, y, 0, SimTestHelpers.EulerAirGasName, low, Temperature);
            }
        }

        simulation.SleepChunk(west);
        simulation.SleepChunk(east);
        simulation.Tick(40);
        float eastBefore = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(east));

        for (int y = 0; y < Size; y++)
            simulation.SetVoxelClassification(west, Size - 1, y, 0, new VoxelClassification(1));

        simulation.Tick(400);

        var westSnapshot = simulation.GetChunkSnapshot(west);
        var eastSnapshot = simulation.GetChunkSnapshot(east);
        float westMean = westSnapshot.TotalPressure.Average();
        float eastMean = eastSnapshot.TotalPressure.Average();
        Assert.Multiple(() =>
        {
            Assert.That(eastBefore, Is.EqualTo(Size * Size * low).Within(1e-3f).Percent, "both chunks slept");
            Assert.That(SimTestHelpers.TotalMoles(eastSnapshot), Is.GreaterThan(eastBefore));
            Assert.That(
                MathF.Abs(westMean - eastMean),
                Is.LessThan(0.05f * eastMean),
                $"west {westMean} Pa, east {eastMean} Pa");
        });
    }
}
