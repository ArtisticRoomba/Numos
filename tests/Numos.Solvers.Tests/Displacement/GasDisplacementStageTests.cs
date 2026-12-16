using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Testing;

namespace Numos.Solvers.Tests.Displacement;

/// <summary>
///     Covers the transport stages after classification edits that displace gas. The tests check the totals over many
///     door cycles, the void share, and a large region pushed into a thin rim. They also check determinism with
///     displacement in the recording, and the static-chunk skip.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class GasDisplacementStageTests
{
    [TearDown]
    public void RestoreSwitches()
    {
        EulerFlowSolver.SkipStaticChunks = true;
    }

    private const int TickRate = 60;
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;
    private const float UnitFraction = 0.01f;
    private const int Cycles = 200;
    private const int TicksPerPhase = 6;

    // The room: two 8x8x4 chunks side by side in x, with a one-voxel solid shell around the 16x8x4 box, so the air
    // inside is 14x6x2 = 168 voxels. The door sits on the chunk edge, so its gas lands in both chunks.
    private static readonly Int3 RoomChunk = new(8, 8, 4);
    private static readonly Int3 RoomMax = new(15, 7, 3);
    private const int RoomAir = 14 * 6 * 2;
    private static readonly Int3 Door = new(7, 3, 1);

    public static IEnumerable<TestCaseData> Layouts()
    {
        yield return new TestCaseData(NumosLayouts.Euler).SetArgDisplayNames("euler");
        yield return new TestCaseData(NumosLayouts.Legacy).SetArgDisplayNames("legacy");
    }

    /// <summary>
    ///     A door voxel that closes with <see cref="GasDisplacement.Displace" /> 200 times keeps the room's moles and
    ///     energy. The same cycle with <see cref="GasDisplacement.Delete" /> drains the room.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Each stored value is a float, so every write of a voxel can round it by half an ulp, a relative
    ///         <c>2^-24</c>. A sum over voxels drifts by at most that much per pass that rewrites every voxel. The run
    ///         has at most one such pass per tick for each stage in the layout, plus one per edit. The bound is thus
    ///         <c>(stages · ticks + edits) · 2^-24</c> relative. The rounding of independent voxels mostly cancels, so
    ///         the measured drift stays far below it.
    ///     </para>
    ///     <para>
    ///         Under Euler a closing door also drops the momentum of its gas, and the receivers keep their momentum
    ///         while their mass grows. That kinetic energy leaves the room by design, so the energy check adds back
    ///         the kinetic energy that each edit removed.
    ///     </para>
    /// </remarks>
    [TestCaseSource(nameof(Layouts))]
    public void DoorCycling_DisplaceConservesTheRoom_DeleteDrainsIt(AtmosSolverLayout layout)
    {
        var displace = RunDoorCycles(layout, GasDisplacement.Displace);
        var delete = RunDoorCycles(layout, GasDisplacement.Delete);

        double bound = (layout.Stages.Count * (double)displace.Ticks + 2 * Cycles) * Math.Pow(2, -24);
        TestContext.Out.WriteLine(
            $"{layout.Name} displace: air drift {displace.AirDrift:E2}, unit drift {displace.UnitDrift:E2}, " +
            $"energy drift {displace.EnergyDrift:E2}, kinetic dropped {displace.KineticDropped:E2}, " +
            $"worst edit {displace.WorstEdit:E2}, max pressure {displace.MaxPressure / Atmosphere:F3} atm, " +
            $"repairs {displace.Repairs}; bound {bound:E2}");

        TestContext.Out.WriteLine(
            $"{layout.Name} delete: air kept {1d + delete.AirDrift:F4}, unit kept {1d + delete.UnitDrift:F4}, " +
            $"energy kept {1d + delete.EnergyDrift:F4}, max pressure {delete.MaxPressure / Atmosphere:F3} atm, " +
            $"repairs {delete.Repairs}");

        Assert.Multiple(() =>
        {
            Assert.That(Math.Abs(displace.AirDrift), Is.LessThan(bound), "air");
            Assert.That(Math.Abs(displace.UnitDrift), Is.LessThan(bound), "unit gas");
            Assert.That(Math.Abs(displace.EnergyDrift), Is.LessThan(bound), "energy, dropped kinetic energy added back");
            Assert.That(displace.WorstEdit, Is.LessThan(1e-6), "moles and internal energy across one edit");
            Assert.That(displace.MaxPressure, Is.LessThan(2f * Atmosphere), "pressure");
            Assert.That(displace.Repairs, Is.Zero, "euler-flow repairs");
            Assert.That(delete.AirDrift, Is.LessThan(-0.3), "Delete drains the air");
            Assert.That(delete.UnitDrift, Is.LessThan(-0.3), "Delete drains the unit gas");
        });
    }

    /// <summary>
    ///     A closing voxel with one void neighbour and three air neighbours vents a quarter of its gas and of its
    ///     internal energy. The rest stays in the chunk.
    /// </summary>
    [Test]
    public void ClosingNextToVoid_VentsTheVoidShare()
    {
        var config = EulerSetup.CreateConfig();
        using var simulation = new AtmosSimulation(config, 4, 4, 1, NumosLayouts.Euler, TickRate);
        var chunk = SimSetup.CreateOpenChunk(simulation, Int3.Zero);
        simulation.SetVoxelClassification(chunk, 0, 1, 0, VoxelClassification.RoomVoid);
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            if (x == 0 && y == 1)
                continue;

            float temperature = 280f + 5f * x + 3f * y;
            simulation.AddGasToVoxel(chunk, x, y, 0, EulerSetup.AirGasName, 30f + x + 2f * y, temperature);
            simulation.AddGasToVoxel(chunk, x, y, 0, EulerSetup.UnitGasName, 1f + 0.5f * x, temperature);
        }

        double sourceAir = Moles(simulation.GetChunkSnapshot(chunk), EulerSetup.AirGasId, Index(1, 1));
        double sourceUnit = Moles(simulation.GetChunkSnapshot(chunk), EulerSetup.UnitGasId, Index(1, 1));
        double sourceEnergy = VoxelEnergy(config, simulation.GetChunkSnapshot(chunk), Index(1, 1));
        var before = Totals(config, simulation, euler: false);

        simulation.SetVoxelClassification(chunk, 1, 1, 0, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        var after = Totals(config, simulation, euler: false);
        Assert.Multiple(() =>
        {
            Assert.That(after.Air, Is.EqualTo(before.Air - sourceAir / 4d).Within(before.Air * 1e-6));
            Assert.That(after.Unit, Is.EqualTo(before.Unit - sourceUnit / 4d).Within(before.Unit * 1e-6));
            Assert.That(after.Energy, Is.EqualTo(before.Energy - sourceEnergy / 4d).Within(before.Energy * 1e-6));
        });
    }

    /// <summary>
    ///     A box edit fills 140 voxels of a 14x14 room at once. It pushes their gas into the 14 voxels of the column
    ///     beside it, an 11-fold pressure step. The stages spread it over the 56 voxels left without a repair and
    ///     without losing gas.
    /// </summary>
    /// <remarks>
    ///     Euler evens the pressure out within a fraction of a second. Legacy bulk flow moves a fixed fraction of each
    ///     face difference per run, so after 3 s its spread is still about a tenth.
    /// </remarks>
    [TestCaseSource(nameof(Layouts))]
    public void LargeRegionIntoThinRim_SettlesWithoutRepairs(AtmosSolverLayout layout)
    {
        bool euler = layout == NumosLayouts.Euler;
        var config = EulerSetup.CreateConfig();
        using var simulation = new AtmosSimulation(config, 16, 16, 1, layout, TickRate);
        DisableHeatStages(simulation.World);
        var chunk = SimSetup.CreateOpenChunk(simulation, Int3.Zero);
        SolidShell(simulation, new Int3(15, 15, 0), flat: true);
        Fill(simulation);
        var before = Totals(config, simulation, euler);

        simulation.EditVoxelBox(
            new Int3(1, 1, 0),
            new Int3(10, 14, 0),
            new AtmosVoxelBoxEdit
            {
                Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace
            });

        var (_, startMax, startSpread) = Spread(simulation.GetChunkSnapshot(chunk));
        double settleSeconds = double.NaN;
        long repairs = 0;
        double spread = startSpread;
        bool finite = true;
        const int seconds = 3;
        for (int tick = 1; tick <= seconds * TickRate; tick++)
        {
            simulation.Tick();
            repairs += Repairs(simulation);
            var snapshot = simulation.GetChunkSnapshot(chunk);
            finite &= snapshot.TotalPressure.All(float.IsFinite);
            (_, _, spread) = Spread(snapshot);
            if (spread < 0.01 && double.IsNaN(settleSeconds))
                settleSeconds = tick / (double)TickRate;
        }

        var after = Totals(config, simulation, euler);
        double airDrift = after.Air / before.Air - 1d;
        double unitDrift = after.Unit / before.Unit - 1d;
        double energyDrift = after.Energy / before.Energy - 1d;
        TestContext.Out.WriteLine(
            $"{layout.Name}: step {startMax / Atmosphere:F2} atm, spread {startSpread:F3} -> {spread:E2}, " +
            $"under 1% after {settleSeconds} s, air drift {airDrift:E2}, unit drift {unitDrift:E2}, " +
            $"energy drift {energyDrift:E2}, repairs {repairs}");

        Assert.Multiple(() =>
        {
            Assert.That(startMax, Is.GreaterThan(5f * Atmosphere), "pressure step");
            Assert.That(finite, Is.True, "finite pressure");
            Assert.That(repairs, Is.Zero, "euler-flow repairs");
            Assert.That(Math.Abs(airDrift), Is.LessThan(1e-4), "air");
            Assert.That(Math.Abs(unitDrift), Is.LessThan(1e-4), "unit gas");
            Assert.That(Math.Abs(energyDrift), Is.LessThan(1e-4), "energy");
            Assert.That(spread, Is.LessThan(euler ? 0.01 : 0.2), "pressure spread at the end");
        });
    }

    /// <summary>
    ///     A recording with displacing voxel and box edits replays to the same bits through the save and load and the
    ///     checkpoints that <see cref="AtmosReplayCheck" /> runs. It also replays to the same bits with one worker and
    ///     with tiles forced.
    /// </summary>
    [TestCaseSource(nameof(Layouts))]
    public void DisplacingEdits_ReplayBitExact(AtmosSolverLayout layout)
    {
        var result = AtmosReplayCheck.Run(
            () =>
            {
                var world = new AtmosWorld(EulerSetup.CreateConfig(), layout, TickRate);
                CreateRoom(world.CreateSimulation(RoomChunk.X, RoomChunk.Y, RoomChunk.Z));
                return world;
            },
            EditDoorAndBox,
            120,
            new AtmosReplayCheckOptions { WorkerCounts = [1, 1 << 16] });

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => $"{result}");
            Assert.That(result.Skipped, Is.Empty);
        });
    }

    /// <summary>
    ///     The static-chunk skip changes no bit when a displacing edit deposits gas into chunks the skip passes
    ///     over. One chunk far from the edit carries a pressure bump, so the world is never wholly static.
    /// </summary>
    [Test]
    public void DisplacingIntoStaticChunks_SkipChangesNoBit()
    {
        using var skipping = CreateLine();
        using var sweeping = CreateLine();
        int skippedTotal = 0;
        for (int tick = 1; tick <= 40; tick++)
        {
            foreach (var simulation in new[] { skipping, sweeping })
                EditLine(simulation, tick);

            EulerFlowSolver.SkipStaticChunks = true;
            EulerFlowSolver.LastSkippedCount = 0;
            skipping.Tick();
            skippedTotal += EulerFlowSolver.LastSkippedCount;
            EulerFlowSolver.SkipStaticChunks = false;
            sweeping.Tick();
            Assert.That(
                skipping.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(sweeping.CaptureCheckpoint().ComputeStateHash()),
                $"state hash, tick {tick}");
        }

        TestContext.Out.WriteLine($"chunks skipped over 40 ticks: {skippedTotal}");
        Assert.That(skippedTotal, Is.Positive, "the comparison skipped nothing");
    }

    private static (double AirDrift, double UnitDrift, double EnergyDrift, double KineticDropped, double WorstEdit,
        float MaxPressure, long Repairs, int Ticks) RunDoorCycles(AtmosSolverLayout layout, GasDisplacement mode)
    {
        bool euler = layout == NumosLayouts.Euler;
        var config = EulerSetup.CreateConfig();
        using var world = new AtmosWorld(config, layout, TickRate);
        DisableHeatStages(world);
        var simulation = world.CreateSimulation(RoomChunk.X, RoomChunk.Y, RoomChunk.Z);
        CreateRoom(simulation);
        var door = new AtmosChunkHandle(Int3.Zero);
        var start = Totals(config, simulation, euler);
        double kineticDropped = 0d;
        double worstEdit = 0d;
        float maxPressure = 0f;
        long repairs = 0;
        int ticks = 0;
        for (int cycle = 0; cycle < Cycles; cycle++)
        {
            var before = Totals(config, simulation, euler);
            simulation.SetVoxelClassification(door, Door.X, Door.Y, Door.Z, VoxelClassification.RoomSolid, mode);
            var after = Totals(config, simulation, euler);
            kineticDropped += before.Energy - before.Thermal - (after.Energy - after.Thermal);
            worstEdit = Math.Max(worstEdit, Math.Abs(after.Air / before.Air - 1d));
            worstEdit = Math.Max(worstEdit, Math.Abs(after.Unit / before.Unit - 1d));
            worstEdit = Math.Max(worstEdit, Math.Abs(after.Thermal / before.Thermal - 1d));
            Run(TicksPerPhase);

            simulation.SetVoxelClassification(door, Door.X, Door.Y, Door.Z, new VoxelClassification(SimSetup.RoomId));
            Run(TicksPerPhase);
        }

        var end = Totals(config, simulation, euler);
        return (end.Air / start.Air - 1d, end.Unit / start.Unit - 1d,
            (end.Energy + kineticDropped) / start.Energy - 1d, kineticDropped / start.Energy, worstEdit,
            maxPressure, repairs, ticks);

        void Run(int count)
        {
            for (int tick = 0; tick < count; tick++)
            {
                world.Tick();
                ticks++;
                repairs += Repairs(simulation);
                foreach (var chunk in simulation.GetChunkHandles())
                {
                    foreach (float pressure in simulation.GetChunkSnapshot(chunk).TotalPressure)
                        maxPressure = float.IsFinite(pressure) ? Math.Max(maxPressure, pressure) : float.PositiveInfinity;
                }
            }
        }
    }

    /// <summary>
    ///     Builds the two-chunk room and fills its air with <see cref="Atmosphere" /> at <see cref="Temperature" />.
    /// </summary>
    private static void CreateRoom(AtmosSimulation simulation)
    {
        SimSetup.CreateOpenChunk(simulation, Int3.Zero);
        SimSetup.CreateOpenChunk(simulation, Int3.PosX);
        SolidShell(simulation, RoomMax, flat: false);
        Fill(simulation);
    }

    private static void SolidShell(AtmosSimulation simulation, Int3 max, bool flat)
    {
        var solid = new AtmosVoxelBoxEdit { Classification = VoxelClassification.RoomSolid };
        simulation.EditVoxelBox(Int3.Zero, max with { X = 0 }, solid);
        simulation.EditVoxelBox(max with { X = max.X }, max, solid);
        simulation.EditVoxelBox(Int3.Zero, max with { Y = 0 }, solid);
        simulation.EditVoxelBox(new Int3(0, max.Y, 0), max, solid);
        if (flat)
            return;

        simulation.EditVoxelBox(Int3.Zero, max with { Z = 0 }, solid);
        simulation.EditVoxelBox(new Int3(0, 0, max.Z), max, solid);
    }

    private static void Fill(AtmosSimulation simulation)
    {
        float total = EulerSetup.MolesFor(EulerSetup.CreateConfig(), Atmosphere, Temperature);
        foreach (var chunk in simulation.GetChunkHandles())
        {
            var snapshot = simulation.GetChunkSnapshot(chunk);
            for (int voxel = 0; voxel < snapshot.VoxelRoomMap.Length; voxel++)
            {
                int room = snapshot.VoxelRoomMap[voxel];
                if (room == VoxelClassification.RoomSolid || room == VoxelClassification.RoomVoid)
                    continue;

                simulation.AddGasToVoxel(chunk, (ushort)voxel, EulerSetup.AirGasId, (1f - UnitFraction) * total, Temperature);
                simulation.AddGasToVoxel(chunk, (ushort)voxel, EulerSetup.UnitGasId, UnitFraction * total, Temperature);
            }
        }
    }

    private static void DisableHeatStages(AtmosWorld world)
    {
        world.Solvers.SetEnabled(NumosStages.Thermodynamics, false);
        world.Solvers.SetEnabled(NumosStages.GasReactions, false);
    }

    private static void EditDoorAndBox(AtmosWorld world, long tick)
    {
        var simulation = world.Simulations[0];
        var door = new AtmosChunkHandle(Int3.Zero);
        switch (tick % 40)
        {
            case 5:
                simulation.SetVoxelClassification(
                    door,
                    Door.X,
                    Door.Y,
                    Door.Z,
                    VoxelClassification.RoomSolid,
                    GasDisplacement.Displace);

                break;
            case 15:
                simulation.SetVoxelClassification(door, Door.X, Door.Y, Door.Z, new VoxelClassification(SimSetup.RoomId));
                break;
            case 20:
                simulation.EditVoxelBox(
                    new Int3(6, 2, 1),
                    new Int3(9, 4, 2),
                    new AtmosVoxelBoxEdit
                    {
                        Classification = VoxelClassification.RoomSolid, Displacement = GasDisplacement.Displace
                    });

                break;
            case 30:
                simulation.EditVoxelBox(
                    new Int3(6, 2, 1),
                    new Int3(9, 4, 2),
                    new AtmosVoxelBoxEdit { Classification = new VoxelClassification(SimSetup.RoomId) });

                break;
        }
    }

    // Six flat 8x8 chunks in a line at ambient pressure. Chunk 5 has a +50% block in its middle. The substep cap keeps
    // the reach of each call to one chunk. As a result, the skip passes over the chunks around the door on the edge of
    // chunks 0 and 1.
    private static AtmosSimulation CreateLine()
    {
        var config = EulerSetup.CreateConfig(new EulerFlowConfig { MaxSubstepsPerSecond = 320 });
        var simulation = new AtmosSimulation(config, 8, 8, 1, NumosLayouts.Euler, TickRate);
        for (int x = 0; x < 6; x++)
            SimSetup.CreateOpenChunk(simulation, new Int3(x, 0, 0));

        Fill(simulation);
        var disturbed = new AtmosChunkHandle(new Int3(5, 0, 0));
        float extra = 0.5f * EulerSetup.MolesFor(config, Atmosphere, Temperature);
        for (int y = 3; y <= 4; y++)
        for (int x = 3; x <= 4; x++)
            simulation.AddGasToVoxel(disturbed, x, y, 0, EulerSetup.AirGasName, extra, Temperature);

        return simulation;
    }

    private static void EditLine(AtmosSimulation simulation, int tick)
    {
        var door = new AtmosChunkHandle(Int3.Zero);
        switch (tick)
        {
            case 5:
            case 25:
                simulation.SetVoxelClassification(door, 7, 4, 0, VoxelClassification.RoomSolid, GasDisplacement.Displace);
                break;
            case 15:
                simulation.SetVoxelClassification(door, 7, 4, 0, new VoxelClassification(SimSetup.RoomId));
                break;
        }
    }

    private static long Repairs(AtmosSimulation simulation)
    {
        var flow = simulation.GetLastFlowDiagnostics();
        return (long)flow.ClampedVelocityCount +
               flow.NegativeInternalEnergyCount +
               flow.NegativeMolesCount +
               flow.NonFiniteCellCount;
    }

    /// <summary>
    ///     The pressure of the air voxels of a chunk: the mean, the maximum, and <c>(max - min) / mean</c>.
    /// </summary>
    private static (double Mean, float Max, double Spread) Spread(in AtmosChunkSnapshot snapshot)
    {
        float min = float.PositiveInfinity;
        float max = 0f;
        double sum = 0d;
        int count = 0;
        for (int voxel = 0; voxel < snapshot.VoxelRoomMap.Length; voxel++)
        {
            int room = snapshot.VoxelRoomMap[voxel];
            if (room == VoxelClassification.RoomSolid || room == VoxelClassification.RoomVoid)
                continue;

            float pressure = snapshot.TotalPressure[voxel];
            min = Math.Min(min, pressure);
            max = Math.Max(max, pressure);
            sum += pressure;
            count++;
        }

        double mean = sum / count;
        return (mean, max, (max - min) / mean);
    }

    /// <summary>
    ///     Totals over every chunk in double. <c>Energy</c> adds the Euler kinetic energy to the internal energy
    ///     <c>Thermal</c> when <paramref name="euler" /> is set.
    /// </summary>
    private static (double Air, double Unit, double Thermal, double Energy) Totals(
        AtmosConfig config, AtmosSimulation simulation, bool euler)
    {
        double air = 0d;
        double unit = 0d;
        double thermal = 0d;
        double energy = 0d;
        foreach (var chunk in simulation.GetChunkHandles())
        {
            var snapshot = simulation.GetChunkSnapshot(chunk);
            foreach (var gas in snapshot.Gases)
            {
                double moles = 0d;
                foreach (float value in gas.Moles)
                    moles += value;

                if (gas.GasId == EulerSetup.AirGasId) air += moles;
                else unit += moles;
            }

            double chunkThermal = SimMetrics.TotalThermalEnergyPrecise(config, snapshot);
            thermal += chunkThermal;
            energy += euler ? EulerSetup.TotalEnergy(config, snapshot) : chunkThermal;
        }

        return (air, unit, thermal, energy);
    }

    private static double Moles(in AtmosChunkSnapshot snapshot, int gasId, int voxel)
    {
        return SimMetrics.Moles(snapshot, gasId, voxel);
    }

    private static double VoxelEnergy(
        AtmosConfig config, in AtmosChunkSnapshot snapshot, int voxel)
    {
        double energy = 0d;
        foreach (var gas in snapshot.Gases)
        {
            energy += (double)gas.Moles[voxel] *
                      config.GasRegistry[gas.GasId].MolarHeatCapacityAtConstantVolume *
                      snapshot.Temperature[voxel];
        }

        return energy;
    }

    private static int Index(int x, int y) => x + 4 * y;
}