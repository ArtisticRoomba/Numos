using System.Text.Json;
using Numos.Headless.Diagnostics;

namespace Numos.Headless.Protocol;

/// <summary>
///     One compact JSON object emitted for an input request.
/// </summary>
internal sealed class HeadlessResponse
{
    public int ProtocolVersion { get; init; } = HeadlessCommandHost.ProtocolVersion;
    public string? Id { get; init; }
    public string? Op { get; init; }
    public bool Ok { get; init; }
    public SessionState? State { get; init; }
    public CommandResult? Result { get; init; }
    public SimulationStateReport? Observation { get; init; }
    public HeadlessError? Error { get; init; }
}

/// <summary>
///     The project and active simulation after a request.
/// </summary>
internal sealed class SessionState
{
    public required string Project { get; init; }
    public required string? Simulation { get; init; }
    public required int? SimulationId { get; init; }
    public required int SimulationCount { get; init; }
    public required long Tick { get; init; }
    public required long TickRate { get; init; }
    public required double SimulatedTime { get; init; }
    public required int ChunkCount { get; init; }
    public required int GasCount { get; init; }
    public required bool Inspecting { get; init; }
}

/// <summary>
///     The union of operation results. Each operation sets only the members it documents.
/// </summary>
internal sealed class CommandResult
{
    public HelloInfo? Hello { get; init; }
    public int? TicksExecuted { get; init; }
    public int? GasId { get; init; }
    public Coordinate? Position { get; init; }
    public bool? Changed { get; init; }
    public int? SimulationId { get; init; }
    public string? SimulationName { get; init; }
    public SimulationInfo[]? Simulations { get; init; }
    public GasConfigurationReport[]? Gases { get; init; }
    public SimulationConfigurationReport? Config { get; init; }
    public SolverStepReport[]? Solvers { get; init; }
    public LinkSetInfo[]? LinkSets { get; init; }
    public LinkSetHandleInfo? LinkSet { get; init; }
    public string? Moved { get; init; }

    /// <summary>
    ///     The voxel's gas volume in m³ after `changeGasVolume`, `setGasVolume` or `resetGasVolume`.
    /// </summary>
    public float? GasVolumeM3 { get; init; }

    /// <summary>
    ///     The change in m³ that `changeGasVolume` applied, after the floor.
    /// </summary>
    public float? GasVolumeChangeM3 { get; init; }

    /// <summary>
    ///     The volume in m³ that `moveOccupiedVolume` moved, after the clamps.
    /// </summary>
    public float? VolumeM3 { get; init; }
    public TimelineInfo? Timeline { get; init; }
    public BranchInfo[]? Branches { get; init; }
    public BranchInfo? Branch { get; init; }
    public string? Path { get; init; }
    public string? StateHash { get; init; }
    public RegionEditInfo? Region { get; init; }
    public SampleInfo? Samples { get; init; }
    public ExportInfo? Export { get; init; }
    public RenderInfo? Render { get; init; }
    public ProbeInfo? Probes { get; init; }
    public LogInfo? Log { get; init; }
    public DeterminismInfo? Determinism { get; init; }
    public CatalogSolverInfo[]? SolverCatalog { get; init; }
    public string[]? Layouts { get; init; }
    public string? DefaultLayout { get; init; }
    public StateMemberInfo[]? Members { get; init; }
    public StateMemberInfo? Member { get; init; }
    public ComponentInfo[]? Components { get; init; }
    public StateMemberInfo[]? ConfigMembers { get; init; }
    public SolverConfigInfo[]? SolverConfigs { get; init; }
    public ComponentInfo[]? GasComponentTypes { get; init; }
    public MixtureHandleInfo? Mixture { get; init; }
    public MixtureInfo[]? Mixtures { get; init; }
    public int? ReactionId { get; init; }
    public ReactionPayload[]? Reactions { get; init; }
}

internal sealed class MixtureHandleInfo
{
    public required int Slot { get; init; }
    public required uint Generation { get; init; }
}

