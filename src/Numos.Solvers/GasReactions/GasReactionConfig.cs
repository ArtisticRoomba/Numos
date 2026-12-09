using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Owns the immutable reaction definitions and the flame and conductivity settings that the built-in reaction
///     solver reads.
/// </summary>
/// <remarks>
///     <para>
///         Register this object in <see cref="AtmosConfig.SolverConfigurations" />. The reaction IDs are in list order:
///         linear reactions first, then standard reactions. A change to the definitions invalidates the data that the
///         stage derives from the configuration.
///     </para>
///     <para>
///         When Numos captures the configuration, it changes incorrect values of the flame and conductivity properties.
///         The remarks of each property give the values that Numos changes and the new value. The constructor sets the
///         reaction lists, so to change a setting of an existing configuration, you make a copy with
///         <see cref="GasReactionConfig(GasReactionConfig)" />.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     config.SolverConfigurations.Add(new GasReactionConfig(linearReactions: [combustion]) { FlameSpeedScale = 2f });
///     simulation.SetAtmosConfig(config);
///     </code>
/// </example>
public sealed partial class GasReactionConfig : IAtmosSolverConfiguration
{
    /// <summary>
    ///     Identifies the configuration consumed by the built-in reaction solver.
    /// </summary>
    public const string ConfigurationKey = "numos/gas-reactions";

    /// <summary>
    ///     Gets the configuration that the stage runs with when no configuration is registered: no reactions, and each
    ///     setting at its default.
    /// </summary>
    public static GasReactionConfig Default { get; } = new();

    // The constructor fills this array, indexed by reaction ID, one time, because the reaction definitions do not
    // change after capture. A caller that reads the energy balance of a reaction in each iteration does not do the
    // linear-or-standard branch or the IReadOnlyList indexer call.
    private readonly JoulePerMole[] _energyBalances;

    private readonly bool[] _requiresIgnition;

    /// <summary>
    ///     Captures the ordered reaction definitions and does not keep the mutable source collections.
    /// </summary>
    /// <param name="linearReactions">Linear reactions, or null for none.</param>
    /// <param name="standardReactions">Standard rate-law reactions, or null for none.</param>
    /// <remarks>
    ///     <see cref="CreateSnapshot" /> validates the gas names when the simulation captures this configuration.
    /// </remarks>
    public GasReactionConfig(
        IEnumerable<LinearGasReaction>? linearReactions = null,
        IEnumerable<StandardGasReaction>? standardReactions = null)
    {
        LinearReactions = Array.AsReadOnly(linearReactions?.ToArray() ?? []);
        StandardReactions = Array.AsReadOnly(standardReactions?.ToArray() ?? []);

        _energyBalances = new JoulePerMole[LinearReactions.Count + StandardReactions.Count];
        _requiresIgnition = new bool[LinearReactions.Count + StandardReactions.Count];
        for (int i = 0; i < LinearReactions.Count; i++)
        {
            _energyBalances[i] = LinearReactions[i].EnergyBalance;
            _requiresIgnition[i] = LinearReactions[i].RequiresIgnition;
        }

        for (int i = 0; i < StandardReactions.Count; i++)
        {
            _energyBalances[LinearReactions.Count + i] = StandardReactions[i].EnergyBalance;
            _requiresIgnition[LinearReactions.Count + i] = StandardReactions[i].RequiresIgnition;
        }
    }

    /// <summary>
    ///     Copies a configuration, so an object initializer can change some settings of an applied configuration.
    /// </summary>
    /// <param name="source">The configuration to copy, with its reactions.</param>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    /// <example>
    ///     <code>
    ///     var noTransfer = new GasReactionConfig(current) { IgnitionTransferEnabled = false };
    ///     </code>
    /// </example>
    public GasReactionConfig(GasReactionConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        LinearReactions = source.LinearReactions;
        StandardReactions = source.StandardReactions;
        _energyBalances = source._energyBalances;
        _requiresIgnition = source._requiresIgnition;
        FlameSpeedScale = source.FlameSpeedScale;
        MinimumFlameSpeed = source.MinimumFlameSpeed;
        IgnitionTransferEnabled = source.IgnitionTransferEnabled;
        TransferSeedFraction = source.TransferSeedFraction;
        DefaultThermalConductivity = source.DefaultThermalConductivity;
    }

    /// <summary>
    ///     Gets linear reaction definitions in reaction-ID order.
    /// </summary>
    [NumosSerialize]
    public IReadOnlyList<LinearGasReaction> LinearReactions { get; }

    /// <summary>
    ///     Gets standard reactions, whose IDs follow all linear reactions.
    /// </summary>
    [NumosSerialize]
    public IReadOnlyList<StandardGasReaction> StandardReactions { get; }

    /// <summary>
    ///     The dimensionless multiplier on the speed of each flame kernel.
    /// </summary>
    /// <remarks>
    ///     When Numos captures the configuration, it changes non-finite and negative values to 0. The default is 1.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Multiplier on the speed of every flame kernel.")]
    [Range(0, double.MaxValue)]
    public Scalar FlameSpeedScale { get; init; } = 1f;

