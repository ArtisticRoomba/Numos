topology = Topology
links = LINKS
selected-connection = Selected Connection
type = TYPE
area = AREA
endpoints = Endpoints
first-cell = FIRST CELL
second-cell = SECOND CELL
showing-links = Showing {$count} of {$total} links.
remove-connection-ellipsis = Remove Connection...
new-connection = New Connection
gas-transport = Gas transport
gas-transport-tooltip = Gas flow and diffusion, plus the heat the gas carries.
thermal-conduction = Thermal conduction
thermal-conduction-tooltip = Heat conduction, even when no gas moves through.
opening-area = Opening area
of-a-face = of a face
opening-area-tooltip = Fraction of a voxel face open to gas, for each new link. Conduction isn't scaled.
enable-transport-mode = Turn on Gas transport or Thermal conduction to create a connection.
new-portal = New Portal
pick-portal-endpoints-instructions = Click Pick, then a voxel. For a voxel in another simulation, click its viewport first.
pick-portal-endpoint = Pick
cancel-portal-pick = Cancel Pick
picking-portal-endpoint = Click a voxel in a viewport to set endpoint {$number}. Press Esc to cancel.
endpoint-number = ENDPOINT {$number}
not-captured = Not set
create-portal = Create Portal
new-rectangular-face-dock = New Rectangular Face Dock
first = First
second = Second
rotation = Rotation
flip-u = Flip U
flip-v = Flip V
create-dock = Create Dock
created-dock-feedback =
    Created dock with { $count ->
        [one] { $count } link
       *[other] { $count } links
    }. It activates on the next tick.
could-not-create-dock = Could not create the dock: {$message}
no-simulation-for-endpoint = {$label}: no simulation
endpoint-simulation = {$label} simulation
topology-no-chunks = No chunks
endpoint-chunk = {$label} chunk
endpoint-face = {$label} face
selected-connection-no-longer-exists = The selected connection no longer exists.
remove-connection-confirmation =
    This {$kind} and { $count ->
        [one] its { $count } link
       *[other] its { $count } links
    } will be removed on the next tick.
remove-connection = Remove Connection
queued-connection-removal = The connection will be removed on the next tick.
could-not-remove-connection = Could not remove the connection: {$message}
each-dock-endpoint-needs-a-chunk = Each dock endpoint needs a chunk.
created-portal-feedback = Created portal. It activates on the next tick.
could-not-create-portal = Could not create the portal: {$message}
voxel-number = voxel {$index}
not-applicable = n/a
mixed = Mixed
area-fraction-of-face = {$fraction} of a face
config-default = Default
link-set = Link Set
dock = Dock
pending-activation = Pending activation
active = Active
pending-removal = Pending removal
