using System.Numerics;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.SimDrawer;

namespace Numos.Viewer.Rendering;

/// <summary>
///     Makes thin slab triangles from the blocked faces of one chunk, for the 3D view. The builder makes no raylib
///     calls.
/// </summary>
/// <remarks>
///     The viewer draws a voxel as a full cube, so a quad on a blocked face is in the surface of the cube and z-fights
///     with it. A slab with its center on the face goes out of the face by half its thickness, so you can see it from
///     out of the cube. The slab is smaller than the face at each edge, so its sides do not z-fight with the edges of
///     the cube. The faces of each cell get slabs, shown or not, so a wall shows also where the visualization does not
///     show the air adjacent to it.
/// </remarks>
internal static class BlockedFacePaneBuilder
{
    /// <summary>
    ///     Vertices of one slab: a box of six faces with two triangles each.
    /// </summary>
    public const int VerticesPerPane = 36;

    /// <summary>
    ///     Thickness of a slab in voxels.
    /// </summary>
    public const float Thickness = 0.08f;

    /// <summary>
    ///     Width of a slab in voxels.
    /// </summary>
    public const float Width = 0.9f;

    /// <summary>
    ///     The color of the slabs. It is a light neutral color that shows on all visualization colors, and it is
    ///     different from the selection color and the error colors. The slice view draws blocked-face marks in this
    ///     color on dark cells and in a dark color on light cells.
    /// </summary>
    public static readonly ColorRgba Color = new(0.93f, 0.94f, 0.96f);

    /// <summary>
    ///     Counts the slab vertices of <paramref name="chunk" />.
    /// </summary>
    /// <returns>
    ///     <see cref="VerticesPerPane" /> for each blocked face of each cell, or 0 when the chunk has no
    ///     <see cref="VisualizationDataRequirements.BlockedFaces" /> data.
    /// </returns>
    public static int CountVertices(ChunkDrawData chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if ((chunk.FaceData & VisualizationDataRequirements.BlockedFaces) == 0)
            return 0;

        int faces = 0;
        foreach (ref readonly var cell in chunk.Cells)
            faces += BitOperations.PopCount((uint)(cell.BlockedFaces & VoxelFaces.All));

        return faces * VerticesPerPane;
    }

    /// <summary>
    ///     Writes the slab positions in world coordinates and their colors.
    /// </summary>
    /// <param name="chunk">The chunk.</param>
    /// <param name="positions">
    ///     Receives three floats for each vertex. It must have space for <c>CountVertices(chunk) * 3</c>.
    /// </param>
    /// <param name="colors">
    ///     Receives four bytes for each vertex. It must have space for <c>CountVertices(chunk) * 4</c>.
    /// </param>
    /// <returns>The number of vertices written.</returns>
    public static int Write(ChunkDrawData chunk, Span<float> positions, Span<byte> colors)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        if ((chunk.FaceData & VisualizationDataRequirements.BlockedFaces) == 0)
            return 0;

        (byte r, byte g, byte b, byte a) = Color.ToRgba8();
        var dimensions = chunk.Dimensions;
        var origin = new Vector3(
            chunk.ChunkPosition.X * dimensions.X,
            chunk.ChunkPosition.Y * dimensions.Y,
            chunk.ChunkPosition.Z * dimensions.Z);

        ReadOnlySpan<VoxelDrawData> cells = chunk.Cells;
        int written = 0;
        for (int index = 0; index < cells.Length; index++)
        {
            var faces = cells[index].BlockedFaces & VoxelFaces.All;
            if (faces == VoxelFaces.None)
                continue;

            int x = index % dimensions.X;
            int yz = index / dimensions.X;
            var center = origin + new Vector3(x + 0.5f, yz % dimensions.Y + 0.5f, yz / dimensions.Y + 0.5f);
            for (int slot = 0; slot < 6; slot++)
            {
                if (((int)faces & 1 << slot) == 0)
                    continue;

                int axis = slot / 2;
                float sign = slot % 2 == 0 ? -1f : 1f;
                var size = new Vector3(Width);
                size[axis] = Thickness;
                var paneCenter = center;
                paneCenter[axis] += sign * 0.5f;
                written = WriteBox(paneCenter - size * 0.5f, size, positions, written);
            }
        }

        for (int vertex = 0; vertex < written; vertex++)
        {
            colors[vertex * 4] = r;
            colors[vertex * 4 + 1] = g;
            colors[vertex * 4 + 2] = b;
            colors[vertex * 4 + 3] = a;
        }

        return written;
    }

    private static int WriteBox(Vector3 min, Vector3 size, Span<float> positions, int written)
    {
        foreach (sbyte[] corners in ChunkMeshBuilder.FaceCorners)
        {
            foreach (byte corner in ChunkMeshBuilder.TriangleCorners)
            {
                int offset = written * 3;
                positions[offset] = min.X + corners[corner * 3] * size.X;
                positions[offset + 1] = min.Y + corners[corner * 3 + 1] * size.Y;
                positions[offset + 2] = min.Z + corners[corner * 3 + 2] * size.Z;
                written++;
            }
        }

        return written;
    }
}
