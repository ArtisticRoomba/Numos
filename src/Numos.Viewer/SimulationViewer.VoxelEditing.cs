using System.Numerics;
using ImGuiNET;
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Viewer.Rendering.Viewport;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;
using Raylib_cs;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private BlockedFacesEditMode _blockedFacesEditMode = BlockedFacesEditMode.Set;
    private float _contextInjectionMoles = 1f;
    private VoxelFaceState? _faceState;
    private bool _faceStateInFlight;

    /// <summary>
    ///     The voxel, simulation and chunk version of the last face state that the host returned, and that state.
    ///     Properties shows the face factors from it, so the viewer gets a new state from the host only when the key
    ///     changes.
    /// </summary>
    /// <remarks>
    ///     The key uses only the chunk of the voxel. An edit in a neighbor chunk can change a factor on the chunk
    ///     boundary, and the readout then shows the previous value until this chunk also changes.
    /// </remarks>
    private (VoxelAddress Address, AtmosSimulationId Simulation, AtmosChunkVersion Version)? _faceStateKey;
    private Func<FaceSelectionSummary?>? _selectedFaceSummarySource;
    private VoxelFaces _voxelBlockedFacesDraft = VoxelFaces.All;
    private float _voxelPermeabilityDraft = VoxelPermeability.Open;

    private void Update3DPicking()
    {
        _hovered3DCell = null;
        if (_viewport == null || _drawData == null)
        {
            RebuildHighlights();
            return;
        }

        var previousPlanes = ApplyClipPlanes();
        try
        {
            if (_viewport.IsHovered)
                _hovered3DCell = Pick3DVoxel(_viewport);

            HandleVoxelPointer(_viewport, _hovered3DCell, 3);
        }
        finally
        {
            RestoreClipPlanes(previousPlanes);
        }

        RebuildHighlights();
    }

    /// <summary>
    ///     Draws the tooltip of the voxel under the pointer in the 3D view: what Paint Faces would do to it while that
    ///     tool is active, and its full details otherwise.
    /// </summary>
    private void Render3DVoxelTooltip()
    {
        if (_viewport is not { IsHovered: true } ||
            !_hovered3DCell.HasValue ||
            ImGui.IsMouseDown(ImGuiMouseButton.Left) ||
            ImGui.IsMouseDown(ImGuiMouseButton.Middle))
        {
            return;
        }

        ImGui.BeginTooltip();
        ImGui.TextUnformatted(Locale.GetString("three-d-voxel"));
        ImGui.Separator();
        if (_voxelEditTool == VoxelEditTool.PaintFaces)
            DrawPaintFacesPreview(_hovered3DCell.Value);
        else
            DrawCellSelectionDetails(_hovered3DCell.Value);

        ImGui.EndTooltip();
    }

    /// <summary>
    ///     Draws the cell coordinates and the Paint Faces summary, then the voxel's mask now and after a paint. A solid
    ///     or void voxel gets one line instead, because painting skips it.
    /// </summary>
    /// <param name="address">The voxel under the pointer.</param>
    private void DrawPaintFacesPreview(VoxelAddress address)
    {
        ImGui.TextUnformatted(FormatCellCoordinates(address));
        ImGui.SameLine();
        ImGuiExtensions.TextColoredUnformatted(
            ViewerTheme.SecondaryText,
            VoxelFacePicker.FormatSummary(_voxelBlockedFacesDraft, _blockedFacesEditMode));

        if (!TryReadVoxelFaces(address, out var faces, out bool isAir))
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("details-unavailable-revision"));
        else if (!isAir)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("faces-preview-solid-or-void"));
        else
            VoxelFacePicker.DrawPaintPreview(faces, _voxelBlockedFacesDraft, _blockedFacesEditMode);
    }

    /// <summary>
    ///     Builds the face summary of the selected air voxels for the picker popup. It leaves out a selected voxel whose
    ///     snapshot it cannot read yet.
    /// </summary>
    private FaceSelectionSummary? GetSelectedFaceSummary()
    {
        return _selectedCells.Count == 0 ? null : FaceSelectionSummary.From(EnumerateSelectedAirFaces());
    }

    private IEnumerable<VoxelFaces> EnumerateSelectedAirFaces()
    {
        foreach (var address in _selectedCells)
        {
            if (TryReadVoxelFaces(address, out var faces, out bool isAir) && isAir)
                yield return faces;
        }
    }

    /// <summary>
    ///     Reads a voxel's own mask and whether it is air from the active simulation's snapshot.
    /// </summary>
    /// <param name="address">The voxel.</param>
    /// <param name="faces">The voxel's own mask.</param>
    /// <param name="isAir">
    ///     <see langword="true" /> unless the voxel is solid or void, by <see cref="VoxelFaceData.IsAirRoom" />.
    /// </param>
    /// <returns>
    ///     <see langword="false" /> when the chunk is gone or its snapshot lacks the classification or the masks.
    /// </returns>
    private bool TryReadVoxelFaces(VoxelAddress address, out VoxelFaces faces, out bool isAir)
    {
        const AtmosChunkSnapshotFields required =
            AtmosChunkSnapshotFields.VoxelClassification | AtmosChunkSnapshotFields.BlockedFaces;

        faces = VoxelFaces.None;
        isAir = false;
        if (_simulation == null ||
            !_simulation.Snapshots.TryGetValue(address.Chunk.Position, out var chunk) ||
            chunk.Version.Generation != address.Chunk.Generation ||
            !chunk.HasFields(required) ||
            address.LocalIndex >= chunk.VoxelRoomMap.Length)
        {
            return false;
        }

        isAir = VoxelFaceData.IsAirRoom(chunk.VoxelRoomMap[address.LocalIndex]);
        if (chunk.BlockedFaces is { Length: > 0 } masks)
            faces = masks[address.LocalIndex];

        return true;
    }

    private VoxelAddress? Pick3DVoxel(SimulationViewport viewport)
    {
        var mouse = new Vector2(
            viewport.NormalizedMousePosition.X * viewport.Width,
            (1f - viewport.NormalizedMousePosition.Y) * viewport.Height);

        var ray = Raylib.GetScreenToWorldRayEx(mouse, _camera3D, viewport.Width, viewport.Height);
        VoxelAddress? nearest = null;
        float nearestDistance = float.PositiveInfinity;
        foreach (var chunk in _drawData!.Chunks.Values)
        {
            if (!IsChunkVisibleForPicking(chunk))
                continue;

            var chunkMinimum = new Vector3(
                chunk.ChunkPosition.X * chunk.Dimensions.X,
                chunk.ChunkPosition.Y * chunk.Dimensions.Y,
                chunk.ChunkPosition.Z * chunk.Dimensions.Z);

            var chunkMaximum = chunkMinimum +
                               new Vector3(
                                   chunk.Dimensions.X,
                                   chunk.Dimensions.Y,
                                   chunk.Dimensions.Z);

            if (!Raylib.GetRayCollisionBox(ray, new BoundingBox(chunkMinimum, chunkMaximum)).Hit)
                continue;

            ReadOnlySpan<VoxelDrawData> cells = chunk.Cells;
            for (int localIndex = 0; localIndex < cells.Length; localIndex++)
            {
                ref readonly var cell = ref cells[localIndex];
                if (!IsSelectableIn3D(cell))
                    continue;

                var world = chunk.GetWorldCoordinates((ushort)localIndex);
                var collision = Raylib.GetRayCollisionBox(
                    ray,
                    new BoundingBox(
                        new Vector3(world.X, world.Y, world.Z),
                        new Vector3(world.X + 1f, world.Y + 1f, world.Z + 1f)));

                if (collision.Hit && collision.Distance < nearestDistance)
                {
                    nearestDistance = collision.Distance;
                    nearest = new VoxelAddress(chunk.Identity, (ushort)localIndex);
                }
            }
        }

        return nearest;
    }

    private bool IsChunkVisibleForPicking(ChunkDrawData chunk)
    {
        return _drawData!.HasCurrentVisualizationMapping(chunk) &&
               (!_focusedChunk.HasValue || chunk.Identity == _focusedChunk.Value);
    }

    /// <summary>
    ///     Handles the mouse over a viewport: the portal endpoint pick, the right-click voxel menu, and the active
    ///     voxel tool.
    /// </summary>
    /// <param name="viewport">The viewport under the pointer.</param>
    /// <param name="hovered">The voxel under the pointer, if any.</param>
    /// <param name="viewportKind">3 for a 3D viewport, 2 for the slice view. A drag stays with the view it began in.</param>
    private void HandleVoxelPointer(SimulationViewport viewport, VoxelAddress? hovered, int viewportKind)
    {
        var action = VoxelTools.GetPointerAction(_document.PortalCapture.IsArmed, _voxelEditTool);
        if (action == VoxelPointerAction.PortalPick)
        {
            HandlePortalEndpointPick(viewport, hovered, viewportKind);
            return;
        }

        bool canEdit = !IsEditingBlocked;
        if (viewport.IsHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Right) && hovered.HasValue)
        {
            if (!_selectedCells.Contains(hovered.Value))
                SetSingleVoxelSelection(hovered.Value);

            ImGui.OpenPopup("Voxel Actions##voxel-context");
        }

        if (action == VoxelPointerAction.Ignite)
        {
            HandleIgnitePointer(viewport, hovered, viewportKind, canEdit);
            return;
        }

        if (viewport.IsHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _voxelDragStart = viewport.NormalizedMousePosition;
            _voxelDragAnchor = hovered;
            _voxelDragViewport = viewportKind;
            _paintedCells.Clear();
            _lastPaintedCell = null;
        }

        if (_voxelDragViewport == viewportKind && ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            if (_voxelEditTool != VoxelEditTool.Select && canEdit && hovered.HasValue)
                PaintTo(hovered.Value);

            DrawSelectionRectangle(viewport);
        }

        if (_voxelDragViewport != viewportKind || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        if (_voxelEditTool == VoxelEditTool.Select)
        {
            if (viewportKind == 2)
                CompleteSliceSelection(hovered);
            else
                Complete3DSelection(viewport, hovered);
        }

        _voxelDragStart = null;
        _voxelDragAnchor = null;
        _voxelDragViewport = 0;
        _paintedCells.Clear();
        _lastPaintedCell = null;
    }

    /// <summary>
    ///     Ignites the voxel under the pointer when a left click presses and releases on the same voxel. A drag
    ///     ignites nothing, so a camera drag cannot start a fire by accident.
    /// </summary>
    private void HandleIgnitePointer(SimulationViewport viewport, VoxelAddress? hovered, int viewportKind, bool canEdit)
    {
        if (viewport.IsHovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
        {
            _voxelDragAnchor = hovered;
            _voxelDragViewport = viewportKind;
        }

        if (_voxelDragViewport != viewportKind || !ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            return;

        if (canEdit && hovered is { } address && address == _voxelDragAnchor)
            IgniteVoxel(address);

        _voxelDragAnchor = null;
        _voxelDragViewport = 0;
    }

    /// <summary>
    ///     Ignites one voxel of the active simulation with the toolbar's ignition temperature and volume.
    /// </summary>
    private void IgniteVoxel(VoxelAddress address)
    {
        if (!(_ignitionTemperature > 0f) || !(_ignitionVolume > 0f))
        {
            _document.VoxelFeedback = Report(Locale.GetString("ignition-positive-temperature-volume-required"), true);
            return;
        }

        if (_drawData == null ||
            !_drawData.Chunks.TryGetValue(address.Chunk.Position, out var chunk) ||
            chunk.Identity != address.Chunk)
            return;

        var coordinates = chunk.GetCoordinates(address.LocalIndex);
        IgniteProjectSource(
            new AtmosChunkHandle(chunk.ChunkPosition),
            coordinates.X,
            coordinates.Y,
            coordinates.Z,
            _ignitionTemperature,
            _ignitionVolume);
    }

    private void DrawSelectionRectangle(SimulationViewport viewport)
    {
        if (_voxelEditTool != VoxelEditTool.Select || !_voxelDragStart.HasValue)
            return;

        var start = NormalizedToScreen(viewport, _voxelDragStart.Value);
        var end = NormalizedToScreen(viewport, viewport.NormalizedMousePosition);
        var minimum = Vector2.Min(start, end);
        var maximum = Vector2.Max(start, end);
        var draw = ImGui.GetForegroundDrawList();
        uint fill = ImGui.ColorConvertFloat4ToU32(
            new Vector4(
                ViewerTheme.SelectionHighlight.X,
                ViewerTheme.SelectionHighlight.Y,
                ViewerTheme.SelectionHighlight.Z,
                0.18f));

        uint border = ImGui.ColorConvertFloat4ToU32(ViewerTheme.SelectionHighlight);
        draw.AddRectFilled(minimum, maximum, fill);
        draw.AddRect(minimum, maximum, border);
    }

    private static Vector2 NormalizedToScreen(SimulationViewport viewport, Vector2 normalized)
    {
        return new Vector2(
            viewport.ImageMinimum.X + normalized.X * (viewport.ImageMaximum.X - viewport.ImageMinimum.X),
            viewport.ImageMinimum.Y + (1f - normalized.Y) * (viewport.ImageMaximum.Y - viewport.ImageMinimum.Y));
    }

    private void CompleteSliceSelection(VoxelAddress? hovered)
    {
        if (_sliceDrawData == null || !_voxelDragAnchor.HasValue)
        {
            CompleteClickSelection(hovered);
            return;
        }

        SliceCellDrawData? start = FindSliceCell(_voxelDragAnchor.Value);
        SliceCellDrawData? end = hovered.HasValue ? FindSliceCell(hovered.Value) : null;

        if (!start.HasValue || !end.HasValue)
        {
            CompleteClickSelection(hovered);
            return;
        }

        int minimumU = Math.Min(start.Value.U, end.Value.U);
        int maximumU = Math.Max(start.Value.U, end.Value.U);
        int minimumV = Math.Min(start.Value.V, end.Value.V);
        int maximumV = Math.Max(start.Value.V, end.Value.V);
        var addresses = new List<VoxelAddress>();
        for (int v = minimumV; v <= maximumV; v++)
        {
            for (int u = minimumU; u <= maximumU; u++)
            {
                if (_sliceDrawData.TryGetCell(u, v, out var cell))
                    addresses.Add(cell.Address);
            }
        }

        SetVoxelSelection(addresses, end.Value.Address, ImGui.GetIO().KeyCtrl);
    }

    private void Complete3DSelection(SimulationViewport viewport, VoxelAddress? hovered)
    {
        if (!_voxelDragStart.HasValue || _drawData == null)
        {
            CompleteClickSelection(hovered);
            return;
        }

        var start = new Vector2(
            _voxelDragStart.Value.X * viewport.Width,
            (1f - _voxelDragStart.Value.Y) * viewport.Height);

        var end = new Vector2(
            viewport.NormalizedMousePosition.X * viewport.Width,
            (1f - viewport.NormalizedMousePosition.Y) * viewport.Height);

        var minimum = Vector2.Min(start, end);
        var maximum = Vector2.Max(start, end);
        const float ClickTolerance = 3f;
        if (Vector2.DistanceSquared(start, end) <= ClickTolerance * ClickTolerance)
        {
            CompleteClickSelection(hovered ?? _voxelDragAnchor);
            return;
        }

        var addresses = new List<VoxelAddress>();
        foreach (var chunk in _drawData.Chunks.Values)
        {
            if (!IsChunkVisibleForPicking(chunk))
                continue;

            ReadOnlySpan<VoxelDrawData> cells = chunk.Cells;
            for (int localIndex = 0; localIndex < cells.Length; localIndex++)
            {
                ref readonly var cell = ref cells[localIndex];
                if (!IsSelectableIn3D(cell))
                    continue;

                var world = chunk.GetWorldCoordinates((ushort)localIndex);
                var center = new Vector3(world.X + 0.5f, world.Y + 0.5f, world.Z + 0.5f);
                var projected = Raylib.GetWorldToScreenEx(center, _camera3D, viewport.Width, viewport.Height);
                if (projected.X >= minimum.X &&
                    projected.X <= maximum.X &&
                    projected.Y >= minimum.Y &&
                    projected.Y <= maximum.Y)
                {
                    addresses.Add(new VoxelAddress(chunk.Identity, (ushort)localIndex));
                }
            }
        }

        SetVoxelSelection(addresses, hovered ?? addresses.FirstOrDefault(), ImGui.GetIO().KeyCtrl);
    }

    private SliceCellDrawData? FindSliceCell(VoxelAddress address)
    {
        if (_sliceDrawData != null &&
            _sliceDrawData.TryLocate(address, out int u, out int v) &&
            _sliceDrawData.TryGetCell(u, v, out var cell))
        {
            return cell;
        }

        return null;
    }

    private static bool IsSelectableIn3D(in VoxelDrawData cell)
    {
        return cell.IsVisible && cell.VisibleFaces != VoxelFaceMask.None ||
               cell.RoomId == VoxelClassification.RoomSolid ||
               cell.RoomId == VoxelClassification.RoomVoid;
    }

    private void CompleteClickSelection(VoxelAddress? address)
    {
        if (!address.HasValue)
        {
            if (!ImGui.GetIO().KeyCtrl)
                ClearVoxelSelection();

            return;
        }

        if (ImGui.GetIO().KeyCtrl)
        {
            if (!_selectedCells.Add(address.Value))
                _selectedCells.Remove(address.Value);

            _selectedCell = _selectedCells.Contains(address.Value)
                ? address
                : _selectedCells.Cast<VoxelAddress?>().FirstOrDefault();

            if (_selectedCell.HasValue)
            {
                SyncVoxelDraft(_selectedCell.Value);
                SelectChunk(_selectedCell.Value.Chunk.Position);
            }

            RebuildHighlights();
            return;
        }

        SetSingleVoxelSelection(address.Value);
    }

    private void SetSingleVoxelSelection(VoxelAddress address)
    {
        _selectedCells.Clear();
        _selectedCells.Add(address);
        _selectedCell = address;
        SyncVoxelDraft(address);
        SelectChunk(address.Chunk.Position);
        RebuildHighlights();
    }

    private void SetVoxelSelection(IEnumerable<VoxelAddress> addresses, VoxelAddress primary, bool additive)
    {
        if (!additive)
            _selectedCells.Clear();

        foreach (var address in addresses)
            _selectedCells.Add(address);

        _selectedCell = _selectedCells.Contains(primary)
            ? primary
            : _selectedCells.Cast<VoxelAddress?>().FirstOrDefault();

        if (_selectedCell.HasValue)
        {
            SyncVoxelDraft(_selectedCell.Value);
            SelectChunk(_selectedCell.Value.Chunk.Position);
        }

        RebuildHighlights();
    }

    private void ClearVoxelSelection()
    {
        _selectedCell = null;
        _selectedCells.Clear();
        RebuildHighlights();
    }

    private void SyncVoxelDraft(VoxelAddress address)
    {
        if (!TryGetVoxelDetails(address, out var details, out _))
            return;

        _voxelClassificationDraft = details.RoomId;

        // Block and Unblock use the draft as the faces to change, not as a mask to copy. Thus, this method does not
        // replace the draft with the faces of the selected voxel.
        if (_blockedFacesEditMode == BlockedFacesEditMode.Set)
            _voxelBlockedFacesDraft = details.BlockedFaces;

        if (VoxelPermeability.IsValid(details.Permeability))
            _voxelPermeabilityDraft = details.Permeability;
    }

    /// <summary>
    ///     Returns the face state of <paramref name="address" /> from the host. When the voxel or its chunk changed, it
    ///     also gets a newer state from the host.
    /// </summary>
    /// <returns>
    ///     The last state that the host returned for this voxel, which can be for the previous chunk revision, or
    ///     <see langword="null" /> before the first reply.
    /// </returns>
    private VoxelFaceState? GetVoxelFaceState(VoxelAddress address)
    {
        if (_simulation is not { } simulation ||
            !simulation.Snapshots.TryGetValue(address.Chunk.Position, out var chunk))
        {
            return null;
        }

        var key = (address, simulation.Id, chunk.Version);
        if (_faceStateKey != key && !_faceStateInFlight)
        {
            _faceStateInFlight = true;
            var cell = VoxelCell.From(address);
            var id = simulation.Id;
            Send(
                session => session.GetVoxelFaceState(cell, id),
                result =>
                {
                    _faceStateInFlight = false;

                    // A read with an error also keeps its key, so the viewer does not send a new read for a missing
                    // chunk in each frame.
                    _faceStateKey = key;
                    _faceState = result.Value;
                });
        }

        return _faceStateKey is { } last && last.Address == address && last.Simulation == simulation.Id
            ? _faceState
            : null;
    }

    private void ApplyPaintMutation(List<VoxelAddress> addresses)
    {
        if (addresses.Count == 0)
            return;

        switch (_voxelEditTool)
        {
            case VoxelEditTool.PaintClassification:
                ApplyClassification(addresses, _voxelClassificationDraft);
                break;
            case VoxelEditTool.PaintGas:
                ApplyGasInjection(addresses);
                break;
            case VoxelEditTool.EraseGas:
                ApplyClearGas(addresses);
                break;
            case VoxelEditTool.PaintFaces:
                ApplyBlockedFaces(addresses, _voxelBlockedFacesDraft, _blockedFacesEditMode);
                break;
            case VoxelEditTool.PaintPermeability:
                ApplyPermeability(addresses, _voxelPermeabilityDraft);
                break;
        }
    }

    private void PaintTo(VoxelAddress address)
    {
        if (!_lastPaintedCell.HasValue ||
            _lastPaintedCell.Value.Chunk != address.Chunk ||
            _drawData == null ||
            !_drawData.Chunks.TryGetValue(address.Chunk.Position, out var chunk))
        {
            if (_paintedCells.Add(address))
                ApplyPaintMutation([address]);

            _lastPaintedCell = address;
            return;
        }

        // The cells of one frame go to the host as one edit, so a displacing stroke collects their gas together.
        var stroke = new List<VoxelAddress>();

        var from = chunk.GetCoordinates(_lastPaintedCell.Value.LocalIndex);
        var to = chunk.GetCoordinates(address.LocalIndex);
        int steps = Math.Max(Math.Abs(to.X - from.X), Math.Max(Math.Abs(to.Y - from.Y), Math.Abs(to.Z - from.Z)));
        for (int step = 0; step <= steps; step++)
        {
            float amount = steps == 0 ? 0f : step / (float)steps;
            int x = (int)MathF.Round(from.X + (to.X - from.X) * amount);
            int y = (int)MathF.Round(from.Y + (to.Y - from.Y) * amount);
            int z = (int)MathF.Round(from.Z + (to.Z - from.Z) * amount);
            var cell = new VoxelAddress(chunk.Identity, chunk.GetLocalIndex(x, y, z));
            if (_paintedCells.Add(cell))
                stroke.Add(cell);
        }

        ApplyPaintMutation(stroke);
        _lastPaintedCell = address;
    }

    private void RenderVoxelContextMenu()
    {
        if (!ImGui.BeginPopup("Voxel Actions##voxel-context"))
            return;

        ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("selected-voxel-count", ("count", _selectedCells.Count)));
        bool editingBlocked = IsEditingBlocked;
        if (editingBlocked)
            ImGui.BeginDisabled();

        RenderContextInjectionMenu();

        RenderContextPortalMenu();

        if (ImGui.MenuItem(Locale.GetString("common-clear-gas")))
            ApplyClearGas(_selectedCells);

        if (ImGui.MenuItem(Locale.GetString("clear-cell")))
            ApplyClearCell(_selectedCells);

        if (ImGui.BeginMenu(Locale.GetString("common-set-classification")))
        {
            if (ImGui.MenuItem(Locale.GetString("unassigned-classification")))
                ApplyClassification(_selectedCells, VoxelClassification.RoomUnassigned);

            if (ImGui.MenuItem(Locale.GetString("solid-classification")))
                ApplyClassification(_selectedCells, VoxelClassification.RoomSolid);

            if (ImGui.MenuItem(Locale.GetString("void-classification")))
                ApplyClassification(_selectedCells, VoxelClassification.RoomVoid);

            if (ImGui.MenuItem(Locale.GetString("draft-classification", ("classification", _voxelClassificationDraft))))
                ApplyClassification(_selectedCells, _voxelClassificationDraft);

            ImGui.EndMenu();
        }

        if (ImGui.MenuItem(Locale.GetString("set-temperature", ("temperature", _injectionTemperature.ToString("F1")))))
            ApplyTemperature(_selectedCells, _injectionTemperature);

        if (ImGui.MenuItem(GetBlockedFacesActionLabel()))
            ApplyBlockedFaces(_selectedCells, _voxelBlockedFacesDraft, _blockedFacesEditMode);

        if (ImGui.MenuItem(
                Locale.GetString(
                    "set-permeability-menu",
                    ("value", VoxelFaceLabels.FormatPermeability(_voxelPermeabilityDraft)))))
        {
            ApplyPermeability(_selectedCells, _voxelPermeabilityDraft);
        }

        if (editingBlocked)
            ImGui.EndDisabled();

        ImGui.Separator();
        if (ImGui.MenuItem(Locale.GetString("frame-voxel")) &&
            _selectedCell.HasValue &&
            _drawData != null &&
            _drawData.Chunks.TryGetValue(_selectedCell.Value.Chunk.Position, out var chunk))
        {
            var coordinates = chunk.GetCoordinates(_selectedCell.Value.LocalIndex);
            MoveCameraToVoxel(chunk, coordinates.X, coordinates.Y, coordinates.Z);
        }

        ImGui.EndPopup();
    }

    private void RenderContextPortalMenu()
    {
        AtmosCellRef? selected = GetSelectedAtmosCell();
        if (!selected.HasValue || !ImGui.BeginMenu(Locale.GetString("portal")))
            return;

        if (ImGui.MenuItem(Locale.GetString("start-portal-here")))
        {
            _document.Topology.PortalFirst = selected;
            _document.Topology.PortalSecond = null;
            _document.TopologyFeedback = null;
        }

        bool canCreate = _document.Topology.PortalFirst.HasValue && GetTopologyFlags() != ExplicitLinkFlags.None;
        ImGui.BeginDisabled(!canCreate);
        if (ImGui.MenuItem(Locale.GetString("create-portal-to-here")))
        {
            _document.Topology.PortalSecond = selected;
            CreatePortalFromCapturedEndpoints();
        }

        ImGui.EndDisabled();

        ImGui.Separator();
        if (_document.Topology.PortalFirst.HasValue)
            ImGuiExtensions.TextDisabledUnformatted(
                Locale.GetString(
                    "portal-first-endpoint",
                    ("cell", FormatCell(_document.Topology.PortalFirst.Value).Replace('\n', ' '))));
        else
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("portal-first-endpoint-instruction"));

        if (GetTopologyFlags() == ExplicitLinkFlags.None)
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("enable-transport-mode-in-topology"));

        ImGui.EndMenu();
    }

    private void RenderContextInjectionMenu()
    {
        if (!ImGui.BeginMenu(Locale.GetString("inject")))
            return;

        if (Gases.Count == 0)
        {
            ImGuiExtensions.TextDisabledUnformatted(Locale.GetString("no-gases-registered"));
            ImGui.EndMenu();
            return;
        }

        for (int gasId = 0; gasId < Gases.Count; gasId++)
        {
            ImGui.PushID(gasId);
            if (ImGui.BeginMenu(FormatGas(gasId)))
            {
                ImGui.SetNextItemWidth(180f);
                ImGui.SliderFloat(
                    Locale.GetString("moles-context-injection"),
                    ref _contextInjectionMoles,
                    0.01f,
                    100f,
                    "%.2f mol",
                    ImGuiSliderFlags.Logarithmic);

                ImGuiExtensions.TextDisabledUnformatted(
                    Locale.GetString("temperature-kelvin", ("temperature", _injectionTemperature.ToString("F1"))));

                if (ImGui.Button(Locale.GetString("inject-context-confirm"), new Vector2(140f, 0f)))
                {
                    ApplyGasInjection(
                        _selectedCells,
                        gasId,
                        _contextInjectionMoles,
                        _injectionTemperature);

                    ImGui.CloseCurrentPopup();
                }

                ImGui.EndMenu();
            }

            ImGui.PopID();
        }

        ImGui.EndMenu();
    }

    private void ApplyClassification(IEnumerable<VoxelAddress> addresses, int classification)
    {
        var displacement = _document.Displacement;
        ApplyVoxelMutation(
            addresses,
            Locale.GetString("set-classification-action", ("classification", classification)),
            (session, cells, id) => session.SetVoxelClassification(cells, classification, id, displacement));
    }

    private void ApplyGasInjection(IEnumerable<VoxelAddress> addresses)
    {
        if (Gases.Count == 0)
        {
            _document.VoxelFeedback = Report(Locale.GetString("register-gas-before-injecting-voxels"), true);
            return;
        }

        _injectionGasId = Math.Clamp(_injectionGasId, 0, Gases.Count - 1);
        ApplyGasInjection(addresses, _injectionGasId, _injectionMoles, _injectionTemperature);
    }

    private void ApplyGasInjection(
        IEnumerable<VoxelAddress> addresses,
        int gasId,
        float moles,
        float temperature)
    {
        ApplyVoxelMutation(
            addresses,
            Locale.GetString("injected-gas-into", ("moles", moles.ToString("G4")), ("gas", FormatGas(gasId))),
            (session, cells, id) => session.AddVoxelGas(cells, gasId, moles, temperature, id));
    }

    private void ApplyClearGas(IEnumerable<VoxelAddress> addresses)
    {
        ApplyVoxelMutation(
            addresses,
            Locale.GetString("cleared-gas-from"),
            static (session, cells, id) => session.ClearVoxelGas(cells, id));
    }

    private void ApplyClearCell(IEnumerable<VoxelAddress> addresses)
    {
        ApplyVoxelMutation(
            addresses,
            Locale.GetString("cleared-cells"),
            static (session, cells, id) => session.ClearVoxelCells(cells, id));
    }

    private void ApplyTemperature(IEnumerable<VoxelAddress> addresses, float temperature)
    {
        ApplyVoxelMutation(
            addresses,
            Locale.GetString("set-temperature-for", ("temperature", temperature.ToString("F1"))),
            (session, cells, id) => session.SetVoxelTemperature(cells, temperature, id));
    }

    private void ApplyBlockedFaces(IEnumerable<VoxelAddress> addresses, VoxelFaces faces, BlockedFacesEditMode mode)
    {
        string label = VoxelFaceLabels.Format(faces, Locale.GetString("blocked-faces-none"));
        string action = mode switch
        {
            BlockedFacesEditMode.Block => Locale.GetString("block-faces-action", ("faces", label)),
            BlockedFacesEditMode.Unblock => Locale.GetString("unblock-faces-action", ("faces", label)),
            _ => Locale.GetString("set-blocked-faces-action", ("faces", label))
        };

        ApplyFaceMutation(
            addresses,
            action,
            (session, cells, dimensions, id) => VoxelFaceEdits.SetBlockedFaces(session, cells, faces, mode, dimensions, id));
    }

    private void ApplyPermeability(IEnumerable<VoxelAddress> addresses, float permeability)
    {
        ApplyFaceMutation(
            addresses,
            Locale.GetString("set-permeability-action", ("value", VoxelFaceLabels.FormatPermeability(permeability))),
            (session, cells, dimensions, id) =>
                VoxelFaceEdits.SetPermeability(session, cells, permeability, dimensions, id));
    }

    /// <summary>
    ///     Returns the label of the button and menu item that apply the face draft to the selection, such as
    ///     <c>Block Faces (-X, +X)</c>.
    /// </summary>
    private string GetBlockedFacesActionLabel()
    {
        string faces = VoxelFaceLabels.Format(_voxelBlockedFacesDraft, Locale.GetString("blocked-faces-none"));
        string key = _blockedFacesEditMode switch
        {
            BlockedFacesEditMode.Block => "block-faces-menu",
            BlockedFacesEditMode.Unblock => "unblock-faces-menu",
            _ => "set-blocked-faces-menu"
        };

        return Locale.GetString(key, ("faces", faces));
    }

    /// <summary>
    ///     Sends a face or gas volume edit for the active simulation and shows its result. If the session throws an exception, the
    ///     method shows the session's message. If the edit touched only solid or void voxels, it shows an error.
    /// </summary>
    /// <param name="addresses">The voxels. The method copies the cells before it puts the command in the queue.</param>
    /// <param name="action">The localized action for the feedback line.</param>
    /// <param name="mutation">
    ///     Runs on the host thread with the cells, the chunk dimensions and the simulation id. It must capture only
    ///     copied values.
    /// </param>
    private void ApplyFaceMutation(
        IEnumerable<VoxelAddress> addresses,
        string action,
        Func<WorkbenchSession, VoxelCell[], Int3, AtmosSimulationId, VoxelFaceEditResult> mutation)
    {
        VoxelCell[] targets = addresses.Select(VoxelCell.From).Distinct().ToArray();
        if (targets.Length == 0 || _simulation is not { } simulation || IsEditingBlocked)
            return;

        var id = simulation.Id;
        var dimensions = simulation.ChunkDimensions;
        Send(
            session => mutation(session, targets, dimensions, id),
            result =>
            {
                if (result.Exception is { } exception)
                {
                    _document.VoxelFeedback = new FeedbackMessage(DescribeFailure(exception), true);
                    return;
                }

                var feedback = VoxelFaceEdits.Describe(action, result.Value);
                _document.VoxelFeedback = feedback.IsError ? Report(feedback.Message, true) : feedback;
            });
    }

    /// <summary>
    ///     Sends a voxel edit for the active simulation.
    /// </summary>
    /// <param name="addresses">The voxels. The cells are copied before the command is queued.</param>
    /// <param name="action">The localized action for the feedback line.</param>
    /// <param name="mutation">
    ///     Runs on the host thread with the cells and the simulation id, and returns how many voxels it edited. It must
    ///     capture only copied values.
    /// </param>
    private void ApplyVoxelMutation(
        IEnumerable<VoxelAddress> addresses,
        string action,
        Func<WorkbenchSession, IReadOnlyCollection<VoxelCell>, AtmosSimulationId, int> mutation)
    {
        VoxelCell[] targets = addresses.Select(VoxelCell.From).Distinct().ToArray();
        if (targets.Length == 0 || _simulation is not { } simulation || IsEditingBlocked)
            return;

        var id = simulation.Id;
        Send(
            session => mutation(session, targets, id),
            result =>
            {
                // A failure is already in the log.
                if (result.Succeeded)
                {
                    _document.VoxelFeedback = new FeedbackMessage(
                        Locale.GetString("voxel-mutation-feedback", ("action", action), ("edited", result.Value)),
                        false);
                }
            });
    }
}