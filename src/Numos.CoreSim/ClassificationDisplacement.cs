using System.Diagnostics;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Solvers;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     Moves the gas of the air voxels that a classification edit changes to solid into the first ring of voxels around
///     them, for <see cref="GasDisplacement.Displace" />. For <see cref="GasVolumeMode.Displace" />, it also moves the gas
///     that no longer fits in a voxel whose gas volume shrinks, and pulls gas from the same ring into a voxel whose gas
///     volume grows. A move of occupied volume gives the gas that no longer fits to one receiver, the voxel that the
///     object leaves. The kernel owns one instance and uses its buffers again for each edit.
/// </summary>
/// <remarks>
///     <para>
///         One edit runs <see cref="Begin" />, then <see cref="AddEditedVoxel" /> for each voxel that the edit
///         includes, then <see cref="Gather" />, before a voxel changes. The kernel then stores the classification,
///         which deletes the gas of the sources, and calls <see cref="Deposit" />. An edit can include more than one
///         chunk. Because Gather runs first, the voxels of one chunk do not receive gas from a region that a later
///         chunk of the same edit fills.
///     </para>
///     <para>
///         Gather reads only the state before the edit, so replay runs the edit again from the recorded mode. Sources,
///         regions, receivers and the deposit order are canonical: chunk position by <see cref="Int3.CompareXYZ" />,
///         then voxel index. The order of a dictionary or of the calls to <see cref="AddEditedVoxel" /> has no effect
///         on a sum.
///     </para>
/// </remarks>
internal sealed class ClassificationDisplacement
{
    private const string StageName = "classification";

    // One edit of a large region makes the scratch as large as that region. Release discards a buffer longer than
    // MaxRetainedEntries. When more than MaxRetainedMarks chunks hold voxel marks, Release discards the marks of each
    // chunk that the last edit did not touch. If that edit touched more chunks, Release discards all marks. Thus a
    // large edit does not keep its memory for the life of the kernel, and a sequence of small edits in the same chunks
    // allocates nothing.
    private const int MaxRetainedEntries = 4096;
    private const int MaxRetainedMarks = 64;

    // A supplier gives at most a quarter of its gas, so it keeps at least 3/4 of its pressure. A large growth beside a
    // small ring then leaves a dip in the growing voxel and does not empty the ring.
    private const double MaxPullFraction = 0.25d;

    // A neighbour supplies gas when its pressure is not below this fraction of the growing voxel's pressure. The margin
    // covers the float rounding of a shrink and its reset, so a ring at the voxel's pressure does not drop out by a few
    // ulps.
    private const float PullPressureMargin = 1f - 1e-5f;

    private readonly ChunkCommit _commit = new();

    // The index is AtmosChunk.DenseId. A voxel is in the current edit when its stamp is the same as _generation. Its
    // slot is then its position in _sources, or -1 when it is in the edit but is not air.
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
    private Supplier[] _suppliers = [];
    private int _supplierCount;

    private int _gasCount;
    private Mole64[] _poolMoles = [];
    private Joule64[] _poolEnergy = [];
    private JoulePerKelvin64[] _poolHeatCapacity = [];
    private double[] _totalWeight = [];
    private Mole[] _deltas = [];

    /// <summary>
    ///     The number of chunks that hold voxel marks, and the length of the source buffer. Tests read it to examine
    ///     the retention limits.
    /// </summary>
    internal (int MarkedChunks, int SourceCapacity) RetainedScratch => (_retainedMarks, _sources.Length);

    /// <summary>
    ///     Starts a new edit and discards the data of the last edit.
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
    ///     Adds one voxel that the edit includes. An air voxel becomes a source. No voxel of the edit can become a
    ///     receiver, for all classifications.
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

