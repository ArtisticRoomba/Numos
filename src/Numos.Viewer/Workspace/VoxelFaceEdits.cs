using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

/// <summary>
///     How the face tools apply the face draft to the voxel's own mask.
/// </summary>
internal enum BlockedFacesEditMode
{
    /// <summary>
    ///     Replaces the voxel's mask with the draft.
    /// </summary>
    Set,

    /// <summary>
    ///     Adds the faces of the draft and keeps the blocked faces of the voxel.
    /// </summary>
    Block,

    /// <summary>
    ///     Clears the draft's faces from the voxel's mask.
    /// </summary>
    Unblock
}

/// <summary>
///     What a face or gas volume edit of a voxel set did.
/// </summary>
/// <param name="Edited">Air voxels that the edit changed.</param>
/// <param name="SolidOrVoidSkipped">
///     The solid and void voxels that the edit did not change, because they have no face data and no gas volume.
/// </param>
internal readonly record struct VoxelFaceEditResult(int Edited, int SolidOrVoidSkipped);

/// <summary>
///     A permeability value that the Paint permeability tool shows as a preset.
/// </summary>
/// <param name="LabelKey">Locale key of the preset name.</param>
/// <param name="Value">The permeability, in (0, 1].</param>
internal readonly record struct PermeabilityPreset(string LabelKey, float Value);

/// <summary>
///     Applies the edits of the face tools to voxel sets through the session. Each member with a
///     <see cref="WorkbenchSession" /> parameter runs on the host thread.
/// </summary>
/// <remarks>
///     The session setters throw on the first solid or void voxel and keep the voxels edited before it. A box selection
///     of a room usually includes its walls. Thus, these methods read each voxel first, or edit a filled box through
///     <see cref="WorkbenchSession.EditRegion" />, and do not edit solid and void voxels.
/// </remarks>
internal static class VoxelFaceEdits
{
    /// <summary>
    ///     The smallest permeability that the tool slider can set. The slider is logarithmic, so it cannot set 0, and
    ///     <see cref="VoxelPermeability.IsValid" /> returns true for each value that it gives.
    /// </summary>
    public const float MinimumSliderPermeability = 0.001f;

    /// <summary>
    ///     The presets, from open air to a cracked window. The values agree with the starting points in the
    ///     <see cref="VoxelPermeability" /> docs. A sealed face is a blocked face, so no preset is 0.
    /// </summary>
    public static IReadOnlyList<PermeabilityPreset> Presets { get; } =
    [
        new("permeability-preset-open", VoxelPermeability.Open),
        new("permeability-preset-grille", 0.7f),
        new("permeability-preset-flap-curtain", 0.1f),
        new("permeability-preset-cracked-window", 0.02f)
    ];

    /// <summary>
    ///     Returns the mask a voxel gets from <paramref name="mode" />.
    /// </summary>
    /// <param name="current">The voxel's own mask.</param>
    /// <param name="draft">The tool's faces.</param>
    /// <param name="mode">How the draft changes the mask.</param>
    public static VoxelFaces Combine(VoxelFaces current, VoxelFaces draft, BlockedFacesEditMode mode)
    {
        draft &= VoxelFaces.All;
        return mode switch
        {
            BlockedFacesEditMode.Block => current | draft,
            BlockedFacesEditMode.Unblock => current & ~draft,
            _ => draft
        };
    }

