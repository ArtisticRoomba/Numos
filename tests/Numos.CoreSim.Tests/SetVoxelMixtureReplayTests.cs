using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.Maths;

namespace Numos.CoreSim.Tests;

public class SetVoxelMixtureReplayTests
{
    private static readonly ChunkFieldDescriptor<int> VacuumCleared = ChunkFieldRegistry.Register<int>(
        $"{typeof(SetVoxelMixtureReplayTests).FullName}/vacuum-cleared", true, null, clearOnVacuum: true);

    private static readonly ChunkFieldDescriptor<int> VacuumKept = ChunkFieldRegistry.Register<int>(
        $"{typeof(SetVoxelMixtureReplayTests).FullName}/vacuum-kept", true, null);

    // The operation carries no fields, so replay must reset them from the amounts, as the recorded write did.
    [Test]
    public void Apply_WithNoGas_ClearsClearOnVacuumFieldsAtThatVoxel()
    {
        var kernel = new AtmosKernel(2, 1, 1);
        kernel.CreateAndRegisterChunk(Int3.Zero, 2, 1, 1);
        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        int gasChannel = chunk.GetOrCreateGasChannel(0);
        chunk.ActiveGases[gasChannel].Moles.AsSpan().Fill(1f);
        int[] cleared = chunk.GetOrCreateField(VacuumCleared);
        int[] kept = chunk.GetOrCreateField(VacuumKept);
        Array.Fill(cleared, 5);
        Array.Fill(kept, 5);
        var operation = new SetVoxelMixtureOperation(
            Int3.Zero, 1, 293.15f, 0f, 0f, [new AtmosGasAmount(0, 0f)]);

        kernel.ApplyRecordedOperation(operation);

        Assert.Multiple(() =>
        {
            Assert.That(cleared, Is.EqualTo(new[] { 5, 0 }));
            Assert.That(kept, Is.EqualTo(new[] { 5, 5 }));
        });
    }

    [Test]
    public void Apply_WithGas_KeepsClearOnVacuumFields()
    {
        var kernel = new AtmosKernel(2, 1, 1);
        kernel.CreateAndRegisterChunk(Int3.Zero, 2, 1, 1);
        Assert.That(kernel.TryGetChunk(Int3.Zero, out var chunk), Is.True);
        int[] cleared = chunk.GetOrCreateField(VacuumCleared);
        Array.Fill(cleared, 5);
        var operation = new SetVoxelMixtureOperation(
            Int3.Zero, 1, 293.15f, 100f, 20f, [new AtmosGasAmount(0, 1f)]);

        kernel.ApplyRecordedOperation(operation);

        Assert.That(cleared, Is.EqualTo(new[] { 5, 5 }));
    }
}
