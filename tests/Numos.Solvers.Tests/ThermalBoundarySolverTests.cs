using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

/// <summary>
///     Covers the hand-off from <c>thermodynamics</c> to <c>thermal-boundary</c> across the face of two chunks.
/// </summary>
[TestFixture]
public sealed class ThermalBoundarySolverTests
{
    private const int TickRate = 960;
    private const int ThermalInterval = TickRate / 10;
    private const int Size = 4;
    private const float ColdTemperature = 293f;
    private const float OneAtmosphere = 101325f;

    /// <summary>
    ///     The latest tick by which <c>euler-flow</c> must wake the heated chunk. At 0.05 J/K the face pressure passes
    ///     <c>WakePressureDelta</c> after about 2 s.
    /// </summary>
    private const int MaxEulerWakeTicks = 3 * TickRate;

    [Test]
    public void BothStages_MoveHeatAcrossTheChunkFace()
    {
        using var world = CreateWorld(out var simulation, out var cold);

        world.Tick(ThermalInterval);

        Assert.That(FaceTemperature(simulation, cold), Is.GreaterThan(300f));
    }

    /// <summary>
    ///     The consumer reads only events from its own tick. Without the producer, it has nothing to solve.
    /// </summary>
    [Test]
    public void ThermalBoundary_WithoutThermodynamics_MovesNoHeat()
    {
        using var world = CreateWorld(out var simulation, out var cold);
        world.Solvers.SetEnabled(NumosStages.Thermodynamics, false);

        world.Tick(ThermalInterval * 3);

        Assert.That(FaceTemperature(simulation, cold), Is.EqualTo(300f));
    }

    /// <summary>
    ///     A restore drops the events. Events that the producer wrote on a tick that the restore undid must not reach a
    ///     consumer that runs on the same tick number afterwards.
    /// </summary>
    [Test]
    public void ARestore_DropsEventsFromTheUndoneTick()
    {
        using var world = CreateWorld(out var simulation, out var cold);
        world.Solvers.SetEnabled(NumosStages.ThermalBoundary, false);
        var start = world.CaptureCheckpoint();
        world.Tick(ThermalInterval);
        long producedTick = LastRunTick(world, NumosStages.Thermodynamics);

        world.RestoreCheckpoint(start);
        world.Solvers.SetEnabled(NumosStages.Thermodynamics, false);
        world.Solvers.SetEnabled(NumosStages.ThermalBoundary, true);
        world.Tick(ThermalInterval);

        // The consumer must run on the tick that the undone producer used, or else the test passes without events
        // to drop.
        Assert.That(producedTick, Is.GreaterThan(0));
        Assert.That(LastRunTick(world, NumosStages.ThermalBoundary), Is.EqualTo(producedTick));
        Assert.That(FaceTemperature(simulation, cold), Is.EqualTo(300f));
    }

