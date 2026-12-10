using Magnitudo;

namespace Numos.CoreSim;

/// <summary>
///     Canonical default values used when constructing an <see cref="AtmosConfig" />.
/// </summary>
/// <remarks>
///     These are model defaults rather than universal physical constants. Consumers can use this class when
///     resetting individual settings or constructing configuration user interfaces without duplicating literals.
/// </remarks>
public static class AtmosConfigDefaults
{
    /// <summary>
    ///     Default reference ambient temperature, in kelvins (K).
    /// </summary>
    [Quantity("temperature")]
    public const Kelvin GlobalTemperature = AtmosPhysicalConstants.RoomTemperature;

    /// <summary>
    ///     Default fallback temperature, in kelvins (K).
    /// </summary>
    [Quantity("temperature")]
    public const Kelvin DefaultTemperatureFallback = AtmosPhysicalConstants.RoomTemperature;

    /// <summary>
    ///     Default molar heat capacity at constant volume, in joules per mole-kelvin (J/(mol·K)).
    /// </summary>
    [Quantity("molarHeatCapacity")]
    public const JoulePerMoleKelvin DefaultMolarHeatCapacityAtConstantVolume =
        AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;

    /// <summary>
    ///     Default physical volume represented by one voxel, in cubic metres (m³).
    /// </summary>
    [Quantity("volume")]
    public const CubicMetre VoxelVolume = 1f;

    /// <summary>
    ///     Default saturation-pressure reference, in pascals (Pa).
    /// </summary>
    [Quantity("pressure")]
    public const Pascal SaturationReferencePressure = AtmosPhysicalConstants.StandardAtmosphericPressure;

    /// <summary>
    ///     Default for <see cref="AtmosConfig.ReferenceMolarMass" />, in kilograms per mole (kg/mol). This is dry air.
    /// </summary>
    [Quantity("molarMass")]
    public const KilogramPerMole ReferenceMolarMass = 0.02897f;

    /// <summary>
    ///     Default for <see cref="AtmosConfig.MinimumGasVolumeFraction" />, a fraction of the voxel volume.
    /// </summary>
    [Quantity("dimensionless")]
    public const Scalar MinimumGasVolumeFraction = 0.1f;

    /// <summary>
    ///     Default for <see cref="AtmosConfig.RandomSeed" />.
    /// </summary>
    public const ulong RandomSeed = 0;

}