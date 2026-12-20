using System.Globalization;
using System.Text.Json;
using Numos.Headless.Protocol;
using Numos.Solvers;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessProtocolTests
{
    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "numos-headless-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_directory, true);
    }

    private string _directory = null!;

    private string PathFor(string name)
    {
        return Path.Combine(_directory, name).Replace('\\', '/');
    }

    private static float GetFloat(JsonElement element)
    {
        return element.ValueKind == JsonValueKind.String
            ? float.Parse(element.GetString()!, CultureInfo.InvariantCulture)
            : element.GetSingle();
    }

    [Test]
    public async Task Hello_ReportsProtocolAndVersionsWithoutAProject()
    {
        var run = await RunAsync(Request("hello", "hello"), Request("exit", "exit"));

        var hello = run.Result("hello").GetProperty("hello");
        Assert.Multiple(() =>
        {
            Assert.That(hello.GetProperty("protocol").GetInt32(), Is.EqualTo(3));
            Assert.That(hello.GetProperty("host").GetString(), Is.EqualTo("Numos.Headless"));
            Assert.That(hello.GetProperty("hostVersion").GetString(), Is.Not.Empty);
            Assert.That(hello.GetProperty("coreSimVersion").GetString(), Is.Not.Empty);
            Assert.That(run.Find("hello").TryGetProperty("state", out _), Is.False);
        });
    }

    [Test]
    public async Task ProtocolVersionOne_IsRejected()
    {
        var run = await RunAsync("{\"protocolVersion\":1,\"id\":\"old\",\"op\":\"hello\"}");

        Assert.That(run.ErrorCode("old"), Is.EqualTo("unsupportedProtocol"));
    }

    [Test]
    public async Task OperationsNeedingAProject_ReturnSimulationNotCreated()
    {
        var run = await RunAsync(Request("tick", "tick", "\"count\":1"));

        Assert.That(run.ErrorCode("tick"), Is.EqualTo("simulationNotCreated"));
    }

    // `count` is a property of the request type, so the serializer accepts it on each operation. Only the command
    // table knows that addChunk does not read it. The serializer rejects a name that the request type does not have,
    // so that name does not do a test of the command table.

    [TestCase("\"count\":3")]
    [TestCase("\"count\":null")]
    public async Task ForeignProperty_FailsEvenWithANullValue(string foreign)
    {
        var run = await RunAsync(
            CreateProject("create", 2, 2, 1),
            Request("bad", "addChunk", $"\"position\":{Coordinate0},{foreign}"),
            Request("list", "listSimulations"));

        var error = run.Find("bad").GetProperty("error");
        string message = error.GetProperty("message").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("bad"), Is.EqualTo("invalidRequest"));
            Assert.That(message, Does.Contain("'count'").And.Contain("'addChunk'"));

            // An error from the serializer has exceptionType. This failure is from the command table.
            Assert.That(error.TryGetProperty("exceptionType", out _), Is.False);
            Assert.That(run.Find("bad").GetProperty("state").GetProperty("chunkCount").GetInt32(), Is.Zero);
            Assert.That(run.Result("list").GetProperty("simulations")[0].GetProperty("chunkCount").GetInt32(), Is.Zero);
        });
    }

    [Test]
    public async Task ForeignProperty_ChecksTheOperationsOwnList()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 2, 1),
            Request("ok", "addChunk", $"\"position\":{Coordinate0},\"classification\":1,\"simulation\":0"),
            Request("tick-ok", "tick", "\"count\":1"),
            Request("tick-bad", "tick", "\"count\":1,\"position\":" + Coordinate0),
            Request("hello-bad", "hello", "\"count\":1"));

        Assert.Multiple(() =>
        {
            Assert.That(run.Result("ok").GetProperty("position").GetProperty("x").GetInt32(), Is.Zero);
            Assert.That(run.Result("tick-ok").GetProperty("ticksExecuted").GetInt32(), Is.EqualTo(1));
            Assert.That(run.ErrorCode("tick-bad"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("hello-bad"), Is.EqualTo("invalidRequest"));
        });
    }

    [Test]
    public async Task UnknownOperation_WinsOverAForeignProperty()
    {
        var run = await RunAsync(Request("nope", "noSuchOperation", "\"count\":1"));

        var error = run.Find("nope").GetProperty("error");
        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("nope"), Is.EqualTo("unknownOperation"));
            Assert.That(error.TryGetProperty("exceptionType", out _), Is.False);
        });
    }

    [Test]
    public async Task ForeignProperty_IsReportedBeforeTheMissingProject()
    {
        var run = await RunAsync(
            Request("foreign", "addChunk", $"\"position\":{Coordinate0},\"count\":1"),
            Request("valid", "addChunk", $"\"position\":{Coordinate0}"));

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("foreign"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("valid"), Is.EqualTo("simulationNotCreated"));
        });
    }

    // The two lists below contain the operation names of the protocol. These names are text in this file and not
    // from the table, so a typo in the command table causes a test failure.

    private static readonly string[] OperationsWithoutAProject =
        ["hello", "getLog", "createProject", "listLayouts", "closeProject", "loadReplay", "exit"];

    private static readonly string[] OperationsNeedingAProject =
    [
        "addSimulation", "removeSimulation", "selectSimulation", "listSimulations", "addChunk", "removeChunk",
        "sealChunk", "wakeChunk", "sleepChunk", "fillChunk", "setVoxelClassification", "setVoxelBlockedFaces",
        "setVoxelPermeability", "changeGasVolume", "setGasVolume", "resetGasVolume", "moveOccupiedVolume",
        "setVoxelTemperature",
        "igniteVoxel", "createMixture", "releaseMixture", "clearMixture", "listMixtures", "setMixtureVolume",
        "setMixtureTemperature", "addMixtureGas", "setMixtureGas", "fillMixtureFromReaction", "igniteMixture",
        "listReactions", "addReaction", "setReaction", "removeReaction", "importGasCatalog", "exportGasCatalog",
        "setChunkField", "injectGas", "clearVoxelGas", "editRegion", "sampleVoxels", "exportField", "renderSlice",
        "addGas", "removeGas", "updateGas", "listGases", "updateConfig", "getConfig", "describeConfig", "resetSolverConfig",
        "listSolvers", "setSolverEnabled", "setSolverInterval", "resetSolvers", "setSolverLayout",
        "applyTransportPreset", "listSolverCatalog",
        "addSolver", "removeSolver", "getSolverState", "setSolverState", "getSimulationComponents",
        "setSimulationComponentState", "createPortal", "createDock", "destroyLinkSet", "listLinkSets", "tick",
        "stepForward", "seekTick", "returnToHead", "createBranch", "selectBranch", "continueBranch", "listBranches",
        "timelineInfo", "verifyDeterminism", "saveReplay", "observe"
    ];

    [Test]
    public async Task CommandTable_ListsEveryOperationAndItsProjectRequirement()
    {
        string[] all = [.. OperationsNeedingAProject, .. OperationsWithoutAProject];

        // No project is open. A project operation stops at the project check, after the table lookup finds the
        // operation. An operation that can run without a project runs its handler. `exit` is last because it is the
        // end of the input.
        var run = await RunAsync([.. all.Select(op => Request(op, op))]);

        Assert.Multiple(() =>
        {
            Assert.That(HeadlessOperations.OperationNames, Is.EquivalentTo(all));
            foreach (string op in OperationsNeedingAProject)
                Assert.That(run.ErrorCode(op), Is.EqualTo("simulationNotCreated"), op);

            foreach (string op in OperationsWithoutAProject)
            {
                var response = run.Find(op);
                string? code = response.GetProperty("ok").GetBoolean()
                    ? null
                    : response.GetProperty("error").GetProperty("code").GetString();

                Assert.That(code, Is.Not.EqualTo("unknownOperation").And.Not.EqualTo("simulationNotCreated"), op);
            }
        });
    }

    [Test]
    public void CommandTable_ListsOnlyRealRequestProperties_AndEveryRequestPropertyIsUsed()
    {
        string[] envelope = ["protocolVersion", "id", "op"];
        var requestProperties = HeadlessJsonContext.Default.HeadlessRequest.Properties
            .Select(property => property.Name)
            .Except(envelope)
            .ToHashSet(StringComparer.Ordinal);

        var listed = HeadlessOperations.OperationNames
            .SelectMany(op => HeadlessOperations.GetOperationProperties(op)!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Multiple(() =>
        {
            Assert.That(requestProperties, Is.Not.Empty);
            Assert.That(listed.Except(requestProperties), Is.Empty, "listed names that no request property has");
            Assert.That(requestProperties.Except(listed), Is.Empty, "request properties that no operation lists");
        });
    }

    [Test]
    public async Task LogStream_GoesToStderrAndQuietDropsInfoLines()
    {
        var verbose = await RunWithArgsAsync([], CreateProject("create", 2, 1, 1), Request("exit", "exit"));
        var quiet = await RunAsync(CreateProject("create", 2, 1, 1), Request("exit", "exit"));

        Assert.Multiple(() =>
        {
            Assert.That(verbose.StandardError, Does.Contain("INFO").And.Contain("Created project 'Headless tests'"));
            Assert.That(verbose.StandardError, Does.Contain("tick=0"));
            Assert.That(verbose.OutputLines.All(line => line.StartsWith('{')), Is.True);
            Assert.That(quiet.StandardError, Is.Empty);
        });
    }

    [Test]
    public async Task State_ReportsProjectSimulationAndTimelineFlag()
    {
        var run = await RunAsync(
            CreateProject("create", 4, 4, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0}"),
            Request("tick", "tick", "\"count\":3"),
            Request("seek", "seekTick", "\"tick\":1"));

        var state = run.Find("seek").GetProperty("state");
        Assert.Multiple(() =>
        {
            Assert.That(state.GetProperty("project").GetString(), Is.EqualTo("Headless tests"));
            Assert.That(state.GetProperty("simulation").GetString(), Is.EqualTo("Simulation 1"));
            Assert.That(state.GetProperty("simulationCount").GetInt32(), Is.EqualTo(1));
            Assert.That(state.GetProperty("chunkCount").GetInt32(), Is.EqualTo(1));
            Assert.That(state.GetProperty("gasCount").GetInt32(), Is.EqualTo(1));
            Assert.That(state.GetProperty("tick").GetInt32(), Is.EqualTo(1));
            Assert.That(state.GetProperty("inspecting").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task Simulations_AddSelectAndAddressByNameOrId()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 2, 1),
            Request("add", "addSimulation", $"\"name\":\"Shuttle\",\"chunkDimensions\":{C(3, 3, 1)}"),
            Request("chunk-active", "addChunk", $"\"position\":{Coordinate0}"),
            Request("chunk-by-id", "addChunk", $"\"position\":{Coordinate0},\"simulation\":0"),
            Request("chunk-by-name", "addChunk", $"\"position\":{C(1, 0, 0)},\"simulation\":\"simulation 1\""),
            Request("missing", "addChunk", $"\"position\":{Coordinate0},\"simulation\":\"Nope\""),
            Request("select", "selectSimulation", "\"simulation\":0"),
            Request("list", "listSimulations"),
            Request("remove", "removeSimulation", "\"simulation\":\"Shuttle\""),
            Request("after", "listSimulations"));

        var simulations = run.Result("list").GetProperty("simulations");
        Assert.Multiple(() =>
        {
            Assert.That(run.Result("add").GetProperty("simulationName").GetString(), Is.EqualTo("Shuttle"));
            Assert.That(run.Find("chunk-active").GetProperty("state").GetProperty("simulation").GetString(), Is.EqualTo("Shuttle"));
            Assert.That(run.Find("chunk-active").GetProperty("state").GetProperty("chunkCount").GetInt32(), Is.EqualTo(1));
            Assert.That(run.Result("chunk-by-id").GetProperty("position").GetProperty("x").GetInt32(), Is.Zero);
            Assert.That(run.ErrorCode("missing"), Is.EqualTo("simulationNotFound"));
            Assert.That(simulations.GetArrayLength(), Is.EqualTo(2));
            Assert.That(simulations[0].GetProperty("chunkCount").GetInt32(), Is.EqualTo(2));
            Assert.That(simulations[0].GetProperty("active").GetBoolean(), Is.True);
            Assert.That(simulations[1].GetProperty("name").GetString(), Is.EqualTo("Shuttle"));
            Assert.That(simulations[1].GetProperty("chunkCount").GetInt32(), Is.EqualTo(1));
            Assert.That(run.Result("remove").GetProperty("changed").GetBoolean(), Is.True);
            Assert.That(run.Result("after").GetProperty("simulations").GetArrayLength(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task ChunkOperations_SealFillSleepAndWake()
    {
        var run = await RunAsync(
            CreateProject("create", 4, 4, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("seal", "sealChunk", $"\"position\":{Coordinate0}"),
            Request("sleep", "sleepChunk", $"\"position\":{Coordinate0}"),
            Request("wake", "wakeChunk", $"\"position\":{Coordinate0}"),
            Request("fill", "fillChunk", $"\"position\":{Coordinate0},\"classification\":2"),
            Request("sample", "sampleVoxels", $"\"points\":[{C(0, 0, 0)},{C(1, 1, 0)}],\"fields\":[\"classification\"]"),
            Request("remove", "removeChunk", $"\"position\":{Coordinate0}"),
            Request("again", "removeChunk", $"\"position\":{Coordinate0}"));

        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(GetFloat(values[0][0]), Is.EqualTo(2f));
            Assert.That(GetFloat(values[1][0]), Is.EqualTo(2f));
            Assert.That(run.Result("remove").GetProperty("changed").GetBoolean(), Is.True);
            Assert.That(run.Result("again").GetProperty("changed").GetBoolean(), Is.False);
        });
    }

    [Test]
    public async Task VoxelOperations_ClassifyHeatInjectAndClear()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("heat", "setVoxelTemperature", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)},\"temperatureK\":350"),
            Request(
                "inject",
                "injectGas",
                $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)},\"gasId\":0,\"moles\":2,\"temperatureK\":350"),
            Request("wall", "setVoxelClassification", $"\"position\":{Coordinate0},\"voxel\":{C(1, 0, 0)},\"classification\":-2"),
            Request(
                "before",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)}],\"fields\":[\"temperature\",\"totalMoles\",\"moles:0\"]"),
            Request("clear", "clearVoxelGas", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)}"),
            Request("after", "sampleVoxels", $"\"points\":[{C(0, 0, 0)}],\"fields\":[\"totalMoles\"]"));

        var before = run.Result("before").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(GetFloat(before[0][0]), Is.EqualTo(350f).Within(0.01f));
            Assert.That(GetFloat(before[0][1]), Is.EqualTo(2f).Within(1e-4f));
            Assert.That(GetFloat(before[0][2]), Is.EqualTo(2f).Within(1e-4f));
            Assert.That(float.IsNaN(GetFloat(before[1][0])), Is.True, "solid voxels read as NaN");
            Assert.That(GetFloat(run.Result("after").GetProperty("samples").GetProperty("values")[0][0]), Is.Zero);
        });
    }

    [Test]
    public async Task EditRegion_FillsGlobalBoxAcrossChunksAndCountsVoxels()
    {
        var run = await RunAsync(
            CreateProject("create", 4, 4, 1),
            Request(
                "region",
                "editRegion",
                $"\"min\":{C(-2, 0, 0)},\"max\":{C(5, 2, 0)},\"createChunks\":true,\"classification\":1," +
                "\"temperatureK\":300,\"gas\":[{\"gasId\":0,\"moles\":3}]"),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(-2, 0, 0)},{C(5, 2, 0)},{C(6, 2, 0)},{C(-3, 0, 0)}],\"fields\":[\"totalMoles\"]"),
            Request("repeat", "editRegion", $"\"min\":{C(-2, 0, 0)},\"max\":{C(5, 2, 0)}"),
            Request("outside", "editRegion", $"\"min\":{C(100, 0, 0)},\"max\":{C(101, 0, 0)}"),
            Request("reversed", "editRegion", $"\"min\":{C(2, 0, 0)},\"max\":{C(1, 0, 0)}"));

        var region = run.Result("region").GetProperty("region");
        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(region.GetProperty("voxelsEdited").GetInt64(), Is.EqualTo(8 * 3));
            Assert.That(region.GetProperty("voxelsSkipped").GetInt64(), Is.Zero);
            Assert.That(region.GetProperty("chunksCreated").GetInt32(), Is.EqualTo(3));
            Assert.That(region.GetProperty("chunksTouched").GetInt32(), Is.EqualTo(3));
            Assert.That(run.Find("region").GetProperty("state").GetProperty("chunkCount").GetInt32(), Is.EqualTo(3));
            Assert.That(GetFloat(values[0][0]), Is.EqualTo(3f));
            Assert.That(GetFloat(values[1][0]), Is.EqualTo(3f));
            Assert.That(float.IsNaN(GetFloat(values[2][0])), Is.False, "x = 6 shares a chunk with x = 5");
            Assert.That(float.IsNaN(GetFloat(values[3][0])), Is.False, "x = -3 shares a chunk with x = -2");
            Assert.That(run.Result("repeat").GetProperty("region").GetProperty("chunksCreated").GetInt32(), Is.Zero);
            Assert.That(run.Result("outside").GetProperty("region").GetProperty("voxelsSkipped").GetInt64(), Is.EqualTo(2));
            Assert.That(run.ErrorCode("reversed"), Is.EqualTo("invalidRegion"));
        });
    }

    [Test]
    public async Task EditRegion_PartialPressureConvertsWithTheIdealGasLaw()
    {
        // Voxel volume 8.31446262 m^3 makes n = p / T numerically, because R / V = 1.
        var run = await RunAsync(
            CreateProject("create", 4, 1, 1),
            Request(
                "region",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(3, 0, 0)},\"createChunks\":true,\"classification\":1," +
                "\"gas\":[{\"gasId\":0,\"partialPressurePa\":6000}],\"gasTemperatureK\":300"),
            Request("pressure", "sampleVoxels", $"\"points\":[{C(1, 0, 0)}],\"fields\":[\"pressure\",\"temperature\",\"totalMoles\"]"),
            Request(
                "both",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(0, 0, 0)},\"gas\":[{{\"gasId\":0,\"moles\":1,\"partialPressurePa\":1}}]"),
            Request("none", "editRegion", $"\"min\":{C(0, 0, 0)},\"max\":{C(0, 0, 0)},\"gas\":[{{\"gasId\":0}}]"),
            Request("badGas", "editRegion", $"\"min\":{C(0, 0, 0)},\"max\":{C(0, 0, 0)},\"gas\":[{{\"gasId\":9,\"moles\":1}}]"));

        var region = run.Result("region").GetProperty("region");
        var values = run.Result("pressure").GetProperty("samples").GetProperty("values")[0];
        Assert.Multiple(() =>
        {
            Assert.That(region.GetProperty("molesPerVoxel")[0].GetSingle(), Is.EqualTo(20f).Within(1e-3f));
            Assert.That(GetFloat(values[0]), Is.EqualTo(6000f).Within(1f));
            Assert.That(GetFloat(values[1]), Is.EqualTo(300f).Within(0.01f));
            Assert.That(GetFloat(values[2]), Is.EqualTo(20f).Within(1e-3f));
            Assert.That(run.ErrorCode("both"), Is.EqualTo("operationRejected"));
            Assert.That(run.ErrorCode("none"), Is.EqualTo("operationRejected"));
            Assert.That(run.ErrorCode("badGas"), Is.EqualTo("operationRejected"));
        });
    }

    [Test]
    public async Task EditRegion_ClearGasReplacesExistingGas()
    {
        var run = await RunAsync(
            CreateProject("create", 4, 1, 1),
            Request(
                "fill",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(3, 0, 0)},\"createChunks\":true,\"classification\":1,\"temperatureK\":300,\"gas\":[{{\"gasId\":0,\"moles\":5}}]"),
            Request(
                "replace",
                "editRegion",
                $"\"min\":{C(1, 0, 0)},\"max\":{C(2, 0, 0)},\"clearGas\":true,\"gas\":[{{\"gasId\":0,\"moles\":1}}],\"gasTemperatureK\":300"),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)},{C(2, 0, 0)},{C(3, 0, 0)}],\"fields\":[\"totalMoles\"]"));

        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.That(
            Enumerable.Range(0, 4).Select(index => GetFloat(values[index][0])),
            Is.EqualTo(new[] { 5f, 1f, 1f, 5f }).Within(1e-4f));
    }

    [Test]
    public async Task SampleVoxels_UnknownFieldAndMissingChunk()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("unknown", "sampleVoxels", $"\"points\":[{Coordinate0}],\"fields\":[\"notAField\"]"),
            Request("missing", "sampleVoxels", $"\"points\":[{C(50, 0, 0)}],\"fields\":[\"pressure\",\"classification\"]"));

        var values = run.Result("missing").GetProperty("samples").GetProperty("values")[0];
        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("fieldNotFound"));
            Assert.That(float.IsNaN(GetFloat(values[0])), Is.True);
            Assert.That(float.IsNaN(GetFloat(values[1])), Is.True);
        });
    }

    [Test]
    public async Task GasAndConfigOperations_RoundTrip()
    {
        const string Transport = "numos/gas/transport";
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request(
                "add",
                "addGas",
                "\"gas\":{\"name\":\"Second\",\"molarHeatCapacityAtConstantVolume\":2," +
                $"\"components\":{{\"{Transport}\":{{\"ThermalConductivity\":0.03}}}}}}"),
            Request("gases", "listGases"),
            Request("update", "updateConfig", "\"solverConfig\":{\"numos/gas-transport\":{\"BulkFlowCoefficient\":0.5}}"),
            Request("bad", "updateConfig", "\"solverConfig\":{\"numos/gas-transport\":{\"BulkFlowCoefficient\":-1}}"),
            Request("unknownMember", "updateConfig", "\"solverConfig\":{\"numos/gas-transport\":{\"Bulk\":0.5}}"),
            Request("unknownKey", "updateConfig", "\"solverConfig\":{\"numos/plasma\":{\"Bulk\":0.5}}"),
            Request("objectValue", "updateConfig", "\"config\":{\"VoxelVolume\":{\"value\":1}}"),
            Request("readOnly", "updateConfig", "\"config\":{\"GasRegistry\":1}"),
            Request("empty", "updateConfig"),
            Request(
                "flame",
                "updateConfig",
                "\"solverConfig\":{\"numos/gas-reactions\":{\"FlameSpeedScale\":2,\"IgnitionTransferEnabled\":false}}"),
            Request("scalar", "updateConfig", "\"config\":{\"GlobalTemperature\":250.5}"),
            Request("config", "getConfig"),
            Request("badComponent", "addGas", "\"gas\":{\"name\":\"Third\",\"components\":{\"numos/gas/none\":{}}}"),
            Request("remove", "removeGas", "\"gasId\":1"),
            Request("missing", "removeGas", "\"gasId\":7"));

        var config = run.Result("config").GetProperty("config");
        var solverConfig = config.GetProperty("solverConfig");
        Assert.Multiple(() =>
        {
            Assert.That(run.Result("add").GetProperty("gasId").GetInt32(), Is.EqualTo(1));
            Assert.That(run.Result("gases").GetProperty("gases").GetArrayLength(), Is.EqualTo(2));
            Assert.That(
                run.Result("gases").GetProperty("gases")[1].GetProperty("components").GetProperty(Transport)
                    .GetProperty("ThermalConductivity").GetSingle(),
                Is.EqualTo(0.03f));

            Assert.That(
                solverConfig.GetProperty("numos/gas-transport").GetProperty("BulkFlowCoefficient").GetSingle(),
                Is.EqualTo(0.5f));

            Assert.That(run.ErrorCode("bad"), Is.EqualTo("invalidValue"));
            Assert.That(
                run.Find("bad").GetProperty("error").GetProperty("message").GetString(),
                Does.Contain("'BulkFlowCoefficient'").And.Contain("'numos/gas-transport'"));

            Assert.That(run.ErrorCode("unknownMember"), Is.EqualTo("memberNotFound"));
            Assert.That(run.ErrorCode("unknownKey"), Is.EqualTo("configNotFound"));
            Assert.That(run.ErrorCode("objectValue"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("readOnly"), Is.EqualTo("memberReadOnly"));
            Assert.That(run.ErrorCode("empty"), Is.EqualTo("missingProperty"));
            var reactions = solverConfig.GetProperty("numos/gas-reactions");
            Assert.That(reactions.GetProperty("FlameSpeedScale").GetSingle(), Is.EqualTo(2f));
            Assert.That(reactions.GetProperty("IgnitionTransferEnabled").GetBoolean(), Is.False);
            Assert.That(reactions.TryGetProperty("StandardReactions", out _), Is.False);
            Assert.That(config.GetProperty("members").GetProperty("GlobalTemperature").GetSingle(), Is.EqualTo(250.5f));
            Assert.That(config.GetProperty("gases").GetArrayLength(), Is.EqualTo(2));
            Assert.That(run.ErrorCode("badComponent"), Is.EqualTo("componentNotFound"));
            Assert.That(run.Find("remove").GetProperty("state").GetProperty("gasCount").GetInt32(), Is.EqualTo(1));
            Assert.That(run.ErrorCode("missing"), Is.EqualTo("gasNotFound"));
        });
    }

    [Test]
    public async Task UpdateConfig_SetsTheRandomSeedToAnyUInt64()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("before", "getConfig"),
            Request("update", "updateConfig", "\"config\":{\"RandomSeed\":18446744073709551615}"),
            Request("after", "getConfig"));

        static ulong Seed(JsonElement result)
        {
            return result.GetProperty("config").GetProperty("members").GetProperty("RandomSeed").GetUInt64();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Seed(run.Result("before")), Is.Zero);
            Assert.That(Seed(run.Result("after")), Is.EqualTo(ulong.MaxValue));
        });
    }

    [Test]
    public async Task UpdateConfig_SetsAndBoundsTheMinimumGasVolumeFraction()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("before", "getConfig"),
            Request("update", "updateConfig", "\"config\":{\"MinimumGasVolumeFraction\":0.25}"),
            Request("zero", "updateConfig", "\"config\":{\"MinimumGasVolumeFraction\":0}"),
            Request("aboveOne", "updateConfig", "\"config\":{\"MinimumGasVolumeFraction\":1.5}"),
            Request("after", "getConfig"));

        static float Fraction(JsonElement result)
        {
            return result.GetProperty("config").GetProperty("members").GetProperty("MinimumGasVolumeFraction").GetSingle();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Fraction(run.Result("before")), Is.EqualTo(0.1f));
            Assert.That(run.ErrorCode("zero"), Is.EqualTo("invalidValue"));
            Assert.That(run.ErrorCode("aboveOne"), Is.EqualTo("invalidValue"));
            Assert.That(Fraction(run.Result("after")), Is.EqualTo(0.25f));
        });
    }

    [Test]
    public async Task UpdateConfig_RejectsEulerAndMolarMassValuesOutsideTheirRange()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("courant", "updateConfig", "\"solverConfig\":{\"numos/euler-flow\":{\"CourantNumber\":1.5}}"),
            Request("substeps", "updateConfig", "\"solverConfig\":{\"numos/euler-flow\":{\"MaxSubstepsPerSecond\":-1}}"),
            Request("linkArea", "updateConfig", "\"solverConfig\":{\"numos/gas-transport\":{\"DefaultLinkAreaFraction\":2}}"),
            Request("molarMass", "updateConfig", "\"config\":{\"ReferenceMolarMass\":0}"),
            Request("config", "getConfig"));

        string ErrorMessage(string id)
        {
            return run.Find(id).GetProperty("error").GetProperty("message").GetString()!;
        }

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("courant"), Is.EqualTo("invalidValue"));
            Assert.That(run.ErrorCode("substeps"), Is.EqualTo("invalidValue"));
            Assert.That(run.ErrorCode("linkArea"), Is.EqualTo("invalidValue"));
            Assert.That(run.ErrorCode("molarMass"), Is.EqualTo("invalidValue"));
            Assert.That(ErrorMessage("courant"), Does.Contain("'CourantNumber' of the solver configuration 'numos/euler-flow'"));
            Assert.That(ErrorMessage("molarMass"), Does.Contain("'ReferenceMolarMass' of the atmosphere configuration"));
            Assert.That(
                run.Result("config").GetProperty("config").GetProperty("solverConfig").TryGetProperty("numos/euler-flow", out _),
                Is.False);
        });
    }

    [Test]
    public async Task Solvers_ListDisableAndReset()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("list", "listSolvers"),
            Request("off", "setSolverEnabled", "\"solver\":\"boundary-flow\",\"enabled\":false"),
            Request("after", "listSolvers"),
            Request("reset", "resetSolvers"),
            Request("restored", "listSolvers"),
            Request("unknown", "setSolverEnabled", "\"solver\":\"nope\",\"enabled\":false"));

        bool Enabled(string id)
        {
            return run.Result(id).GetProperty("solvers").EnumerateArray()
                .Single(step => step.GetProperty("name").GetString() == "boundary-flow")
                .GetProperty("isEnabled").GetBoolean();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Enabled("list"), Is.True);
            Assert.That(Enabled("after"), Is.False);
            Assert.That(Enabled("restored"), Is.True);
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("solverNotFound"));
        });
    }

    [Test]
    public async Task SolverLayout_ReordersTogglesAndRejectsBadInput()
    {
        const string legacy =
            "\"stages\":[{\"name\":\"advection\",\"enabled\":true},{\"name\":\"thermodynamics\",\"enabled\":false}," +
            "{\"name\":\"explicit-gas-transport\",\"enabled\":true}]";

        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("set", "setSolverLayout", legacy),
            Request("list", "listSolvers"),
            Request("again", "setSolverLayout", legacy),
            Request(
                "duplicate",
                "setSolverLayout",
                "\"stages\":[{\"name\":\"advection\",\"enabled\":true},{\"name\":\"advection\",\"enabled\":true}]"),
            Request("unknown", "setSolverLayout", "\"stages\":[{\"name\":\"nope\",\"enabled\":true}]"),
            Request("noEnabled", "setSolverLayout", "\"stages\":[{\"name\":\"advection\"}]"),
            Request("missing", "setSolverLayout"),
            Request("after", "listSolvers"));

        var names = run.Result("list").GetProperty("solvers").EnumerateArray()
            .Select(static step => step.GetProperty("name").GetString())
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(run.Result("set").GetProperty("changed").GetBoolean(), Is.True);
            Assert.That(names, Is.EqualTo(new[] { "advection", "thermodynamics", "explicit-gas-transport" }));
            Assert.That(run.Result("again").TryGetProperty("changed", out var changed) && changed.GetBoolean(), Is.False);
            Assert.That(run.ErrorCode("duplicate"), Is.EqualTo("operationRejected"));
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("operationRejected"));
            Assert.That(run.ErrorCode("noEnabled"), Is.EqualTo("missingProperty"));
            Assert.That(run.ErrorCode("missing"), Is.EqualTo("missingProperty"));
            Assert.That(run.Result("after").GetProperty("solvers").GetArrayLength(), Is.EqualTo(3));
        });
    }

    [Test]
    public async Task TransportPreset_SwapsOnlyTheTransportStages()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("off", "setSolverEnabled", "\"solver\":\"thermodynamics\",\"enabled\":false"),
            Request("legacy", "applyTransportPreset", "\"layout\":\"legacy\""),
            Request("list", "listSolvers"),
            Request("bad", "applyTransportPreset", "\"layout\":\"plasma\""),
            Request("none", "applyTransportPreset"));

        var steps = run.Result("list").GetProperty("solvers").EnumerateArray()
            .Select(static step => (step.GetProperty("name").GetString(), step.GetProperty("isEnabled").GetBoolean()))
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(
                steps.Select(static step => step.Item1),
                Does.Contain("advection").And.Contain("boundary-flow").And.Not.Contain("euler-flow"));

            Assert.That(steps.Single(static step => step.Item1 == "thermodynamics").Item2, Is.False);
            Assert.That(run.ErrorCode("bad"), Is.EqualTo("unknownLayout"));
            Assert.That(run.ErrorCode("none"), Is.EqualTo("missingProperty"));
        });
    }

    /// <summary>
    ///     <c>createProject</c> and <c>resetSolvers</c> read a catalog layout name from <c>layout</c>. A reset without
    ///     one installs the project's layout, not the model the stages run.
    /// </summary>
    [Test]
    public async Task Layouts_PickTheStages()
    {
        string dimensions = $"\"chunkDimensions\":{C(2, 1, 1)}";
        var run = await RunAsync(
            Request("layouts", "listLayouts"),
            Request("unknown", "createProject", $"\"layout\":\"no-such-layout\",{dimensions}"),
            Request("create", "createProject", $"\"layout\":\"legacy\",{dimensions}"),
            Request("created", "listSolvers"),
            Request("toEuler", "resetSolvers", "\"layout\":\"euler\""),
            Request("euler", "listSolvers"),
            Request("project", "resetSolvers"),
            Request("projectLayout", "listSolvers"),
            Request("resetUnknown", "resetSolvers", "\"layout\":\"no-such-layout\""));

        static string?[] Names(JsonElement result)
        {
            return result.GetProperty("solvers").EnumerateArray()
                .Select(static step => step.GetProperty("name").GetString())
                .ToArray();
        }

        var layouts = run.Result("layouts");
        Assert.Multiple(() =>
        {
            Assert.That(
                layouts.GetProperty("layouts").EnumerateArray().Select(static name => name.GetString()),
                Does.Contain("euler").And.Contain("legacy"));

            Assert.That(layouts.GetProperty("defaultLayout").GetString(), Is.EqualTo("euler"));
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("unknownLayout"));
            Assert.That(Names(run.Result("created")), Is.EqualTo(NumosLayouts.Legacy.Stages));
            Assert.That(Names(run.Result("euler")), Is.EqualTo(NumosLayouts.Euler.Stages));
            Assert.That(Names(run.Result("projectLayout")), Is.EqualTo(NumosLayouts.Legacy.Stages));
            Assert.That(run.ErrorCode("resetUnknown"), Is.EqualTo("unknownLayout"));
        });
    }

    [Test]
    public async Task Portals_CarryAnAreaFractionAndRejectBadOnes()
    {
        string endpoints =
            $"\"first\":{{\"simulation\":0,\"position\":{Coordinate0},\"voxel\":{C(1, 0, 0)}}}," +
            $"\"second\":{{\"simulation\":\"B\",\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)}}}";

        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("add", "addSimulation", $"\"name\":\"B\",\"chunkDimensions\":{C(2, 1, 1)}"),
            Request("chunk-b", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("bad", "createPortal", endpoints + ",\"areaFraction\":1.5"),
            Request("portal", "createPortal", endpoints + ",\"areaFraction\":0.25"),
            Request("tick", "tick", "\"count\":1"),
            Request("links", "listLinkSets"));

        var sets = run.Result("links").GetProperty("linkSets");
        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("bad"), Is.EqualTo("invalidRequest"));
            Assert.That(sets[0].GetProperty("areaFraction").GetSingle(), Is.EqualTo(0.25f));
        });
    }

    [Test]
    public async Task Portals_ConnectTwoSimulationsAndAppearInTheLinkList()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk-a", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("add", "addSimulation", $"\"name\":\"B\",\"chunkDimensions\":{C(2, 1, 1)}"),
            Request("chunk-b", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request(
                "portal",
                "createPortal",
                $"\"first\":{{\"simulation\":0,\"position\":{Coordinate0},\"voxel\":{C(1, 0, 0)}}}," +
                $"\"second\":{{\"simulation\":\"B\",\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)}}},\"flags\":\"gas\""),
            Request("tick", "tick", "\"count\":1"),
            Request("links", "listLinkSets"),
            Request("destroy", "destroyLinkSet", "\"linkSet\":{\"index\":0,\"generation\":1}"),
            Request("tick-2", "tick", "\"count\":1"),
            Request("after", "listLinkSets"));

        var sets = run.Result("links").GetProperty("linkSets");
        var handle = run.Result("portal").GetProperty("linkSet");

        Assert.Multiple(() =>
        {
            Assert.That(sets.GetArrayLength(), Is.EqualTo(1));
            Assert.That(sets[0].GetProperty("kind").GetString(), Is.EqualTo("Portal"));
            Assert.That(sets[0].GetProperty("linkCount").GetInt32(), Is.EqualTo(1));
            Assert.That(sets[0].GetProperty("flags").GetString(), Is.EqualTo("GasTransport"));
            Assert.That(handle.GetProperty("index").GetInt32(), Is.Zero);
            Assert.That(handle.GetProperty("generation").GetUInt32(), Is.EqualTo(1));
            Assert.That(run.Find("destroy").GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(run.Result("after").GetProperty("linkSets").GetArrayLength(), Is.Zero);
        });
    }

    [Test]
    public async Task Timeline_SeekReturnBranchAndInfo()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("tick", "tick", "\"count\":6"),
            Request("live", "timelineInfo"),
            Request("seek", "seekTick", "\"tick\":2"),
            Request("inspect", "timelineInfo"),
            Request("blocked", "tick", "\"count\":1"),
            Request("step", "stepForward"),
            Request("branch", "createBranch"),
            Request("select", "selectBranch", "\"branchId\":0"),
            Request("missing", "selectBranch", "\"branchId\":99"),
            Request("head", "returnToHead"),
            Request("back", "timelineInfo"),
            Request("continue", "continueBranch"),
            Request("resumed", "timelineInfo"),
            Request("branches", "listBranches"));

        var live = run.Result("live").GetProperty("timeline");
        var inspect = run.Result("inspect").GetProperty("timeline");
        var back = run.Result("back").GetProperty("timeline");
        Assert.Multiple(() =>
        {
            Assert.That(live.GetProperty("headTick").GetInt32(), Is.EqualTo(6));
            Assert.That(live.GetProperty("inspecting").GetBoolean(), Is.False);
            Assert.That(inspect.GetProperty("inspecting").GetBoolean(), Is.True);
            Assert.That(inspect.GetProperty("positionTick").GetInt32(), Is.EqualTo(2));
            Assert.That(inspect.GetProperty("headTick").GetInt32(), Is.EqualTo(6));
            Assert.That(inspect.GetProperty("stateHash").GetString(), Is.Not.EqualTo(live.GetProperty("stateHash").GetString()));
            Assert.That(run.ErrorCode("blocked"), Is.EqualTo("operationRejected"));
            Assert.That(run.Result("step").GetProperty("moved").GetString(), Is.EqualTo("Seeked"));
            Assert.That(run.Result("branch").GetProperty("branch").GetProperty("forkTick").GetInt32(), Is.EqualTo(3));
            Assert.That(run.ErrorCode("missing"), Is.EqualTo("branchNotFound"));
            Assert.That(back.GetProperty("positionTick").GetInt32(), Is.EqualTo(6));
            Assert.That(run.Result("resumed").GetProperty("timeline").GetProperty("inspecting").GetBoolean(), Is.False);
            Assert.That(back.GetProperty("checkpoints").GetArrayLength(), Is.GreaterThan(0));
            Assert.That(run.Result("branches").GetProperty("branches").GetArrayLength(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task VerifyDeterminism_ReportsBothRunsAndEndsOnTheRecordedHead()
    {
        string[] setup =
        [
            CreateProject("create", 2, 1, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request(
                "gas",
                "injectGas",
                $"\"position\":{Coordinate0},\"voxel\":{Coordinate0},\"gasId\":0,\"moles\":4,\"temperatureK\":300"),
            Request("warm", "tick", "\"count\":2")
        ];

        var run = await RunAsync(
        [
            .. setup,
            Request("verify", "verifyDeterminism", "\"ticks\":5"),
            Request("info", "timelineInfo"),
            Request("missing", "verifyDeterminism"),
            Request("zero", "verifyDeterminism", "\"ticks\":0"),
            Request("seek", "seekTick", "\"tick\":1"),
            Request("blocked", "verifyDeterminism", "\"ticks\":1"),
            Request("head", "returnToHead"),
            Request("after", "tick", "\"count\":1")
        ]);

        var plain = await RunAsync([.. setup, Request("tick", "tick", "\"count\":5"), Request("info", "timelineInfo")]);

        var verify = run.Find("verify");
        var determinism = verify.GetProperty("result").GetProperty("determinism");
        var info = run.Result("info").GetProperty("timeline");
        Assert.Multiple(() =>
        {
            Assert.That(verify.GetProperty("ok").GetBoolean(), Is.True, verify.GetRawText());
            Assert.That(verify.GetProperty("result").GetProperty("ticksExecuted").GetInt32(), Is.EqualTo(5));
            Assert.That(verify.GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(7));
            Assert.That(verify.GetProperty("state").GetProperty("inspecting").GetBoolean(), Is.False);
            Assert.That(determinism.GetProperty("deterministic").GetBoolean(), Is.True);
            Assert.That(determinism.GetProperty("startTick").GetInt32(), Is.EqualTo(2));
            Assert.That(determinism.GetProperty("endTick").GetInt32(), Is.EqualTo(7));
            Assert.That(
                determinism.GetProperty("secondHash").GetString(),
                Is.EqualTo(determinism.GetProperty("firstHash").GetString()));

            Assert.That(determinism.GetProperty("differences").GetArrayLength(), Is.Zero);
            Assert.That(info.GetProperty("headTick").GetInt32(), Is.EqualTo(7));
            Assert.That(info.GetProperty("stateHash").GetString(), Is.EqualTo(determinism.GetProperty("firstHash").GetString()));
            Assert.That(
                info.GetProperty("stateHash").GetString(),
                Is.EqualTo(plain.Result("info").GetProperty("timeline").GetProperty("stateHash").GetString()));

            Assert.That(run.ErrorCode("missing"), Is.EqualTo("missingProperty"));
            Assert.That(run.ErrorCode("zero"), Is.EqualTo("invalidTickCount"));
            Assert.That(run.ErrorCode("blocked"), Is.EqualTo("operationRejected"));
            Assert.That(run.Find("after").GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(8));
        });
    }

    [Test]
    public async Task Replay_SaveThenLoadRestoresTheSameStateHash()
    {
        string path = PathFor("shock.numos");
        var save = await RunAsync(
            CreateProject("create", 4, 1, 1),
            Request(
                "fill",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(7, 0, 0)},\"createChunks\":true,\"classification\":1,\"temperatureK\":300,\"gas\":[{{\"gasId\":0,\"partialPressurePa\":3000}}],\"gasTemperatureK\":300"),
            Request(
                "gas",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(3, 0, 0)},\"gas\":[{{\"gasId\":0,\"partialPressurePa\":3000}}],\"gasTemperatureK\":300"),
            Request("tick", "tick", "\"count\":10"),
            Request("info", "timelineInfo"),
            Request("save", "saveReplay", $"\"path\":\"{path}\""),
            Request("again", "saveReplay", $"\"path\":\"{path}\""),
            Request("overwrite", "saveReplay", $"\"path\":\"{path}\",\"overwrite\":true"));

        var load = await RunAsync(
            Request("load", "loadReplay", $"\"path\":\"{path}\""),
            Request("start", "timelineInfo"),
            Request("head", "returnToHead"),
            Request("info", "timelineInfo"),
            Request("continue", "continueBranch"),
            Request("tick", "tick", "\"count\":1"));

        string savedHash = save.Result("info").GetProperty("timeline").GetProperty("stateHash").GetString()!;
        string loadedHash = load.Result("info").GetProperty("timeline").GetProperty("stateHash").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True);
            Assert.That(save.Result("save").GetProperty("path").GetString(), Does.EndWith("shock.numos"));
            Assert.That(save.ErrorCode("again"), Is.EqualTo("ioError"));
            Assert.That(loadedHash, Is.EqualTo(savedHash));
            Assert.That(load.Find("load").GetProperty("state").GetProperty("tick").GetInt32(), Is.Zero);
            Assert.That(load.Result("start").GetProperty("timeline").GetProperty("headTick").GetInt32(), Is.EqualTo(10));
            Assert.That(load.Find("head").GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(10));
            Assert.That(load.Find("tick").GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(11));
        });
    }

    [Test]
    public async Task LoadReplay_AtHeadTicksWithoutReturningToHead()
    {
        string path = PathFor("at-head.numos");
        await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("tick", "tick", "\"count\":4"),
            Request("save", "saveReplay", $"\"path\":\"{path}\""));

        var load = await RunAsync(
            Request("load", "loadReplay", $"\"path\":\"{path}\",\"atHead\":true"),
            Request("tick", "tick", "\"count\":2"));

        Assert.Multiple(() =>
        {
            Assert.That(load.Find("load").GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(4));
            Assert.That(load.Find("load").GetProperty("state").GetProperty("inspecting").GetBoolean(), Is.False);
            Assert.That(load.Find("tick").GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(6));
        });
    }

    [Test]
    public async Task Observe_ReportsTheStateHashOfTheAddressedSimulation()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("one", "observe"),
            Request("tick", "tick", "\"count\":1"),
            Request("two", "observe"),
            Request("missing", "observe", "\"simulation\":\"Nope\""));

        Assert.Multiple(() =>
        {
            Assert.That(run.Result("one").GetProperty("stateHash").GetString(), Has.Length.EqualTo(16));
            Assert.That(
                run.Result("two").GetProperty("stateHash").GetString(),
                Is.Not.EqualTo(run.Result("one").GetProperty("stateHash").GetString()));

            Assert.That(run.ErrorCode("missing"), Is.EqualTo("simulationNotFound"));
        });
    }

    [Test]
    public async Task CreateProject_TickRate_SetsTheWorldRateAndRejectsBadValues()
    {
        var run = await RunAsync(
            Request("bad", "createProject", $"\"chunkDimensions\":{C(2, 1, 1)},\"tickRate\":30"),
            Request("create", "createProject", $"\"chunkDimensions\":{C(2, 1, 1)},\"tickRate\":960"),
            Request("tick", "tick", "\"count\":960"));

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("bad"), Is.EqualTo("invalidRequest"));
            Assert.That(run.Find("create").GetProperty("state").GetProperty("tickRate").GetInt32(), Is.EqualTo(960));
            Assert.That(run.Find("tick").GetProperty("state").GetProperty("simulatedTime").GetDouble(), Is.EqualTo(1d).Within(1e-9));
        });
    }

    [Test]
    public async Task TickRate_FromCreateProject_SurvivesSaveAndLoad()
    {
        string path = PathFor("rate.numos");
        var save = await RunAsync(
            Request("create", "createProject", $"\"chunkDimensions\":{C(2, 1, 1)},\"tickRate\":40"),
            Request("bad", "createProject", $"\"chunkDimensions\":{C(2, 1, 1)},\"tickRate\":33"),
            Request("b", "tick", "\"count\":80"),
            Request("save", "saveReplay", $"\"path\":\"{path}\""));

        var load = await RunAsync(Request("load", "loadReplay", $"\"path\":\"{path}\",\"atHead\":true"));

        var saved = save.Find("b").GetProperty("state");
        var loaded = load.Find("load").GetProperty("state");
        Assert.Multiple(() =>
        {
            Assert.That(save.ErrorCode("bad"), Is.EqualTo("invalidRequest"));
            Assert.That(saved.GetProperty("simulatedTime").GetDouble(), Is.EqualTo(2d).Within(1e-9));
            Assert.That(loaded.GetProperty("tickRate").GetInt32(), Is.EqualTo(40));
            Assert.That(loaded.GetProperty("simulatedTime").GetDouble(), Is.EqualTo(2d).Within(1e-9));
        });
    }

    [Test]
    public async Task Tick_Seconds_ConvertsAtTheCurrentRate()
    {
        var run = await RunAsync(
            Request("create", "createProject", $"\"chunkDimensions\":{C(2, 1, 1)},\"tickRate\":960"),
            Request("tick", "tick", "\"seconds\":0.5"),
            Request("both", "tick", "\"seconds\":1,\"count\":1"),
            Request("neither", "tick"),
            Request("tiny", "tick", "\"seconds\":0.0001"),
            Request("huge", "tick", "\"seconds\":100000"));

        Assert.Multiple(() =>
        {
            Assert.That(run.Result("tick").GetProperty("ticksExecuted").GetInt32(), Is.EqualTo(480));
            Assert.That(run.Find("tick").GetProperty("state").GetProperty("tick").GetInt32(), Is.EqualTo(480));
            Assert.That(run.ErrorCode("both"), Is.EqualTo("invalidTickCount"));
            Assert.That(run.ErrorCode("neither"), Is.EqualTo("invalidTickCount"));
            Assert.That(run.ErrorCode("tiny"), Is.EqualTo("invalidTickCount"));
            Assert.That(run.ErrorCode("huge"), Is.EqualTo("invalidTickCount"));
        });
    }

    [Test]
    public async Task SolverIntervals_AreListedSetAndLaidOut()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("list", "listSolvers"),
            Request("set", "setSolverInterval", "\"solver\":\"advection\",\"interval\":4"),
            Request("zero", "setSolverInterval", "\"solver\":\"advection\",\"interval\":0"),
            Request("unknown", "setSolverInterval", "\"solver\":\"nope\",\"interval\":2"),
            Request(
                "layout",
                "setSolverLayout",
                "\"stages\":[{\"name\":\"advection\",\"enabled\":true,\"interval\":8},{\"name\":\"boundary-flow\",\"enabled\":true}]"),
            Request("after", "listSolvers"));

        int Interval(string id, string name)
        {
            return run.Result(id).GetProperty("solvers").EnumerateArray()
                .Single(step => step.GetProperty("name").GetString() == name)
                .GetProperty("interval").GetInt32();
        }

        Assert.Multiple(() =>
        {
            Assert.That(Interval("list", "advection"), Is.EqualTo(1));
            Assert.That(run.Result("set").GetProperty("changed").GetBoolean(), Is.True);
            Assert.That(run.ErrorCode("zero"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("solverNotFound"));
            Assert.That(Interval("after", "advection"), Is.EqualTo(8));
        });
    }
}
