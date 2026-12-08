using System.Diagnostics.CodeAnalysis;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.State;

/// <summary>
///     Maps solver configuration keys to the types that read them, so a world archive load can turn each saved
///     configuration into an object again.
/// </summary>
/// <remarks>
///     <para>
///         Usually, it is not necessary to register a type. A module initializer that the generator adds to the
///         assembly registers each solver configuration with <see cref="NumosSerializeAttribute" /> members. Thus Numos
///         knows the configuration when that assembly is in use. <see cref="Register{T}" /> is for a type whose
///         assembly did not run before a file loads, or that the generator cannot name (private nested types).
///     </para>
///     <para>
///         A key with no registered type stops the load. If the load ignores a configuration, the solvers do different
///         work, and the replay does not agree with the recording.
///     </para>
/// </remarks>
public sealed class SolverConfigurationTypes
{
    // Only read from, never handed out, so it can stand in for "no host registrations" without anyone mutating it.
    internal static readonly SolverConfigurationTypes NoHostRegistrations = new();

    private static readonly object DefaultsLock = new();
    private static readonly Dictionary<string, Entry> Defaults = new(StringComparer.Ordinal);
    private static readonly Dictionary<Type, Func<IAtmosSolverConfiguration>> Factories = [];

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>
    ///     Gets the registered keys, including every configuration registered by a generated module initializer.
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
    ///     Registers <typeparamref name="T" /> with every registry, under its key.
    /// </summary>
    /// <typeparam name="T">A solver configuration with <see cref="NumosSerializeAttribute" /> members.</typeparam>
    /// <remarks>
    ///     Generated module initializers call this. Hosts rarely need to. A second type that claims a key already taken
    ///     does not throw here, because that would fail the load of the whole assembly. Loading a configuration under
    ///     that key does throw, until a registry picks one with <see cref="Register{T}" />.
    /// </remarks>
    public static void RegisterDefault<T>() where T : IAtmosSolverConfiguration, INumosState<T>
    {
        RegisterDefaultCore<T>(null);
    }

    /// <summary>
    ///     Registers <typeparamref name="T" /> with all registries, with its key, and with the factory that
    ///     <see cref="TryCreateDefault" /> calls.
    /// </summary>
    /// <typeparam name="T">A solver configuration with <see cref="NumosSerializeAttribute" /> members.</typeparam>
    /// <param name="createDefault">
    ///     Makes the configuration's default value. Generated code gives <c>static () =&gt; new T()</c>.
    /// </param>
    /// <remarks>
    ///     A generated module initializer calls this overload when it can write <c>new T()</c>. The type is not
    ///     abstract, it has one reachable constructor with no arguments or with only optional parameters, and that
    ///     constructor sets each required member. For all other types, it calls <see cref="RegisterDefault{T}()" />.
    ///     The key rules are the same.
    /// </remarks>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="createDefault" /> is <see langword="null" />.
    /// </exception>
    public static void RegisterDefault<T>(Func<T> createDefault) where T : IAtmosSolverConfiguration, INumosState<T>
    {
        ArgumentNullException.ThrowIfNull(createDefault);
        RegisterDefaultCore<T>(() => createDefault());
    }

    private static void RegisterDefaultCore<T>(Func<IAtmosSolverConfiguration>? createDefault)
        where T : IAtmosSolverConfiguration, INumosState<T>
    {
        Entry entry = CreateEntry<T>();
        lock (DefaultsLock)
        {
            if (createDefault is not null)
                Factories[typeof(T)] = createDefault;

            if (!Defaults.TryGetValue(entry.Key, out Entry? existing))
                Defaults.Add(entry.Key, entry);
            else if (existing.Type != typeof(T))
                Defaults[entry.Key] = existing with { Conflict = typeof(T) };
        }
    }

