using System.Diagnostics;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.Solvers;
using Numos.CoreSim.State;
using Numos.Maths;

namespace Numos.CoreSim;

/// <summary>
///     The resolved content of one pool cell: temperature, cached totals, and the amount of every page channel.
/// </summary>
/// <remarks>
///     <paramref name="Gases" /> lists every channel of the cell's page in page order, zero amounts included, because
///     the channel order is part of the hashed state.
/// </remarks>
internal readonly record struct GasMixtureCellContent(
    Kelvin Temperature,
    Pascal Pressure,
    JoulePerKelvin HeatCapacity,
    AtmosGasAmount[] Gases);

/// <summary>
///     Holds standalone gas mixtures (canisters, tanks) as cells of ordinary chunk "pages" outside every grid.
/// </summary>
/// <remarks>
///     <para>
///         A mixture is one voxel of a page. Each cell has its own volume, so the ideal-gas coefficient
///         <c>R / V</c> comes from the cell and not from the configured voxel volume. Cells never interact. A page
///         is an <see cref="AtmosChunk" /> of <see cref="PageSize" /> by 1 by 1 voxels, so the per-voxel code of a
///         stage can run on it without changes. A stage that moves gas between grid neighbors does not see a page,
///         because no grid owns it. An explicit link can connect a cell.
///     </para>
///     <para>
///         A page position is only a page index. No code may treat it as a spatial position.
///     </para>
///     <para>
///         A pool cell is not a grid chunk voxel, because each of these grid behaviors is incorrect for a cell:
///     </para>
///     <list type="bullet">
///         <item>A cleanup stage can remove all the gas from an isolated cell at low pressure,
///             and each cell is isolated.</item>
///         <item>A sleep can clear a component field.</item>
///         <item>A stage that moves state between face neighbors can connect unrelated cells.</item>
///         Chunks in one kernel must have the same dimensions, so a page cannot be part of a grid.
///     </list>
///     <para>
///         Pages are awake for the life of the pool. They never sleep and never shrink. The pool allocates a slot at
///         the lowest empty index, so the same calls in the same order always give the same slots.
///     </para>
/// </remarks>
internal sealed class AtmosGasMixturePool : IDisposable
{
    /// <summary>
    ///     The number of cells in one page.
    /// </summary>
    internal const int PageSize = 256;

    private const string StaleMessage =
        "The gas mixture is stale because it was released or a restore dropped it.";
    [NumosIgnore]
    private bool[] _allocated = [];
    [NumosIgnore]
    private AtmosConfigSnapshot _config = new AtmosConfig().CreateSnapshot();
    [NumosIgnore]
    private uint[] _generations = [];
    [NumosIgnore]
    private bool _isTickExecuting;
    [NumosIgnore]
    private int _lowestFree;
    [NumosIgnore]
    private CubicMetre[][] _pageVolumes = [];

    [NumosIgnore]
    private AtmosChunk[] _pages = [];

    /// <summary>
    ///     Gets the state gate that serializes mixture operations and makes a world tick externally atomic.
    /// </summary>
    internal object StateGate { get; } = new();

    /// <summary>
    ///     Gets the tick number set by the latest <see cref="BeginTick" />.
    /// </summary>
    [NumosIgnore]
    internal long TickCount { get; private set; }

    /// <summary>
    ///     Gets the number of slots that currently hold a mixture.
    /// </summary>
    [NumosIgnore]
    internal int AllocatedCount { get; private set; }

    /// <summary>
    ///     Gets whether a tick is executing. Read it while holding <see cref="StateGate" />.
    /// </summary>
    internal bool IsTickExecuting => _isTickExecuting;

    internal int PageCount => _pages.Length;

    /// <summary>
    ///     Gets the number of slots in all pages together, allocated or not.
    /// </summary>
    internal int SlotCapacity => _pages.Length * PageSize;

    // The snapshot keeps the array a hand-written getter returns, so the getters below return copies.

