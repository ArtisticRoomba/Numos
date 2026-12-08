using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using Linguini.Bundle;
using Linguini.Bundle.Builder;
using Linguini.Bundle.Errors;
using Linguini.Shared.Types.Bundle;
using Linguini.Syntax.Parser;

namespace Numos.Viewer;

internal static partial class Locale
{
    private const string FallbackCulture = "en";

    /// <summary>
    ///     The directory that holds one subdirectory of <c>.ftl</c> files per culture.
    /// </summary>
    public static readonly string LocaleDirectory =
        Path.Combine(AppContext.BaseDirectory, "locale");

    private static readonly ConcurrentDictionary<string, Lazy<LocaleState>>
        BundleCache = new(StringComparer.OrdinalIgnoreCase);
    
    private static readonly FrozenDictionary<string, IFluentType> EmptyCache =
        FrozenDictionary.ToFrozenDictionary<string, IFluentType>([]);
    
    // GetString also runs on the finalizer thread through the unobserved-task handler, so each thread
    // needs its own argument dictionary.
    [ThreadStatic]
    private static Dictionary<string, IFluentType>? _argumentCache;

    private static LocaleState? _current;

    private readonly static Lazy<IReadOnlyList<string>> AvailableCulturesLazy =
        new(FindAvailableCultures, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>
    ///     Gets the active culture.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="SetCulture" /> has not been called.</exception>
    public static CultureInfo CurrentCulture => GetState().Culture;

    /// <summary>
    ///     Gets the names of the cultures that have a directory with at least one <c>.ftl</c> file under
    ///     <see cref="LocaleDirectory" />.
    /// </summary>
    /// <remarks>
    ///     The list is sorted by ordinal comparison and computed once. It is empty when the locale directory is missing.
    /// </remarks>
    public static IReadOnlyList<string> AvailableCultures => AvailableCulturesLazy.Value;

    /// <summary>
    /// Switches the active localization culture.
    /// </summary>
    /// <remarks>
    ///     If the culture does not have a message or attribute, the <c>en</c> text shows. When the viewer loads a
    ///     culture other than <c>en</c>, it also loads <c>en</c>.
    /// </remarks>
    public static void SetCulture(string culture = "en")
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            throw new ArgumentException("A culture must be specified.", nameof(culture));
        }

        var cultureInfo = CultureInfo.GetCultureInfo(culture);

