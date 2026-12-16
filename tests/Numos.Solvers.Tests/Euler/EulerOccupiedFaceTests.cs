using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     Euler faces of voxels with occupied volume: the open fraction <c>o = min(s_a, s_b)</c> of a face, the
///     per-side normal momentum rate, and the shared-face rule across a chunk face.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class EulerOccupiedFaceTests
{
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;
    private const float AirGamma = 1.4f;

    public enum Occupancy
    {
        BothSides,
        LowerChunk,
        UpperChunk
    }

    public enum FaceAhead
    {
        SolidWalls,
        BlockedFace,
        Permeable,
        SleepingNeighbour,
        Void
    }

    public enum VectorScene
    {
        /// <summary>
        ///     Occupied voxels in the lower chunk only: inside, at the chunk face, and in some boundary rows.
        /// </summary>
        Scattered,

        /// <summary>
        ///     Occupied voxels in the upper chunk only, so its lower edge row faces a chunk without occupied volume.
        /// </summary>
        ScatteredInUpperChunk,

        /// <summary>
        ///     Occupied voxels on both sides of the chunk face, so each edge row reads the scales of both chunks.
        /// </summary>
        ScatteredInBothChunks,

        /// <summary>
        ///     Every voxel of the lower chunk is occupied, so each of its faces has <c>o &lt; 1</c>.
        /// </summary>
        EveryVoxel,

        /// <summary>
        ///     One occupied voxel at the chunk face.
        /// </summary>
        SingleVoxel
    }

    /// <summary>
    ///     Gas at rest at one pressure, with any densities and either sign of zero velocity, must get <c>p·A</c> from
    ///     every side and wall rate. One ulp more or less gives momentum to gas at rest, so an occupied room at rest
    ///     would start to move.
    /// </summary>
    [Test]
    public void ScaledRates_OfGasAtRest_HaveTheBitsOfAnOpenFace([Values] bool allMach)
    {
        float[] scales = [0.1f, 0.25f, 0.3f, 0.5f, 0.7f, 0.999f, 1f];
        float[] factors = [0.001f, 0.1f, 0.25f, 0.5f, 0.9f, 1f];
        float[] volumes = [1f, 2.5f, 3.375f, 15.625f, 8.314462f, 0.125f];
        float[] densityRatios = [1f, 0.25f, 3.7f];
        float[] velocities = [0f, -0f];
        var random = new Random(47);
        float[] pressures = new float[60];
        for (int index = 0; index < pressures.Length; index++)
            pressures[index] = (float)Math.Exp(random.NextDouble() * Math.Log(1e7));

        pressures[0] = Atmosphere;
        int checkedCount = 0;
        string? failure = null;
        foreach (float pressure in pressures)
        foreach (float ratio in densityRatios)
        foreach (float leftVelocity in velocities)
        foreach (float rightVelocity in velocities)
        {
            var left = Gas(1.2f, leftVelocity, pressure);
            var right = Gas(1.2f * ratio, rightVelocity, pressure);
            HllcFlux.Solve(in left, in right, allMach, out var flux);
            Assert.That(
                BitConverter.SingleToInt32Bits(flux.NormalMomentum),
                Is.EqualTo(BitConverter.SingleToInt32Bits(pressure)),
                $"the open flux at rest is p = {pressure}, density ratio {ratio}");

            foreach (float volume in volumes)
            {
                float edge = MathF.Cbrt(volume);
                float area = edge * edge;
                int expected = BitConverter.SingleToInt32Bits(pressure * area);
                foreach (float lowerScale in scales)
                {
                    HllcFlux.SolveWall(in left, true, out var wall);
                    Check(EulerSweep.WallNormalMomentum(wall.NormalMomentum, pressure, lowerScale, area), $"wall, s = {lowerScale}");
                    foreach (float upperScale in scales)
                    foreach (float factor in factors)
                    {
                        float openFraction = MathF.Min(lowerScale, upperScale);
                        float openArea = factor * openFraction * area;
                        string where = $"s = ({lowerScale}, {upperScale}), k = {factor}";
                        Check(
                            EulerSweep.SideNormalMomentum(
                                flux.NormalMomentum,
                                in left,
                                true,
                                factor,
                                lowerScale,
                                openFraction,
                                area,
                                openArea),
                            $"lower side, {where}");

                        Check(
                            EulerSweep.SideNormalMomentum(
                                flux.NormalMomentum,
                                in right,
                                false,
                                factor,
                                upperScale,
                                openFraction,
                                area,
                                openArea),
                            $"upper side, {where}");
                    }
                }

                void Check(float rate, string what)
                {
                    checkedCount++;
                    if (failure == null && BitConverter.SingleToInt32Bits(rate) != expected)
                        failure = $"{what}, A = {area}, p = {pressure}, density ratio {ratio}: {rate:R} against {pressure * area:R}";
                }
            }
        }

        Assert.That(failure, Is.Null);
        Assert.That(checkedCount, Is.GreaterThan(100000));
    }

    /// <summary>
    ///     The pressure step sends a wave through the chunk face, where voxels on one or both sides are partly
    ///     occupied. Each sweep calculates its side of the chunk face from the same <c>k</c> and <c>o</c>, so the split
    ///     run has the bits of the single chunk. On Y and Z the face rows of an unoccupied chunk next to an occupied one
    ///     must leave the vector edge-row path, or they would use the full open area.
    /// </summary>
    [Test]
    public void SplitRunWithOccupiedVoxels_IsBitwiseTheSingleChunk(
        [Values(0, 1, 2)] int axis, [Values] Occupancy occupancy, [Values] bool porous)
    {
        const int half = 4;
        const int cross = 8;
        var config = SimTestHelpers.CreateEulerConfig();
        var singleSize = Along(axis, 2 * half, cross, cross);
        var halfSize = Along(axis, half, cross, cross);
        using var single = SimTestHelpers.CreateEulerSimulation(config, singleSize.X, singleSize.Y, singleSize.Z, out var whole);
        using var split = SimTestHelpers.CreateEulerSimulation(config, halfSize.X, halfSize.Y, halfSize.Z, out var lower);
        var upper = SimTestHelpers.CreateOpenChunk(split, Along(axis, 1, 0, 0));

        foreach ((var simulation, bool isSplit) in new[] { (single, false), (split, true) })
        {
            (AtmosChunkHandle Chunk, Int3 Local) Locate(int along, int first, int second)
            {
                if (!isSplit)
                    return (whole, Along(axis, along, first, second));

                return (along < half ? lower : upper, Along(axis, along % half, first, second));
            }

            for (int along = 0; along < 2 * half; along++)
            for (int second = 0; second < cross; second++)
            for (int first = 0; first < cross; first++)
            {
                var (chunk, local) = Locate(along, first, second);
                float pressure = along < 2 ? 2f * Atmosphere : Atmosphere;
                simulation.AddGasToVoxel(
                    chunk,
                    local.X,
                    local.Y,
                    local.Z,
                    SimTestHelpers.EulerAirGasName,
                    SimTestHelpers.MolesFor(config, pressure, Temperature),
                    Temperature);

                if (along >= half && (first + second) % 3 == 0)
                {
                    simulation.AddGasToVoxel(
                        chunk,
                        local.X,
                        local.Y,
                        local.Z,
                        SimTestHelpers.EulerUnitGasName,
                        SimTestHelpers.MolesFor(config, 0.1f * Atmosphere, Temperature),
                        Temperature);
                }
            }

            for (int along = 0; along < 2 * half; along++)
            for (int second = 0; second < cross; second++)
            for (int first = 0; first < cross; first++)
            {
                bool occupied = occupancy switch
                {
                    Occupancy.LowerChunk => along < half,
                    Occupancy.UpperChunk => along >= half,
                    _ => true
                };

                bool atFace = along == half - 1 || along == half;
                bool interior = along == 1 || along == 2 * half - 2;
                if (!occupied || !(atFace || interior) || (first + 2 * second + along) % 4 == 0)
                    continue;

                var (chunk, local) = Locate(along, first, second);
                float scale = 0.25f + 0.125f * ((first + 3 * second + along) % 6);
                simulation.SetVoxelGasVolume(chunk, local.X, local.Y, local.Z, scale * config.VoxelVolume, GasVolumeMode.Delete);
            }

            if (!porous)
                continue;

            for (int second = 0; second < cross; second++)
            for (int first = 0; first < cross; first += 2)
            {
                foreach (int along in new[] { half - 1, half })
                {
                    var (chunk, local) = Locate(along, first, second);
                    simulation.SetVoxelPermeability(chunk, local.X, local.Y, local.Z, 0.5f);
                }
            }
        }

        for (int tick = 1; tick <= 5; tick++)
        {
            single.Tick();
            split.Tick();
            if (tick != 1 && tick != 5)
                continue;

            Assert.That(split.GetLastFlowDiagnostics(), Is.EqualTo(single.GetLastFlowDiagnostics()), $"diagnostics after tick {tick}");
            var expected = single.GetChunkSnapshot(whole);
            AtmosChunkSnapshot[] actual = [split.GetChunkSnapshot(lower), split.GetChunkSnapshot(upper)];
            (float[] X, float[] Y, float[] Z) expectedVelocity = expected.Velocity();
            (float[] X, float[] Y, float[] Z) lowerVelocity = actual[0].Velocity();
            (float[] X, float[] Y, float[] Z) upperVelocity = actual[1].Velocity();
            string? failure = null;
            for (int along = 0; along < 2 * half && failure == null; along++)
            for (int second = 0; second < cross; second++)
            for (int first = 0; first < cross; first++)
            {
                var position = Along(axis, along, first, second);
                var local = Along(axis, along % half, first, second);
                int expectedIndex = SimTestHelpers.Index(position.X, position.Y, position.Z, singleSize.X, singleSize.Y);
                int actualIndex = SimTestHelpers.Index(local.X, local.Y, local.Z, halfSize.X, halfSize.Y);
                var side = actual[along < half ? 0 : 1];
                (float[] X, float[] Y, float[] Z) sideVelocity = along < half ? lowerVelocity : upperVelocity;
                float[] values =
                [
                    SimTestHelpers.Moles(expected, SimTestHelpers.EulerAirGasId, expectedIndex),
                    SimTestHelpers.Moles(side, SimTestHelpers.EulerAirGasId, actualIndex),
                    SimTestHelpers.Moles(expected, SimTestHelpers.EulerUnitGasId, expectedIndex),
                    SimTestHelpers.Moles(side, SimTestHelpers.EulerUnitGasId, actualIndex),
                    expected.Temperature[expectedIndex], side.Temperature[actualIndex],
                    expected.TotalPressure[expectedIndex], side.TotalPressure[actualIndex],
                    expectedVelocity.X[expectedIndex], sideVelocity.X[actualIndex],
                    expectedVelocity.Y[expectedIndex], sideVelocity.Y[actualIndex],
                    expectedVelocity.Z[expectedIndex], sideVelocity.Z[actualIndex]
                ];

                for (int field = 0; field < values.Length; field += 2)
                {
                    if (!SameBits(values[field], values[field + 1]))
                    {
                        failure =
                            $"field {field / 2} at {position} after tick {tick}: expected {values[field]:R}, actual {values[field + 1]:R}";

                        break;
                    }
                }
            }

            Assert.That(failure, Is.Null);
        }
    }

    /// <summary>
    ///     The partly occupied voxel has a solid voxel on each face, so its open fraction reaches no face of the
    ///     other voxels. Its chunk takes the scalar face path and the plain chunk the vector one. Every other voxel
    ///     must still get the bits of the plain chunk. Delete keeps the sealed voxel's pressure and temperature, so
    ///     its signal speed and the substeps of both runs match.
    /// </summary>
    [Test]
    public void SealedOccupiedVoxel_LeavesTheRestOfTheChunkAtTheBitsOfAPlainChunk()
    {
        Int3 size = new(8, 6, 6);
        Int3 sealedAt = new(4, 3, 3);
        int sealedVoxel = SimTestHelpers.Index(sealedAt.X, sealedAt.Y, sealedAt.Z, size.X, size.Y);
        using var plainSimulation = CreateSealedScene(size, sealedAt, false, out var plainChunk);
        using var occupiedSimulation = CreateSealedScene(size, sealedAt, true, out var occupiedChunk);
        for (int tick = 1; tick <= 3; tick++)
        {
            plainSimulation.Tick();
            occupiedSimulation.Tick();
            Assert.That(
                occupiedSimulation.GetLastFlowDiagnostics(),
                Is.EqualTo(plainSimulation.GetLastFlowDiagnostics()),
                $"diagnostics after tick {tick}");
        }

        var plain = plainSimulation.GetChunkSnapshot(plainChunk);
        var occupied = occupiedSimulation.GetChunkSnapshot(occupiedChunk);
        (float[] X, float[] Y, float[] Z) plainMomentum = plain.Momentum();
        (float[] X, float[] Y, float[] Z) occupiedMomentum = occupied.Momentum();
        string? failure = null;
        for (int voxel = 0; voxel < size.X * size.Y * size.Z && failure == null; voxel++)
        {
            if (voxel == sealedVoxel)
                continue;

            float[] values =
            [
                SimTestHelpers.Moles(plain, SimTestHelpers.EulerAirGasId, voxel),
                SimTestHelpers.Moles(occupied, SimTestHelpers.EulerAirGasId, voxel),
                plain.Temperature[voxel], occupied.Temperature[voxel],
                plainMomentum.X[voxel], occupiedMomentum.X[voxel],
                plainMomentum.Y[voxel], occupiedMomentum.Y[voxel],
                plainMomentum.Z[voxel], occupiedMomentum.Z[voxel]
            ];

            for (int field = 0; field < values.Length; field += 2)
            {
                if (!SameBits(values[field], values[field + 1]))
                    failure = $"field {field / 2} at voxel {voxel}: expected {values[field]:R}, actual {values[field + 1]:R}";
            }
        }

        Assert.That(plainSimulation.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0), "the stage sweeps");
        Assert.That(failure, Is.Null);
    }

    /// <summary>
    ///     The face cells of both chunks match in pressure, so the pre-pass leaves the sleeping neighbour asleep. The
    ///     pressure step deeper in the source chunk reaches the chunk face during the call and wakes it there. Both
    ///     sides of the chunk face are partly occupied, so the woken chunk's open fractions must be ready before the
    ///     next sweep of the source reads them, or the two sides would move different amounts of gas.
    /// </summary>
    [Test]
    public void OccupiedChunkFace_ConservesMolesAndEnergy([Values] bool neighbourAsleep)
    {
        const int size = 4;
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, size, size, size, out var source);
        var target = SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX);
        foreach (var chunk in new[] { source, target })
        {
            for (int z = 0; z < size; z++)
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float pressure = chunk == source && x == 0 ? 3f * Atmosphere : Atmosphere;
                simulation.AddGasToVoxel(
                    chunk,
                    x,
                    y,
                    z,
                    SimTestHelpers.EulerAirGasName,
                    SimTestHelpers.MolesFor(config, pressure, Temperature),
                    Temperature);
            }
        }

        for (int z = 0; z < size; z++)
        for (int y = 0; y < size; y++)
        {
            float sourceScale = 0.25f + 0.25f * ((y + z) % 3);
            float targetScale = 0.3f + 0.2f * ((y + 2 * z) % 4);
            simulation.SetVoxelGasVolume(source, size - 1, y, z, sourceScale * config.VoxelVolume, GasVolumeMode.Delete);
            simulation.SetVoxelGasVolume(target, 0, y, z, targetScale * config.VoxelVolume, GasVolumeMode.Delete);
        }

        if (neighbourAsleep)
        {
            simulation.SleepChunk(target);
            Assert.That(simulation.GetChunkSnapshot(target).IsAwake, Is.False);
        }

        double targetMoles = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(target));
        double moles = TotalMoles(simulation, source, target);
        double energy = TotalEnergy(config, simulation, source, target);
        simulation.Tick();

        var after = simulation.GetChunkSnapshot(target);
        TestContext.Out.WriteLine(
            $"target: {targetMoles:F5} -> {SimTestHelpers.TotalMoles(after):F5} mol, {simulation.GetLastFlowDiagnostics()}");

        Assert.Multiple(() =>
        {
            Assert.That(after.IsAwake, Is.True, "the neighbour is awake");
            Assert.That(SimTestHelpers.TotalMoles(after), Is.GreaterThan(targetMoles + 0.01d), "gas crosses the face");
            Assert.That(simulation.GetLastFlowDiagnostics().NegativeMolesCount, Is.Zero);
            Assert.That(TotalMoles(simulation, source, target), Is.EqualTo(moles).Within(1e-4).Percent, "moles");
            Assert.That(TotalEnergy(config, simulation, source, target), Is.EqualTo(energy).Within(1e-4).Percent, "energy");
        });
    }

    /// <summary>
    ///     A voxel with a tenth of the gas volume starts at 5 m/s toward a face that stops or slows the gas, or toward
    ///     space. The stage steps at the Courant limit of a full voxel. The velocity area of each face is at most
    ///     <c>s·A</c>, so the wall rate brakes the small cell no harder than a full one. A wall rate on the full face
    ///     area would brake it ten times too hard, and the cell would ring or blow up. The tube that faces space drains
    ///     through the open tenth of the face, so that case runs until the tube is empty.
    /// </summary>
    [Test]
    public void TenthGasVolumeMovingIntoAFace_SettlesWithoutRepairs([Values] FaceAhead face)
    {
        const int length = 4;
        const float share = 0.1f;
        const float speed = 5f;
        int ticks = face == FaceAhead.Void ? 400 : 100;
        var config = SimTestHelpers.CreateEulerConfig();
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, length, 1, 1, out var chunk);
        AtmosChunkHandle[] chunks = face == FaceAhead.SleepingNeighbour
            ? [chunk, SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX)]
            : [chunk];

        int occupied = face == FaceAhead.SleepingNeighbour ? length - 1 : 2;
        if (face == FaceAhead.SolidWalls)
        {
            simulation.SetVoxelClassification(chunk, occupied - 1, 0, 0, new VoxelClassification(VoxelClassification.RoomSolid));
            simulation.SetVoxelClassification(chunk, occupied + 1, 0, 0, new VoxelClassification(VoxelClassification.RoomSolid));
        }
        else if (face == FaceAhead.Void)
            simulation.SetVoxelClassification(chunk, occupied + 1, 0, 0, new VoxelClassification(VoxelClassification.RoomVoid));

        float moles = SimTestHelpers.MolesFor(config, Atmosphere, Temperature);
        foreach (var handle in chunks)
        {
            for (int x = 0; x < length; x++)
            {
                if (simulation.GetVoxelSnapshot(handle, (ushort)x).RoomId is VoxelClassification.RoomSolid
                    or VoxelClassification.RoomVoid)
                    continue;

                simulation.AddGasToVoxel(handle, x, 0, 0, SimTestHelpers.EulerAirGasName, moles, Temperature);
            }
        }

        simulation.SetVoxelGasVolume(chunk, occupied, 0, 0, share * config.VoxelVolume, GasVolumeMode.Delete);
        if (face == FaceAhead.BlockedFace)
            simulation.SetVoxelBlockedFaces(chunk, occupied, 0, 0, VoxelFaces.PosX);
        else if (face == FaceAhead.Permeable)
            simulation.SetVoxelPermeability(chunk, occupied, 0, 0, 0.1f);

        float mass = SimTestHelpers.Moles(simulation.GetChunkSnapshot(chunk), SimTestHelpers.EulerAirGasId, occupied) *
                     SimTestHelpers.EulerAirMolarMass;

        EulerSetup.SetMomentum(simulation, chunk, occupied, 0, 0, speed * mass, 0f, 0f);
        if (face == FaceAhead.SleepingNeighbour)
        {
            simulation.SleepChunk(chunks[1]);
            Assert.That(simulation.GetChunkSnapshot(chunks[1]).IsAwake, Is.False);
        }

        Assert.That(EulerSetup.Velocity(simulation, chunk, occupied, 0, 0).X, Is.EqualTo(speed).Within(1e-4f));
        int repairs = 0;
        int substeps = 0;
        float largestCourant = 0f;
        for (int tick = 0; tick < ticks; tick++)
        {
            simulation.Tick();
            var flow = simulation.GetLastFlowDiagnostics();
            repairs += flow.ClampedVelocityCount +
                       flow.NegativeInternalEnergyCount +
                       flow.NegativeMolesCount +
                       flow.NonFiniteCellCount;

            substeps += flow.Substeps;
            largestCourant = MathF.Max(largestCourant, flow.MaxCourantNumber);
            if (tick is 0 or 19)
                TestContext.Out.WriteLine($"tick {tick + 1}: largest speed {LargestSpeed(simulation, chunks):G4} m/s, {flow}");
        }

        TestContext.Out.WriteLine($"{substeps} substeps, largest Courant number {largestCourant}, {repairs} repairs");
        Assert.Multiple(() =>
        {
            Assert.That(repairs, Is.Zero, "repairs");
            Assert.That(LargestSpeed(simulation, chunks), Is.LessThan(new EulerFlowConfig().VelocityFloor), "speed");
            foreach (var handle in chunks)
            {
                var after = simulation.GetChunkSnapshot(handle);
                for (int x = 0; x < length; x++)
                {
                    float gas = SimTestHelpers.Moles(after, SimTestHelpers.EulerAirGasId, x);
                    Assert.That(float.IsFinite(gas) && gas >= 0f, Is.True, $"moles at {x}: {gas}");
                    Assert.That(float.IsFinite(after.TotalPressure[x]) && after.TotalPressure[x] >= 0f, Is.True, $"pressure at {x}");
                    Assert.That(float.IsFinite(after.Temperature[x]) && after.Temperature[x] >= 0f, Is.True, $"temperature at {x}");
                }
            }
        });
    }

    /// <summary>
    ///     An occupied chunk gives each face between two of its air voxels, and each boundary row that is all air next
    ///     to an active neighbour, to the vector kernel. Faces to a wall, a void, or an inactive neighbour take the
    ///     scalar path. Run with the vector kernel off, every face takes the scalar path, and the bits must be the same
    ///     each tick. A vector face that used the full face for an occupied voxel, gave both cells the lower cell's
    ///     normal momentum rate, or read the scales of the wrong chunk in an edge row would break this.
    /// </summary>
    [Test]
    public void OccupiedChunk_GivesTheSameBitsWithAndWithoutTheVectorFaces(
        [Values(0, 1, 2)] int axis, [Values] VectorScene scene)
    {
        Assume.That(HllcFluxVector.Enabled, "No vector hardware: every face takes the scalar path.");
        const int length = 8;
        const int cross = 8;
        var config = SimTestHelpers.CreateEulerConfig();
        config.VoxelVolume = 2.5f;
        var size = Along(axis, length, cross, cross);
        using var vector = SimTestHelpers.CreateEulerSimulation(config, size.X, size.Y, size.Z, out var vectorLower);
        using var scalar = SimTestHelpers.CreateEulerSimulation(config, size.X, size.Y, size.Z, out var scalarLower);
        var vectorUpper = SimTestHelpers.CreateOpenChunk(vector, Along(axis, 1, 0, 0));
        var scalarUpper = SimTestHelpers.CreateOpenChunk(scalar, Along(axis, 1, 0, 0));
        foreach (var (simulation, lower, upper) in
                 new[] { (vector, vectorLower, vectorUpper), (scalar, scalarLower, scalarUpper) })
        {
            for (int along = 0; along < 2 * length; along++)
            for (int second = 0; second < cross; second++)
            for (int first = 0; first < cross; first++)
            {
                var chunk = along < length ? lower : upper;
                var local = Along(axis, along % length, first, second);
                float pressure = Atmosphere * (along < 3 ? 2f : 1f) * (1f + 0.125f * ((first + 2 * second) % 3));
                simulation.AddGasToVoxel(
                    chunk,
                    local.X,
                    local.Y,
                    local.Z,
                    SimTestHelpers.EulerAirGasName,
                    SimTestHelpers.MolesFor(config, pressure, Temperature),
                    Temperature);

                if ((first + second + along) % 4 == 1)
                {
                    simulation.AddGasToVoxel(
                        chunk,
                        local.X,
                        local.Y,
                        local.Z,
                        SimTestHelpers.EulerUnitGasName,
                        SimTestHelpers.MolesFor(config, 0.2f * Atmosphere, Temperature),
                        1.5f * Temperature);
                }

                if (!IsOccupied(scene, along, first, second))
                    continue;

                float scale = 0.25f + 0.125f * ((first + 3 * second + along) % 6);
                simulation.SetVoxelGasVolume(chunk, local.X, local.Y, local.Z, scale * config.VoxelVolume, GasVolumeMode.Delete);
            }
        }

        bool saved = HllcFluxVector.Enabled;
        try
        {
            for (int tick = 1; tick <= 4; tick++)
            {
                HllcFluxVector.Enabled = true;
                vector.Tick();
                HllcFluxVector.Enabled = false;
                scalar.Tick();
                Assert.That(
                    vector.GetLastFlowDiagnostics(),
                    Is.EqualTo(scalar.GetLastFlowDiagnostics()),
                    $"diagnostics after tick {tick}");

                Assert.That(scalar.GetLastFlowDiagnostics().Substeps, Is.GreaterThan(0), "the stage sweeps");
                foreach (var (vectorChunk, scalarChunk) in
                         new[] { (vectorLower, scalarLower), (vectorUpper, scalarUpper) })
                {
                    Assert.That(
                        FirstDifference(vector.GetChunkSnapshot(vectorChunk), scalar.GetChunkSnapshot(scalarChunk)),
                        Is.Null,
                        $"tick {tick}");
                }
            }
        }
        finally
        {
            HllcFluxVector.Enabled = saved;
        }
    }

    private static bool IsOccupied(VectorScene scene, int along, int first, int second)
    {
        const int length = 8;
        bool lowerChunk = along < length;
        return scene switch
        {
            VectorScene.EveryVoxel => lowerChunk,
            VectorScene.SingleVoxel => along == length - 1 && first == 3 && second == 5,
            VectorScene.Scattered => lowerChunk && ScatteredAt(along, first, second),
            VectorScene.ScatteredInUpperChunk => !lowerChunk && ScatteredAt(along, first, second),
            _ => ScatteredAt(along, first, second)
        };

        // The rows at along 0, 7, 8 and 15 are boundary rows of a chunk. Only every third of them holds an
        // occupied voxel, so the others stay full air.
        static bool ScatteredAt(int along, int first, int second)
        {
            bool boundary = along % length is 0 or length - 1;
            return boundary
                ? second % 3 == 0 && first == (along + second) % length
                : (first * 5 + second * 3 + along) % 7 == 0;
        }
    }

    private static string? FirstDifference(AtmosChunkSnapshot expected, AtmosChunkSnapshot actual)
    {
        (float[] X, float[] Y, float[] Z) expectedMomentum = expected.Momentum();
        (float[] X, float[] Y, float[] Z) actualMomentum = actual.Momentum();
        for (int voxel = 0; voxel < expected.Temperature.Length; voxel++)
        {
            float[] values =
            [
                SimTestHelpers.Moles(expected, SimTestHelpers.EulerAirGasId, voxel),
                SimTestHelpers.Moles(actual, SimTestHelpers.EulerAirGasId, voxel),
                SimTestHelpers.Moles(expected, SimTestHelpers.EulerUnitGasId, voxel),
                SimTestHelpers.Moles(actual, SimTestHelpers.EulerUnitGasId, voxel),
                expected.Temperature[voxel], actual.Temperature[voxel],
                expectedMomentum.X[voxel], actualMomentum.X[voxel],
                expectedMomentum.Y[voxel], actualMomentum.Y[voxel],
                expectedMomentum.Z[voxel], actualMomentum.Z[voxel]
            ];

            for (int field = 0; field < values.Length; field += 2)
            {
                if (BitConverter.SingleToInt32Bits(values[field]) != BitConverter.SingleToInt32Bits(values[field + 1]))
                    return $"field {field / 2} at voxel {voxel}: expected {values[field]:R}, actual {values[field + 1]:R}";
            }
        }

        return null;
    }

    private static float LargestSpeed(AtmosSimulation simulation, AtmosChunkHandle[] chunks)
    {
        float largest = 0f;
        foreach (var handle in chunks)
        {
            (float[] X, float[] Y, float[] Z) velocity = simulation.GetChunkSnapshot(handle).Velocity();
            for (int index = 0; index < velocity.X.Length; index++)
            {
                float speed = MathF.Sqrt(
                    velocity.X[index] * velocity.X[index] +
                    velocity.Y[index] * velocity.Y[index] +
                    velocity.Z[index] * velocity.Z[index]);

                largest = float.IsFinite(speed) ? MathF.Max(largest, speed) : float.PositiveInfinity;
            }
        }

        return largest;
    }

    private static AtmosSimulation CreateSealedScene(
        Int3 size, Int3 sealedAt, bool occupied, out AtmosChunkHandle handle)
    {
        // At A = 1, p + (O − p) equals O whenever O is near p, so a fully open face that took the occupied-voxel rate
        // would keep its bits. Another face area makes that mistake visible.
        var config = SimTestHelpers.CreateEulerConfig();
        config.VoxelVolume = 2.5f;
        var simulation = SimTestHelpers.CreateEulerSimulation(config, size.X, size.Y, size.Z, out handle);
        foreach (var offset in new[] { Int3.PosX, Int3.NegX, Int3.PosY, Int3.NegY, Int3.PosZ, Int3.NegZ })
        {
            var wall = sealedAt + offset;
            simulation.SetVoxelClassification(
                handle,
                (ushort)SimTestHelpers.Index(wall.X, wall.Y, wall.Z, size.X, size.Y),
                new VoxelClassification(VoxelClassification.RoomSolid));
        }

        for (int z = 0; z < size.Z; z++)
        for (int y = 0; y < size.Y; y++)
        for (int x = 0; x < size.X; x++)
        {
            float pressure = Atmosphere * (1f + 0.5f * x / size.X + 0.125f * ((y + z) % 3));
            simulation.AddGasToVoxel(
                handle,
                x,
                y,
                z,
                SimTestHelpers.EulerAirGasName,
                SimTestHelpers.MolesFor(config, pressure, Temperature),
                Temperature);
        }

        if (occupied)
        {
            simulation.SetVoxelGasVolume(handle, sealedAt.X, sealedAt.Y, sealedAt.Z, 0.4f * config.VoxelVolume, GasVolumeMode.Delete);
        }

        return simulation;
    }

    private static EulerFaceState Gas(float density, float normalVelocity, float pressure)
    {
        EulerFaceState state;
        state.Density = density;
        state.NormalVelocity = normalVelocity;
        state.TangentialVelocity1 = 0f;
        state.TangentialVelocity2 = 0f;
        state.Pressure = pressure;
        state.EnergyDensity = pressure / (AirGamma - 1f);
        state.SoundSpeed = MathF.Sqrt(AirGamma * pressure / density);
        state.InverseMass = 1f / density;
        return state;
    }

    /// <summary>
    ///     Maps a position along <paramref name="axis" /> and two cross positions to grid coordinates.
    /// </summary>
    private static Int3 Along(int axis, int along, int first, int second)
    {
        return axis switch
        {
            0 => new Int3(along, first, second),
            1 => new Int3(first, along, second),
            _ => new Int3(first, second, along)
        };
    }

    private static bool SameBits(float expected, float actual)
    {
        return expected == 0f && actual == 0f ||
               BitConverter.SingleToInt32Bits(expected) == BitConverter.SingleToInt32Bits(actual);
    }

    private static double TotalMoles(AtmosSimulation simulation, params AtmosChunkHandle[] chunks)
    {
        double total = 0d;
        foreach (var chunk in chunks)
            total += SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(chunk));

        return total;
    }

    private static double TotalEnergy(AtmosConfig config, AtmosSimulation simulation, params AtmosChunkHandle[] chunks)
    {
        double total = 0d;
        foreach (var chunk in chunks)
            total += SimTestHelpers.TotalEulerEnergy(config, simulation.GetChunkSnapshot(chunk));

        return total;
    }
}