namespace Numos.CoreSim.Solvers.Pipeline;

/// <summary>
///     Identifies one piece of solver data. Each public key has one, so all keys use one id space and can be in the
///     same <see cref="SolverDataStorage" />.
/// </summary>
/// <remarks>
///     Ids are in static-initialization order and are different between processes. They index storage and have no other
///     purpose. Do not hash, serialize, or iterate in id order. Numos does not use an id again.
/// </remarks>
internal sealed class SolverDataDescriptor
{
    private static int _nextId = -1;

    /// <summary>
    ///     Makes a descriptor with its own id.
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
