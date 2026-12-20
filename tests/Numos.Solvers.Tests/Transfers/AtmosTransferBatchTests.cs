using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Testing;

namespace Numos.Solvers.Tests.Transfers;

[TestFixture]
[NonParallelizable]
public sealed class AtmosTransferBatchTests
{
    private const string StageName = "tests/transfers/stage";
    private const int ChunkSide = 4;
    private const int VoxelsPerChunk = ChunkSide * ChunkSide * ChunkSide;
    private const int FirstChunks = 4;

    [Test]
    public void Moves_KeepEveryGasAndTheEnergyAcrossChunksSimulationsAndPages()
    {
        using var world = CreateWorld(out var first, out var second, out var mixture);
        var before = Measure(world, first, second, mixture);
        var plan = TransferPlan.Random(7, 120, 0.0, false);
        AtmosCommitDiagnostics result = default;
        world.Solvers.Register(StageName, context => result = RunDirect(context, first, second, mixture, plan));

        world.Tick();

        var after = Measure(world, first, second, mixture);
        using (Assert.EnterMultipleScope())
        {
            for (int gas = 0; gas < Totals.GasCount; gas++)
                Assert.That(after.Moles[gas], Is.EqualTo(before.Moles[gas]).Within(1e-6).Percent, $"gas {gas}");

            Assert.That(after.Energy, Is.EqualTo(before.Energy).Within(1e-5).Percent);
            Assert.That(result.DebitsScaled, Is.GreaterThan(0), "The plan overdraws some cells, so Share scales.");
            Assert.That(result.Repairs, Is.EqualTo(default(AtmosCommitRepairs)));
        }
    }

