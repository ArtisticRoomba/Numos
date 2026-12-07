using System.Numerics;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Legacy;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests;

/// <summary>
///     Checks that the vector face scan of <see cref="HeatWake" /> makes the same wake decision as the scalar face
///     rule of each transport stage, written out here as a reference.
/// </summary>
[TestFixture]
public sealed class HeatWakeFaceTests
{
    private const int Solid = VoxelClassification.RoomSolid;
    private const int Void = VoxelClassification.RoomVoid;

    private static readonly int[] Rooms = [Solid, Void, VoxelClassification.RoomUnassigned, 1, 7];

    private static readonly float[] Specials =
    [
        0f, -0f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon, -float.Epsilon,
        float.MaxValue, float.MinValue, 1e-30f, -101325f
    ];

    private static readonly float[] Magnitudes = [float.Epsilon * 64f, 1e-20f, 1e-3f, 1f, 1013.25f, 101325f, 3e7f, 1e30f];

    private static readonly Int3[] Dimensions =
    [
        new(8, 8, 8), new(16, 16, 4), new(5, 3, 2), new(9, 2, 3), new(1, 7, 3), new(3, 1, 5), new(2, 2, 9),
        new(1, 1, 1), new(4, 1, 1), new(1, 1, 17), new(17, 1, 1)
    ];

    private static readonly float[] SleepEpsilons = [3.5f, 0f, 100f, 1e-4f];
    private static readonly float[] WakeDeltas = [50f, 0f, 1e-3f];

    /// <summary>
    ///     The scalar face rule of <see cref="AdvectionSolver.HeatWakeTest" />, with
    ///     <see cref="SleepPolicy.RelativePressureDelta(float, float)" /> written out.
    /// </summary>
    private static bool LegacyReference(int room, float pressure, int otherRoom, float otherPressure, float epsilon)
    {
        if (room == Solid || otherRoom == Solid)
            return false;

        bool source = room != Solid && room != Void && pressure > 0f;
        bool otherSource = otherRoom != Solid && otherRoom != Void && otherPressure > 0f;
        return (source || otherSource) &&
               MathF.Abs(pressure - otherPressure) / MathF.Max(pressure, otherPressure) * 100f >= epsilon;
    }

    /// <summary>
    ///     The scalar face rule of <see cref="EulerHeatWakeTest" />, with <see cref="EulerSweep.WakesNeighbor" />
    ///     written out at zero speed.
    /// </summary>
    private static bool EulerReference(int room, float pressure, int otherRoom, float otherPressure, float delta)
    {
        return room != Solid && room != Void && otherRoom != Solid && otherRoom != Void &&
               (MathF.Abs(0f) > 0f || MathF.Abs(pressure - otherPressure) > delta);
    }

    /// <summary>
    ///     Every lane of the vector rule and the scalar rule match the legacy reference. The pressures sit at the
    ///     threshold and a few ulps to each side of it, at many magnitudes, next to zeros, NaN, infinities, and random
    ///     pairs, for every pair of solid, void, and air rooms.
    /// </summary>
    [Test]
    public void LegacyFaceRule_MatchesReference([ValueSource(nameof(SleepEpsilons))] float epsilon)
    {
        var test = new AdvectionSolver.HeatWakeTest(epsilon);
        List<(float, float)> pairs = PressurePairs(p => p * (1f - epsilon / 100f), new Random(1));
        AssertLanesMatch(test, pairs, (r, p, o, q) => LegacyReference(r, p, o, q, epsilon));
    }

    /// <summary>
    ///     Every lane of the vector rule and the scalar rule match the Euler reference, with pressure differences at
    ///     <see cref="EulerFlowConfig.WakePressureDelta" /> and a few ulps to each side of it.
    /// </summary>
    [Test]
    public void EulerFaceRule_MatchesReference([ValueSource(nameof(WakeDeltas))] float delta)
    {
        var test = new EulerHeatWakeTest(delta);
        List<(float, float)> pairs = PressurePairs(p => p - delta, new Random(2));
        AssertLanesMatch(test, pairs, (r, p, o, q) => EulerReference(r, p, o, q, delta));
    }

