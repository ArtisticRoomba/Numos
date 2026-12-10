using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class VoxelDetailsTests
{
    private static readonly AtmosConfig Config = CreateConfig();
    private static readonly AtmosConfigSnapshot CapturedConfig = Config.CreateSnapshot();

    // Every gas weighs 1 kg/mol, so the velocity of a voxel is its momentum over its moles.
    private static AtmosConfig CreateConfig(float molarMass = 1f)
    {
        var config = new AtmosConfig();
        for (int gas = 0; gas < 4; gas++)
            config.GasRegistry.Add(new GasProperties { Name = $"Gas{gas}", MolarMass = molarMass });

        return config;
    }

    // The solver arrays come from a real simulation, because only Numos builds them.
    private static IReadOnlyList<AtmosSolverArraySnapshot> MomentumArrays()
    {
        using var simulation = new AtmosSimulation(Config, 2, 1, 1);
        var chunk = simulation.CreateAndRegisterChunk(default);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        simulation.WriteChunkData(chunk, EulerMomentum.Fields.X, [0f, 5f]);
        simulation.WriteChunkData(chunk, EulerMomentum.Fields.Y, [0f, 10f]);
        simulation.WriteChunkData(chunk, EulerMomentum.Fields.Z, [0f, 15f]);
        return simulation.GetChunkSnapshot(chunk).SolverArrays;
    }

    private static AtmosChunkSnapshot CreateSnapshot(AtmosChunkSnapshotFields fields)
    {
        return new AtmosChunkSnapshot
        {
            GridPosition = new Int3(1, 2, 0),
            Dimensions = new Int3(2, 1, 1),
            TotalPressure = [100f, 200f],
            Temperature = [290f, 300f],
            SolverArrays = MomentumArrays(),
            VoxelRoomMap = [1, 4],
            Gases =
            [
                new GasSnapshot { GasId = 0, Moles = [1f, 0f] },
                new GasSnapshot { GasId = 3, Moles = [0f, 5f] }
            ],
            Fields = fields,
            HasExplicitFields = true
        };
    }

    [Test]
    public void TryRead_ReadsEveryValueOfTheVoxel()
    {
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields);

        Assert.That(VoxelDetails.TryRead(snapshot, 1, CapturedConfig, out var voxel, out var velocity), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(voxel.ChunkPosition, Is.EqualTo(new Int3(1, 2, 0)));
            Assert.That(voxel.LocalIndex, Is.EqualTo((ushort)1));
            Assert.That(voxel.RoomId, Is.EqualTo(4));
            Assert.That(voxel.Pressure, Is.EqualTo(200f));
            Assert.That(voxel.Temperature, Is.EqualTo(300f));
            Assert.That(velocity, Is.EqualTo(new Vector3(1f, 2f, 3f)));
            Assert.That(voxel.Gases, Is.EqualTo(new[] { new VoxelGasSnapshot(0, 0f), new VoxelGasSnapshot(3, 5f) }));
        });
    }

    [Test]
    public void TryRead_ReadsTheFaceDataItRequires()
    {
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields) with
        {
            BlockedFaces = [VoxelFaces.None, VoxelFaces.NegX | VoxelFaces.PosZ],
            Permeability = [1f, 0.1f]
        };

        Assert.That(VoxelDetails.TryRead(snapshot, 1, CapturedConfig, out var voxel, out _), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(VoxelDetails.RequiredFields & AtmosChunkSnapshotFields.BlockedFaces, Is.Not.Zero);
            Assert.That(VoxelDetails.RequiredFields & AtmosChunkSnapshotFields.Permeability, Is.Not.Zero);
            Assert.That(voxel.BlockedFaces, Is.EqualTo(VoxelFaces.NegX | VoxelFaces.PosZ));
            Assert.That(voxel.Permeability, Is.EqualTo(0.1f));
        });
    }

    /// <summary>
    ///     The velocity depends on the molar masses of the configuration. A read of the same snapshot with a
    ///     different configuration must not return the velocity cached for the first one.
    /// </summary>
    [Test]
    public void TryRead_RecomputesTheVelocityWhenTheConfigChanges()
    {
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields);
        var heavy = CreateConfig(molarMass: 2f);

        VoxelDetails.TryRead(snapshot, 1, CapturedConfig, out _, out var light);
        VoxelDetails.TryRead(snapshot, 1, heavy.CreateSnapshot(), out _, out var heavier);
        VoxelDetails.TryRead(snapshot, 1, CapturedConfig, out _, out var lightAgain);

        Assert.Multiple(() =>
        {
            Assert.That(light, Is.EqualTo(new Vector3(1f, 2f, 3f)));
            Assert.That(heavier, Is.EqualTo(new Vector3(0.5f, 1f, 1.5f)));
            Assert.That(lightAgain, Is.EqualTo(light));
        });
    }

    [Test]
    public void TryRead_ReadsTheFlooredGasVolume()
    {
        // The details once subtracted the occupied volumes without the floor, so a nearly full voxel read 0.05 m³
        // where the simulation uses 0.1 m³.
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields) with
        {
            HostOccupiedVolume = [0.25f, 0.9f],
            StageOccupiedVolume = [0f, 0.05f]
        };

        Assert.Multiple(() =>
        {
            Assert.That(VoxelDetails.RequiredFields & AtmosChunkSnapshotFields.OccupiedVolume, Is.Not.Zero);
            Assert.That(VoxelDetails.TryRead(snapshot, 0, CapturedConfig, out var open, out _), Is.True);
            Assert.That(open.GasVolume, Is.EqualTo(0.75f));
            Assert.That(VoxelDetails.TryRead(snapshot, 1, CapturedConfig, out var full, out _), Is.True);
            Assert.That(
                full.GasVolume,
                Is.EqualTo(CapturedConfig.VoxelVolume * CapturedConfig.MinimumGasVolumeFraction));
        });
    }

    [Test]
    public void TryRead_ReadsNoGasVolumeInSolid_AndTheVoxelVolumeInVoid()
    {
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields) with
        {
            VoxelRoomMap = [VoxelClassification.RoomSolid, VoxelClassification.RoomVoid],
            HostOccupiedVolume = [0f, 0f],
            StageOccupiedVolume = [0f, 0f]
        };

        Assert.Multiple(() =>
        {
            Assert.That(VoxelDetails.TryRead(snapshot, 0, CapturedConfig, out var solid, out _), Is.True);
            Assert.That(solid.GasVolume, Is.Zero);
            Assert.That(VoxelDetails.TryRead(snapshot, 1, CapturedConfig, out var space, out _), Is.True);
            Assert.That(space.GasVolume, Is.EqualTo(CapturedConfig.VoxelVolume));
        });
    }

    [Test]
    public void TryRead_FailsWhenAFieldIsMissing()
    {
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields & ~AtmosChunkSnapshotFields.SolverArrays);
        Assert.That(VoxelDetails.TryRead(snapshot, 0, CapturedConfig, out _, out _), Is.False);
    }

    [Test]
    public void TryRead_FailsOutsideTheChunk()
    {
        var snapshot = CreateSnapshot(VoxelDetails.RequiredFields);
        Assert.That(VoxelDetails.TryRead(snapshot, 2, CapturedConfig, out _, out _), Is.False);
    }
}
