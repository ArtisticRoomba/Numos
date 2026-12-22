using Magnitudo;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Transport;

/// <summary>
///     Holds the settings and per-gas properties that the transport and thermal stages read. The class gets them
///     from one <see cref="AtmosConfigSnapshot" />, its <see cref="EulerFlowConfig" />,
///     <see cref="GasTransportConfig" />, and <see cref="ThermalConfig" />, and its
///     <see cref="GasTransportProperties" /> and <see cref="GasPhaseChange" /> components.
/// </summary>
/// <remarks>
///     The molar-mass table prevents a copy of <see cref="GasProperties" /> on each per-gas read of the snapshot. The
///     table contains the values of the snapshot, so the rounding is the same. The diffusion and condensation tables
///     contain the component values after the checks of this class.
/// </remarks>
internal sealed class TransportConfig
{
    // The array index is the gas ID. A gas that does not condense has the default value.
    private readonly CondensingGasProperties[] _condensingGases;
    private readonly SquareMetrePerSecond[] _diffusionCoefficients;
    private readonly Scalar[] _grahamFactors;
    private readonly KilogramPerMole[] _molarMasses;

    private TransportConfig(AtmosConfigSnapshot config)
    {
        Source = config;
        GasPropertyCount = config.GasPropertyCount;
        _molarMasses = new KilogramPerMole[GasPropertyCount];
        _grahamFactors = new Scalar[GasPropertyCount];
        _diffusionCoefficients = new SquareMetrePerSecond[GasPropertyCount];
        _condensingGases = new CondensingGasProperties[GasPropertyCount];
        GasComponentColumn<GasTransportProperties> transport = config.GetGasComponents<GasTransportProperties>();
        GasComponentColumn<GasPhaseChange> phaseChange = config.GetGasComponents<GasPhaseChange>();
        for (int gasId = 0; gasId < GasPropertyCount; gasId++)
        {
            _molarMasses[gasId] = config.GetMolarMass(gasId);
            _grahamFactors[gasId] = TransportPhysics.GrahamFactor(_molarMasses[gasId], config.ReferenceMolarMass);
            _diffusionCoefficients[gasId] = transport.TryGet(gasId, out GasTransportProperties gasTransport)
                ? FloatMath.GetNonnegativeFinite(gasTransport.DiffusionCoefficient)
                : 0f;

            if (phaseChange.TryGet(gasId, out GasPhaseChange gas) &&
                gas.CondensationEnabled &&
                FloatMath.IsFinitePositive(gas.BoilingPoint) &&
                FloatMath.IsFinitePositive(gas.MolarEnthalpyOfVaporization))
            {
                _condensingGases[gasId] =
                    new CondensingGasProperties(true, gas.MolarEnthalpyOfVaporization, 1d / gas.BoilingPoint);
            }
        }

        GasTransport = GasTransportConfig.Get(config);
        ReferenceMolarMass = config.ReferenceMolarMass;
        DefaultTemperatureFallback = config.DefaultTemperatureFallback;
        DefaultDiffusionCoefficient = GasTransport.DefaultDiffusionCoefficient;
        GlobalTemperature = config.GlobalTemperature;
        SaturationReferencePressure = config.SaturationReferencePressure;
        VoxelVolume = config.VoxelVolume;
        PressurePerMoleKelvin = config.PressurePerMoleKelvin;
        SleepDelay = GasTransport.SleepDelay;
        SleepEpsilon = GasTransport.SleepEpsilon;
        BulkFlowCoefficient = GasTransport.BulkFlowCoefficient;
        DefaultLinkAreaFraction = GasTransport.DefaultLinkAreaFraction;
        Thermal = ThermalConfig.Get(config);
        ThermalConductance = Thermal.ThermalConductance;
        CondensationRateFactor = Thermal.CondensationRateFactor;
        EulerFlow = EulerFlowConfig.Get(config);
    }

    /// <summary>
    ///     Gets the configuration that the constructor built the table from.
    /// </summary>
    internal AtmosConfigSnapshot Source { get; }

    /// <summary>
    ///     Gets the normalized <c>euler-flow</c> settings, or the defaults when the configuration has none.
    /// </summary>
    internal EulerFlowConfig EulerFlow { get; }

    /// <summary>
    ///     Gets the normalized gas transport settings, or the defaults when the configuration has none.
    /// </summary>
    internal GasTransportConfig GasTransport { get; }

    /// <summary>
    ///     Gets the normalized thermal settings, or the defaults when the configuration has none.
    /// </summary>
    internal ThermalConfig Thermal { get; }

    internal int GasPropertyCount { get; }

    internal ReadOnlySpan<JoulePerMoleKelvin> HeatCapacities => Source.MolarHeatCapacitiesAtConstantVolume;

    /// <summary>
    ///     Gets the diffusion coefficient of each registered gas, indexed by gas id. A gas without
    ///     <see cref="GasTransportProperties" /> has 0.
    /// </summary>
    internal ReadOnlySpan<SquareMetrePerSecond> DiffusionCoefficients => _diffusionCoefficients;

    internal KilogramPerMole ReferenceMolarMass { get; }

    internal SquareMetrePerSecond DefaultDiffusionCoefficient { get; }

