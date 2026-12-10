chunk = Chunk
cell = Cell
slice-uv = Slice UV
temperature = Temperature
pressure = Pressure
velocity = Velocity
speed = Speed
total-amount = Total amount
amount-excluding-invalid = { $amount }, excluding invalid amounts
primary-gas = Primary gas
room = Room
selected-voxel-chunk-missing = Not present at this tick.
details-unavailable-revision = Loading...
gas-makeup = Gas makeup
gas-count =
    { $count ->
        [one] { $count } gas
       *[other] { $count } gases
    }
no-valid-amounts = No valid amounts
vacuum = Vacuum
share = Share
invalid-not-in-bar = invalid
room-solid = Solid ({ $id })
room-void = Void ({ $id })
room-unassigned = Unassigned ({ $id })
cell-index = index { $index }
none = none
gas-name-id = { $name } ({ $id })
gas-id = Gas { $id }
waiting-for-chunk-snapshot = Loading...
dimensions = Dimensions
voxel-dimensions = { $x } × { $y } × { $z } voxels
total-voxels = Total voxels
active-voxels = Active voxels
active-gases = Active gases
simulation-state-label = State
max-pressure = Max pressure
average-pressure-non-zero-voxels = Avg pressure (non-zero voxels)
not-captured-current-visualization = Not in this view
min-temperature-non-zero-voxels = Min temperature (non-zero voxels)
max-temperature = Max temperature
flow = Flow

# Rows of the Flow readout. The key is diagnostic- and the diagnostic key in kebab case (Ui/StageDiagnosticsReadout.cs).
diagnostic-substeps-last-tick = Substeps
diagnostic-simulated-seconds = Simulated time
diagnostic-substep-cap-engaged = Substep cap engaged
diagnostic-max-courant-number = Max Courant number
diagnostic-max-signal-speed-mps = Max signal speed
diagnostic-clamped-velocity-count = Clamped velocities
diagnostic-negative-internal-energy-count = Negative energies
diagnostic-negative-moles-count = Negative moles
diagnostic-non-finite-cell-count = Non-finite cells
diagnostic-sound-speed-reduction = Sound speed reduction
diagnostic-flow-groups = Flow groups
diagnostic-slowed-chunks = Slowed chunks
blocked-faces = Blocked faces
blocked-faces-none = none
permeability = Permeability
gas-volume = Gas volume
permeability-open = { $value } (open)
face-factors = Face factors
face-factors-pending = loading...
face-factors-tooltip = 0 is shut, 1 is open air. Counts the blocked faces and permeability on both sides, and whether the neighbour is air.
