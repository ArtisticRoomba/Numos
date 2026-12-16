using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests.Euler;

public class EulerMomentumTests
{
    private const float Temperature = 293f;
    private const float Atmosphere = AtmosPhysicalConstants.StandardAtmosphericPressure;

    [Test]
    public void GetVelocity_DividesStoredMomentumByCurrentGasMass()
    {
        var config = new AtmosConfig
            {
                ReferenceMolarMass = 0.01f,
                GasRegistry = [TestGases.Create("Light", 0.002f), TestGases.Create("Unset")]
            }
            .WithTransport(0, NumosGasComponents.DefaultDiffusionCoefficient)
            .WithTransport(1, NumosGasComponents.DefaultDiffusionCoefficient);

        using var simulation = new AtmosSimulation(config, 2, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        // 3 mol × 0.002 + 2 mol × reference 0.01 = 0.026 kg.
        simulation.AddGasToVoxel(chunk, 0, "Light", 3f, 300f);
        simulation.AddGasToVoxel(chunk, 0, "Unset", 2f, 300f);
        EulerSetup.SetMomentum(simulation, chunk, 0, 0.052f, -0.013f, 0f);

        var velocity = EulerMomentum.GetVelocity(simulation, chunk, 0);
        Assert.Multiple(() =>
        {
            Assert.That(velocity.X, Is.EqualTo(2f).Within(1e-4f));
            Assert.That(velocity.Y, Is.EqualTo(-0.5f).Within(1e-4f));
            Assert.That(velocity.Z, Is.Zero);
            Assert.That(EulerMomentum.GetVelocity(simulation, chunk, 1), Is.EqualTo(Vector3.Zero));
            Assert.That(() => EulerMomentum.GetVelocity(simulation, chunk, 2), Throws.TypeOf<ArgumentOutOfRangeException>());
        });

        // Adding gas at rest doubles the mass and halves the velocity without touching the stored momentum.
        simulation.AddGasToVoxel(chunk, 0, "Light", 13f, 300f);
        Assert.That(EulerMomentum.GetVelocity(simulation, chunk, 0).X, Is.EqualTo(1f).Within(1e-4f));

        Assert.That(
            simulation.TryGetChunkSnapshot(
                chunk,
                default,
                AtmosChunkSnapshotFields.Gases | AtmosChunkSnapshotFields.SolverArrays,
                out var snapshot),
            Is.True);

        float[] x = new float[2];
        float[] y = new float[2];
        float[] z = new float[2];
        Assert.Multiple(() =>
        {
            Assert.That(EulerMomentum.TryGetVelocity(in snapshot, config, x, y, z), Is.True);
            Assert.That(x[0], Is.EqualTo(EulerMomentum.GetVelocity(simulation, chunk, 0).X));
            Assert.That(x[1], Is.Zero);
            Assert.That(
                EulerMomentum.TryGetVelocity(in snapshot, simulation.Config, x, y, z),
                Is.True,
                "the captured configuration gives the same molar masses");

            Assert.That(x[0], Is.EqualTo(EulerMomentum.GetVelocity(simulation, chunk, 0).X));
        });
    }

    [Test]
    public void TryGetVelocity_NeedsTheGasesAndTheSolverArrays()
    {
        var config = EulerSetup.CreateConfig();
        using var simulation = EulerSetup.CreateSimulation(config, 2, 1, 1, out var chunk);
        simulation.TryGetChunkSnapshot(chunk, default, AtmosChunkSnapshotFields.Gases, out var snapshot);
        float[] values = new float[2];

        Assert.That(EulerMomentum.TryGetVelocity(in snapshot, config, values, values, values), Is.False);
        Assert.That(EulerMomentum.TryGetVelocity(in snapshot, simulation.Config, values, values, values), Is.False);
    }

    [Test]
    public void TryGetVelocity_IgnoresNonFiniteMolesLikeTheDensity()
    {
        var config = new AtmosConfig
            {
                GasRegistry = [TestGases.Create("Light", 0.002f), TestGases.Create("Heavy", 0.04f)]
            }
            .WithTransport(0, NumosGasComponents.DefaultDiffusionCoefficient)
            .WithTransport(1, NumosGasComponents.DefaultDiffusionCoefficient);

        using var simulation = new AtmosSimulation(config, 2, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.AddGasToVoxel(chunk, 0, "Light", 1f, 300f);
        simulation.AddGasToVoxel(chunk, 1, "Light", 1f, 300f);
        EulerSetup.SetMomentum(simulation, chunk, 0, 1f, 0f, 0f);
        EulerSetup.SetMomentum(simulation, chunk, 1, 1f, 0f, 0f);
        Assert.That(
            simulation.TryGetChunkSnapshot(
                chunk,
                default,
                AtmosChunkSnapshotFields.Gases | AtmosChunkSnapshotFields.SolverArrays,
                out var snapshot),
            Is.True);

        // Voxel 0 holds NaN of the second gas and voxel 1 holds +Inf of it. Neither adds mass.
        snapshot.Gases =
        [
            new GasSnapshot { GasId = 0, Moles = [2f, 3f] },
            new GasSnapshot { GasId = 1, Moles = [float.NaN, float.PositiveInfinity] }
        ];

        float[] x = new float[2];
        float[] y = new float[2];
        float[] z = new float[2];
        Assert.That(EulerMomentum.TryGetVelocity(in snapshot, simulation.Config, x, y, z), Is.True);

        Assert.Multiple(() =>
        {
            for (int voxel = 0; voxel < 2; voxel++)
            {
                float mass = 0f;
                foreach (var gas in snapshot.Gases)
                {
                    float moles = gas.Moles[voxel];
                    if (float.IsFinite(moles) && moles > 0f)
                        mass += moles * config.GetMolarMass(gas.GasId);
                }

                Assert.That(float.IsFinite(x[voxel]), Is.True);
                Assert.That(x[voxel], Is.EqualTo(1f / mass).Within(1e-3f * x[voxel]));
            }
        });
    }

    [TestCase(VoxelClassification.RoomSolid)]
    [TestCase(VoxelClassification.RoomVoid)]
    public void SolidOrVoidClassification_ZeroesTheMomentumOfThatVoxelOnly(int classification)
    {
        var config = EulerSetup.CreateConfig();
        using var simulation = EulerSetup.CreateSimulation(config, 2, 1, 1, out var chunk);
        for (ushort voxel = 0; voxel < 2; voxel++)
        {
            simulation.AddGasToVoxel(chunk, voxel, EulerSetup.AirGasName, 2f, Temperature);
            EulerSetup.SetMomentum(simulation, chunk, voxel, 1f, 2f, 3f);
        }

        simulation.SetVoxelClassification(chunk, 0, new VoxelClassification(classification));

        Assert.Multiple(() =>
        {
            Assert.That(EulerSetup.Momentum(simulation, chunk, 0), Is.EqualTo(Vector3.Zero));
            Assert.That(EulerSetup.Momentum(simulation, chunk, 1), Is.EqualTo(new Vector3(1f, 2f, 3f)));
        });
    }

    [Test]
    public void NonFiniteHostMomentum_GathersAsRestAndIsWrittenBackAsZero()
    {
        var config = EulerSetup.CreateConfig();
        using var simulation = EulerSetup.CreateSimulation(config, 4, 1, 1, out var chunk);
        float moles = EulerSetup.MolesFor(config, Atmosphere, Temperature);
        for (ushort voxel = 0; voxel < 4; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, EulerSetup.AirGasName, moles, Temperature);

        simulation.SetChunkData(chunk, EulerMomentum.Fields.X, 1, float.NaN);
        simulation.SetChunkData(chunk, EulerMomentum.Fields.Y, 2, float.PositiveInfinity);
        simulation.Tick();

        var snapshot = simulation.GetChunkSnapshot(chunk);
        (float[] X, float[] Y, float[] Z) momentum = snapshot.Momentum();
        Assert.Multiple(() =>
        {
            Assert.That(momentum.X, Is.All.Zero, "uniform gas at rest stays at rest");
            Assert.That(momentum.Y, Is.All.Zero);
            Assert.That(snapshot.Temperature, Is.All.EqualTo(Temperature).Within(1e-3f));
            Assert.That(simulation.GetLastFlowDiagnostics().NonFiniteCellCount, Is.Zero);
        });
    }

    [Test]
    public void HostMomentumWriteWithAWake_MovesAChunkThatWasStatic()
    {
        var config = EulerSetup.CreateConfig(new EulerFlowConfig());
        using var simulation = EulerSetup.CreateSimulation(config, 8, 1, 1, out var chunk, tickRate: 20);
        float moles = EulerSetup.MolesFor(config, Atmosphere, Temperature);
        for (ushort voxel = 0; voxel < 8; voxel++)
            simulation.AddGasToVoxel(chunk, voxel, EulerSetup.AirGasName, moles, Temperature);

        // Zero momentum creates the storage, so the write below finds it and creates nothing.
        EulerSetup.SetMomentum(simulation, chunk, 0, 0f, 0f, 0f);
        simulation.Tick();
        simulation.Tick();
        Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Zero, "uniform gas at rest is static");

        float mass = moles * EulerSetup.AirMolarMass;
        EulerSetup.SetMomentum(simulation, chunk, 3, mass * 20f, 0f, 0f);
        simulation.Tick();

        Assert.That(simulation.GetLastFlowDiagnostics().Substeps, Is.Positive, "the wake ends the static skip");
    }
}