    /// <summary>
    ///     Registers <typeparamref name="T" /> with this registry under its key.
    /// </summary>
    /// <typeparam name="T">A solver configuration with <see cref="NumosSerializeAttribute" /> members.</typeparam>
    /// <returns>This registry, for chaining.</returns>
    /// <remarks>
    ///     Registering the same type again does nothing. When two assemblies register different types under one key,
    ///     registering one of them here settles which this registry loads.
    /// </remarks>
    /// <exception cref="ArgumentException">The key is already registered to a different type.</exception>
    public SolverConfigurationTypes Register<T>() where T : IAtmosSolverConfiguration, INumosState<T>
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
                $"Solver configuration key '{entry.Key}' is already registered to {existing.Type}, not {typeof(T)}.");
        }

        _entries[entry.Key] = entry;
        return this;
    }

    /// <summary>
    ///     Gets whether a type is registered under <paramref name="key" />.
    /// </summary>
    /// <param name="key">The configuration key.</param>
    /// <returns><see langword="true" /> when a load can read configurations saved under <paramref name="key" />.</returns>
    public bool Contains(string key)
    {
        return Find(key) is not null;
    }

    /// <summary>
    ///     Gets the member descriptors of the type registered with <paramref name="key" />.
    /// </summary>
    /// <param name="key">The configuration key.</param>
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
    ///     Makes the default value of the configuration registered with <paramref name="key" />: the value that <c>new
    ///     T()</c> builds.
    /// </summary>
    /// <param name="key">The configuration key.</param>
    /// <param name="configuration">A new instance on each call, or <see langword="null" />.</param>
    /// <returns>
    ///     <see langword="true" /> when <paramref name="key" /> is registered and its type has a factory from
    ///     <see cref="RegisterDefault{T}(Func{T})" />. A type has no factory if the generated module initializer cannot
    ///     write <c>new T()</c> for it, or if only <see cref="Register{T}" /> registered it.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="key" /> is <see langword="null" />.</exception>
    public bool TryCreateDefault(string key, [NotNullWhen(true)] out IAtmosSolverConfiguration? configuration)
    {
        configuration = null;
        if (Find(key) is not { } entry)
            return false;

        Func<IAtmosSolverConfiguration>? factory;
        lock (DefaultsLock)
            Factories.TryGetValue(entry.Type, out factory);

        configuration = factory?.Invoke();
        return configuration is not null;
    }

    /// <summary>
    ///     Reads the configuration saved under <paramref name="key" /> and checks that it reports the same key.
    /// </summary>
    /// <param name="key">The key the data was saved under.</param>
    /// <param name="reader">The reader, positioned at the configuration's state.</param>
    /// <param name="gases">Resolves gas references in the configuration.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="NotSupportedException">No type is registered for <paramref name="key" />.</exception>
    /// <exception cref="InvalidDataException">The data is malformed, or the loaded type has a different key.</exception>
    /// <exception cref="InvalidOperationException">Two types claim <paramref name="key" /> and none is chosen.</exception>
    internal IAtmosSolverConfiguration Read(string key, ref StateReader reader, IGasRegistry gases)
    {
        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            lock (DefaultsLock)
                Defaults.TryGetValue(key, out entry);
        }

        if (entry is null)
        {
            throw new NotSupportedException(
                $"The file contains solver configuration '{key}', but no type is registered for that key. " +
                "Register it in NumosReplayReadOptions.SolverConfigurations before loading. " +
                "If the assembly that declares the key has not run yet or is not referenced, calling its generated " +
                "<assembly name>.NumosModule.EnsureRegistered() before loading fixes the first case.");
        }

        if (entry.Conflict is { } conflict)
        {
            throw new InvalidOperationException(
                $"Solver configuration key '{key}' is claimed by both {entry.Type} and {conflict}. Register the one " +
                "to load with NumosReplayReadOptions.SolverConfigurations.Register<T>().");
        }

        IAtmosSolverConfiguration configuration = entry.Read(ref reader, gases);
        if (configuration.Key != key)
        {
            throw new InvalidDataException(
                $"Solver configuration saved as '{key}' loaded as {configuration.GetType()} with key '{configuration.Key}'.");
        }

        return configuration;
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

    private static Entry CreateEntry<T>() where T : IAtmosSolverConfiguration, INumosState<T>
    {
        string key = T.StateKey ?? throw new InvalidOperationException($"{typeof(T)} has no constant Key.");
        return new Entry(
            key,
            typeof(T),
            static (ref StateReader reader, IGasRegistry gases) => T.ReadState(ref reader, gases),
            static () => T.StateMembers);
    }

    private delegate IAtmosSolverConfiguration ReadConfiguration(ref StateReader reader, IGasRegistry gases);

    private sealed record Entry(
        string Key, Type Type, ReadConfiguration Read, Func<IReadOnlyList<AtmosStateMember>> Members,
        Type? Conflict = null);
}
