using System.Runtime.InteropServices;

namespace Numos.Solvers.Tests;

/// <summary>
///     Opens the live storage behind a read-only solver view for writing. A test can then store values that no commit
///     stores, such as a negative amount or a NaN temperature. Thus the test can reach the repairs that guard against
///     them.
/// </summary>
/// <remarks>
///     A write through the span skips every commit rule. It does not advance the chunk's version, refresh the pressure
///     and heat capacity caches, or wake the chunk. Write inside a stage, before the code under test reads the chunk.
/// </remarks>
internal static class RawStorage
{
    internal static Span<T> Writable<T>(ReadOnlySpan<T> span)
    {
        return MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(span), span.Length);
    }
}
