using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Legacy;

/// <summary>
///     Partly open faces under the legacy layout: <c>advection</c>, <c>boundary-flow</c>, and
///     <c>explicit-gas-transport</c>, and the Graham's-law terms of <see cref="TransportPhysics" />.
/// </summary>
[TestFixture]
public sealed class LegacyFaceFactorTests
{
    private const int TickRate = 960;
    private const int GasInterval = 48;
    private const int Light = 0;
    private const int Heavy = 1;
    private const float HeliumMolarMass = 0.004f;
    private const float CarbonDioxideMolarMass = 0.044f;

    [TestCase(0.5f)]
    [TestCase(1f)]
    [TestCase(2f)]
    [TestCase(3.8f)]
    public void TheEffectiveFaceFactor_IsExactAtTheEnds(float grahamFactor)
    {
        Assert.Multiple(() =>
        {
            Assert.That(TransportPhysics.EffectiveFaceFactor(1f, grahamFactor), Is.EqualTo(1f));
            Assert.That(TransportPhysics.EffectiveFaceFactor(0f, grahamFactor), Is.EqualTo(0f));
        });
    }

    [TestCase(0.02f)]
    [TestCase(0.3f)]
    [TestCase(0.5f)]
    [TestCase(0.9f)]
    public void TheEffectiveFaceFactor_IsTheFaceFactorForAReferenceGas(float faceFactor)
    {
        Assert.That(TransportPhysics.EffectiveFaceFactor(faceFactor, 1f), Is.EqualTo(faceFactor));
    }

    [Test]
    public void TheEffectiveFaceFactor_FollowsTheFormulaAtAMidValue()
    {
        // f·k / (f·k + 1 − k) with k = 0.5 and f = 2 is 1 / 1.5.
        Assert.That(TransportPhysics.EffectiveFaceFactor(0.5f, 2f), Is.EqualTo(2f / 3f).Within(1e-6f));
    }

    [Test]
    public void TheGrahamFactor_IsTheRootOfTheMassRatio()
    {
        Assert.Multiple(() =>
        {
            Assert.That(TransportPhysics.GrahamFactor(0.029f, 0.029f), Is.EqualTo(1f));
            Assert.That(TransportPhysics.GrahamFactor(0.01f, 0.04f), Is.EqualTo(2f).Within(1e-6f));
            Assert.That(TransportPhysics.GrahamFactor(0f, 0.029f), Is.EqualTo(1f));
            Assert.That(TransportPhysics.GrahamFactor(float.NaN, 0.029f), Is.EqualTo(1f));
        });
    }

    /// <summary>
    ///     Permeability 1 written on every voxel stores the default, so the chunk is not restricted. The state hash
    ///     matches a world that never wrote it.
    /// </summary>
    [Test]
    public void PermeabilityOneEverywhere_MatchesNoFieldBitForBit()
    {
        using var plain = CreateGradientWorld(out _, out _);
        using var written = CreateGradientWorld(out AtmosSimulation simulation, out AtmosChunkHandle chunk);
        for (ushort voxel = 0; voxel < 4 * 4 * 4; voxel++)
            simulation.SetVoxelPermeability(chunk, voxel, VoxelPermeability.Open);

        plain.Tick(4 * GasInterval);
        written.Tick(4 * GasInterval);

        Assert.That(written.ComputeStateHash(), Is.EqualTo(plain.ComputeStateHash()));
    }

    /// <summary>
    ///     A restricted voxel in a sealed corner pocket puts the chunk on the restricted path while every face that
    ///     moves gas stays at factor 1. The rest of the chunk must match an open chunk bit for bit, or else the
    ///     restricted path rounds differently from the open one.
    /// </summary>
    [Test]
    public void TheRestrictedPathAtFactorOne_MatchesTheOpenPathBitForBit()
    {
        using var open = CreateGradientWorld(out AtmosSimulation openSimulation, out AtmosChunkHandle openChunk);
        using var restricted = CreateGradientWorld(
            out AtmosSimulation restrictedSimulation, out AtmosChunkHandle restrictedChunk);

        foreach ((AtmosSimulation simulation, AtmosChunkHandle chunk) in new[]
                 {
                     (openSimulation, openChunk), (restrictedSimulation, restrictedChunk)
                 })
        {
            simulation.SetVoxelClassification(chunk, 1, 0, 0, new VoxelClassification(VoxelClassification.RoomSolid));
            simulation.SetVoxelClassification(chunk, 0, 1, 0, new VoxelClassification(VoxelClassification.RoomSolid));
            simulation.SetVoxelClassification(chunk, 0, 0, 1, new VoxelClassification(VoxelClassification.RoomSolid));
        }

        restrictedSimulation.SetVoxelPermeability(restrictedChunk, 0, 0, 0, 0.5f);

        open.Tick(4 * GasInterval);
        restricted.Tick(4 * GasInterval);

        AtmosChunkSnapshot expected = openSimulation.GetChunkSnapshot(openChunk);
        AtmosChunkSnapshot actual = restrictedSimulation.GetChunkSnapshot(restrictedChunk);
        Assert.Multiple(() =>
        {
            Assert.That(Bits(actual.Temperature), Is.EqualTo(Bits(expected.Temperature)));
            foreach (int gasId in new[] { Light, Heavy })
                Assert.That(Bits(Moles(actual, gasId)), Is.EqualTo(Bits(Moles(expected, gasId))));
        });
    }