    /// <summary>
    ///     Gives each air voxel in <paramref name="cells" /> the mask from <see cref="Combine" />.
    /// </summary>
    /// <param name="session">The session. Call this on the host thread.</param>
    /// <param name="cells">The voxels.</param>
    /// <param name="draft">The tool's faces.</param>
    /// <param name="mode">How the draft changes the mask of each voxel.</param>
    /// <param name="chunkDimensions">The simulation's chunk dimensions.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <remarks>
    ///     In a Set edit, the method sends the voxels that fill a box in one chunk as one
    ///     <see cref="WorkbenchSession.EditRegion" /> call. The session edits each other voxel as one recorded
    ///     operation. Each group of voxels with the same new mask writes one line to the log.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">A voxel's chunk does not exist.</exception>
    /// <exception cref="InvalidOperationException">Edits are blocked.</exception>
    public static VoxelFaceEditResult SetBlockedFaces(
        WorkbenchSession session,
        IEnumerable<VoxelCell> cells,
        VoxelFaces draft,
        BlockedFacesEditMode mode,
        Int3 chunkDimensions,
        AtmosSimulationId? simulation)
    {
        VoxelCell[] distinct = cells.Distinct().ToArray();
        var boxes = default(VoxelFaceEditResult);
        IReadOnlyList<VoxelCell> rest = distinct;
        if (mode == BlockedFacesEditMode.Set)
        {
            var edit = new RegionEdit(BlockedFaces: draft & VoxelFaces.All);
            boxes = EditChunkBoxes(session, distinct, chunkDimensions, edit, simulation, out rest);
        }

        VoxelFaceData[] data = session.GetVoxelFaceData(rest, simulation);
        var groups = new Dictionary<VoxelFaces, List<VoxelCell>>();
        int skipped = 0;
        for (int index = 0; index < rest.Count; index++)
        {
            if (!data[index].IsAir)
            {
                skipped++;
                continue;
            }

            var mask = Combine(data[index].BlockedFaces, draft, mode);
            if (!groups.TryGetValue(mask, out List<VoxelCell>? group))
            {
                group = [];
                groups.Add(mask, group);
            }

            group.Add(rest[index]);
        }

        int edited = 0;
        foreach ((var mask, List<VoxelCell> group) in groups.OrderBy(static pair => pair.Key))
            edited += session.SetVoxelBlockedFaces(group, mask, simulation);

        return new VoxelFaceEditResult(boxes.Edited + edited, boxes.SolidOrVoidSkipped + skipped);
    }

    /// <summary>
    ///     Gives each air voxel in <paramref name="cells" /> the permeability <paramref name="permeability" />.
    /// </summary>
    /// <param name="session">The session. Call this on the host thread.</param>
    /// <param name="cells">The voxels.</param>
    /// <param name="permeability">The permeability, in (0, 1].</param>
    /// <param name="chunkDimensions">The simulation's chunk dimensions.</param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <remarks>
    ///     The method sends the voxels that fill a box in one chunk as one <see cref="WorkbenchSession.EditRegion" />
    ///     call. The session edits each other air voxel as one recorded operation.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <see cref="VoxelPermeability.IsValid" /> returns false for <paramref name="permeability" />. The method
    ///     edits no voxels.
    /// </exception>
    /// <exception cref="KeyNotFoundException">A voxel's chunk does not exist.</exception>
    /// <exception cref="InvalidOperationException">Edits are blocked.</exception>
    public static VoxelFaceEditResult SetPermeability(
        WorkbenchSession session,
        IEnumerable<VoxelCell> cells,
        float permeability,
        Int3 chunkDimensions,
        AtmosSimulationId? simulation)
    {
        if (!VoxelPermeability.IsValid(permeability))
        {
            throw new ArgumentOutOfRangeException(
                nameof(permeability),
                "The permeability must be a normal number above 0 and at most 1.");
        }

        VoxelCell[] distinct = cells.Distinct().ToArray();
        var boxes = EditChunkBoxes(
            session,
            distinct,
            chunkDimensions,
            new RegionEdit(Permeability: permeability),
            simulation,
            out IReadOnlyList<VoxelCell> rest);

        VoxelFaceData[] data = session.GetVoxelFaceData(rest, simulation);
        var air = new List<VoxelCell>();
        for (int index = 0; index < rest.Count; index++)
        {
            if (data[index].IsAir)
                air.Add(rest[index]);
        }

        int edited = air.Count > 0 ? session.SetVoxelPermeability(air, permeability, simulation) : 0;
        return new VoxelFaceEditResult(boxes.Edited + edited, boxes.SolidOrVoidSkipped + rest.Count - air.Count);
    }

    /// <summary>
    ///     Sends <paramref name="edit" /> one time for each chunk in which the voxels of <paramref name="cells" /> fill
    ///     a box of more than one voxel.
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="cells">Distinct voxels.</param>
    /// <param name="chunkDimensions">The simulation's chunk dimensions.</param>
    /// <param name="edit">
    ///     The edit for each box. It must change only face data, or the count of solid and void voxels is incorrect.
    /// </param>
    /// <param name="simulation">The simulation, or <see langword="null" /> for the active one.</param>
    /// <param name="rest">The voxels of the other chunks, grouped by chunk.</param>
    private static VoxelFaceEditResult EditChunkBoxes(
        WorkbenchSession session,
        VoxelCell[] cells,
        Int3 chunkDimensions,
        RegionEdit edit,
        AtmosSimulationId? simulation,
        out IReadOnlyList<VoxelCell> rest)
    {
        var remaining = new List<VoxelCell>();
        long edited = 0;
        long skipped = 0;
        foreach (IGrouping<Int3, VoxelCell> chunk in cells.GroupBy(static cell => cell.ChunkPosition))
        {
            VoxelCell[] chunkCells = chunk.ToArray();
            if (chunkCells.Length < 2 || !TryGetFilledBox(chunk.Key, chunkCells, chunkDimensions, out var box))
            {
                remaining.AddRange(chunkCells);
                continue;
            }

            var result = session.EditRegion(box, edit, simulation);
            edited += result.VoxelsEdited - result.SolidOrVoidVoxelsSkipped;
            skipped += result.SolidOrVoidVoxelsSkipped;
        }

        rest = remaining;
        return new VoxelFaceEditResult(checked((int)edited), checked((int)skipped));
    }

