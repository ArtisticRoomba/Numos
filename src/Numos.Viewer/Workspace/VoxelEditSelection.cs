using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

internal static class VoxelEditSelection
{
    internal static VoxelCell[] DistinctCells(IEnumerable<VoxelCell> cells)
    {
        return cells.Distinct().ToArray();
    }

    internal static IEnumerable<(VoxelCell Cell, VoxelFaces BlockedFaces)> ReadAir(
        WorkbenchSession session,
        IReadOnlyList<VoxelCell> cells,
        AtmosSimulationId? simulation)
    {
        VoxelFaceData[] data = session.GetVoxelFaceData(cells, simulation);
        for (int index = 0; index < cells.Count; index++)
        {
            if (data[index].IsAir)
                yield return (cells[index], data[index].BlockedFaces);
        }
    }

    internal static List<VoxelCell> ReadAirCells(
        WorkbenchSession session,
        IReadOnlyList<VoxelCell> cells,
        AtmosSimulationId? simulation,
        out int skipped)
    {
        var air = new List<VoxelCell>(cells.Count);
        foreach (var (cell, _) in ReadAir(session, cells, simulation))
            air.Add(cell);

        skipped = cells.Count - air.Count;
        return air;
    }
}
