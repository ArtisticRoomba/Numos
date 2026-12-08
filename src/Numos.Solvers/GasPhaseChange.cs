using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;

namespace Numos.Solvers;

/// <summary>
///     Holds the per-gas condensation data of the <c>thermodynamics</c> stage.
/// </summary>
/// <remarks>
///     <para>
///         Attach it with <see cref="GasRegistry.SetComponent{T}" />. A gas condenses only when it has this component,
///         <see cref="CondensationEnabled" /> is <see langword="true" />, and the two values
///         <see cref="BoilingPoint" /> and <see cref="MolarEnthalpyOfVaporization" /> are finite and positive. Other
///         gases do not condense.
///     </para>
///     <para>
///         Numos stores the values as given and examines them when the stage builds its table for a configuration.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     config.GasRegistry.SetComponent(water, new GasPhaseChange
///     {
///         BoilingPoint = 373.15f,
///         CondensationEnabled = true,
///         MolarEnthalpyOfVaporization = 40_657f
///     });
///     </code>
/// </example>
[GasComponent(ComponentKey)]
public partial record struct GasPhaseChange
{
    /// <summary>
    ///     Identifies the component in saved configurations.
    /// </summary>
    public const string ComponentKey = "numos/gas/phase-change";

    /// <summary>
    ///     Normal boiling temperature, in kelvins (K), at <see cref="AtmosConfig.SaturationReferencePressure" />.
    /// </summary>
    [Quantity("temperature")]
    [NumosSerialize]
    [Range(0, double.MaxValue)]
    [Description("Boiling temperature at the saturation reference pressure in AtmosConfig.")]
    public Kelvin BoilingPoint;

    /// <summary>
    ///     <see langword="true" /> if the condensation model includes this species.
    /// </summary>
    [NumosSerialize]
    [Description("Whether this gas takes part in the condensation model.")]
    public bool CondensationEnabled;

    /// <summary>
    ///     Molar enthalpy of vaporization, in joules per mole (J/mol).
    /// </summary>
    /// <remarks>
    ///     The phase-equilibrium model uses this value in the Clausius–Clapeyron equation. The constant-volume energy
    ///     balance converts it to an approximate internal-energy change, <c>ΔU_vap = ΔH_vap - RT</c>.
    /// </remarks>
    [Quantity("molarEnergy")]
    [NumosSerialize]
    [Range(0, double.MaxValue)]
    [Description("Molar enthalpy of vaporization that the condensation model uses.")]
    public JoulePerMole MolarEnthalpyOfVaporization;
}
