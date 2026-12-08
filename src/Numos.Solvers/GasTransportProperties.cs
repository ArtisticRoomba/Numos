using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Magnitudo;
using Numos.CoreSim;
using Numos.CoreSim.State;

namespace Numos.Solvers;

/// <summary>
///     Holds the per-gas transport data of the Numos stages: the diffusion coefficient and the thermal conductivity.
/// </summary>
/// <remarks>
///     <para>
///         Attach it with <see cref="GasRegistry.SetComponent{T}" />. A gas without it does not diffuse, and the
///         <c>gas-reactions</c> stage gives it
///         <see cref="GasReactions.GasReactionConfig.DefaultThermalConductivity" />.
///     </para>
///     <para>
///         Numos stores the values as given. Each stage applies the rule in the field documentation when it reads
///         them.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     int oxygen = config.GasRegistry.Count;
///     config.GasRegistry.Add(new GasProperties { Name = "Oxygen", MolarMass = 0.031998f });
///     config.GasRegistry.SetComponent(oxygen, new GasTransportProperties
///     {
///         DiffusionCoefficient = 0.02f,
///         ThermalConductivity = 0.024f
///     });
///     </code>
/// </example>
[GasComponent(ComponentKey)]
public partial record struct GasTransportProperties
{
    /// <summary>
    ///     Identifies the component in saved configurations.
    /// </summary>
    public const string ComponentKey = "numos/gas/transport";

    /// <summary>
    ///     Reference diffusivity for this gas at <see cref="AtmosConfig.GlobalTemperature" /> and
    ///     <see cref="AtmosConfig.SaturationReferencePressure" />.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The value is an effective diffusivity, in square metres per second (m²/s). The stages change negative
    ///         values to zero, and a non-finite value stops diffusion for this gas. A stage that diffuses gas scales
    ///         the value with temperature, pressure, and the voxel edge length. Section 5.8 of
    ///         <c>docs/atmospherics_technical_documentation.md</c> gives the formula.
    ///     </para>
    ///     <para>
    ///         An unset field is 0, so the species does not diffuse. Numos does not supply a default.
    ///     </para>
    /// </remarks>
    [Quantity("diffusivity")]
    [NumosSerialize]
    [Range(0, double.MaxValue)]
    [Description("Effective diffusivity of this gas at the reference temperature and pressure in AtmosConfig. 0 turns diffusion off for this gas.")]
    public SquareMetrePerSecond DiffusionCoefficient;

    /// <summary>
    ///     Reference thermal conductivity for this gas at 300 K, in watts per metre-kelvin (W/(m·K)).
    /// </summary>
    /// <remarks>
    ///     The <c>gas-reactions</c> stage uses it for the flame speed. For a value that is not finite or not
    ///     positive, the stage uses <see cref="GasReactions.GasReactionConfig.DefaultThermalConductivity" />.
    /// </remarks>
    [Quantity("wattsPerMeterKelvin")]
    [NumosSerialize]
    [Description("Thermal conductivity of this gas at 300 K. The reaction stage uses it for the flame speed. 0 uses the default conductivity of the gas reaction settings.")]
    public WattsPerMeterKelvin ThermalConductivity;
}
