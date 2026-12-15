using System.Text.Json;
using Numos.Headless.Protocol;

namespace Numos.Headless.Diagnostics;

/// <summary>
///     Controls the scope and detail of one detached simulation observation.
/// </summary>
public sealed class SimulationObservationOptions
{
    public const int DefaultMaxIssueLocations = 32;
    public const int MaximumMaxIssueLocations = 1_024;

    /// <summary>
    ///     Limits the report to one chunk. A position with no registered chunk throws
    ///     <see cref="KeyNotFoundException" /> from <see cref="SimulationStateAnalyzer.Analyze" />.
    /// </summary>
    public Coordinate? Chunk { get; init; }

    /// <summary>
    ///     Specific voxels to include even when <see cref="IncludeVoxels" /> is <see langword="false" />. Each one
    ///     must lie inside <see cref="Chunk" /> when that is set.
    /// </summary>
    public IReadOnlyList<VoxelSelection>? Voxels { get; init; }

    /// <summary>
    ///     Includes detailed voxel reports for every voxel in the selected chunk scope.
    /// </summary>
    public bool IncludeVoxels { get; init; }

    /// <summary>
    ///     When full voxel detail is enabled, omits voxels whose gas amounts are all exactly zero. Negative and
    ///     non-finite amounts still count as gas-bearing so they stay visible. Explicit <see cref="Voxels" />
    ///     selections are always returned.
    /// </summary>
    public bool OnlyGasBearingVoxels { get; init; }

    /// <summary>
    ///     Maximum number of deterministic anomaly locations returned with the aggregate counts. Clamped to
    ///     <c>[0, <see cref="MaximumMaxIssueLocations" />]</c>.
    /// </summary>
    public int MaxIssueLocations { get; init; } = DefaultMaxIssueLocations;
}

/// <summary>
///     Identifies one local voxel in a chunk.
/// </summary>
public sealed class VoxelSelection
{
    /// <summary>
    ///     Creates a selection of one voxel.
    /// </summary>
    /// <param name="chunk">The chunk position, in chunk coordinates.</param>
    /// <param name="voxel">The voxel position, local to the chunk.</param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="chunk" /> or <paramref name="voxel" /> is <see langword="null" />.
    /// </exception>
    public VoxelSelection(Coordinate? chunk, Coordinate? voxel)
    {
        Chunk = chunk ?? throw new ArgumentNullException(nameof(chunk));
        Voxel = voxel ?? throw new ArgumentNullException(nameof(voxel));
    }

    /// <summary>
    ///     Gets the chunk position, in chunk coordinates.
    /// </summary>
    public Coordinate Chunk { get; }

    /// <summary>
    ///     Gets the voxel position, local to the chunk.
    /// </summary>
    public Coordinate Voxel { get; }
}

/// <summary>
///     A coherent detached observation of a simulation state.
/// </summary>
public sealed record SimulationStateReport(
    long Tick,
    float SimulationRate,
    int TickRate,
    double SimulatedTime,
    int SimulationChunkCount,
    SimulationConfigurationReport Config,
    SolverStepReport[] SolverPipeline,
    IReadOnlyDictionary<string, JsonElement> Flow,
    SimulationSummaryReport Global,
    ChunkStateReport[] Chunks,
    AnomalyIssueReport[] IssueLocations,
    bool IssueLocationsTruncated);

/// <summary>
///     The live configuration values of an observation.
/// </summary>
/// <param name="Members">The scalar <c>AtmosConfig</c> members by declared name.</param>
/// <param name="SolverConfig">
///     The scalar members of each solver configuration entry that the configuration holds, by key and then by declared
///     member name. A key without an entry is not in the dictionary, and its stages run with the registered default.
/// </param>
/// <param name="Gases">The gas registry in id order.</param>
public sealed record SimulationConfigurationReport(
    IReadOnlyDictionary<string, JsonElement> Members,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> SolverConfig,
    GasConfigurationReport[] Gases);

/// <summary>
///     One indexed gas definition captured from the configuration registry.
/// </summary>
/// <param name="GasId">The index in the gas registry.</param>
/// <param name="Name">The name from the registry, or <see langword="null" /> for an unnamed gas.</param>
/// <param name="MolarHeatCapacityAtConstantVolume">The molar heat capacity at constant volume, in J/(mol·K).</param>
/// <param name="LiquidId">The registered value for the liquid ID. Custom liquid integrations can use it.</param>
/// <param name="MolarMassKgPerMol">The molar mass in kg/mol.</param>
/// <param name="Components">
///     The scalar members of each gas component that the gas holds, by component key and then by declared member name.
/// </param>
public sealed record GasConfigurationReport(
    int GasId,
    string? Name,
    float MolarHeatCapacityAtConstantVolume,
    int LiquidId,
    float MolarMassKgPerMol,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, JsonElement>> Components);

/// <summary>
///     Wire metadata for one solver stage, in execution order.
/// </summary>
public sealed record SolverStepReport(string Name, bool IsEnabled, string Kind, int Interval);

/// <summary>
///     Aggregate values across the chunks selected for an observation.
/// </summary>
public sealed record SimulationSummaryReport(
    int ChunkCount,
    int VoxelCount,
    int GasCapableVoxelCount,
    int SolidVoxelCount,
    int VoidVoxelCount,
    int GasBearingVoxelCount,
    int ActiveAirCount,
    int ActiveGasChannelCount,
    int AwakeChunkCount,
    int SleepingChunkCount,
    double TotalMoles,
    double SensibleEnergyJ,
    FiniteStatisticsReport PressurePa,
    FiniteStatisticsReport TemperatureK,
    FiniteStatisticsReport SpeedMps,
    GasTotalReport[] Gases,
    AnomalyCountsReport Anomalies);

