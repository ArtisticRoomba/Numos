using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     Gives a name to an ordered list of stages that a world can start with or reset to.
/// </summary>
/// <remarks>
///     <para>
///         A layout holds names only. When the world installs the layout, it makes each stage from its
///         <see cref="AtmosSolverCatalog" /> entry, so each name must have a catalog entry at that time. Each stage
///         starts enabled at its default interval.
///     </para>
///     <para>
///         A solver package registers its layouts in <see cref="AtmosSolverLayoutCatalog" />. Checkpoints and
///         recordings do not store the layout. The world records the stage list that the layout made.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     var thermalOnly = new AtmosSolverLayout(
///         "my-mod/thermal-only",
///         ["my-mod/heat", "my-mod/heat-boundary"]);
///     using var world = new AtmosWorld(config, thermalOnly);
///     </code>
/// </example>
[PublicAPI]
public sealed class AtmosSolverLayout
{
    /// <summary>
    ///     Makes a layout.
    /// </summary>
    /// <param name="name">
    ///     The layout name, the key in <see cref="AtmosSolverLayoutCatalog" />. Put a namespace prefix on it
    ///     (for example <c>my-mod/thermal-only</c>).
    /// </param>
    /// <param name="stages">The stage names in execution order. The layout keeps a copy.</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="name" /> or a stage name is null, empty, or whitespace. Or <paramref name="stages" /> is
    ///     empty or contains a stage name two times.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="stages" /> is <see langword="null" />.</exception>
    public AtmosSolverLayout(string name, IEnumerable<string> stages)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(stages);

        string[] copy = [..stages];
        if (copy.Length == 0)
            throw new ArgumentException($"Layout '{name}' has no stages.", nameof(stages));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string stage in copy)
        {
            if (string.IsNullOrWhiteSpace(stage))
                throw new ArgumentException($"Layout '{name}' has a blank stage name.", nameof(stages));

            if (!seen.Add(stage))
                throw new ArgumentException($"Layout '{name}' names stage '{stage}' twice.", nameof(stages));
        }

        Name = name;
        Stages = Array.AsReadOnly(copy);
    }

    /// <summary>
    ///     Gets the layout name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    ///     Gets the stage names in execution order.
    /// </summary>
    public IReadOnlyList<string> Stages { get; }

    /// <summary>
    ///     Returns the layout name and its stage names.
    /// </summary>
    public override string ToString()
    {
        return $"{Name}: {string.Join(", ", Stages)}";
    }

    /// <summary>
    ///     Gets <see langword="true" /> if <paramref name="other" /> has the same name and the same stages in the
    ///     same order.
    /// </summary>
    internal bool SameAs(AtmosSolverLayout other)
    {
        return string.Equals(Name, other.Name, StringComparison.Ordinal) &&
               Stages.SequenceEqual(other.Stages, StringComparer.Ordinal);
    }
}