internal sealed class MixtureInfo
{
    public required MixtureHandleInfo Mixture { get; init; }
    public required float VolumeM3 { get; init; }
    public required float TemperatureK { get; init; }
    public required float PressurePa { get; init; }
    public required float TotalMoles { get; init; }
    public required MixtureGasInfo[] Gases { get; init; }
}

internal sealed class MixtureGasInfo
{
    public required int GasId { get; init; }
    public required float Moles { get; init; }
}

/// <summary>
///     One entry of listSolverCatalog. Zero rates and missing placements are left out.
/// </summary>
internal sealed class CatalogSolverInfo
{
    public required string Name { get; init; }
    public string? Before { get; init; }
    public string? After { get; init; }
    public int? RunsPerSecond { get; init; }
    public int? Interval { get; init; }
    public required bool Added { get; init; }

    /// <summary>
    ///     The solver configuration keys that the stage reads. The response does not include it when the stage reads no
    ///     key.
    /// </summary>
    public string[]? Configurations { get; init; }

    public string? Description { get; init; }
}

/// <summary>
///     One state member of a class solver, a simulation component, a configuration, or a gas component.
/// </summary>
internal sealed class StateMemberInfo
{
    public required string Name { get; init; }
    public required string WireName { get; init; }
    public required string Type { get; init; }
    public string? Unit { get; init; }
    public required bool CanWrite { get; init; }
    public required bool Scalar { get; init; }

    /// <summary>
    ///     The value of a scalar member as a JSON number, boolean, string, or null. Any other member has its summary text,
    ///     such as `3 items`.
    /// </summary>
    public required JsonElement Value { get; init; }

    public string? Description { get; init; }

    /// <summary>
    ///     The lower bound of the member's range, in the member's unit. The response does not include it when the
    ///     member has no lower bound.
    /// </summary>
    public double? Minimum { get; init; }

    /// <summary>
    ///     The upper bound of the member's range, in the member's unit. The response does not include it when the
    ///     member has no upper bound.
    /// </summary>
    public double? Maximum { get; init; }

    /// <summary>
    ///     <see langword="true" /> when the value of <see cref="Minimum" /> is out of range. The response does not
    ///     include it in other cases.
    /// </summary>
    public bool? MinimumExclusive { get; init; }

    /// <summary>
    ///     <see langword="true" /> when the value of <see cref="Maximum" /> is out of range. The response does not
    ///     include it in other cases.
    /// </summary>
    public bool? MaximumExclusive { get; init; }

    /// <summary>
    ///     The element count of a collection member, which tools show read-only. The response does not include it for
    ///     other members.
    /// </summary>
    public int? ItemCount { get; init; }
}

/// <summary>
///     A simulation component of getSimulationComponents, or a gas component type of describeConfig with its
///     default values.
/// </summary>
internal sealed class ComponentInfo
{
    public required string Key { get; init; }
    public required StateMemberInfo[] Members { get; init; }
}

/// <summary>
///     One solver configuration key of describeConfig.
/// </summary>
internal sealed class SolverConfigInfo
{
    public required string Key { get; init; }

    /// <summary>
    ///     <see langword="true" /> if the configuration holds an entry with the key. If it does not,
    ///     <see cref="Members" /> shows the registered default, which the stages use.
    /// </summary>
    public required bool Present { get; init; }

    public required StateMemberInfo[] Members { get; init; }
}

/// <summary>
///     The two runs of a verifyDeterminism request. Hashes are 16 hex digits, as timelineInfo prints them.
/// </summary>
internal sealed class DeterminismInfo
{
    public required bool Deterministic { get; init; }
    public required ulong StartTick { get; init; }
    public required ulong EndTick { get; init; }
    public required string FirstHash { get; init; }
    public required string SecondHash { get; init; }

    /// <summary>
    ///     Where the second run differs, with the first run's value first in each detail. Empty when the hashes match.
    /// </summary>
    public required StateDifferenceInfo[] Differences { get; init; }
}

