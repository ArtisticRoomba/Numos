using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     Keeps each <see cref="AtmosSolverLayout" /> of the process, by name, and the default layout that a new
///     world starts with.
/// </summary>
/// <remarks>
///     <para>
///         The catalog is process-wide. All worlds and assemblies in the process share it. A solver package
///         registers its layouts from its module initializer, which runs the first time code in the assembly runs.
///         Numos registers no layout, so <see cref="AtmosWorld(Numos.CoreSim.AtmosConfig)" /> throws until a
///         package registers a default. The generated <c>NumosModule.EnsureRegistered()</c> of the assembly of a
///         package runs that initializer, so the call registers the layouts of the package. A package that registers
///         a default does so only when the catalog has none.
///     </para>
///     <para>
///         A host that must have its own default calls <see cref="SetDefault" /> after the packages register their
///         layouts. A default registered before a package loads also stays the default.
///     </para>
///     <para>
///         Registration does not check the stage names against <see cref="AtmosSolverCatalog" />, because the two
///         catalogs fill in the order that the module initializers run. A world examines the names when it installs
///         the layout. All members are thread-safe. The catalog does not remove entries.
///     </para>
/// </remarks>
[PublicAPI]
public static class AtmosSolverLayoutCatalog
{
    private static readonly Lock Gate = new();

    // Register replaces these collections and does not change them, so a lookup reads them without the gate.
    // Register writes the copies under the gate.
    private static Dictionary<string, AtmosSolverLayout> _byName = new(StringComparer.Ordinal);
    private static ReadOnlyCollection<string> _names = ReadOnlyCollection<string>.Empty;
    private static AtmosSolverLayout? _default;

    /// <summary>
    ///     Gets a snapshot of the names of all registered layouts, in ordinal order.
    /// </summary>
    public static IReadOnlyList<string> Names => Volatile.Read(ref _names);

    /// <summary>
    ///     Gets the layout that <see cref="AtmosWorld(Numos.CoreSim.AtmosConfig)" /> and
    ///     <see cref="AtmosWorldSolverPipeline.ResetToDefaults" /> install, or <see langword="null" /> when no package
    ///     registered one.
    /// </summary>
    public static AtmosSolverLayout? Default => Volatile.Read(ref _default);

    /// <summary>
    ///     Adds a layout under its <see cref="AtmosSolverLayout.Name" />.
    /// </summary>
    /// <param name="layout">The layout to add.</param>
    /// <param name="isDefault">
    ///     <see langword="true" /> to make new worlds start with this layout. A process has one default.
    /// </param>
    /// <remarks>
    ///     If you register a layout again with the same name and stages, the call does nothing, so two module
    ///     initializers can register it. A call that the catalog rejects changes nothing.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="layout" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A layout with the same name and different stages is registered, or <paramref name="isDefault" /> is
    ///     <see langword="true" /> and a different layout is the default. The message gives the names of the two
    ///     layouts. To replace the default, register the layout without <paramref name="isDefault" />. Then call
    ///     <see cref="SetDefault" />.
    /// </exception>
    public static void Register(AtmosSolverLayout layout, bool isDefault = false)
    {
        ArgumentNullException.ThrowIfNull(layout);

        lock (Gate)
        {
            if (_byName.TryGetValue(layout.Name, out AtmosSolverLayout? existing) && !existing.SameAs(layout))
            {
                throw new InvalidOperationException(
                    $"Solver layout '{layout.Name}' is already registered as [{string.Join(", ", existing.Stages)}] " +
                    $"and cannot be registered again as [{string.Join(", ", layout.Stages)}].");
            }

            if (isDefault && _default is { } current && !string.Equals(current.Name, layout.Name, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Solver layout '{current.Name}' is already the default, so '{layout.Name}' cannot be the default. " +
                    $"To replace the default, register '{layout.Name}' without isDefault and call " +
                    $"{nameof(AtmosSolverLayoutCatalog)}.{nameof(SetDefault)}.");
            }

            if (existing is null)
            {
                var byName = new Dictionary<string, AtmosSolverLayout>(_byName, StringComparer.Ordinal)
                {
                    { layout.Name, layout },
                };

                string[] names = [..byName.Keys];
                Array.Sort(names, StringComparer.Ordinal);
                Volatile.Write(ref _byName, byName);
                Volatile.Write(ref _names, Array.AsReadOnly(names));
                existing = layout;
            }

            if (isDefault)
                Volatile.Write(ref _default, existing);
        }
    }

