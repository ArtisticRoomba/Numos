using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.State;

/// <summary>
///     Declares a struct as typed per-gas data that a host attaches to a registered gas with
///     <see cref="GasRegistry.SetComponent{T}" />. Numos saves, hashes, and replays it with the configuration.
/// </summary>
/// <param name="key">
///     The component key. Saved configurations store it, so it must stay stable across versions. Put a namespace
///     in the key (for example <c>my-mod/radiation</c>).
/// </param>
/// <remarks>
///     <para>
///         Put the attribute on a <see langword="partial" /> <see langword="record" /> <see langword="struct" />.
///         Each type that contains the struct must also be <see langword="partial" />. The module initializer must use
///         the name of the struct, so the struct cannot be private or protected.
///     </para>
///     <para>
///         Mark each member <c>[NumosSerialize]</c>. A member holds a primitive, an enum, a quantity alias, a
///         string, or <c>Int3</c>, or a nullable one of those. Arrays, collections, nested state types, and gas
///         references are build errors (<c>NUMOSSTATE047</c>). Each copy of the configuration shares a component, so
///         a mutable member can change a configuration that a world runs with.
///     </para>
///     <para>
///         The generator implements <see cref="IGasComponent{TSelf}" /> on the struct. The assembly's module
///         initializer registers it with <see cref="GasComponentTypes" />, so a file that holds it can load.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     [GasComponent("my-mod/radiation")]
///     public partial record struct RadiationGas
///     {
///         [NumosSerialize] public float AbsorptionCoefficient;
///     }
///
///     config.GasRegistry.SetComponent(plasma, new RadiationGas { AbsorptionCoefficient = 0.3f });
///     </code>
/// </example>
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class GasComponentAttribute(string key) : Attribute
{
    /// <summary>
    ///     Gets the component key.
    /// </summary>
    public string Key { get; } = key;
}

/// <summary>
///     A <see cref="GasComponentAttribute" /> struct, with its key in <see cref="INumosState{TSelf}.StateKey" />.
/// </summary>
/// <typeparam name="TSelf">The component struct itself.</typeparam>
/// <remarks>
///     The <c>Numos.API</c> source generator implements this interface on each struct marked
///     <see cref="GasComponentAttribute" />. Do not implement it by hand. The registry and
///     <see cref="AtmosConfigSnapshot.GetGasComponents{T}" /> constrain on it, so only declared components attach to a
///     gas.
/// </remarks>
public interface IGasComponent<TSelf> : INumosState<TSelf> where TSelf : struct, IGasComponent<TSelf>;