internal sealed class StateDifferenceInfo
{
    public required string Path { get; init; }
    public required string Detail { get; init; }
}

internal sealed class LogInfo
{
    public required LogEntryInfo[] Entries { get; init; }
    public required long LatestSequence { get; init; }
    public required bool More { get; init; }
}

internal sealed class LogEntryInfo
{
    public required long Sequence { get; init; }
    public required string Timestamp { get; init; }
    public required string Level { get; init; }
    public long? Tick { get; init; }
    public string? Branch { get; init; }
    public required string Source { get; init; }
    public required string Message { get; init; }
}

internal sealed class HelloInfo
{
    public required int Protocol { get; init; }
    public required string Host { get; init; }
    public required string HostVersion { get; init; }
    public required string CoreSimVersion { get; init; }
}

internal sealed class SimulationInfo
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public required bool Active { get; init; }
    public required Coordinate ChunkDimensions { get; init; }
    public required int ChunkCount { get; init; }
}

internal sealed class LinkSetHandleInfo
{
    public required int Index { get; init; }
    public required uint Generation { get; init; }
}

internal sealed class LinkSetInfo
{
    public required LinkSetHandleInfo Handle { get; init; }
    public required string Kind { get; init; }
    public required string State { get; init; }
    public required int LinkCount { get; init; }
    public required string Flags { get; init; }

    /// <summary>
    ///     The open area fraction of the first link, or absent when the set follows the configuration default.
    /// </summary>
    public float? AreaFraction { get; init; }
}

internal sealed class BranchInfo
{
    public required int Id { get; init; }
    public required string Name { get; init; }
    public int? ParentId { get; init; }
    public required ulong ForkTick { get; init; }
    public required ulong HeadTick { get; init; }
    public required bool Selected { get; init; }
}

internal sealed class CheckpointInfo
{
    public required ulong Tick { get; init; }
    public required string Hash { get; init; }
}

internal sealed class TimelineInfo
{
    public required ulong StartTick { get; init; }
    public required ulong HeadTick { get; init; }
    public required ulong PositionTick { get; init; }
    public required double PositionTime { get; init; }
    public required double HeadTime { get; init; }
    public required bool Inspecting { get; init; }
    public bool? Verified { get; init; }
    public required int SelectedBranchId { get; init; }
    public required BranchInfo[] Branches { get; init; }
    public required CheckpointInfo[] Checkpoints { get; init; }
    public required string StateHash { get; init; }
}

internal sealed class RegionEditInfo
{
    public required long VoxelsEdited { get; init; }
    public required long VoxelsSkipped { get; init; }
    public required int ChunksTouched { get; init; }
    public required int ChunksCreated { get; init; }
    public required float[] MolesPerVoxel { get; init; }
    public required long VelocityVoxels { get; init; }
    public required long SolidOrVoidVoxelsSkipped { get; init; }
}

internal sealed class SampleInfo
{
    public required string[] Fields { get; init; }
    public required Coordinate[] Points { get; init; }
    public required float[][] Values { get; init; }
}

internal sealed class ExportInfo
{
    public required string Format { get; init; }
    public required ExportFileInfo[] Files { get; init; }
}

internal sealed class ExportFileInfo
{
    public required string Field { get; init; }
    public required string Unit { get; init; }
    public string? Path { get; init; }
    public required int[] Shape { get; init; }
    public float? Min { get; init; }
    public float? Max { get; init; }
    public float[]? Values { get; init; }
}

internal sealed class RenderInfo
{
    public required string Path { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required float RangeMin { get; init; }
    public required float RangeMax { get; init; }
}

internal sealed class ProbeInfo
{
    public required string Path { get; init; }
    public required int Rows { get; init; }
    public required int Columns { get; init; }
}

internal sealed class HeadlessError
{
    public required string Code { get; init; }
    public required string Message { get; init; }
    public string? ExceptionType { get; init; }
    public int? Line { get; init; }
}

internal sealed class HeadlessRequestException(string code, string message) : Exception(message)
{
    internal string Code { get; } = code;
}