    /// <summary>
    ///     The slowest flame speed at which a flame continues, in metres per second (m/s). Below it, a flame kernel
    ///     recedes, and the stage no longer counts a voxel that burns in its full volume as ignited. The gas continues
    ///     its usual reactions.
    /// </summary>
    /// <remarks>
    ///     When Numos captures the configuration, it changes non-finite and negative values to 0. The default is
    ///     0.01 m/s.
    /// </remarks>
    [NumosSerialize]
    [Quantity("velocity")]
    [Description("Slowest flame speed that still sustains a flame. Below it a flame kernel recedes.")]
    [Range(0, double.MaxValue)]
    public MetrePerSecond MinimumFlameSpeed { get; init; } = 0.01f;

    /// <summary>
    ///     <see langword="true" /> if a fully ignited voxel can start a flame kernel in its face neighbors. Heat
    ///     transfer is the primary cause of fire spread between voxels, and the flame kernel transfer only adds to it.
    /// </summary>
    /// <remarks>
    ///     A blocked face stops the flame kernel. A face with a permeability below 1 lets it through. The default is
    ///     <see langword="true" />.
    /// </remarks>
    [NumosSerialize]
    [Description("Lets a fully ignited voxel start a flame kernel in its face neighbours.")]
    public bool IgnitionTransferEnabled { get; init; } = true;

    /// <summary>
    ///     The fraction of a voxel that a transferred flame kernel starts with. After that, the kernel increases or
    ///     recedes by the same flame-speed rules as all other flames.
    /// </summary>
    /// <remarks>
    ///     When Numos captures the configuration, it changes non-finite and negative values to 0. The stage uses a
    ///     value of 0.5 or less, and the default is 0.01.
    /// </remarks>
    [NumosSerialize]
    [Quantity("dimensionless")]
    [Description("Fraction of a voxel that a transferred flame kernel starts with.")]
    [Range(0, double.MaxValue)]
    public Scalar TransferSeedFraction { get; init; } = 0.01f;

    /// <summary>
    ///     The reference thermal conductivity of a gas with a <see cref="GasTransportProperties.ThermalConductivity" />
    ///     that is missing, not finite, or not positive, in watts per metre-kelvin (W/(m·K)).
    /// </summary>
    /// <remarks>
    ///     When Numos captures the configuration, it changes non-finite values and values of 0 or less to the default,
    ///     0.024 W/(m·K).
    /// </remarks>
    [NumosSerialize]
    [Quantity("wattsPerMeterKelvin")]
    [Description("Thermal conductivity for gases missing from the registry.")]
    [Range(0, double.MaxValue)]
    public WattsPerMeterKelvin DefaultThermalConductivity { get; init; } = 0.024f;

    /// <inheritdoc />
    public string Key => ConfigurationKey;

    /// <summary>
    ///     Gets the combined number of reactions.
    /// </summary>
    public int Count => LinearReactions.Count + StandardReactions.Count;

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="gasRegistry" /> is <see langword="null" />.</exception>
    /// <exception cref="KeyNotFoundException">A reaction refers to a gas name that is not registered.</exception>
    /// <exception cref="ArgumentException">A reaction contains duplicate definitions of the same gas name.</exception>
    public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gasRegistry)
    {
        ArgumentNullException.ThrowIfNull(gasRegistry);
        foreach (var reaction in LinearReactions)
            reaction.ValidateGasRegistry(gasRegistry);

        foreach (var reaction in StandardReactions)
            reaction.ValidateGasRegistry(gasRegistry);

        var normalized = new GasReactionConfig(this)
        {
            FlameSpeedScale = FloatMath.GetNonnegativeFinite(FlameSpeedScale),
            MinimumFlameSpeed = FloatMath.GetNonnegativeFinite(MinimumFlameSpeed),
            TransferSeedFraction = FloatMath.GetNonnegativeFinite(TransferSeedFraction),
            DefaultThermalConductivity = FloatMath.IsFinitePositive(DefaultThermalConductivity)
                ? DefaultThermalConductivity
                : Default.DefaultThermalConductivity
        };

        return SemanticallyEquals(normalized) ? this : normalized;
    }

    internal static GasReactionConfig Get(AtmosConfigSnapshot config)
    {
        return config.TryGetSolverConfiguration(ConfigurationKey, out GasReactionConfig? reactions) ? reactions : Default;
    }

    internal JoulePerMole GetEnergyBalance(int reactionId) => _energyBalances[reactionId];

    internal bool GetReactionIsIgnition(int reactionId) => _requiresIgnition[reactionId];

    // The constructor calculates the energy balances in advance, but it cannot do this for the rate constant. The value
    // changes with the temperature of the caller, which is different for each voxel.
    internal ConcentrationPerSecond GetRateConstant(int reactionId, Kelvin temperature)
    {
        return reactionId < LinearReactions.Count
            ? LinearReactions[reactionId].GetRateConstantForTemperature(temperature)
            : StandardReactions[reactionId - LinearReactions.Count].GetRateConstant(temperature);
    }

    internal GasReactionData CreateGasData(int gasId, GasProperties gas)
    {
        var data = new GasReactionData(gasId, gas.Name, Count);
        int reactionId = 0;
        foreach (var reaction in LinearReactions)
            reaction.AppendGasData(data, reactionId++);

        foreach (var reaction in StandardReactions)
            reaction.AppendGasData(data, reactionId++);

        return data;
    }
}