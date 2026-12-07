namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     Identifies one piece of solver data. Every public key holds one, so keys share one id space and can live in the
///     same <see cref="SolverDataStorage" />.
/// </summary>
/// <remarks>
///     Ids follow static-initialization order and differ between processes. They index storage and nothing else.
///     Never hash, serialize, or iterate in id order. Ids are never reclaimed.
/// </remarks>
internal sealed class SolverDataDescriptor
{
    private static int _nextId = -1;

    /// <summary>
    ///     Creates a descriptor with its own id.
    /// </summary>
    /// <param name="name">A diagnostic name, used in error messages only.</param>
    internal SolverDataDescriptor(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Id = Interlocked.Increment(ref _nextId);
        Name = name;
    }

    internal int Id { get; }
    internal string Name { get; }
}
