using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Magnitudo;

namespace Numos.CoreSim;

/// <summary>
///     Defines the physical properties of a gas.
/// </summary>
/// <remarks>
///     Every field is state: it's compared, hashed, and saved with the configuration's gas registry. A field typed
///     <see cref="GasProperties" /> on a different serializable type is a reference and saves only the name. Per-gas
///     data that only a stage reads, such as a diffusion coefficient, goes in a gas component, not in this type (see
///     <see cref="GasComponentAttribute" />).
/// </remarks>
public partial record struct GasProperties
{
    /// <summary>
    ///     Reserved ID for a liquid produced by condensation.
    /// </summary>
    /// <remarks>
    ///     Numos currently removes condensed vapor without producing liquid state or an event, so this field is
    ///     not consumed by the built-in solver. A custom liquid integration may interpret it.
    /// </remarks>
    /// TODO FAR FUTURE fluid sim :godo:
    [NumosSerialize]
    public int LiquidId;

    /// <summary>
    ///     Molar heat capacity at constant volume, in joules per mole-kelvin (J/(mol·K)).
    /// </summary>
    /// <remarks>
    ///     This value determines the sensible energy carried by gas during injection and flow, the voxel's
    ///     total heat capacity, and the energy removed during condensation. Non-finite values and values less
    ///     than or equal to zero use <see cref="AtmosConfig.DefaultMolarHeatCapacityAtConstantVolume" />.
    /// </remarks>
    [Quantity("molarHeatCapacity")]
    [NumosSerialize]
    public JoulePerMoleKelvin MolarHeatCapacityAtConstantVolume;

    /// <summary>
    ///     Molar mass, in kilograms per mole (kg/mol).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A stage that calculates the mass of a voxel, for example for density, momentum, or sound speed, converts
    ///         moles to mass with it.
    ///     </para>
    ///     <para>
    ///         Zero, negative, and non-finite values mean "unknown": the gas is treated as weighing
    ///         <see cref="AtmosConfig.ReferenceMolarMass" />, which is also how every gas behaves when no molar
    ///         masses are set. Invalid values are normalized to zero when the configuration is applied.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     Oxygen is <c>0.031998f</c> and hydrogen is <c>0.002016f</c>.
    /// </example>
    [Quantity("molarMass")]
    [NumosSerialize]
    public KilogramPerMole MolarMass;

    /// <summary>
    ///     Unique name that identifies the gas in a <see cref="GasRegistry" /> and in reaction definitions.
    /// </summary>
    /// <remarks>
    ///     Saved as a nullable string: the registry accepts an unnamed gas, which just can't be looked up by name.
    /// </remarks>
    [NumosSerialize(Codec = typeof(StateCodecs.Nullable<string, StateCodecs.String>))]
    public string Name;
}