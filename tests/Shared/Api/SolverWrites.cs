using Numos.API;

namespace Numos.Tests;

/// <summary>
///     Small writes that test stages make through a chunk writer.
/// </summary>
internal static class SolverWrites
{
    /// <summary>
    ///     Adds gas to one voxel at the voxel's own temperature, through one writer.
    /// </summary>
    internal static AtmosCommitDiagnostics AddMoles(AtmosSolverChunk chunk, ushort voxel, int gasId, float moles)
    {
        AtmosChunkWriter writer = chunk.BeginWrite([gasId]);
        writer.ApplyVoxel(voxel, gasId, moles, 0d);
        return writer.Complete();
    }

    /// <summary>
    ///     Adds heat to one voxel, in joules, through one writer.
    /// </summary>
    internal static AtmosCommitDiagnostics AddHeat(AtmosSolverChunk chunk, ushort voxel, double joules)
    {
        var heat = new double[chunk.VoxelCount];
        heat[voxel] = joules;
        AtmosChunkWriter writer = chunk.BeginWrite([]);
        writer.ApplyHeat(0, chunk.ActiveAirIndices.Length, heat);
        return writer.Complete();
    }
}
