using Numos.API;
using Numos.Maths;

namespace Numos.CoreSim.IntegrationTests;

/// <summary>
///     Covers the transfer batch's handling of a stored amount that no supported write can create. The test writes the
///     amount into the chunk's internal storage inside the stage, before the batch reads it.
/// </summary>
[TestFixture]
public sealed class TransferStoredAmountTests
{
    private const string StageName = "tests/transfers/stored-amount";
    private const int ChunkSide = 4;
    private const ushort SourceVoxel = 6;
    private const int MissingGas = 5;

    public enum MoveForm
    {
        PerGas,
        Lane,
        GasSpan
    }

    /// <summary>
    ///     A stored amount below zero holds nothing to give. Read as a negative held amount, the share would turn the
    ///     debit into a credit and the credit into a debit. Then the target would lose gas to the source. The second
    ///     debit is of a gas the source has no channel for, which also holds nothing. A lane reads the held amount on
    ///     one path and the two cell forms read it on another, so the test runs each form.
    /// </summary>
    [TestCase(MoveForm.PerGas)]
    [TestCase(MoveForm.Lane)]
    [TestCase(MoveForm.GasSpan)]
    public void Share_NegativeStoredAmountGivesNothing(MoveForm form)
    {
        using var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        AtmosSimulation first = world.CreateSimulation(ChunkSide, ChunkSide, ChunkSide);
        AtmosSimulation second = world.CreateSimulation(ChunkSide, ChunkSide, ChunkSide);
        AtmosChunkHandle source = SimSetup.CreateOpenChunk(first, Int3.Zero);
        AtmosChunkHandle target = SimSetup.CreateOpenChunk(second, Int3.Zero);
        first.AddGasToVoxel(source, SourceVoxel, 0, 1f, 300f);
        second.AddGasToVoxel(target, SourceVoxel, 0, 2f, 300f);
        second.AddGasToVoxel(target, SourceVoxel + 1, 0, 2f, 300f);
        float[] perGas = new float[MissingGas + 1];
        perGas[0] = 0.5f;
        perGas[MissingGas] = 0.5f;
        AtmosCommitDiagnostics result = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosSolverChunk chunk = context.Chunks(first)[0];
                AtmosChunk storage = chunk.Chunk;
                storage.ActiveGases[storage.FindGasChannel(0)].Moles[SourceVoxel] = -1f;
                AtmosTransferCell from = Cell(context, first, source, SourceVoxel);
                AtmosTransferCell to = Cell(context, second, target, SourceVoxel);
                AtmosTransferCell other = Cell(context, second, target, SourceVoxel + 1);
                AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
                switch (form)
                {
                    case MoveForm.PerGas:
                        transfers.Move(from, to, 0, 0.5f);
                        transfers.Move(from, other, MissingGas, 0.5f);
                        break;
                    case MoveForm.Lane:
                        AtmosTransferLane lane = transfers.Lane(chunk);
                        lane.Move(SourceVoxel, to, 0, 0.5f);
                        lane.Move(SourceVoxel, other, MissingGas, 0.5f);
                        break;
                    default:
                        transfers.Move(from, to, perGas);
                        break;
                }

                result = transfers.Apply();
            });

        world.Tick();

        ChunkReadback after = ChunkReadback.Read(second, target);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Moles(after, SourceVoxel, 0), Is.EqualTo(2f));
            Assert.That(Moles(after, SourceVoxel, MissingGas), Is.Zero);
            Assert.That(Moles(after, SourceVoxel + 1, 0), Is.EqualTo(2f));
            Assert.That(Moles(after, SourceVoxel + 1, MissingGas), Is.Zero);
            Assert.That(result.DebitsScaled, Is.EqualTo(2));
            Assert.That(result.SmallestScale, Is.Zero);
        }
    }

    private static AtmosTransferCell Cell(
        AtmosWorldSolverContext context, AtmosSimulation simulation, AtmosChunkHandle chunk, ushort voxel)
    {
        Assert.That(context.TryGetTransferCell(simulation.GetCellRef(chunk, voxel), out AtmosTransferCell cell), Is.True);
        return cell;
    }

    private static float Moles(ChunkReadback chunk, ushort voxel, int gasId)
    {
        for (int column = 0; column < chunk.ActiveGasCount; column++)
        {
            if (chunk.GetGasChannel(column).GasId == gasId)
                return chunk.GetGasChannel(column).Moles[voxel];
        }

        return 0f;
    }
}
