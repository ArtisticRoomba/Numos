using System.Diagnostics.CodeAnalysis;
using Numos.CoreSim;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.API;

/// <summary>
///     One simulation component a simulation holds, with the baseline the recording boundary compares against.
/// </summary>
/// <param name="key">The component key.</param>
/// <param name="instance">The component.</param>
internal sealed class SimulationComponentSlot(string key, INumosStateTarget instance)
{
    /// <summary>
    ///     The Debug-only baseline of the members marked <c>[NumosSerialize(HostEditable = false)]</c>.
    /// </summary>
    public ulong[]? BulkHashes;

    /// <summary>
    ///     Whether <see cref="StateHash" /> holds a baseline. A component the host created since the last boundary has
    ///     none, so the next boundary records its whole state.
    /// </summary>
    public bool HasBaseline;

    /// <summary>
    ///     The hash of the host-editable members when Numos last saw them.
    /// </summary>
    public ulong StateHash;

    public string Key { get; } = key;

    public INumosStateTarget Instance { get; } = instance;
}

public sealed partial class AtmosSimulation
{
    // Ordinal key order is the checkpoint and hash order. The list has its own lock, because a stage's workers reach it
    // while the tick thread holds the world gate.
    [NumosIgnore]
    private readonly SortedList<string, SimulationComponentSlot> _components = new(StringComparer.Ordinal);

    // A copy of the slots that the lookups examine without the lock. Each change to _components publishes a new copy
    // while it holds the lock, so a reader sees the slots of one moment. A stage reads components on each run, so its
    // lookups do not get the lock.
    [NumosIgnore]
    private SimulationComponentSlot[] _publishedComponents = [];

    /// <summary>
    ///     Gets the keys of the simulation components this simulation holds, in ordinal order.
    /// </summary>
    /// <remarks>
    ///     The list is a copy. The getter waits while a tick runs, as <see cref="GetComponent{T}" /> does. Do not
    ///     read it from the worker threads of a stage, or a deadlock occurs.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    public IReadOnlyList<string> ComponentKeys
    {
        get
        {
            lock (World.Gate)
            {
                ThrowIfDisposed();
                lock (_components)
                    return [.. _components.Keys];
            }
        }
    }

    /// <summary>
    ///     Gets the published slots in ordinal key order, without the lock or a copy.
    /// </summary>
    internal ReadOnlySpan<SimulationComponentSlot> PublishedComponentSlots => Volatile.Read(ref _publishedComponents);

    /// <summary>
    ///     Gets this simulation's <typeparamref name="T" /> component, and creates it on first use.
    /// </summary>
    /// <typeparam name="T">A <see cref="SimulationComponentAttribute" /> class.</typeparam>
    /// <returns>The one instance of <typeparamref name="T" /> this simulation holds.</returns>
    /// <remarks>
    ///     <para>
    ///         Call it from host code between ticks. In a stage, use <see cref="AtmosWorldSolverContext.Get{T}" />.
    ///     </para>
    ///     <para>
    ///         The call waits while a tick runs on a different thread. The other component members of this class
    ///         wait the same way. Do not call them from the worker threads of a stage, or a deadlock occurs.
    ///     </para>
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Another class holds the key of <typeparamref name="T" /> in this simulation or in
    ///     <see cref="SimulationComponentCatalog" />, or a solver callback asked for a suspended grid's component.
    /// </exception>
    /// <example>
    ///     <code>
    ///     var pipes = simulation.GetComponent&lt;PipeNetwork&gt;();
    ///     pipes.NextId = 100;
    ///     </code>
    /// </example>
    public T GetComponent<T>() where T : class, ISimulationComponentDefinition<T>
    {
        lock (World.Gate)
        {
            ThrowIfCannotEdit();
            return GetOrCreateComponent<T>();
        }
    }