    internal Kelvin DefaultTemperatureFallback { get; }

    internal Kelvin GlobalTemperature { get; }

    internal Pascal SaturationReferencePressure { get; }

    internal CubicMetre VoxelVolume { get; }

    internal PascalPerMoleKelvin PressurePerMoleKelvin { get; }

    // An air face uses the smaller gas volume, capped at the configured voxel volume.
    internal PascalPerMoleKelvin CartesianFacePressurePerMoleKelvin(PascalPerMoleKelvin first, PascalPerMoleKelvin second)
    {
        return MathF.Max(MathF.Max(first, second), PressurePerMoleKelvin);
    }

    internal Second SleepDelay { get; }

    internal Scalar SleepEpsilon { get; }

    internal Scalar BulkFlowCoefficient { get; }

    internal Scalar DefaultLinkAreaFraction { get; }

    internal JoulePerKelvin ThermalConductance { get; }

    internal Scalar CondensationRateFactor { get; }

    /// <summary>
    ///     Returns the table for <paramref name="config" />, and builds a new one when <paramref name="cache" />
    ///     contains the table of a different configuration.
    /// </summary>
    internal static TransportConfig Get(ref TransportConfig? cache, AtmosConfigSnapshot config)
    {
        if (cache is null || !ReferenceEquals(cache.Source, config))
            cache = new TransportConfig(config);

        return cache;
    }

    /// <summary>
    ///     Returns a stored temperature, or <see cref="DefaultTemperatureFallback" /> when it is not finite and
    ///     positive, as <see cref="AtmosConfigSnapshot.GetValidatedTemp" /> does.
    /// </summary>
    /// <remarks>
    ///     The rule is a copy, because a call through <see cref="Source" /> adds a load and a null check for each
    ///     voxel. With that call, the instruction counts of the thermal and legacy stages increased by 0.1% to 0.35%.
    ///     <c>TransportConfigTests</c> makes sure that the copy agrees with the snapshot.
    /// </remarks>
    internal Kelvin GetValidatedTemp(Kelvin storedTemperature)
    {
        return FloatMath.IsFinitePositive(storedTemperature) ? storedTemperature : DefaultTemperatureFallback;
    }

    /// <summary>
    ///     Gets the molar mass of a gas. A gas that is not in the registry receives the reference molar mass.
    /// </summary>
    internal KilogramPerMole GetMolarMass(int gasId)
    {
        return (uint)gasId < (uint)GasPropertyCount ? _molarMasses[gasId] : ReferenceMolarMass;
    }

    /// <summary>
    ///     Gets the <see cref="TransportPhysics.GrahamFactor" /> of a gas against the reference molar mass. A gas that
    ///     is not in the registry receives 1.
    /// </summary>
    [return: Quantity("dimensionless")]
    internal Scalar GetGrahamFactor(int gasId)
    {
        return (uint)gasId < (uint)GasPropertyCount ? _grahamFactors[gasId] : 1f;
    }

    /// <summary>
    ///     Returns <see cref="AtmosConfigSnapshot.GetMolarHeatCapacityAtConstantVolume" />, which gives a gas that
    ///     is not in the registry the configured default.
    /// </summary>
    internal JoulePerMoleKelvin GetMolarHeatCapacityAtConstantVolume(int gasId)
    {
        return Source.GetMolarHeatCapacityAtConstantVolume(gasId);
    }

    /// <summary>
    ///     Gets the diffusion coefficient of a gas. A gas that is not in the registry receives the configured
    ///     default.
    /// </summary>
    internal SquareMetrePerSecond GetDiffusionCoefficient(int gasId)
    {
        return (uint)gasId < (uint)GasPropertyCount ? _diffusionCoefficients[gasId] : DefaultDiffusionCoefficient;
    }

    /// <summary>
    ///     Gets the condensation properties of a gas when the <c>thermodynamics</c> stage condenses it.
    /// </summary>
    /// <returns>
    ///     <see langword="false" /> for a gas that is not in the registry, and for a gas with a
    ///     <see cref="GasPhaseChange" /> that is missing or disabled, or that has a boiling point or enthalpy that
    ///     is not finite and positive.
    /// </returns>
    internal bool TryGetCondensingGas(int gasId, out CondensingGasProperties properties)
    {
        if ((uint)gasId < (uint)GasPropertyCount && _condensingGases[gasId].Condenses)
        {
            properties = _condensingGases[gasId];
            return true;
        }

        properties = default;
        return false;
    }
}

/// <summary>
///     Holds the values of a condensing gas that the phase-change solve reads.
/// </summary>
/// <param name="Condenses">
///     <see langword="true" /> if <see cref="TransportConfig.TryGetCondensingGas" /> accepts the gas.
/// </param>
/// <param name="MolarEnthalpyOfVaporization">The <see cref="GasPhaseChange.MolarEnthalpyOfVaporization" />.</param>
/// <param name="InverseBoilingPoint">
///     One over <see cref="GasPhaseChange.BoilingPoint" />, divided in double precision.
/// </param>
internal readonly record struct CondensingGasProperties(
    bool Condenses,
    JoulePerMole MolarEnthalpyOfVaporization,
    PerKelvin64 InverseBoilingPoint);