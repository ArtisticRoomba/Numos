using System.Numerics;
using Numos.CoreSim.Solvers.Pipeline;

namespace Numos.CoreSim;

/// <summary>
///     Tracks one grid's awake chunks and the sleeping chunks that each stamp field still needs to check.
///     A change to grid order discards the indices.
/// </summary>
internal sealed class ChunkActivity(AtmosChunk[] chunks)
{
    private readonly ulong[] _queuedWakes = new ulong[(chunks.Length + 63L) / 64];

    // Only the tick thread changes the prefix of indexed fields. Keep the other sets for reuse.
    // A worker can get a writable view while the tick thread queries the field, even if both only read it.
    private readonly List<Coverage> _coverage = [];
    internal int IndexedFieldCount { get; private set; }

    internal AtmosChunk[] Chunks { get; } = chunks;
    internal OrderedIndexSet Awake { get; } = new(chunks.Length);

    // Only the worker that sets the first bit in a word adds it to the queue.
    // The tick thread reads and clears the words after all workers return.
    internal bool QueueWake(int index, out int word)
    {
        word = index >> 6;
        return Interlocked.Or(ref _queuedWakes[word], 1UL << (index & 63)) == 0;
    }

    internal void RunWakeWord(int word)
    {
        for (ulong bits = _queuedWakes[word]; bits != 0; bits &= bits - 1)
        {
            var chunk = Chunks[word * 64 + BitOperations.TrailingZeroCount(bits)];
            if (!chunk.IsAwake)
                chunk.Wake();
        }
    }

    internal void ClearWakeWord(int word) => _queuedWakes[word] = 0;

    internal void Wake(int index)
    {
        Awake.Add(index);
        if (IndexedFieldCount == 0)
            return;

        lock (_coverage)
        {
            for (int i = 0; i < IndexedFieldCount; i++)
                _coverage[i].Candidates.Remove(index);
        }
    }

    internal void Sleep(int index)
    {
        Awake.Remove(index);
        StampChanged(index);
    }

    // Writers on different chunks can close together. They cannot take StateGate because the tick thread
    // holds it while it waits for them. Wake and sleep run only between worker phases.
    internal void StampChanged(int index)
    {
        if (IndexedFieldCount == 0)
            return;

        lock (_coverage)
        {
            for (int i = 0; i < IndexedFieldCount; i++)
                _coverage[i].Update(Chunks[index]);
        }
    }

    internal void ExposeField<T>(ScalarStorage<T> storage, int index)
    {
        // The first index can be under construction while IndexedFieldCount is still zero. Either its scan
        // sees this flag or we add the chunk to the finished index before the caller gets the array.
        lock (_coverage)
        {
            storage.Exposed = true;
            UpdateField(storage.Field.Slot, index);
        }
    }

    internal void FieldChanged(int slot, int index)
    {
        if (IndexedFieldCount == 0)
            return;

        lock (_coverage)
            UpdateField(slot, index);
    }

    private void UpdateField(int slot, int index)
    {
        int field = FindCoverage(slot);
        if (field >= 0 && !Chunks[index].IsAwake)
            _coverage[field].Update(Chunks[index]);
    }

    internal int FindSleepStampChanged(int slot, Span<int> indices, bool includeAwake, bool canIndex)
    {
        if (!canIndex)
            return Scan(slot, indices, includeAwake);

        lock (_coverage)
        {
            // On a grid of about 32 chunks, indexing two heated chunks cost as much as a scan.
            int limit = Chunks.Length / 16;
            int field = FindCoverage(slot);
            if (field < 0)
            {
                int count = Scan(slot, indices, includeAwake);
                if (count <= limit)
                    SeedCoverage(slot);

                return count;
            }

            var coverage = _coverage[field];
            int found = CopyIndexed(coverage, indices, includeAwake);
            if (found > limit)
            {
                IndexedFieldCount--;
                _coverage[field] = _coverage[IndexedFieldCount];
                _coverage[IndexedFieldCount] = coverage;
            }

            return found;
        }
    }

    private int Scan(int slot, Span<int> indices, bool includeAwake)
    {
        int count = 0;
        for (int index = 0; index < Chunks.Length; index++)
        {
            var chunk = Chunks[index];
            if (chunk.IsAwake ? !includeAwake : chunk.SleepStamp == chunk.ReadFirstInt(slot))
                continue;

            indices[count++] = index;
        }

        return count;
    }

    private int CopyIndexed(Coverage coverage, Span<int> indices, bool includeAwake)
    {
        ReadOnlySpan<int> awake = includeAwake ? Awake.Ordered() : [];
        int count = 0;
        int next = 0;
        foreach (int index in coverage.Candidates.Ordered())
        {
            var chunk = Chunks[index];
            if (chunk.ReadFirstInt(coverage.Slot) == chunk.SleepStamp)
                continue;

            while (next < awake.Length && awake[next] < index)
                indices[count++] = awake[next++];

            indices[count++] = index;
        }

        awake[next..].CopyTo(indices[count..]);
        return count + awake.Length - next;
    }

    private int FindCoverage(int slot)
    {
        for (int i = 0; i < IndexedFieldCount; i++)
        {
            if (_coverage[i].Slot == slot)
                return i;
        }

        return -1;
    }

    private void SeedCoverage(int slot)
    {
        if (_coverage.Count == IndexedFieldCount)
            _coverage.Add(new Coverage(Chunks.Length));

        var coverage = _coverage[IndexedFieldCount];
        coverage.Slot = slot;
        coverage.Candidates.Clear();
        // The scan omitted matching stamps. A caller can still change one through a retained array.
        foreach (var chunk in Chunks)
        {
            if (!chunk.IsAwake && chunk.NeedsStampCheck(slot))
                coverage.Candidates.Add(chunk.GridIndex);
        }

        IndexedFieldCount++;
    }

    private sealed class Coverage(int capacity)
    {
        internal int Slot;
        internal OrderedIndexSet Candidates { get; } = new(capacity);

        internal void Update(AtmosChunk chunk)
        {
            if (chunk.NeedsStampCheck(Slot))
                Candidates.Add(chunk.GridIndex);
            else
                Candidates.Remove(chunk.GridIndex);
        }
    }
}
