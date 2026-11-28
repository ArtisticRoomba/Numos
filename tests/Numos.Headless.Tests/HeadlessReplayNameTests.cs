using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessReplayNameTests
{
    private string _directory = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "numos-headless-names-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, true);
    }

    [Test]
    public async Task SimulationName_SurvivesSaveReplayAndLoadReplay()
    {
        string path = Path.Combine(_directory, "names.numos").Replace('\\', '/');
        var save = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("tick-before", "tick", "\"count\":1"),
            Request("add", "addSimulation", $"\"name\":\"Deck\",\"chunkDimensions\":{C(2, 1, 1)}"),
            Request("tick-after", "tick", "\"count\":2"),
            Request("save", "saveReplay", $"\"path\":\"{path}\""));

        var load = await RunAsync(
            Request("load", "loadReplay", $"\"path\":\"{path}\",\"atHead\":true"),
            Request("chunk", "addChunk", $"\"simulation\":\"Deck\",\"position\":{Coordinate0},\"classification\":1"),
            Request("list", "listSimulations"));

        load.Result("chunk");
        var simulations = load.Result("list").GetProperty("simulations");
        Assert.Multiple(() =>
        {
            Assert.That(save.Result("add").GetProperty("simulationName").GetString(), Is.EqualTo("Deck"));
            Assert.That(simulations.GetArrayLength(), Is.EqualTo(2));
            Assert.That(simulations[1].GetProperty("name").GetString(), Is.EqualTo("Deck"));
            Assert.That(simulations[1].GetProperty("chunkCount").GetInt32(), Is.EqualTo(1));
            Assert.That(simulations[0].GetProperty("chunkCount").GetInt32(), Is.Zero);
        });
    }
}