    /// <summary>
    ///     A voxel at permeability 0.5 slows the flow from a full voxel into it. This occurs in one chunk through
    ///     <c>advection</c> and across a chunk edge through <c>boundary-flow</c>.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void AHalfPermeableVoxel_SlowsEqualization(bool acrossChunks)
    {
        float open = MovedIntoLowVoxel(acrossChunks, permeabilityOnHigh: null);
        float restricted = MovedIntoLowVoxel(acrossChunks, permeabilityOnHigh: false);
        Assert.Multiple(() =>
        {
            Assert.That(restricted, Is.Positive);
            Assert.That(restricted, Is.LessThan(open));
        });
    }

    /// <summary>
    ///     The face factor is the harmonic mean of both sides. Thus the same permeability on the full voxel or on the
    ///     empty one moves the same moles, bit for bit.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void TheFaceFactor_IsTheSameFromEitherSide(bool acrossChunks)
    {
        float onLow = MovedIntoLowVoxel(acrossChunks, permeabilityOnHigh: false);
        float onHigh = MovedIntoLowVoxel(acrossChunks, permeabilityOnHigh: true);
        Assert.That(BitConverter.SingleToInt32Bits(onHigh), Is.EqualTo(BitConverter.SingleToInt32Bits(onLow)));
    }

    /// <summary>
    ///     Helium and carbon dioxide with the same diffusivity cross an open face in equal amounts. Through a face at
    ///     permeability 0.2, more helium crosses, because the restriction divides by the Graham factor.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void ThroughARestrictedFace_ALightGasCrossesFasterThanAHeavyOne(bool acrossChunks)
    {
        (float openLight, float openHeavy) = MovedPerGas(acrossChunks, 1f);
        (float light, float heavy) = MovedPerGas(acrossChunks, 0.2f);
        Assert.Multiple(() =>
        {
            Assert.That(openLight, Is.EqualTo(openHeavy));
            Assert.That(heavy, Is.Positive);
            Assert.That(light, Is.GreaterThan(heavy));
            Assert.That(light, Is.LessThan(openLight));
        });
    }

    /// <summary>
    ///     Gas moved through partly open faces, inside chunks and across their edge, keeps its moles and the heat it
    ///     carries.
    /// </summary>
    [Test]
    public void RestrictedFaces_ConserveMolesAndEnergy()
    {
        using var world = CreateLegacyWorld(HeliumMolarMass, CarbonDioxideMolarMass);
        AtmosSimulation simulation = world.CreateSimulation(4, 4, 2);
        AtmosChunkHandle[] chunks =
        [
            simulation.CreateAndRegisterChunk(new Int3(0, 0, 0)),
            simulation.CreateAndRegisterChunk(new Int3(1, 0, 0))
        ];

        for (int index = 0; index < chunks.Length; index++)
        {
            AtmosChunkHandle chunk = chunks[index];
            simulation.SetChunkClassification(chunk, new VoxelClassification(1));
            for (int z = 0; z < 2; z++)
            for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                int column = index * 4 + x;
                float temperature = 250f + 20f * column + 5f * y;
                simulation.AddGasToVoxel(chunk, x, y, z, Light, 1f + 3f * column, temperature);
                simulation.AddGasToVoxel(chunk, x, y, z, Heavy, 20f - 2f * column + y, temperature);
                if (x == 3 || x == 0 || y == 2)
                    simulation.SetVoxelPermeability(chunk, x, y, z, 0.3f);
            }
        }

        (double lightBefore, double heavyBefore, double energyBefore) = Totals(simulation, chunks);

        world.Tick(10 * GasInterval);