    /// <summary>
    ///     The scan finds a face exactly when the reference loop over every voxel does. In each field, one pair of
    ///     voxels a flat index of 1, X, or X·Y apart is air and the rest is solid. The pair at the end of a row or a
    ///     slab is no face, and a scan that forgets to mask it wakes the chunk.
    /// </summary>
    [Test]
    public void Scan_OnlyTestsRealFaces([ValueSource(nameof(Dimensions))] Int3 dimensions)
    {
        var legacy = new AdvectionSolver.HeatWakeTest(3.5f);
        var euler = new EulerHeatWakeTest(50f);
        int count = dimensions.X * dimensions.Y * dimensions.Z;
        int[] rooms = new int[count];
        float[] pressures = new float[count];
        foreach (int stride in new[] { 1, dimensions.X, dimensions.X * dimensions.Y })
        {
            for (int voxel = 0; voxel + stride < count; voxel++)
            {
                Array.Fill(rooms, Solid);
                Array.Fill(pressures, 0f);
                rooms[voxel] = 1;
                rooms[voxel + stride] = 1;
                pressures[voxel] = 101325f;
                pressures[voxel + stride] = 50000f;
                AssertScanMatches(legacy, euler, rooms, pressures, dimensions);
            }
        }
    }

    /// <summary>
    ///     The scan matches the reference loop on fields near the wake threshold: air at one pressure with small
    ///     noise, one raised voxel at each position in turn, and random void and solid voxels.
    /// </summary>
    [Test]
    public void Scan_MatchesReferenceOnNearThresholdFields([ValueSource(nameof(Dimensions))] Int3 dimensions)
    {
        var random = new Random(3);
        var legacy = new AdvectionSolver.HeatWakeTest(3.5f);
        var euler = new EulerHeatWakeTest(50f);
        int count = dimensions.X * dimensions.Y * dimensions.Z;
        int[] rooms = new int[count];
        float[] pressures = new float[count];
        for (int raised = 0; raised < count; raised++)
        {
            foreach (float rise in new[] { 0.035f, 0.0349f, 0.0004f, 0.0005f })
            {
                bool walls = (raised & 1) != 0;
                for (int voxel = 0; voxel < count; voxel++)
                {
                    rooms[voxel] = walls ? RandomRoom(random) : 1;
                    pressures[voxel] = rooms[voxel] < 0 ? 0f : 101325f * (1f + 0.0001f * random.NextSingle());
                }

                rooms[raised] = 1;
                pressures[raised] = 101325f * (1f + rise);
                AssertScanMatches(legacy, euler, rooms, pressures, dimensions);
            }
        }
    }

    /// <summary>
    ///     Mostly air, with some solid voxels, a second room, and a few void voxels.
    /// </summary>
    private static int RandomRoom(Random random)
    {
        int roll = random.Next(100);
        return roll < 75 ? 1 : roll < 95 ? Solid : roll < 98 ? 7 : Void;
    }

    /// <summary>
    ///     Pressure pairs for one rule: random pairs, every pair of special values, and for each magnitude the pair at
    ///     the threshold given by <paramref name="atThreshold" /> with the other side moved up to four ulps each way.
    /// </summary>
    private static List<(float, float)> PressurePairs(Func<float, float> atThreshold, Random random)
    {
        var pairs = new List<(float, float)>();
        foreach (float a in Specials)
        foreach (float b in Specials)
            pairs.Add((a, b));

        foreach (float magnitude in Magnitudes)
        foreach (float special in Specials)
        {
            pairs.Add((magnitude, special));
            pairs.Add((special, magnitude));
        }

        foreach (float magnitude in Magnitudes)
        {
            for (int sample = 0; sample < 16; sample++)
            {
                float pressure = magnitude * (1f + random.NextSingle());
                float other = atThreshold(pressure);
                for (int ulps = -4; ulps <= 4; ulps++)
                {
                    float moved = Step(other, ulps);
                    pairs.Add((pressure, moved));
                    pairs.Add((moved, pressure));
                    pairs.Add((Step(pressure, ulps), other));
                }
            }
        }

        for (int sample = 0; sample < 4096; sample++)
        {
            float pressure = 101325f * random.NextSingle() * 2f;
            pairs.Add((pressure, pressure * (0.9f + 0.2f * random.NextSingle())));
        }

        return pairs;
    }

