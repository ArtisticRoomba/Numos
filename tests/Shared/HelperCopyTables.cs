namespace Numos.Tests;

/// <summary>
///     <c>Numos.CoreSim.Tests</c> compares the engine copy with these tables, and <c>Numos.Solvers.Tests</c> compares
///     the <c>Numos.Solvers</c> copy. Thus the two copies stay bit-equal, and no test project reads the internals of
///     the other assembly.
/// </summary>
internal static class HelperCopyTables
{
    /// <summary>
    ///     The run rate of the thermal stages, in runs per second.
    /// </summary>
    internal const int ThermalRunsPerSecond = 10;

    /// <summary>
    ///     The scheduler's default target number of grains per worker.
    /// </summary>
    internal const int GrainsPerWorker = 4;
    /// <summary>
    ///     <c>GapTime(ticks, tickRate)</c> as the bits of the float result.
    /// </summary>
    internal static readonly (long Ticks, int TickRate, int Bits)[] GapTimes =
    [
        (0, 960, 0x00000000),
        (1, 20, 0x3D4CCCCD),
        (1, 960, 0x3A888889),
        (2, 60, 0x3D088889),
        (3, 7, 0x3EDB6DB7),
        (5, 333, 0x3C76018A),
        (7, 1000, 0x3BE56042),
        (13, 1920, 0x3BDDDDDE),
        (16, 960, 0x3C888889),
        (20, 120, 0x3E2AAAAB),
        (48, 960, 0x3D4CCCCD),
        (96, 960, 0x3DCCCCCD),
        (97, 960, 0x3DCEEEEF),
        (959, 960, 0x3F7FBBBC),
        (961, 960, 0x3F802222),
        (1920, 60, 0x42000000),
        (4801, 333, 0x4166ADBE),
        (100_000, 7, 0x465F36DB),
        (123_456_789, 1920, 0x477B2C6A),
        (123_456_789, 1000, 0x47F12065)
    ];

    /// <summary>
    ///     <c>IntervalFor(ThermalRunsPerSecond, tickRate)</c> for each tick rate.
    /// </summary>
    internal static readonly (int TickRate, int Interval)[] ThermalIntervals =
    [
        (20, 2),
        (100, 10),
        (960, 96),
        (1920, 192),
        (7, 1),
        (333, 33)
    ];

    /// <summary>
    ///     <c>DivideRoundUp(count, size)</c>.
    /// </summary>
    internal static readonly (int Count, int Size, int Expected)[] DivideRoundUps =
    [
        (0, 1, 0),
        (0, 70, 0),
        (1, 1, 1),
        (1, 70, 1),
        (69, 70, 1),
        (70, 70, 1),
        (71, 70, 2),
        (300, 7, 43),
        (299, 1, 299),
        (256, 64, 4),
        (257, 64, 5),
        (1_000_000, 3, 333_334),
        (1_000_000, 4_096, 245),
        (123_456_789, 65_537, 1_884),
        (123_456_789, 1, 123_456_789),
        (int.MaxValue, 1, int.MaxValue),
        (int.MaxValue, 2, 1_073_741_824),
        (int.MaxValue, int.MaxValue, 1)
    ];
}