using Numos.API;
using Numos.Serialization.FileSystem;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class WorkbenchSimulationNameTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "numos-sim-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, true);
    }

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Names", 4, 4, 1, TickRate: 20));
        return session;
    }

    /// <summary>
    ///     Runs two ticks, adds "Deck" at tick 2, and runs two more ticks, so tick 1 shows a world without it.
    /// </summary>
    private static AtmosSimulationId AddDeckAfterTickTwo(WorkbenchSession session)
    {
        session.Tick(2);
        var deck = session.AddSimulation(4, 4, 1, "Deck");
        session.Tick(2);
        return deck.Id;
    }

    [Test]
    public void SeekBeforeTheSimulationExists_ThenReturnToHead_KeepsTheName()
    {
        using var session = CreateSession();
        var deckId = AddDeckAfterTickTwo(session);

        session.SeekTick(1);
        Assert.Multiple(() =>
        {
            Assert.That(session.Simulations, Has.Count.EqualTo(1));
            Assert.That(session.FindSimulation("Deck"), Is.Null);
        });

        session.ReturnToHead();
        Assert.Multiple(() =>
        {
            Assert.That(session.Simulations, Has.Count.EqualTo(2));
            Assert.That(session.GetSimulationName(deckId), Is.EqualTo("Deck"));
            Assert.That(session.FindSimulation("Deck")?.Id, Is.EqualTo(deckId));
        });
    }

    [Test]
    public void AddSimulation_WithoutAName_DropsAStaleNameAtTheSameId()
    {
        using var session = CreateSession();
        var ghost = new AtmosSimulationId(1, 1);
        session.SetSimulationName(ghost, "Ghost");

        var added = session.AddSimulation(4, 4, 1);

        Assert.Multiple(() =>
        {
            Assert.That(added.Id, Is.EqualTo(ghost));
            Assert.That(session.GetSimulationName(added.Id), Is.EqualTo("Simulation 2"));
        });
    }

    [Test]
    public void SaveAndLoad_AtHead_KeepsTheName()
    {
        string path = Path.Combine(_directory, "names-at-head");
        AtmosSimulationId deckId;
        using (var session = CreateSession())
        {
            deckId = AddDeckAfterTickTwo(session);
            session.SaveReplay(path);
        }

        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"), atHead: true);

        Assert.Multiple(() =>
        {
            Assert.That(loader.FindSimulation("Deck")?.Id, Is.EqualTo(deckId));
            Assert.That(loader.GetSimulationName(deckId), Is.EqualTo("Deck"));
        });
    }

    [Test]
    public void SaveAndLoad_NotAtHead_KeepsTheNameUntilTheSimulationAppears()
    {
        string path = Path.Combine(_directory, "names-inspecting");
        AtmosSimulationId deckId;
        using (var session = CreateSession())
        {
            deckId = AddDeckAfterTickTwo(session);
            session.SaveReplay(path);
        }

        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"));
        Assert.That(loader.FindSimulation("Deck"), Is.Null);

        loader.ReturnToHead();
        Assert.Multiple(() =>
        {
            Assert.That(loader.FindSimulation("Deck")?.Id, Is.EqualTo(deckId));
            Assert.That(loader.GetSimulationName(deckId), Is.EqualTo("Deck"));
        });
    }

    [Test]
    public void SaveAndLoad_TrimsStoredNamesAndSkipsBlankOnes()
    {
        string path = Path.Combine(_directory, "names-trim");
        using (var session = CreateSession())
        {
            session.Tick(1);
            session.AddSimulation(4, 4, 1, "Deck");
            session.Tick(1);
            session.SaveReplay(path);
        }

        // Write the file again with raw names, so that the loader reads what a writer from a previous version or a
        // different program can write.
        var document = NumosReplayFile.Load(path + ".numos");
        string edited = Path.Combine(_directory, "names-raw.numos");
        var raw = new Dictionary<AtmosSimulationId, string>
        {
            [new AtmosSimulationId(1, 1)] = "  Deck  ",
            [new AtmosSimulationId(2, 1)] = "   "
        };

        NumosReplayFile.Save(
            edited,
            document with { SimulationNames = raw },
            false);

        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(edited), atHead: true);

        Assert.Multiple(() =>
        {
            Assert.That(loader.GetSimulationName(new AtmosSimulationId(1, 1)), Is.EqualTo("Deck"));
            Assert.That(loader.GetSimulationName(new AtmosSimulationId(2, 1)), Is.EqualTo("Simulation 3"));
        });
    }

    [Test]
    public void SaveAndLoad_WithoutNames_WritesNoNamesAndLoadsDefaults()
    {
        string path = Path.Combine(_directory, "names-none");
        using (var session = CreateSession())
        {
            session.Tick(2);
            session.SaveReplay(path);
        }

        var document = NumosReplayFile.Load(path + ".numos");
        using var loader = new WorkbenchSession();
        loader.InstallReplay(loader.LoadReplay(path + ".numos"), atHead: true);

        Assert.Multiple(() =>
        {
            Assert.That(document.SimulationNames, Is.Null);
            Assert.That(loader.GetSimulationName(loader.Simulations[0].Id), Is.EqualTo("Simulation 1"));
        });
    }

    [Test]
    public void ChildBranch_DoesNotInheritANameFromAfterTheFork_AndMainKeepsIt()
    {
        using var session = CreateSession();
        var deckId = AddDeckAfterTickTwo(session);
        ulong mainHead = session.Timeline!.Head.Tick;

        session.SeekTick(1);
        var child = session.CreateBranch();
        if (session.IsInspecting)
            session.ContinueBranch();

        Assert.That(session.Simulations, Has.Count.EqualTo(1));
        var other = session.AddSimulation(4, 4, 1);

        string childName = session.GetSimulationName(other.Id);
        bool sharedId = other.Id == deckId;
        Assert.Multiple(() =>
        {
            Assert.That(childName, Is.EqualTo($"Simulation {other.Id.Index + 1}"));
            Assert.That(childName, Is.Not.EqualTo("Deck"));
            Assert.That(session.FindSimulation("Deck"), Is.Null);
            Assert.That(sharedId, Is.True, "The child branch reuses the id that Deck had on main.");
        });

        session.SelectBranch(0, mainHead);
        Assert.Multiple(() =>
        {
            Assert.That(session.Branches!.SelectedBranchId, Is.EqualTo(0));
            Assert.That(session.GetSimulationName(deckId), Is.EqualTo("Deck"));
            Assert.That(session.FindSimulation("Deck")?.Id, Is.EqualTo(deckId));
        });

        session.SelectBranch(child.Id, session.Branches!.Branches.Single(branch => branch.Id == child.Id).Head.Tick);
        Assert.Multiple(() =>
        {
            Assert.That(session.GetSimulationName(other.Id), Is.EqualTo(childName));
            Assert.That(session.FindSimulation("Deck"), Is.Null);
        });
    }

    [Test]
    public void ChildBranch_StartsWithTheNamesOfSimulationsLiveAtTheFork()
    {
        using var session = CreateSession();
        session.Tick(1);
        var deck = session.AddSimulation(4, 4, 1, "Deck");
        session.Tick(2);

        session.SeekTick(2);
        session.CreateBranch();
        if (session.IsInspecting)
            session.ContinueBranch();

        Assert.That(session.GetSimulationName(deck.Id), Is.EqualTo("Deck"));

        session.SetSimulationName(deck.Id, "Hangar");
        session.SelectBranch(0, session.Branches!.Branches.Single(branch => branch.Id == 0).Head.Tick);

        Assert.That(session.GetSimulationName(deck.Id), Is.EqualTo("Deck"));
    }

    [Test]
    public void SelectBranch_ThatFails_KeepsTheNamesOfTheBranchThatStaysSelected()
    {
        using var session = CreateSession();
        var deckId = AddDeckAfterTickTwo(session);

        Assert.Throws<ArgumentOutOfRangeException>(() => session.SelectBranch(99));

        Assert.That(session.GetSimulationName(deckId), Is.EqualTo("Deck"));
    }
}
