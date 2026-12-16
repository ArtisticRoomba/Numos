using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

/// <summary>
///     Covers the <c>euler-flow</c> stage across blocked and partly open faces. A blocked face is a wall on each side.
///     The stage splits a face with factor <c>k</c> by area into an open part and a wall part.
/// </summary>
[TestFixture]
public sealed class EulerPorousFaceTests
{
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;

    /// <summary>
    ///     A mask on either side of the face stops the flux, inside a chunk and across a chunk face. The cross section
    ///     is eight voxels wide. If the sweep ignored the mask, a Y or Z chunk face would take the vector edge row. One
    ///     extra lump of gas on each side keeps both chunks moving, or else a chunk at rest would not run the sweep at
    ///     all.
    /// </summary>
    [Test]
    public void BlockedFace_HoldsAPressureDifference(
        [Values(0, 1, 2)] int axis, [Values] bool acrossChunks, [Values] bool maskOnUpperSide)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var tube = new Tube(config, axis, length: 4, cross: 8, acrossChunks);
        tube.Fill(SimTestHelpers.EulerAirGasName, 2f * Atmosphere, 0f);
        tube.Fill(SimTestHelpers.EulerUnitGasName, 0f, 0.5f * Atmosphere);
        tube.AddLump(SimTestHelpers.EulerAirGasName, 0, 0.5f * Atmosphere);
        tube.AddLump(SimTestHelpers.EulerUnitGasName, 3, 0.2f * Atmosphere);
        tube.BlockFace(maskOnUpperSide);

        for (int tick = 0; tick < 100; tick++)
            tube.Simulation.Tick();

