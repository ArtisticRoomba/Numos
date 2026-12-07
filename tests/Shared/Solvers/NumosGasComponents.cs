using Numos.CoreSim;
using Numos.Solvers;
using Numos.Solvers.Transport;

namespace Numos.Tests;

/// <summary>
///     Attaches the Numos gas components (<see cref="GasTransportProperties" /> and <see cref="GasPhaseChange" />) in
///     one call.
/// </summary>
internal static class NumosGasComponents
{
    /// <summary>
    ///     Gets the <see cref="GasTransportConfig" /> default diffusion coefficient, which a test gives a gas that
    ///     must diffuse like an unregistered one.
    /// </summary>
    internal static readonly float DefaultDiffusionCoefficient = GasTransportConfig.Default.DefaultDiffusionCoefficient;

    /// <summary>
    ///     Registers a gas and attaches the Numos components that hold the given values.
    /// </summary>
    /// <returns>The new gas ID.</returns>
    /// <remarks>
    ///     The method attaches a component only when one of its values is not zero or <see langword="false" />, the
    ///     same rule as the tools. A gas with no component behaves like a gas with all values at zero.
    /// </remarks>
    internal static int AddGas(
        this GasRegistry registry, GasProperties gas, float diffusion = 0f, float thermalConductivity = 0f,
        float boilingPoint = 0f, bool condensation = false, float enthalpy = 0f)
    {
        int gasId = registry.Count;
        registry.Add(gas);
        if (diffusion != 0f || thermalConductivity != 0f)
            registry.SetTransport(gasId, diffusion, thermalConductivity);

        if (condensation || boilingPoint != 0f || enthalpy != 0f)
            registry.SetPhaseChange(gasId, boilingPoint, enthalpy, condensation);

        return gasId;
    }

    /// <summary>
    ///     Attaches a <see cref="GasTransportProperties" /> to a registered gas. It replaces the component that the gas
    ///     holds.
    /// </summary>
    /// <returns><paramref name="registry" />, so calls can chain.</returns>
    internal static GasRegistry SetTransport(
        this GasRegistry registry, int gasId, float diffusion, float thermalConductivity = 0f)
    {
        registry.SetComponent(
            gasId,
            new GasTransportProperties { DiffusionCoefficient = diffusion, ThermalConductivity = thermalConductivity });

        return registry;
    }

    /// <summary>
    ///     Attaches a <see cref="GasPhaseChange" /> to a registered gas. It replaces the component that the gas holds.
    /// </summary>
    /// <returns><paramref name="registry" />, so calls can chain.</returns>
    internal static GasRegistry SetPhaseChange(
        this GasRegistry registry, int gasId, float boilingPoint, float enthalpy, bool condensation = true)
    {
        registry.SetComponent(
            gasId,
            new GasPhaseChange
            {
                BoilingPoint = boilingPoint, CondensationEnabled = condensation, MolarEnthalpyOfVaporization = enthalpy
            });

        return registry;
    }

    /// <summary>
    ///     Replaces the <see cref="GasPhaseChange" /> of a gas with an edited copy, or an edited default when it has
    ///     none.
    /// </summary>
    /// <returns>The component the gas holds after the edit.</returns>
    internal static GasPhaseChange EditPhaseChange(
        this GasRegistry registry, int gasId, Func<GasPhaseChange, GasPhaseChange> edit)
    {
        registry.TryGetComponent(gasId, out GasPhaseChange current);
        GasPhaseChange edited = edit(current);
        registry.SetComponent(gasId, edited);
        return edited;
    }

    /// <summary>
    ///     Attaches a <see cref="GasTransportProperties" /> to a gas of <paramref name="config" />.
    /// </summary>
    /// <returns><paramref name="config" />, so a configuration initializer can end with the call.</returns>
    internal static AtmosConfig WithTransport(
        this AtmosConfig config, int gasId, float diffusion, float thermalConductivity = 0f)
    {
        config.GasRegistry.SetTransport(gasId, diffusion, thermalConductivity);
        return config;
    }

    /// <summary>
    ///     Attaches a <see cref="GasPhaseChange" /> to a gas of <paramref name="config" />.
    /// </summary>
    /// <returns><paramref name="config" />, so a configuration initializer can end with the call.</returns>
    internal static AtmosConfig WithPhaseChange(
        this AtmosConfig config, int gasId, float boilingPoint, float enthalpy, bool condensation = true)
    {
        config.GasRegistry.SetPhaseChange(gasId, boilingPoint, enthalpy, condensation);
        return config;
    }

    /// <summary>
    ///     Gets the diffusion coefficient a gas holds, or 0 when it has no <see cref="GasTransportProperties" />.
    /// </summary>
    internal static float GetDiffusion(this IGasRegistry registry, int gasId)
    {
        registry.TryGetComponent(gasId, out GasTransportProperties transport);
        return transport.DiffusionCoefficient;
    }

    /// <summary>
    ///     Gets the <see cref="GasPhaseChange" /> a gas holds, or the default when it has none.
    /// </summary>
    internal static GasPhaseChange GetPhaseChange(this IGasRegistry registry, int gasId)
    {
        registry.TryGetComponent(gasId, out GasPhaseChange phaseChange);
        return phaseChange;
    }
}