    /// <summary>
    ///     In the Euler layout, heat that crosses the face into a sleeping chunk leaves the chunk asleep with current
    ///     caches. <c>euler-flow</c> wakes it by its own pressure test. This guards against two bugs. In one, heat
    ///     piled up in the face layer of a chunk that never woke. In the other, heat woke the chunk itself, so adjacent
    ///     chunks with a temperature difference kept each other awake.
    /// </summary>
    [Test]
    public void HeatIntoASleepingEulerChunk_LeavesItAsleepUntilEulerFlowWakesIt()
    {
        using var world = CreateEulerWorld(out var simulation, out var cold);
        simulation.SleepChunk(cold);
        bool awakeAfterEulerFlow = false;
        bool wokeByALaterStage = false;
        long wakeTick = -1;
        world.Solvers.Register(
            "tests/after-euler-flow",
            _ =>
            {
                awakeAfterEulerFlow = ChunkReadback.Read(simulation, cold).IsAwake;
                if (awakeAfterEulerFlow && wakeTick < 0)
                    wakeTick = world.TickCount;
            },
            after: NumosStages.EulerFlow);

        world.Solvers.Register(
            "tests/after-thermal-boundary",
            _ => wokeByALaterStage |= !awakeAfterEulerFlow && ChunkReadback.Read(simulation, cold).IsAwake,
            after: NumosStages.ThermalBoundary);

        // The first thermal run is on the last of these ticks, after that tick's euler-flow run.
        world.Tick(ThermalInterval);

        var view = ChunkReadback.Read(simulation, cold);
        Assert.That(view.IsAwake, Is.False);
        Assert.That(FaceTemperature(simulation, cold), Is.GreaterThan(ColdTemperature));
        for (int voxel = 0; voxel < view.VoxelCount; voxel++)
        {
            float moles = 0f;
            for (int channel = 0; channel < view.ActiveGasCount; channel++)
                moles += view.GetGasChannel(channel).Moles[voxel];

            Assert.That(view.TotalPressure[voxel], Is.EqualTo(world.Config.CalculatePressure(moles, view.Temperature[voxel])));
        }

        while (wakeTick < 0 && world.TickCount < MaxEulerWakeTicks)
            world.Tick(ThermalInterval);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wakeTick, Is.GreaterThan(ThermalInterval));
            Assert.That(wakeTick, Is.LessThanOrEqualTo(MaxEulerWakeTicks));
            Assert.That(wokeByALaterStage, Is.False);
        }
    }

    /// <summary>
    ///     A blocked face on the chunk edge conducts no heat, whichever chunk's voxel stores the mask. A face at half
    ///     permeability conducts.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void ThermalBoundary_SkipsABlockedChunkFace(bool maskOnWarmSide)
    {
        using var world = CreateWorld(out var simulation, out var cold);
        var warm = new AtmosChunkHandle(default);
        for (int z = 0; z < Size; z++)
        for (int y = 0; y < Size; y++)
        {
            if (maskOnWarmSide)
                simulation.SetVoxelBlockedFaces(warm, Size - 1, y, z, VoxelFaces.PosX);
            else
                simulation.SetVoxelBlockedFaces(cold, 0, y, z, VoxelFaces.NegX);
        }

        world.Tick(ThermalInterval);

        Assert.That(FaceTemperature(simulation, cold), Is.EqualTo(300f));
    }

    [Test]
    public void ThermalBoundary_ConductsAcrossAPartialChunkFace()
    {
        using var world = CreateWorld(out var simulation, out var cold);
        for (int z = 0; z < Size; z++)
        for (int y = 0; y < Size; y++)
            simulation.SetVoxelPermeability(cold, 0, y, z, 0.5f);

        world.Tick(ThermalInterval);

        Assert.That(FaceTemperature(simulation, cold), Is.GreaterThan(300f));
    }

    [TestCase(-3)]
    [TestCase(int.MinValue)]
    public void SixFaces_HaveTheSameHeatWithOneOrBothEndpointsReporting(int coordinate)
    {
        var center = new Int3(coordinate, coordinate, coordinate);
        Int3[] offsets = [Int3.Zero, Int3.PosY, Int3.NegX, Int3.PosZ, Int3.PosX, Int3.NegZ, Int3.NegY];
        float[] both = Run(true, true);
        Assert.That(both[0], Is.LessThan(500f));
        for (int index = 1; index < both.Length; index++)
            Assert.That(both[index], Is.GreaterThan(300f));

        Assert.That(Run(false, true), Is.EqualTo(both));
        Assert.That(Run(true, false), Is.EqualTo(both));
        return;

        float[] Run(bool centerAwake, bool neighborsAwake)
        {
            using var world = new AtmosWorld(
                new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.5f }),
                NumosLayouts.Euler,
                TickRate);
            foreach (var step in world.Solvers.Steps)
                world.Solvers.SetEnabled(step.Name, step.Name is NumosStages.Thermodynamics or NumosStages.ThermalBoundary);

            var simulation = world.CreateSimulation(1, 1, 1);
            var chunks = new AtmosChunkHandle[offsets.Length];
            for (int index = 0; index < chunks.Length; index++)
            {
                chunks[index] = SimSetup.CreateOpenChunk(simulation, center + offsets[index]);
                simulation.AddGasToVoxel(chunks[index], 0, 0, index + 1f, index == 0 ? 500f : 300f);
            }

            for (int index = 0; index < chunks.Length; index++)
            {
                if (!(index == 0 ? centerAwake : neighborsAwake))
                    simulation.SleepChunk(chunks[index]);
            }

            world.Tick(ThermalInterval);
            return chunks.Select(chunk => FaceTemperature(simulation, chunk)).ToArray();
        }
    }

    private static long LastRunTick(AtmosWorld world, string stage)
    {
        return world.CaptureCheckpoint().Solvers.Single(solver => solver.Name == stage).LastRunTick;
    }

    /// <summary>
    ///     Two 4×4×4 chunks side by side on x, a warm one at 400 K and a cold one at 300 K. Only the two thermal stages
    ///     run.
    /// </summary>
    private static AtmosWorld CreateWorld(out AtmosSimulation simulation, out AtmosChunkHandle cold)
    {
        var world = new AtmosWorld(
            new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.5f }),
            NumosLayouts.Euler,
            TickRate);

        foreach (var step in world.Solvers.Steps)
        {
            world.Solvers.SetEnabled(
                step.Name,
                step.Name is NumosStages.Thermodynamics or NumosStages.ThermalBoundary);
        }

        simulation = world.CreateSimulation(Size, Size, Size);
        var warm = CreateChunk(simulation, default, 400f);
        cold = CreateChunk(simulation, new Int3(1, 0, 0), 300f);
        Assert.That(FaceTemperature(simulation, cold), Is.EqualTo(300f));
        Assert.That(simulation.GetVoxelGasMixture(warm, Size - 1, 0, 0).Temperature, Is.EqualTo(400f));
        return world;
    }

    /// <summary>
    ///     Two 8×8×4 chunks side by side on x at 1 atm in the full Euler layout. The warm one is at 400 K and the cold
    ///     one is at 293 K. With one gas, species diffusion moves nothing, and no chunk falls asleep by itself.
    /// </summary>
    private static AtmosWorld CreateEulerWorld(out AtmosSimulation simulation, out AtmosChunkHandle cold)
    {
        var world = new AtmosWorld(
            new TestAtmosConfig().WithThermal(t => new ThermalConfig(t) { ThermalConductance = 0.05f })
                .WithGasTransport(t => new GasTransportConfig(t) { SleepDelay = 1e6f }),
            NumosLayouts.Euler,
            TickRate);

        simulation = world.CreateSimulation(8, 8, 4);
        CreateChunkAtOneAtmosphere(world, simulation, default, 400f);
        cold = CreateChunkAtOneAtmosphere(world, simulation, new Int3(1, 0, 0), ColdTemperature);
        return world;
    }

    private static AtmosChunkHandle CreateChunkAtOneAtmosphere(
        AtmosWorld world, AtmosSimulation simulation, Int3 position, float temperature)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        float moles = OneAtmosphere / (world.Config.PressurePerMoleKelvin * temperature);
        for (ushort voxel = 0; voxel < 8 * 8 * 4; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, 0, moles, temperature);

        return chunk;
    }

    private static AtmosChunkHandle CreateChunk(AtmosSimulation simulation, Int3 position, float temperature)
    {
        var chunk = simulation.CreateAndRegisterChunk(position);
        simulation.SetChunkClassification(chunk, new VoxelClassification(0));
        for (ushort voxel = 0; voxel < Size * Size * Size; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, 0, 10f, temperature);

        return chunk;
    }

    private static float FaceTemperature(AtmosSimulation simulation, AtmosChunkHandle cold)
    {
        return simulation.GetVoxelGasMixture(cold, 0, 0, 0).Temperature;
    }
}