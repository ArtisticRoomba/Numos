using System.Text.Json;
using Numos.CoreSim;
using Numos.CoreSim.State;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

/// <summary>
///     A solver configuration only this test project declares. Its generated module initializer registers it, so the
///     runner reaches it by key with no code that names the type.
/// </summary>
public sealed partial class HeadlessSparkConfig : IAtmosSolverConfiguration
{
    public const string ConfigurationKey = "numos-headless-tests/spark";

    [NumosSerialize]
    [System.ComponentModel.Description("Sparks per second.")]
    [System.ComponentModel.DataAnnotations.Range(0, 10, MaximumIsExclusive = true)]
    public float Rate { get; init; } = 2f;

    [NumosSerialize]
    public bool Enabled { get; init; } = true;

    [NumosSerialize]
    public int? Limit { get; init; } = 5;

    [NumosSerialize]
    public IReadOnlyList<int> Fuels { get; init; } = [];

    public string Key => ConfigurationKey;
}

/// <summary>
///     A gas component only this test project declares.
/// </summary>
[GasComponent(ComponentKey)]
public partial record struct HeadlessGlow
{
    public const string ComponentKey = "numos-headless-tests/glow";

    [NumosSerialize]
    [System.ComponentModel.Description("Light the gas gives off.")]
    [System.ComponentModel.DataAnnotations.Range(0, double.MaxValue)]
    public float Brightness;
}

[TestFixture]
public sealed class HeadlessConfigTypesTests
{
    private const string Spark = HeadlessSparkConfig.ConfigurationKey;
    private const string Glow = HeadlessGlow.ComponentKey;

    private static JsonElement Member(JsonElement members, string name)
    {
        return members.EnumerateArray().Single(member => member.GetProperty("name").GetString() == name);
    }

    private static JsonElement Entry(JsonElement entries, string key)
    {
        return entries.EnumerateArray().Single(entry => entry.GetProperty("key").GetString() == key);
    }

    [Test]
    public async Task DescribeConfig_ListsModAndNumosTypesWithTheirMembers()
    {
        var run = await RunAsync(CreateProject("create", 2, 1, 1), Request("describe", "describeConfig"));

        var result = run.Result("describe");
        var spark = Entry(result.GetProperty("solverConfigs"), Spark);
        var rate = Member(spark.GetProperty("members"), nameof(HeadlessSparkConfig.Rate));
        var fuels = Member(spark.GetProperty("members"), nameof(HeadlessSparkConfig.Fuels));
        var glow = Entry(result.GetProperty("gasComponentTypes"), Glow);
        var brightness = Member(glow.GetProperty("members"), nameof(HeadlessGlow.Brightness));
        var temperature = Member(result.GetProperty("configMembers"), nameof(AtmosConfig.GlobalTemperature));

        Assert.Multiple(() =>
        {
            Assert.That(spark.GetProperty("present").GetBoolean(), Is.False);
            Assert.That(rate.GetProperty("value").GetSingle(), Is.EqualTo(2f));
            Assert.That(rate.GetProperty("description").GetString(), Is.EqualTo("Sparks per second."));
            Assert.That(rate.GetProperty("minimum").GetDouble(), Is.Zero);
            Assert.That(rate.GetProperty("maximum").GetDouble(), Is.EqualTo(10));
            Assert.That(rate.GetProperty("maximumExclusive").GetBoolean(), Is.True);
            Assert.That(rate.TryGetProperty("minimumExclusive", out _), Is.False);
            Assert.That(rate.GetProperty("canWrite").GetBoolean(), Is.True);
            Assert.That(fuels.GetProperty("canWrite").GetBoolean(), Is.False);
            Assert.That(fuels.GetProperty("itemCount").GetInt32(), Is.Zero);
            Assert.That(brightness.GetProperty("value").GetSingle(), Is.Zero);
            Assert.That(brightness.TryGetProperty("maximum", out _), Is.False);
            Assert.That(temperature.GetProperty("unit").GetString(), Is.EqualTo("Kelvin"));
            Assert.That(Entry(result.GetProperty("solverConfigs"), "numos/gas-transport").GetProperty("present").GetBoolean(), Is.True);
            Assert.That(
                result.GetProperty("gasComponentTypes").EnumerateArray().Select(entry => entry.GetProperty("key").GetString()),
                Does.Contain("numos/gas/transport").And.Contain("numos/gas/phase-change"));
        });
    }

