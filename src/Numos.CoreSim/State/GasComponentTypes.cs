using System.Diagnostics.CodeAnalysis;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.State;

/// <summary>
///     Maps gas component keys to the types that read them, so a world archive load can read each saved gas component
///     as a value.
/// </summary>
/// <remarks>
///     <para>
///         Usually, it is not necessary for the host to register anything. The module initializer that the generator
///         adds to an assembly registers each <see cref="GasComponentAttribute" /> struct in it when code in that
///         assembly first runs. <see cref="Register{T}" /> is for two cases: a struct with a module initializer that
///         runs after a file loads, and a key that two assemblies claim.
///     </para>
///     <para>
///         A key with no registered type stops the load. A load that ignores a component makes the solvers do
///         different work, and the replay then does not agree with the recording.
///     </para>
/// </remarks>
public sealed class GasComponentTypes
{
    // Numos only reads this instance and does not give it to a caller, so it can be the "no host registrations"
    // registry and nothing changes it.
    internal static readonly GasComponentTypes NoHostRegistrations = new();

    private static readonly Lock DefaultsLock = new();
    private static readonly Dictionary<string, Entry> Defaults = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    ///     Gets the registered keys. These include each component that a generated module initializer registers.
    /// </summary>
    public IReadOnlyCollection<string> Keys
    {
        get
        {
            var keys = new SortedSet<string>(_entries.Keys, StringComparer.Ordinal);
            lock (DefaultsLock)
                keys.UnionWith(Defaults.Keys);

            return keys;
        }
    }

    /// <summary>
    ///     Registers <typeparamref name="T" /> and its key with all registries.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <remarks>
    ///     Generated module initializers call this method, and a host does not usually call it. A second type that
    ///     claims a key does not throw here, because a throw here stops the load of the assembly. A load of a component
    ///     with that key throws and names the two types, until a registry selects one with <see cref="Register{T}" />.
    /// </remarks>
    public static void RegisterDefault<T>() where T : struct, IGasComponent<T>
    {
        Entry entry = CreateEntry<T>();
        lock (DefaultsLock)
        {
            if (!Defaults.TryGetValue(entry.Key, out Entry? existing))
                Defaults.Add(entry.Key, entry);
            else if (existing.Type != typeof(T))
                Defaults[entry.Key] = existing with { Conflict = typeof(T) };
        }
    }