        AppendSource(new Source(chunk, index, 0f, 0f));
    }

    /// <summary>
    ///     Adds an air voxel that shrinks its gas volume as the only source of the edit. The source gives the gas that no
    ///     longer fits, <see cref="GasPhysics.MolesLeavingVolume" /> of each gas, and stays air. It cannot become a
    ///     receiver.
    /// </summary>
    /// <param name="chunk">A registered chunk.</param>
    /// <param name="index">The flat index of an air voxel.</param>
    /// <param name="oldGasVolume">The voxel's gas volume before the change, in m³.</param>
    /// <param name="newGasVolume">The voxel's gas volume after the change, in m³, less than <paramref name="oldGasVolume" />.</param>
    /// <remarks>
    ///     The kernel removes the same amounts from the source with <see cref="ChunkCommit.ChangeVolume" /> between
    ///     <see cref="Gather" /> and <see cref="Deposit" />.
    /// </remarks>
    internal void AddShrinkingVoxel(AtmosChunk chunk, ushort index, CubicMetre oldGasVolume, CubicMetre newGasVolume)
    {
        Debug.Assert(_sourceCount == 0 && VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[index]));
        Debug.Assert(newGasVolume < oldGasVolume);
        int[] stamps = GetMarks(chunk, out _);
        stamps[index] = _generation;
        AppendSource(new Source(chunk, index, oldGasVolume, newGasVolume));
    }

    /// <summary>
    ///     Gets <see langword="true" /> if <see cref="Gather" /> found one or more receivers, void receivers included.
    /// </summary>
    internal bool HasReceivers => _receiverCount > 0;

    private void AppendSource(Source source)
    {
        if (_sourceCount == _sources.Length)
            Array.Resize(ref _sources, Math.Max(16, _sources.Length * 2));

        _sources[_sourceCount++] = source;
    }

    /// <summary>
    ///     Collects the gas of the sources into one pool for each region and finds the receivers of each region, from
    ///     the state before the edit.
    /// </summary>
    /// <param name="chunks">
    ///     The registered chunks of the simulation. A face into a missing chunk has no receiver.
    /// </param>
    /// <param name="config">The applied configuration.</param>
    internal void Gather(IReadOnlyDictionary<Int3, AtmosChunk> chunks, AtmosConfigSnapshot config)
    {
        if (_sourceCount == 0)
            return;

        Span<Source> sources = ConnectSources(chunks);
        PoolSources(sources, config);
        MergeContacts();
    }

    /// <summary>
    ///     Finds the gas that an air voxel whose gas volume grows pulls from its first ring, from the state before the
    ///     change. The voxel is the only receiver of the edit, and <see cref="Deposit" /> moves the gas.
    /// </summary>
    /// <param name="chunk">A registered chunk.</param>
    /// <param name="index">The flat index of an air voxel that is not vacuum.</param>
    /// <param name="oldGasVolume">The voxel's gas volume before the change, in m³.</param>
    /// <param name="newGasVolume">The voxel's gas volume after the change, in m³, more than <paramref name="oldGasVolume" />.</param>
    /// <param name="chunks">The registered chunks of the simulation.</param>
    /// <param name="config">The applied configuration.</param>
    /// <remarks>
    ///     <para>
    ///         The suppliers are the air receivers that a push from the voxel uses, with the same face-factor weights
    ///         <c>w_j</c>. A vacuum neighbour gives nothing. A neighbour below the voxel's pressure also gives nothing,
    ///         so gas never flows uphill into a voxel that a <see cref="GasVolumeMode.Compress" /> change left above
    ///         its ring.
    ///     </para>
    ///     <para>
    ///         The voxel wants <c>n · (V_new / V_old − 1)</c> total moles, the gas that keeps its pressure at its own
    ///         temperature. Supplier <c>j</c> gives the fraction <c>min(want · w_j / (Σw · n_j), 1/4)</c> of each of
    ///         its gases, at its own temperature. The cap cuts the share of a supplier and does not move the rest to
    ///         another supplier, so the voxel then ends below its pressure.
    ///     </para>
    /// </remarks>
    internal void GatherPull(
        AtmosChunk chunk, ushort index, CubicMetre oldGasVolume, CubicMetre newGasVolume,
        IReadOnlyDictionary<Int3, AtmosChunk> chunks, AtmosConfigSnapshot config)
    {
        Debug.Assert(_sourceCount == 0 && VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[index]));
        Debug.Assert(newGasVolume > oldGasVolume);
        int[] stamps = GetMarks(chunk, out _);
        stamps[index] = _generation;
        AppendSource(new Source(chunk, index, 0f, 0f));
        ConnectSources(chunks);

        int gasCount = config.GasRegistry.Count;
        _gasCount = gasCount;
        EnsureCleared(ref _poolMoles, gasCount);
        EnsureCleared(ref _poolEnergy, 1);
        EnsureCleared(ref _poolHeatCapacity, 1);
        EnsureCleared(ref _totalWeight, 1);
        MergeContacts();

        Pascal lowestPressure = chunk.TotalPressure[index] * PullPressureMargin;
        EnsureLength(ref _suppliers, _receiverCount);
        double totalWeight = 0d;
        int supplierCount = 0;
        for (int receiver = 0; receiver < _receiverCount; receiver++)
        {
            Receiver entry = _receivers[receiver];
            AtmosChunk neighbor = entry.Chunk;
            if (!VoxelClassification.IsAirRoom(neighbor.VoxelRoomMap[entry.Index]) || neighbor.IsVacuum[entry.Index] ||
                !(neighbor.TotalPressure[entry.Index] >= lowestPressure))
            {
                continue;
            }

            _suppliers[supplierCount++] = new Supplier(neighbor, entry.Index, entry.Weight);
            totalWeight += entry.Weight;
        }

        Array.Clear(_receivers, 0, _receiverCount);
        _receiverCount = 0;
        _supplierCount = supplierCount;
        Mole64 wanted = SumMoles(chunk, index, gasCount) * ((double)newGasVolume / oldGasVolume - 1d);
        for (int supplier = 0; supplier < supplierCount; supplier++)
        {
            ref Supplier entry = ref _suppliers[supplier];
            AtmosChunk neighbor = entry.Chunk;
            Mole64 moles = SumMoles(neighbor, entry.Index, gasCount);
            entry.Fraction = moles > 0d ? Math.Min(wanted * entry.Weight / (totalWeight * moles), MaxPullFraction) : 0d;
            Kelvin storedTemperature = neighbor.Temperature[entry.Index];
            Kelvin temperature = FloatMath.IsFinitePositive(storedTemperature)
                ? storedTemperature
                : config.DefaultTemperatureFallback;

            for (int channel = 0; channel < neighbor.ActiveGasCount; channel++)
            {
                GasChannel gas = neighbor.ActiveGases[channel];
                Mole given = PulledMoles(gas, entry.Index, entry.Fraction, gasCount);
                if (!(given > 0f))
                    continue;

                JoulePerKelvin64 heatCapacity = (double)given * config.GetMolarHeatCapacityAtConstantVolume(gas.GasId);
                _poolMoles[gas.GasId] += given;
                _poolHeatCapacity[0] += heatCapacity;
                _poolEnergy[0] += heatCapacity * temperature;
            }
        }

        // An empty pool drops the suppliers too, so the deposit opens no commit on their chunks and leaves their
        // revisions as they are.
        if (!(_poolHeatCapacity[0] > 0d))
        {
            Array.Clear(_suppliers, 0, supplierCount);
            _supplierCount = 0;
            return;
        }

        EnsureLength(ref _receivers, 1);
        _receivers[0] = new Receiver(chunk, index, 0, 1d);
        _receiverCount = 1;
        _totalWeight[0] = 1d;
    }

    /// <summary>
    ///     Pools the gas that the shrinking source of <see cref="AddShrinkingVoxel" /> gives, from the state before the
    ///     change, and makes one air voxel its only receiver. <see cref="Deposit" /> gives the receiver all of it.
    /// </summary>
    /// <param name="chunk">A registered chunk.</param>
    /// <param name="index">The flat index of an air voxel that is not the source.</param>
    /// <param name="config">The applied configuration.</param>
    internal void GatherInto(AtmosChunk chunk, ushort index, AtmosConfigSnapshot config)
    {
        Debug.Assert(_sourceCount == 1 && _sources[0].IsShrinking);
        Debug.Assert(VoxelClassification.IsAirRoom(chunk.VoxelRoomMap[index]));
        EnsureLength(ref _region, 1);
        _region[0] = 0;
        _regionCount = 1;
        PoolSources(_sources.AsSpan(0, 1), config);
        if (!(_poolHeatCapacity[0] > 0d))
            return;

        EnsureLength(ref _receivers, 1);
        _receivers[0] = new Receiver(chunk, index, 0, 1d);
        _receiverCount = 1;
        _totalWeight[0] = 1d;
    }

    // Sorts the sources, joins the sources that share an open face into regions, and lists each open face from a source
    // to a voxel outside the edit as a contact.
    private Span<Source> ConnectSources(IReadOnlyDictionary<Int3, AtmosChunk> chunks)
    {
        int sourceCount = _sourceCount;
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

        // Two sources are in the same region when the face between them is open. A face to a voxel outside the edit
        // makes that voxel a receiver of the region of the source. Voxels in the edit that are not air connect to no
        // source and receive no gas.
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

        // Each region gets the number of its first source in canonical order, because the root of a union is always the
        // smaller source.
        _regionCount = 0;
        for (int source = 0; source < sourceCount; source++)
        {
            if (Find(source) == source)
                _region[source] = _regionCount++;
        }

        for (int source = 0; source < sourceCount; source++)
            _region[source] = _region[Find(source)];

        return sources;
    }

    /// <summary>
    ///     Divides the pooled gas of each region between its air receivers, after the kernel stores the classification.
    /// </summary>
    /// <param name="config">The applied configuration.</param>
    /// <remarks>
    ///     Each receiver chunk gets one commit, in canonical chunk order, with the arithmetic of
    ///     <see cref="ChunkCommit.ApplyVoxel" />. A chunk that receives gas wakes, or resets its clear-on-wake fields
    ///     when it is awake, and increases its revision. The deposit discards the share of a void receiver, and a
    ///     region without receivers keeps no gas. After <see cref="GatherPull" />, the suppliers first give their gas
    ///     in the same way with zero energy, so each keeps its temperature bits.
    /// </remarks>
    internal void Deposit(AtmosConfigSnapshot config)
    {
        int supplier = 0;
        while (supplier < _supplierCount)
        {
            AtmosChunk chunk = _suppliers[supplier].Chunk;
            int end = supplier + 1;
            while (end < _supplierCount && ReferenceEquals(_suppliers[end].Chunk, chunk))
                end++;

            TakeFromChunk(chunk, supplier, end, config);
            supplier = end;
        }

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
                Mole moles = entry.IsShrinking
                    ? GasPhysics.MolesLeavingVolume(gas.Moles[entry.Index], entry.OldGasVolume, entry.NewGasVolume)
                    : gas.Moles[entry.Index];
                // A channel of a gas that the registry does not hold has no pool slot, so this loop deletes its gas.
                // DepositToChunk also gives such a channel no gas.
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
    ///     Sorts the contacts by receiver and region, and calculates the sum of the face factors for each receiver of
    ///     each region.
    /// </summary>
    private void MergeContacts()
    {
        Span<Contact> contacts = _contacts.AsSpan(0, _contactCount);
        int[] region = _region;
        for (int contact = 0; contact < contacts.Length; contact++)
            contacts[contact].Region = region[contacts[contact].SourceSlot];

        // The key is unique, because a receiver touches one source through each of its faces.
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

                // The gas gets to the receiver at the mean temperature of the pool. Relative to the previous
                // temperature of the receiver, it adds ΔE = Σ Δn · Cv · (T_in − T_old), so the commit stores T = T_old
                // + ΔE / C, the mixture at constant volume. T_old is the temperature that the commit validates, so the
                // energy is correct also for a vacuum receiver with a temperature that is not current.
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

    private void TakeFromChunk(AtmosChunk chunk, int first, int end, AtmosConfigSnapshot config)
    {
        ChunkCommit commit = _commit;
        if (Interlocked.CompareExchange(ref chunk.OpenWriter, commit, null) != null)
            throw new InvalidOperationException("A writer is open on a chunk that gives gas to a growing voxel.");

        try
        {
            commit.Open(chunk, null, config, StageName, isChecked: false);
            commit.CaptureColumns();
            int columns = commit.ColumnCount;
            EnsureLength(ref _deltas, columns);
            Span<Mole> deltas = _deltas.AsSpan(0, columns);
            for (int supplier = first; supplier < end; supplier++)
            {
                ref readonly Supplier entry = ref _suppliers[supplier];
                for (int column = 0; column < columns; column++)
                {
                    Mole given = PulledMoles(chunk.ActiveGases[column], entry.Index, entry.Fraction, _gasCount);
                    deltas[column] = given > 0f ? -given : 0f;
                }

                commit.ApplyVoxel(entry.Index, deltas, 0d, out _);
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

    // GatherPull pools these amounts and TakeFromChunk removes them, so the two agree bit for bit. A gas that the
    // registry does not hold has no pool slot, so it gives nothing.
    private static Mole PulledMoles(GasChannel gas, ushort index, double fraction, int gasCount)
    {
        Mole moles = gas.Moles[index];
        return moles > 0f && gas.GasId < gasCount ? (Mole)(moles * fraction) : 0f;
    }

    private static Mole64 SumMoles(AtmosChunk chunk, ushort index, int gasCount)
    {
        Mole64 sum = 0d;
        for (int channel = 0; channel < chunk.ActiveGasCount; channel++)
        {
            GasChannel gas = chunk.ActiveGases[channel];
            Mole moles = gas.Moles[index];
            if (moles > 0f && gas.GasId < gasCount)
                sum += moles;
        }

        return sum;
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

    // Removes the chunk references, so the scratch does not keep a chunk that the kernel unregisters later. Also cuts
    // the scratch to the retention limits.
    private void Release()
    {
        Array.Clear(_sources, 0, _sourceCount);
        Array.Clear(_contacts, 0, _contactCount);
        Array.Clear(_receivers, 0, _receiverCount);
        Array.Clear(_suppliers, 0, _supplierCount);
        _sourceCount = 0;
        _contactCount = 0;
        _receiverCount = 0;
        _supplierCount = 0;
        _regionCount = 0;

        Trim(ref _sources);
        Trim(ref _parent);
        Trim(ref _region);
        Trim(ref _contacts);
        Trim(ref _receivers);
        Trim(ref _suppliers);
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

    // A shrinking source gives part of its gas. Every other source gives all of it and has two zero volumes.
    private readonly record struct Source(
        AtmosChunk Chunk, ushort Index, CubicMetre OldGasVolume, CubicMetre NewGasVolume)
    {
        public bool IsShrinking => OldGasVolume > 0f;
    }

    private record struct Contact(AtmosChunk Chunk, ushort Index, int Slot, int SourceSlot, float Factor)
    {
        public int Region;
    }

    private record struct Receiver(AtmosChunk Chunk, ushort Index, int Region, double Weight);

    private record struct Supplier(AtmosChunk Chunk, ushort Index, double Weight)
    {
        public double Fraction;
    }
}