    [Test]
    public async Task CreateProject_AppliesModConfigAndGasComponents_AndResetRemovesTheConfig()
    {
        static string Create(string id, string extraComponent)
        {
            return Request(
                id,
                "createProject",
                $"\"layout\":\"legacy\",\"chunkDimensions\":{C(2, 1, 1)}," +
                "\"config\":{\"GlobalTemperature\":250}," +
                $"\"solverConfig\":{{\"{Spark}\":{{\"Rate\":4.5,\"Enabled\":false}}}}," +
                "\"gases\":[{\"name\":\"Neon\",\"molarHeatCapacityAtConstantVolume\":12.5," +
                $"\"components\":{{\"{Glow}\":{{\"Brightness\":0.75}}{extraComponent}}}}}]");
        }

        var run = await RunAsync(
            Create("unknownComponent", $",\"{Glow}-missing\":{{}}"),
            Create("create", string.Empty),
            Request("config", "getConfig"),
            Request("update", "updateConfig", $"\"solverConfig\":{{\"{Spark}\":{{\"Rate\":10}}}}"),
            Request("reset", "resetSolverConfig", $"\"key\":\"{Spark}\""),
            Request("resetAgain", "resetSolverConfig", $"\"key\":\"{Spark}\""),
            Request("resetUnknown", "resetSolverConfig", "\"key\":\"numos-headless-tests/none\""),
            Request("after", "getConfig"));

        var config = run.Result("config").GetProperty("config");
        var spark = config.GetProperty("solverConfig").GetProperty(Spark);
        var neon = config.GetProperty("gases")[0];

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("unknownComponent"), Is.EqualTo("componentNotFound"));
            Assert.That(config.GetProperty("members").GetProperty("GlobalTemperature").GetSingle(), Is.EqualTo(250f));
            Assert.That(spark.GetProperty("Rate").GetSingle(), Is.EqualTo(4.5f));
            Assert.That(spark.GetProperty("Enabled").GetBoolean(), Is.False);
            Assert.That(spark.TryGetProperty("Fuels", out _), Is.False);
            Assert.That(neon.GetProperty("name").GetString(), Is.EqualTo("Neon"));
            Assert.That(
                neon.GetProperty("components").GetProperty(Glow).GetProperty("Brightness").GetSingle(),
                Is.EqualTo(0.75f));

            Assert.That(run.ErrorCode("update"), Is.EqualTo("invalidValue"));
            Assert.That(
                run.Find("update").GetProperty("error").GetProperty("message").GetString(),
                Does.Contain("'Rate'").And.Contain(Spark));