        // Each side holds one gas, so any flux across the face would show up as the other side's gas.
        Assert.Multiple(() =>
        {
            Assert.That(tube.SideMoles(SimTestHelpers.EulerAirGasId, upper: true), Is.Zero, "air above the face");
            Assert.That(tube.SideMoles(SimTestHelpers.EulerUnitGasId, upper: false), Is.Zero, "unit gas below the face");
            Assert.That(tube.SidePressure(upper: false) - tube.SidePressure(upper: true), Is.GreaterThan(1.4f * Atmosphere));
        });
    }

    /// <summary>
    ///     A blocked face toward a void cell keeps the gas in. The void can be a voxel of the chunk or a void chunk
    ///     across the chunk face. The control run without the mask drains.
    /// </summary>
    [Test]
    public void BlockedFaceTowardVoid_HoldsGas([Values] bool acrossChunks)
    {
        double held = RunTowardVoid(acrossChunks, blocked: true, out double initial);
        double drained = RunTowardVoid(acrossChunks, blocked: false, out _);

        Assert.Multiple(() =>
        {
            Assert.That(held, Is.EqualTo(initial).Within(1e-6).Percent, "blocked");
            Assert.That(drained, Is.LessThan(0.5 * initial), "the control run drains");
        });
    }

    /// <summary>
    ///     A partly open face conserves every gas and the total energy, because only the open part of the face carries
    ///     mass and energy. Within the first tick no wave comes back from the tube ends, so the moles that crossed grow
    ///     with <c>k</c>.
    /// </summary>
    [Test]
    public void PorousFace_ConservesAndSlowsEqualization([Values(0, 1, 2)] int axis, [Values] bool acrossChunks)
    {
        float[] permeabilities = [1f, 0.5f, 0.1f];
        double[] crossed = new double[permeabilities.Length];
        for (int run = 0; run < permeabilities.Length; run++)
        {
            var config = SimTestHelpers.CreateEulerConfig();
            using var tube = new Tube(config, axis, length: 32, cross: 2, acrossChunks);
            tube.Fill(SimTestHelpers.EulerAirGasName, 2f * Atmosphere, 0f);
            tube.Fill(SimTestHelpers.EulerUnitGasName, 0f, 0.5f * Atmosphere);
            if (permeabilities[run] < 1f)
                tube.SetFacePermeability(permeabilities[run]);

            double air = tube.TotalMoles(SimTestHelpers.EulerAirGasId);
            double unit = tube.TotalMoles(SimTestHelpers.EulerUnitGasId);
            double energy = tube.TotalEnergy();
            for (int tick = 1; tick <= 20; tick++)
            {
                tube.Simulation.Tick();
                if (tick == 1)
                    crossed[run] = tube.SideMoles(SimTestHelpers.EulerAirGasId, upper: true);

                string label = $"φ = {permeabilities[run]}, tick {tick}";
                Assert.Multiple(() =>
                {
                    Assert.That(tube.TotalMoles(SimTestHelpers.EulerAirGasId), Is.EqualTo(air).Within(1e-4).Percent, $"air, {label}");
                    Assert.That(
                        tube.TotalMoles(SimTestHelpers.EulerUnitGasId),
                        Is.EqualTo(unit).Within(1e-4).Percent,
                        $"unit gas, {label}");

                    Assert.That(tube.TotalEnergy(), Is.EqualTo(energy).Within(1e-4).Percent, $"energy, {label}");
                });
            }
        }

        TestContext.Out.WriteLine($"air across after one tick: {string.Join(", ", crossed)}");
        Assert.That(crossed[0], Is.GreaterThan(crossed[1]), "open against φ = 0.5");
        Assert.That(crossed[1], Is.GreaterThan(crossed[2]), "φ = 0.5 against φ = 0.1");
        Assert.That(crossed[2], Is.GreaterThan(0d), "φ = 0.1 still passes gas");
    }

    /// <summary>
    ///     A chunk is restricted by one mask bit toward a solid voxel, which leaves every open face at <c>k = 1</c>.
    ///     Every face of the chunk and of its neighbours goes through the scalar face path. The chunk must still give
    ///     the bits of the same scene without the mask. The chunks are 16 wide, so the open run takes the vector
    ///     interior faces and the vector edge rows.
    /// </summary>
    [Test]
    public void RestrictedChunkWithOpenFactors_MatchesTheOpenChunkBitForBit([Values] bool diffusion)
    {
        using var open = CreateBitScene(diffusion, restricted: false, out var openChunks);
        using var restricted = CreateBitScene(diffusion, restricted: true, out var restrictedChunks);

        for (int tick = 1; tick <= 4; tick++)
        {
            open.Tick();
            restricted.Tick();
        }

        Assert.Multiple(() =>
        {
            for (int c = 0; c < openChunks.Length; c++)
            {
                var expected = open.GetChunkSnapshot(openChunks[c]);
                var actual = restricted.GetChunkSnapshot(restrictedChunks[c]);
                var expectedVelocity = expected.Velocity();
                var actualVelocity = actual.Velocity();
                for (int index = 0; index < expected.Temperature.Length; index++)
                {
                    for (int gasId = 0; gasId < 2; gasId++)
                    {
                        AssertSameBits(
                            SimTestHelpers.Moles(expected, gasId, index),
                            SimTestHelpers.Moles(actual, gasId, index),
                            $"gas {gasId} of chunk {c} at {index}");
                    }

                    AssertSameBits(expected.Temperature[index], actual.Temperature[index], $"temperature of chunk {c} at {index}");
                    AssertSameBits(expectedVelocity.X[index], actualVelocity.X[index], $"x velocity of chunk {c} at {index}");
                    AssertSameBits(expectedVelocity.Y[index], actualVelocity.Y[index], $"y velocity of chunk {c} at {index}");
                    AssertSameBits(expectedVelocity.Z[index], actualVelocity.Z[index], $"z velocity of chunk {c} at {index}");
                }
            }
        });
    }

    /// <summary>
    ///     Two gases at equal pressure meet at a face with <c>k = 0.1</c>. Species diffusion through it follows
    ///     Graham's law, so the light gas crosses faster than the heavy one. Through an open face the two equal
    ///     diffusivities move about the same fraction of each gas.
    /// </summary>
    [Test]
    public void RestrictedFace_LetsALightGasDiffuseFasterThanAHeavyOne([Values] bool acrossChunks)
    {
        (double openLight, double openHeavy) = RunGraham(acrossChunks, permeability: 1f);
        (double light, double heavy) = RunGraham(acrossChunks, permeability: 0.1f);
        TestContext.Out.WriteLine($"open: {openLight:E3} light, {openHeavy:E3} heavy; k = 0.1: {light:E3} light, {heavy:E3} heavy");

        Assert.Multiple(() =>
        {
            Assert.That(heavy, Is.GreaterThan(0d), "the heavy gas still crosses");
            Assert.That(light, Is.GreaterThan(2d * heavy), "the light gas crosses faster");
            Assert.That(light, Is.LessThan(openLight), "the face slows the light gas");
            Assert.That(openLight / openHeavy, Is.EqualTo(1d).Within(0.2d), "an open face does not separate them");
        });
    }

    /// <summary>
    ///     The bulk flux through a partly open face uses the mixture factor <c>k</c> for every gas. Thus a
    ///     pressure-driven flow carries the mixture across and does not separate it.
    /// </summary>
    [Test]
    public void PorousFace_BulkFlowCarriesTheMixtureTogether([Values] bool acrossChunks)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var tube = new Tube(config, axis: 0, length: 8, cross: 1, acrossChunks);
        tube.Fill(SimTestHelpers.EulerAirGasName, Atmosphere, 0.25f * Atmosphere);
        tube.Fill(SimTestHelpers.EulerUnitGasName, Atmosphere, 0.25f * Atmosphere);
        tube.SetFacePermeability(0.1f);
        double upperAir = tube.SideMoles(SimTestHelpers.EulerAirGasId, upper: true);

        for (int tick = 0; tick < 10; tick++)
            tube.Simulation.Tick();

        Assert.That(tube.SideMoles(SimTestHelpers.EulerAirGasId, upper: true), Is.GreaterThan(1.1 * upperAir), "gas crossed");
        Assert.Multiple(() =>
        {
            for (int along = 0; along < 8; along++)
            {
                (AtmosChunkHandle chunk, Int3 local) = tube.Locate(along, 0, 0);
                AtmosChunkSnapshot snapshot = tube.Simulation.GetChunkSnapshot(chunk);
                int index = SimTestHelpers.Index(local.X, local.Y, local.Z, tube.ChunkDimensions.X, tube.ChunkDimensions.Y);
                float air = SimTestHelpers.Moles(snapshot, SimTestHelpers.EulerAirGasId, index);
                float unit = SimTestHelpers.Moles(snapshot, SimTestHelpers.EulerUnitGasId, index);
                Assert.That(air / unit, Is.EqualTo(1f).Within(1e-4f), $"mole ratio at {along}");
            }
        });
    }

    /// <summary>
    ///     A blast-like step of five orders of magnitude across a partly open plane leaves every voxel finite and
    ///     non-negative, and conserves the gas.
    /// </summary>
    [Test]
    public void PorousFace_SurvivesALargePressureStep([Values(0.5f, 0.1f)] float permeability, [Values] bool acrossChunks)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        using var tube = new Tube(config, axis: 0, length: 8, cross: 8, acrossChunks);
        float hot = 1500f;
        float high = 100f * Atmosphere;
        float low = 1e-3f * Atmosphere;
        tube.Fill(SimTestHelpers.EulerAirGasName, high, low, hot, Temperature);
        tube.SetFacePermeability(permeability);
        double initial = tube.TotalMoles(SimTestHelpers.EulerAirGasId);

        for (int tick = 0; tick < 30; tick++)
            tube.Simulation.Tick();

        Assert.Multiple(() =>
        {
            foreach (AtmosChunkHandle chunk in tube.Chunks)
            {
                var snapshot = tube.Simulation.GetChunkSnapshot(chunk);
                var velocity = snapshot.Velocity();
                for (int index = 0; index < snapshot.Temperature.Length; index++)
                {
                    float moles = SimTestHelpers.Moles(snapshot, SimTestHelpers.EulerAirGasId, index);
                    Assert.That(float.IsFinite(moles) && moles >= 0f, Is.True, $"moles {moles} at {index}");
                    Assert.That(
                        float.IsFinite(snapshot.Temperature[index]) && snapshot.Temperature[index] > 0f,
                        Is.True,
                        $"temperature at {index}");

                    Assert.That(
                        float.IsFinite(snapshot.TotalPressure[index]) && snapshot.TotalPressure[index] >= 0f,
                        Is.True,
                        $"pressure at {index}");

                    Assert.That(float.IsFinite(velocity.X[index]), Is.True, $"velocity at {index}");
                }
            }

            Assert.That(tube.TotalMoles(SimTestHelpers.EulerAirGasId), Is.EqualTo(initial).Within(1e-4).Percent);
        });
    }

    /// <summary>
    ///     Gas at rest has the same open and wall flux <c>p</c>. Thus each side of a partly open face must get the bits
    ///     of <c>p·A</c>, the rate of an open face. Otherwise the cell between it and an open face gets momentum from
    ///     nothing. The sweep covers the face factors of the permeabilities below, face areas from voxel volumes,
    ///     and pressures from 1 Pa to 10 MPa. The sum <c>p·(k·A) + p·((1 − k)·A)</c> misses <c>p·A</c> in many of
    ///     these cases, for example by 0.03125 N at 50000.5 Pa on a 6.25 m² face with <c>k = 0.7875</c>.
    /// </summary>
    [Test]
    public void SplitNormalMomentum_OfGasAtRest_HasTheBitsOfAnOpenFace()
    {
        float[] permeabilities = [0.001f, 0.1f, 0.25f, 0.5f, 0.7f, 0.9f, 0.99f, 1f];
        float[] volumes = [1f, 2.5f, 3.375f, 15.625f, 8.314462f, 0.125f];
        var random = new Random(31);
        float[] pressures = new float[400];
        for (int index = 0; index < pressures.Length; index++)
            pressures[index] = (float)Math.Exp(random.NextDouble() * Math.Log(1e7));

        pressures[0] = 50000.5f;
        int checkedCount = 0;
        Assert.Multiple(() =>
        {
            foreach (float a in permeabilities)
            foreach (float b in permeabilities)
            {
                float factor = VoxelPermeability.FaceFactor(a, b);
                if (factor == 1f)
                    continue;

                foreach (float volume in volumes)
                {
                    float edge = MathF.Cbrt(volume);
                    float area = edge * edge;
                    foreach (float pressure in pressures)
                    {
                        float split = EulerSweep.SplitNormalMomentum(pressure, pressure, area, factor * area);
                        checkedCount++;
                        if (BitConverter.SingleToInt32Bits(split) != BitConverter.SingleToInt32Bits(pressure * area))
                            Assert.Fail($"k = {factor}, A = {area}, p = {pressure}: {split} against {pressure * area}");
                    }
                }
            }
        });

        Assert.That(checkedCount, Is.GreaterThan(10000));
    }

    private static double RunTowardVoid(bool acrossChunks, bool blocked, out double initial)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        int width = acrossChunks ? 2 : 4;
        using var simulation = SimTestHelpers.CreateEulerSimulation(config, width, 1, 1, out var chunk);
        int last = width - 1;
        if (acrossChunks)
            SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX, VoxelClassification.RoomVoid);
        else
            simulation.SetVoxelClassification(chunk, last, 0, 0, VoxelClassification.RoomVoid);

        int lastAir = acrossChunks ? last : last - 1;
        for (int x = 0; x <= lastAir; x++)
            simulation.AddGasToVoxel(chunk, x, 0, 0, SimTestHelpers.EulerAirGasName, MolesFor(config, Atmosphere), Temperature);

        if (blocked)
            simulation.SetVoxelBlockedFaces(chunk, lastAir, 0, 0, VoxelFaces.PosX);

        initial = SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(chunk));
        for (int tick = 0; tick < 50; tick++)
            simulation.Tick();

        return SimTestHelpers.TotalMoles(simulation.GetChunkSnapshot(chunk));
    }

    private static (double Light, double Heavy) RunGraham(bool acrossChunks, float permeability)
    {
        var config = SimTestHelpers.CreateEulerConfig();
        for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
            config.GasRegistry.SetTransport(gasId, 0.02f);

        using var tube = new Tube(config, axis: 0, length: 4, cross: 1, acrossChunks);
        tube.Fill(SimTestHelpers.EulerAirGasName, Atmosphere, 0f);
        tube.Fill(SimTestHelpers.EulerUnitGasName, 0f, Atmosphere);
        if (permeability < 1f)
            tube.SetFacePermeability(permeability);

        double light = tube.TotalMoles(SimTestHelpers.EulerAirGasId);
        double heavy = tube.TotalMoles(SimTestHelpers.EulerUnitGasId);
        for (int tick = 0; tick < 20; tick++)
            tube.Simulation.Tick();

        return (tube.SideMoles(SimTestHelpers.EulerAirGasId, upper: true) / light,
            tube.SideMoles(SimTestHelpers.EulerUnitGasId, upper: false) / heavy);
    }

    /// <summary>
    ///     Three 16×16×2 chunks (one at the origin, one above it in Y, one beside it in X) with a solid voxel and a
    ///     varied pressure field. <paramref name="restricted" /> adds a mask bit toward the solid voxel.
    /// </summary>
    private static AtmosSimulation CreateBitScene(bool diffusion, bool restricted, out AtmosChunkHandle[] chunks)
    {
        const int width = 16;
        const int height = 16;
        const int depth = 2;
        var config = SimTestHelpers.CreateEulerConfig();
        if (diffusion)
        {
            for (int gasId = 0; gasId < config.GasRegistry.Count; gasId++)
                config.GasRegistry.SetTransport(gasId, 0.02f);
        }

        var simulation = SimTestHelpers.CreateEulerSimulation(config, width, height, depth, out var origin);
        chunks = [origin, SimTestHelpers.CreateOpenChunk(simulation, Int3.PosY), SimTestHelpers.CreateOpenChunk(simulation, Int3.PosX)];
        simulation.SetVoxelClassification(origin, 5, 5, 1, VoxelClassification.RoomSolid);
        for (int c = 0; c < chunks.Length; c++)
        {
            for (int z = 0; z < depth; z++)
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                if (c == 0 && x == 5 && y == 5 && z == 1)
                    continue;

                int pattern = (x * 7 + y * 13 + z * 5 + c * 3) % 11;
                float pressure = Atmosphere * (0.6f + 0.08f * pattern);
                string gas = (x + y + c) % 3 == 0 ? SimTestHelpers.EulerUnitGasName : SimTestHelpers.EulerAirGasName;
                simulation.AddGasToVoxel(chunks[c], x, y, z, gas, MolesFor(config, pressure), Temperature + 4f * pattern);
            }
        }

        if (restricted)
            simulation.SetVoxelBlockedFaces(origin, 5, 5, 0, VoxelFaces.PosZ);

        return simulation;
    }

    private static float MolesFor(AtmosConfig config, float pressure, float temperature = Temperature)
    {
        return SimTestHelpers.MolesFor(config, pressure, temperature);
    }

    private static void AssertSameBits(float expected, float actual, string message)
    {
        Assert.That(
            BitConverter.SingleToInt32Bits(actual),
            Is.EqualTo(BitConverter.SingleToInt32Bits(expected)),
            $"{message}: {actual} vs {expected}");
    }

    /// <summary>
    ///     A tube along one axis with a square cross section, split at its middle face. The middle face is inside
    ///     one chunk, or it is the face between two chunks.
    /// </summary>
    private sealed class Tube : IDisposable
    {
        private readonly bool _acrossChunks;
        private readonly int _axis;
        private readonly AtmosConfig _config;
        private readonly int _cross;
        private readonly int _length;

        public Tube(AtmosConfig config, int axis, int length, int cross, bool acrossChunks)
        {
            _config = config;
            _axis = axis;
            _length = length;
            _cross = cross;
            _acrossChunks = acrossChunks;
            ChunkDimensions = Along(acrossChunks ? length / 2 : length, cross, cross);
            Simulation = SimTestHelpers.CreateEulerSimulation(
                config,
                ChunkDimensions.X,
                ChunkDimensions.Y,
                ChunkDimensions.Z,
                out var first);

            Chunks = acrossChunks ? [first, SimTestHelpers.CreateOpenChunk(Simulation, Along(1, 0, 0))] : [first];
        }

        public AtmosSimulation Simulation { get; }

        public Int3 ChunkDimensions { get; }

        public AtmosChunkHandle[] Chunks { get; }

        public void Dispose()
        {
            Simulation.Dispose();
        }

        /// <summary>
        ///     Adds a gas at one pressure to the lower half and at another to the upper half. A zero pressure adds
        ///     nothing.
        /// </summary>
        public void Fill(
            string gas, float lowerPressure, float upperPressure, float lowerTemperature = Temperature,
            float upperTemperature = Temperature)
        {
            for (int along = 0; along < _length; along++)
            {
                bool upper = along >= _length / 2;
                float pressure = upper ? upperPressure : lowerPressure;
                float temperature = upper ? upperTemperature : lowerTemperature;
                if (pressure == 0f)
                    continue;

                float moles = MolesFor(_config, pressure, temperature);
                ForCross(
                    along,
                    (chunk, local) =>
                        Simulation.AddGasToVoxel(chunk, local.X, local.Y, local.Z, gas, moles, temperature));
            }
        }

        /// <summary>
        ///     Adds a gas at a pressure to the first voxel of the cross section at <paramref name="along" />.
        /// </summary>
        public void AddLump(string gas, int along, float pressure)
        {
            (AtmosChunkHandle chunk, Int3 local) = Locate(along, 0, 0);
            Simulation.AddGasToVoxel(chunk, local.X, local.Y, local.Z, gas, MolesFor(_config, pressure), Temperature);
        }

        public void BlockFace(bool onUpperSide)
        {
            VoxelFaces face = onUpperSide
                ? _axis switch { 0 => VoxelFaces.NegX, 1 => VoxelFaces.NegY, _ => VoxelFaces.NegZ }
                : _axis switch { 0 => VoxelFaces.PosX, 1 => VoxelFaces.PosY, _ => VoxelFaces.PosZ };

            ForCross(
                onUpperSide ? _length / 2 : _length / 2 - 1,
                (chunk, local) =>
                    Simulation.SetVoxelBlockedFaces(chunk, local.X, local.Y, local.Z, face));
        }

        /// <summary>
        ///     Gives both voxels of the middle face the permeability, so the face factor is about that value.
        /// </summary>
        public void SetFacePermeability(float permeability)
        {
            foreach (int along in new[] { _length / 2 - 1, _length / 2 })
            {
                ForCross(
                    along,
                    (chunk, local) =>
                        Simulation.SetVoxelPermeability(chunk, local.X, local.Y, local.Z, permeability));
            }
        }

        public double SideMoles(int gasId, bool upper)
        {
            double total = 0d;
            int start = upper ? _length / 2 : 0;
            for (int along = start; along < start + _length / 2; along++)
            {
                ForCross(
                    along,
                    (chunk, local) =>
                    {
                        var snapshot = Simulation.GetVoxelSnapshot(chunk, Index(local));
                        foreach (var gas in snapshot.Gases)
                        {
                            if (gas.GasId == gasId)
                                total += gas.Moles;
                        }
                    });
            }

            return total;
        }

        public float SidePressure(bool upper)
        {
            double total = 0d;
            int start = upper ? _length / 2 : 0;
            for (int along = start; along < start + _length / 2; along++)
            {
                ForCross(
                    along,
                    (chunk, local) =>
                        total += Simulation.GetVoxelSnapshot(chunk, Index(local)).Pressure);
            }

            return (float)(total / (_length / 2 * _cross * _cross));
        }

        public double TotalMoles(int gasId)
        {
            return SideMoles(gasId, upper: false) + SideMoles(gasId, upper: true);
        }

        public double TotalEnergy()
        {
            double total = 0d;
            foreach (AtmosChunkHandle chunk in Chunks)
                total += SimTestHelpers.TotalEulerEnergy(_config, Simulation.GetChunkSnapshot(chunk));

            return total;
        }

        public (AtmosChunkHandle Chunk, Int3 Local) Locate(int along, int a, int b)
        {
            int half = _length / 2;
            if (_acrossChunks && along >= half)
                return (Chunks[1], Along(along - half, a, b));

            return (Chunks[0], Along(along, a, b));
        }

        private ushort Index(Int3 local)
        {
            return (ushort)SimTestHelpers.Index(local.X, local.Y, local.Z, ChunkDimensions.X, ChunkDimensions.Y);
        }

        private void ForCross(int along, Action<AtmosChunkHandle, Int3> action)
        {
            for (int b = 0; b < _cross; b++)
            for (int a = 0; a < _cross; a++)
            {
                (AtmosChunkHandle chunk, Int3 local) = Locate(along, a, b);
                action(chunk, local);
            }
        }

        private Int3 Along(int along, int a, int b)
        {
            return _axis switch
            {
                0 => new Int3(along, a, b),
                1 => new Int3(a, along, b),
                _ => new Int3(a, b, along)
            };
        }
    }
}