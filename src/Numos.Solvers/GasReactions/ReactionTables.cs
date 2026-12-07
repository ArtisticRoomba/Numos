using Numos.CoreSim;
using Numos.Maths;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Everything the reaction solver derives from one configuration: the reaction set, per-gas reaction data,
///     the canonical rate-factor order, the change matrix, and the per-gas and scalar settings that the voxel loop
///     reads.
/// </summary>
/// <remarks>
///     <para>
///         Nothing here is written after <see cref="Create" /> returns.
///         Every worker shares one instance, and ticks reuse it until the configuration changes.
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

    private ReactionTables(
        AtmosConfigSnapshot config, GasReactionConfig reactions, GasReactionData[] gasData, GasReactionData[] rateOrder,
        GasReactionMatrix matrix)
    {
        Config = config;
        Reactions = reactions;
        GasData = gasData;
        RateOrder = rateOrder;
        Matrix = matrix;

        GasCount = config.GasPropertyCount;
        _thermalConductivities = new WattsPerMeterKelvin[GasCount];
        GasComponentColumn<GasTransportProperties> transport = config.GetGasComponents<GasTransportProperties>();
        for (int gasId = 0; gasId < GasCount; gasId++)
        {
            // A gas without the component reads as 0, so it gets the default too.
            transport.TryGet(gasId, out GasTransportProperties gas);
            _thermalConductivities[gasId] = FloatMath.IsFinitePositive(gas.ThermalConductivity)
                ? gas.ThermalConductivity
                : reactions.DefaultThermalConductivity;
        }

        VoxelVolume = config.GetVoxelVolume();
        FlameSpeedScale = reactions.FlameSpeedScale;
        MinimumFlameSpeed = reactions.MinimumFlameSpeed;
        TransferSeedFraction = reactions.TransferSeedFraction;
        IgnitionTransferEnabled = reactions.IgnitionTransferEnabled;
    }

    /// <summary>
    ///     Gets the configuration that the tables were built from.
    /// </summary>
    internal AtmosConfigSnapshot Config { get; }

    internal GasReactionConfig Reactions { get; }

    /// <summary>
    ///     Per-gas reaction data, indexed by gas ID.
    /// </summary>
    internal GasReactionData[] GasData { get; }

    /// <summary>
    ///     <see cref="GasData" /> sorted by ordinal gas name, so rate factors apply in the same order regardless of
    ///     registry indices.
    /// </summary>
    internal GasReactionData[] RateOrder { get; }

    internal GasReactionMatrix Matrix { get; }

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

    /// <summary>
    ///     Gets whether the configuration has nothing to react: no reactions, or no registered gases.
    /// </summary>
    internal bool IsEmpty => Reactions.Count == 0 || GasCount == 0;

    /// <summary>
    ///     Returns the tables for <paramref name="config" />, and builds new ones when <paramref name="cache" /> holds
    ///     another configuration's.
    /// </summary>
    internal static ReactionTables Get(ref ReactionTables? cache, AtmosConfigSnapshot config)
    {
        if (cache is null || !ReferenceEquals(cache.Config, config))
            cache = Create(config);

        return cache;
    }

    internal static ReactionTables Create(AtmosConfigSnapshot config)
    {
        var reactions = GasReactionConfig.Get(config);
        var gasData = new GasReactionData[config.GasPropertyCount];
        for (int gasId = 0; gasId < gasData.Length; gasId++)
        {
            config.TryGetGasProperties(gasId, out var gas);
            gasData[gasId] = reactions.CreateGasData(gasId, gas);
        }

        var rateOrder = gasData.OrderBy(static gas => gas.GasName, StringComparer.Ordinal).ToArray();
        return new ReactionTables(config, reactions, gasData, rateOrder, new GasReactionMatrix(gasData, reactions.Count));
    }

    /// <summary>
    ///     Gets <see cref="AtmosConfigSnapshot.MolarHeatCapacitiesAtConstantVolume" />, which is <see cref="GasCount" />
    ///     long.
    /// </summary>
    internal ReadOnlySpan<JoulePerMoleKelvin> HeatCapacities => Config.MolarHeatCapacitiesAtConstantVolume;

    /// <summary>
    ///     Gets the reference thermal conductivity of a registered gas, with the configured fallback applied.
    /// </summary>
    internal WattsPerMeterKelvin GetThermalConductivity(int gasId) => _thermalConductivities[gasId];
}