        (double lightAfter, double heavyAfter, double energyAfter) = Totals(simulation, chunks);
        Assert.Multiple(() =>
        {
            Assert.That(lightAfter, Is.EqualTo(lightBefore).Within(1e-5).Percent);
            Assert.That(heavyAfter, Is.EqualTo(heavyBefore).Within(1e-5).Percent);
            Assert.That(energyAfter, Is.EqualTo(energyBefore).Within(1e-4).Percent);
        });
    }

    /// <summary>
    ///     A link scales its gas flow by the face factor of its endpoints' permeabilities, and ignores their blocked
    ///     faces.
    /// </summary>
    [Test]
    public void ALink_ScalesByTheEndpointPermeabilityAndIgnoresMasks()
    {
        float open = MovedThroughLink(source => { });
        float half = MovedThroughLink(source => source.Simulation.SetVoxelPermeability(source.Chunk, 0, 0.5f));
        float masked = MovedThroughLink(
            source => source.Simulation.SetVoxelBlockedFaces(source.Chunk, 0, VoxelFaces.All));
        Assert.Multiple(() =>
        {
            Assert.That(half / open, Is.EqualTo(VoxelPermeability.FaceFactor(0.5f, 1f)).Within(1e-4f));
            Assert.That(BitConverter.SingleToInt32Bits(masked), Is.EqualTo(BitConverter.SingleToInt32Bits(open)));
        });
    }

    /// <summary>
    ///     Builds a legacy world where only <c>advection</c> and <c>boundary-flow</c> run, with a light and a heavy gas
    ///     of the given molar masses. The two gases have equal diffusivity and heat capacity. The sleep delay is 1e6 s.
    /// </summary>
    private static AtmosWorld CreateLegacyWorld(float lightMolarMass, float heavyMolarMass)
    {
        var config = new AtmosConfig
        {
            GasRegistry =
            [
                CreateGas("Light", lightMolarMass),
                CreateGas("Heavy", heavyMolarMass)
            ],
            SolverConfigurations = { new GasTransportConfig { SleepDelay = 1e6f } }
        }.WithTransport(Light, 0.02f).WithTransport(Heavy, 0.02f);

        var world = new AtmosWorld(config, NumosLayouts.Legacy, TickRate);
        foreach (var step in world.Solvers.Steps)
        {
            world.Solvers.SetEnabled(
                step.Name, step.Name is NumosStages.Advection or NumosStages.BoundaryFlow);
        }

        return world;
    }

    /// <summary>
    ///     Builds one 4³ air chunk with Light in a gradient along x and y, Heavy in a gradient along y and z, and a
    ///     temperature gradient along x and z.
    /// </summary>
    private static AtmosWorld CreateGradientWorld(out AtmosSimulation simulation, out AtmosChunkHandle chunk)
    {
        AtmosWorld world = CreateLegacyWorld(HeliumMolarMass, CarbonDioxideMolarMass);
        simulation = world.CreateSimulation(4, 4, 4);
        chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        for (int z = 0; z < 4; z++)
        for (int y = 0; y < 4; y++)
        for (int x = 0; x < 4; x++)
        {
            float temperature = 260f + 10f * x + 3f * z;
            simulation.AddGasToVoxel(chunk, x, y, z, Light, 1f + 4f * x + y, temperature);
            simulation.AddGasToVoxel(chunk, x, y, z, Heavy, 30f - 5f * y + z, temperature);
        }

        return world;
    }

    /// <summary>
    ///     Runs <c>advection</c> and <c>boundary-flow</c> once on a full voxel next to a nearly empty one, and returns
    ///     the moles the empty one gains.
    /// </summary>
    /// <param name="acrossChunks">Whether the two voxels sit in two chunks of one voxel each.</param>
    /// <param name="permeabilityOnHigh">
    ///     Which voxel gets permeability 0.5: the full one, the empty one, or neither for <see langword="null" />.
    /// </param>
    private static float MovedIntoLowVoxel(bool acrossChunks, bool? permeabilityOnHigh)
    {
        using var world = CreateLegacyWorld(0.029f, 0.029f);
        AtmosSimulation simulation = world.CreateSimulation(acrossChunks ? 1 : 2, 1, 1);
        AtmosChunkHandle high = simulation.CreateAndRegisterChunk(default);
        AtmosChunkHandle low = acrossChunks ? simulation.CreateAndRegisterChunk(new Int3(1, 0, 0)) : high;
        ushort highVoxel = 0;
        ushort lowVoxel = acrossChunks ? (ushort)0 : (ushort)1;
        simulation.SetChunkClassification(high, new VoxelClassification(1));
        simulation.SetChunkClassification(low, new VoxelClassification(1));
        simulation.AddGasToVoxel(high, highVoxel, Light, 40f, 300f);
        simulation.AddGasToVoxel(low, lowVoxel, Light, 1f, 300f);
        if (permeabilityOnHigh == true)
            simulation.SetVoxelPermeability(high, highVoxel, 0.5f);
        else if (permeabilityOnHigh == false)
            simulation.SetVoxelPermeability(low, lowVoxel, 0.5f);

        world.Tick(GasInterval);

        return Moles(simulation.GetChunkSnapshot(low), Light)[lowVoxel] - 1f;
    }

    /// <summary>
    ///     Runs once on a voxel with 20 mol of each gas next to one with 1 mol of each. The second voxel gets the given
    ///     permeability, and the method returns what each gas moved into it.
    /// </summary>
    private static (float Light, float Heavy) MovedPerGas(bool acrossChunks, float permeability)
    {
        using var world = CreateLegacyWorld(HeliumMolarMass, CarbonDioxideMolarMass);
        AtmosSimulation simulation = world.CreateSimulation(acrossChunks ? 1 : 2, 1, 1);
        AtmosChunkHandle high = simulation.CreateAndRegisterChunk(default);
        AtmosChunkHandle low = acrossChunks ? simulation.CreateAndRegisterChunk(new Int3(1, 0, 0)) : high;
        ushort highVoxel = 0;
        ushort lowVoxel = acrossChunks ? (ushort)0 : (ushort)1;
        simulation.SetChunkClassification(high, new VoxelClassification(1));
        simulation.SetChunkClassification(low, new VoxelClassification(1));
        foreach (int gasId in new[] { Light, Heavy })
        {
            simulation.AddGasToVoxel(high, highVoxel, gasId, 20f, 300f);
            simulation.AddGasToVoxel(low, lowVoxel, gasId, 1f, 300f);
        }

        simulation.SetVoxelPermeability(low, lowVoxel, permeability);

        world.Tick(GasInterval);

        AtmosChunkSnapshot snapshot = simulation.GetChunkSnapshot(low);
        return (Moles(snapshot, Light)[lowVoxel] - 1f, Moles(snapshot, Heavy)[lowVoxel] - 1f);
    }

    /// <summary>
    ///     Builds two 4³ air chunks that share no face and a portal between their first voxels. It runs only
    ///     <c>explicit-gas-transport</c> once and returns the moles the target gains.
    /// </summary>
    private static float MovedThroughLink(Action<(AtmosSimulation Simulation, AtmosChunkHandle Chunk)> editSource)
    {
        using var world = CreateLegacyWorld(0.029f, 0.029f);
        foreach (var step in world.Solvers.Steps)
            world.Solvers.SetEnabled(step.Name, step.Name == NumosStages.ExplicitGasTransport);

        world.Solvers.SetInterval(NumosStages.ExplicitGasTransport, 1);
        AtmosSimulation simulation = world.CreateSimulation(4, 4, 4);
        AtmosChunkHandle source = simulation.CreateAndRegisterChunk(new Int3(0, 0, 0));
        AtmosChunkHandle target = simulation.CreateAndRegisterChunk(new Int3(3, 0, 0));
        simulation.SetChunkClassification(source, new VoxelClassification(1));
        simulation.SetChunkClassification(target, new VoxelClassification(1));
        simulation.AddGasToVoxel(source, 0, Light, 40f, 293f);
        simulation.AddGasToVoxel(target, 0, Light, 20f, 293f);
        world.CreatePortal(
            simulation.GetCellRef(source, 0), simulation.GetCellRef(target, 0), ExplicitLinkFlags.GasTransport);

        editSource((simulation, source));

        world.Tick();

        return Moles(simulation.GetChunkSnapshot(target), Light)[0] - 20f;
    }

    private static (double Light, double Heavy, double Energy) Totals(
        AtmosSimulation simulation, AtmosChunkHandle[] chunks)
    {
        double light = 0d;
        double heavy = 0d;
        double energy = 0d;
        foreach (AtmosChunkHandle chunk in chunks)
        {
            AtmosChunkSnapshot snapshot = simulation.GetChunkSnapshot(chunk);
            float[] lightMoles = Moles(snapshot, Light);
            float[] heavyMoles = Moles(snapshot, Heavy);
            for (int voxel = 0; voxel < lightMoles.Length; voxel++)
            {
                light += lightMoles[voxel];
                heavy += heavyMoles[voxel];
                energy += 20.8 * ((double)lightMoles[voxel] + heavyMoles[voxel]) * snapshot.Temperature[voxel];
            }
        }

        return (light, heavy, energy);
    }

    private static GasProperties CreateGas(string name, float molarMass)
    {
        return new GasProperties { Name = name, MolarHeatCapacityAtConstantVolume = 20.8f, MolarMass = molarMass };
    }

    private static float[] Moles(AtmosChunkSnapshot snapshot, int gasId)
    {
        return snapshot.Gases.Single(gas => gas.GasId == gasId).Moles;
    }

    private static int[] Bits(float[] values)
    {
        return values.Select(BitConverter.SingleToInt32Bits).ToArray();
    }
}
