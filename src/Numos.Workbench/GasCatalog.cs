using Numos.CoreSim;

namespace Numos.Workbench;

/// <summary>
///     Stores the gas definitions and reactions for a simulation.
///     Each reaction refers to positions in <see cref="Gases" />.
/// </summary>
public sealed class GasCatalog
{
    private GasCatalog(IReadOnlyList<GasPreset> gases, IReadOnlyList<ReactionDefinition> reactions)
    {
        Gases = gases;
        Reactions = reactions;
    }

    /// <summary>
    ///     Gets the gases in the sequence that a new simulation uses to add them to its registry.
    /// </summary>
    public IReadOnlyList<GasPreset> Gases { get; }

    /// <summary>
    ///     Gets the reactions in sequence by reaction ID. Linear reactions come before standard reactions.
    /// </summary>
    public IReadOnlyList<ReactionDefinition> Reactions { get; }

    /// <summary>
    ///     Copies the gas registry and the reactions. Solver settings stay in the configuration.
    /// </summary>
    /// <param name="config">The source configuration.</param>
    /// <returns>The definitions in sequence by gas ID and reaction ID.</returns>
    public static GasCatalog FromConfig(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var registry = config.GasRegistry;
        var gases = new GasPreset[registry.Count];
        for (int id = 0; id < gases.Length; id++)
            gases[id] = new GasPreset(registry[id], registry.GetComponents(id));

        return new GasCatalog(Array.AsReadOnly(gases), ReactionDefinitions.FromConfig(config));
    }

    /// <summary>
    ///     Adds the gases to the registry and sets the reactions. Other solver configurations keep their values.
    /// </summary>
    /// <param name="config">The configuration for a new simulation.</param>
    /// <exception cref="InvalidOperationException">The registry contains gases.</exception>
    public void ApplyTo(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.GasRegistry.Count != 0)
            throw new InvalidOperationException("The gas registry must be empty.");

        ReplaceIn(config, Enumerable.Range(0, Gases.Count).ToArray());
    }

    internal void ReplaceIn(AtmosConfig config, IReadOnlyList<int> sourceIndices)
    {
        var registry = new GasRegistry();
        var ids = new int[Gases.Count];
        foreach (int source in sourceIndices)
            ids[source] = Gases[source].AddTo(registry);

        ReactionGasAmount[] Remap(IReadOnlyList<ReactionGasAmount> amounts) =>
            amounts.Select(amount => amount with { GasId = ids[amount.GasId] }).ToArray();

        var candidate = new AtmosConfig
        {
            GasRegistry = registry,
            SolverConfigurations = [.. config.SolverConfigurations]
        };
        if (Reactions.Count != 0 || AtmosConfigEditor.FindSolverConfiguration(config, ReactionDefinitions.ConfigurationKey) != null)
        {
            var definitions = Reactions.Select(reaction => reaction with
            {
                Inputs = Remap(reaction.Inputs),
                Outputs = Remap(reaction.Outputs),
                Exponents = Remap(reaction.Exponents),
                SpeedFactors = reaction.SpeedFactors.Select(factor => factor with { GasId = ids[factor.GasId] }).ToArray()
            }).ToArray();
            NumosToolDefaults.SetReactions(definitions, candidate);
        }

        config.GasRegistry = registry;
        config.SolverConfigurations = candidate.SolverConfigurations;
    }
}
