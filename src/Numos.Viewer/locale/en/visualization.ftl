visualization = Visualization
show-slice-viewport = Show slice viewport
three-dimensional = 3D
two-dimensional = 2D
chunk-outlines = Chunk outlines
voxel-outlines = Voxel outlines
voxel-outlines-tooltip = 3D: only for a focused chunk, or up to { $max-outlined-voxels } voxels. 2D: only when cells are at least { $min-outline-pixels } px wide.
transparent-voxels = Transparent voxels
velocity-arrows = Velocity arrows
velocity-arrows-tooltip = At most { $max-arrows } arrows, so large scenes skip voxels. Zoom the 2D view in to see more.
arrow-scale = Arrow scale
velocity-arrow-scale-tooltip = Seconds of travel per arrow. At 0.05 s, 20 m/s draws a one-voxel arrow. Capped at { $max-length } voxels.
normal-ranges = Normal ranges
range-bar-average = avg
range-bar-maximum = max

no-chunks-available = No chunks available.
axis-x-yz-plane = X (YZ plane)
axis-y-xz-plane = Y (XZ plane)
axis-z-xy-plane = Z (XY plane)
slice-plane-description = Global voxel coordinate. Scroll to zoom, middle-drag to pan.
fit-plane-button = Fit Plane
frame-focused-chunk-button = Frame Focused Chunk
showing-label = Showing
of-label = of
to-label = to
plane-label = Plane
slice-plane-cell-count = {$width} × {$height} cells, {$chunks} chunks
minimum-label = Minimum
maximum-label = Maximum
custom-resolution-checkbox = Custom resolution
legend-resolution-levels =
    { $count ->
        [one] { $count } level
       *[other] { $count } levels
    }
fixed-range-mode = Fixed
automatic-range-offset-mode = Automatic ± {$offset}
automatic-range-mode = Automatic
automatic-bounds-checkbox = Automatic bounds
offset-label = ± Offset
automatic-bounds-offset-tooltip = Widens the automatic range by this much on each side.
minimum-short-label = Min
maximum-short-label = Max
legend-clipped-label = Clipped
legend-clipped-cells = {$above} above, {$below} below
legend-invalid-cells =
    { $count ->
        [one] Invalid: { $count } cell
       *[other] Invalid: { $count } cells
    }
legend-missing-data =
    { $field ->
        [velocity] Some chunks have no velocity data.
        [density] Some chunks have no density data.
        [density-gradient] Some chunks have no density gradient data.
        [permeability] Some chunks have no permeability data.
       *[other] Some chunks have no data for this map.
    }
all-chunks = All chunks
focus-chunk-id = Focus##chunk-focus
frame-view = Frame View
show-all-chunks = Show All Chunks
slice-cell-2d = 2D Slice Cell
blocked-faces-overlay = Blocked faces
blocked-faces-overlay-tooltip = Light panes in 3D, thick cell edges in 2D. In 2D, a circle with a dot marks a face out of the page, a circle with a cross a face into the page, and a filled circle both.
blocked-faces-legend-tooltip = The marks show each voxel's own blocked faces. A neighbour can also shut a shared face. Face factors in Properties shows the result.
blocked-faces-legend-face = Blocked face
blocked-faces-legend-out-of-page = { $face } blocked, out of the page
blocked-faces-legend-into-page = { $face } blocked, into the page
blocked-faces-legend-both = { $outOfPage } and { $intoPage } blocked
