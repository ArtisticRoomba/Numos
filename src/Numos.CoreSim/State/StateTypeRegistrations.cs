namespace Numos.CoreSim.State;

internal sealed class StateTypeRegistrations<TEntry>(string kind)
{
    internal static Lock DefaultsLock { get; } = new();
    private static readonly Dictionary<string, Registration> Defaults = new(StringComparer.Ordinal);

    private readonly Dictionary<string, Registration> _entries = new(StringComparer.Ordinal);

    internal IReadOnlyCollection<string> Keys
    {
        get
        {
            var keys = new SortedSet<string>(_entries.Keys, StringComparer.Ordinal);
            lock (DefaultsLock)
                keys.UnionWith(Defaults.Keys);

            return keys;
        }
    }

    internal static void RegisterDefaultLocked(string key, Type type, TEntry entry)
    {
        if (!Defaults.TryGetValue(key, out var existing))
            Defaults.Add(key, new Registration(type, entry));
        else if (existing.Type != type)
            Defaults[key] = existing with { Conflict = type };
    }

    internal void Register(string key, Type type, TEntry entry)
    {
        if (Find(key) is { } existing && existing.Type != type)
            throw new ArgumentException($"{kind} key '{key}' is already registered to {existing.Type}, not {type}.");

        _entries[key] = new Registration(type, entry);
    }

    internal Registration? Find(string key)
    {
        return Resolve(key) is { Conflict: null } registration ? registration : null;
    }

    internal Registration? Resolve(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_entries.TryGetValue(key, out var entry))
            return entry;

        lock (DefaultsLock)
            return Defaults.TryGetValue(key, out entry) ? entry : null;
    }

    internal readonly record struct Registration(Type Type, TEntry Entry, Type? Conflict = null);
}
