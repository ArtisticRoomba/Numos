namespace Numos.API;

/// <summary>
///     Transient scratch for one mixture transaction.
/// </summary>
/// <remarks>
///     A transaction captures the mixtures it touches into instances, computes the result, validates it, and writes it
///     back as an atomic replacement. Neither the pool nor the kernel stores this type.
/// </remarks>
internal sealed class GasMixtureState
{
    /// <summary>
    ///     Initializes an empty mixture with the supplied container volume and temperature.
    /// </summary>
    internal GasMixtureState(float volume, float temperature)
    {
        Volume = volume;
        Temperature = temperature;
    }

    /// <summary>
    ///     Gets or sets the container volume in cubic metres.
    /// </summary>
    internal float Volume { get; set; }

    /// <summary>
    ///     Gets or sets the bulk temperature in kelvins.
    /// </summary>
    internal float Temperature { get; set; }

    /// <summary>
    ///     Maps each gas identifier to its positive quantity in moles, from the lowest gas ID to the highest.
    /// </summary>
    internal GasMoleList Moles { get; } = new();

    /// <summary>
    ///     Gets the number of gas species that currently have an entry in <see cref="Moles" />.
    /// </summary>
    internal int ActiveGasCount => Moles.Count;

    /// <summary>
    ///     Gets the total that the captured mixture's own <see cref="IGasMixture.TotalMoles" /> reported.
    /// </summary>
    /// <remarks>
    ///     The storage sums its channels in page order, and <see cref="TotalMoles" /> sums in gas-ID order. The two can
    ///     differ in the last bit. A ratio taken from a caller's amount must use this value, so that an amount equal to
    ///     the mixture's <see cref="IGasMixture.TotalMoles" /> removes everything. Zero for a state that was not
    ///     captured.
    /// </remarks>
    internal float CapturedTotalMoles { get; init; }

    /// <summary>
    ///     Gets the pressure that the captured mixture's own <see cref="IGasMixture.Pressure" /> reported.
    /// </summary>
    internal float CapturedPressure { get; init; }

    /// <summary>
    ///     Gets the sum of the amounts of all gas species, in gas-ID order.
    /// </summary>
    internal float TotalMoles
    {
        get
        {
            float total = 0f;
            foreach ((_, float moles) in Moles)
                total += moles;

            return total;
        }
    }

    /// <summary>
    ///     Creates a deep copy suitable for transactional mutation without changing this instance.
    /// </summary>
    internal GasMixtureState Clone()
    {
        var clone = new GasMixtureState(Volume, Temperature);
        foreach ((int gasId, float moles) in Moles)
            clone.Moles.Add(gasId, moles);

        return clone;
    }

    /// <summary>
    ///     Materializes the ordered gas map for transfer to the kernel's voxel representation.
    /// </summary>
    internal KeyValuePair<int, float>[] ToGasArray()
    {
        var gases = new KeyValuePair<int, float>[Moles.Count];
        int index = 0;
        foreach (KeyValuePair<int, float> gas in Moles)
            gases[index++] = gas;

        return gases;
    }
}

/// <summary>
/// Holds gas quantities with the gas identifier as key, sorted by identifier.
/// </summary>
/// <remarks>
///     A mixture holds a small number of gases, so a sorted list with a binary search is sufficient. Its
///     <see cref="GetEnumerator" /> returns the struct enumerator of <see cref="List{T}" />, so a <c>foreach</c>
///     allocates nothing.
/// </remarks>
internal sealed class GasMoleList
{
    private readonly List<KeyValuePair<int, float>> _entries = [];

    internal int Count => _entries.Count;

    /// <summary>
    ///     Sets the quantity for a gas, and adds the gas when it has no entry.
    /// </summary>
    internal float this[int gasId]
    {
        set
        {
            int index = IndexOf(gasId);
            if (index >= 0)
                _entries[index] = new KeyValuePair<int, float>(gasId, value);
            else
                _entries.Insert(~index, new KeyValuePair<int, float>(gasId, value));
        }
    }

    /// <summary>
    ///     Adds a gas that has no entry.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="gasId" /> has an entry.</exception>
    internal void Add(int gasId, float moles)
    {
        int index = IndexOf(gasId);
        if (index >= 0)
            throw new ArgumentException($"Gas {gasId} already has an entry.", nameof(gasId));

        _entries.Insert(~index, new KeyValuePair<int, float>(gasId, moles));
    }

    internal float GetValueOrDefault(int gasId)
    {
        int index = IndexOf(gasId);
        return index >= 0 ? _entries[index].Value : 0f;
    }

    internal KeyValuePair<int, float> EntryAt(int index) => _entries[index];

    internal void SetValueAt(int index, float moles) =>
        _entries[index] = new KeyValuePair<int, float>(_entries[index].Key, moles);

    internal void RemoveAt(int index) => _entries.RemoveAt(index);

    public List<KeyValuePair<int, float>>.Enumerator GetEnumerator() => _entries.GetEnumerator();

    /// <summary>
    ///     Finds the entry for a gas.
    /// </summary>
    /// <returns>
    ///     The index of the entry, or the bitwise complement of the index where <see cref="Add" /> puts the gas.
    /// </returns>
    private int IndexOf(int gasId)
    {
        int low = 0;
        int high = _entries.Count - 1;
        while (low <= high)
        {
            int middle = low + ((high - low) >> 1);
            int key = _entries[middle].Key;
            if (key == gasId)
                return middle;

            if (key < gasId)
                low = middle + 1;
            else
                high = middle - 1;
        }

        return ~low;
    }
}
