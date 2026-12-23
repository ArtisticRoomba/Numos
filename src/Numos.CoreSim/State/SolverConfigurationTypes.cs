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
///         A key with no registered type stops the load.
///     </para>
/// </remarks>
public sealed class SolverConfigurationTypes
{
    // Only read from, never handed out, so it can stand in for "no host registrations" without anyone mutating it.
    internal static readonly SolverConfigurationTypes NoHostRegistrations = new();

    private static readonly Dictionary<Type, Func<IAtmosSolverConfiguration>> Factories = [];

    private readonly StateTypeRegistrations<Entry> _registrations = new("Solver configuration");

    /// <summary>
    ///     Gets the registered keys, including every configuration registered by a generated module initializer.
    /// </summary>
    public IReadOnlyCollection<string> Keys => _registrations.Keys;

    /// <summary>
    ///     Registers <typeparamref name="T" /> with every registry, under its key.
    /// </summary>
    /// <typeparam name="T">A solver configuration with <see cref="NumosSerializeAttribute" /> members.</typeparam>
    /// <remarks>
    ///     Generated module initializers call this method. A host does not usually call it.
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
    ///     Generated module initializers call this overload when <c>new T()</c> can make the type. For other types they
    ///     call <see cref="RegisterDefault{T}()" />.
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
        string key = GetKey<T>();
        Entry entry = CreateEntry<T>();
        lock (StateTypeRegistrations<Entry>.DefaultsLock)
        {
            if (createDefault is not null)
                Factories[typeof(T)] = createDefault;

            StateTypeRegistrations<Entry>.RegisterDefaultLocked(key, typeof(T), entry);
        }
    }

    /// <summary>
    ///     Registers <typeparamref name="T" /> with this registry under its key.
    /// </summary>
    /// <typeparam name="T">A solver configuration with <see cref="NumosSerializeAttribute" /> members.</typeparam>
    /// <returns>This registry, for chaining.</returns>
    /// <remarks>
    ///     Registering the same type again does nothing. When two assemblies register different types with one key, a
    ///     load of a configuration with that key throws, until a registry selects one with this method.
    /// </remarks>
    /// <exception cref="ArgumentException">The key is already registered to a different type.</exception>
    public SolverConfigurationTypes Register<T>() where T : IAtmosSolverConfiguration, INumosState<T>
    {
        _registrations.Register(GetKey<T>(), typeof(T), CreateEntry<T>());
        return this;
    }

    /// <summary>
    ///     Gets whether a type is registered under <paramref name="key" />.
    /// </summary>
    /// <param name="key">The configuration key.</param>
    /// <returns><see langword="true" /> when a load can read configurations saved under <paramref name="key" />.</returns>
    public bool Contains(string key)
    {
        return _registrations.Find(key) is not null;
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
        members = _registrations.Find(key)?.Entry.Members();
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
        if (_registrations.Find(key) is not { } registration)
            return false;

        Func<IAtmosSolverConfiguration>? factory;
        lock (StateTypeRegistrations<Entry>.DefaultsLock)
            Factories.TryGetValue(registration.Type, out factory);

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
        if (_registrations.Resolve(key) is not { } registration)
        {
            throw new NotSupportedException(
                $"The file contains solver configuration '{key}', but no type is registered for that key. " +
                "Register it in NumosReplayReadOptions.SolverConfigurations before loading. " +
                "If the assembly that declares the key has not run yet or is not referenced, calling its generated " +
                "<assembly name>.NumosModule.EnsureRegistered() before loading fixes the first case.");
        }

        if (registration.Conflict is { } conflict)
        {
            throw new InvalidOperationException(
                $"Solver configuration key '{key}' is claimed by both {registration.Type} and {conflict}. Register the one " +
                "to load with NumosReplayReadOptions.SolverConfigurations.Register<T>().");
        }

        IAtmosSolverConfiguration configuration = registration.Entry.Read(ref reader, gases);
        if (configuration.Key != key)
        {
            throw new InvalidDataException(
                $"Solver configuration saved as '{key}' loaded as {configuration.GetType()} with key '{configuration.Key}'.");
        }

        return configuration;
    }

    private static string GetKey<T>() where T : IAtmosSolverConfiguration, INumosState<T>
    {
        return T.StateKey ?? throw new InvalidOperationException($"{typeof(T)} has no constant Key.");
    }

    private static Entry CreateEntry<T>() where T : IAtmosSolverConfiguration, INumosState<T>
    {
        return new Entry(
            static (ref StateReader reader, IGasRegistry gases) => T.ReadState(ref reader, gases),
            static () => T.StateMembers);
    }

    private delegate IAtmosSolverConfiguration ReadConfiguration(ref StateReader reader, IGasRegistry gases);

    private readonly record struct Entry(
        ReadConfiguration Read,
        Func<IReadOnlyList<AtmosStateMember>> Members);
}