    /// <summary>
    ///     Gets this simulation's <typeparamref name="T" /> component when it has one.
    /// </summary>
    /// <param name="component">The component, or <see langword="null" /> when the simulation has none.</param>
    /// <typeparam name="T">A <see cref="SimulationComponentAttribute" /> class.</typeparam>
    /// <returns><see langword="true" /> when the simulation holds the component.</returns>
    /// <remarks>
    ///     The call does not make a component. It waits while a tick runs, as <see cref="GetComponent{T}" /> does.
    ///     Do not call it from the worker threads of a stage, or a deadlock occurs.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Another class holds the key of <typeparamref name="T" />, or a solver callback tried to access a
    ///     suspended grid's component.
    /// </exception>
    public bool TryGetComponent<T>([NotNullWhen(true)] out T? component) where T : class, ISimulationComponentDefinition<T>
    {
        lock (World.Gate)
        {
            ThrowIfCannotEdit();
            return TryGetComponentCore(out component);
        }
    }

    /// <summary>
    ///     Drops this simulation's <typeparamref name="T" /> component.
    /// </summary>
    /// <typeparam name="T">A <see cref="SimulationComponentAttribute" /> class.</typeparam>
    /// <returns><see langword="true" /> when the simulation held the component.</returns>
    /// <remarks>
    ///     The call waits while a tick runs, as <see cref="GetComponent{T}" /> does. Do not call it from the worker
    ///     threads of a stage, or a deadlock occurs.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Another class holds the key of <typeparamref name="T" />, or a solver callback tried to access a
    ///     suspended grid's component.
    /// </exception>
    public bool RemoveComponent<T>() where T : class, ISimulationComponentDefinition<T>
    {
        lock (World.Gate)
        {
            ThrowIfCannotEdit();
            string key = T.ComponentKey;
            SimulationComponentSlot? removed;
            lock (_components)
            {
                if (!_components.TryGetValue(key, out removed))
                    return false;

                _ = Cast<T>(removed);
                _components.Remove(key);
                PublishComponents();
            }

            World.RecordComponentRemoved(this, removed);
            return true;
        }
    }

