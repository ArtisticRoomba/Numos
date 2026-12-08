using Numos.CoreSim;

namespace Numos.Workbench;

/// <summary>
///     One preset gas and its gas components.
/// </summary>
/// <param name="Gas">The gas definition.</param>
/// <param name="Components">
///     The components that <see cref="AddTo" /> attaches to the gas, not more than one for each key.
/// </param>
public readonly record struct GasPreset(GasProperties Gas, IReadOnlyList<GasComponentEntry> Components)
{
    /// <summary>
    ///     Appends <see cref="Gas" /> to a registry and attaches each of <see cref="Components" /> to it.
    /// </summary>
    /// <param name="registry">The registry to extend.</param>
    /// <returns>The gas ID the registry assigned.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="registry" /> is <see langword="null" />.</exception>
    public int AddTo(GasRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);

        int gasId = registry.Count;
        registry.Add(Gas);
        foreach (var component in Components)
            registry.SetComponent(gasId, component);

        return gasId;
    }
}
