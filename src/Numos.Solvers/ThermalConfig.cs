using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Solvers;

/// <summary>
///     Settings of the thermal stages: <c>thermodynamics</c>, <c>thermal-boundary</c>, and
///     <c>explicit-thermal-transport</c>.
/// </summary>
/// <remarks>
///     <para>
///         Register this object in <see cref="AtmosConfig.SolverConfigurations" />. When no entry is registered the
///         stages run with <see cref="Default" />. Every property is normalized when the configuration is captured,
///         so the snapshot the stages read never holds an out-of-range value. The property documentation says what
///         each one normalizes to.
///     </para>
///     <para>
///         The <see cref="NumosSerializeAttribute" /> properties are the configuration's state. Numos generates its
///         equality, state hash, and wire format from them, so a <c>.numos</c> replay file carries it.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     config.SolverConfigurations.Add(new ThermalConfig { ThermalConductance = 0.1f });
///     simulation.SetAtmosConfig(config);
///     </code>
/// </example>
public sealed partial class ThermalConfig : IAtmosSolverConfiguration
{
    /// <summary>
    ///     Identifies the configuration consumed by the thermal stages.
    /// </summary>
    public const string ConfigurationKey = "numos/thermal";

    /// <summary>
    ///     Creates a configuration with every setting at its default.
    /// </summary>
    public ThermalConfig()
    {
    }

    /// <summary>
    ///     Copies another configuration, so an object initializer can override a few settings of an applied one.
    /// </summary>
    /// <param name="source">The configuration to copy.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    /// <example>
    ///     <code>
    ///     var noConduction = new ThermalConfig(current) { ThermalConductance = 0f };
    ///     </code>
    /// </example>
    public ThermalConfig(ThermalConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ThermalConductance = source.ThermalConductance;
        CondensationRateFactor = source.CondensationRateFactor;
    }

    /// <summary>
    ///     Gets the configuration the stages run with when none is registered.
    /// </summary>
    public static ThermalConfig Default { get; } = new();

    /// <summary>
    ///     The effective thermal conductance between adjacent voxels, in joules per kelvin (J/K) for each tenth of a
    ///     second.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A tenth of a second is the default thermal interval. A stage that runs at a different interval scales
    ///         the conductance by its time step. Then the heat that moves in each second agrees with the default
    ///         interval to first order. After the scaling, the heat-capacity cap sets the limit for each edge.
    ///     </para>
    ///     <para>
    ///         The simulation moves equal and opposite quantities of energy, so it conserves sensible energy. A limit
    ///         on each movement makes each updated gas-bearing temperature a convex combination of the temperatures in
    ///         the solve. This prevents negative temperatures and new temperature extrema. A non-finite value, or a
    ///         value of zero or less, normalizes to 0, which disables thermal diffusion. The default is 0.05 J/K.
    ///     </para>
    /// </remarks>
    [NumosSerialize]
    [Quantity("heatCapacity")]
    [Description("Per-face energy conductance between adjacent voxels per tenth of a second.")]
    [Range(0, double.MaxValue)]
    public JoulePerKelvin ThermalConductance { get; init; } = 0.05f;

    /// <summary>
    ///     The dimensionless fraction of the heat-coupled equilibrium quantity of condensation that the
    ///     <c>thermodynamics</c> stage applies in each tenth of a second.
    /// </summary>
    /// <remarks>
    ///     A tenth of a second is the default interval of the <c>thermodynamics</c> stage. A run that includes
    ///     <c>s</c> default intervals condenses the fraction <c>1 - (1 - f)^s</c>, so the decay in each second is the
    ///     same at all intervals. Values are clamped to [0, 1]. A non-finite value normalizes to 0, which disables
    ///     condensation. The default is 0.5.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Fraction of the equilibrium condensation amount applied per tenth of a second.")]
    [Range(0, 1)]
    public Scalar CondensationRateFactor { get; init; } = 0.5f;

    /// <inheritdoc />
    public string Key => ConfigurationKey;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="gasRegistry" /> is <see langword="null" />.</exception>
    public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry)
    {
        ArgumentNullException.ThrowIfNull(gasRegistry);
        var normalized = new ThermalConfig
        {
            ThermalConductance = FloatMath.IsFinitePositive(ThermalConductance) ? ThermalConductance : 0f,
            CondensationRateFactor = FloatMath.ClampUnitInterval(CondensationRateFactor)
        };

        return SemanticallyEquals(normalized) ? this : normalized;
    }

    internal static ThermalConfig Get(AtmosConfigSnapshot config)
    {
        return config.TryGetSolverConfiguration(ConfigurationKey, out ThermalConfig? thermal) ? thermal : Default;
    }
}
