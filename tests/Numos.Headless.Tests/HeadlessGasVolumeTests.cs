using System.Globalization;
using System.Text.Json;
using static Numos.Headless.Tests.HeadlessTestSupport;

namespace Numos.Headless.Tests;

[TestFixture]
public sealed class HeadlessGasVolumeTests
{
    // CreateProject sets VoxelVolume to R, so the pressure of a full voxel is n * T.
    private const float VoxelVolume = 8.31446262f;

    private static string Voxel(int x)
    {
        return $"\"position\":{Coordinate0},\"voxel\":{C(x, 0, 0)}";
    }

    [Test]
    public async Task GasVolumeCommands_ReturnTheVolumeAndShowInSamplesAndObservations()
    {
        var run = await RunAsync(
            CreateProject("create", 3, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("set", "setGasVolume", $"{Voxel(0)},\"gasVolumeM3\":4,\"mode\":\"compress\""),
            Request("change", "changeGasVolume", $"{Voxel(1)},\"gasVolumeChangeM3\":-1,\"mode\":\"displace\""),
            Request("floor", "changeGasVolume", $"{Voxel(2)},\"gasVolumeChangeM3\":-100,\"mode\":\"delete\""),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)},{C(2, 0, 0)}],\"fields\":[\"gasVolume\"]"),
            Request("observe", "observe", $"{Voxel(0)}"),
            Request("reset", "resetGasVolume", $"{Voxel(0)},\"mode\":\"compress\""),
            Request("after", "sampleVoxels", $"\"points\":[{C(0, 0, 0)}],\"fields\":[\"gasVolume\"]"));

        var change = run.Result("change");
        var floor = run.Result("floor");
        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            Assert.That(run.Result("set").GetProperty("gasVolumeM3").GetSingle(), Is.EqualTo(4f));
            Assert.That(change.GetProperty("gasVolumeChangeM3").GetSingle(), Is.EqualTo(-1f));
            Assert.That(change.GetProperty("gasVolumeM3").GetSingle(), Is.EqualTo(VoxelVolume - 1f).Within(1e-5f));
            // The default floor keeps 0.1 of the voxel, so the applied change is smaller than the request.
            Assert.That(floor.GetProperty("gasVolumeM3").GetSingle(), Is.EqualTo(0.1f * VoxelVolume).Within(1e-5f));
            Assert.That(floor.GetProperty("gasVolumeChangeM3").GetSingle(), Is.EqualTo(-0.9f * VoxelVolume).Within(1e-5f));
            Assert.That(values[0][0].GetSingle(), Is.EqualTo(4f));
            Assert.That(values[1][0].GetSingle(), Is.EqualTo(VoxelVolume - 1f).Within(1e-5f));
            Assert.That(values[2][0].GetSingle(), Is.EqualTo(0.1f * VoxelVolume).Within(1e-5f));
            Assert.That(VoxelReport(run, "observe").GetProperty("gasVolumeM3").GetSingle(), Is.EqualTo(4f));
            Assert.That(run.Result("reset").GetProperty("gasVolumeM3").GetSingle(), Is.EqualTo(VoxelVolume));
            Assert.That(
                run.Result("after").GetProperty("samples").GetProperty("values")[0][0].GetSingle(),
                Is.EqualTo(VoxelVolume));
        });
    }

    [Test]
    public async Task GasVolumeField_IsZeroInASolidVoxel()
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("wall", "setVoxelClassification", $"{Voxel(1)},\"classification\":-2"),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)}],\"fields\":[\"gasVolume\"]"));

        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(values[0][0].GetSingle(), Is.EqualTo(VoxelVolume));
            Assert.That(values[1][0].GetSingle(), Is.Zero);
        });
    }

    [TestCase("setGasVolume", "\"gasVolumeM3\":1,\"mode\":\"squeeze\"", "invalidValue")]
    [TestCase("setGasVolume", "\"gasVolumeM3\":1,\"mode\":\"Compress\"", "invalidValue")]
    [TestCase("changeGasVolume", "\"gasVolumeChangeM3\":-1,\"mode\":\"\"", "invalidValue")]
    [TestCase("resetGasVolume", "\"mode\":\"push\"", "invalidValue")]
    [TestCase("setGasVolume", "\"gasVolumeM3\":1", "missingProperty")]
    [TestCase("changeGasVolume", "\"gasVolumeChangeM3\":-1", "missingProperty")]
    [TestCase("resetGasVolume", null, "missingProperty")]
    [TestCase("setGasVolume", "\"mode\":\"compress\"", "missingProperty")]
    [TestCase("changeGasVolume", "\"mode\":\"compress\"", "missingProperty")]
    public async Task GasVolumeCommands_RejectABadOrMissingArgument(string op, string? value, string code)
    {
        string payload = value == null ? Voxel(0) : $"{Voxel(0)},{value}";
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("set", op, payload));

        Assert.That(run.ErrorCode("set"), Is.EqualTo(code));
    }

    [TestCase(-2)]
    [TestCase(-1)]
    public async Task GasVolumeCommands_OnANonAirVoxelFail(int classification)
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("solid", "setVoxelClassification", $"{Voxel(0)},\"classification\":{classification}"),
            Request("set", "setGasVolume", $"{Voxel(0)},\"gasVolumeM3\":1,\"mode\":\"delete\""));

        Assert.That(run.ErrorCode("set"), Is.EqualTo("voxelNotAir"));
    }

    [TestCase(0.5f)]
    [TestCase(1.5f)]
    public async Task EditRegion_GivesAnOccupiedVoxelTheRequestedPressure(float scale)
    {
        float gasVolume = scale * VoxelVolume;
        var run = await RunAsync(
            CreateProject("create", 3, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request(
                "occupy",
                "setGasVolume",
                $"{Voxel(1)},\"gasVolumeM3\":{gasVolume.ToString("R", CultureInfo.InvariantCulture)},\"mode\":\"delete\""),
            Request(
                "fill",
                "editRegion",
                $"\"min\":{C(0, 0, 0)},\"max\":{C(2, 0, 0)},\"clearGas\":true,\"temperatureK\":300," +
                "\"gas\":[{\"gasId\":0,\"partialPressurePa\":3000}]"),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)},{C(2, 0, 0)}]," +
                "\"fields\":[\"pressure\",\"temperature\",\"totalMoles\",\"density\"]"));

        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            Assert.That(
                run.Result("fill").GetProperty("region").GetProperty("molesPerVoxel")[0].GetSingle(),
                Is.EqualTo(10f).Within(1e-4f));

            for (int point = 0; point < 3; point++)
            {
                Assert.That(values[point][0].GetSingle(), Is.EqualTo(3000f).Within(0.01f), $"pressure at {point}");
                Assert.That(values[point][1].GetSingle(), Is.EqualTo(300f).Within(1e-3f), $"temperature at {point}");
            }

            Assert.That(values[1][2].GetSingle(), Is.EqualTo(10f * scale).Within(1e-4f));
            // The same pressure and temperature give the same density in every voxel.
            Assert.That(values[1][3].GetSingle(), Is.EqualTo(values[0][3].GetSingle()).Within(1e-6f));
        });
    }

    [Test]
    public async Task PistonExample_FollowsTheIsentropeAndReturns()
    {
        var run = await RunExampleAsync("piston.jsonl");
        float[][] start = Sample(run, "start");
        float[][] squeezed = Sample(run, "squeezed");
        float[][] released = Sample(run, "released");

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            // Fields: gasVolume, pressure, temperature, totalMoles. 300 * 2^0.4 and 2^1.4 for air with gamma 1.4.
            Assert.That(squeezed[0][0], Is.EqualTo(0.5f));
            Assert.That(squeezed[0][2], Is.EqualTo(395.85f).Within(0.05f));
            Assert.That(squeezed[0][1] / start[0][1], Is.EqualTo(2.639f).Within(0.001f));
            Assert.That(squeezed[0][3], Is.EqualTo(start[0][3]));
            Assert.That(released[0][2], Is.EqualTo(start[0][2]).Within(1e-3f));
            Assert.That(released[0][1], Is.EqualTo(start[0][1]).Within(0.5f));
        });
    }

    [Test]
    public async Task PulseExample_SendsAWaveAwayFromTheSqueezedVoxel()
    {
        var run = await RunExampleAsync("pulse.jsonl");
        float[][] squeezed = Sample(run, "squeezed");
        float[][] held = Sample(run, "held");

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            // The points are x = 8, 12, ..., 40. Only the squeezed voxel starts above ambient.
            Assert.That(squeezed[0][0], Is.GreaterThan(2f * squeezed[1][0]));
            Assert.That(squeezed.Skip(1).Select(static row => row[0]), Is.All.EqualTo(squeezed[1][0]));
            Assert.That(held[1][0], Is.GreaterThan(squeezed[1][0] + 1000f));
            Assert.That(held[0][0], Is.LessThan(held[1][0]));
        });
    }

    // The tank is placed before the air fill, so the row starts uniform at 300 K and 101325 Pa. Each move puts the gas
    // that no longer fits in the entered voxel into the left voxel at the same pressure and temperature, so nothing
    // starts a wave. The run measured exactly 300 K everywhere and a pressure within 0.02 Pa of 101325 Pa. The bounds
    // leave room for float rounding only, and a move that heated or compressed the gas would break them.
    [Test]
    public async Task MovingTankExample_KeepsTheMolesTemperatureAndPressure()
    {
        var run = await RunExampleAsync("moving-tank.jsonl");
        float[][] start = Sample(run, "start");
        double moles = start.Sum(static row => (double)row[1]);
        string[] samples = ["sample-3", .. Enumerable.Range(4, 5).SelectMany(static x => new[] { $"moved-{x}", $"sample-{x}" })];

        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            foreach (string id in samples)
            {
                float[][] values = Sample(run, id);
                // Fields: gasVolume, totalMoles, temperature, pressure.
                Assert.That(values.Sum(static row => (double)row[1]), Is.EqualTo(moles).Within(moles * 1e-6), id);
                Assert.That(values.Select(static row => row[2]), Is.All.EqualTo(300f).Within(1e-3f), id);
                Assert.That(values.Select(static row => row[3]), Is.All.EqualTo(101325f).Within(0.1f), id);
            }

            // The tank ends in x = 8, and the voxels it left have their full volume.
            float[][] end = Sample(run, "sample-8");
            Assert.That(end[8][0], Is.EqualTo(0.4f).Within(1e-6f));
            Assert.That(end.Where(static (_, x) => x != 8).Select(static row => row[0]), Is.All.EqualTo(1f));
            Assert.That(run.Result("move-4").GetProperty("volumeM3").GetSingle(), Is.EqualTo(0.6f));
        });
    }

    [Test]
    public async Task MoveOccupiedVolume_ReturnsTheVolumeThatMovedAfterTheClamps()
    {
        var run = await RunAsync(
            CreateProject("create", 3, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("place", "changeGasVolume", $"{Voxel(0)},\"gasVolumeChangeM3\":-2,\"mode\":\"displace\""),
            Request("move", "moveOccupiedVolume", $"{Move(0, 1)},\"volumeM3\":5"),
            Request("back", "moveOccupiedVolume", $"{Move(1, 0)},\"volumeM3\":0.5"),
            Request(
                "sample",
                "sampleVoxels",
                $"\"points\":[{C(0, 0, 0)},{C(1, 0, 0)},{C(2, 0, 0)}],\"fields\":[\"gasVolume\"]"));

        var values = run.Result("sample").GetProperty("samples").GetProperty("values");
        Assert.Multiple(() =>
        {
            Assert.That(run.ExitCode, Is.Zero, run.StandardError);
            // The first voxel holds only 2 m³ of host occupied volume, so the move of 5 m³ moves 2.
            Assert.That(run.Result("move").GetProperty("volumeM3").GetSingle(), Is.EqualTo(2f));
            Assert.That(run.Result("back").GetProperty("volumeM3").GetSingle(), Is.EqualTo(0.5f));
            Assert.That(values[0][0].GetSingle(), Is.EqualTo(VoxelVolume - 0.5f).Within(1e-5f));
            Assert.That(values[1][0].GetSingle(), Is.EqualTo(VoxelVolume - 1.5f).Within(1e-5f));
            Assert.That(values[2][0].GetSingle(), Is.EqualTo(VoxelVolume));
        });
    }

    [TestCase("\"to\":{\"position\":{\"x\":0,\"y\":0,\"z\":0},\"voxel\":{\"x\":1,\"y\":0,\"z\":0}},\"volumeM3\":1", "missingProperty")]
    [TestCase(
        "\"from\":{\"position\":{\"x\":0,\"y\":0,\"z\":0}},\"to\":{\"position\":{\"x\":0,\"y\":0,\"z\":0},\"voxel\":{\"x\":1,\"y\":0,\"z\":0}},\"volumeM3\":1",
        "missingProperty")]
    [TestCase(
        "\"from\":{\"position\":{\"x\":0,\"y\":0,\"z\":0},\"voxel\":{\"x\":0,\"y\":0,\"z\":0}},\"to\":{\"position\":{\"x\":0,\"y\":0,\"z\":0},\"voxel\":{\"x\":1,\"y\":0,\"z\":0}}",
        "missingProperty")]
    [TestCase(
        "\"from\":{\"position\":{\"x\":0,\"y\":0,\"z\":0},\"voxel\":{\"x\":0,\"y\":0,\"z\":0}},\"to\":{\"position\":{\"x\":0,\"y\":0,\"z\":0},\"voxel\":{\"x\":1,\"y\":0,\"z\":0}},\"volumeM3\":1",
        "voxelNotAir")]
    public async Task MoveOccupiedVolume_RejectsAMissingArgumentOrANonAirVoxel(string payload, string code)
    {
        var run = await RunAsync(
            CreateProject("create", 2, 1, 1),
            Request("chunk", "addChunk", $"\"position\":{Coordinate0},\"classification\":1"),
            Request("solid", "setVoxelClassification", $"{Voxel(1)},\"classification\":-2"),
            Request("move", "moveOccupiedVolume", payload));

        Assert.That(run.ErrorCode("move"), Is.EqualTo(code));
    }

    private static string Move(int from, int to)
    {
        return $"\"from\":{{\"position\":{Coordinate0},\"voxel\":{C(from, 0, 0)}}}," +
               $"\"to\":{{\"position\":{Coordinate0},\"voxel\":{C(to, 0, 0)}}}";
    }

    private static async Task<RunResult> RunExampleAsync(string name)
    {
        string script = Path.Combine(FindRepositoryRoot(), "examples", "headless", name);
        return await RunWithArgsAsync(["--quiet", "--script", script]);
    }

    private static float[][] Sample(RunResult run, string id)
    {
        return run.Result(id)
            .GetProperty("samples")
            .GetProperty("values")
            .EnumerateArray()
            .Select(static row => row.EnumerateArray().Select(static value => value.GetSingle()).ToArray())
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