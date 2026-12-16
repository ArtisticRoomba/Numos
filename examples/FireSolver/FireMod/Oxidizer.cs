using Numos.CoreSim.State;

namespace FireMod;

/// <summary>
/// Marks the gas that <see cref="FireSolver"/> burns.
/// </summary>
/// <remarks>
/// The solver burns only the gas with the lowest gas ID that has this component. The host attaches it with
/// <c>GasRegistry.SetComponent</c>.
/// </remarks>
[GasComponent("fire-mod/oxidizer")]
public partial record struct Oxidizer
{
    /// <summary>
    /// How much of <see cref="FireSolver.HeatOfCombustion"/> a mole of this gas releases. The value for oxygen is 1.
    /// </summary>
    [NumosSerialize]
    public float Strength;
}