    /// <summary>
    ///     Registers <typeparamref name="T" /> with this registry under its key.
    /// </summary>
    /// <typeparam name="T">A <see cref="GasComponentAttribute" /> struct.</typeparam>
    /// <returns>This registry, for chaining.</returns>
    /// <remarks>
    ///     A second registration of the same type does nothing. When two assemblies register different types with one
    ///     key, a registration of one of them here sets the type that this registry loads.
    /// </remarks>
    /// <exception cref="ArgumentException">The key has a different registered type.</exception>
    public GasComponentTypes Register<T>() where T : struct, IGasComponent<T>
    {
        Entry entry = CreateEntry<T>();
        Entry? existing = _entries.GetValueOrDefault(entry.Key);
        if (existing is null)
        {
            lock (DefaultsLock)
            {
                if (Defaults.TryGetValue(entry.Key, out Entry? fallback) && fallback.Conflict is null)
                    existing = fallback;
            }
        }

        if (existing is not null && existing.Type != typeof(T))
        {
            throw new ArgumentException(
                $"Gas component key '{entry.Key}' is already registered to {existing.Type}, not {typeof(T)}.");
        }

        _entries[entry.Key] = entry;
        return this;
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a load can read <paramref name="key" />: one type is registered with it, and
    ///     no second type claims it.
    /// </summary>
    /// <param name="key">The component key.</param>
    /// <returns><see langword="true" /> if a load can read components saved with <paramref name="key" />.</returns>
    public bool Contains(string key)
    {
        return Find(key) is not null;
    }

    /// <summary>
    ///     Gets the member descriptors of the type registered with <paramref name="key" />.
    /// </summary>
    /// <param name="key">The component key.</param>
    /// <param name="members">
    ///     The descriptors, as <see cref="NumosState.StateMembers{T}" /> returns them, or <see langword="null" />.
    /// </param>
    /// <returns>
    ///     <see langword="true" /> when <see cref="Contains" /> is <see langword="true" /> for <paramref name="key" />.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    public bool TryGetMembers(string key, [NotNullWhen(true)] out IReadOnlyList<AtmosStateMember>? members)
    {
        members = Find(key)?.Members();
        return members is not null;
    }

    /// <summary>
    ///     Makes an entry that holds the default value of the component registered with <paramref name="key" />:
    ///     <c>new T()</c> of its struct.
    /// </summary>
    /// <param name="key">The component key.</param>
    /// <param name="entry">The entry, or <see langword="null" />.</param>
    /// <returns>
    ///     <see langword="true" /> when <see cref="Contains" /> is <see langword="true" /> for <paramref name="key" />.
    /// </returns>
    /// <remarks>
    ///     Give the entry to <see cref="GasRegistry.SetComponent(int, GasComponentEntry)" /> to add the component to a
    ///     gas.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    public bool TryCreateDefault(string key, [NotNullWhen(true)] out GasComponentEntry? entry)
    {
        entry = Find(key)?.CreateDefault();
        return entry is not null;
    }

    /// <summary>
    ///     Reads the component saved with <paramref name="key" /> after it examines the schema fingerprint.
    /// </summary>
    /// <param name="key">The key of the saved data.</param>
    /// <param name="fingerprint">The schema fingerprint saved with the data.</param>
    /// <param name="reader">The reader, positioned at the component's state.</param>
    /// <returns>The component entry.</returns>
    /// <exception cref="NotSupportedException">No type is registered for <paramref name="key" />.</exception>
    /// <exception cref="InvalidDataException">
    ///     The data is malformed, or the registered type has a different schema fingerprint.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     Two types claim <paramref name="key" />, and no registry selects one.
    /// </exception>
    internal GasComponentEntry Read(string key, ulong fingerprint, ref StateReader reader)
    {
        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            lock (DefaultsLock)
                Defaults.TryGetValue(key, out entry);
        }

        if (entry is null)
        {
            throw new NotSupportedException(
                $"The file contains gas component '{key}', but no type is registered for that key. " +
                "Register it in NumosReplayReadOptions.GasComponents before loading. " +
                "If the assembly that declares the key has not run yet or is not referenced, calling its generated " +
                "<assembly name>.NumosModule.EnsureRegistered() before loading fixes the first case.");
        }

        if (entry.Conflict is { } conflict)
        {
            throw new InvalidOperationException(
                $"Gas component key '{key}' is claimed by both {entry.Type} and {conflict}. Register the one to load " +
                "with NumosReplayReadOptions.GasComponents.Register<T>().");
        }

        if (entry.Fingerprint() != fingerprint)
        {
            throw new InvalidDataException(
                $"Gas component '{key}' was saved with a different schema than {entry.Type} has now " +
                $"(saved fingerprint {fingerprint:X16}, current {entry.Fingerprint():X16}).");
        }

        return entry.Read(ref reader);
    }

    /// <summary>
    ///     Gets the entry that a load uses for <paramref name="key" />, or <see langword="null" /> when no type is
    ///     registered or two types claim the key.
    /// </summary>
    private Entry? Find(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_entries.TryGetValue(key, out Entry? entry))
            return entry;

        lock (DefaultsLock)
            return Defaults.TryGetValue(key, out entry) && entry.Conflict is null ? entry : null;
    }

    private static Entry CreateEntry<T>() where T : struct, IGasComponent<T>
    {
        string key = GasComponentEntry<T>.KeyOf();
        return new Entry(
            key,
            typeof(T),
            static () => T.SchemaFingerprint,
            static (ref StateReader reader) => new GasComponentEntry<T>(T.ReadState(ref reader, null)),
            static () => T.StateMembers,
            static () => new GasComponentEntry<T>(new T()));
    }

    private delegate GasComponentEntry ReadComponent(ref StateReader reader);

    private sealed record Entry(
        string Key, Type Type, Func<ulong> Fingerprint, ReadComponent Read,
        Func<IReadOnlyList<AtmosStateMember>> Members, Func<GasComponentEntry> CreateDefault, Type? Conflict = null);
}
