using System.Collections;
using Numos.CoreSim.State;

namespace Numos.CoreSim;

/// <summary>
///     Read-only view over a set of registered gases, supporting indexing, enumeration,
///     and name-to-index lookups.
/// </summary>
public interface IGasRegistry : IEnumerable<GasProperties>
{
    /// <summary>
    ///     Gets the number of registered gases.
    /// </summary>
    int Count { get; }

    /// <summary>
    ///     Gets the gas at an index. The index is the gas ID used by chunks and solvers.
    /// </summary>
    /// <param name="index">The gas ID, from zero through <see cref="Count" /> minus one.</param>
    GasProperties this[int index] { get; }

    /// <summary>
    ///     Resolves a gas name to its index.
    /// </summary>
    /// <param name="gasId">The gas's <see cref="GasProperties.Name" />, compared ordinally.</param>
    /// <returns>The gas ID.</returns>
    /// <exception cref="KeyNotFoundException">Thrown if no gas with the given name is registered.</exception>
    int GasIdToIndex(string gasId);

    /// <summary>
    ///     Resolves a gas name to its index without throwing.
    /// </summary>
    /// <param name="gasName">The gas's <see cref="GasProperties.Name" />, compared ordinally.</param>
    /// <param name="gasIndex">The gas ID, or -1 when no gas has the name.</param>
    /// <returns><see langword="true" /> when a gas with the name is registered.</returns>
    /// <remarks>
    ///     Use it where a missing gas is an expected case, such as a solver setting that names a gas the host may not
    ///     register. <see cref="GasIdToIndex" /> gives the same index for every name this method finds.
    /// </remarks>
    bool TryGetGasIndex(string gasName, out int gasIndex);

    /// <summary>
    ///     Checks the registry for duplicate gas names.
    /// </summary>
    /// <exception cref="InvalidOperationException">Two or more gases share a name.</exception>
    void ValidateGasRegistry();

    /// <summary>
    ///     Gets the component of type <typeparamref name="T" /> attached to a gas.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <param name="gasId">The gas ID. An ID that is not in the registry has no components.</param>
    /// <param name="component">The component, or <see langword="default" /> when the gas has none.</param>
    /// <returns><see langword="true" /> if the gas has a <typeparamref name="T" />.</returns>
    /// <remarks>
    ///     A solver that reads a component in each run must use the column from
    ///     <see cref="AtmosConfigSnapshot.GetGasComponents{T}" />, because a column read is an array lookup.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     The gas holds a different type with the key of <typeparamref name="T" />.
    /// </exception>
    bool TryGetComponent<T>(int gasId, out T component) where T : struct, IGasComponent<T>;

    /// <summary>
    ///     Gets all components attached to a gas, in ordinal key order.
    /// </summary>
    /// <param name="gasId">The gas ID.</param>
    /// <returns>The components. The list does not change when the registry changes.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is not in the registry.</exception>
    IReadOnlyList<GasComponentEntry> GetComponents(int gasId);
}

/// <summary>
///     Owns the list of gases registered to the sim, enforcing unique names and providing
///     name-to-index lookups via <see cref="GasIdToIndex" />.
/// </summary>
/// <remarks>
///     Each gas can also hold gas components, a maximum of one for each key (see <see cref="GasComponentAttribute" />).
/// </remarks>
public sealed class GasRegistry : IGasRegistry
{
    private readonly List<GasProperties> _gases = [];
    private readonly Dictionary<string, int> _idMap = [];

    // The index is the gas ID, as in _gases. A null entry shows that the gas has no components. This class does not
    // change an array after it stores it, so other registries can use the same array.
    private readonly List<GasComponentEntry[]?> _components = [];

    /// <summary>
    ///     Makes an empty registry.
    /// </summary>
    public GasRegistry()
    {
    }

    /// <summary>
    ///     Copies the gases and their components from <paramref name="source" />. Each gas keeps its gas ID.
    /// </summary>
    /// <param name="source">The registry to copy.</param>
    /// <remarks>
    ///     Use this constructor when you copy a registry. A loop that adds each <see cref="GasProperties" /> of
    ///     <paramref name="source" /> does not copy the components.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="source" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Two gases in <paramref name="source" /> have the same name.
    /// </exception>
    public GasRegistry(IGasRegistry source)
    {
        ArgumentNullException.ThrowIfNull(source);
        for (int gasId = 0; gasId < source.Count; gasId++)
        {
            Add(source[gasId]);
            _components[gasId] = GasComponentEntries.Copy(source.GetComponents(gasId));
        }
    }

