using System.Collections;

namespace Numos.API;

/// <summary>
///     A read-only view of a simulation array that its owner does not change, for
///     <see cref="AtmosWorldSolverContext.Simulations" />.
/// </summary>
/// <remarks>
///     Stages read the count and the items on each run. A <see
///     cref="System.Collections.ObjectModel.ReadOnlyCollection{T}" /> on the array sends each of those reads again,
///     through the generic interface of the array, and costs approximately 45 instructions for each read. This view
///     reads the array directly.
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
