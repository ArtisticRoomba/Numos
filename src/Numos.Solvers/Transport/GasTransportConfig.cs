using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Solvers.Transport;

/// <summary>
///     Settings shared by the stages that move gas: <c>euler-flow</c>, <c>advection</c>, <c>boundary-flow</c>,
///     <c>explicit-gas-transport</c>, and <c>vacuum-cleanup</c>.
/// </summary>
/// <remarks>
///     <para>
///         Register this object in <see cref="AtmosConfig.SolverConfigurations" />. When you register no entry, the
///         stages run with <see cref="Default" />. <see cref="CreateSnapshot" /> normalizes each property, so the
///         snapshot that the stages read does not hold an out-of-range value. The documentation of each property
///         gives the value that it normalizes to.
///     </para>
///     <para>
///         The <see cref="NumosSerializeAttribute" /> properties are the configuration's state. Numos generates its
///         equality, state hash, and wire format from them, so a <c>.numos</c> replay file contains this state.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     config.SolverConfigurations.Add(new GasTransportConfig { SleepDelay = 2f, VacuumThreshold = 0f });
///     simulation.SetAtmosConfig(config);
///     </code>
/// </example>
public sealed partial class GasTransportConfig : IAtmosSolverConfiguration
{
    /// <summary>
    ///     Identifies the configuration that the gas transport stages read.
    /// </summary>
    public const string ConfigurationKey = "numos/gas-transport";

    /// <summary>
    ///     Makes a configuration with each setting at its default value.
    /// </summary>
    public GasTransportConfig()
    {
    }

    /// <summary>
    ///     Copies a different configuration, so an object initializer can replace some settings of an applied
    ///     configuration.
    /// </summary>
    /// <param name="source">The configuration to copy.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    /// <example>
    ///     <code>
    ///     var neverSleeps = new GasTransportConfig(current) { SleepDelay = float.PositiveInfinity };
    ///     </code>
    /// </example>
    public GasTransportConfig(GasTransportConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        SleepDelay = source.SleepDelay;
        SleepEpsilon = source.SleepEpsilon;
        BulkFlowCoefficient = source.BulkFlowCoefficient;
        DefaultDiffusionCoefficient = source.DefaultDiffusionCoefficient;
        VacuumThreshold = source.VacuumThreshold;
        DefaultLinkAreaFraction = source.DefaultLinkAreaFraction;
    }

    /// <summary>
    ///     Gets the configuration that the stages use when the host registers no configuration.
    /// </summary>
    public static GasTransportConfig Default { get; } = new();

    /// <summary>
    ///     Time below <see cref="SleepEpsilon" /> before a chunk goes to sleep, in seconds (s).
    /// </summary>
    /// <remarks>
    ///     The stages convert this to ticks with the world's tick rate when each run starts, so the delay in
    ///     simulated time does not change with the rate. With positive infinity, chunks do not go to sleep. NaN and
    ///     negative values normalize to 0. The default is 5 s.
    /// </remarks>
    [NumosSerialize]
    [Quantity("seconds")]
    [Description("Time below the sleep epsilon before a chunk goes to sleep.")]
    [Range(0, double.MaxValue)]
    public Second SleepDelay { get; init; } = 5f;

    /// <summary>
    ///     Largest relative pressure difference that counts as "at rest", as a percentage of the higher neighboring
    ///     pressure.
    /// </summary>
    /// <remarks>
    ///     For example, the default value <c>3.5</c> lets a neighboring pressure difference below 3.5% count as
    ///     "at rest". Non-finite and negative values normalize to 0.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Largest neighboring pressure difference, as a percentage of the higher pressure, still treated as at rest.")]
    [Range(0, double.MaxValue)]
    public Scalar SleepEpsilon { get; init; } = 3.5f;

    /// <summary>
    ///     Dimensionless fraction of a pressure difference that the legacy stages and <c>explicit-gas-transport</c> ask
    ///     for as bulk flow in each run.
    /// </summary>
    /// <remarks>
    ///     <see cref="CreateSnapshot" /> clamps values to [0, 1]. Non-finite values normalize to 0, which disables bulk
    ///     flow. The stages limit the coefficient that they use to 0.5. The default is 0.125.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Fraction of a pressure difference requested as bulk flow per tick.")]
    [Range(0, 1)]
    public Scalar BulkFlowCoefficient { get; init; } = 0.125f;