    /// <inheritdoc />
    public int Count => _gases.Count;

    /// <inheritdoc />
    public GasProperties this[int index] => _gases[index];

    /// <inheritdoc />
    public int GasIdToIndex(string gasId)
    {
        if (_idMap.TryGetValue(gasId, out int index))
            return index;

        throw new KeyNotFoundException($"No gas registered with id '{gasId}'.");
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="gasName" /> is <see langword="null" />.</exception>
    public bool TryGetGasIndex(string gasName, out int gasIndex)
    {
        ArgumentNullException.ThrowIfNull(gasName);
        if (_idMap.TryGetValue(gasName, out gasIndex))
            return true;

        gasIndex = -1;
        return false;
    }

    /// <inheritdoc />
    public void ValidateGasRegistry()
    {
        List<string> duplicates = _gases
            .GroupBy(g => g.Name)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicates.Count > 0)
            throw new InvalidOperationException($"Duplicate gas names found: {string.Join(", ", duplicates)}");
    }

    /// <inheritdoc />
    public bool TryGetComponent<T>(int gasId, out T component) where T : struct, IGasComponent<T>
    {
        GasComponentEntry[]? entries = (uint)gasId < (uint)_components.Count ? _components[gasId] : null;
        return GasComponentEntries.TryGet(entries, out component);
    }

    /// <inheritdoc />
    public IReadOnlyList<GasComponentEntry> GetComponents(int gasId)
    {
        return GasComponentEntries.AsView(_components[gasId]);
    }

    /// <summary>
    ///     Attaches a component to a gas. The component replaces the component of the same type that the gas holds.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <param name="gasId">The gas ID.</param>
    /// <param name="component">The component. Numos stores it as given and does not validate it.</param>
    /// <remarks>
    ///     The component has an effect after the host applies the configuration, as other registry edits do.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is not in the registry.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The gas holds a different type with the key of <typeparamref name="T" />.
    /// </exception>
    public void SetComponent<T>(int gasId, T component) where T : struct, IGasComponent<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(gasId, _gases.Count);
        _components[gasId] = GasComponentEntries.With(_components[gasId], new GasComponentEntry<T>(component));
    }

    /// <summary>
    ///     Attaches a component entry to a gas. The entry replaces the component with the same key that the gas holds.
    /// </summary>
    /// <param name="gasId">The gas ID.</param>
    /// <param name="entry">
    ///     The entry, from <see cref="GasComponentEntry.Create{T}" /> or from <see cref="IGasRegistry.GetComponents" />
    ///     of a registry. Entries are immutable, so registries can use the same entry.
    /// </param>
    /// <remarks>
    ///     Use this overload when you do not know the component type at compile time. An example is a tool that builds
    ///     a list of components for a new gas. It does the same as <see cref="SetComponent{T}(int, T)" />.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is not in the registry.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The gas holds a different type with the key of <paramref name="entry" />.
    /// </exception>
    public void SetComponent(int gasId, GasComponentEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(gasId, _gases.Count);
        _components[gasId] = GasComponentEntries.With(_components[gasId], entry);
    }

    /// <summary>
    ///     Removes the component of type <typeparamref name="T" /> from a gas.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <param name="gasId">The gas ID.</param>
    /// <returns><see langword="true" /> if the gas held a <typeparamref name="T" />.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is not in the registry.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The gas holds a different type with the key of <typeparamref name="T" />.
    /// </exception>
    public bool RemoveComponent<T>(int gasId) where T : struct, IGasComponent<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(gasId, _gases.Count);
        if (!GasComponentEntries.TryGet<T>(_components[gasId], out _))
            return false;

        _components[gasId] = GasComponentEntries.Without(_components[gasId]!, GasComponentEntry<T>.KeyOf());
        return true;
    }

    /// <summary>
    ///     Removes the component with a key from a gas.
    /// </summary>
    /// <param name="gasId">The gas ID.</param>
    /// <param name="key">The component key, compared ordinally.</param>
    /// <returns><see langword="true" /> if the gas held a component with <paramref name="key" />.</returns>
    /// <remarks>
    ///     Use this overload when you do not know the component type at compile time, as a tool that shows components
    ///     by key does. It does the same as <see cref="RemoveComponent{T}(int)" />.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="gasId" /> is not in the registry.</exception>
    public bool RemoveComponent(int gasId, string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(gasId, _gases.Count);
        GasComponentEntry[]? entries = _components[gasId];
        if (entries is null || !entries.Any(entry => entry.Key == key))
            return false;

        _components[gasId] = GasComponentEntries.Without(entries, key);
        return true;
    }

    /// <summary>
    ///     Appends a component that a reader decoded. The reader makes sure that the key order is correct.
    /// </summary>
    internal void AppendLoadedComponent(int gasId, GasComponentEntry entry)
    {
        GasComponentEntry[]? entries = _components[gasId];
        _components[gasId] = entries is null ? [entry] : [.. entries, entry];
    }

    /// <summary>
    ///     Enumerates gases in gas-ID order.
    /// </summary>
    public IEnumerator<GasProperties> GetEnumerator()
    {
        return _gases.GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }

    /// <summary>
    ///     Registers a gas with the next gas ID. The gas starts with no components.
    /// </summary>
    /// <param name="gas">The gas to register.</param>
    /// <exception cref="InvalidOperationException">A gas with this name is already registered.</exception>
    public void Add(GasProperties gas)
    {
        // Gases with a null name skip the uniqueness check and can't be looked up by name. Tests only.
        if (gas.Name != null)
        {
            if (_idMap.ContainsKey(gas.Name))
                throw new InvalidOperationException($"A gas named '{gas.Name}' is already registered.");

            _idMap[gas.Name] = _gases.Count;
        }

        _gases.Add(gas);
        _components.Add(null);
    }

    /// <summary>
    ///     Removes the gas at the given index, with its components.
    /// </summary>
    /// <param name="index">The gas ID to remove.</param>
    /// <remarks>
    ///     The ID of each later gas, with its components, decreases by one, so IDs from before the removal are not
    ///     correct.
    /// </remarks>
    public void RemoveAt(int index)
    {
        string removedName = _gases[index].Name;
        _gases.RemoveAt(index);
        _components.RemoveAt(index);
        _idMap.Remove(removedName);

        // Every gas after the removed one shifted down by one, so rebuild rather than patch in place.
        for (int i = index; i < _gases.Count; i++)
            _idMap[_gases[i].Name] = i;
    }

    /// <summary>
    ///     Replaces the gas at the given index. The gas keeps its gas ID and its components.
    /// </summary>
    /// <param name="index">The gas ID to replace.</param>
    /// <param name="gas">The new properties.</param>
    /// <exception cref="InvalidOperationException">
    ///     Thrown if <paramref name="gas" />'s name is already used by a different gas in the registry.
    /// </exception>
    public void Replace(int index, GasProperties gas)
    {
        string oldName = _gases[index].Name;

        if (gas.Name != oldName && _idMap.ContainsKey(gas.Name))
            throw new InvalidOperationException($"A gas named '{gas.Name}' is already registered.");

        _gases[index] = gas;

        if (gas.Name != oldName)
        {
            _idMap.Remove(oldName);
            _idMap[gas.Name] = index;
        }
    }
}