/// <summary>
///     Detached state and aggregate values for one chunk.
/// </summary>
public sealed record ChunkStateReport(
    Coordinate Position,
    Coordinate Dimensions,
    long Generation,
    long Revision,
    bool IsAwake,
    int ActiveAirCount,
    int ActiveGasCount,
    ChunkSummaryReport Summary,
    VoxelStateReport[] Voxels);

/// <summary>
///     Aggregate values for one chunk.
/// </summary>
public sealed record ChunkSummaryReport(
    int VoxelCount,
    int GasCapableVoxelCount,
    int SolidVoxelCount,
    int VoidVoxelCount,
    int GasBearingVoxelCount,
    double TotalMoles,
    double SensibleEnergyJ,
    FiniteStatisticsReport PressurePa,
    FiniteStatisticsReport TemperatureK,
    FiniteStatisticsReport SpeedMps,
    GasTotalReport[] Gases,
    AnomalyCountsReport Anomalies);

/// <summary>
///     Statistics over the finite samples of a field. <c>SampleCount</c> still counts every sample, and the
///     minimum, maximum, and mean are <see langword="null" /> when no sample is finite.
/// </summary>
public sealed record FiniteStatisticsReport(
    int SampleCount,
    int FiniteCount,
    int NonFiniteCount,
    double? Minimum,
    double? Maximum,
    double? Mean);

/// <summary>
///     Total amount for one gas, ordered by gas ID.
/// </summary>
public sealed record GasTotalReport(int GasId, string? Name, double Moles);

/// <summary>
///     Raw amount for one gas in one detailed voxel.
/// </summary>
public sealed record VoxelGasReport(int GasId, string? Name, float Moles);

/// <summary>
///     Three float components, used for the per-voxel velocity vector.
/// </summary>
public sealed record FloatVector(float X, float Y, float Z);

/// <summary>
///     Detailed raw and derived values for one voxel.
/// </summary>
/// <param name="LocalIndex">The zero-based flat index in the chunk.</param>
/// <param name="Position">The coordinates in the chunk.</param>
/// <param name="RoomId">The stored room classification ID.</param>
/// <param name="BlockedFaces">The faces that the voxel's own mask blocks.</param>
/// <param name="Permeability">The stored dimensionless permeability of the voxel.</param>
/// <param name="GasVolumeM3">
///     The volume that the gas fills, in m³: 0 in a solid voxel and the voxel volume in a void voxel.
/// </param>
/// <param name="FaceFactors">
///     The face factor to each neighbor in the order -X, +X, -Y, +Y, -Z, +Z. Each factor includes the two voxels of
///     the face.
/// </param>
/// <param name="IsGasCapable"><see langword="true" /> if the voxel is air.</param>
/// <param name="IsGasBearing">
///     <see langword="true" /> if the quantity of at least one gas is nonzero. Negative and nonfinite quantities
///     also count.
/// </param>
/// <param name="PressurePa">The stored total pressure, in pascals.</param>
/// <param name="TemperatureK">The stored temperature, in kelvins.</param>
/// <param name="VelocityMps">The bulk velocity in m/s, from the voxel's momentum and gas mass.</param>
/// <param name="SpeedMps">The magnitude of <paramref name="VelocityMps" />, in m/s.</param>
/// <param name="TotalMoles">The sum of the stored moles of all gases in the voxel.</param>
/// <param name="SensibleEnergyJ">
///     The sensible energy in joules. The calculation uses the fallback temperature if the stored temperature is
///     nonpositive or nonfinite.
/// </param>
/// <param name="Gases">
///     The gas quantities in gas ID order. The report includes each channel with zero moles in this voxel.
/// </param>
public sealed record VoxelStateReport(
    int LocalIndex,
    Coordinate Position,
    int RoomId,
    string[] BlockedFaces,
    float Permeability,
    float GasVolumeM3,
    float[] FaceFactors,
    bool IsGasCapable,
    bool IsGasBearing,
    float PressurePa,
    float TemperatureK,
    FloatVector VelocityMps,
    float SpeedMps,
    double TotalMoles,
    double SensibleEnergyJ,
    VoxelGasReport[] Gases);

/// <summary>
///     Counts of physical-value anomalies found while scanning an observation.
/// </summary>
public sealed record AnomalyCountsReport(
    int NonFinitePressureCount,
    int NegativePressureCount,
    int NonFiniteTemperatureCount,
    int NegativeTemperatureCount,
    int NonFiniteMolesCount,
    int NegativeMolesCount,
    int NonFiniteVelocityCount)
{
    public int TotalCount =>
        NonFinitePressureCount +
        NegativePressureCount +
        NonFiniteTemperatureCount +
        NegativeTemperatureCount +
        NonFiniteMolesCount +
        NegativeMolesCount +
        NonFiniteVelocityCount;
}

/// <summary>
///     One bounded, deterministic location for an aggregate anomaly.
/// </summary>
public sealed record AnomalyIssueReport(
    string Kind,
    Coordinate Chunk,
    Coordinate Voxel,
    int LocalIndex,
    int? GasId,
    float Value);