    /// <summary>
    ///     Makes a registered layout the default that new worlds start with.
    /// </summary>
    /// <param name="name">The ordinal name of a registered layout.</param>
    /// <remarks>
    ///     <para>
    ///         Call this method from the host after the solver packages register their layouts, that is, after the
    ///         generated <c>NumosModule.EnsureRegistered()</c> of each package. A package makes its layout the default
    ///         only when the catalog has no default, so it does not replace yours.
    ///     </para>
    ///     <para>
    ///         Each world that you made before this call keeps its stages. The new default is applicable to worlds that
    ///         you make later and to <see cref="AtmosWorldSolverPipeline.ResetToDefaults" />.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     <code>
    ///     MySolvers.NumosModule.EnsureRegistered(); // the generated module of each solver assembly
    ///     AtmosSolverLayoutCatalog.Register(stationLayout);
    ///     AtmosSolverLayoutCatalog.SetDefault(stationLayout.Name);
    ///     </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    /// <exception cref="KeyNotFoundException">
    ///     The catalog has no layout with the name <paramref name="name" />.
    /// </exception>
    public static void SetDefault(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        lock (Gate)
        {
            if (!_byName.TryGetValue(name, out AtmosSolverLayout? layout))
            {
                throw new KeyNotFoundException(
                    $"No solver layout named '{name}' is registered. Register it with " +
                    $"{nameof(AtmosSolverLayoutCatalog)}.{nameof(Register)} before you make it the default.");
            }

            Volatile.Write(ref _default, layout);
        }
    }

    /// <summary>
    ///     Finds the layout registered under <paramref name="name" />.
    /// </summary>
    /// <param name="name">The ordinal layout name.</param>
    /// <param name="layout">The layout, or <see langword="null" /> when none is registered.</param>
    /// <returns><see langword="true" /> when a layout is registered under <paramref name="name" />.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name" /> is <see langword="null" />.</exception>
    public static bool TryGet(string name, [NotNullWhen(true)] out AtmosSolverLayout? layout)
    {
        ArgumentNullException.ThrowIfNull(name);

        return Volatile.Read(ref _byName).TryGetValue(name, out layout);
    }

    /// <summary>
    ///     Gets where a stage goes in a stage list when the caller gives no placement.
    /// </summary>
    /// <param name="stages">
    ///     The current stage names in execution order. The list does not hold <paramref name="name" />.
    /// </param>
    /// <param name="name">The ordinal name of the stage to insert.</param>
    /// <param name="preferredLayout">
    ///     The layout to try first, such as the layout that a world started with, or <see langword="null" /> to start
    ///     with <see cref="Default" />.
    /// </param>
    /// <returns>The index to insert the stage at, from 0 to the count of <paramref name="stages" />.</returns>
    /// <remarks>
    ///     <para>
    ///         The first layout that lists <paramref name="name" /> decides. The method tries
    ///         <paramref name="preferredLayout" />, then <see cref="Default" />, then every other registered layout in
    ///         the order of <see cref="Names" />. The stage goes directly after the nearest stage before it in that
    ///         layout that <paramref name="stages" /> holds. If there is no such stage, it goes directly before the
    ///         nearest one after it.
    ///     </para>
    ///     <para>
    ///         The stage goes last when no layout lists it, or when <paramref name="stages" /> holds none of the
    ///         other stages of the deciding layout. A later layout does not decide in that case.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="stages" /> or <paramref name="name" /> is <see langword="null" />.
    /// </exception>
    public static int GetInsertionIndex(IReadOnlyList<string> stages, string name, AtmosSolverLayout? preferredLayout = null)
    {
        ArgumentNullException.ThrowIfNull(stages);
        ArgumentNullException.ThrowIfNull(name);

        Dictionary<string, AtmosSolverLayout> byName;
        ReadOnlyCollection<string> names;
        AtmosSolverLayout? defaultLayout;
        lock (Gate)
        {
            byName = _byName;
            names = _names;
            defaultLayout = _default;
        }

        if (TryPlace(preferredLayout, stages, name, out int index) || TryPlace(defaultLayout, stages, name, out index))
            return index;

        foreach (string layoutName in names)
        {
            if (TryPlace(byName[layoutName], stages, name, out index))
                return index;
        }

        return stages.Count;
    }