/// <summary>
///     Immutable point-in-time copy of an <see cref="IGasRegistry" />. Exposes indexing,
///     enumeration, and <see cref="GasIdToIndex" />, but no way to add or remove gases.
/// </summary>
public sealed class GasRegistrySnapshot : IGasRegistry
{
    private readonly GasProperties[] _gases;
    private readonly GasComponentEntry[]?[] _components;
    private readonly IReadOnlyList<GasComponentEntry>[] _componentViews;
    private readonly Dictionary<string, int> _idMap;

    /// <summary>
    ///     Copies the gases and their components from <paramref name="source" />.
    /// </summary>
    /// <param name="source">The registry to copy.</param>
    /// <remarks>This method does not reject duplicate names. Call <see cref="ValidateGasRegistry" /> to check.</remarks>
    public GasRegistrySnapshot(IGasRegistry source)
    {
        _gases = source.ToArray();
        _components = new GasComponentEntry[]?[_gases.Length];
        _componentViews = new IReadOnlyList<GasComponentEntry>[_gases.Length];
        for (int gasId = 0; gasId < _components.Length; gasId++)
        {
            _components[gasId] = GasComponentEntries.Copy(source.GetComponents(gasId));
            _componentViews[gasId] = GasComponentEntries.AsView(_components[gasId]);
        }

        _idMap = new Dictionary<string, int>(_gases.Length);
        for (int i = 0; i < _gases.Length; i++)
        {
            if (_gases[i].Name != null)
                _idMap[_gases[i].Name] = i;
        }
    }

    /// <inheritdoc />
    public int Count => _gases.Length;

    /// <inheritdoc />
    public GasProperties this[int index] => _gases[index];

