using Numos.API;

namespace Numos.Testing.Tests;

/// <summary>
///     The worker limit and the layout catalog are process-wide, so this fixture does not run at the same time as
///     another fixture.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class AtmosTestScopeTests
{
    private const int Ticks = 30;

    [Test]
    public void WorkerCountScope_SetsTheLimit_AndDisposeSetsBackThePreviousOne()
    {
        int processLimit = AtmosParallel.WorkerCount;
        using (new AtmosWorkerCountScope(3))
        {
            Assert.That(AtmosParallel.WorkerCount, Is.EqualTo(3));
            var inner = new AtmosWorkerCountScope(1);
            Assert.That(AtmosParallel.WorkerCount, Is.EqualTo(1));
            inner.Dispose();
            inner.Dispose();
            Assert.That(AtmosParallel.WorkerCount, Is.EqualTo(3), "a second dispose must not undo the outer scope");
        }

        Assert.Multiple(() =>
        {
            Assert.That(AtmosParallel.WorkerCount, Is.EqualTo(processLimit));
            Assert.That(() => new AtmosWorkerCountScope(0), Throws.TypeOf<ArgumentOutOfRangeException>());
        });
    }

    [Test]
    public void LayoutCatalogScope_RemovesWhatTheTestRegistered()
    {
        var defaultLayout = AtmosSolverLayoutCatalog.Default;
        var layout = new AtmosSolverLayout("tests/testing-scope/layout", ["tests/testing-scope/stage"]);
        using (new AtmosSolverLayoutCatalogScope())
        {
            AtmosSolverLayoutCatalog.Register(layout);
            AtmosSolverLayoutCatalog.SetDefault(layout.Name);
            Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(layout));
        }

        Assert.Multiple(() =>
        {
            Assert.That(AtmosSolverLayoutCatalog.Names, Does.Not.Contain(layout.Name));
            Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(defaultLayout));
        });
    }

    [Test]
    public void LayoutCatalogScope_ThatClearsTheDefault_KeepsTheLayouts()
    {
        var defaultLayout = AtmosSolverLayoutCatalog.Default;
        Assert.That(defaultLayout, Is.Not.Null, "Numos.Solvers registers a default when the test assembly loads");

        using (new AtmosSolverLayoutCatalogScope(true))
        {
            Assert.Multiple(() =>
            {
                Assert.That(AtmosSolverLayoutCatalog.Default, Is.Null);
                Assert.That(AtmosSolverLayoutCatalog.Names, Does.Contain(defaultLayout!.Name));
                Assert.That(() => new AtmosWorld(new TestAtmosConfig()), Throws.InvalidOperationException);
            });
        }

        Assert.That(AtmosSolverLayoutCatalog.Default, Is.SameAs(defaultLayout));
    }

    [Test]
    public void WorkerCounts_WithBuiltInStages_Pass_AndKeepTheProcessLimit()
    {
        int processLimit = AtmosParallel.WorkerCount;
        var result = AtmosReplayCheck.Run(
            () => AtmosReplayCheckTests.CreateWorld(),
            ticks: Ticks,
            options: new AtmosReplayCheckOptions { WorkerCounts = [1, 4] });

        Assert.Multiple(() =>
        {
            Assert.That(result.Passed, Is.True, () => AtmosReplayCheckTests.Report(result));
            Assert.That(result.Skipped, Is.Empty);
            Assert.That(AtmosParallel.WorkerCount, Is.EqualTo(processLimit));
        });
    }

    /// <summary>
    ///     A stage that feeds gas in proportion to the worker limit gives a state that depends on the worker count. The
    ///     recorded run uses 3 workers, so the check passes at 3 and fails at 1.
    /// </summary>
    [Test]
    public void WorkerCounts_FindTheFirstCountThatDiffers()
    {
        AtmosReplayCheckResult result;
        using (new AtmosWorkerCountScope(3))
        {
            result = AtmosReplayCheck.Run(
                () =>
                {
                    var world = AtmosReplayCheckTests.CreateWorld();
                    world.Solvers.Register("tests/testing-scope/worker-feed", FeedByWorkerCount);
                    return world;
                },
                ticks: Ticks,
                options: new AtmosReplayCheckOptions { WorkerCounts = [3, 1, 2] });
        }

        var failure = result.Failures.Single();
        Assert.Multiple(() =>
        {
            Assert.That(failure.Check, Is.EqualTo(AtmosReplayCheckKind.WorkerCount));
            Assert.That(failure.Position.Tick, Is.EqualTo(1UL));
            Assert.That(failure.Message, Does.StartWith("The world limited to 1 worker reaches"));
            Assert.That(
                failure.Differences.Select(static difference => difference.Path),
                Has.Some.StartWith("Simulations / 0 / Chunks / (1,0,0)"));

            Assert.That(AtmosParallel.WorkerCount, Is.Not.EqualTo(1));
        });
    }

    [Test]
    public void WorkerCounts_RejectsCountsBelowOne()
    {
        Assert.Multiple(() =>
        {
            Assert.That(
                () => new AtmosReplayCheckOptions { WorkerCounts = [2, 0] },
                Throws.TypeOf<ArgumentOutOfRangeException>());

            Assert.That(() => new AtmosReplayCheckOptions { WorkerCounts = null! }, Throws.ArgumentNullException);
            Assert.That(new AtmosReplayCheckOptions().WorkerCounts, Is.Empty);
        });
    }

    private static void FeedByWorkerCount(AtmosWorldSolverContext context)
    {
        foreach (var simulation in context.Simulations)
        {
            if (context.Chunks(simulation).TryGet(AtmosReplayCheckTests.FedChunk, out var chunk))
                SolverWrites.AddMoles(chunk, 0, chunk.GetColumnGasId(0), AtmosParallel.WorkerCount * 0.001f);
        }
    }
}