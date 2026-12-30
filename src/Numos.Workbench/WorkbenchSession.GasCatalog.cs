using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;

namespace Numos.Workbench;

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Replaces the gases and reactions at the live head.
    /// </summary>
    /// <remarks>
    ///     A gas keeps its ID if the catalog has the same gas name and the ID is in the new registry's range.
    /// </remarks>
    /// <param name="catalog">The gas definitions, components, and reactions to install.</param>
    /// <exception cref="ArgumentNullException"><paramref name="catalog" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The session has no project or <see cref="IsInspecting" /> is <see langword="true" />.
    ///     A chunk or mixture uses an ID that the new registry cannot keep.
    /// </exception>
    /// <exception cref="ConfigurationRejectedException">The world rejects the new configuration.</exception>
    public void ReplaceGasCatalog(GasCatalog catalog)
    {
        ReplaceGasCatalog(catalog, null);
    }

    internal void ReplaceGasCatalog(GasCatalog catalog, string? path)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        string source = path == null ? "the supplied catalog" : $"'{path}'";
        string action = $"Could not import gas definitions from {source}";
        try
        {
            ReplaceGasCatalogCore(catalog, source, action);
        }
        catch (Exception exception)
        {
            Failed(action, exception, (exception as ConfigurationRejectedException)?.Reason);
            throw;
        }
    }

    private void ReplaceGasCatalogCore(GasCatalog catalog, string catalogSource, string failureAction)
    {
        var world = RequireWorld();
        ThrowIfInspecting();
        var candidate = new AtmosConfig(world.Config);
        var previousReactions = ReactionDefinitions.FromConfig(candidate);
        var registry = candidate.GasRegistry;
        var sourceByName = catalog.Gases.Select((preset, index) => (preset.Gas.Name, index))
            .ToDictionary(pair => pair.Name, pair => pair.index, StringComparer.Ordinal);
        int[] sources = new int[catalog.Gases.Count];
        Array.Fill(sources, -1);
        bool[] reserved = new bool[sources.Length];
        var changed = new HashSet<int>();
        for (int id = 0; id < registry.Count; id++)
        {
            if (id < sources.Length && sourceByName.TryGetValue(registry[id].Name, out int source))
            {
                sources[id] = source;
                reserved[source] = true;
            }
            else
                changed.Add(id);
        }

        int next = 0;
        for (int id = 0; id < sources.Length; id++)
        {
            if (sources[id] >= 0)
                continue;

            while (reserved[next])
                next++;
            sources[id] = next++;
        }

        // Gas can stay in a chunk or mixture after a host removes its ID from the registry.
        for (int id = registry.Count; id < sources.Length; id++)
            changed.Add(id);

        if (changed.Count > 0)
        {
            foreach (var simulation in world.Simulations)
            foreach (var handle in simulation.GetChunkHandles())
            {
                // A voxel snapshot lists every gas channel in the chunk, including channels with zero moles.
                var channels = simulation.GetVoxelSnapshot(handle, 0).Gases;
                if (!Array.Exists(channels, gas => changed.Contains(gas.GasId)))
                    continue;

                if (!simulation.TryGetChunkSnapshot(handle, default, AtmosChunkSnapshotFields.Gases, out var chunk))
                    continue;

                foreach (var gas in chunk.Gases)
                {
                    if (changed.Contains(gas.GasId) && Array.Exists(gas.Moles, static moles => moles > 0f))
                        throw new InvalidOperationException(
                            $"{GetSimulationName(simulation.Id)}, chunk {handle.Position} uses {DescribeGas(gas.GasId)}.");
                }
            }

            foreach (var id in world.GetGasMixtureIds())
            {
                if (!world.TryGetGasMixture(id, out var mixture))
                    continue;

                foreach (var gas in mixture.GetSnapshot().Gases)
                {
                    if (changed.Contains(gas.GasId) && gas.Moles > 0f)
                        throw new InvalidOperationException($"{FormatMixture(id)} uses {DescribeGas(gas.GasId)}.");
                }
            }
        }

        catalog.ReplaceIn(candidate, sources);
        var differences = new List<string>();
        bool applied;
        try
        {
            applied = ApplyConfigurationCore(candidate, differences);
        }
        catch (Exception exception) when (IsConfigurationRejection(exception))
        {
            string reason = DescribeConfigurationRejection(exception);
            throw new ConfigurationRejectedException($"{failureAction}: {reason}", reason);
        }

        if (applied)
        {
            var config = RequireConfig();
            DescribeCatalogReactions(
                previousReactions, GetReactions(), registry.ToArray(), config.GasRegistry.ToArray(), differences);
            string summary = $"Imported gas definitions from {catalogSource}.";
            Info(differences.Count == 0 ? summary : $"{summary} {string.Join(" ", differences)}");
        }
        else
        {
            Info($"Gas definitions already match {catalogSource}.");
        }

        string DescribeGas(int id) => id < registry.Count
            ? $"gas '{registry[id].Name}' (ID {id})"
            : $"unregistered gas ID {id}";
    }

    private static void DescribeCatalogReactions(
        IReadOnlyList<ReactionDefinition> before, IReadOnlyList<ReactionDefinition> after,
        IReadOnlyList<GasProperties> oldGases, IReadOnlyList<GasProperties> newGases, List<string> differences)
    {
        for (int index = 0; index < Math.Min(before.Count, after.Count); index++)
        {
            string changes = DescribeReactionChanges(before[index], after[index], oldGases, newGases);
            if (changes.Length != 0)
                differences.Add($"Reaction {index}. {changes}");
        }

        for (int index = after.Count; index < before.Count; index++)
            differences.Add($"Removed reaction {index} ({ReactionDefinitions.FormatEquation(before[index], oldGases)}).");

        for (int index = before.Count; index < after.Count; index++)
            differences.Add($"Added reaction {index} ({ReactionDefinitions.FormatEquation(after[index], newGases)}).");
    }
}