    /// <inheritdoc />
    public int GasIdToIndex(string gasId)
    {
        if (_idMap.TryGetValue(gasId, out int index))
            return index;

        throw new KeyNotFoundException($"No gas registered with id '{gasId}'.");
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException"><paramref name="gasName" /> is <see langword="null" />.</exception>
    public bool TryGetGasIndex(string gasName, out int gasIndex)
    {
        ArgumentNullException.ThrowIfNull(gasName);
        if (_idMap.TryGetValue(gasName, out gasIndex))
            return true;

        gasIndex = -1;
        return false;
    }

    /// <inheritdoc />
    public void ValidateGasRegistry()
    {
        List<string> duplicates = _gases
            .GroupBy(g => g.Name)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        if (duplicates.Count > 0)
            throw new InvalidOperationException($"Duplicate gas names found: {string.Join(", ", duplicates)}");
    }

    /// <inheritdoc />
    public bool TryGetComponent<T>(int gasId, out T component) where T : struct, IGasComponent<T>
    {
        GasComponentEntry[]? entries = (uint)gasId < (uint)_components.Length ? _components[gasId] : null;
        return GasComponentEntries.TryGet(entries, out component);
    }

    /// <inheritdoc />
    public IReadOnlyList<GasComponentEntry> GetComponents(int gasId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(gasId);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(gasId, _components.Length);
        return _componentViews[gasId];
    }

    /// <summary>
    ///     Enumerates gases in gas-ID order.
    /// </summary>
    public IEnumerator<GasProperties> GetEnumerator()
    {
        return ((IEnumerable<GasProperties>)_gases).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }
}
/// <summary>
///     Finds and changes the per-gas component arrays. This class keeps each array in ordinal key order and makes a new
///     array for each change.
/// </summary>
internal static class GasComponentEntries
{
    private static readonly IReadOnlyList<GasComponentEntry> None = Array.AsReadOnly(new GasComponentEntry[0]);

    public static IReadOnlyList<GasComponentEntry> AsView(GasComponentEntry[]? entries)
    {
        return entries is null ? None : Array.AsReadOnly(entries);
    }

    public static GasComponentEntry[]? Copy(IReadOnlyList<GasComponentEntry> source)
    {
        return source.Count == 0 ? null : [.. source];
    }

    /// <exception cref="InvalidOperationException">The array holds a different type with the key.</exception>
    public static bool TryGet<T>(GasComponentEntry[]? entries, out T component) where T : struct, IGasComponent<T>
    {
        int index = IndexOf(entries, GasComponentEntry<T>.KeyOf());
        if (index < 0)
        {
            component = default;
            return false;
        }

        if (entries![index] is not GasComponentEntry<T> typed)
            throw Mismatch(entries[index], typeof(T));

        component = typed.Component;
        return true;
    }

    /// <exception cref="InvalidOperationException">The array holds a different type with the key.</exception>
    public static GasComponentEntry[] With(GasComponentEntry[]? entries, GasComponentEntry entry)
    {
        int index = IndexOf(entries, entry.Key);
        if (index >= 0)
        {
            if (entries![index].ComponentType != entry.ComponentType)
                throw Mismatch(entries[index], entry.ComponentType);

            GasComponentEntry[] replaced = [.. entries];
            replaced[index] = entry;
            return replaced;
        }

        if (entries is null)
            return [entry];

        int insert = ~index;
        return [.. entries.AsSpan(0, insert), entry, .. entries.AsSpan(insert)];
    }

    public static GasComponentEntry[]? Without(GasComponentEntry[] entries, string key)
    {
        int index = IndexOf(entries, key);
        if (entries.Length == 1)
            return null;

        return [.. entries.AsSpan(0, index), .. entries.AsSpan(index + 1)];
    }

    /// <returns>The index of <paramref name="key" />, or the bitwise complement of the index where it goes.</returns>
    private static int IndexOf(GasComponentEntry[]? entries, string key)
    {
        if (entries is null)
            return ~0;

        int low = 0;
        int high = entries.Length - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int order = string.CompareOrdinal(entries[middle].Key, key);
            if (order == 0)
                return middle;

            if (order < 0)
                low = middle + 1;
            else
                high = middle - 1;
        }

        return ~low;
    }

    private static InvalidOperationException Mismatch(GasComponentEntry held, Type requested)
    {
        return new InvalidOperationException(
            $"The gas holds {held.ComponentType} under key '{held.Key}', not {requested}.");
    }
}