    /// <summary>
    ///     Every page's continuation data, in page order.
    /// </summary>
    [NumosSerialize("Pages")]
    internal AtmosChunk[] CheckpointPages => _pages;

    /// <summary>
    ///     The volume of every cell, page after page. A free cell has volume zero.
    /// </summary>
    [NumosSerialize("Volumes")]
    internal CubicMetre[] CheckpointVolumes
    {
        get
        {
            var volumes = new CubicMetre[SlotCapacity];
            for (int page = 0; page < _pageVolumes.Length; page++)
                Array.Copy(_pageVolumes[page], 0, volumes, page * PageSize, PageSize);

            return volumes;
        }
    }

    /// <summary>
    ///     The generation of every slot, free ones included, so handles keep their meaning across a restore.
    /// </summary>
    [NumosSerialize("Generations")]
    internal uint[] CheckpointGenerations => _generations.AsSpan().ToArray();

    /// <summary>
    ///     Whether each slot holds a mixture.
    /// </summary>
    [NumosSerialize("Allocated")]
    internal bool[] CheckpointAllocated => _allocated.AsSpan().ToArray();

    /// <summary>
    ///     Releases the gas storage of every page.
    /// </summary>
    /// <exception cref="InvalidOperationException">A tick is executing.</exception>
    public void Dispose()
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("dispose the gas mixture pool");
            foreach (var page in _pages)
                page.Release();
        }
    }

    /// <summary>
    ///     Applies the owning world's detached configuration to later pool operations.
    /// </summary>
    /// <remarks>
    ///     The world applies a pending configuration at the end of a tick, so this is allowed while a tick executes.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
    internal void SetConfig(AtmosConfigSnapshot config)
    {
        lock (StateGate)
        {
            ArgumentNullException.ThrowIfNull(config);
            config.ValidateGasRegistry();
            _config = config;
        }
    }

    /// <summary>
    ///     Calculates the pressure, heat capacity, and vacuum flag of each allocated cell again, from the applied
    ///     configuration and the volume of the cell. It marks each page that holds an allocated cell changed.
    /// </summary>
    /// <remarks>
    ///     No stage refreshes a page, and the heat-only rows of a transfer commit divide by the cached heat capacity.
    ///     The world calls this after each configuration change that refreshes its grids, or else a thermal link to
    ///     the mixture adds or removes energy. A cell with a sum of moles of zero or less becomes vacuum, as in
    ///     <see cref="DerivedStateRefresh.RefreshVoxel" />.
    /// </remarks>
    internal void RefreshDerivedState()
    {
        lock (StateGate)
        {
            for (int slot = 0; slot < _allocated.Length; slot++)
            {
                if (!_allocated[slot])
                    continue;

                AtmosChunk page = _pages[slot / PageSize];
                ushort cell = (ushort)(slot % PageSize);
                page.TotalPressure[cell] = AtmosSolverMath.CalculatePressureAtVoxel(_config, CoefficientOf(slot, cell), page, cell);
                page.TotalHeatCapacity[cell] = AtmosSolverMath.CalculateHeatCapacityAtVoxel(_config, page, cell);
                page.MarkChanged();
            }
        }
    }

    /// <summary>
    ///     Gets a page by index.
    /// </summary>
    internal AtmosChunk GetPage(int index)
    {
        return _pages[index];
    }

    /// <summary>
    ///     Gets the per-cell volumes of a page. A free cell has volume zero.
    /// </summary>
    internal CubicMetre[] GetPageVolumes(int index)
    {
        return _pageVolumes[index];
    }

    /// <summary>
    ///     Allocates the lowest free slot and gives it an empty mixture.
    /// </summary>
    /// <param name="volume">The cell volume, positive and finite.</param>
    /// <param name="temperature">The initial temperature, nonnegative and finite.</param>
    /// <returns>The slot and the generation that identifies this allocation.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The volume or the temperature is invalid.</exception>
    /// <exception cref="InvalidOperationException">A tick is executing.</exception>
    internal (int Slot, uint Generation) Allocate(CubicMetre volume, Kelvin temperature)
    {
        if (!float.IsFinite(volume) || volume <= 0f)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Volume must be positive and finite.");

        if (!float.IsFinite(temperature) || temperature < 0f)
        {
            throw new ArgumentOutOfRangeException(nameof(temperature), temperature, "Temperature must be nonnegative and finite.");
        }

        lock (StateGate)
        {
            ThrowIfTickExecuting("allocate a gas mixture");

            int slot = _lowestFree;
            while (slot < SlotCapacity && _allocated[slot])
                slot++;

            if (slot == SlotCapacity)
                AppendPage();

            var page = _pages[slot / PageSize];
            var cell = (ushort)(slot % PageSize);

            page.SetVoxelClassification(cell, VoxelClassification.RoomUnassigned);
            VolumesOf(slot)[cell] = volume;
            page.Temperature[cell] = temperature;
            page.SetVoxelToVacuum(cell);

            // Release clears the fields too, but a solver view can write a free cell's fields. The new mixture must
            // start clean either way.
            page.ClearVoxelFields(cell);

            _allocated[slot] = true;
            AllocatedCount++;
            _lowestFree = slot + 1;

            page.RebuildActiveAirIndices();
            page.MarkChanged();
            return (slot, _generations[slot]);
        }
    }

    /// <summary>
    ///     Frees a slot and invalidates every handle to it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handle is stale, or a tick is executing.</exception>
    internal void Release(int slot, uint generation)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("release a gas mixture");
            var (page, cell) = Resolve(slot, generation);

            // A free cell holds no gas and no field data, so the next mixture in the slot starts empty.
            page.SetVoxelToVacuum(cell);
            page.ClearVoxelFields(cell);
            page.SetVoxelClassification(cell, VoxelClassification.RoomSolid);
            VolumesOf(slot)[cell] = 0f;
            page.Temperature[cell] = 0f;

            uint next = unchecked(_generations[slot] + 1);
            _generations[slot] = next == 0 ? 1 : next;
            _allocated[slot] = false;
            AllocatedCount--;
            if (slot < _lowestFree)
                _lowestFree = slot;

            page.RebuildActiveAirIndices();
            page.MarkChanged();
        }
    }

    /// <summary>
    ///     Tells whether a handle still names the allocation it was issued for.
    /// </summary>
    internal bool IsLive(int slot, uint generation)
    {
        lock (StateGate)
        {
            return IsLiveCore(slot, generation);
        }
    }

    /// <summary>
    ///     Lists every allocated slot with its generation, in slot order.
    /// </summary>
    internal (int Slot, uint Generation)[] GetAllocatedSlots()
    {
        lock (StateGate)
        {
            var slots = new (int Slot, uint Generation)[AllocatedCount];
            int count = 0;
            for (int slot = 0; slot < _allocated.Length; slot++)
            {
                if (_allocated[slot])
                    slots[count++] = (slot, _generations[slot]);
            }

            return slots;
        }
    }

    /// <summary>
    ///     Resolves a handle to its page and cell.
    /// </summary>
    /// <exception cref="InvalidOperationException">The handle is stale.</exception>
    internal (AtmosChunk Page, ushort Cell) Resolve(int slot, uint generation)
    {
        if (!IsLiveCore(slot, generation))
            throw new InvalidOperationException(StaleMessage);

        return (_pages[slot / PageSize], (ushort)(slot % PageSize));
    }

    /// <summary>
    ///     Tells whether a slot holds a mixture, without taking the state gate.
    /// </summary>
    /// <remarks>
    ///     A world tick holds the gate and cannot allocate or release a slot, so solver views and their worker threads
    ///     can call this. Taking the gate from a worker would deadlock against the tick thread.
    /// </remarks>
    internal bool IsAllocatedUnlocked(int slot)
    {
        return (uint)slot < (uint)_allocated.Length && _allocated[slot];
    }

    /// <summary>
    ///     Tells whether a slot holds the allocation with a generation, without taking the state gate.
    /// </summary>
    /// <remarks>
    ///     The same rule as for <see cref="IsAllocatedUnlocked" /> applies.
    /// </remarks>
    internal bool IsLiveUnlocked(int slot, uint generation)
    {
        return IsLiveCore(slot, generation);
    }

    /// <summary>
    ///     Gets a slot's current generation, without taking the state gate.
    /// </summary>
    /// <remarks>
    ///     The same rule as for <see cref="IsAllocatedUnlocked" /> applies.
    /// </remarks>
    internal uint GetGenerationUnlocked(int slot)
    {
        return _generations[slot];
    }

    internal CubicMetre GetVolume(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (_, cell) = Resolve(slot, generation);
            return VolumesOf(slot)[cell];
        }
    }

    /// <summary>
    ///     Changes the volume of a cell and recomputes its cached pressure.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="volume" /> is not positive and finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The new volume makes the pressure overflow. The cell keeps its old volume.
    /// </exception>
    internal void SetVolume(int slot, uint generation, CubicMetre volume)
    {
        if (!float.IsFinite(volume) || volume <= 0f)
            throw new ArgumentOutOfRangeException(nameof(volume), volume, "Volume must be positive and finite.");

        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            var totals = GasMixtureCells.CalculateTotals(
                _config,
                CoefficientOf(volume),
                page,
                cell,
                page.Temperature[cell]);

            VolumesOf(slot)[cell] = volume;
            GasMixtureCells.ApplyTotals(page, cell, totals);
        }
    }

    internal Kelvin GetTemperature(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            return page.Temperature[cell];
        }
    }

    /// <summary>
    ///     Sets the temperature of a cell without validating it, like the voxel mixture operation.
    /// </summary>
    /// <remarks>
    ///     As the voxel mixture operation does, this method also calculates the pressure and the heat capacity of the
    ///     cell again.
    /// </remarks>
    internal void SetTemperature(int slot, uint generation, Kelvin temperature)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            page.Temperature[cell] = temperature;
            Mole totalMoles = GasMixtureCells.GetTotalMoles(page, cell);
            Pascal pressure = totalMoles > 0f
                ? AtmosSolverMath.CalculatePressure(_config, totalMoles, temperature, CoefficientOf(slot, cell))
                : 0f;

            GasMixtureCells.ApplyTotals(
                page,
                cell,
                new GasMixtureCellTotals(
                    AtmosSolverMath.CalculateHeatCapacityAtVoxel(_config, page, cell),
                    pressure));
        }
    }

    /// <summary>
    ///     Calculates the present pressure of a cell from its gas amounts, temperature, and volume.
    /// </summary>
    internal Pascal GetPressure(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            return AtmosSolverMath.CalculatePressure(
                _config,
                GasMixtureCells.GetTotalMoles(page, cell),
                page.Temperature[cell],
                CoefficientOf(slot, cell));
        }
    }

    internal Mole GetTotalMoles(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            return GasMixtureCells.GetTotalMoles(page, cell);
        }
    }

    /// <summary>
    ///     Counts gas species with a positive amount in a cell.
    /// </summary>
    internal int GetActiveGasCount(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            return GasMixtureCells.CountActiveGases(page, cell);
        }
    }

    /// <summary>
    ///     Gets one gas amount, returning zero when the page has no channel for that species.
    /// </summary>
    internal Mole GetMoles(int slot, uint generation, int gasId)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            return GasMixtureCells.GetGasMoles(page, cell, gasId);
        }
    }

    /// <summary>
    ///     Captures a detached snapshot of a cell, with its positive gas species sorted by gas ID.
    /// </summary>
    internal VoxelGasMixtureState Capture(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            Mole totalMoles = GasMixtureCells.GetTotalMoles(page, cell);
            return new VoxelGasMixtureState(
                VolumesOf(slot)[cell],
                page.Temperature[cell],
                GasMixtureCells.CaptureGases(page, cell),
                totalMoles,
                AtmosSolverMath.CalculatePressure(
                    _config,
                    totalMoles,
                    page.Temperature[cell],
                    CoefficientOf(slot, cell)));
        }
    }

    /// <summary>
    ///     Captures the exact resolved content of a cell, including the cached totals and the page channel order.
    /// </summary>
    internal GasMixtureCellContent CaptureContent(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            var gases = new AtmosGasAmount[page.ActiveGasCount];
            for (int gas = 0; gas < gases.Length; gas++)
                gases[gas] = new AtmosGasAmount(page.ActiveGases[gas].GasId, page.ActiveGases[gas].Moles[cell]);

            return new GasMixtureCellContent(
                page.Temperature[cell],
                page.TotalPressure[cell],
                page.TotalHeatCapacity[cell],
                gases);
        }
    }

    /// <summary>
    ///     Writes recorded cell content exactly, without recomputing any cache.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Channels are created in the recorded order. A page channel the record does not name is zeroed for the
    ///         cell.
    ///     </para>
    ///     <para>
    ///         A page keeps its channel for a gas that a later configuration dropped, and the record lists every page
    ///         channel. So a recorded gas ID is valid when the registry or the page knows it. A corrupt record still
    ///         cannot create a channel for an unknown gas.
    ///     </para>
    ///     <para>
    ///         The record has no chunk fields. A recorded cell without gas resets its vacuum-cleared fields, as
    ///         <see cref="GasMixtureCells.ClearIfEmpty" /> does after a live mixture write.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentException">
    ///     A gas ID is neither registered nor a channel of the page, or an amount is negative or non-finite.
    /// </exception>
    /// <exception cref="InvalidOperationException">The handle is stale.</exception>
    internal void ApplyContent(
        int slot,
        uint generation,
        Kelvin temperature,
        Pascal pressure,
        JoulePerKelvin heatCapacity,
        IReadOnlyList<AtmosGasAmount> gases)
    {
        ArgumentNullException.ThrowIfNull(gases);
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            foreach (var gas in gases)
            {
                bool known = (uint)gas.GasId < (uint)_config.GasRegistry.Count ||
                             (gas.GasId >= 0 && page.FindGasChannel(gas.GasId) >= 0);

                if (!known || !float.IsFinite(gas.Moles) || gas.Moles < 0f)
                    throw new ArgumentException("A recorded gas mixture holds an invalid gas amount.", nameof(gases));
            }

            for (int gas = 0; gas < page.ActiveGasCount; gas++)
                page.ActiveGases[gas].Moles[cell] = 0f;

            foreach (var gas in gases)
            {
                int channel = page.GetOrCreateGasChannel(gas.GasId);
                page.ActiveGases[channel].Moles[cell] = gas.Moles;
            }

            page.Temperature[cell] = temperature;
            page.TotalPressure[cell] = pressure;
            page.TotalHeatCapacity[cell] = heatCapacity;
            page.IsVacuum[cell] = pressure <= 0f;
            if (!GasMixtureCells.HoldsGas(page, cell))
                page.ClearVacuumFields(cell);

            page.MarkChanged();
        }
    }

    internal void SetMoles(int slot, uint generation, ReadOnlySpan<AtmosGasAmount> amounts)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            if (amounts.IsEmpty)
                return;

            var channels = new Dictionary<int, int>(page.ActiveGasCount);
            var gases = new List<AtmosGasAmount>(page.ActiveGasCount + amounts.Length);
            for (int i = 0; i < page.ActiveGasCount; i++)
            {
                var gas = page.ActiveGases[i];
                channels.Add(gas.GasId, i);
                gases.Add(new AtmosGasAmount(gas.GasId, gas.Moles[cell]));
            }

            foreach (var amount in amounts)
            {
                if ((uint)amount.GasId >= (uint)_config.GasRegistry.Count ||
                    !float.IsFinite(amount.Moles) || amount.Moles < 0f)
                    throw new ArgumentOutOfRangeException(nameof(amounts), "Invalid gas ID or mole amount.");

                if (channels.TryGetValue(amount.GasId, out int channel))
                    gases[channel] = amount;
                else if (amount.Moles > 0f)
                {
                    channels.Add(amount.GasId, gases.Count);
                    gases.Add(amount);
                }
            }

            // Channel order determines the rounding of both sums.
            Mole totalMoles = 0f;
            JoulePerKelvin heatCapacity = 0f;
            foreach (var gas in gases)
            {
                if (gas.Moles <= 0f)
                    continue;

                totalMoles += gas.Moles;
                heatCapacity = GasPhysics.AddHeatCapacity(
                    heatCapacity, gas.Moles, _config.GetMolarHeatCapacityAtConstantVolume(gas.GasId));
            }

            Kelvin temperature = page.Temperature[cell];
            var totals = GasMixtureCells.FinishTotals(
                _config, CoefficientOf(slot, cell), temperature, totalMoles, heatCapacity);
            ApplyContent(slot, generation, temperature, totals.Pressure, totals.HeatCapacity, gases);
        }
    }

    /// <summary>
    ///     Replaces one species amount and refreshes the cached heat capacity and pressure.
    /// </summary>
    internal void SetMoles(int slot, uint generation, int gasId, Mole moles)
    {
        Debug.Assert(gasId >= 0);
        Debug.Assert(float.IsFinite(moles) && moles >= 0f);
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            GasMixtureCells.SetMoles(_config, CoefficientOf(slot, cell), page, cell, gasId, moles);
        }
    }

    /// <summary>
    ///     Applies a signed mole adjustment, clamping the resulting amount at zero.
    /// </summary>
    internal void AdjustMoles(int slot, uint generation, int gasId, Mole deltaMoles)
    {
        Debug.Assert(gasId >= 0);
        Debug.Assert(float.IsFinite(deltaMoles));
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            GasMixtureCells.AdjustMoles(_config, CoefficientOf(slot, cell), page, cell, gasId, deltaMoles);
        }
    }

    /// <summary>
    ///     Adds gas at a temperature and heat-capacity-weights the resulting mixture temperature.
    /// </summary>
    internal void AddGas(int slot, uint generation, int gasId, Mole moles, Kelvin temperature)
    {
        Debug.Assert(gasId >= 0);
        Debug.Assert(float.IsFinite(moles) && moles > 0f);
        Debug.Assert(float.IsFinite(temperature) && temperature >= 0f);
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            GasMixtureCells.AddGas(_config, CoefficientOf(slot, cell), page, cell, gasId, moles, temperature);
        }
    }

    /// <summary>
    ///     Removes every gas amount from a cell.
    /// </summary>
    internal void Clear(int slot, uint generation)
    {
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            GasMixtureCells.Clear(page, cell);
        }
    }

    /// <summary>
    ///     Replaces the complete mixture of a cell from a detached list of gas amounts.
    /// </summary>
    internal void Replace(int slot, uint generation, Kelvin temperature, KeyValuePair<int, Mole>[] gases)
    {
        Debug.Assert(gases != null);
        lock (StateGate)
        {
            var (page, cell) = Resolve(slot, generation);
            GasMixtureCells.Replace(_config, CoefficientOf(slot, cell), page, cell, temperature, gases);
        }
    }

    /// <summary>
    ///     Starts a tick whose stages the owning world coordinates.
    /// </summary>
    /// <param name="tickCount">The tick number the world's kernels are on.</param>
    /// <exception cref="InvalidOperationException">A tick is already executing.</exception>
    internal void BeginTick(long tickCount)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("run a recursive pool tick");
            _isTickExecuting = true;
            TickCount = tickCount;
        }
    }

    /// <summary>
    ///     Ends the tick that <see cref="BeginTick" /> started.
    /// </summary>
    internal void CompleteTick()
    {
        lock (StateGate)
        {
            _isTickExecuting = false;
        }
    }

    /// <summary>
    ///     Copies every page and slot into a detached checkpoint.
    /// </summary>
    internal AtmosGasMixturePoolCheckpoint CaptureCheckpoint()
    {
        lock (StateGate)
        {
            return AtmosGasMixturePoolCheckpoint.Capture(this);
        }
    }

    /// <summary>
    ///     Checks that a checkpoint can be installed, without touching any pool.
    /// </summary>
    /// <exception cref="ArgumentException">The checkpoint is inconsistent.</exception>
    internal static void ValidateCheckpoint(AtmosGasMixturePoolCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        try
        {
            checkpoint.Validate();
        }
        catch (InvalidDataException exception)
        {
            throw new ArgumentException(exception.Message, nameof(checkpoint), exception);
        }
    }

    /// <summary>
    ///     Replaces every page and slot with a checkpoint's.
    /// </summary>
    /// <remarks>
    ///     A handle issued before the restore stays valid exactly when the checkpoint holds the same generation in an
    ///     allocated slot. The pool keeps the configuration the world applied before this call. A failure before the
    ///     swap leaves the pool as it was.
    /// </remarks>
    /// <exception cref="ArgumentException">The checkpoint is inconsistent.</exception>
    /// <exception cref="InvalidOperationException">A tick is executing.</exception>
    internal void RestoreCheckpoint(AtmosGasMixturePoolCheckpoint checkpoint)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("restore the gas mixture pool");
            ValidateCheckpoint(checkpoint);
            InstallPreparedCheckpoint(PrepareCheckpoint(checkpoint));
        }
    }

    /// <summary>
    ///     Materializes a validated checkpoint's pages without touching any pool.
    /// </summary>
    /// <param name="checkpoint">A checkpoint that already passed <see cref="ValidateCheckpoint" />.</param>
    /// <returns>
    ///     The pages and slot arrays, ready for <see cref="InstallPreparedCheckpoint" />. Call
    ///     <see cref="PreparedCheckpoint.Release" /> if they are never installed.
    /// </returns>
    internal static PreparedCheckpoint PrepareCheckpoint(AtmosGasMixturePoolCheckpoint checkpoint)
    {
        // Materialize everything before replacing anything observable.
        var pages = new AtmosChunk[checkpoint.Pages.Count];
        var pageVolumes = new CubicMetre[pages.Length][];
        try
        {
            for (int index = 0; index < pages.Length; index++)
            {
                pages[index] = checkpoint.Pages[index].Materialize();
                pageVolumes[index] = new CubicMetre[PageSize];
                for (int cell = 0; cell < PageSize; cell++)
                    pageVolumes[index][cell] = checkpoint.Volumes[index * PageSize + cell];
            }
        }
        catch
        {
            foreach (var page in pages)
                page?.Release();

            throw;
        }

        return new PreparedCheckpoint(pages, pageVolumes, checkpoint.Generations.ToArray(), checkpoint.Allocated.ToArray());
    }

    /// <summary>
    ///     Swaps prepared pages in for the pool and releases the previous ones.
    /// </summary>
    /// <param name="prepared">Pages from <see cref="PrepareCheckpoint" />.</param>
    /// <remarks>The pool takes ownership of the prepared pages.</remarks>
    /// <exception cref="InvalidOperationException">A tick is executing, or the pages were already used.</exception>
    internal void InstallPreparedCheckpoint(PreparedCheckpoint prepared)
    {
        lock (StateGate)
        {
            ThrowIfTickExecuting("restore the gas mixture pool");
            prepared.Take(out var pages, out var pageVolumes, out var generations, out var allocated);

            var previous = _pages;
            _pages = pages;
            _pageVolumes = pageVolumes;
            _generations = generations;
            _allocated = allocated;

            AllocatedCount = 0;
            _lowestFree = -1;
            for (int slot = 0; slot < _allocated.Length; slot++)
            {
                if (_allocated[slot])
                    AllocatedCount++;
                else if (_lowestFree < 0)
                    _lowestFree = slot;
            }

            if (_lowestFree < 0)
                _lowestFree = _allocated.Length;

            foreach (var page in previous)
                page.Release();
        }
    }

    private bool IsLiveCore(int slot, uint generation)
    {
        return (uint)slot < (uint)SlotCapacity && _allocated[slot] && _generations[slot] == generation;
    }

    private static PascalPerMoleKelvin CoefficientOf(CubicMetre volume)
    {
        return AtmosPhysicalConstants.MolarGasConstant / volume;
    }

    // The unit analyzer loses the element quantity through a jagged index, so callers go through a plain array.
    private CubicMetre[] VolumesOf(int slot)
    {
        return _pageVolumes[slot / PageSize];
    }

    private PascalPerMoleKelvin CoefficientOf(int slot, ushort cell)
    {
        return CoefficientOf(VolumesOf(slot)[cell]);
    }

    private void AppendPage()
    {
        int pageIndex = _pages.Length;
        var page = new AtmosChunk(PageSize, 1, 1);
        page.InitializeConstructed(new Int3(pageIndex, 0, 0));
        page.SetChunkClassification(VoxelClassification.RoomSolid);
        page.Wake();

        Array.Resize(ref _pages, pageIndex + 1);
        Array.Resize(ref _pageVolumes, pageIndex + 1);
        _pages[pageIndex] = page;
        _pageVolumes[pageIndex] = new CubicMetre[PageSize];

        int oldCapacity = _generations.Length;
        Array.Resize(ref _generations, oldCapacity + PageSize);
        Array.Resize(ref _allocated, oldCapacity + PageSize);
        Array.Fill(_generations, 1u, oldCapacity, PageSize);
    }

    private void ThrowIfTickExecuting(string operation)
    {
        if (_isTickExecuting)
            throw new InvalidOperationException($"A solver callback cannot {operation}.");
    }

    /// <summary>
    ///     A checkpoint's pages and slot arrays, materialized and not yet owned by any pool.
    /// </summary>
    internal sealed class PreparedCheckpoint
    {
        private bool[]? _allocated;
        private uint[]? _generations;
        private CubicMetre[][]? _pageVolumes;
        private AtmosChunk[]? _pages;

        internal PreparedCheckpoint(
            AtmosChunk[] pages,
            CubicMetre[][] pageVolumes,
            uint[] generations,
            bool[] allocated)
        {
            _pages = pages;
            _pageVolumes = pageVolumes;
            _generations = generations;
            _allocated = allocated;
        }

        /// <summary>
        ///     Hands the storage to the installing pool.
        /// </summary>
        /// <exception cref="InvalidOperationException">The storage was already installed or released.</exception>
        internal void Take(
            out AtmosChunk[] pages,
            out CubicMetre[][] pageVolumes,
            out uint[] generations,
            out bool[] allocated)
        {
            if (_pages is null || _pageVolumes is null || _generations is null || _allocated is null)
                throw new InvalidOperationException("The prepared checkpoint was already used.");

            pages = _pages;
            pageVolumes = _pageVolumes;
            generations = _generations;
            allocated = _allocated;
            _pages = null;
            _pageVolumes = null;
            _generations = null;
            _allocated = null;
        }

        /// <summary>
        ///     Releases the pages of a checkpoint that was never installed. Does nothing after installation.
        /// </summary>
        internal void Release()
        {
            var pages = _pages;
            _pages = null;
            _pageVolumes = null;
            _generations = null;
            _allocated = null;
            if (pages == null)
                return;

            foreach (var page in pages)
                page.Release();
        }
    }
}
