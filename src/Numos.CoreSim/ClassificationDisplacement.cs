using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     Moves the gas of the air voxels that a classification edit turns solid into the first ring of voxels around
///     them, for <see cref="GasDisplacement.Displace" />. The kernel owns one instance and reuses its buffers.
/// </summary>
/// <remarks>
///     <para>
///         One edit runs <see cref="Begin" />, then <see cref="AddEditedVoxel" /> for every voxel the edit covers, then
///         <see cref="Gather" />, all before any voxel changes. The kernel then stores the classification, which
///         deletes the sources' gas, and calls <see cref="Deposit" />. An edit can cover several chunks, so the voxels
///         of one chunk never receive gas from a region that a later chunk of the same edit fills.
///     </para>
///     <para>
///         Gather reads only the state before the edit, so replay reruns the edit from the recorded mode. Sources,
///         regions, receivers and the deposit order are canonical: chunk position by <see cref="Int3.CompareXYZ" />,
///         then voxel index. No sum depends on the order of a dictionary or of the calls to
///         <see cref="AddEditedVoxel" />.
///     </para>
/// </remarks>
internal sealed class ClassificationDisplacement
{
    private const string StageName = "classification";

    // One edit over a huge region grows the scratch to its size. Release drops a buffer longer than MaxRetainedEntries.
    // Once more than MaxRetainedMarks chunks hold voxel marks, it drops the marks of every chunk that the last edit did
    // not touch, and all marks when that edit touched more. A large edit therefore does not pin its memory for the
    // kernel's lifetime, and repeated small edits in the same chunks allocate nothing.
    private const int MaxRetainedEntries = 4096;
    private const int MaxRetainedMarks = 64;

    private readonly ChunkCommit _commit = new();

    // Indexed by AtmosChunk.DenseId. A voxel is in the current edit when its stamp equals _generation. Its slot is then
    // its position in _sources, or -1 when it is in the edit but is not air.
    private int[]?[] _stamps = [];
    private int[]?[] _slots = [];
    private int[] _markGenerations = [];
    private int _retainedMarks;
    private int _generation;

    private Source[] _sources = [];
    private int _sourceCount;
    private int[] _parent = [];
    private int[] _region = [];
    private int _regionCount;

    private Contact[] _contacts = [];
    private int _contactCount;
    private Receiver[] _receivers = [];
    private int _receiverCount;

    private int _gasCount;
    private Mole64[] _poolMoles = [];
    private Joule64[] _poolEnergy = [];
    private JoulePerKelvin64[] _poolHeatCapacity = [];
    private double[] _totalWeight = [];
    private Mole[] _deltas = [];

    /// <summary>
    ///     The number of chunks that hold voxel marks, and the length of the source buffer. Tests read it to check the
    ///     retention limits.
    /// </summary>
    internal (int MarkedChunks, int SourceCapacity) RetainedScratch => (_retainedMarks, _sources.Length);

    /// <summary>
    ///     Starts a new edit and forgets the previous one.
    /// </summary>
    internal void Begin()
    {
        if (_generation == int.MaxValue)
        {
            foreach (int[]? stamps in _stamps)
            {
                if (stamps != null)
                    Array.Clear(stamps);
            }

            _generation = 0;
        }

        _generation++;
        Release();
    }

    /// <summary>
    ///     Adds one voxel that the edit covers. An air voxel becomes a source. A voxel of any classification is
    ///     excluded from the receivers.
    /// </summary>
    /// <param name="chunk">A registered chunk.</param>
    /// <param name="index">The voxel's flat index. A second call for the same voxel does nothing.</param>
    internal void AddEditedVoxel(AtmosChunk chunk, ushort index)
    {
        int[] stamps = GetMarks(chunk, out int[] slots);
        if (stamps[index] == _generation)
            return;

        stamps[index] = _generation;
        if (!VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[index]))
        {
            slots[index] = -1;
            return;
        }

        if (_sourceCount == _sources.Length)
            Array.Resize(ref _sources, Math.Max(16, _sources.Length * 2));

