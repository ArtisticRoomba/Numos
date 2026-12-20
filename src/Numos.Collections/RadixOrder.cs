namespace Numos.Collections;

/// <summary>
///     Orders indices by unsigned 64-bit keys without moving the items that the indices refer to.
/// </summary>
/// <remarks>
///     Fill the span from <see cref="GetKeys" /> in input order, then call <see cref="Sort" />.
///     The instance reuses its buffers. Use it on one thread at a time.
/// </remarks>
public sealed class RadixOrder
{
    private ulong[] _keys = [];
    private int[] _order = [];
    private int[] _scratch = [];
    private int _count;

    /// <summary>
    ///     Reserves one key per item for the next sort.
    /// </summary>
    /// <param name="count">The number of items.</param>
    /// <returns>A span to fill completely before the sort. The next call to this method invalidates it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count" /> is negative.</exception>
    public Span<ulong> GetKeys(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_keys.Length < count)
        {
            int capacity = Math.Max(count, Math.Max(4, _keys.Length * 2));
            _keys = new ulong[capacity];
            _order = new int[capacity];
            _scratch = new int[capacity];
        }

        _count = count;
        return _keys.AsSpan(0, count);
    }

    /// <summary>
    ///     Returns the indices in ascending key order. Equal keys keep their input order.
    /// </summary>
    /// <returns>The ordered indices, valid until the next call to this instance.</returns>
    public ReadOnlySpan<int> Sort()
    {
        ulong previous = 0;
        ulong differences = 0;
        bool sorted = true;
        for (int index = 0; index < _count; index++)
        {
            _order[index] = index;
            ulong key = _keys[index];
            sorted &= previous <= key;
            if (index != 0)
                differences |= previous ^ key;

            previous = key;
        }

        if (!sorted)
            SortDigits(differences);

        return _order.AsSpan(0, _count);
    }

    private void SortDigits(ulong differences)
    {
        Span<int> offsets = stackalloc int[256];
        for (int shift = 0; differences != 0; shift += 8, differences >>= 8)
        {
            if ((byte)differences == 0)
                continue;

            offsets.Clear();
            for (int index = 0; index < _count; index++)
                offsets[(byte)(_keys[index] >> shift)]++;

            int start = 0;
            for (int digit = 0; start < _count; digit++)
            {
                int count = offsets[digit];
                offsets[digit] = start;
                start += count;
            }

            // A stable pass keeps the order that the less significant bytes established.
            for (int index = 0; index < _count; index++)
            {
                int item = _order[index];
                byte digit = (byte)(_keys[item] >> shift);
                _scratch[offsets[digit]++] = item;
            }

            (_order, _scratch) = (_scratch, _order);
        }
    }
}