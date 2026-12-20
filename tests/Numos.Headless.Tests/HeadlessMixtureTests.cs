using System.Text.Json;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessMixtureTests
{
    private const string Handle = "{\"slot\":0,\"generation\":1}";

    private static string CreateCombustionProject(string id, int size = 1)
    {
        return Request(
            id,
            "createProject",
            $"\"gasCatalogPath\":{JsonSerializer.Serialize(CombustionFixture.CatalogPath)},\"chunkDimensions\":{C(size, 1, 1)}");
    }

    private static float Float(JsonElement element)
    {
        return element.GetSingle();
    }

    private static float MolesOf(JsonElement mixture, int gasId)
    {
        foreach (var gas in mixture.GetProperty("gases").EnumerateArray())
        {
            if (gas.GetProperty("gasId").GetInt32() == gasId)
                return Float(gas.GetProperty("moles"));
        }

        return 0f;
    }

    [Test]
    public async Task Mixture_CreateFillIgniteTick_BurnsTheFuel()
    {
        var run = await RunAsync(
            CreateCombustionProject("create"),
            Request("mixture", "createMixture", "\"volumeM3\":1,\"temperatureK\":300"),
            Request("fill", "fillMixtureFromReaction", $"\"mixture\":{Handle},\"reactionId\":0,\"extent\":10"),
            Request("before", "listMixtures"),
            Request("ignite", "igniteMixture", $"\"mixture\":{Handle},\"temperatureK\":1500,\"volumeM3\":0.01"),
            Request("tick", "tick", "\"seconds\":1"),
            Request("after", "listMixtures"));

        var handle = run.Result("mixture").GetProperty("mixture");
        var before = run.Result("before").GetProperty("mixtures")[0];
        var after = run.Result("after").GetProperty("mixtures")[0];
        Assert.Multiple(() =>
        {
            Assert.That(handle.GetProperty("slot").GetInt32(), Is.Zero);
            Assert.That(handle.GetProperty("generation").GetUInt32(), Is.EqualTo(1u));
            Assert.That(MolesOf(before, 0), Is.EqualTo(20f).Within(1e-3f));
            Assert.That(MolesOf(before, 1), Is.EqualTo(10f).Within(1e-3f));
            Assert.That(MolesOf(before, 3), Is.Zero);
            Assert.That(MolesOf(after, 0), Is.LessThan(1f));
            Assert.That(MolesOf(after, 3), Is.GreaterThan(15f));
            Assert.That(Float(after.GetProperty("temperatureK")), Is.GreaterThan(Float(before.GetProperty("temperatureK"))));
        });
    }

    [Test]
    public async Task Mixture_EditCommands_ChangeTheListedValues()
    {
        var run = await RunAsync(
            CreateCombustionProject("create"),
            Request("mixture", "createMixture", "\"volumeM3\":2"),
            Request("volume", "setMixtureVolume", $"\"mixture\":{Handle},\"volumeM3\":4"),
            Request("temperature", "setMixtureTemperature", $"\"mixture\":{Handle},\"temperatureK\":400"),
            Request("add", "addMixtureGas", $"\"mixture\":{Handle},\"gasId\":2,\"moles\":3,\"temperatureK\":400"),
            Request("set", "setMixtureGas", $"\"mixture\":{Handle},\"gasId\":1,\"moles\":1.5"),
            Request("list", "listMixtures"),
            Request("clear", "clearMixture", $"\"mixture\":{Handle}"),
            Request("cleared", "listMixtures"),
            Request("release", "releaseMixture", $"\"mixture\":{Handle}"),
            Request("released", "listMixtures"));

        var listed = run.Result("list").GetProperty("mixtures")[0];
        var cleared = run.Result("cleared").GetProperty("mixtures")[0];
        Assert.Multiple(() =>
        {
            Assert.That(Float(listed.GetProperty("volumeM3")), Is.EqualTo(4f));
            Assert.That(Float(listed.GetProperty("temperatureK")), Is.EqualTo(400f).Within(0.01f));
            Assert.That(MolesOf(listed, 2), Is.EqualTo(3f).Within(1e-4f));
            Assert.That(MolesOf(listed, 1), Is.EqualTo(1.5f).Within(1e-4f));
            Assert.That(Float(listed.GetProperty("totalMoles")), Is.EqualTo(4.5f).Within(1e-4f));
            Assert.That(Float(listed.GetProperty("pressurePa")), Is.GreaterThan(0f));
            Assert.That(Float(cleared.GetProperty("totalMoles")), Is.Zero);
            Assert.That(Float(cleared.GetProperty("volumeM3")), Is.EqualTo(4f));
            Assert.That(run.Result("released").GetProperty("mixtures").GetArrayLength(), Is.Zero);
        });
    }

    [Test]
    public async Task Mixture_DeadHandleOrBadGas_ReturnsTypedErrors()
    {
        const string dead = "{\"slot\":0,\"generation\":9}";
        var run = await RunAsync(
            CreateCombustionProject("create"),
            Request("mixture", "createMixture", "\"volumeM3\":1"),
            Request("stale", "clearMixture", $"\"mixture\":{dead}"),
            Request("staleAdd", "addMixtureGas", $"\"mixture\":{dead},\"gasId\":0,\"moles\":1,\"temperatureK\":300"),
            Request("release", "releaseMixture", $"\"mixture\":{Handle}"),
            Request("again", "releaseMixture", $"\"mixture\":{Handle}"),
            Request("second", "createMixture", "\"volumeM3\":1"),
            Request("badGas", "setMixtureGas", "\"mixture\":{\"slot\":0,\"generation\":2},\"gasId\":99,\"moles\":1"),
            Request("badReaction", "fillMixtureFromReaction", "\"mixture\":{\"slot\":0,\"generation\":2},\"reactionId\":5,\"extent\":1"),
            Request("noMixture", "clearMixture"));

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("stale"), Is.EqualTo("mixtureNotFound"));
            Assert.That(run.ErrorCode("staleAdd"), Is.EqualTo("mixtureNotFound"));
            Assert.That(run.ErrorCode("again"), Is.EqualTo("mixtureNotFound"));
            Assert.That(run.Result("second").GetProperty("mixture").GetProperty("generation").GetUInt32(), Is.EqualTo(2u));
            Assert.That(run.ErrorCode("badGas"), Is.EqualTo("gasNotFound"));
            Assert.That(run.ErrorCode("badReaction"), Is.EqualTo("reactionNotFound"));
            Assert.That(run.ErrorCode("noMixture"), Is.EqualTo("missingProperty"));
        });
    }

    [Test]
    public async Task RemoveGas_WhileAMixtureIsLive_IsRejected()
    {
        var run = await RunAsync(
            CreateCombustionProject("create"),
            Request("add", "addGas", "\"gas\":{\"name\":\"Extra\",\"molarHeatCapacityAtConstantVolume\":20}"),
            Request("mixture", "createMixture", "\"volumeM3\":1"),
            Request("blocked", "removeGas", "\"gasId\":4"),
            Request("release", "releaseMixture", $"\"mixture\":{Handle}"),
            Request("allowed", "removeGas", "\"gasId\":4"));

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("blocked"), Is.EqualTo("operationRejected"));
            Assert.That(run.Find("allowed").GetProperty("ok").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task ListReactions_CombustionProject_ReportsTheHydrogenFire()
    {
        var run = await RunAsync(CreateCombustionProject("create"), Request("reactions", "listReactions"));

        var reaction = run.Result("reactions").GetProperty("reactions")[0];
        Assert.Multiple(() =>
        {
            Assert.That(run.Result("reactions").GetProperty("reactions").GetArrayLength(), Is.EqualTo(1));
            Assert.That(reaction.GetProperty("kind").GetString(), Is.EqualTo("standard"));
            Assert.That(reaction.GetProperty("requiresIgnition").GetBoolean(), Is.True);
            Assert.That(reaction.GetProperty("inputs").GetArrayLength(), Is.EqualTo(2));
            Assert.That(reaction.GetProperty("outputs")[0].GetProperty("gasId").GetInt32(), Is.EqualTo(3));
            Assert.That(reaction.GetProperty("exponents").GetArrayLength(), Is.EqualTo(2));
            Assert.That(reaction.TryGetProperty("lowTemperatureK", out _), Is.False);
        });
    }

    [Test]
    public async Task Reactions_AddSetRemove_RoundTrip()
    {
        const string linear =
            "\"kind\":\"linear\",\"inputs\":[{\"gasId\":2,\"moles\":1}],\"outputs\":[{\"gasId\":3,\"moles\":1}]," +
            "\"energyJPerMol\":1000,\"requiresIgnition\":false,\"lowTemperatureK\":300,\"highTemperatureK\":600," +
            "\"lowSpeed\":0,\"highSpeed\":1,\"lowStrict\":true,\"highStrict\":false," +
            "\"speedFactors\":[{\"gasId\":0,\"lowBound\":0,\"highBound\":2,\"lowFactor\":0,\"highFactor\":1}]";

        const string standard =
            "\"kind\":\"standard\",\"inputs\":[{\"gasId\":1,\"moles\":1}],\"outputs\":[{\"gasId\":3,\"moles\":1}]," +
            "\"energyJPerMol\":500,\"requiresIgnition\":true,\"arrheniusFactor\":1000,\"activationEnergyJPerMol\":2000," +
            "\"exponents\":[{\"gasId\":1,\"exponent\":1}]";

        var run = await RunAsync(
            CreateCombustionProject("create"),
            Request("addLinear", "addReaction", $"\"reaction\":{{{linear}}}"),
            Request("list", "listReactions"),
            Request("set", "setReaction", $"\"reactionId\":0,\"reaction\":{{{standard}}}"),
            Request("after", "listReactions"),
            Request("remove", "removeReaction", "\"reactionId\":0"),
            Request("removed", "listReactions"),
            Request("missing", "removeReaction", "\"reactionId\":7"),
            Request("noKind", "addReaction", "\"reaction\":{\"inputs\":[{\"gasId\":1,\"moles\":1}]}"),
            Request("badKind", "addReaction", "\"reaction\":{\"kind\":\"quantum\"}"),
            Request("numericKind", "addReaction", "\"reaction\":{\"kind\":\"1\"}"),
            Request("compositeKind", "addReaction", "\"reaction\":{\"kind\":\"linear,standard\"}"),
            Request("nullFactor", "addReaction", "\"reaction\":{\"kind\":\"linear\",\"speedFactors\":[null]}"),
            Request("badGas", "addReaction", $"\"reaction\":{{{standard.Replace("\"gasId\":3", "\"gasId\":42")}}}"));

        // Linear reactions come first, so the added linear reaction is id 0 and the hydrogen fire moves to 1.
        // Rewriting reaction 0 as a standard reaction keeps it first, because the sort is stable.
        var list = run.Result("list").GetProperty("reactions");
        var after = run.Result("after").GetProperty("reactions");
        Assert.Multiple(() =>
        {
            Assert.That(run.Result("addLinear").GetProperty("reactionId").GetInt32(), Is.Zero);
            Assert.That(list.GetArrayLength(), Is.EqualTo(2));
            Assert.That(list[0].GetProperty("kind").GetString(), Is.EqualTo("linear"));
            Assert.That(Float(list[0].GetProperty("highTemperatureK")), Is.EqualTo(600f));
            Assert.That(list[0].GetProperty("lowStrict").GetBoolean(), Is.True);
            Assert.That(list[0].GetProperty("speedFactors")[0].GetProperty("highBound").GetSingle(), Is.EqualTo(2f));
            Assert.That(list[1].GetProperty("kind").GetString(), Is.EqualTo("standard"));
            Assert.That(run.Result("set").GetProperty("reactionId").GetInt32(), Is.Zero);
            Assert.That(after.GetArrayLength(), Is.EqualTo(2));
            Assert.That(after[0].GetProperty("kind").GetString(), Is.EqualTo("standard"));
            Assert.That(Float(after[0].GetProperty("arrheniusFactor")), Is.EqualTo(1000f));
            Assert.That(run.Result("removed").GetProperty("reactions").GetArrayLength(), Is.EqualTo(1));
            Assert.That(run.ErrorCode("missing"), Is.EqualTo("reactionNotFound"));
            Assert.That(run.ErrorCode("noKind"), Is.EqualTo("missingProperty"));
            Assert.That(run.ErrorCode("badKind"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("numericKind"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("compositeKind"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("nullFactor"), Is.EqualTo("invalidRequest"));
            Assert.That(run.ErrorCode("badGas"), Is.EqualTo("operationRejected"));
        });
    }

    [Test]
    public async Task IgniteVoxel_LightsFuelInAChunk()
    {
        var run = await RunAsync(
            CreateCombustionProject("create", 2),
            Request("add", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("h2", "injectGas", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)},\"gasId\":0,\"moles\":20,\"temperatureK\":300"),
            Request("o2", "injectGas", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)},\"gasId\":1,\"moles\":10,\"temperatureK\":300"),
            Request("ignite", "igniteVoxel", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)},\"temperatureK\":1500,\"volumeM3\":0.01"),
            Request("tick", "tick", "\"seconds\":1"),
            Request("sample", "sampleVoxels", $"\"points\":[{C(0, 0, 0)}],\"fields\":[\"moles:0\",\"moles:3\"]"),
            Request("missingVolume", "igniteVoxel", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)},\"temperatureK\":1500"));

        var values = run.Result("sample").GetProperty("samples").GetProperty("values")[0];
        Assert.Multiple(() =>
        {
            Assert.That(run.Find("ignite").GetProperty("ok").GetBoolean(), Is.True);
            Assert.That(Float(values[0]), Is.LessThan(1f));
            Assert.That(Float(values[1]), Is.GreaterThan(1f));
            Assert.That(run.ErrorCode("missingVolume"), Is.EqualTo("missingProperty"));
        });
    }

    [Test]
    public async Task MixtureAndReactionOperations_BeforeCreateProject_AreRejected()
    {
        string[] ops =
        [
            "igniteVoxel", "createMixture", "releaseMixture", "clearMixture", "listMixtures", "setMixtureVolume",
            "setMixtureTemperature", "addMixtureGas", "setMixtureGas", "fillMixtureFromReaction", "igniteMixture",
            "listReactions", "addReaction", "setReaction", "removeReaction"
        ];

        var run = await RunAsync(ops.Select(static op => Request(op, op)).ToArray());
        Assert.Multiple(() =>
        {
            foreach (string op in ops)
                Assert.That(run.ErrorCode(op), Is.EqualTo("simulationNotCreated"), op);
        });
    }
}
