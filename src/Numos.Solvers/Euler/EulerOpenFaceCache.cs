using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

internal sealed class EulerOpenFaceCache
{
    private Entry[] _entries = [];

    internal bool HasOpenFace(TransportChunk chunk, int direction, TransportChunk neighbor)
    {
        // Both directions use the positive face of the same chunk, including at coordinate wrap.
        if ((direction & 1) == 0)
        {
            (chunk, neighbor) = (neighbor, chunk);
            direction ^= 1;
        }

        int index = chunk.DenseId * 3 + (direction >> 1);
        if (index >= _entries.Length)
            Array.Resize(ref _entries, Math.Max(index + 1, Math.Max(12, _entries.Length * 2)));

        long topology = chunk.AirTopologyVersion;
        long neighborTopology = neighbor.AirTopologyVersion;
        ref Entry entry = ref _entries[index];
        if (entry.Generation != chunk.Generation || entry.NeighborGeneration != neighbor.Generation ||
            entry.Topology != topology || entry.NeighborTopology != neighborTopology)
        {
            entry = new Entry(
                chunk.Generation, neighbor.Generation, topology, neighborTopology,
                EulerFaceTopology.HasOpenFace(chunk, direction, neighbor));
        }

        return entry.Open;
    }

    internal void Clear() => Array.Clear(_entries);

    private readonly record struct Entry(
        long Generation, long NeighborGeneration, long Topology, long NeighborTopology, bool Open);
}
