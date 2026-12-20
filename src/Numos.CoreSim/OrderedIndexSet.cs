namespace Numos.CoreSim;

/// <summary>
///     Keeps indices in [0, capacity) in a packed array. The first read after a change restores ascending order.
/// </summary>
/// <remarks>
///     Serialize membership changes with other changes and reads. Workers can read together while membership is fixed.
/// </remarks>
internal sealed class OrderedIndexSet(int capacity)
{
    private readonly int[] _indices = new int[capacity];
    // Zero means absent. A member stores its slot plus one.
    private readonly int[] _slots = new int[capacity];
    private volatile bool _needsSort;

    internal int Count { get; private set; }

    internal void Clear()
    {
        Array.Clear(_slots);
        Count = 0;
        _needsSort = false;
    }

    internal void Add(int index)
    {
        if (_slots[index] != 0)
            return;

        if (Count > 0 && _indices[Count - 1] > index)
            _needsSort = true;

        _indices[Count] = index;
        Count++;
        _slots[index] = Count;
    }

    internal void Remove(int index)
    {
        int slot = _slots[index] - 1;
        if (slot < 0)
            return;

        _slots[index] = 0;
        Count--;
        if (slot == Count)
            return;

        int last = _indices[Count];
        _indices[slot] = last;
        _slots[last] = slot + 1;
        if (slot < Count - 1)
            _needsSort = true;
    }

    internal ReadOnlySpan<int> Ordered()
    {
        if (_needsSort)
            RestoreOrder();

        return _indices.AsSpan(0, Count);
    }

    private void RestoreOrder()
    {
        // Several workers can request the first copy together. The tick thread holds the kernel's state lock.
        lock (_indices)
        {
            if (!_needsSort)
                return;

            _indices.AsSpan(0, Count).Sort();
            for (int slot = 0; slot < Count; slot++)
                _slots[_indices[slot]] = slot + 1;

            _needsSort = false;
        }
    }
}
