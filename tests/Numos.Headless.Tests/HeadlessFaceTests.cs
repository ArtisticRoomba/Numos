using System.Text.Json;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessFaceTests
{
    private static string Voxel(int x)
    {
        return $"\"position\":{Coordinate0},\"voxel\":{C(x, 0, 0)}";
    }

    [Test]
    public async Task SetVoxelFaceData_ShowsInTheVoxelObservation()
    {
        var run = await RunAsync(
            CreateProject("create", 3, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("names", "setVoxelBlockedFaces", $"{Voxel(0)},\"blockedFaces\":[\"NegX\",\"PosY\"]"),
            Request("mask", "setVoxelBlockedFaces", $"{Voxel(2)},\"blockedFaces\":2"),
            Request("porous", "setVoxelPermeability", $"{Voxel(1)},\"permeability\":0.25"),
            Request("observe", "observe", $"\"position\":{Coordinate0},\"voxel\":{C(1, 0, 0)}"),
            Request("observe-first", "observe", $"\"position\":{Coordinate0},\"voxel\":{C(0, 0, 0)}"));

        var voxel = VoxelReport(run, "observe");
        var first = VoxelReport(run, "observe-first");
        float[] factors = voxel.GetProperty("faceFactors").EnumerateArray().Select(static e => e.GetSingle()).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            Assert.That(voxel.GetProperty("permeability").GetSingle(), Is.EqualTo(0.25f));
            Assert.That(voxel.GetProperty("blockedFaces").GetArrayLength(), Is.Zero);
            // Both X neighbours are open air at permeability 1: 2 * 0.25 / 1.25 = 0.4.
            Assert.That(factors, Is.EqualTo(new[] { 0.4f, 0.4f, 0f, 0f, 0f, 0f }).Within(1e-6f));
            Assert.That(
                first.GetProperty("blockedFaces").EnumerateArray().Select(static e => e.GetString()),
                Is.EqualTo(new[] { "NegX", "PosY" }));
        });
    }

    [Test]
    public async Task EditRegion_SetsFaceDataAndReportsSkippedSolids()
    {
        var run = await RunAsync(
            CreateProject("create", 4, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("wall", "setVoxelClassification", $"{Voxel(1)},\"classification\":-2"),
            Request(
                "region",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(3, 0, 0)},\"blockedFaces\":[\"NegZ\"],\"permeability\":0.5"),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)}],\"fields\":[\"blockedFaces\",\"permeability\"]"));

        var region = run.Result("region").GetProperty("region");
        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(region.GetProperty("solidOrVoidVoxelsSkipped").GetInt64(), Is.EqualTo(1));
            Assert.That(values[0][0].GetSingle(), Is.EqualTo(16f));
            Assert.That(values[0][1].GetSingle(), Is.EqualTo(0.5f));
            Assert.That(values[1][0].GetString(), Is.EqualTo("NaN"));
        });
    }

    [TestCase("setVoxelBlockedFaces", "\"blockedFaces\":64")]
    [TestCase("setVoxelBlockedFaces", "\"blockedFaces\":-1")]
    [TestCase("setVoxelBlockedFaces", "\"blockedFaces\":[\"Up\"]")]
    [TestCase("setVoxelBlockedFaces", "\"blockedFaces\":\"PosX\"")]
    [TestCase("setVoxelPermeability", "\"permeability\":0")]
    [TestCase("setVoxelPermeability", "\"permeability\":1.5")]
    [TestCase("setVoxelPermeability", "\"permeability\":\"NaN\"")]
    public async Task SetVoxelFaceData_RejectsInvalidValues(string op, string value)
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("set", op, $"{Voxel(0)},{value}"));

        Assert.That(run.ErrorCode("set"), Is.EqualTo("invalidValue"));
    }

    [Test]
    public async Task EditRegion_RejectsAnInvalidPermeability()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("region", "editRegion", $"\"min\":{C(0, 0, 0)},\"max\":{C(1, 0, 0)},\"permeability\":-0.5"));

        Assert.That(run.ErrorCode("region"), Is.EqualTo("invalidValue"));
    }

    [TestCase("setVoxelBlockedFaces", "\"blockedFaces\":1", -2)]
    [TestCase("setVoxelPermeability", "\"permeability\":0.5", -1)]
    public async Task SetVoxelFaceData_OnANonAirVoxelFails(string op, string value, int classification)
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("solid", "setVoxelClassification", $"{Voxel(0)},\"classification\":{classification}"),
            Request("set", op, $"{Voxel(0)},{value}"));

        Assert.That(run.ErrorCode("set"), Is.EqualTo("voxelNotAir"));
    }

    [Test]
    public async Task BlockedFacesExample_HoldsTheWallAndSlowsThePorousStrip()
    {
        string script = Path.Combine(FindRepositoryRoot(), "examples", "headless", "blocked-faces.jsonl");
        var run = await RunWithArgsAsync(["--quiet", "--script", script]);

        float[] before = Pressures(run, "before");
        float[] after = Pressures(run, "after");
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            // Points 0 and 2 sit either side of the blocked face, points 3 and 5 either side of the porous strip.
            Assert.That(after[0] - after[2], Is.EqualTo(before[0] - before[2]).Within(1f));
            Assert.That(after[3] - after[5], Is.LessThan(before[3] - before[5]));
            Assert.That(after[3] - after[5], Is.GreaterThan(0f));
        });
    }

    private static float[] Pressures(RunResult run, string id)
    {
        return run.Result(id)
            .GetProperty("samples")
            .GetProperty("values")
            .EnumerateArray()
            .Select(static row => row[0].GetSingle())
            .ToArray();
    }

    private static JsonElement VoxelReport(RunResult run, string id)
    {
        var response = run.Find(id);
        Assert.That(response.GetProperty("ok").GetBoolean(), Is.True, response.GetRawText());
        return response.GetProperty("observation").GetProperty("chunks")[0].GetProperty("voxels")[0];
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Numos.slnx")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new DirectoryNotFoundException("Numos.slnx was not found above the test directory.");
    }
}
