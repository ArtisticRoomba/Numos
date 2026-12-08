namespace Numos.Viewer;

internal static partial class Locale
{
    /// <summary>
    ///     Gets a message without arguments if the current culture or <c>en</c> has it. Use it for keys that code
    ///     builds at run time.
    /// </summary>
    /// <param name="key">The message id, or `id.attribute` for an attribute.</param>
    /// <param name="value">
    ///     Receives the message, or <see langword="null" /> when the two cultures do not have it.
    /// </param>
    public static bool TryGetString(string key, out string? value)
    {
        var state = GetState();
        value = Format(state.Bundle, state.Fallback, key, EmptyCache);
        return value != null;
    }
}