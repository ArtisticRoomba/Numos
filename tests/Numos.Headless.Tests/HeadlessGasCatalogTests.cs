using System.Text.Json;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessGasCatalogTests
{
    [Test]
    public async Task CatalogCommands_LoadExportAndImportGasesAndReactions()
    {
        string directory = Directory.CreateTempSubdirectory("numos-gas-catalog-").FullName;
        try
        {
            string source = Path.Combine(directory, "source.yaml");
            string destination = Path.Combine(directory, "export.yaml");
            string invalid = Path.Combine(directory, "invalid.yaml");
            File.WriteAllText(invalid, "gases: [");
            File.WriteAllText(source, """
                version: 1
                gases:
                  - name: A
                  - name: B
                reactions:
                  - kind: standard
                    inputs: {A: 1}
                    outputs: {B: 1}
                    arrheniusFactor: 1
                """);
            string dimensions = $"\"chunkDimensions\":{C(1, 1, 1)}";
            string catalog = $"\"gasCatalogPath\":{JsonSerializer.Serialize(source)}";
            string path = $"\"path\":{JsonSerializer.Serialize(destination)}";
            var run = await RunAsync(
                Request("create", "createProject", $"{dimensions},{catalog}," +
                    "\"config\":{\"DefaultMolarHeatCapacityAtConstantVolume\":31}," +
                    "\"solverConfig\":{\"numos/gas-reactions\":{\"FlameSpeedScale\":2}}"),
                Request("config", "getConfig"),
                Request("export", "exportGasCatalog", path),
                Request("exists", "exportGasCatalog", path),
                Request("overwrite", "exportGasCatalog", $"{path},\"overwrite\":true"),
                Request("defaults", "createProject", $"{dimensions},{catalog},\"includeDefaultGases\":true"),
                Request("inline", "createProject", $"{dimensions},{catalog},\"gases\":[]"),
                Request("malformed", "createProject", $"{dimensions},\"gasCatalogPath\":{JsonSerializer.Serialize(invalid)}"),
                Request("old", "listGases"),
                Request("fresh", "createProject", dimensions),
                Request("missing", "importGasCatalog", $"\"path\":{JsonSerializer.Serialize(Path.Combine(directory, "missing.yaml"))}"),
                Request("import", "importGasCatalog", path),
                Request("gases", "listGases"),
                Request("reactions", "listReactions"));

            Assert.Multiple(() =>
            {
                Assert.That(run.Result("export").GetProperty("path").GetString(), Is.EqualTo(destination));
                Assert.That(run.Result("config").GetProperty("config").GetProperty("solverConfig")
                    .GetProperty("numos/gas-reactions").GetProperty("FlameSpeedScale").GetSingle(), Is.EqualTo(2f));
                Assert.That(run.Result("gases").GetProperty("gases")[0]
                    .GetProperty("molarHeatCapacityAtConstantVolume").GetSingle(), Is.EqualTo(31f));
                Assert.That(run.ErrorCode("exists"), Is.EqualTo("ioError"));
                Assert.That(run.Result("overwrite").GetProperty("path").GetString(), Is.EqualTo(destination));
                Assert.That(run.ErrorCode("defaults"), Is.EqualTo("invalidRequest"));
                Assert.That(run.ErrorCode("inline"), Is.EqualTo("invalidRequest"));
                Assert.That(run.ErrorCode("malformed"), Is.EqualTo("operationRejected"));
                Assert.That(run.Result("old").GetProperty("gases").GetArrayLength(), Is.EqualTo(2));
                Assert.That(run.ErrorCode("missing"), Is.EqualTo("ioError"));
                Assert.That(run.Result("import").GetProperty("path").GetString(), Is.EqualTo(destination));
                Assert.That(run.Result("gases").GetProperty("gases")[1].GetProperty("name").GetString(), Is.EqualTo("B"));
                Assert.That(run.Result("reactions").GetProperty("reactions")[0].GetProperty("kind").GetString(), Is.EqualTo("standard"));
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task CatalogCommands_ExportInspectedStateAndRejectImportWhileInspectingOrGasInUse()
    {
        string directory = Directory.CreateTempSubdirectory("numos-catalog-history-").FullName;
        try
        {
            string path = Path.Combine(directory, "historical.yaml");
            string file = $"\"path\":{JsonSerializer.Serialize(path)}";
            var run = await RunAsync(
                CreateProject("create", 1, 1, 1),
                Request("tick", "tick", "\"count\":2"),
                Request("gas", "addGas", "\"gas\":{\"name\":\"Second\"}"),
                Request("mixture", "createMixture", "\"volumeM3\":1"),
                Request("fill", "setMixtureGas", "\"mixture\":{\"slot\":0,\"generation\":1},\"gasId\":1,\"moles\":1"),
                Request("head", "timelineInfo"),
                Request("seek", "seekTick", "\"tick\":1"),
                Request("export", "exportGasCatalog", file),
                Request("inspecting", "importGasCatalog", file),
                Request("return", "returnToHead"),
                Request("inUse", "importGasCatalog", file),
                Request("after", "timelineInfo"));

            Assert.Multiple(() =>
            {
                Assert.That(run.Result("export").GetProperty("path").GetString(), Is.EqualTo(path));
                Assert.That(run.ErrorCode("inspecting"), Is.EqualTo("operationRejected"));
                Assert.That(run.ErrorCode("inUse"), Is.EqualTo("operationRejected"));
                Assert.That(run.Result("after").GetProperty("timeline").GetProperty("stateHash").GetString(),
                    Is.EqualTo(run.Result("head").GetProperty("timeline").GetProperty("stateHash").GetString()));
            });
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
