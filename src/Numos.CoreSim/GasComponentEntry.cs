using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim;

/// <summary>
///     One gas component attached to a gas, without its static type, for tools and reports.
/// </summary>
/// <remarks>
///     Numos does not change an entry, so registries and configuration snapshots use the same entries and do not copy
///     them. Use <see cref="IGasRegistry.TryGetComponent{T}" /> to read a component with its type.
/// </remarks>
public abstract class GasComponentEntry
{
    private protected GasComponentEntry()
    {
    }

    /// <summary>
    ///     Makes an entry for a component, so a tool can give components of different types to
    ///     <see cref="GasRegistry.SetComponent(int, GasComponentEntry)" /> in one list.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <param name="component">The component. Numos stores it as given and does not validate it.</param>
    /// <returns>The entry. It holds a copy of <paramref name="component" />.</returns>
    /// <example>
    ///     <code>
    ///     GasComponentEntry entry = GasComponentEntry.Create(new RadiationGas { AbsorptionCoefficient = 0.3f });
    ///     config.GasRegistry.SetComponent(plasma, entry);
    ///     </code>
    /// </example>
    public static GasComponentEntry Create<T>(T component) where T : struct, IGasComponent<T>
    {
        return new GasComponentEntry<T>(component);
    }

    /// <summary>
    ///     Gets the component key from the <see cref="GasComponentAttribute" /> of the component type.
    /// </summary>
    public abstract string Key { get; }

    /// <summary>
    ///     Gets the component struct type.
    /// </summary>
    public abstract Type ComponentType { get; }

    /// <summary>
    ///     Gets a boxed copy of the component.
    /// </summary>
    public abstract object Value { get; }

    /// <summary>
    ///     Gets the member descriptors of the component type, as <see cref="NumosState.StateMembers{T}" /> returns
    ///     them.
    /// </summary>
    public abstract IReadOnlyList<AtmosStateMember> Members { get; }

    /// <summary>
    ///     Returns a new entry with one changed member in its component.
    /// </summary>
    /// <param name="member">A descriptor from <see cref="Members" />.</param>
    /// <param name="value">The new value, boxed as the member's <see cref="AtmosStateMember.ValueType" />.</param>
    /// <returns>The new entry. This entry does not change.</returns>
    /// <remarks>
    ///     The method builds the copy as <see cref="AtmosStateMember.WithValue" /> builds it. Numos does not validate
    ///     the value, as for <see cref="Create{T}" />.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="member" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="member" /> is not in <see cref="Members" />, or it has no
    ///     <see cref="AtmosStateMember.WithValue" />.
    /// </exception>
    /// <exception cref="InvalidCastException"><paramref name="value" /> is not of the member's type.</exception>
    public abstract GasComponentEntry With(AtmosStateMember member, object? value);

    internal abstract ulong SchemaFingerprint { get; }

    internal abstract void WriteState<TSink>(ref TSink sink) where TSink : struct, IStateSink;

    internal abstract bool StateEquals(GasComponentEntry other);

    /// <summary>
    ///     Compares two entries with the same key: by component state when the two have the same type, and by type name
    ///     if not.
    /// </summary>
    internal abstract int CompareState(GasComponentEntry other);

    /// <summary>
    ///     Builds the boxed <see cref="GasComponentColumn{T}" /> for this entry's key from each gas that holds the
    ///     key.
    /// </summary>
    /// <exception cref="ArgumentException">Two gases hold different component types with the key.</exception>
    internal abstract object BuildColumn(int gasCount, List<(int GasId, GasComponentEntry Entry)> holders);
}

internal sealed class GasComponentEntry<T> : GasComponentEntry where T : struct, IGasComponent<T>
{
    /// <exception cref="InvalidOperationException"><typeparamref name="T" /> has no key.</exception>
    public GasComponentEntry(T component)
    {
        Component = component;
        Key = KeyOf();
    }

    public T Component { get; }

    public override string Key { get; }

    public override Type ComponentType => typeof(T);

    public override object Value => Component;

    public override IReadOnlyList<AtmosStateMember> Members => T.StateMembers;

    internal override ulong SchemaFingerprint => T.SchemaFingerprint;

    /// <exception cref="InvalidOperationException"><typeparamref name="T" /> has no key.</exception>
    public static string KeyOf()
    {
        string? key = T.StateKey;
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"{typeof(T)} has no [GasComponent] key.");

        return key;
    }

    public override GasComponentEntry With(AtmosStateMember member, object? value)
    {
        ArgumentNullException.ThrowIfNull(member);
        if (!T.StateMembers.Contains(member))
            throw new ArgumentException($"Member '{member.Name}' is not a member of {typeof(T)}.", nameof(member));

        if (member.WithValue is not { } withValue)
        {
            throw new ArgumentException(
                $"Member '{member.Name}' of {typeof(T)} is read-only to tools.", nameof(member));
        }

        return new GasComponentEntry<T>((T)withValue(Component, value));
    }

    internal override void WriteState<TSink>(ref TSink sink) => T.WriteState(ref sink, Component);

    internal override bool StateEquals(GasComponentEntry other) =>
        other is GasComponentEntry<T> typed && T.StateEquals(Component, typed.Component);

    internal override int CompareState(GasComponentEntry other)
    {
        if (other is GasComponentEntry<T> typed)
            return T.CompareState(Component, typed.Component);

        int result = string.CompareOrdinal(typeof(T).FullName, other.ComponentType.FullName);
        return result != 0 ? result : 1;
    }

    internal override object BuildColumn(int gasCount, List<(int GasId, GasComponentEntry Entry)> holders)
    {
        var values = new T[gasCount];
        var present = new bool[gasCount];
        foreach ((int gasId, GasComponentEntry entry) in holders)
        {
            if (entry is not GasComponentEntry<T> typed)
            {
                throw new ArgumentException(
                    $"Gas component key '{Key}' is held by both {typeof(T)} and {entry.ComponentType}.");
            }

            values[gasId] = typed.Component;
            present[gasId] = true;
        }

        return new GasComponentColumn<T>(values, present, holders.Count);
    }
}

/// <summary>
///     The component of one type for each gas of a configuration snapshot, indexed by gas ID.
/// </summary>
/// <typeparam name="T">The component type.</typeparam>
/// <remarks>
///     The configuration snapshot builds the columns one time, when it captures the configuration, so a read is an
///     array lookup. The default value is an empty column.
/// </remarks>
public readonly struct GasComponentColumn<T> where T : struct, IGasComponent<T>
{
    private readonly T[]? _values;
    private readonly bool[]? _present;

    internal GasComponentColumn(T[] values, bool[] present, int count)
    {
        _values = values;
        _present = present;
        Count = count;
    }

    /// <summary>
    ///     Gets the number of gases that have the component.
    /// </summary>
    public int Count { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the gas has the component.
    /// </summary>
    /// <param name="gasId">The gas ID. An ID that is not in the registry has no component.</param>
    /// <returns><see langword="true" /> if the gas has the component.</returns>
    public bool Has(int gasId)
    {
        return _present is { } present && (uint)gasId < (uint)present.Length && present[gasId];
    }

    /// <summary>
    ///     Gets the component of a gas.
    /// </summary>
    /// <param name="gasId">The gas ID. An ID that is not in the registry has no component.</param>
    /// <param name="component">The component, or <see langword="default" /> when the gas has none.</param>
    /// <returns><see langword="true" /> if the gas has the component.</returns>
    public bool TryGet(int gasId, out T component)
    {
        if (Has(gasId))
        {
            component = _values![gasId];
            return true;
        }

        component = default;
        return false;
    }
}