    /// <summary>
    ///     Finds the global box of <paramref name="cells" /> when they fill it.
    /// </summary>
    /// <param name="chunk">The chunk all of <paramref name="cells" /> are in.</param>
    /// <param name="cells">Distinct voxels of that chunk.</param>
    /// <param name="dimensions">The chunk dimensions.</param>
    /// <param name="box">The box in global voxel coordinates.</param>
    /// <returns><see langword="true" /> when each voxel of the box is in <paramref name="cells" />.</returns>
    internal static bool TryGetFilledBox(Int3 chunk, IReadOnlyList<VoxelCell> cells, Int3 dimensions, out VoxelBox box)
    {
        var min = new Int3(int.MaxValue, int.MaxValue, int.MaxValue);
        var max = new Int3(int.MinValue, int.MinValue, int.MinValue);
        foreach (var cell in cells)
        {
            int x = cell.LocalIndex % dimensions.X;
            int y = cell.LocalIndex / dimensions.X % dimensions.Y;
            int z = cell.LocalIndex / (dimensions.X * dimensions.Y);
            min = new Int3(Math.Min(min.X, x), Math.Min(min.Y, y), Math.Min(min.Z, z));
            max = new Int3(Math.Max(max.X, x), Math.Max(max.Y, y), Math.Max(max.Z, z));
        }

        long volume = (long)(max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1);

        // The cells are different from each other and are in the box, so if the count is equal to the volume, they fill
        // the box.
        if (cells.Count == 0 || volume != cells.Count)
        {
            box = default;
            return false;
        }

        var origin = new Int3(chunk.X * dimensions.X, chunk.Y * dimensions.Y, chunk.Z * dimensions.Z);
        box = new VoxelBox(
            new Int3(origin.X + min.X, origin.Y + min.Y, origin.Z + min.Z),
            new Int3(origin.X + max.X, origin.Y + max.Y, origin.Z + max.Z));

        return true;
    }

    /// <summary>
    ///     Returns the box of all voxels in one chunk, for <see cref="WorkbenchSession.EditRegion" />.
    /// </summary>
    /// <param name="chunk">The chunk's grid position.</param>
    /// <param name="dimensions">The simulation's chunk dimensions.</param>
    public static VoxelBox GetChunkBox(Int3 chunk, Int3 dimensions)
    {
        var min = new Int3(chunk.X * dimensions.X, chunk.Y * dimensions.Y, chunk.Z * dimensions.Z);
        return new VoxelBox(min, new Int3(min.X + dimensions.X - 1, min.Y + dimensions.Y - 1, min.Z + dimensions.Z - 1));
    }

    /// <summary>
    ///     Builds the feedback line for a face edit of a voxel set.
    /// </summary>
    /// <param name="action">The localized action, such as the text of <c>set-blocked-faces-action</c>.</param>
    /// <param name="result">What the edit did.</param>
    /// <returns>
    ///     An error when all voxels were solid or void, so a click on a wall tells the user why nothing changed. If one
    ///     or more voxels changed, the edited count, with the skipped count when it is not zero.
    /// </returns>
    public static FeedbackMessage Describe(string action, VoxelFaceEditResult result)
    {
        if (result.Edited == 0 && result.SolidOrVoidSkipped > 0)
        {
            return new FeedbackMessage(
                Locale.GetString("face-edit-solid-or-void-only", ("skipped", result.SolidOrVoidSkipped)),
                true);
        }

        string text = Locale.GetString("voxel-mutation-feedback", ("action", action), ("edited", result.Edited));
        if (result.SolidOrVoidSkipped > 0)
            text += " " + Locale.GetString("face-edit-solid-or-void-skipped", ("skipped", result.SolidOrVoidSkipped));

        return new FeedbackMessage(text, false);
    }
}