using System.Text.Json;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessDisplacementTests
{
    private static string Voxel(int x)
    {
        return $"\"position\":{Coordinate0},\"voxel\":{C(x, 0, 0)}";
    }

    private static string FilledChunk(int width)
    {
        return Request(
            "fill",
            "editRegion",
            $"\"min\":{C(0, 0, 0)},\"max\":{C(width - 1, 0, 0)},\"temperatureK\":300,\"gas\":[{{\"gasId\":0,\"moles\":2}}]");
    }

    // A solid voxel samples as the string "NaN", so the sum skips it.
    private static float TotalMoles(RunResult run, string id)
    {
        return run.Result(id)
            .GetProperty("samples")
            .GetProperty("values")
            .EnumerateArray()
            .Where(static row => row[0].ValueKind == JsonValueKind.Number)
            .Sum(static row => row[0].GetSingle());
    }

    private static string SampleRow(string id, int width)
    {
        string points = string.Join(",", Enumerable.Range(0, width).Select(static x => C(x, 0, 0)));
        return Request(id, "sampleVoxels", $"\"points\":[{points}],\"fields\":[\"totalMoles\"]");
    }

    [TestCase("displace", 6f)]
    [TestCase("delete", 4f)]
    [TestCase(null, 4f)]
    public async Task SetVoxelClassification_AppliesTheDisplacement(string? mode, float expected)
    {
        string displacement = mode == null ? string.Empty : $",\"displacement\":\"{mode}\"";
        var run = await RunAsync(
            CreateProject("create", 3, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            FilledChunk(3),
            Request("close", "setVoxelClassification", $"{Voxel(1)},\"classification\":-2{displacement}"),
            SampleRow("sample", 3));

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            Assert.That(TotalMoles(run, "sample"), Is.EqualTo(expected).Within(1e-4f));
        });
    }

    [Test]
    public async Task EditRegion_DisplacesTheBoxIntoItsNeighbours()
    {
        var run = await RunAsync(
            CreateProject("create", 4, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            FilledChunk(4),
            Request(
                "close",
                "editRegion",
                $"\"min\":{C(1, 0, 0)},\"max\":{C(2, 0, 0)},\"classification\":-2,\"displacement\":\"displace\""),
            SampleRow("sample", 4));

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            Assert.That(TotalMoles(run, "sample"), Is.EqualTo(8f).Within(1e-4f));
        });
    }

    [TestCase("fillChunk", ",\"classification\":-2")]
    [TestCase("sealChunk", "")]
    public async Task ChunkClassification_TakesTheDisplacement(string op, string payload)
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("edit", op, $"\"position\":{Coordinate0}{payload},\"displacement\":\"displace\""),
            Request("bad", op, $"\"position\":{Coordinate0}{payload},\"displacement\":\"push\""));

        Assert.Multiple(() =>
        {
            Assert.That(run.Find("edit").GetProperty("ok").GetBoolean(), Is.True, run.Find("edit").GetRawText());
            Assert.That(run.ErrorCode("bad"), Is.EqualTo("invalidValue"));
        });
    }

    [Test]
    public async Task Displacement_RejectsAnUnknownModeAndDisplaceWithoutAClassification()
    {
        var run = await RunAsync(
            CreateProject("create", 3, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("unknown", "setVoxelClassification", $"{Voxel(1)},\"classification\":-2,\"displacement\":\"Displace\""),
            Request(
                "region",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(1, 0, 0)},\"temperatureK\":290,\"displacement\":\"displace\""),
            Request(
                "region-delete",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(1, 0, 0)},\"temperatureK\":290,\"displacement\":\"delete\""));

        Assert.Multiple(() =>
        {
            Assert.That(run.ErrorCode("unknown"), Is.EqualTo("invalidValue"));
            Assert.That(run.ErrorCode("region"), Is.EqualTo("invalidValue"));
            Assert.That(run.Find("region-delete").GetProperty("ok").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task DoorDisplacementExample_KeepsTheMolesWithDisplaceAndDrainsWithDelete()
    {
        string script = Path.Combine(FindRepositoryRoot(), "examples", "headless", "door-displacement.jsonl");
        var run = await RunWithArgsAsync(["--quiet", "--script", script]);

        float start = TotalMoles(run, "start");
        float displaced = TotalMoles(run, "after-displace");
        float deleted = TotalMoles(run, "after-delete");
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            Assert.That(displaced, Is.EqualTo(start).Within(start * 1e-5f));
            Assert.That(deleted, Is.LessThan(displaced * 0.9f));
        });
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Numos.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Numos.slnx was not found above the test directory.");
    }
}
