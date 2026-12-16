using System.Text;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

/// <summary>
///     A classification edit with <see cref="GasDisplacement.Displace" /> pushes the gas of the air voxels that turn
///     solid into the voxels around them. Each test starts from a 4x4x4 chunk at the origin and its six face
///     neighbours, all air, with two gases of different heat capacity.
/// </summary>
[TestFixture]
public sealed class GasDisplacementTests
{
    private const int Size = 4;
    private const float HeavyCv = 20.8f;
    private const float LightCv = 12.5f;

    private static readonly Int3[] Neighbors = [Int3.NegX, Int3.PosX, Int3.NegY, Int3.PosY, Int3.NegZ, Int3.PosZ];
    private static readonly Int3[] AllChunks = [Int3.Zero, .. Neighbors];

    private static AtmosConfigSnapshot CreateConfig()
    {
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "Heavy", MolarHeatCapacityAtConstantVolume = HeavyCv });
        config.GasRegistry.Add(new GasProperties { Name = "Light", MolarHeatCapacityAtConstantVolume = LightCv });
        return config.CreateSnapshot();
    }

    private static AtmosKernel CreateKernel(bool withNeighbors = true)
    {
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.SetAtmosConfig(CreateConfig());
        kernel.CreateAndRegisterChunk(Int3.Zero, Size, Size, Size);
        if (withNeighbors)
        {
            foreach (var neighbor in Neighbors)
                kernel.CreateAndRegisterChunk(neighbor, Size, Size, Size);
        }

        return kernel;
    }

    private static AtmosChunk Chunk(AtmosKernel kernel, Int3 position)
    {
        Assert.That(kernel.TryGetChunk(position, out var chunk), Is.True);
        return chunk;
    }

    private static ushort Index(int x, int y, int z) => (ushort)(x + Size * (y + Size * z));

    // Every voxel of every chunk gets a different amount of the two gases at a different temperature. Thus a share that
    // lands in the wrong voxel or at the wrong temperature changes the totals.
    private static void FillEverything(AtmosKernel kernel)
    {
        int seed = 1;
        foreach (var position in AllChunks)
        {
            if (!kernel.TryGetChunk(position, out _))
                continue;

            for (int index = 0; index < Size * Size * Size; index++)
            {
                seed = seed * 1103515245 + 12345;
                float heavy = 0.5f + (seed >>> 16 & 0xFF) / 128f;
                float light = 0.25f + (seed >>> 8 & 0x7F) / 256f;
                float temperature = 250f + (seed >>> 4 & 0x7F);
                kernel.AddGasToVoxel(position, (ushort)index, 0, heavy, temperature);
                kernel.AddGasToVoxel(position, (ushort)index, 1, light, temperature);
            }
        }
    }

    private static (double Heavy, double Light, double Energy) Totals(AtmosKernel kernel)
    {
        double heavy = 0d;
        double light = 0d;
        double energy = 0d;
        foreach (var position in AllChunks)
        {
            if (!kernel.TryGetChunk(position, out var chunk))
                continue;

            for (int channel = 0; channel < chunk.ActiveGasCount; channel++)
            {
                var gas = chunk.ActiveGases[channel];
                double cv = gas.GasId == 0 ? HeavyCv : LightCv;
                for (int index = 0; index < chunk.VoxelCount; index++)
                {
                    double moles = gas.Moles[index];
                    if (gas.GasId == 0) heavy += moles;
                    else light += moles;

                    energy += moles * cv * chunk.Temperature[index];
                }
            }
        }

        return (heavy, light, energy);
    }

    private static void AssertConserved((double Heavy, double Light, double Energy) before, AtmosKernel kernel)
    {
        var after = Totals(kernel);
        Assert.Multiple(() =>
        {
            Assert.That(after.Heavy, Is.EqualTo(before.Heavy).Within(before.Heavy * 1e-6));
            Assert.That(after.Light, Is.EqualTo(before.Light).Within(before.Light * 1e-6));
            Assert.That(after.Energy, Is.EqualTo(before.Energy).Within(before.Energy * 1e-6));
        });
    }

    private static float Moles(AtmosKernel kernel, Int3 position, ushort index, int gasId)
    {
        var chunk = Chunk(kernel, position);
        int channel = chunk.FindGasChannel(gasId);
        return channel < 0 ? 0f : chunk.ActiveGases[channel].Moles[index];
    }

    private static void SetMoles(AtmosKernel kernel, Int3 position, ushort index, float heavy, float light, float temperature)
    {
        if (heavy > 0f) kernel.AddGasToVoxel(position, index, 0, heavy, temperature);
        if (light > 0f) kernel.AddGasToVoxel(position, index, 1, light, temperature);
    }

    [Test]
    public void OneVoxel_ConservesMolesAndEnergy_AndSharesEquallyWithItsSixNeighbours()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        var before = Totals(kernel);
        ushort source = Index(1, 2, 1);
        float heavy = Moles(kernel, Int3.Zero, source, 0);
        float neighborBefore = Moles(kernel, Int3.Zero, Index(2, 2, 1), 0);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        AssertConserved(before, kernel);
        Assert.That(
            Moles(kernel, Int3.Zero, Index(2, 2, 1), 0),
            Is.EqualTo(neighborBefore + heavy / 6f).Within(1e-5f));
    }

    [Test]
    public void DeleteMode_LosesTheGasOfTheVoxel()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        var before = Totals(kernel);
        ushort source = Index(1, 2, 1);
        float heavy = Moles(kernel, Int3.Zero, source, 0);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid);

        Assert.That(Totals(kernel).Heavy, Is.EqualTo(before.Heavy - heavy).Within(before.Heavy * 1e-6));
    }

    [Test]
    public void EdgeVoxel_WakesTheSleepingReceiverChunkAcrossTheEdge_AndMovesItsVersion()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        foreach (var position in AllChunks)
            kernel.SleepChunk(position);

        var before = Totals(kernel);
        var receiver = Chunk(kernel, Int3.NegX);
        var version = receiver.Version;
        ushort source = Index(0, 1, 2);
        float heavy = Moles(kernel, Int3.Zero, source, 0);
        float across = Moles(kernel, Int3.NegX, Index(Size - 1, 1, 2), 0);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(receiver.IsAwake, Is.True);
            Assert.That(receiver.Version, Is.Not.EqualTo(version));
            Assert.That(Moles(kernel, Int3.NegX, Index(Size - 1, 1, 2), 0), Is.EqualTo(across + heavy / 6f).Within(1e-5f));
            Assert.That(Chunk(kernel, Int3.PosY).IsAwake, Is.False);
        });
    }

    [Test]
    public void WholeChunk_PushesItsGasIntoTheNeighbourChunks()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        var before = Totals(kernel);

        kernel.SetChunkClassification(Int3.Zero, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        AssertConserved(before, kernel);
        Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 1), 0), Is.Zero);
    }

    [Test]
    public void Shell_PushesItsGasIntoTheInteriorAndTheNeighbourChunks()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        var before = Totals(kernel);
        float interior = Moles(kernel, Int3.Zero, Index(1, 1, 1), 0);

        kernel.SetChunkBoundaryClassification(Int3.Zero, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        AssertConserved(before, kernel);
        Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 1), 0), Is.GreaterThan(interior));
    }

    // One source has one open face, so its whole pool lands in one receiver. The expected value repeats the commit
    // arithmetic, so a deposit through the host injection path, which blends temperatures differently, fails here.
    [Test]
    public void ReceiverTemperature_IsTheCommitMixAtConstantVolume()
    {
        var kernel = CreateKernel(withNeighbors: false);
        var config = kernel.GetAtmosConfig();
        ushort source = Index(1, 1, 1);
        ushort receiver = Index(2, 1, 1);
        SetMoles(kernel, Int3.Zero, source, 3f, 0.5f, 410f);
        SetMoles(kernel, Int3.Zero, receiver, 0.75f, 2f, 260f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, source, VoxelFaces.All & ~VoxelFaces.PosX);
        var chunk = Chunk(kernel, Int3.Zero);
        float sourceHeavy = Moles(kernel, Int3.Zero, source, 0);
        float sourceLight = Moles(kernel, Int3.Zero, source, 1);
        float sourceTemperature = chunk.Temperature[source];
        float oldHeavy = Moles(kernel, Int3.Zero, receiver, 0);
        float oldLight = Moles(kernel, Int3.Zero, receiver, 1);
        float oldTemperature = chunk.Temperature[receiver];

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        double poolHeat = (double)sourceHeavy * HeavyCv + (double)sourceLight * LightCv;
        double poolEnergy = (double)sourceHeavy * HeavyCv * sourceTemperature +
                            (double)sourceLight * LightCv * sourceTemperature;

        double inflow = poolEnergy / poolHeat;
        float deltaHeavy = (float)(sourceHeavy * 1d);
        float deltaLight = (float)(sourceLight * 1d);
        double energy = (double)deltaHeavy * HeavyCv * (inflow - oldTemperature) +
                        (double)deltaLight * LightCv * (inflow - oldTemperature);

        float newHeavy = oldHeavy + deltaHeavy;
        float newLight = oldLight + deltaLight;
        float heatCapacity = 0f;
        heatCapacity += newHeavy * config.GetMolarHeatCapacityAtConstantVolume(0);
        heatCapacity += newLight * config.GetMolarHeatCapacityAtConstantVolume(1);
        float expected = oldTemperature + (float)(energy / heatCapacity);

        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, receiver, 0), Is.EqualTo(newHeavy));
            Assert.That(Moles(kernel, Int3.Zero, receiver, 1), Is.EqualTo(newLight));
            Assert.That(chunk.Temperature[receiver], Is.EqualTo(expected));
            Assert.That(chunk.TotalHeatCapacity[receiver], Is.EqualTo(heatCapacity));
        });
    }

    [Test]
    public void BlockedFace_IsNotCrossed_AndAPorousFaceTakesAShareInProportionToItsFactor()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort source = Index(1, 1, 1);
        SetMoles(kernel, Int3.Zero, source, 6f, 0f, 300f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, source, VoxelFaces.PosY);
        kernel.SetVoxelPermeability(Int3.Zero, Index(2, 1, 1), 0.25f);
        float factor = kernel.GetFaceFactor(Int3.Zero, source, VoxelFaces.PosX);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        // Five faces are open: four at 1 and the porous one at its factor.
        double total = 4d + factor;
        Assert.Multiple(() =>
        {
            Assert.That(factor, Is.GreaterThan(0f).And.LessThan(1f));
            Assert.That(Moles(kernel, Int3.Zero, Index(1, 2, 1), 0), Is.Zero);
            Assert.That(Moles(kernel, Int3.Zero, Index(2, 1, 1), 0), Is.EqualTo((float)(6d * factor / total)));
            Assert.That(Moles(kernel, Int3.Zero, Index(0, 1, 1), 0), Is.EqualTo((float)(6d / total)));
        });
    }

    // A thin window on the receiver's side of the face blocks the share just as a mask on the source does.
    [Test]
    public void ReceiverMask_BlocksItsShare()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort source = Index(1, 1, 1);
        SetMoles(kernel, Int3.Zero, source, 5f, 0f, 300f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, Index(1, 1, 2), VoxelFaces.NegZ);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 2), 0), Is.Zero);
            Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 0), 0), Is.EqualTo(1f));
        });
    }

    [Test]
    public void SealedPocket_DeletesItsGas()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort source = Index(1, 1, 1);
        SetMoles(kernel, Int3.Zero, source, 5f, 1f, 300f);
        kernel.SetVoxelBlockedFaces(Int3.Zero, source, VoxelFaces.All);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        Assert.That(Totals(kernel), Is.EqualTo((0d, 0d, 0d)));
    }

    [Test]
    public void VoidReceiver_VentsItsShare()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort source = Index(1, 1, 1);
        SetMoles(kernel, Int3.Zero, source, 6f, 0f, 300f);
        kernel.SetVoxelClassification(Int3.Zero, Index(0, 1, 1), VoxelClassification.RoomVoid);

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        Assert.Multiple(() =>
        {
            Assert.That(Totals(kernel).Heavy, Is.EqualTo(5d).Within(1e-5));
            Assert.That(Moles(kernel, Int3.Zero, Index(2, 1, 1), 0), Is.EqualTo(1f));
        });
    }

    [Test]
    public void RegionTouchingOnlyVoid_OrNothing_DeletesEverything()
    {
        var voidKernel = CreateKernel(withNeighbors: false);
        var solidKernel = CreateKernel(withNeighbors: false);
        ushort source = Index(1, 1, 1);
        foreach (var kernel in new[] { voidKernel, solidKernel })
        {
            SetMoles(kernel, Int3.Zero, source, 4f, 2f, 300f);
            var around = kernel == voidKernel ? VoxelClassification.RoomVoid : VoxelClassification.RoomSolid;
            foreach (var neighbor in Neighbors)
            {
                var voxel = new Int3(1, 1, 1) + neighbor;
                kernel.SetVoxelClassification(Int3.Zero, voxel.X, voxel.Y, voxel.Z, around);
            }

            kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        }

        Assert.Multiple(() =>
        {
            Assert.That(Totals(voidKernel), Is.EqualTo((0d, 0d, 0d)));
            Assert.That(Totals(solidKernel), Is.EqualTo((0d, 0d, 0d)));
        });
    }

    // Two sources in one edit drive the kernel's displacement directly, the way an edit over several voxels does.
    // Without the blocked face the sources form one region, and every receiver gets both gases.
    [TestCase(false)]
    [TestCase(true)]
    public void AdjacentSources_PoolTogether_UnlessABlockedFaceSplitsThem(bool blocked)
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort first = Index(1, 1, 1);
        ushort second = Index(2, 1, 1);
        SetMoles(kernel, Int3.Zero, first, 5f, 0f, 300f);
        SetMoles(kernel, Int3.Zero, second, 0f, 5f, 300f);
        if (blocked)
            kernel.SetVoxelBlockedFaces(Int3.Zero, first, VoxelFaces.PosX);

        var before = Totals(kernel);
        DisplaceTogether(kernel, first, second);

        AssertConserved(before, kernel);
        Assert.Multiple(() =>
        {
            Assert.That(Moles(kernel, Int3.Zero, Index(0, 1, 1), 0), Is.EqualTo(blocked ? 1f : 0.5f).Within(1e-6f));
            Assert.That(Moles(kernel, Int3.Zero, Index(0, 1, 1), 1), Is.EqualTo(blocked ? 0f : 0.5f).Within(1e-6f));
            Assert.That(Moles(kernel, Int3.Zero, Index(3, 1, 1), 0), Is.EqualTo(blocked ? 0f : 0.5f).Within(1e-6f));
        });
    }

    [Test]
    public void SeparateSources_PoolSeparately()
    {
        var kernel = CreateKernel(withNeighbors: false);
        ushort first = Index(0, 1, 1);
        ushort second = Index(3, 2, 2);
        SetMoles(kernel, Int3.Zero, first, 4f, 0f, 300f);
        SetMoles(kernel, Int3.Zero, second, 0f, 5f, 500f);

        DisplaceTogether(kernel, second, first);

        Assert.Multiple(() =>
        {
            // The first source sits on a chunk edge with no chunk across it, so it has five receivers.
            Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 1), 0), Is.EqualTo(0.8f));
            Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 1), 1), Is.Zero);
            Assert.That(Moles(kernel, Int3.Zero, Index(2, 2, 2), 1), Is.EqualTo(1f));
            Assert.That(Moles(kernel, Int3.Zero, Index(2, 2, 2), 0), Is.Zero);
            Assert.That(Chunk(kernel, Int3.Zero).Temperature[Index(2, 2, 2)], Is.EqualTo(500f).Within(1e-3f));
        });
    }

    private static void DisplaceTogether(AtmosKernel kernel, params ushort[] sources)
    {
        var chunk = Chunk(kernel, Int3.Zero);
        var chunks = new Dictionary<Int3, AtmosChunk> { [Int3.Zero] = chunk };
        var displacement = new ClassificationDisplacement();
        displacement.Begin();
        foreach (ushort source in sources)
            displacement.AddEditedVoxel(chunk, source);

        displacement.Gather(chunks, kernel.GetAtmosConfig());
        foreach (ushort source in sources)
            chunk.SetVoxelClassification(source, VoxelClassification.RoomSolid);

        displacement.Deposit(kernel.GetAtmosConfig());
    }

    [Test]
    public void AirToVoid_AndAirToAir_DeleteOrKeepTheGasAsWithoutDisplacement()
    {
        var displaced = CreateKernel();
        var deleted = CreateKernel();
        foreach (var kernel in new[] { displaced, deleted })
            FillEverything(kernel);

        displaced.SetVoxelClassification(Int3.Zero, Index(1, 1, 1), VoxelClassification.RoomVoid, GasDisplacement.Displace);
        displaced.SetVoxelClassification(Int3.Zero, Index(2, 2, 2), new VoxelClassification(4), GasDisplacement.Displace);
        deleted.SetVoxelClassification(Int3.Zero, Index(1, 1, 1), VoxelClassification.RoomVoid);
        deleted.SetVoxelClassification(Int3.Zero, Index(2, 2, 2), new VoxelClassification(4));

        Assert.That(
            displaced.CaptureCheckpoint().ComputeStateHash(),
            Is.EqualTo(deleted.CaptureCheckpoint().ComputeStateHash()));
    }

    [Test]
    public void ReplayedOperations_MatchTheDirectCalls()
    {
        var direct = CreateKernel();
        var replayed = CreateKernel();
        FillEverything(direct);
        FillEverything(replayed);

        AtmosOperation[] operations =
        [
            new SetVoxelClassificationOperation(Int3.Zero, Index(0, 2, 3), VoxelClassification.RoomSolid, GasDisplacement.Displace),
            new SetChunkBoundaryClassificationOperation(Int3.PosX, VoxelClassification.RoomSolid, GasDisplacement.Displace),
            new SetChunkClassificationOperation(Int3.NegY, VoxelClassification.RoomSolid, GasDisplacement.Displace)
        ];

        direct.SetVoxelClassification(Int3.Zero, Index(0, 2, 3), VoxelClassification.RoomSolid, GasDisplacement.Displace);
        direct.SetChunkBoundaryClassification(Int3.PosX, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        direct.SetChunkClassification(Int3.NegY, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        foreach (var operation in operations)
            replayed.ApplyRecordedOperation(RoundTrip(operation));

        ulong expected = direct.CaptureCheckpoint().ComputeStateHash();
        Assert.Multiple(() =>
        {
            Assert.That(replayed.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(expected));
            Assert.That(RoundTrip(operations[0]), Is.EqualTo(operations[0]));
            Assert.That(RoundTrip(operations[1]), Is.EqualTo(operations[1]));
            Assert.That(RoundTrip(operations[2]), Is.EqualTo(operations[2]));
        });
    }

    private static AtmosOperation RoundTrip(AtmosOperation operation)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            AtmosReplayCodec.WriteOperation(writer, operation);

        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        return AtmosReplayCodec.ReadOperation(reader, (ushort)operation.Code, 1024);
    }

    [Test]
    public void Decode_RejectsAnUnknownDisplacement()
    {
        var operation = new SetVoxelClassificationOperation(Int3.Zero, 3, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            AtmosReplayCodec.WriteOperation(writer, operation);

        byte[] bytes = stream.ToArray();
        Assert.That(bytes[^1], Is.EqualTo((byte)GasDisplacement.Displace));
        bytes[^1] = 2;

        using var reader = new BinaryReader(new MemoryStream(bytes));
        Assert.Throws<InvalidDataException>(() => AtmosReplayCodec.ReadOperation(reader, (ushort)operation.Code, 1024));
    }

    [Test]
    public void BoxOperation_CarriesTheModeOnlyWithTheClassificationPart()
    {
        var classified = new EditVoxelBoxOperation(
            Int3.Zero,
            new Int3(1, 1, 1),
            AtmosVoxelBoxParts.Classification,
            VoxelClassification.RoomSolid,
            VoxelFaces.None,
            0f,
            0f,
            0f,
            [],
            GasDisplacement.Displace);

        var unclassified = classified with { Parts = AtmosVoxelBoxParts.None, Displacement = GasDisplacement.Delete };

        Assert.Multiple(() =>
        {
            Assert.That(((EditVoxelBoxOperation)RoundTrip(classified)).Displacement, Is.EqualTo(GasDisplacement.Displace));
            Assert.That(((EditVoxelBoxOperation)RoundTrip(unclassified)).Displacement, Is.EqualTo(GasDisplacement.Delete));
            Assert.That(Encode(classified), Has.Length.EqualTo(Encode(unclassified).Length + 1));
        });
    }

    private static byte[] Encode(AtmosOperation operation)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            AtmosReplayCodec.WriteOperation(writer, operation);

        return stream.ToArray();
    }

    // The codec drops the mode without the classification part, so the kernel must not accept one that would not
    // survive the recording.
    [Test]
    public void BoxEdit_RejectsAnUnknownModeOrAModeWithoutClassification()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();
        var edit = new EditVoxelBoxOperation(
            Int3.Zero,
            new Int3(1, 1, 1),
            AtmosVoxelBoxParts.Classification,
            VoxelClassification.RoomSolid,
            VoxelFaces.None,
            0f,
            0f,
            0f,
            [],
            (GasDisplacement)2);

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => kernel.EditVoxelBox(edit));
            Assert.Throws<ArgumentException>(() => kernel.EditVoxelBox(
                edit with
                {
                    Parts = AtmosVoxelBoxParts.Temperature,
                    VoxelTemperature = 300f,
                    Displacement = GasDisplacement.Displace
                }));
        });

        Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void UnknownDisplacement_IsRejectedBeforeAnyChange()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            kernel.SetVoxelClassification(Int3.Zero, Index(1, 1, 1), VoxelClassification.RoomSolid, (GasDisplacement)2));

        Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
    }

    // The state gate is a reentrant monitor. Without the guard, a solver callback on the tick thread can deposit
    // displaced gas into chunks that a stage holds open.
    [Test]
    public void DisplacingEditsToSolid_ThrowDuringATick_BeforeAnyChange()
    {
        var kernel = CreateKernel();
        var idle = CreateKernel();
        FillEverything(kernel);
        FillEverything(idle);
        var solid = VoxelClassification.RoomSolid;
        var displace = GasDisplacement.Displace;
        kernel.BeginWorldTick(1, 20);
        try
        {
            Assert.Multiple(() =>
            {
                Assert.Throws<InvalidOperationException>(() =>
                    kernel.SetVoxelClassification(Int3.Zero, 1, 1, 1, solid, displace));

                Assert.Throws<InvalidOperationException>(() =>
                    kernel.SetVoxelClassification(Int3.Zero, Index(1, 1, 1), solid, displace));

                Assert.Throws<InvalidOperationException>(() =>
                    kernel.SetChunkClassification(Int3.Zero, solid, displace));

                Assert.Throws<InvalidOperationException>(() =>
                    kernel.SetChunkBoundaryClassification(Int3.Zero, solid, displace));

                Assert.Throws<InvalidOperationException>(() =>
                    kernel.SetVoxelSetClassification([new AtmosVoxelAddress(Int3.Zero, Index(1, 1, 1))], solid, displace));

                Assert.Throws<InvalidOperationException>(() =>
                    kernel.EditVoxelBox(
                        new EditVoxelBoxOperation(
                            Int3.Zero,
                            Int3.Zero,
                            AtmosVoxelBoxParts.Classification,
                            solid,
                            VoxelFaces.None,
                            0f,
                            0f,
                            0f,
                            [],
                            displace)));
            });
        }
        finally
        {
            kernel.CompleteWorldTick();
        }

        idle.BeginWorldTick(1, 20);
        idle.CompleteWorldTick();
        Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(idle.CaptureCheckpoint().ComputeStateHash()));
    }

    // A stage can classify voxels with Delete, or with Displace to an air or void classification. None of these edits
    // deposits gas into a chunk outside the edit.
    [Test]
    public void NonDisplacingEdits_RunDuringATick()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        kernel.BeginWorldTick(1, 20);
        try
        {
            kernel.SetVoxelClassification(Int3.Zero, Index(1, 1, 1), VoxelClassification.RoomSolid);
            kernel.SetVoxelClassification(Int3.Zero, 2, 1, 1, VoxelClassification.RoomVoid, GasDisplacement.Displace);
            kernel.SetChunkBoundaryClassification(Int3.PosX, VoxelClassification.RoomSolid);
            kernel.SetChunkClassification(Int3.NegX, new VoxelClassification(3), GasDisplacement.Displace);
            kernel.SetVoxelSetClassification(
                [new AtmosVoxelAddress(Int3.PosY, 0), new AtmosVoxelAddress(Int3.PosY, 1)],
                VoxelClassification.RoomSolid);

            kernel.EditVoxelBox(
                new EditVoxelBoxOperation(
                    Int3.Zero,
                    Int3.Zero,
                    AtmosVoxelBoxParts.Temperature,
                    default,
                    VoxelFaces.None,
                    0f,
                    400f,
                    0f,
                    []));
        }
        finally
        {
            kernel.CompleteWorldTick();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Chunk(kernel, Int3.Zero).VoxelRoomMap[Index(1, 1, 1)], Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(Moles(kernel, Int3.Zero, Index(1, 1, 1), 0), Is.Zero);
            Assert.That(Chunk(kernel, Int3.Zero).VoxelRoomMap[Index(2, 1, 1)], Is.EqualTo(VoxelClassification.RoomVoid));
            Assert.That(Chunk(kernel, Int3.PosX).VoxelRoomMap[0], Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(Chunk(kernel, Int3.NegX).VoxelRoomMap[Index(1, 1, 1)], Is.EqualTo(3));
            Assert.That(Chunk(kernel, Int3.PosY).VoxelRoomMap[1], Is.EqualTo(VoxelClassification.RoomSolid));
            Assert.That(Chunk(kernel, Int3.Zero).Temperature[0], Is.EqualTo(400f));
        });
    }

    // A selection closed one voxel at a time loses gas: a voxel whose open neighbours all closed earlier has no
    // receiver. Closed that way, the 2x2 corner of a 3x3x1 chunk with 10 mol per voxel kept 67.5 of its 90 mol.
    [Test]
    public void VoxelSet_CornerOfAThreeByThreeChunk_KeepsAllItsGas()
    {
        var kernel = new AtmosKernel(3, 3, 1);
        kernel.SetAtmosConfig(CreateConfig());
        kernel.CreateAndRegisterChunk(Int3.Zero, 3, 3, 1);
        for (ushort index = 0; index < 9; index++)
            kernel.AddGasToVoxel(Int3.Zero, index, 0, 10f, 300f);

        kernel.SetVoxelSetClassification(
            [
                new AtmosVoxelAddress(Int3.Zero, 4), new AtmosVoxelAddress(Int3.Zero, 0),
                new AtmosVoxelAddress(Int3.Zero, 3), new AtmosVoxelAddress(Int3.Zero, 1)
            ],
            VoxelClassification.RoomSolid,
            GasDisplacement.Displace);

        double total = 0d;
        for (ushort index = 0; index < 9; index++)
            total += Moles(kernel, Int3.Zero, index, 0);

        Assert.Multiple(() =>
        {
            Assert.That(total, Is.EqualTo(90d).Within(1e-4));
            Assert.That(Moles(kernel, Int3.Zero, 4, 0), Is.Zero);
            Assert.That(Moles(kernel, Int3.Zero, 8, 0), Is.EqualTo(10f));
        });
    }

    private static readonly AtmosVoxelAddress[] SpreadSet =
    [
        new(Int3.Zero, Index(3, 1, 1)),
        new(Int3.PosX, Index(0, 1, 1)),
        new(Int3.Zero, Index(3, 2, 1)),
        new(Int3.Zero, Index(1, 1, 1)),
        new(Int3.NegZ, Index(2, 2, 3))
    ];

    [Test]
    public void VoxelSet_InputOrderAndDuplicates_DoNotChangeTheResultBits()
    {
        var forward = CreateKernel();
        var reversed = CreateKernel();
        FillEverything(forward);
        FillEverything(reversed);
        var before = Totals(forward);

        forward.SetVoxelSetClassification(SpreadSet, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        reversed.SetVoxelSetClassification(
            [.. SpreadSet.Reverse(), SpreadSet[2], SpreadSet[0]],
            VoxelClassification.RoomSolid,
            GasDisplacement.Displace);

        Assert.That(
            reversed.CaptureCheckpoint().ComputeStateHash(),
            Is.EqualTo(forward.CaptureCheckpoint().ComputeStateHash()));

        AssertConserved(before, forward);
    }

    // The box runs from x = 2 into the +X chunk, so both edits pool across the chunk edge.
    [Test]
    public void VoxelSet_ShapedLikeABox_MatchesTheBoxEdit()
    {
        var set = CreateKernel();
        var box = CreateKernel();
        FillEverything(set);
        FillEverything(box);

        var voxels = new List<AtmosVoxelAddress>();
        for (int z = 1; z <= 2; z++)
        for (int y = 1; y <= 2; y++)
        for (int x = 2; x <= 5; x++)
            voxels.Add(new AtmosVoxelAddress(x < Size ? Int3.Zero : Int3.PosX, Index(x % Size, y, z)));

        set.SetVoxelSetClassification(voxels, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        box.EditVoxelBox(
            new EditVoxelBoxOperation(
                new Int3(2, 1, 1),
                new Int3(5, 2, 2),
                AtmosVoxelBoxParts.Classification,
                VoxelClassification.RoomSolid,
                VoxelFaces.None,
                0f,
                0f,
                0f,
                [],
                GasDisplacement.Displace));

        Assert.That(set.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(box.CaptureCheckpoint().ComputeStateHash()));
    }

    // This per-chunk field clears on vacuum, like the field that a fixed-length member of a mod's
    // [ChunkComponent(ClearOnVacuum = true)] registers. A box over a whole chunk resets it through
    // AtmosChunk.SetChunkToVacuum. The per-voxel clear skips fixed-length fields, so a voxel set over the same chunk
    // kept it until the set took the whole-chunk path.
    private static readonly ChunkFieldDescriptor<int> ChunkWideVacuumField = ChunkFieldRegistry.Register<int>(
        $"{typeof(GasDisplacementTests).FullName}/chunk-wide-vacuum",
        captureForRollback: true,
        length: 2,
        clearOnVacuum: true);

    [TestCase(GasDisplacement.Delete)]
    [TestCase(GasDisplacement.Displace)]
    public void VoxelSet_OverAWholeChunk_MatchesTheBoxEdit_AndClearsItsPerChunkVacuumFields(GasDisplacement displacement)
    {
        var set = CreateKernel();
        var box = CreateKernel();
        foreach (var kernel in new[] { set, box })
        {
            FillEverything(kernel);
            int[] values = kernel.GetOrCreateChunkField(Int3.Zero, ChunkWideVacuumField);
            values[0] = 7;
            values[1] = 9;
        }

        var voxels = new List<AtmosVoxelAddress>();
        for (int index = 0; index < Size * Size * Size; index++)
            voxels.Add(new AtmosVoxelAddress(Int3.Zero, (ushort)index));

        set.SetVoxelSetClassification(voxels, VoxelClassification.RoomSolid, displacement);
        box.EditVoxelBox(
            new EditVoxelBoxOperation(
                Int3.Zero,
                new Int3(Size - 1, Size - 1, Size - 1),
                AtmosVoxelBoxParts.Classification,
                VoxelClassification.RoomSolid,
                VoxelFaces.None,
                0f,
                0f,
                0f,
                [],
                displacement));

        Assert.Multiple(() =>
        {
            Assert.That(Chunk(set, Int3.Zero).TryGetField(ChunkWideVacuumField, out int[]? values), Is.True);
            Assert.That(values, Is.EqualTo(new[] { 0, 0 }));
            Assert.That(set.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(box.CaptureCheckpoint().ComputeStateHash()));
        });
    }

    // The codec reader treats more than MaxChunkCount chunks as corrupt. Thus the kernel and the writer refuse such a
    // set before it changes state or gets into a recording.
    [Test]
    public void VoxelSet_OverTheChunkLimit_IsRejectedByTheKernelAndTheWriter()
    {
        var voxels = new AtmosVoxelAddress[SetVoxelSetClassificationOperation.MaxChunkCount + 1];
        for (int index = 0; index < voxels.Length; index++)
            voxels[index] = new AtmosVoxelAddress(new Int3(index, 0, 0), 0);

        var kernel = CreateKernel();
        FillEverything(kernel);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();

        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                kernel.SetVoxelSetClassification(voxels, VoxelClassification.RoomSolid, GasDisplacement.Displace));

            Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
            Assert.Throws<ArgumentException>(() =>
                Encode(new SetVoxelSetClassificationOperation(voxels, VoxelClassification.RoomSolid)));

            Assert.That(
                SetVoxelSetClassificationOperation.CountChunks(voxels[..^1]),
                Is.EqualTo(SetVoxelSetClassificationOperation.MaxChunkCount));
        });
    }

    [Test]
    public void VoxelSet_RecordsAndDecodesAReadOnlyVoxelList()
    {
        var operation = new SetVoxelSetClassificationOperation(
            [.. SpreadSet.Order()],
            VoxelClassification.RoomSolid,
            GasDisplacement.Displace);

        var decoded = (SetVoxelSetClassificationOperation)RoundTrip(operation);
        Assert.That(decoded.Voxels, Is.Not.InstanceOf<AtmosVoxelAddress[]>());
    }

    [Test]
    public void VoxelSet_ReplaysFromItsEncodedOperation()
    {
        var direct = CreateKernel();
        var replayed = CreateKernel();
        FillEverything(direct);
        FillEverything(replayed);

        direct.SetVoxelSetClassification(SpreadSet, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        var operation = new SetVoxelSetClassificationOperation(
            [.. SpreadSet.Order()],
            VoxelClassification.RoomSolid,
            GasDisplacement.Displace);

        var decoded = (SetVoxelSetClassificationOperation)RoundTrip(operation);
        replayed.ApplyRecordedOperation(decoded);

        Assert.Multiple(() =>
        {
            Assert.That(decoded.Voxels, Is.EqualTo(operation.Voxels));
            Assert.That(decoded.Classification, Is.EqualTo(operation.Classification));
            Assert.That(decoded.Displacement, Is.EqualTo(GasDisplacement.Displace));
            // Classification, mode and chunk count, then three chunks with a position, a count and their indices.
            Assert.That(Encode(operation), Has.Length.EqualTo(4 + 1 + 4 + 3 * (12 + 4) + 5 * 2));
            Assert.That(
                replayed.CaptureCheckpoint().ComputeStateHash(),
                Is.EqualTo(direct.CaptureCheckpoint().ComputeStateHash()));
        });
    }

    // The codec writes the voxels grouped by chunk, so a list in another order or with a repeat has no encoding.
    [Test]
    public void VoxelSetCodec_RejectsAListOutOfCanonicalOrder()
    {
        AtmosVoxelAddress first = new(Int3.Zero, 2);
        AtmosVoxelAddress second = new(Int3.Zero, 5);
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() =>
                Encode(new SetVoxelSetClassificationOperation([second, first], VoxelClassification.RoomSolid)));

            Assert.Throws<ArgumentException>(() =>
                Encode(new SetVoxelSetClassificationOperation([first, first], VoxelClassification.RoomSolid)));
        });

        byte[] swappedVoxels = Encode(new SetVoxelSetClassificationOperation([first, second], VoxelClassification.RoomSolid));
        (swappedVoxels[^4], swappedVoxels[^2]) = (swappedVoxels[^2], swappedVoxels[^4]);

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(VoxelClassification.RoomSolid);
            writer.Write((byte)GasDisplacement.Delete);
            writer.Write(2);
            foreach (var chunk in new[] { Int3.PosX, Int3.Zero })
            {
                AtmosReplayCodec.WriteInt3(writer, chunk);
                writer.Write(1);
                writer.Write((ushort)1);
            }
        }

        foreach (byte[] bytes in new[] { swappedVoxels, stream.ToArray() })
        {
            using var reader = new BinaryReader(new MemoryStream(bytes));
            Assert.Throws<InvalidDataException>(() =>
                AtmosReplayCodec.ReadOperation(reader, (ushort)AtmosOperationCode.SetVoxelSetClassification, 1024));
        }
    }

    [Test]
    public void VoxelSet_RejectsAnUnknownChunkOrVoxel_BeforeAnyChange()
    {
        var kernel = CreateKernel();
        FillEverything(kernel);
        ulong before = kernel.CaptureCheckpoint().ComputeStateHash();
        var open = new AtmosVoxelAddress(Int3.Zero, Index(1, 1, 1));

        Assert.Multiple(() =>
        {
            Assert.Throws<KeyNotFoundException>(() => kernel.SetVoxelSetClassification(
                [open, new AtmosVoxelAddress(new Int3(5, 5, 5), 0)],
                VoxelClassification.RoomSolid,
                GasDisplacement.Displace));

            Assert.Throws<ArgumentOutOfRangeException>(() => kernel.SetVoxelSetClassification(
                [open, new AtmosVoxelAddress(Int3.PosX, Size * Size * Size)],
                VoxelClassification.RoomSolid));

            Assert.Throws<ArgumentOutOfRangeException>(() => kernel.SetVoxelSetClassification(
                [open],
                VoxelClassification.RoomSolid,
                (GasDisplacement)2));
        });

        Assert.That(kernel.CaptureCheckpoint().ComputeStateHash(), Is.EqualTo(before));
    }

    // A registry that shrank leaves channels whose gas has no pool slot. The pooling of such a channel used an index
    // past the end of the pool, or the slot of another region.
    [Test]
    public void StaleGasChannel_IsDeleted_AndTheRegisteredGasStillMoves()
    {
        var kernel = CreateKernel();
        ushort source = Index(1, 1, 1);
        SetMoles(kernel, Int3.Zero, source, 2f, 3f, 300f);
        var config = new AtmosConfig();
        config.GasRegistry.Add(new GasProperties { Name = "Heavy", MolarHeatCapacityAtConstantVolume = HeavyCv });
        kernel.SetAtmosConfig(config.CreateSnapshot());

        kernel.SetVoxelClassification(Int3.Zero, source, VoxelClassification.RoomSolid, GasDisplacement.Displace);

        ushort[] receivers =
        [
            Index(0, 1, 1), Index(2, 1, 1), Index(1, 0, 1), Index(1, 2, 1), Index(1, 1, 0), Index(1, 1, 2)
        ];

        Assert.Multiple(() =>
        {
            Assert.That(receivers.Sum(index => (double)Moles(kernel, Int3.Zero, index, 0)), Is.EqualTo(2d).Within(1e-6));
            Assert.That(receivers.Sum(index => Moles(kernel, Int3.Zero, index, 1)), Is.Zero);
        });
    }

    [Test]
    public void BoxCodec_RefusesADisplacementWithoutTheClassificationPart()
    {
        var edit = new EditVoxelBoxOperation(
            Int3.Zero,
            new Int3(1, 1, 1),
            AtmosVoxelBoxParts.Temperature,
            default,
            VoxelFaces.None,
            0f,
            300f,
            0f,
            [],
            GasDisplacement.Displace);

        Assert.Throws<ArgumentException>(() => Encode(edit));
    }

    // An edit over 80 chunks marks every one of them and grows the source buffer past the retention limit. Neither
    // may outlive the edit, while a small edit after it keeps its one chunk of marks for the next small edit.
    [Test]
    public void LargeEdit_ReleasesItsScratch_AndASmallEditKeepsItsMarks()
    {
        var config = CreateConfig();
        var kernel = new AtmosKernel(Size, Size, Size);
        kernel.SetAtmosConfig(config);
        var chunks = new Dictionary<Int3, AtmosChunk>();
        for (int x = 0; x < 80; x++)
        {
            kernel.CreateAndRegisterChunk(new Int3(x, 0, 0), Size, Size, Size);
            chunks[new Int3(x, 0, 0)] = Chunk(kernel, new Int3(x, 0, 0));
        }

        var displacement = new ClassificationDisplacement();
        displacement.Begin();
        foreach (var chunk in chunks.Values)
        {
            for (int index = 0; index < chunk.VoxelCount; index++)
                displacement.AddEditedVoxel(chunk, (ushort)index);
        }

        displacement.Gather(chunks, config);
        displacement.Deposit(config);
        Assert.That(displacement.RetainedScratch, Is.EqualTo((0, 0)));

        for (int edit = 0; edit < 2; edit++)
        {
            displacement.Begin();
            displacement.AddEditedVoxel(chunks[Int3.Zero], Index(1, 1, 1));
            displacement.Gather(chunks, config);
            displacement.Deposit(config);
            Assert.That(displacement.RetainedScratch.MarkedChunks, Is.EqualTo(1));
        }
    }
}