    private static float Step(float value, int ulps)
    {
        for (; ulps > 0; ulps--)
            value = MathF.BitIncrement(value);
        for (; ulps < 0; ulps++)
            value = MathF.BitDecrement(value);
        return value;
    }

    /// <summary>
    ///     Runs every pressure pair with every pair of rooms, packed into vectors with each pair in every lane
    ///     position, and checks each lane and the scalar rule against <paramref name="reference" />.
    /// </summary>
    private static void AssertLanesMatch<TTest>(
        TTest test, List<(float, float)> pairs, Func<int, float, int, float, bool> reference)
        where TTest : struct, IHeatWakeTest
    {
        var faces = new List<(int Room, float Pressure, int OtherRoom, float OtherPressure)>();
        foreach ((float pressure, float otherPressure) in pairs)
        foreach (int room in Rooms)
        foreach (int otherRoom in Rooms)
            faces.Add((room, pressure, otherRoom, otherPressure));

        int width = Vector<int>.Count;
        int[] rooms = new int[width];
        int[] otherRooms = new int[width];
        float[] pressures = new float[width];
        float[] otherPressures = new float[width];
        var mismatches = new List<string>();
        for (int first = 0; first < faces.Count; first++)
        {
            for (int lane = 0; lane < width; lane++)
                (rooms[lane], pressures[lane], otherRooms[lane], otherPressures[lane]) =
                    faces[(first + lane) % faces.Count];

            Vector<int> wakes = test.Wakes(
                new Vector<int>(rooms), new Vector<float>(pressures), new Vector<int>(otherRooms),
                new Vector<float>(otherPressures));
            for (int lane = 0; lane < width; lane++)
            {
                bool expected = reference(rooms[lane], pressures[lane], otherRooms[lane], otherPressures[lane]);
                if (wakes[lane] != (expected ? -1 : 0))
                    mismatches.Add($"lane {lane}: {rooms[lane]} {pressures[lane]:R} {otherRooms[lane]} {otherPressures[lane]:R}");
            }

            (int room, float pressure, int otherRoom, float otherPressure) = faces[first];
            if (test.Wakes(room, pressure, otherRoom, otherPressure) != reference(room, pressure, otherRoom, otherPressure))
                mismatches.Add($"scalar: {room} {pressure:R} {otherRoom} {otherPressure:R}");
        }

        Assert.That(mismatches, Is.Empty);
    }

    private static void AssertScanMatches(
        AdvectionSolver.HeatWakeTest legacy, EulerHeatWakeTest euler, int[] rooms, float[] pressures, Int3 dimensions)
    {
        Assert.That(HeatWake.HasWakingFace(rooms, pressures, dimensions, legacy),
            Is.EqualTo(ReferenceScan(rooms, pressures, dimensions, (r, p, o, q) => LegacyReference(r, p, o, q, 3.5f))),
            "legacy");
        Assert.That(HeatWake.HasWakingFace(rooms, pressures, dimensions, euler),
            Is.EqualTo(ReferenceScan(rooms, pressures, dimensions, (r, p, o, q) => EulerReference(r, p, o, q, 50f))),
            "euler");
    }

    /// <summary>
    ///     The face loop of <see cref="HeatWake" /> as one scalar pass over every voxel and its +X, +Y and +Z
    ///     neighbours.
    /// </summary>
    private static bool ReferenceScan(
        int[] rooms, float[] pressures, Int3 dimensions, Func<int, float, int, float, bool> wakes)
    {
        int row = dimensions.X;
        int slab = dimensions.X * dimensions.Y;
        for (int z = 0; z < dimensions.Z; z++)
        for (int y = 0; y < dimensions.Y; y++)
        for (int x = 0; x < dimensions.X; x++)
        {
            int voxel = x + y * row + z * slab;
            if ((x + 1 < dimensions.X && wakes(rooms[voxel], pressures[voxel], rooms[voxel + 1], pressures[voxel + 1])) ||
                (y + 1 < dimensions.Y &&
                 wakes(rooms[voxel], pressures[voxel], rooms[voxel + row], pressures[voxel + row])) ||
                (z + 1 < dimensions.Z &&
                 wakes(rooms[voxel], pressures[voxel], rooms[voxel + slab], pressures[voxel + slab])))
                return true;
        }

        return false;
    }
}