        _sources[_sourceCount++] = new Source(chunk, index);
    }

    /// <summary>
    ///     Pools the sources' gas by region and finds each region's receivers, from the state before the edit.
    /// </summary>
    /// <param name="chunks">The registered chunks of the simulation. A face into a missing chunk has no receiver.</param>
    /// <param name="config">The applied configuration.</param>
    internal void Gather(IReadOnlyDictionary<Int3, AtmosChunk> chunks, AtmosConfigSnapshot config)
    {
        int sourceCount = _sourceCount;
        if (sourceCount == 0)
            return;

        Span<Source> sources = _sources.AsSpan(0, sourceCount);
        sources.Sort(static (left, right) => CompareVoxels(left.Chunk, left.Index, right.Chunk, right.Index));
        EnsureLength(ref _parent, sourceCount);
        EnsureLength(ref _region, sourceCount);
        for (int source = 0; source < sourceCount; source++)
        {
            Source entry = sources[source];
            GetMarks(entry.Chunk, out int[] slots);
            slots[entry.Index] = source;
            _parent[source] = source;
        }

        // Two sources join when the face between them is open. A face to a voxel outside the edit makes that voxel a
        // receiver of the source's region. Voxels in the edit that are not air join nothing and receive nothing.
        for (int source = 0; source < sourceCount; source++)
        {
            Source entry = sources[source];
            for (int slot = 0; slot < 6; slot++)
            {
                if (!AtmosKernel.TryGetFaceNeighbor(
                        chunks, entry.Chunk, entry.Index, slot, out var neighborChunk, out ushort neighborIndex))
                {
                    continue;
                }

                float factor = VoxelFaceRule.GetFaceFactor(entry.Chunk, entry.Index, neighborChunk, neighborIndex, slot);
                if (factor <= 0f)
                    continue;

                int[]? neighborStamps = TryGetMarks(neighborChunk, out int[]? neighborSlots);
                if (neighborStamps != null && neighborStamps[neighborIndex] == _generation)
                {
                    int neighborSource = neighborSlots![neighborIndex];
                    if (neighborSource >= 0)
                        Union(source, neighborSource);

                    continue;
                }

                if (_contactCount == _contacts.Length)
                    Array.Resize(ref _contacts, Math.Max(16, _contacts.Length * 2));

                _contacts[_contactCount++] = new Contact(neighborChunk, neighborIndex, slot, source, factor);
            }
        }

        // Each region takes the number of its first source in canonical order, because the root of a union is always
        // the smaller source.
        _regionCount = 0;
        for (int source = 0; source < sourceCount; source++)
        {
            if (Find(source) == source)
                _region[source] = _regionCount++;
        }

        for (int source = 0; source < sourceCount; source++)
            _region[source] = _region[Find(source)];

        PoolSources(sources, config);
        MergeContacts();
    }

    /// <summary>
    ///     Shares each region's pooled gas among its air receivers, after the kernel has stored the classification.
    /// </summary>
    /// <param name="config">The applied configuration.</param>
    /// <remarks>
    ///     Each receiver chunk gets one commit, in canonical chunk order, with the arithmetic of
    ///     <see cref="ChunkCommit.ApplyVoxel" />. A chunk that receives gas wakes, or resets its clear-on-wake fields
    ///     when it is awake, and advances its revision. A void receiver's share is dropped, and a region without
    ///     receivers keeps nothing.
    /// </remarks>
    internal void Deposit(AtmosConfigSnapshot config)
    {
        int receiver = 0;
        while (receiver < _receiverCount)
        {
            AtmosChunk chunk = _receivers[receiver].Chunk;
            int end = receiver + 1;
            while (end < _receiverCount && ReferenceEquals(_receivers[end].Chunk, chunk))
                end++;

            DepositToChunk(chunk, receiver, end, config);
            receiver = end;
        }

        Release();
    }

    private void PoolSources(ReadOnlySpan<Source> sources, AtmosConfigSnapshot config)
    {
        int gasCount = config.GasRegistry.Count;
        _gasCount = gasCount;
        int regionCount = _regionCount;
        EnsureCleared(ref _poolMoles, regionCount * gasCount);
        EnsureCleared(ref _poolEnergy, regionCount);
        EnsureCleared(ref _poolHeatCapacity, regionCount);
        EnsureCleared(ref _totalWeight, regionCount);

        for (int source = 0; source < sources.Length; source++)
        {
            Source entry = sources[source];
            AtmosChunk chunk = entry.Chunk;
            int region = _region[source];
            Kelvin storedTemperature = chunk.Temperature[entry.Index];
            Kelvin temperature = FloatMath.IsFinitePositive(storedTemperature)
                ? storedTemperature
                : config.DefaultTemperatureFallback;

            for (int channel = 0; channel < chunk.ActiveGasCount; channel++)
            {
                GasChannel gas = chunk.ActiveGases[channel];
                Mole moles = gas.Moles[entry.Index];
                // A channel of a gas that the registry no longer holds has no pool slot, so its gas is deleted, as
                // DepositToChunk gives such a channel nothing.
                if (!(moles > 0f) || gas.GasId >= gasCount)
                    continue;

                JoulePerKelvin64 heatCapacity = (double)moles * config.GetMolarHeatCapacityAtConstantVolume(gas.GasId);
                _poolMoles[region * gasCount + gas.GasId] += moles;
                _poolHeatCapacity[region] += heatCapacity;
                _poolEnergy[region] += heatCapacity * temperature;
            }
        }
    }

    /// <summary>
    ///     Sorts the contacts by receiver and region, and sums the face factors of each receiver of each region.
    /// </summary>
    private void MergeContacts()
    {
        Span<Contact> contacts = _contacts.AsSpan(0, _contactCount);
        int[] region = _region;
        for (int contact = 0; contact < contacts.Length; contact++)
            contacts[contact].Region = region[contacts[contact].SourceSlot];

        // The key is unique, because a receiver meets one source through each of its faces.
        contacts.Sort(static (left, right) =>
        {
            int comparison = CompareVoxels(left.Chunk, left.Index, right.Chunk, right.Index);
            if (comparison != 0)
                return comparison;

            comparison = left.Region.CompareTo(right.Region);
            return comparison != 0 ? comparison : left.Slot.CompareTo(right.Slot);
        });

        EnsureLength(ref _receivers, contacts.Length);
        int count = 0;
        for (int contact = 0; contact < contacts.Length; contact++)
        {
            ref readonly Contact entry = ref contacts[contact];
            if (count > 0)
            {
                ref Receiver last = ref _receivers[count - 1];
                if (ReferenceEquals(last.Chunk, entry.Chunk) && last.Index == entry.Index && last.Region == entry.Region)
                {
                    last.Weight += entry.Factor;
                    _totalWeight[entry.Region] += entry.Factor;
                    continue;
                }
            }

            _receivers[count++] = new Receiver(entry.Chunk, entry.Index, entry.Region, entry.Factor);
            _totalWeight[entry.Region] += entry.Factor;
        }

        _receiverCount = count;
    }

    private void DepositToChunk(AtmosChunk chunk, int first, int end, AtmosConfigSnapshot config)
    {
        int gasCount = _gasCount;
        bool any = false;
        for (int receiver = first; receiver < end; receiver++)
        {
            ref readonly Receiver entry = ref _receivers[receiver];
            if (!VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[entry.Index]) ||
                !(_poolHeatCapacity[entry.Region] > 0d))
            {
                continue;
            }

            any = true;
            int poolBase = entry.Region * gasCount;
            for (int gas = 0; gas < gasCount; gas++)
            {
                if (_poolMoles[poolBase + gas] > 0d)
                    chunk.GetOrCreateGasChannel(gas);
            }
        }

        if (!any)
            return;

        ChunkCommit commit = _commit;
        if (Interlocked.CompareExchange(ref chunk.OpenWriter, commit, null) != null)
            throw new InvalidOperationException("A writer is open on a chunk that receives displaced gas.");

        try
        {
            commit.Open(chunk, null, config, StageName, isChecked: false);
            commit.CaptureColumns();
            int columns = commit.ColumnCount;
            EnsureLength(ref _deltas, columns);
            Span<Mole> deltas = _deltas.AsSpan(0, columns);
            for (int receiver = first; receiver < end; receiver++)
            {
                ref readonly Receiver entry = ref _receivers[receiver];
                int region = entry.Region;
                JoulePerKelvin64 poolHeatCapacity = _poolHeatCapacity[region];
                if (!VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[entry.Index]) || !(poolHeatCapacity > 0d))
                    continue;

                // The gas arrives at the pool's mean temperature. Relative to the receiver's old temperature it
                // carries ΔE = Σ Δn · Cv · (T_in − T_old), so the commit stores T = T_old + ΔE / C, the mix at constant
                // volume. T_old is the temperature the commit validates, so the energy is exact also for a vacuum
                // receiver with a stale temperature.
                Kelvin64 inflowTemperature = _poolEnergy[region] / poolHeatCapacity;
                Kelvin storedTemperature = chunk.Temperature[entry.Index];
                Kelvin oldTemperature = FloatMath.IsFinitePositive(storedTemperature)
                    ? storedTemperature
                    : config.DefaultTemperatureFallback;

                double share = entry.Weight / _totalWeight[region];
                int poolBase = region * gasCount;
                Joule64 energy = 0d;
                for (int column = 0; column < columns; column++)
                {
                    int gasId = chunk.ActiveGases[column].GasId;
                    Mole delta = gasId < gasCount ? (Mole)(_poolMoles[poolBase + gasId] * share) : 0f;
                    deltas[column] = delta;
                    energy += (double)delta * config.GetMolarHeatCapacityAtConstantVolume(gasId) *
                              (inflowTemperature - oldTemperature);
                }

                commit.ApplyVoxel(entry.Index, deltas, energy, out _);
            }
        }
        finally
        {
            commit.Close();
            Volatile.Write(ref chunk.OpenWriter, null);
        }

        chunk.KeepAwake();
        chunk.MarkChanged();
    }

    private int Find(int source)
    {
        int root = source;
        while (_parent[root] != root)
            root = _parent[root];

        while (_parent[source] != root)
        {
            int next = _parent[source];
            _parent[source] = root;
            source = next;
        }

        return root;
    }

    private void Union(int first, int second)
    {
        int firstRoot = Find(first);
        int secondRoot = Find(second);
        if (firstRoot < secondRoot)
            _parent[secondRoot] = firstRoot;
        else if (secondRoot < firstRoot)
            _parent[firstRoot] = secondRoot;
    }

    private int[] GetMarks(AtmosChunk chunk, out int[] slots)
    {
        int id = chunk.DenseId;
        if (id >= _stamps.Length)
        {
            int length = Math.Max(id + 1, _stamps.Length * 2);
            Array.Resize(ref _stamps, length);
            Array.Resize(ref _slots, length);
            Array.Resize(ref _markGenerations, length);
        }

        int[]? stamps = _stamps[id];
        if (stamps == null || stamps.Length < chunk.VoxelCount)
        {
            if (stamps == null)
                _retainedMarks++;

            stamps = new int[chunk.VoxelCount];
            _stamps[id] = stamps;
            _slots[id] = new int[chunk.VoxelCount];
        }

        _markGenerations[id] = _generation;
        slots = _slots[id]!;
        return stamps;
    }

    private int[]? TryGetMarks(AtmosChunk chunk, out int[]? slots)
    {
        int id = chunk.DenseId;
        if (id >= _stamps.Length || _stamps[id] is not { } stamps || stamps.Length < chunk.VoxelCount)
        {
            slots = null;
            return null;
        }

        slots = _slots[id];
        return stamps;
    }

    // Drops the chunk references, so a chunk that is unregistered later is not kept alive, and trims the scratch to the
    // retention limits.
    private void Release()
    {
        Array.Clear(_sources, 0, _sourceCount);
        Array.Clear(_contacts, 0, _contactCount);
        Array.Clear(_receivers, 0, _receiverCount);
        _sourceCount = 0;
        _contactCount = 0;
        _receiverCount = 0;
        _regionCount = 0;

        Trim(ref _sources);
        Trim(ref _parent);
        Trim(ref _region);
        Trim(ref _contacts);
        Trim(ref _receivers);
        Trim(ref _poolMoles);
        Trim(ref _poolEnergy);
        Trim(ref _poolHeatCapacity);
        Trim(ref _totalWeight);
        Trim(ref _deltas);
        if (_retainedMarks <= MaxRetainedMarks)
            return;

        int kept = 0;
        for (int id = 0; id < _stamps.Length; id++)
        {
            if (_stamps[id] == null)
                continue;

            if (_markGenerations[id] == _generation)
            {
                kept++;
                continue;
            }

            _stamps[id] = null;
            _slots[id] = null;
        }

        _retainedMarks = kept;
        if (kept <= MaxRetainedMarks)
            return;

        _stamps = [];
        _slots = [];
        _markGenerations = [];
        _retainedMarks = 0;
    }

    private static void Trim<T>(ref T[] array)
    {
        if (array.Length > MaxRetainedEntries)
            array = [];
    }

    private static int CompareVoxels(AtmosChunk left, ushort leftIndex, AtmosChunk right, ushort rightIndex)
    {
        int comparison = Int3.CompareXYZ(left.GridPosition, right.GridPosition);
        return comparison != 0 ? comparison : leftIndex.CompareTo(rightIndex);
    }

    private static void EnsureLength<T>(ref T[] array, int length)
    {
        if (array.Length < length)
            array = new T[Math.Max(length, array.Length * 2)];
    }

    private static void EnsureCleared<T>(ref T[] array, int length)
    {
        if (array.Length < length)
            array = new T[Math.Max(length, array.Length * 2)];
        else
            Array.Clear(array, 0, length);
    }

    private readonly record struct Source(AtmosChunk Chunk, ushort Index);

    private record struct Contact(AtmosChunk Chunk, ushort Index, int Slot, int SourceSlot, float Factor)
    {
        public int Region;
    }

    private record struct Receiver(AtmosChunk Chunk, ushort Index, int Region, double Weight);
}
