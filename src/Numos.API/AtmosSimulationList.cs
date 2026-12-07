using System.Collections;

namespace Numos.API;

/// <summary>
///     A read-only view of a simulation array that its owner never changes, for
///     <see cref="AtmosWorldSolverContext.Simulations" />.
/// </summary>
/// <remarks>
///     Stages read the count and the items on every run. A <see cref="System.Collections.ObjectModel.ReadOnlyCollection{T}" />
///     over the array dispatches each of those reads a second time, through the array's generic interface, and costs
///     about 45 instructions per read. This view reads the array directly.
/// </remarks>
internal sealed class AtmosSimulationList(AtmosSimulation[] simulations) : IReadOnlyList<AtmosSimulation>
{
    internal static readonly AtmosSimulationList Empty = new([]);

    public int Count => simulations.Length;

    public AtmosSimulation this[int index] => simulations[index];

    public IEnumerator<AtmosSimulation> GetEnumerator()
    {
        return ((IEnumerable<AtmosSimulation>)simulations).GetEnumerator();
    }

    IEnumerator IEnumerable.GetEnumerator()
    {
        return GetEnumerator();
    }
}