    /// <summary>
    ///     Reference diffusivity for gas IDs that are not in <see cref="AtmosConfig.GasRegistry" />, in square metres
    ///     per second (m²/s).
    /// </summary>
    /// <remarks>
    ///     The stages scale this value as they scale <see cref="GasTransportProperties.DiffusionCoefficient" />.
    ///     Negative and non-finite values normalize to 0, which disables diffusion for such gases. The default is
    ///     0.02 m²/s.
    /// </remarks>
    [NumosSerialize]
    [Quantity("diffusivity")]
    [Description("Effective diffusivity for gases missing from the registry. Each tick a voxel sends D·n·dt/dx² moles to each neighbor.")]
    [Range(0, double.MaxValue)]
    public SquareMetrePerSecond DefaultDiffusionCoefficient { get; init; } = 0.02f;

    /// <summary>
    ///     Pressure below which <c>vacuum-cleanup</c> can remove the gas of a voxel, in pascals (Pa).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The stage removes the gas of the voxel only when each adjacent air voxel across one of its six faces is
    ///         also below this threshold. A neighbor behind a blocked face does not count, and a face that is not fully
    ///         open counts as an open face. Non-finite and negative values normalize to 0, which disables the cleanup.
    ///         The default is 1 Pa.
    ///     </para>
    ///     <para>
    ///         The stage does not look again at a sleeping chunk that it covered until the chunk wakes or its sleep
    ///         stamp increases. As a result, a new threshold, a grid restore that puts back earlier stamps, and the
    ///         removal of a neighbour chunk have no effect on such a chunk. Awake chunks use the new threshold on the
    ///         next run, and so does each chunk that the stage did not cover before.
    ///     </para>
    /// </remarks>
    [NumosSerialize]
    [Quantity("pressure")]
    [Description("Below this pressure a voxel's gas is removed, provided every adjacent air voxel that no blocked face separates is also below it. A sleeping chunk the stage already covered is not checked again until it wakes.")]
    [Range(0, double.MaxValue)]
    public Pascal VacuumThreshold { get; init; } = 1f;

    /// <summary>
    ///     Fraction of a full voxel face assumed open for a portal or dock link that declares no area.
    /// </summary>
    /// <remarks>
    ///     The <c>explicit-gas-transport</c> stage applies it to each such link. <see cref="CreateSnapshot" /> clamps
    ///     values to [0, 1]. Non-finite values normalize to 0, which closes such links to gas transport.
    ///     The default is 1.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Open fraction of a voxel face assumed for portals and docks that declare no area.")]
    [Range(0, 1)]
    public Scalar DefaultLinkAreaFraction { get; init; } = 1f;

    /// <inheritdoc />
    public string Key => ConfigurationKey;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="gasRegistry" /> is <see langword="null" />.</exception>
    public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry)
    {
        ArgumentNullException.ThrowIfNull(gasRegistry);
        var normalized = new GasTransportConfig
        {
            // Positive infinity stays. When the stages convert it to ticks, it saturates at int.MaxValue, so the
            // chunk does not go to sleep.
            SleepDelay = SleepDelay >= 0f ? SleepDelay : 0f,
            SleepEpsilon = FloatMath.GetNonnegativeFinite(SleepEpsilon),
            BulkFlowCoefficient = FloatMath.ClampUnitInterval(BulkFlowCoefficient),
            DefaultDiffusionCoefficient = FloatMath.GetNonnegativeFinite(DefaultDiffusionCoefficient),
            VacuumThreshold = FloatMath.GetNonnegativeFinite(VacuumThreshold),
            DefaultLinkAreaFraction = FloatMath.ClampUnitInterval(DefaultLinkAreaFraction)
        };

        return SemanticallyEquals(normalized) ? this : normalized;
    }

    internal static GasTransportConfig Get(AtmosConfigSnapshot config)
    {
        return config.TryGetSolverConfiguration(ConfigurationKey, out GasTransportConfig? transport) ? transport : Default;
    }
}
