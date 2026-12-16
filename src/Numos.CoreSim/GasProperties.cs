using Magnitudo;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim;

/// <summary>
///     Defines the physical properties of a gas.
/// </summary>
/// <remarks>
///     Per-gas data that only a stage reads, such as a diffusion coefficient, goes in a gas component, not in this type
///     (refer to
///     <see cref="GasComponentAttribute" />).
/// </remarks>
public partial record struct GasProperties
{
    /// <summary>
    ///     Reserved ID for a liquid produced by condensation.
    /// </summary>
    /// <remarks>
    ///     The built-in phase change removes condensed vapor, but it does not make liquid or an event. No built-in
    ///     stage reads this field. A custom liquid integration can use it.
    /// </remarks>
    // TODO Must condensation make the liquid with this ID when Numos has a fluid simulation?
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
    ///     A gas can have no name, but then <see cref="GasRegistry.GasIdToIndex" /> cannot find it.
    /// </remarks>
    [NumosSerialize(Codec = typeof(StateCodecs.Nullable<string, StateCodecs.String>))]
    public string Name;
}