using Numos.API;

namespace Numos.Workbench;

/// <summary>
///     Pure list logic behind a solver pipeline editor.
/// </summary>
/// <remarks>
///     Each edit method gets the current <see cref="AtmosWorldSolverPipeline.Steps" /> and returns the full
///     requested layout, or <see langword="null" /> when the edit does nothing. Give the result to
///     <see cref="WorkbenchSession.SetSolverLayout" />, which records one operation.
/// </remarks>
public static class SolverPipelineEditor
{
    /// <summary>
    ///     Returns the layout with the stage at <paramref name="index" /> moved one place earlier.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <param name="index">The stage to move.</param>
    /// <returns>The new layout, or <see langword="null" /> when the stage is first or the index is out of range.</returns>
    public static IReadOnlyList<AtmosWorldSolverLayoutEntry>? MoveUp(IReadOnlyList<AtmosWorldSolverStep> steps, int index)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return Swap(steps, index - 1, index);
    }

    /// <summary>
    ///     Returns the layout with the stage at <paramref name="index" /> moved one place later.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <param name="index">The stage to move.</param>
    /// <returns>The new layout, or <see langword="null" /> when the stage is last or the index is out of range.</returns>
    public static IReadOnlyList<AtmosWorldSolverLayoutEntry>? MoveDown(IReadOnlyList<AtmosWorldSolverStep> steps, int index)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return Swap(steps, index, index + 1);
    }

    /// <summary>
    ///     Returns the layout without the catalog stage at <paramref name="index" />.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <param name="index">The stage to remove.</param>
    /// <returns>
    ///     The new layout, or <see langword="null" /> when the index is out of range or the stage is a host stage.
    /// </returns>
    /// <remarks>
    ///     A stage registered with <c>AtmosWorldSolverPipeline.Register</c> must stay in the layout.
    /// </remarks>
    public static IReadOnlyList<AtmosWorldSolverLayoutEntry>? Remove(IReadOnlyList<AtmosWorldSolverStep> steps, int index)
    {
        ArgumentNullException.ThrowIfNull(steps);
        if ((uint)index >= (uint)steps.Count || !IsCatalogStage(steps[index]))
            return null;

        List<AtmosWorldSolverLayoutEntry> result = ToLayout(steps);
        result.RemoveAt(index);
        return result;
    }

    /// <summary>
    ///     Lists the <see cref="AtmosSolverCatalog" /> solvers that the pipeline does not contain, in the catalog's
    ///     order.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <returns>The names to give to <see cref="Add" /> or <see cref="WorkbenchSession.AddSolver" />.</returns>
    public static IReadOnlyList<string> GetAddableStages(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        return AtmosSolverCatalog.Names
            .Where(name => steps.All(step => step.Name != name))
            .ToArray();
    }

    /// <summary>
    ///     Lists the <see cref="AtmosSolverCatalog" /> solvers that the pipeline does not contain and that no
    ///     <see cref="AtmosSolverLayoutCatalog" /> layout lists, in the catalog's order.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <returns>Names to pass to <see cref="WorkbenchSession.AddSolver" />.</returns>
    public static IReadOnlyList<string> GetAddableCatalogSolvers(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        return GetAddableCatalogSolvers(steps, AtmosSolverCatalog.Names);
    }

    /// <summary>
    ///     Lists the names of <paramref name="catalog" /> that the pipeline does not contain and that no
    ///     <see cref="AtmosSolverLayoutCatalog" /> layout lists, in the catalog's order.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <param name="catalog">Catalog stage names, such as a snapshot of <see cref="AtmosSolverCatalog.Names" />.</param>
    public static IReadOnlyList<string> GetAddableCatalogSolvers(
        IReadOnlyList<AtmosWorldSolverStep> steps,
        IReadOnlyList<string> catalog)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(catalog);
        var layoutStages = new HashSet<string>(StringComparer.Ordinal);
        foreach (string layoutName in AtmosSolverLayoutCatalog.Names)
        {
            if (AtmosSolverLayoutCatalog.TryGet(layoutName, out var layout))
                layoutStages.UnionWith(layout.Stages);
        }

        return catalog
            .Where(name => !layoutStages.Contains(name) && steps.All(step => step.Name != name))
            .ToArray();
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a stage holds a solver from <see cref="AtmosSolverCatalog" />, so that
    ///     <see cref="Remove" /> and <see cref="WorkbenchSession.RemoveSolver" /> can remove it. The Numos stages are
    ///     catalog stages.
    /// </summary>
    /// <param name="step">A stage of the pipeline.</param>
    public static bool IsCatalogStage(AtmosWorldSolverStep step)
    {
        return step.Kind == AtmosWorldSolverKind.Catalog;
    }

    /// <summary>
    ///     Returns the layout with an enabled <see cref="AtmosSolverCatalog" /> stage added at its layout position.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <param name="name">A stage name from <see cref="AtmosSolverCatalog" />.</param>
    /// <param name="preferredLayout">
    ///     The name of the layout that the method uses first to find the position of the stage, such as
    ///     <see cref="WorkbenchSession.LayoutName" />, or <see langword="null" />. A name that the catalog does not
    ///     hold counts as <see langword="null" />.
    /// </param>
    /// <returns>
    ///     The new layout, or <see langword="null" /> when the name is not in the catalog or the steps contain it.
    /// </returns>
    /// <remarks>
    ///     <see cref="AtmosSolverLayoutCatalog.GetInsertionIndex" /> selects the position. It tries
    ///     <paramref name="preferredLayout" /> first, then <see cref="AtmosSolverLayoutCatalog.Default" />.
    ///     <see cref="AtmosWorldSolverPipeline.Add(string, string?, string?, int)" /> uses the same rule, with the own
    ///     layout of the world as the preferred one.
    /// </remarks>
    public static IReadOnlyList<AtmosWorldSolverLayoutEntry>? Add(
        IReadOnlyList<AtmosWorldSolverStep> steps, string name, string? preferredLayout = null)
    {
        ArgumentNullException.ThrowIfNull(steps);
        ArgumentNullException.ThrowIfNull(name);
        if (!AtmosSolverCatalog.TryGet(name, out _) || steps.Any(step => step.Name == name))
            return null;

        List<AtmosWorldSolverLayoutEntry> result = ToLayout(steps);
        string[] names = new string[steps.Count];
        for (int index = 0; index < names.Length; index++)
            names[index] = steps[index].Name;

        AtmosSolverLayout? preferred = null;
        if (preferredLayout != null)
            AtmosSolverLayoutCatalog.TryGet(preferredLayout, out preferred);

        result.Insert(
            AtmosSolverLayoutCatalog.GetInsertionIndex(names, name, preferred),
            new AtmosWorldSolverLayoutEntry(name, true));

        return result;
    }

    /// <summary>
    ///     Lists the pipeline problems that a stage list can show. The order of the stages does not cause a warning.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    /// <returns>One sentence for each problem, or an empty list.</returns>
    /// <remarks>
    ///     <para>
    ///         A disabled stage does not run, so the checks count only enabled stages. A catalog stage must have the
    ///         interval of the enabled stage that its <see cref="AtmosSolverDescriptor.SharesIntervalWith" />
    ///         identifies. A host stage with a catalog name runs its own code, so the descriptor of that name is not
    ///         applicable to it.
    ///     </para>
    ///     <para>
    ///         The transport checks come from <see cref="NumosToolDefaults" /> and run only when the list holds one of
    ///         the transport stages that it knows, enabled or not. A list without one can move gas with a stage that
    ///         the checks do not know.
    ///     </para>
    /// </remarks>
    public static IReadOnlyList<string> GetWarnings(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var warnings = new List<string>();
        NumosToolDefaults.AddTransportWarnings(steps, warnings);
        foreach (var consumer in steps)
            WarnOnMismatch(steps, consumer, warnings);

        return warnings;
    }

    private static void WarnOnMismatch(
        IReadOnlyList<AtmosWorldSolverStep> steps,
        AtmosWorldSolverStep consumer,
        List<string> warnings)
    {
        if (!consumer.IsEnabled ||
            consumer.Kind != AtmosWorldSolverKind.Catalog ||
            !AtmosSolverCatalog.TryGet(consumer.Name, out var descriptor) ||
            descriptor.SharesIntervalWith is not { } producer)
        {
            return;
        }

        var first = steps.FirstOrDefault(step => step.Name == producer && step.IsEnabled);
        if (first.Name != null && first.Interval != consumer.Interval)
        {
            warnings.Add(
                $"The interval for '{producer}' is {TickCount(first.Interval)} and for '{consumer.Name}' it is " +
                $"{TickCount(consumer.Interval)}. Set both to the same interval.");
        }
    }

    /// <summary>
    ///     Returns a one-line description of a stage.
    /// </summary>
    /// <param name="name">A stage name.</param>
    /// <returns>
    ///     The <see cref="AtmosSolverDescriptor.Description" /> of an <see cref="AtmosSolverCatalog" /> solver, a
    ///     generic line for a catalog solver without one, or a generic line for any other name.
    /// </returns>
    public static string Describe(string name)
    {
        if (!AtmosSolverCatalog.TryGet(name, out var descriptor))
            return "Added by the host.";

        return descriptor.Description ?? "From a loaded assembly.";
    }

    private static IReadOnlyList<AtmosWorldSolverLayoutEntry>? Swap(
        IReadOnlyList<AtmosWorldSolverStep> steps,
        int first,
        int second)
    {
        if (first < 0 || second >= steps.Count)
            return null;

        List<AtmosWorldSolverLayoutEntry> result = ToLayout(steps);
        (result[first], result[second]) = (result[second], result[first]);
        return result;
    }

    /// <summary>
    ///     Copies the name, enabled flag, and interval of each stage into a new editable layout.
    /// </summary>
    /// <param name="steps">The current stages in execution order.</param>
    internal static List<AtmosWorldSolverLayoutEntry> ToLayout(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        var result = new List<AtmosWorldSolverLayoutEntry>(steps.Count + 1);
        foreach (var step in steps)
            result.Add(new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled, step.Interval));

        return result;
    }

    internal static string DescribeChanges(
        IReadOnlyList<AtmosWorldSolverStep> before, IReadOnlyList<AtmosWorldSolverStep> after)
    {
        var oldByName = before.ToDictionary(static stage => stage.Name, StringComparer.Ordinal);
        var newNames = after.Select(static stage => stage.Name).ToHashSet(StringComparer.Ordinal);
        var changes = new List<string>();
        foreach (var stage in before)
        {
            if (!newNames.Contains(stage.Name))
                changes.Add($"Removed '{stage.Name}'.");
        }

        for (int index = 0; index < after.Count; index++)
        {
            var stage = after[index];
            if (!oldByName.TryGetValue(stage.Name, out var old))
            {
                changes.Add(DescribeAddition(stage, index));
                continue;
            }

            if (stage.IsEnabled != old.IsEnabled)
                changes.Add($"{(stage.IsEnabled ? "Enabled" : "Disabled")} '{stage.Name}'.");
            if (stage.Interval != old.Interval)
                changes.Add(DescribeInterval(stage.Name, old.Interval, stage.Interval));
        }

        string[] oldOrder = before.Where(stage => newNames.Contains(stage.Name)).Select(static stage => stage.Name).ToArray();
        string[] newOrder = after.Where(stage => oldByName.ContainsKey(stage.Name)).Select(static stage => stage.Name).ToArray();
        if (!oldOrder.SequenceEqual(newOrder))
        {
            int first = 0;
            while (oldOrder[first] == newOrder[first])
                first++;

            int last = oldOrder.Length - 1;
            while (oldOrder[last] == newOrder[last])
                last--;

            changes.Add(last == first + 1
                ? $"Reordered '{newOrder[first]}' to come before '{newOrder[last]}'."
                : $"New order for existing stages: {string.Join(", ", newOrder.Select(static name => $"'{name}'"))}.");
        }

        return string.Join(" ", changes);
    }

    internal static string DescribeAddition(AtmosWorldSolverStep stage, int index)
    {
        string state = stage.IsEnabled ? "enabled" : "disabled";
        return $"Added '{stage.Name}' at position {index + 1} ({state}, interval {TickCount(stage.Interval)}).";
    }

    internal static string DescribeInterval(string name, int before, int after)
    {
        return $"Changed the interval for '{name}' from {TickCount(before)} to {TickCount(after)}.";
    }

    internal static string TickCount(int ticks) => ticks == 1 ? "1 tick" : $"{ticks} ticks";
}