    [Test]
    public void Conducts_KeepTheEnergyAndEveryMoleBit()
    {
        using var world = CreateWorld(out var first, out var second, out var mixture);
        var before = Measure(world, first, second, mixture);
        float[] molesBefore = MoleBits(first, second);
        float[] temperaturesBefore = Temperatures(first, second);
        var plan = TransferPlan.Random(11, 80, 1.0);
        world.Solvers.Register(StageName, context => RunDirect(context, first, second, mixture, plan));

        world.Tick();

        var after = Measure(world, first, second, mixture);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(MoleBits(first, second), Is.EqualTo(molesBefore));
            Assert.That(after.Energy, Is.EqualTo(before.Energy).Within(1e-5).Percent);
            Assert.That(Temperatures(first, second), Is.Not.EqualTo(temperaturesBefore), "The plan moves heat.");
        }
    }

    [Test]
    public void Lanes_GiveTheSameBitsForOneTwoAndEightWorkers()
    {
        // Several lanes feed the same target chunks, so the per-target order rests on the reservation. Some lanes
        // revisit a source voxel, which takes the dictionary path of the overdraw. The lanes open in reverse grid
        // order and take appends from a Parallel.For, so neither the open order nor the append thread can leak in.
        // The plan conducts heat out of cells that its moves nearly drain, so commits clamp at 0 K. Checked mode is
        // off, so the clamps count instead of throwing, and they must count the same for every worker count.
        var plan = TransferPlan.Random(3, 200, 0.2);
        var hashes = new AtmosWorldStateHash[3];
        int[] workers = [1, 2, 8];
        for (int run = 0; run < workers.Length; run++)
        {
            using var scope = new AtmosWorkerCountScope(workers[run]);
            using var world = CreateWorld(out var first, out var second, out var mixture);
            world.Solvers.CheckedCommits = false;
            world.Solvers.Register(StageName, context => RunLanes(context, first, second, mixture, plan));
            world.Tick(3);
            hashes[run] = world.ComputeStateHash();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(hashes[1], Is.EqualTo(hashes[0]));
            Assert.That(hashes[2], Is.EqualTo(hashes[0]));
        }
    }

    [Test]
    public void Lanes_GiveTheBitsOfTheSameRecordsAppendedDirectly()
    {
        // The direct records come lane by lane in grid order, which is the batch order of the lanes. Direct records
        // scale and net through the row tables of the direct path. Lanes scale and net through the run path and the
        // buckets. Thus the two paths must sum each cell's debits, nets, and heat in the same order. The mixture page
        // lacks gas 1 and gets it from a credit, so its channels are out of gas order. The direct path thus copies its
        // nets into channel order.
        var plan = TransferPlan.Random(13, 200, 0.2);
        var hashes = new AtmosWorldStateHash[2];
        for (int run = 0; run < hashes.Length; run++)
        {
            bool lanes = run == 1;
            using var world = CreateWorld(out var first, out var second, out var mixture);
            world.Solvers.CheckedCommits = false;
            world.Solvers.Register(
                StageName,
                context =>
                {
                    if (lanes)
                        RunLanes(context, first, second, mixture, plan);
                    else
                        RunDirect(context, first, second, mixture, plan);
                });

            world.Tick(2);
            hashes[run] = world.ComputeStateHash();
        }

        Assert.That(hashes[1], Is.EqualTo(hashes[0]));
    }

    [Test]
    public void MoveOfEveryGas_GivesTheBitsOfOneMovePerGas()
    {
        // The spans hold zeros, which append nothing, and a negative amount, which checked mode off drops. The amounts
        // overdraw some cells, and gas 3 is new to every target. One stage appends a span per cell pair, and the
        // other one move per gas in gas order, so both batches hold the same records.
        const int gasCount = 4;
        var random = new Random(17);
        var pairs = new (int From, int To, float[] Moles)[150];
        for (int index = 0; index < pairs.Length; index++)
        {
            float[] moles = new float[gasCount];
            for (int gasId = 0; gasId < gasCount; gasId++)
            {
                double draw = random.NextDouble();
                moles[gasId] = draw < 0.2 ? 0f : (float)(draw * 0.5);
            }

            if (index % 37 == 0)
                moles[1] = -0.1f;

            pairs[index] = (random.Next(0, TransferPlan.CellCount), random.Next(0, TransferPlan.CellCount), moles);
        }

        var hashes = new AtmosWorldStateHash[2];
        for (int run = 0; run < hashes.Length; run++)
        {
            bool spans = run == 1;
            using var world = CreateWorld(out var first, out var second, out var mixture);
            world.Solvers.CheckedCommits = false;
            AtmosChunkHandle source = new(new Int3(1, 0, 0));
            for (ushort voxel = 0; voxel < SolidVoxel; voxel += 4)
                first.AddGasToVoxel(source, voxel, 3, 0.3f, 280f + voxel);

            world.Solvers.Register(
                StageName,
                context =>
                {
                    AtmosTransferCell[] cells = Cells(context, first, second, mixture);
                    var transfers = context.BeginTransfers(AtmosOverdraw.Share);
                    foreach ((int from, int to, float[] moles) in pairs)
                    {
                        if (spans)
                        {
                            transfers.Move(cells[from], cells[to], moles);
                            continue;
                        }

                        for (int gasId = 0; gasId < moles.Length; gasId++)
                            transfers.Move(cells[from], cells[to], gasId, moles[gasId]);
                    }

                    transfers.Apply();
                });

            world.Tick(2);
            hashes[run] = world.ComputeStateHash();
        }

        Assert.That(hashes[1], Is.EqualTo(hashes[0]));
    }

    [Test]
    public void DirectConducts_ComeBeforeTheLanes()
    {
        // A batch with lanes takes direct conducts. They come first in batch order. Thus the batch gives the bits of a
        // direct batch that appends the conducts, then the lane records lane by lane.
        var plan = TransferPlan.Random(19, 120, 0.0);
        var conducts = new (int From, int To, double Heat)[40];
        var random = new Random(23);
        for (int index = 0; index < conducts.Length; index++)
        {
            conducts[index] = (
                random.Next(0, TransferPlan.CellCount), random.Next(0, TransferPlan.CellCount),
                (random.NextDouble() - 0.5) * 40.0);
        }

        var hashes = new AtmosWorldStateHash[2];
        for (int run = 0; run < hashes.Length; run++)
        {
            bool lanes = run == 1;
            using var world = CreateWorld(out var first, out var second, out var mixture);
            world.Solvers.CheckedCommits = false;
            world.Solvers.Register(
                StageName,
                context =>
                {
                    AtmosTransferCell[] cells = Cells(context, first, second, mixture);
                    var transfers = context.BeginTransfers(AtmosOverdraw.Share);
                    var chunkLanes = new AtmosTransferLane[FirstChunks];
                    if (lanes)
                    {
                        var chunks = context.Chunks(first);
                        for (int chunk = 0; chunk < FirstChunks; chunk++)
                            chunkLanes[chunk] = transfers.Lane(chunks[chunk]);
                    }

                    foreach ((int from, int to, double heat) in conducts)
                        transfers.Conduct(cells[from], cells[to], heat);

                    for (int chunk = 0; chunk < FirstChunks; chunk++)
                    {
                        foreach (var record in plan.Lanes[chunk])
                        {
                            var from = cells[chunk * VoxelsPerChunk + record.From];
                            var to = cells[record.Target];
                            if (lanes && record.Vent)
                                chunkLanes[chunk].Vent(record.From, record.GasId, record.Moles);
                            else if (lanes)
                                chunkLanes[chunk].Move(record.From, to, record.GasId, record.Moles);
                            else if (record.Vent)
                                transfers.Vent(from, record.GasId, record.Moles);
                            else
                                transfers.Move(from, to, record.GasId, record.Moles);
                        }
                    }

                    transfers.Apply();
                });

            world.Tick(2);
            hashes[run] = world.ComputeStateHash();
        }

        Assert.That(hashes[1], Is.EqualTo(hashes[0]));
    }

    [Test]
    public void Lanes_KeepEveryGasAndTheEnergy()
    {
        using var world = CreateWorld(out var first, out var second, out var mixture);
        var before = Measure(world, first, second, mixture);
        var plan = TransferPlan.Random(5, 200, 0.0, false);
        world.Solvers.Register(StageName, context => RunLanes(context, first, second, mixture, plan));

        world.Tick();

        var after = Measure(world, first, second, mixture);
        using (Assert.EnterMultipleScope())
        {
            for (int gas = 0; gas < Totals.GasCount; gas++)
                Assert.That(after.Moles[gas], Is.EqualTo(before.Moles[gas]).Within(1e-6).Percent, $"gas {gas}");

            Assert.That(after.Energy, Is.EqualTo(before.Energy).Within(1e-5).Percent);
        }
    }

    [Test]
    public void Overdraw_ScalesEachDebitTowardZero()
    {
        // The test makes three debits of 1 mol from 2 mol. The exact share 2/3 rounds up as a float, so each debit
        // takes the float below it. Thus the three never add up to more than the cell holds.
        using var world = CreateWorld(out var first, out var second, out _);
        AtmosChunkHandle source = new(new Int3(0, 0, 0));
        ushort sourceVoxel = 5;
        SetMoles(first, source, sourceVoxel, 0, 2f);
        AtmosCommitDiagnostics result = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var transfers = context.BeginTransfers(AtmosOverdraw.Share);
                var from = Cell(context, first, source, sourceVoxel);
                for (ushort target = 0; target < 3; target++)
                    transfers.Move(from, Cell(context, second, default, target), 0, 1f);

                result = transfers.Apply();
            });

        float[] targetsBefore = new float[3];
        for (ushort target = 0; target < 3; target++)
            targetsBefore[target] = Moles(second, default, target, 0);

        world.Tick();

        float share = MathF.BitDecrement((float)(2.0 / 3.0));
        Assert.That((double)(float)(2.0 / 3.0), Is.GreaterThan(2.0 / 3.0), "The case needs a share that rounds up.");
        using (Assert.EnterMultipleScope())
        {
            for (ushort target = 0; target < 3; target++)
            {
                Assert.That(Moles(second, default, target, 0), Is.EqualTo((float)(targetsBefore[target] + (double)share)));
            }

            Assert.That(Moles(first, source, sourceVoxel, 0), Is.EqualTo((float)(2.0 - 3.0 * share)));
            Assert.That(Moles(first, source, sourceVoxel, 0), Is.GreaterThan(0f));
            Assert.That(result.DebitsScaled, Is.EqualTo(3));
            Assert.That(result.SmallestScale, Is.EqualTo(2.0 / 3.0));
        }
    }

    [TestCase(AtmosOverdraw.Fail, true, true)]
    [TestCase(AtmosOverdraw.Fail, false, false)]
    [TestCase(AtmosOverdraw.Share, true, false)]
    public void Overdraw_ThrowsOnlyForFailInCheckedMode(AtmosOverdraw overdraw, bool isChecked, bool throws)
    {
        using var world = CreateWorld(out var first, out var second, out _);
        world.Solvers.CheckedCommits = isChecked;
        AtmosChunkHandle source = new(new Int3(0, 0, 0));
        SetMoles(first, source, 1, 0, 1f);
        AtmosCommitDiagnostics result = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var transfers = context.BeginTransfers(overdraw);
                transfers.Move(Cell(context, first, source, 1), Cell(context, second, default, 1), 0, 3f);
                result = transfers.Apply();
            });

        if (throws)
        {
            Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains("Share"));
            return;
        }

        world.Tick();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.DebitsScaled, Is.EqualTo(1));
            Assert.That(result.SmallestScale, Is.EqualTo(1.0 / 3.0).Within(1e-12));
            Assert.That(Moles(first, source, 1, 0), Is.Zero);
        }
    }

    [Test]
    public void Credits_OrderSimulationsThenGridPositionsThenPages()
    {
        using var world = CreateWorld(out var first, out var second, out var mixture);
        var west = SimSetup.CreateOpenChunk(first, new Int3(-2, 0, 0));
        var fartherWest = SimSetup.CreateOpenChunk(second, new Int3(-8, 0, 0));
        first.AddGasToVoxel(west, 0, 7, 1f, 300f);
        first.AddGasToVoxel(default, 0, 5, 1f, 300f);
        second.AddGasToVoxel(fartherWest, 0, 6, 1f, 300f);
        mixture.AddGas(3, 1f, 300f);
        world.Solvers.Register(
            StageName,
            context =>
            {
                var target = Cell(context, second, default, 9);
                Assert.That(context.GasMixtures.TryGetPage(mixture.CellRef, out var page), Is.True);
                var transfers = context.BeginTransfers();
                transfers.Lane(page).Move(mixture.CellRef.LocalVoxelIndex, target, 3, 0.25f);
                transfers.Lane(context.Chunks(second)[0]).Move(0, target, 6, 0.25f);
                transfers.Lane(context.Chunks(first)[1]).Move(0, target, 5, 0.25f);
                transfers.Lane(context.Chunks(first)[0]).Move(0, target, 7, 0.25f);
                transfers.Apply();
            });

        world.Tick();
        Assert.That(ChannelOrder(second), Is.EqualTo(new[] { 0, 1, 2, 7, 5, 6, 3 }));
    }

    [Test]
    public void Credits_CreateChannelsInBatchOrder()
    {
        // The lanes open in reverse grid order, but the lane of chunk 0 comes first in the batch. Thus its gas gets the
        // first new channel of the target.
        using var world = CreateWorld(out var first, out var second, out _);
        AtmosChunkHandle chunk0 = new(new Int3(0, 0, 0));
        AtmosChunkHandle chunk1 = new(new Int3(1, 0, 0));
        first.AddGasToVoxel(chunk0, 0, 7, 1f, 300f);
        first.AddGasToVoxel(chunk1, 0, 6, 1f, 300f);
        first.AddGasToVoxel(chunk1, 0, 5, 1f, 300f);
        world.Solvers.Register(
            StageName,
            context =>
            {
                var chunks = context.Chunks(first);
                var transfers = context.BeginTransfers();
                var lane1 = transfers.Lane(chunks[1]);
                var lane0 = transfers.Lane(chunks[0]);
                var target = Cell(context, second, default, 9);
                lane1.Move(0, target, 6, 0.25f);
                lane1.Move(0, target, 5, 0.25f);
                lane0.Move(0, target, 7, 0.25f);
                transfers.Apply();

                var destination = context.Chunks(second)[0];
                Assert.That(destination.ColumnOf(7), Is.EqualTo(3));
                Assert.That(destination.Moles(5)[9], Is.EqualTo(0.25f));
            });

        world.Tick();

        Assert.That(ChannelOrder(second), Is.EqualTo(new[] { 0, 1, 2, 7, 6, 5 }));
    }

    private static int[] ChannelOrder(AtmosSimulation simulation)
    {
        var view = ChunkReadback.Read(simulation, default);
        int[] order = new int[view.ActiveGasCount];
        for (int column = 0; column < order.Length; column++)
            order[column] = view.GetGasChannel(column).GasId;

        return order;
    }

    [Test]
    public void PageCells_UseTheirOwnVolume()
    {
        using var world = CreateWorld(out var first, out _, out var mixture);
        AtmosChunkHandle source = new(new Int3(0, 0, 0));
        float sourceTemperature = ChunkReadback.Read(first, source).Temperature[2];
        float mixtureMoles = mixture.TotalMoles;
        float mixtureTemperature = mixture.Temperature;
        world.Solvers.Register(
            StageName,
            context =>
            {
                Assert.That(context.TryGetTransferCell(mixture.CellRef, out var canister), Is.True);
                var transfers = context.BeginTransfers();
                transfers.Move(Cell(context, first, source, 2), canister, 0, 0.5f);
                transfers.Apply();
            });

        world.Tick();

        var config = world.Config;
        float expectedMoles = mixtureMoles + 0.5f;
        float pressure = config.CalculatePressure(
            mixture.TotalMoles,
            mixture.Temperature,
            AtmosPhysicalConstants.MolarGasConstant / mixture.Volume);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mixture.TotalMoles, Is.EqualTo(expectedMoles).Within(1e-6f));
            Assert.That(mixture.Pressure, Is.EqualTo(pressure).Within(1e-4).Percent);
            Assert.That(mixture.Temperature, Is.LessThan(mixtureTemperature).And.GreaterThan(sourceTemperature));
        }
    }

    [Test]
    public void PageLane_MovesGasIntoTheGrid()
    {
        using var world = CreateWorld(out var first, out _, out var mixture);
        float gridBefore = Moles(first, default, 4, 2);
        float mixtureBefore = mixture.GetMoles(2);
        world.Solvers.Register(
            StageName,
            context =>
            {
                Assert.That(context.TryGetTransferCell(mixture.CellRef, out var canister), Is.True);
                Assert.That(context.GasMixtures.TryGetPage(mixture.CellRef, out var page), Is.True);
                var transfers = context.BeginTransfers();
                transfers.Lane(page).Move(mixture.CellRef.LocalVoxelIndex, Cell(context, first, default, 4), 2, 0.25f);
                transfers.Apply();
            });

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mixture.GetMoles(2), Is.EqualTo((float)(mixtureBefore - 0.25)));
            Assert.That(Moles(first, default, 4, 2), Is.EqualTo((float)(gridBefore + 0.25)));
        }
    }

    [Test]
    public void SleepingChunk_WakesForAMoveButNotForHeat()
    {
        using var world = CreateWorld(out var first, out var second, out _);
        var third = world.CreateSimulation(ChunkSide, ChunkSide, ChunkSide);
        var heated = SimSetup.CreateOpenChunk(third, Int3.Zero);
        Fill(third, heated, 0);
        second.SleepChunk(default);
        third.SleepChunk(heated);
        bool changedHeated = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var transfers = context.BeginTransfers();
                var source = Cell(context, first, default, 3);
                transfers.Move(source, Cell(context, second, default, 3), 0, 0.125f);
                transfers.Conduct(source, Cell(context, third, heated, 3), 100.0);
                var before = context.Chunks(third)[0].Version;
                transfers.Apply();
                changedHeated = context.Chunks(third)[0].Version != before;
            });

        var versionBefore = ChunkReadback.Read(third, heated).Version;
        float temperatureBefore = ChunkReadback.Read(third, heated).Temperature[3];
        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChunkReadback.Read(second, default).IsAwake, Is.True);
            Assert.That(ChunkReadback.Read(third, heated).Temperature[3], Is.GreaterThan(temperatureBefore));
            Assert.That(ChunkReadback.Read(third, heated).IsAwake, Is.False);
            Assert.That(changedHeated, Is.True);
            Assert.That(ChunkReadback.Read(third, heated).Version, Is.Not.EqualTo(versionBefore));
        }
    }

    [Test]
    public void Misuse_Throws()
    {
        using var world = CreateWorld(out var first, out var second, out _);
        var failures = new List<string>();
        AtmosTransferBatch kept = default;
        AtmosTransferLane keptLane = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var chunks = context.Chunks(first);
                var from = Cell(context, first, default, 1);
                var to = Cell(context, second, default, 1);

                var withLane = context.BeginTransfers();
                Expect<InvalidOperationException>(failures, "second begin", () => context.BeginTransfers());
                var lane = withLane.Lane(chunks[0]);
                Expect<InvalidOperationException>(failures, "second lane", () => withLane.Lane(chunks[0]));
                Expect<InvalidOperationException>(failures, "direct move after lane", () => withLane.Move(from, to, 0, 0.1f));
                Expect<ArgumentException>(failures, "default cell", () => lane.Move(1, default, 0, 0.1f));
                Expect<ArgumentException>(failures, "solid source", () => lane.Move(SolidVoxel, to, 0, 0.1f));
                Expect<InvalidOperationException>(failures, "negative amount", () => lane.Move(1, to, 0, -0.1f));
                lane.Move(1, to, 0, 0.1f);
                withLane.Apply();
                Expect<InvalidOperationException>(failures, "second apply", () => withLane.Apply());
                Expect<InvalidOperationException>(failures, "lane after apply", () => lane.Move(1, to, 0, 0.1f));

                var direct = context.BeginTransfers();
                direct.Move(from, to, 0, 0.1f);
                Expect<InvalidOperationException>(failures, "lane after direct move", () => direct.Lane(chunks[1]));
                var writer = context.Chunks(second)[0].BeginWrite([]);
                Expect<InvalidOperationException>(failures, "open writer on a target", () => direct.Apply());
                writer.Complete();

                kept = context.BeginTransfers();
                keptLane = kept.Lane(chunks[2]);
                kept.Apply();
            });

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failures, Is.Empty);
            Assert.That(() => default(AtmosTransferBatch).Apply(), Throws.InvalidOperationException);
            Assert.That(() => kept.Apply(), Throws.InvalidOperationException);
            Assert.That(() => keptLane.Vent(1, 0, 0.1f), Throws.InvalidOperationException);
        }
    }

    [Test]
    public void CommitThatThrows_LeavesTheNextBatchExact()
    {
        // The first batch's only bucket throws at its first voxel, before it stores anything. The stage catches it
        // and applies a second batch on the same chunk. A bucket that kept the voxel slots of the first commit would
        // net the second batch's credit into a stale slot and drop it. A writer left open would make it throw.
        using var world = CreateWorld(out var first, out _, out _);
        string? caught = null;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var failing = context.BeginTransfers();
                failing.Conduct(Cell(context, first, default, 1), Cell(context, first, default, 2), 1e9);
                try
                {
                    failing.Apply();
                }
                catch (InvalidOperationException exception)
                {
                    caught = exception.Message;
                }

                var transfers = context.BeginTransfers();
                transfers.Move(Cell(context, first, default, 3), Cell(context, first, default, 2), 0, 0.125f);
                transfers.Apply();
            });

        float source = Moles(first, default, 3, 0);
        float target = Moles(first, default, 2, 0);
        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caught, Does.Contain("below 0 K"));
            Assert.That(Moles(first, default, 3, 0), Is.EqualTo((float)(source - 0.125)));
            Assert.That(Moles(first, default, 2, 0), Is.EqualTo((float)(target + 0.125)));
        }
    }

    [Test]
    public void DirectBatchOutOfGasOrder_LeavesTheNextLaneBatchExact()
    {
        // The mixture page holds gases 0 and 2, so its channels are out of gas order. The direct batch thus copies the
        // page's nets through the scratch of bucket 0. The lane batch then nets chunk 0 in bucket 0. A bucket that grew
        // some of its slot tables for the copy and not the others threw IndexOutOfRangeException here.
        using var world = CreateWorld(out var first, out var second, out var mixture);
        AtmosChunkHandle chunk0 = new(new Int3(0, 0, 0));
        float sourceBefore = Moles(first, chunk0, 2, 0);
        float targetBefore = Moles(second, default, 2, 0);
        world.Solvers.Register(
            StageName,
            context =>
            {
                var direct = context.BeginTransfers();
                Assert.That(context.TryGetTransferCell(mixture.CellRef, out var page), Is.True);
                direct.Move(page, Cell(context, second, default, 7), 0, 0.5f);
                direct.Apply();

                var withLane = context.BeginTransfers();
                withLane.Lane(context.Chunks(first)[0]).Move(2, Cell(context, second, default, 2), 0, 0.25f);
                withLane.Apply();
            });

        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Moles(first, chunk0, 2, 0), Is.EqualTo((float)(sourceBefore - 0.25)));
            Assert.That(Moles(second, default, 2, 0), Is.EqualTo((float)(targetBefore + 0.25)));
        }
    }

    [Test]
    public void OverdrawThatThrows_LeavesTheNextBatchUnscaled()
    {
        // The lane object goes back to the free list and serves the next batch. A run sum left from the batch that
        // threw would make the next debit look overdrawn.
        using var world = CreateWorld(out var first, out var second, out _);
        string? caught = null;
        AtmosCommitDiagnostics result = default;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var failing = context.BeginTransfers();
                failing.Lane(context.Chunks(first)[0]).Move(4, Cell(context, second, default, 4), 0, 3f);
                try
                {
                    failing.Apply();
                }
                catch (InvalidOperationException exception)
                {
                    caught = exception.Message;
                }

                var transfers = context.BeginTransfers(AtmosOverdraw.Share);
                transfers.Lane(context.Chunks(first)[0]).Move(4, Cell(context, second, default, 4), 0, 0.25f);
                result = transfers.Apply();
            });

        float target = Moles(second, default, 4, 0);
        world.Tick();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(caught, Does.Contain("Share"));
            Assert.That(result.DebitsScaled, Is.Zero);
            Assert.That(Moles(second, default, 4, 0), Is.EqualTo((float)(target + 0.25)));
        }
    }

    [Test]
    public void Heat_SumsInBatchOrder()
    {
        // In batch order the target sums (H − H) + 1 = 1 J. In the order the lanes opened it would sum
        // (1 − H) + H = 0, because 1 J is below the resolution of 1e17 J. The second cell takes −H and +H too, and each
        // source gives and takes back H, so no cell but the target changes.
        const double huge = 1e17;
        using var world = CreateWorld(out var first, out var second, out _);
        float temperature = 0f;
        float heatCapacity = 0f;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var chunks = context.Chunks(first);
                var target = Cell(context, second, default, 10);
                var other = Cell(context, second, default, 11);
                temperature = context.Chunks(second)[0].Temperature[10];
                heatCapacity = context.Chunks(second)[0].HeatCapacity[10];
                var transfers = context.BeginTransfers();
                var lane2 = transfers.Lane(chunks[2]);
                var lane1 = transfers.Lane(chunks[1]);
                var lane0 = transfers.Lane(chunks[0]);
                lane2.Conduct(2, target, 1.0);
                lane1.Conduct(1, target, -huge);
                lane1.Conduct(1, other, huge);
                lane0.Conduct(0, target, huge);
                lane0.Conduct(0, other, -huge);
                transfers.Apply();
            });

        world.Tick();

        float expected = GasPhysics.TemperatureAfterHeat(temperature, heatCapacity, 1.0, world.Config.DefaultTemperatureFallback);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected, Is.Not.EqualTo(temperature), "1 J must move the temperature, or else the test shows nothing.");
            Assert.That(ChunkReadback.Read(second, default).Temperature[10], Is.EqualTo(expected));
        }
    }

    [Test]
    public void HeatIntoAPageCell_KeepsTheMolesAndUsesTheCellsVolume()
    {
        using var world = CreateWorld(out var first, out _, out var mixture);
        float temperature = 0f;
        float heatCapacity = 0f;
        float[] molesBefore = MixtureMoles(mixture);
        world.Solvers.Register(
            StageName,
            context =>
            {
                Assert.That(context.GasMixtures.TryGetPage(mixture.CellRef, out var page), Is.True);
                ushort cell = mixture.CellRef.LocalVoxelIndex;
                temperature = page.Temperature[cell];
                heatCapacity = page.HeatCapacity[cell];
                Assert.That(context.TryGetTransferCell(mixture.CellRef, out var canister), Is.True);
                var transfers = context.BeginTransfers();
                transfers.Conduct(Cell(context, first, default, 8), canister, 40.0);
                transfers.Apply();
            });

        world.Tick();

        var config = world.Config;
        float expectedTemperature = GasPhysics.TemperatureAfterHeat(temperature, heatCapacity, 40.0, config.DefaultTemperatureFallback);
        float pressure = config.CalculatePressure(
            mixture.TotalMoles,
            expectedTemperature,
            AtmosPhysicalConstants.MolarGasConstant / mixture.Volume);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(MixtureMoles(mixture), Is.EqualTo(molesBefore));
            Assert.That(mixture.Temperature, Is.EqualTo(expectedTemperature));
            Assert.That(mixture.Pressure, Is.EqualTo(pressure).Within(1e-5).Percent);
        }
    }

    [Test]
    public void Conduct_GivesTheBitsOfTheWritersApplyHeat()
    {
        // A cell that only conducts commits with the arithmetic of ApplyHeat, on the cached heat capacity.
        float[][] states = new float[2][];
        for (int run = 0; run < states.Length; run++)
        {
            bool viaWriter = run == 1;
            using var world = CreateWorld(out var first, out _, out _);
            world.Solvers.Register(
                StageName,
                context =>
                {
                    var chunk = context.Chunks(first)[1];
                    if (viaWriter)
                    {
                        double[] heat = new double[chunk.VoxelCount];
                        heat[12] = -37.5;
                        heat[13] = 37.5;
                        var writer = chunk.BeginWrite([]);
                        writer.ApplyHeat(0, chunk.ActiveAirIndices.Length, heat);
                        writer.Complete();
                        return;
                    }

                    var transfers = context.BeginTransfers();
                    transfers.Conduct(new AtmosTransferCell(chunk, 12), new AtmosTransferCell(chunk, 13), 37.5);
                    transfers.Apply();
                });

            world.Tick();
            var view = ChunkReadback.Read(first, new AtmosChunkHandle(new Int3(1, 0, 0)));
            states[run] = [.. view.Temperature, .. view.TotalPressure, .. view.TotalHeatCapacity];
        }

        Assert.That(states[0], Is.EqualTo(states[1]));
    }

    [Test]
    public void Batch_AllocatesNothingOnceWarm()
    {
        using var workers = new AtmosWorkerCountScope(1);
        using var world = CreateWorld(out var first, out var second, out var mixture);
        var plan = TransferPlan.Random(17, 100, 0.2, false);
        long allocated = -1;
        world.Solvers.CheckedCommits = false;
        world.Solvers.Register(
            StageName,
            context =>
            {
                AtmosTransferCell[] cells = Cells(context, first, second, mixture);
                var chunks = context.Chunks(first);
                long before = GC.GetAllocatedBytesForCurrentThread();
                var transfers = context.BeginTransfers(AtmosOverdraw.Share);
                for (int chunk = 0; chunk < FirstChunks; chunk++)
                {
                    var lane = transfers.Lane(chunks[chunk]);
                    foreach (var record in plan.Lanes[chunk])
                    {
                        if (record.Heat != 0d)
                            lane.Conduct(record.From, cells[record.Target], record.Heat);
                        else
                            lane.Move(record.From, cells[record.Target], record.GasId, record.Moles);
                    }
                }

                transfers.Apply();
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            });

        // The first ticks grow the buffers to the plan's size.
        world.Tick(4);

        Assert.That(allocated, Is.Zero);
    }

    [Test]
    public void StageThatLeavesABatchOpen_Throws()
    {
        using var world = CreateWorld(out var first, out var second, out _);
        world.Solvers.Register(
            StageName,
            context => context.BeginTransfers().Move(Cell(context, first, default, 1), Cell(context, second, default, 1), 0, 0.1f));

        Assert.That(() => world.Tick(), Throws.InvalidOperationException.With.Message.Contains(StageName));
    }

    /// <summary>
    ///     <see cref="AtmosTransferBatch.Lane(AtmosSolverChunk)" /> and <see cref="AtmosTransferBatch.Apply" /> throw
    ///     in every <see cref="AtmosParallel.Run{TAction}" /> item, also in one that runs on the callback thread. With
    ///     one worker, every item runs there.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void LaneAndApplyInAnItem_Throw(int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = CreateWorld(out var first, out _, out _);
        int thrown = 0;
        world.Solvers.Register(
            StageName,
            context =>
            {
                var transfers = context.BeginTransfers();
                AtmosParallel.Run(
                    FirstChunks,
                    new OpenLaneAndApply(transfers, context.Chunks(first), () => Interlocked.Increment(ref thrown)));

                transfers.Apply();
            });

        world.Tick();

        Assert.That(thrown, Is.EqualTo(2 * FirstChunks));
    }

    /// <summary>
    ///     <see cref="AtmosWorldSolverContext.BeginTransfers" /> throws in every
    ///     <see cref="AtmosParallel.Run{TAction}" /> item, also in one that runs on the callback thread.
    /// </summary>
    [TestCase(1)]
    [TestCase(4)]
    public void BeginTransfersInAnItem_Throws(int workerCount)
    {
        using var workers = new AtmosWorkerCountScope(workerCount);
        using var world = CreateWorld(out _, out _, out _);
        int thrown = 0;
        world.Solvers.Register(
            StageName,
            context => AtmosParallel.Run(FirstChunks, new BeginInAnItem(context, () => Interlocked.Increment(ref thrown))));

        world.Tick();

        Assert.That(thrown, Is.EqualTo(FirstChunks));
    }

    private const ushort SolidVoxel = 63;

    /// <summary>
    ///     Appends the plan as direct records: each lane's records in lane order, with the source cell spelled out.
    /// </summary>
    private static AtmosCommitDiagnostics RunDirect(
        AtmosWorldSolverContext context, AtmosSimulation first, AtmosSimulation second, GasMixture mixture,
        TransferPlan plan)
    {
        AtmosTransferCell[] cells = Cells(context, first, second, mixture);
        var transfers = context.BeginTransfers(AtmosOverdraw.Share);
        foreach (PlannedRecord[] lane in plan.Lanes)
        {
            foreach (var record in lane)
            {
                var from = cells[record.SourceChunk * VoxelsPerChunk + record.From];
                var to = cells[record.Target];
                if (record.Heat != 0d)
                    transfers.Conduct(from, to, record.Heat);
                else if (record.Vent)
                    transfers.Vent(from, record.GasId, record.Moles);
                else
                    transfers.Move(from, to, record.GasId, record.Moles);
            }
        }

        return transfers.Apply();
    }

    /// <summary>
    ///     Appends the plan through one lane per chunk of <paramref name="first" />, from parallel workers.
    /// </summary>
    private static AtmosCommitDiagnostics RunLanes(
        AtmosWorldSolverContext context, AtmosSimulation first, AtmosSimulation second, GasMixture mixture,
        TransferPlan plan)
    {
        AtmosTransferCell[] cells = Cells(context, first, second, mixture);
        var chunks = context.Chunks(first);
        var transfers = context.BeginTransfers(AtmosOverdraw.Share);
        var lanes = new AtmosTransferLane[FirstChunks];
        for (int chunk = FirstChunks - 1; chunk >= 0; chunk--)
            lanes[chunk] = transfers.Lane(chunks[chunk]);

        Parallel.For(
            0,
            FirstChunks,
            chunk =>
            {
                var lane = lanes[chunk];
                foreach (var record in plan.Lanes[chunk])
                {
                    var to = cells[record.Target];
                    if (record.Heat != 0d)
                        lane.Conduct(record.From, to, record.Heat);
                    else if (record.Vent)
                        lane.Vent(record.From, record.GasId, record.Moles);
                    else
                        lane.Move(record.From, to, record.GasId, record.Moles);
                }
            });

        return transfers.Apply();
    }

    /// <summary>
    ///     Every air cell of the world in a fixed order: the voxels of each chunk of <paramref name="first" />, then of
    ///     <paramref name="second" />, then the mixture.
    /// </summary>
    private static AtmosTransferCell[] Cells(
        AtmosWorldSolverContext context, AtmosSimulation first, AtmosSimulation second, GasMixture mixture)
    {
        var cells = new AtmosTransferCell[TransferPlan.CellCount];
        int index = 0;
        foreach (var simulation in new[] { first, second })
        {
            foreach (var chunk in context.Chunks(simulation))
            {
                for (ushort voxel = 0; voxel < VoxelsPerChunk; voxel++)
                {
                    // The solid voxel never gets a record, so its slot keeps a cell of the same chunk.
                    cells[index++] = new AtmosTransferCell(chunk, voxel == SolidVoxel ? (ushort)0 : voxel);
                }
            }
        }

        Assert.That(context.TryGetTransferCell(mixture.CellRef, out cells[index]), Is.True);
        return cells;
    }

    private static AtmosTransferCell Cell(
        AtmosWorldSolverContext context, AtmosSimulation simulation, AtmosChunkHandle chunk, ushort voxel)
    {
        Assert.That(context.TryGetTransferCell(simulation.GetCellRef(chunk, voxel), out var cell), Is.True);
        return cell;
    }

    private static void Expect<TException>(List<string> failures, string name, Action action)
        where TException : Exception
    {
        try
        {
            action();
            failures.Add($"{name}: no exception");
        }
        catch (TException)
        {
        }
        catch (Exception exception)
        {
            failures.Add($"{name}: {exception.GetType().Name}");
        }
    }

    /// <summary>
    ///     Builds a world with four 4×4×4 chunks in a row in one simulation, one chunk in a second simulation, and one
    ///     mixture. Every voxel holds gas 0, every third voxel gas 1, every fifth gas 2, at temperatures that differ
    ///     per voxel. Voxel 63 of each chunk is solid. Every built-in stage is off.
    /// </summary>
    private static AtmosWorld CreateWorld(
        out AtmosSimulation first, out AtmosSimulation second, out GasMixture mixture)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        foreach (var step in world.Solvers.Steps.ToArray())
            world.Solvers.SetEnabled(step.Name, false);

        first = world.CreateSimulation(ChunkSide, ChunkSide, ChunkSide);
        for (int x = 0; x < FirstChunks; x++)
        {
            var handle = SimSetup.CreateOpenChunk(first, new Int3(x, 0, 0));
            Fill(first, handle, x);
        }

        second = world.CreateSimulation(ChunkSide, ChunkSide, ChunkSide);
        Fill(second, SimSetup.CreateOpenChunk(second, Int3.Zero), FirstChunks);
        mixture = world.CreateGasMixture(0.5f, 300f);
        mixture.AddGas(0, 3f, 300f);
        mixture.AddGas(2, 1f, 350f);
        return world;
    }

    private static void Fill(AtmosSimulation simulation, AtmosChunkHandle handle, int chunkIndex)
    {
        simulation.SetVoxelClassification(handle, SolidVoxel, VoxelClassification.RoomSolid);
        for (ushort voxel = 0; voxel < SolidVoxel; voxel++)
        {
            float temperature = 260f + voxel + 7f * chunkIndex;
            simulation.SetVoxelTemperature(handle, voxel, temperature);
            simulation.AddGasToVoxel(handle, voxel, 0, 0.5f + 0.01f * voxel, temperature);
            if (voxel % 3 == 0)
                simulation.AddGasToVoxel(handle, voxel, 1, 0.25f, temperature);

            if (voxel % 5 == chunkIndex % 5)
                simulation.AddGasToVoxel(handle, voxel, 2, 0.125f, temperature);
        }
    }

    private static void SetMoles(AtmosSimulation simulation, AtmosChunkHandle handle, ushort voxel, int gasId, float moles)
    {
        float current = Moles(simulation, handle, voxel, gasId);
        simulation.AddGasToVoxel(handle, voxel, gasId, moles - current, 300f);
    }

    private static float Moles(AtmosSimulation simulation, AtmosChunkHandle handle, ushort voxel, int gasId)
    {
        var view = ChunkReadback.Read(simulation, handle);
        for (int column = 0; column < view.ActiveGasCount; column++)
        {
            if (view.GetGasChannel(column).GasId == gasId)
                return view.GetGasChannel(column).Moles[voxel];
        }

        return 0f;
    }

    private static float[] MixtureMoles(GasMixture mixture)
    {
        float[] moles = new float[Totals.GasCount];
        for (int gasId = 0; gasId < moles.Length; gasId++)
            moles[gasId] = mixture.GetMoles(gasId);

        return moles;
    }

    private static float[] Temperatures(params AtmosSimulation[] simulations)
    {
        var values = new List<float>();
        foreach (var simulation in simulations)
        {
            foreach (var handle in simulation.GetChunkHandles())
                values.AddRange(ChunkReadback.Read(simulation, handle).Temperature.ToArray());
        }

        return values.ToArray();
    }

    private static float[] MoleBits(params AtmosSimulation[] simulations)
    {
        var values = new List<float>();
        foreach (var simulation in simulations)
        {
            foreach (var handle in simulation.GetChunkHandles())
            {
                var view = ChunkReadback.Read(simulation, handle);
                for (int column = 0; column < view.ActiveGasCount; column++)
                    values.AddRange(view.GetGasChannel(column).Moles.ToArray());
            }
        }

        return values.ToArray();
    }

    /// <summary>
    ///     Sums each gas and the internal energy <c>Σ n · Cv · T</c> over every cell of the world, in double.
    /// </summary>
    private static Totals Measure(AtmosWorld world, AtmosSimulation first, AtmosSimulation second, GasMixture mixture)
    {
        var config = world.Config;
        var totals = new Totals();
        foreach (var simulation in new[] { first, second })
        {
            foreach (var handle in simulation.GetChunkHandles())
            {
                var view = ChunkReadback.Read(simulation, handle);
                for (int column = 0; column < view.ActiveGasCount; column++)
                {
                    int gasId = view.GetGasChannel(column).GasId;
                    ReadOnlySpan<float> moles = view.GetGasChannel(column).Moles;
                    for (int voxel = 0; voxel < moles.Length; voxel++)
                    {
                        totals.Moles[gasId] += moles[voxel];
                        totals.Energy += (double)moles[voxel] *
                                         config.GetMolarHeatCapacityAtConstantVolume(gasId) *
                                         view.Temperature[voxel];
                    }
                }
            }
        }

        for (int gasId = 0; gasId < Totals.GasCount; gasId++)
        {
            float moles = mixture.GetMoles(gasId);
            totals.Moles[gasId] += moles;
            totals.Energy += (double)moles * config.GetMolarHeatCapacityAtConstantVolume(gasId) * mixture.Temperature;
        }

        return totals;
    }

    private sealed class Totals
    {
        internal const int GasCount = 8;

        internal readonly double[] Moles = new double[GasCount];

        internal double Energy;
    }

    /// <summary>
    ///     One planned record. <see cref="Target" /> indexes <see cref="Cells" />.
    /// </summary>
    private readonly record struct PlannedRecord(
        int SourceChunk,
        ushort From,
        int Target,
        int GasId,
        float Moles,
        bool Vent,
        double Heat);

    /// <summary>
    ///     A fixed set of records per chunk of the first simulation, made before the stage runs.
    /// </summary>
    private sealed class TransferPlan
    {
        internal const int CellCount = (FirstChunks + 1) * VoxelsPerChunk + 1;

        private TransferPlan(PlannedRecord[][] lanes)
        {
            Lanes = lanes;
        }

        internal PlannedRecord[][] Lanes { get; }

        /// <summary>
        ///     Makes a plan. Even lanes append the records of each source voxel together. Odd lanes come back to a
        ///     source voxel later. The amounts often ask a voxel for more than it holds.
        /// </summary>
        internal static TransferPlan Random(int seed, int recordsPerLane, double conductShare, bool vents = true)
        {
            var random = new Random(seed);
            var lanes = new PlannedRecord[FirstChunks][];
            for (int chunk = 0; chunk < FirstChunks; chunk++)
            {
                var records = new PlannedRecord[recordsPerLane];
                for (int index = 0; index < records.Length; index++)
                {
                    ushort from = (ushort)random.Next(0, SolidVoxel);
                    int target = random.Next(0, CellCount);
                    if (target % VoxelsPerChunk == SolidVoxel && target != CellCount - 1)
                        target--;

                    int gasId = random.Next(0, 3);
                    float moles = (float)(random.NextDouble() * 0.4);
                    bool vent = vents && random.NextDouble() < 0.1;
                    double heat = random.NextDouble() < conductShare ? (random.NextDouble() - 0.3) * 50.0 : 0d;
                    records[index] = new PlannedRecord(chunk, from, target, gasId, moles, vent, heat);
                }

                if (chunk % 2 == 0)
                    Array.Sort(records, static (left, right) => left.From.CompareTo(right.From));

                lanes[chunk] = records;
            }

            return new TransferPlan(lanes);
        }
    }

    private readonly struct BeginInAnItem(AtmosWorldSolverContext context, Action onThrow) : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            try
            {
                context.BeginTransfers().Apply();
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("outside a parallel phase"))
            {
                onThrow();
            }
        }
    }

    private readonly struct OpenLaneAndApply(AtmosTransferBatch transfers, AtmosSolverChunks chunks, Action onThrow)
        : IAtmosParallelAction
    {
        public void Invoke(int index)
        {
            var batch = transfers;
            var chunk = chunks[index];
            Catch(() => batch.Lane(chunk), onThrow);
            Catch(() => batch.Apply(), onThrow);
        }

        private static void Catch(Action action, Action onThrow)
        {
            try
            {
                action();
            }
            catch (InvalidOperationException exception) when (exception.Message.Contains("outside a parallel phase"))
            {
                onThrow();
            }
        }
    }
}