            Assert.That(run.Result("reset").GetProperty("changed").GetBoolean(), Is.True);
            Assert.That(run.Result("resetAgain").GetProperty("changed").GetBoolean(), Is.False);
            Assert.That(run.ErrorCode("resetUnknown"), Is.EqualTo("configNotFound"));
            Assert.That(
                run.Result("after").GetProperty("config").GetProperty("solverConfig").TryGetProperty(Spark, out _),
                Is.False);
        });
    }

    [Test]
    public async Task UpdateConfig_ChecksEveryValueBeforeItAppliesAny()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request(
                "update",
                "updateConfig",
                "\"config\":{\"GlobalTemperature\":200}," +
                $"\"solverConfig\":{{\"{Spark}\":{{\"Rate\":-1}}}}"),
            Request("config", "getConfig"));

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("update"), Is.EqualTo("invalidValue"));
            Assert.That(
                run.Result("config").GetProperty("config").GetProperty("members").GetProperty("GlobalTemperature")
                    .GetSingle(),
                Is.Not.EqualTo(200f));
        });
    }

    [Test]
    public async Task UpdateConfig_ValidatesTheMemberBeforeItsJsonValue()
    {
        static string Edit(string id, string name, string value)
        {
            return Request(id, "updateConfig", $"\"solverConfig\":{{\"{Spark}\":{{\"{name}\":{value}}}}}");
        }

        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Edit("unknown", "Unknown", "{}"),
            Edit("readOnly", "Fuels", "{}"),
            Edit("badJson", "Rate", "{}"),
            Edit("infinite", "Rate", "\"Infinity\""),
            Edit("nullable", "Limit", "null"),
            Edit("required", "Rate", "null"),
            Request("config", "getConfig"));

        var config = run.Result("config").GetProperty("config").GetProperty("solverConfig").GetProperty(Spark);
        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("memberNotFound"));
            Assert.That(run.ErrorCode("readOnly"), Is.EqualTo("memberReadOnly"));
            Assert.That(run.ErrorCode("badJson"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("infinite"), Is.EqualTo("invalidValue"));
            Assert.That(run.ErrorCode("required"), Is.EqualTo("invalidValue"));
            Assert.That(config.GetProperty("Limit").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(config.GetProperty("Rate").GetSingle(), Is.EqualTo(2f));
        });
    }

    [Test]
    public async Task UpdateGas_AddsSetsAndRemovesComponentsByKey()
    {
        const string Transport = "numos/gas/transport";
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("add", "updateGas", $"\"gasId\":0,\"components\":{{\"{Glow}\":{{\"Brightness\":0.5}}}}"),
            Request("added", "listGases"),
            Request(
                "swap",
                "updateGas",
                $"\"gasId\":0,\"components\":{{\"{Transport}\":{{}}}},\"removeComponents\":[\"{Glow}\"]"),
            Request("swapped", "listGases"),
            Request(
                "bad",
                "updateGas",
                $"\"gasId\":0,\"components\":{{\"{Glow}\":{{\"Brightness\":-1}},\"{Transport}\":{{\"ThermalConductivity\":0.5}}}}"),
            Request("notHeld", "updateGas", $"\"gasId\":0,\"removeComponents\":[\"{Glow}\"]"),
            Request("both", "updateGas", $"\"gasId\":0,\"components\":{{\"{Transport}\":{{}}}},\"removeComponents\":[\"{Transport}\"]"),
            Request("unknownGas", "updateGas", "\"gasId\":5,\"removeComponents\":[]"),
            Request("empty", "updateGas", "\"gasId\":0"),
            Request("after", "listGases"));

        var added = run.Result("added").GetProperty("gases")[0].GetProperty("components");
        var swapped = run.Result("swapped").GetProperty("gases")[0].GetProperty("components");
        var after = run.Result("after").GetProperty("gases")[0].GetProperty("components");
        Assert.Multiple(() =>
        {
            Assert.That(run.Result("add").GetProperty("changed").GetBoolean(), Is.True);
            Assert.That(added.GetProperty(Glow).GetProperty("Brightness").GetSingle(), Is.EqualTo(0.5f));
            Assert.That(swapped.TryGetProperty(Glow, out _), Is.False);
            Assert.That(swapped.TryGetProperty(Transport, out _), Is.True);
            Assert.That(run.ErrorCode("bad"), Is.EqualTo("invalidValue"));
            Assert.That(after.TryGetProperty(Glow, out _), Is.False);
            Assert.That(after.GetProperty(Transport).GetProperty("ThermalConductivity").GetSingle(), Is.Zero);
            Assert.That(run.ErrorCode("notHeld"), Is.EqualTo("componentNotFound"));
            Assert.That(run.ErrorCode("both"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("unknownGas"), Is.EqualTo("gasNotFound"));
            Assert.That(run.ErrorCode("empty"), Is.EqualTo("missingProperty"));
        });
    }
}
