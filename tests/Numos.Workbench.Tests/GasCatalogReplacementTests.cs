using Numos.API;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Solvers.GasReactions;

namespace Numos.Workbench.Tests;

[TestFixture]
public sealed class GasCatalogReplacementTests
{
    private static string Document(params string[] names) =>
        "version: 1\ngases:\n" + string.Concat(names.Select(name => $"  - name: {name}\n"));

    private static GasCatalog Read(string document) => GasCatalogYaml.Read(new StringReader(document));

    private static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 2, 2, 1, false, TickRate: 20));
        session.ReplaceGasCatalog(Read(Document("A", "B", "C")));
        return session;
    }

    [Test]
    public void ReplacementPreservesLiveIdsAndResolvesReactionNames()
    {
        using var session = CreateSession();
        var mixture = session.CreateMixture(1f, 300f);
        session.AddMixtureGas(mixture, 0, 2f, 300f);
        session.ApplyConfigChange(config => AtmosConfigSettings.SetSolverConfiguration(config,
            new GasReactionConfig { FlameSpeedScale = 2f }));
        int before = session.Timeline!.Operations.Count;
        var catalog = Read(Document("D", "A") +
            "reactions:\n  - kind: standard\n    inputs: {D: 1}\n    outputs: {A: 1}\n    arrheniusFactor: 1\n");

        session.ReplaceGasCatalog(catalog);
        session.ReplaceGasCatalog(catalog);

        Assert.That(session.Config!.GasRegistry.Select(gas => gas.Name), Is.EqualTo(new[] { "A", "D" }));
        Assert.That(session.GetReactions().Single().Inputs.Single().GasId, Is.EqualTo(1));
        Assert.That(session.GetReactions().Single().Outputs.Single().GasId, Is.Zero);
        Assert.That(session.Config.SolverConfigurations.OfType<GasReactionConfig>().Single().FlameSpeedScale, Is.EqualTo(2f));
        Assert.That(session.Timeline.Operations.Skip(before).Select(entry => entry.Operation.Code),
            Is.EqualTo(new[] { AtmosWorldOperationCode.SetAtmosConfig }));
    }

    [Test]
    public void ReactionOnlyImport_LogsTheSourceAndAppliedValues()
    {
        using var session = CreateSession();
        const string reaction = "reactions:\n  - kind: standard\n    inputs: {A: 1}\n    outputs: {B: 1}\n";
        session.ReplaceGasCatalog(Read(Document("A", "B", "C") + reaction + "    energyJPerMol: 100\n"));
        var catalog = Read(Document("A", "B", "C") + reaction + "    energyJPerMol: 200\n");

        int before = session.Log.Snapshot().Length;
        session.ReplaceGasCatalog(catalog, "updated.yaml");
        var import = session.Log.Snapshot().Skip(before).Single();

        Assert.Multiple(() =>
        {
            Assert.That(session.GetReactions().Single().EnergyBalance, Is.EqualTo(200));
            Assert.That(import.Message, Does.StartWith("Imported gas definitions from 'updated.yaml'.")
                .And.Contain("Reaction 0").And.Contain("Energy balance changed from 100 J/mol to 200 J/mol."));
        });
    }

    [Test]
    public void ReorderedCatalogPreservesGasAmountsAcrossGridsAndMixtures()
    {
        using var session = CreateSession();
        var main = session.ActiveSimulation!;
        var shuttle = session.AddSimulation(2, 2, 1, activate: false);
        session.AddChunk(default, 1, main.Id);
        session.AddChunk(default, 1, shuttle.Id);
        session.AddVoxelGas(session.GetCell(default, 0, 0, 0, main.Id), 0, 2f, 300f, main.Id);
        session.AddVoxelGas(session.GetCell(default, 0, 0, 0, shuttle.Id), 2, 3f, 300f, shuttle.Id);
        var mixture = session.CreateMixture(1f, 300f);
        session.AddMixtureGas(mixture, 1, 4f, 300f);
        session.ReplaceGasCatalog(Read(Document("C", "D", "B", "A")));

        Assert.That(session.Config!.GasRegistry.Select(gas => gas.Name), Is.EqualTo(new[] { "A", "B", "C", "D" }));
        Assert.That(main.GetVoxelSnapshot(default, 0).Gases, Does.Contain(new VoxelGasSnapshot(0, 2f)));
        Assert.That(shuttle.GetVoxelSnapshot(default, 0).Gases, Does.Contain(new VoxelGasSnapshot(2, 3f)));
        Assert.That(session.GetMixtures().Single().Gases, Does.Contain(new VoxelGasSnapshot(1, 4f)));
    }

    [TestCase(true, "C")]
    [TestCase(false, "C")]
    [TestCase(true, "D")]
    [TestCase(false, "D")]
    public void RejectsAnOccupiedIdOutsideTheNewRegistry(bool chunk, string incoming)
    {
        using var session = CreateSession();
        if (chunk)
        {
            var shuttle = session.AddSimulation(2, 2, 1, activate: false);
            session.AddChunk(default, 1, shuttle.Id);
            session.AddVoxelGas(session.GetCell(default, 0, 0, 0, shuttle.Id), 2, 3f, 300f, shuttle.Id);
        }
        else
            session.AddMixtureGas(session.CreateMixture(1f, 300f), 2, 3f, 300f);

        var before = session.World!.ComputeStateHash();
        int operations = session.Timeline!.Operations.Count;
        int logCount = session.Log.Snapshot().Length;
        var error = Assert.Throws<InvalidOperationException>(
            () => session.ReplaceGasCatalog(Read(Document(incoming, "A")), "replacement.yaml"));
        var entry = session.Log.Snapshot().Skip(logCount).Single();

        Assert.That(error!.Message, Does.Contain(chunk ? "chunk" : "Mixture").And.Contain("'C'"));
        Assert.That(entry.Message, Does.StartWith("Could not import gas definitions from 'replacement.yaml':")
            .And.Contain(error.Message));
        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(before));
        Assert.That(session.Config!.GasRegistry.Count, Is.EqualTo(3));
        Assert.That(session.Timeline.Operations.Count, Is.EqualTo(operations));
    }

    [Test]
    public void RemappedCatalogKeepsDistinctRateFactorsAndReadOnlyGasReferences()
    {
        using var session = CreateSession();
        var catalog = Read(Document("C", "A", "B") + """
            reactions:
              - kind: standard
                inputs: {B: 1}
                outputs: {C: 1}
                exponents: {A: -0.5}
              - kind: linear
                inputs: {A: 1}
                highTemperatureK: 10
                speedFactors:
                  - {gas: C, lowBound: 0, highBound: 3, lowFactor: 1, highFactor: 2}
                  - {gas: C, lowBound: 0, highBound: 5, lowFactor: 1, highFactor: 3}
            """);
        session.ReplaceGasCatalog(catalog);

        var reactions = GasCatalog.FromConfig(session.Config!).Reactions;
        var linear = reactions[0];
        var standard = reactions[1];
        Assert.That(linear.SpeedFactors.Select(factor => (factor.GasId, factor.HighFactor)),
            Is.EqualTo(new[] { (2, 2f), (2, 3f) }));
        Assert.That(standard.Exponents.Single(), Is.EqualTo(new ReactionGasAmount(0, -0.5f)));
        Assert.Throws<NotSupportedException>(() => ((IList<ReactionGasAmount>)standard.Inputs)[0] = default);
        Assert.Throws<NotSupportedException>(() => ((IList<ReactionGasAmount>)standard.Outputs)[0] = default);
        Assert.Throws<NotSupportedException>(() => ((IList<ReactionGasAmount>)standard.Exponents)[0] = default);
        Assert.Throws<NotSupportedException>(() => ((IList<ReactionSpeedFactor>)linear.SpeedFactors)[0] = default);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RejectsNewIdWithGasLeftByAnEarlierRegistry(bool inChunk)
    {
        using var session = CreateSession();
        if (inChunk)
        {
            session.AddChunk(default, 1);
            session.AddVoxelGas(session.GetCell(default, 1, 1, 0), 2, 1f, 300f);
        }
        else
            session.AddMixtureGas(session.CreateMixture(1f, 300f), 2, 1f, 300f);

        session.ApplyConfigChange(config => config.GasRegistry.RemoveAt(2));
        var before = session.World!.ComputeStateHash();
        int operations = session.Timeline!.Operations.Count;
        var error = Assert.Throws<InvalidOperationException>(() => session.ReplaceGasCatalog(Read(Document("A", "B", "D"))));

        Assert.That(error!.Message, Does.Contain(inChunk ? "chunk" : "Mixture").And.Contain("ID 2"));
        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(before));
        Assert.That(session.Timeline.Operations, Has.Count.EqualTo(operations));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CanAddGasToEmptyRegistry(bool hasClearedChannels)
    {
        using var session = CreateSession();
        if (hasClearedChannels)
        {
            session.AddChunk(default, 1);
            var cell = session.GetCell(default, 0, 0, 0);
            session.AddVoxelGas(cell, 0, 1f, 300f);
            session.ClearVoxelGas(cell);
            var mixture = session.CreateMixture(1f, 300f);
            session.AddMixtureGas(mixture, 0, 1f, 300f);
            session.ClearMixture(mixture);
        }

        session.ApplyConfigChange(config => config.GasRegistry = []);
        session.ReplaceGasCatalog(Read(Document("D")));
        Assert.That(session.Config!.GasRegistry[0].Name, Is.EqualTo("D"));
    }

    [Test]
    public void ClearedChannelsAllowRemovalAndReuseAcrossReplay()
    {
        using var session = CreateSession();
        session.AddChunk(default, 1);
        var cell = session.GetCell(default, 1, 1, 0);
        session.AddVoxelGas(cell, 2, 1f, 300f);
        session.ClearVoxelGas(cell);
        var mixture = session.CreateMixture(1f, 300f);
        session.AddMixtureGas(mixture, 2, 1f, 300f);
        session.ClearMixture(mixture);
        session.Tick(1);

        session.ReplaceGasCatalog(Read(Document("A", "B")));
        session.Tick(1);
        session.ReplaceGasCatalog(Read(Document("A", "B", "D")));
        session.AddVoxelGas(cell, 2, 3f, 300f);
        session.AddMixtureGas(mixture, 2, 4f, 300f);
        session.Tick(1);
        var expected = session.World!.ComputeStateHash();
        session.SeekTick(0);
        session.ReturnToHead();

        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(expected));
        Assert.That(session.Config!.GasRegistry[2].Name, Is.EqualTo("D"));
    }

    [Test]
    public void HistoryRejectsAnIdenticalCatalog()
    {
        using var session = CreateSession();
        session.Tick(2);
        session.SeekTick(1);
        var before = session.World!.ComputeStateHash();
        Assert.Throws<InvalidOperationException>(() => session.ReplaceGasCatalog(Read(Document("A", "B", "C"))));
        Assert.That(session.World.ComputeStateHash(), Is.EqualTo(before));
    }

    [Test]
    public void ArchiveReplaysAfterCatalogFileIsDeleted()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var session = CreateSession();
            string yaml = Path.Combine(directory, "catalog.yaml");
            File.WriteAllText(yaml, Document("C", "D", "B", "A"));
            session.ReplaceGasCatalog(GasCatalogYaml.Load(yaml));
            File.Delete(yaml);
            session.Tick(1);
            string archive = session.SaveReplay(Path.Combine(directory, "test.numos"));
            using var loaded = new WorkbenchSession();
            loaded.InstallReplay(loaded.LoadReplay(archive));
            loaded.ReturnToHead();
            Assert.That(loaded.World!.ComputeStateHash(), Is.EqualTo(session.World!.ComputeStateHash()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