    /// <summary>
    ///     Finds the component under <paramref name="key" />, with descriptors of its <c>[NumosSerialize]</c> members.
    /// </summary>
    /// <param name="key">The component key.</param>
    /// <param name="component">The component, or <see langword="null" /> when the simulation has none.</param>
    /// <param name="members">
    ///     One descriptor per marked member, in declaration order. The list is empty for a component that marks nothing,
    ///     and when the method returns false.
    /// </param>
    /// <returns><see langword="true" /> when the simulation holds a component under <paramref name="key" />.</returns>
    /// <remarks>
    ///     The call does not make a component. Write members from host code between ticks. The call waits for a tick
    ///     that runs, as <see cref="GetComponent{T}" /> does. Do not call it from the worker threads of a stage, or a
    ///     deadlock occurs.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">A solver requested a suspended grid's component.</exception>
    public bool TryGetComponentState(
        string key, [NotNullWhen(true)] out object? component, out IReadOnlyList<AtmosStateMember> members)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (World.Gate)
        {
            ThrowIfCannotEdit();
            if (FindPublishedComponent(key) is not { } slot)
            {
                component = null;
                members = [];
                return false;
            }

            component = slot.Instance;
            members = (slot.Instance as INumosStateDescribed)?.StateMembers ?? [];
            return true;
        }
    }

    /// <summary>
    ///     Gets or creates the component without the world gate, for host code that holds it and for stages.
    /// </summary>
    internal T GetOrCreateComponent<T>() where T : class, ISimulationComponentDefinition<T>
    {
        string key = T.ComponentKey;
        if (FindPublishedComponent(key) is { } published)
            return Cast<T>(published);

        lock (_components)
        {
            if (_components.TryGetValue(key, out SimulationComponentSlot? slot))
                return Cast<T>(slot);

            // A restore or a replayed edit creates the component by key, so the catalog must know the class.
            SimulationComponentCatalog.Register<T>();
            T created = T.CreateComponent();
            _components.Add(key, new SimulationComponentSlot(key, created));
            PublishComponents();
            return created;
        }
    }

    /// <summary>
    ///     Finds the component without the world gate.
    /// </summary>
    internal bool TryGetComponentCore<T>([NotNullWhen(true)] out T? component) where T : class, ISimulationComponentDefinition<T>
    {
        if (FindPublishedComponent(T.ComponentKey) is { } slot)
        {
            component = Cast<T>(slot);
            return true;
        }

        component = null;
        return false;
    }

    /// <summary>
    ///     Captures the state of each component in ordinal key order, for the grid checkpoint of this simulation.
    /// </summary>
    internal AtmosComponentCheckpoint[] CaptureComponentCheckpoints()
    {
        ReadOnlySpan<SimulationComponentSlot> slots = PublishedComponentSlots;
        if (slots.IsEmpty)
            return [];

        var entries = new AtmosComponentCheckpoint[slots.Length];
        var sink = StateBinarySink.Rent(256);
        for (int index = 0; index < slots.Length; index++)
        {
            var slot = slots[index];
            entries[index] = new AtmosComponentCheckpoint(slot.Key, StateEditBaseline.Capture(slot.Instance, ref sink))
            {
                SchemaFingerprint = AtmosWorld.SchemaReport.FingerprintOf(slot.Instance),
            };
        }

        sink.Return();
        return entries;
    }

    /// <summary>
    ///     Replaces every component with <paramref name="slots" />. A restore calls this once its fallible phase has
    ///     succeeded.
    /// </summary>
    internal void InstallComponents(SortedList<string, SimulationComponentSlot> slots)
    {
        lock (_components)
        {
            _components.Clear();
            foreach (var slot in slots.Values)
                _components.Add(slot.Key, slot);

            PublishComponents();
        }
    }

    /// <summary>
    ///     Writes a recorded state payload into the component under <paramref name="key" />, and creates it from
    ///     <see cref="SimulationComponentCatalog" /> when the simulation lacks it.
    /// </summary>
    /// <exception cref="InvalidOperationException">No class is registered under the key.</exception>
    /// <exception cref="InvalidDataException">The payload is malformed.</exception>
    internal void SetComponentState(string key, ReadOnlySpan<byte> payload, IGasRegistry gases)
    {
        SimulationComponentSlot? slot = FindPublishedComponent(key);
        if (slot is not null)
        {
            StateEditBaseline.Restore(slot.Instance, payload, gases, "simulation component", key);
            return;
        }

        if (!SimulationComponentCatalog.TryCreate(key, out INumosStateTarget? created))
            throw new InvalidOperationException(SimulationComponentCatalog.DescribeUnknown(key));

        // Added only once the payload reads, so a failure leaves the simulation without the component.
        StateEditBaseline.Restore(created, payload, gases, "simulation component", key);
        lock (_components)
        {
            _components.Add(key, new SimulationComponentSlot(key, created));
            PublishComponents();
        }
    }

    /// <summary>
    ///     Drops the component under <paramref name="key" /> without recording anything.
    /// </summary>
    internal bool RemoveComponentSlot(string key)
    {
        lock (_components)
        {
            bool removed = _components.Remove(key);
            PublishComponents();
            return removed;
        }
    }

    private void ClearComponents()
    {
        lock (_components)
        {
            _components.Clear();
            PublishComponents();
        }
    }

    /// <summary>
    ///     Publishes a copy of <see cref="_components" />. Call it after each change, while you hold the lock.
    /// </summary>
    private void PublishComponents()
    {
        Volatile.Write(ref _publishedComponents, [.. _components.Values]);
    }

    /// <summary>
    ///     Finds the slot that holds <paramref name="key" /> in the published copy, without the lock, or
    ///     <see langword="null" />.
    /// </summary>
    internal SimulationComponentSlot? FindPublishedComponent(string key)
    {
        foreach (SimulationComponentSlot slot in Volatile.Read(ref _publishedComponents))
        {
            if (string.Equals(slot.Key, key))
                return slot;
        }

        return null;
    }

    private static T Cast<T>(SimulationComponentSlot slot) where T : class, ISimulationComponentDefinition<T>
    {
        return slot.Instance as T ??
               throw new InvalidOperationException(
                   $"Simulation component '{slot.Key}' is held by {slot.Instance.GetType().FullName}, not by " +
                   $"{typeof(T).FullName}.");
    }
}