    /// <returns>
    ///     <see langword="false" /> when <paramref name="layout" /> does not contain <paramref name="name" />.
    /// </returns>
    private static bool TryPlace(AtmosSolverLayout? layout, IReadOnlyList<string> stages, string name, out int index)
    {
        index = stages.Count;
        int position = layout is null ? -1 : IndexOf(layout.Stages, name);
        if (position < 0)
            return false;

        IReadOnlyList<string> order = layout!.Stages;
        for (int before = position - 1; before >= 0; before--)
        {
            int found = IndexOf(stages, order[before]);
            if (found >= 0)
            {
                index = found + 1;
                return true;
            }
        }

        for (int after = position + 1; after < order.Count; after++)
        {
            int found = IndexOf(stages, order[after]);
            if (found >= 0)
            {
                index = found;
                return true;
            }
        }

        return true;
    }

    private static int IndexOf(IReadOnlyList<string> stages, string name)
    {
        for (int index = 0; index < stages.Count; index++)
        {
            if (string.Equals(stages[index], name, StringComparison.Ordinal))
                return index;
        }

        return -1;
    }

    /// <summary>
    ///     Gets <see cref="Default" />, or throws when no package registered one.
    /// </summary>
    /// <exception cref="InvalidOperationException">No default layout is registered.</exception>
    internal static AtmosSolverLayout RequireDefault()
    {
        return Default ?? throw new InvalidOperationException(
            "No default solver layout is registered. Before you create a world, call the generated " +
            "NumosModule.EnsureRegistered() of the assembly that registers the layouts, or pass a layout to the " +
            "world constructor.");
    }

    /// <summary>
    ///     Makes a snapshot of all entries and the default, so that a test can set them back with
    ///     <see cref="Restore" />.
    /// </summary>
    internal static Snapshot Save()
    {
        lock (Gate)
            return new Snapshot(_byName, _names, _default);
    }

    /// <summary>
    ///     Sets the entries and the default back to those of <paramref name="snapshot" />, so that no layout from a
    ///     test stays in the catalog.
    /// </summary>
    /// <remarks>
    ///     A <paramref name="snapshot" /> with a <see langword="null" /> default lets a test register a default as if
    ///     no package registered a default.
    /// </remarks>
    internal static void Restore(Snapshot snapshot)
    {
        lock (Gate)
        {
            Volatile.Write(ref _byName, snapshot.ByName);
            Volatile.Write(ref _names, snapshot.Names);
            Volatile.Write(ref _default, snapshot.Default);
        }
    }

    /// <summary>
    ///     The state of the catalog at one time. Register replaces the dictionary and the list and does not change
    ///     them, so a snapshot stays correct.
    /// </summary>
    internal readonly record struct Snapshot(
        Dictionary<string, AtmosSolverLayout> ByName,
        ReadOnlyCollection<string> Names,
        AtmosSolverLayout? Default);
}
