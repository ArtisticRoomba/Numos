using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Stores the coefficients, rate factors and thermal properties for one configuration.
/// </summary>
/// <remarks>
///     <para>
///         No code writes these tables after <see cref="Create" /> returns.
///         All workers share one instance, and the ticks use it again until the configuration changes.
///     </para>
///     <para>
///         The voxel loop reads the thermal conductivities cached here, from each gas's
///         <see cref="GasTransportProperties" />. Heat capacities come from
///         <see cref="AtmosConfigSnapshot.MolarHeatCapacitiesAtConstantVolume" />.
///     </para>
/// </remarks>
internal sealed class ReactionTables
{
    private readonly WattsPerMeterKelvin[] _thermalConductivities;

    private ReactionTables(AtmosConfigSnapshot config)
    {
        Config = config;
        var reactions = GasReactionConfig.Get(config);
        Reactions = reactions;
        GasCount = config.GasPropertyCount;
        GasData = new GasReactionData[GasCount];
        _thermalConductivities = new WattsPerMeterKelvin[GasCount];
        GasComponentColumn<GasTransportProperties> transport = config.GetGasComponents<GasTransportProperties>();
        for (int gasId = 0; gasId < GasCount; gasId++)
        {
            GasData[gasId] = new GasReactionData();
            // A gas without the component reads as 0, so it also gets the default.
            transport.TryGet(gasId, out GasTransportProperties gas);
            _thermalConductivities[gasId] = FloatMath.IsFinitePositive(gas.ThermalConductivity)
                ? gas.ThermalConductivity
                : reactions.DefaultThermalConductivity;
        }

        RateFactors = new ReactionRateFactors[reactions.Count];
        int id = 0;
        foreach (var reaction in reactions.LinearReactions)
        {
            HasIndependentGasLimits &= reaction.Input.Count <= 1;
            RateFactors[id] = reaction.AppendGasData(config.GasRegistry, GasData, id);
            id++;
        }

        foreach (var reaction in reactions.StandardReactions)
        {
            HasIndependentGasLimits &= reaction.Input.Count <= 1;
            RateFactors[id] = reaction.AppendGasData(config.GasRegistry, GasData, id);
            id++;
        }

        HasMonotoneConsumption = GasData.All(static gas =>
            gas.ConsumingReactions.TrueForAll(static term => float.IsFinite(term.Consumed) && term.Consumed <= 0f));

        VoxelVolume = config.GetVoxelVolume();
        FlameSpeedScale = reactions.FlameSpeedScale;
        MinimumFlameSpeed = reactions.MinimumFlameSpeed;
        TransferSeedFraction = reactions.TransferSeedFraction;
        IgnitionTransferEnabled = reactions.IgnitionTransferEnabled;
    }

    /// <summary>
    ///     Gets the configuration that <see cref="Create" /> built the tables from.
    /// </summary>
    internal AtmosConfigSnapshot Config { get; }

    internal GasReactionConfig Reactions { get; }

    /// <summary>
    ///     Per-gas reaction data, indexed by gas ID.
    /// </summary>
    internal GasReactionData[] GasData { get; }

    internal ReactionRateFactors[] RateFactors { get; }

    // A declared input with a zero coefficient still lets that gas scale the reaction.
    internal bool HasIndependentGasLimits { get; } = true;

    internal bool HasMonotoneConsumption { get; }

    /// <summary>
    ///     Gets the number of registered gases.
    /// </summary>
    internal int GasCount { get; }

    /// <summary>
    ///     Gets <see cref="AtmosConfigSnapshot.GetVoxelVolume" />.
    /// </summary>
    internal CubicMetre VoxelVolume { get; }

    internal Scalar FlameSpeedScale { get; }

    internal MetrePerSecond MinimumFlameSpeed { get; }

    internal Scalar TransferSeedFraction { get; }

    internal bool IgnitionTransferEnabled { get; }

    internal bool IsEmpty => Reactions.Count == 0 || GasCount == 0;

    /// <summary>
    ///     Returns the tables for <paramref name="config" />, and builds new ones when <paramref name="cache" /> holds
    ///     the tables of a different configuration.
    /// </summary>
    internal static ReactionTables Get(ref ReactionTables? cache, AtmosConfigSnapshot config)
    {
        if (cache is null || !ReferenceEquals(cache.Config, config))
            cache = Create(config);

        return cache;
    }

    internal static ReactionTables Create(AtmosConfigSnapshot config) => new(config);

    /// <summary>
    ///     Gets <see cref="AtmosConfigSnapshot.MolarHeatCapacitiesAtConstantVolume" />,
    ///     which is <see cref="GasCount" /> long.
    /// </summary>
    internal ReadOnlySpan<JoulePerMoleKelvin> HeatCapacities => Config.MolarHeatCapacitiesAtConstantVolume;

    /// <summary>
    ///     Gets the reference thermal conductivity of a registered gas, with the configured fallback applied.
    /// </summary>
    internal WattsPerMeterKelvin GetThermalConductivity(int gasId) => _thermalConductivities[gasId];
}