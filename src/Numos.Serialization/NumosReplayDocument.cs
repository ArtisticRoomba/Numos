using Numos.API;
using Numos.CoreSim.State;

namespace Numos.Serialization;

/// <summary>
///     Contains a portable world replay and the file provenance.
/// </summary>
/// <param name="Metadata">Information about the producer and the simulation project.</param>
/// <param name="Replay">The complete world replay payload.</param>
/// <param name="SimulationNames">
///     The display names that a host gave its simulations. The key is the full <see cref="AtmosSimulationId" /> (index
///     and generation). The names do not change the simulation or the state hash. A key can refer to a simulation that
///     the recording makes later, so it is not necessary that the key is in the initial checkpoint.
///     <see langword="null" /> and an empty dictionary are the same: no names.
///     <see cref="NumosWorldReplaySerializer.Deserialize" /> sets this value to <see langword="null" /> when the
///     file has no names section.
/// </param>
public sealed record NumosWorldReplayDocument(
    NumosReplayMetadata Metadata,
    AtmosWorldReplayArchive Replay,
    IReadOnlyDictionary<AtmosSimulationId, string>? SimulationNames = null);

/// <summary>
///     Describes who produced a replay file and when it was exported.
/// </summary>
/// <param name="ProjectName">Human-facing simulation project name.</param>
/// <param name="CreatedUtc">UTC export time.</param>
/// <param name="ProducerName">Application that wrote the file.</param>
/// <param name="ProducerVersion">Producer application version.</param>
/// <param name="CoreSimVersion">Numos CoreSim version used by the producer.</param>
/// <param name="SourceReference">Optional source revision or release reference.</param>
public sealed record NumosReplayMetadata(
    string ProjectName,
    DateTimeOffset CreatedUtc,
    string ProducerName,
    string ProducerVersion,
    string CoreSimVersion,
    string? SourceReference = null);

/// <summary>
///     Limits the allocations when a load reads an untrusted replay or state stream. It also gives the solver
///     configuration and gas component types that a load can decode.
/// </summary>
public sealed class NumosReplayReadOptions
{
    /// <summary>
    ///     Gets or sets the solver configuration types a world replay load can decode, by key.
    /// </summary>
    /// <remarks>
    ///     The default registry knows each solver configuration of an assembly that has
    ///     <see cref="NumosSerializeAttribute" /> members, after code in that assembly runs. The module initializer of
    ///     the assembly registers it. A saved key with no registered type causes a
    ///     <see cref="NotSupportedException" />. When two assemblies use one key, the load throws an
    ///     <see cref="InvalidOperationException" /> until you register one type here.
    /// </remarks>
    public SolverConfigurationTypes SolverConfigurations { get; set; } = new();

    /// <summary>
    ///     Gets or sets the gas component types a world replay load can decode, by key.
    /// </summary>
    /// <remarks>
    ///     The default registry knows each <see cref="GasComponentAttribute" /> struct of an assembly after code in
    ///     that assembly runs. The module initializer of the assembly registers the struct. A saved key with no
    ///     registered type causes a <see cref="NotSupportedException" />. A component saved with a different schema
    ///     fingerprint causes an <see cref="InvalidDataException" />. When two assemblies use one key, the load throws
    ///     an <see cref="InvalidOperationException" /> until you register one type here.
    /// </remarks>
    public GasComponentTypes GasComponents { get; set; } = new();

    /// <summary>
    ///     Gets or sets the maximum total declared section payload in bytes. Defaults to one gibibyte.
    /// </summary>
    public long MaxPayloadBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>
    ///     Gets or sets the maximum number of recorded operations.
    /// </summary>
    public int MaxOperations { get; set; } = 10_000_000;

    /// <summary>
    ///     Gets or sets the maximum UTF-8 byte length of one string.
    /// </summary>
    public int MaxStringBytes { get; set; } = 1024 * 1024;

    /// <summary>
    ///     Gets or sets the maximum metadata section size in bytes.
    /// </summary>
    public int MaxMetadataBytes { get; set; } = 4 * 1024 * 1024;
}