using Numos.CoreSim.State;

namespace Numos.CoreSim.Replay;

/// <summary>
///     A <see cref="BinaryReader" /> on replay payloads. It also holds the host registries that the payload readers
///     need.
/// </summary>
/// <remarks>
///     The generator writes each operation reader with a fixed <c>(BinaryReader, int maxStringBytes)</c> shape. Thus,
///     the reader holds the solver configuration and gas component registries, and the generated calls do not give
///     them as arguments. You can also use a plain <see cref="BinaryReader" />, which decodes only the types that
///     generated module initializers registered.
/// </remarks>
internal sealed class ReplayReader(
    Stream input,
    SolverConfigurationTypes solverConfigurations,
    GasComponentTypes gasComponents)
    : BinaryReader(input, AtmosReplayCodec.Utf8, true)
{
    /// <summary>
    ///     Gets the registry that maps saved solver configuration keys to their types.
    /// </summary>
    public SolverConfigurationTypes SolverConfigurations { get; } = solverConfigurations;

    /// <summary>
    ///     Gets the registry that maps saved gas component keys to their types.
    /// </summary>
    public GasComponentTypes GasComponents { get; } = gasComponents;
}