        Volatile.Write(ref _current, GetOrLoadState(cultureInfo));
    }

    private static LocaleState GetOrLoadState(CultureInfo cultureInfo)
    {
        var lazyState = BundleCache.GetOrAdd(
            cultureInfo.Name,
            _ => new Lazy<LocaleState>(
                () => BuildState(cultureInfo),
                LazyThreadSafetyMode.ExecutionAndPublication));

        return lazyState.Value;
    }

    private static IReadOnlyList<string> FindAvailableCultures()
    {
        if (!Directory.Exists(LocaleDirectory))
            return [];

        var cultures = new List<string>();
        foreach (string directory in Directory.GetDirectories(LocaleDirectory))
        {
            if (Directory.EnumerateFiles(directory, "*.ftl", SearchOption.TopDirectoryOnly).Any())
                cultures.Add(Path.GetFileName(directory));
        }

        cultures.Sort(StringComparer.Ordinal);
        return cultures;
    }

    /// <summary>
    ///     Gets the name of a culture in its own language, taken from its <c>locale-name</c> message.
    /// </summary>
    /// <param name="culture">The culture directory name, such as <c>ru</c>.</param>
    /// <returns>The <c>locale-name</c> text, or <paramref name="culture" /> when the message is missing.</returns>
    /// <remarks>
    ///     This loads the culture bundle into the cache. It does not change <see cref="CurrentCulture" />. It reads
    ///     only the files of the culture, because with the <c>en</c> name, the culture shows as English.
    /// </remarks>
    public static string GetCultureDisplayName(string culture)
    {
        var state = GetOrLoadState(CultureInfo.GetCultureInfo(culture));
        state.Bundle.TryGetAttrMessage("locale-name", EmptyCache, out _, out string? name);
        return string.IsNullOrEmpty(name) ? culture : name;
    }

    private static LocaleState BuildState(CultureInfo culture)
    {
        string directory = Path.Combine(LocaleDirectory, culture.Name);

        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException(
                $"No localization directory exists for culture " +
                $"'{culture.Name}': '{directory}'.");
        }

        string[] files = Directory.GetFiles(directory, "*.ftl", SearchOption.TopDirectoryOnly);

        if (files.Length == 0)
        {
            throw new FileNotFoundException(
                $"No .ftl files were found for culture " +
                $"'{culture.Name}' in '{directory}'.");
        }

        Array.Sort(files, StringComparer.Ordinal);

        var parseErrors = new List<string>();
        foreach (string file in files)
        {
            foreach (var error in LinguiniParser.FromFile(file).Parse().Errors)
            {
                parseErrors.Add($"{Path.GetFileName(file)}:{error.Row}: {error.Message}");
            }
        }

        if (parseErrors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Localization files for culture '{culture.Name}' " +
                $"in '{directory}' contain {parseErrors.Count} error(s):" +
                Environment.NewLine +
                string.Join(Environment.NewLine, parseErrors.Select(e => $"  {e}")));
        }

        (var bundle, List<FluentError>? errors) = LinguiniBuilder.Builder()
            .CultureInfo(culture)
            .AddFiles(files)
            .UseConcurrent()
            .Build();

        if (errors is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Localization files for culture '{culture.Name}' " +
                $"in '{directory}' contain {errors.Count} error(s):" +
                Environment.NewLine +
                string.Join(
                    Environment.NewLine,
                    errors.Select(e => e.GetSpan() is { } span
                        ? $"  row {span.Row}: {e}"
                        : $"  {e}")));
        }

        var thanks = ParseCredits(Path.Combine(LocaleDirectory, CreditsFileName), culture);
        var fallback = culture.Name == FallbackCulture
            ? null
            : GetOrLoadState(CultureInfo.GetCultureInfo(FallbackCulture)).Bundle;

        return new LocaleState(culture, bundle, fallback, thanks);
    }

    /// <summary>
    ///     Formats a message from <paramref name="bundle" />, or from <paramref name="fallback" /> when
    ///     <paramref name="bundle" /> does not have the message or the attribute.
    /// </summary>
    /// <param name="bundle">The bundle of the active culture.</param>
    /// <param name="fallback">
    ///     The <c>en</c> bundle, or <see langword="null" /> when the active culture is <c>en</c>.
    /// </param>
    /// <param name="key">The message id, or <c>id.attribute</c> for an attribute.</param>
    /// <param name="args">The argument names and values for the message.</param>
    /// <returns>The formatted text, or <see langword="null" /> when the two bundles do not have the message.</returns>
    internal static string? Format(
        FluentBundle bundle,
        FluentBundle? fallback,
        string key,
        IDictionary<string, IFluentType> args)
    {
        bundle.TryGetAttrMessage(key, args, out _, out string? result);
        if (result is null && fallback is not null)
            fallback.TryGetAttrMessage(key, args, out _, out result);

        return result;
    }

    private static string Format(string key, IDictionary<string, IFluentType> args)
    {
        var state = GetState();
        return Format(state.Bundle, state.Fallback, key, args) ??
               throw new ArgumentException($"Locale key '{key}' returned a null value.", nameof(key));
    }

    private static Dictionary<string, IFluentType> GetArgumentCache()
    {
        var cache = _argumentCache ??= new Dictionary<string, IFluentType>();
        cache.Clear();
        return cache;
    }

    private static LocaleState GetState() =>
        Volatile.Read(ref _current) ??
        throw new InvalidOperationException(
            "No localization culture has been set. " +
            "Call Locale.SetCulture() first.");

    private static IFluentType FluentFromObject<T>(T? obj)
    {
        return obj switch
        {
            bool b => (FluentString)(b ? "true" : "false"),
            Enum e => (FluentString)e.ToString().ToLowerInvariant(),
            string str => (FluentString)str,

            byte n => (FluentNumber)n,
            sbyte n => (FluentNumber)n,
            short n => (FluentNumber)n,
            ushort n => (FluentNumber)n,
            int n => (FluentNumber)n,
            uint n => (FluentNumber)n,
            long n => (FluentNumber)n,
            ulong n => (FluentNumber)n,
            double n => (FluentNumber)n,
            float n => (FluentNumber)n,

            null => (FluentString)string.Empty,
            _ => (FluentString)obj.ToString()!
        };
    }

    private sealed record LocaleState(
        CultureInfo Culture,
        FluentBundle Bundle,
        FluentBundle? Fallback,
        IReadOnlyList<LocaleCredit> Thanks);
}