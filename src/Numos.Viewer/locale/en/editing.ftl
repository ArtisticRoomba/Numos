three-d-voxel = 3D Voxel
selected-voxel-count =
    { $count ->
        [one] { $count } voxel
       *[other] { $count } voxels
    }
clear-cell = Clear Cell
unassigned-classification = Unassigned (0)
solid-classification = Solid (-2)
void-classification = Void (-1)
draft-classification = Room { $classification }
set-temperature = Set Temperature to { $temperature } K
frame-voxel = Frame Voxel
portal = Portal
start-portal-here = Start Portal Here
create-portal-to-here = Create Portal to Here
portal-first-endpoint = From: { $cell }
portal-first-endpoint-instruction = No portal started.
enable-transport-mode-in-topology = Turn on Gas transport or Thermal conduction in Topology first.
inject = Inject
no-gases-registered = No gases
moles-context-injection = Moles##context-injection
temperature-kelvin = Temperature: { $temperature } K
inject-context-confirm = Inject##context-confirm
set-classification-action = Set classification { $classification }
push-gas-out = Push gas out
push-gas-out-tooltip = When an edit turns voxels solid, their gas moves into the neighbouring air instead of being deleted.
register-gas-before-injecting-voxels = Add a gas before injecting.
injected-gas-into = Injected { $moles } mol { $gas } into
cleared-gas-from = Cleared gas from
cleared-cells = Cleared
set-temperature-for = Set temperature to { $temperature } K for
voxel-mutation-feedback = { $action } { $edited } voxel{ $edited ->
    [one] .
   *[other] s.
    }

select-box-tool = Box Select
paint-room-tool = Paint Room
paint-gas-tool = Paint Gas
erase-gas-tool = Erase Gas
classification-label = Classification
toolbar-room-id-label = Room ID
amount-mol-label = Amount (mol)
temperature-k-label = Temperature (K)
no-voxels-selected = No voxels selected.
voxels-selected =
    { $count ->
        [one] { $count } voxel selected
       *[other] { $count } voxels selected
    }
clear-selection-button = Clear Selection

ignite-tool = Ignite
paint-faces-tool = Paint Faces
paint-permeability-tool = Paint Permeability
faces-all = All
faces-none = None
faces-invert = Invert
blocked-faces-summary =
    { $mode ->
        [block] Block { $faces }
        [unblock] Unblock { $faces }
       *[set] { $faces }
    }
faces-mode-set = Set
faces-mode-block = Block
faces-mode-unblock = Unblock
faces-mode-set-tooltip = Replace the voxel's blocked faces with the marked ones
faces-mode-block-tooltip = Block the marked faces
faces-mode-unblock-tooltip = Unblock the marked faces
blocked-faces-mode-tooltip = Portals and docks ignore blocked faces.
faces-selection = Selected
faces-selection-count =
    { $count ->
        [one] { $count } air voxel
       *[other] { $count } air voxels
    }
faces-use-selection = Use
faces-use-selection-tooltip = Mark the faces that every selected voxel blocks
faces-preview-solid-or-void = Solid or void, so Paint Faces skips it
set-blocked-faces-menu = Set Faces ({ $faces })
block-faces-menu = Block Faces ({ $faces })
unblock-faces-menu = Unblock Faces ({ $faces })
set-blocked-faces-action = Set blocked faces to { $faces } for
block-faces-action = Blocked faces { $faces } on
unblock-faces-action = Unblocked faces { $faces } on
permeability-tooltip = 1 is open air, 0.001 the lowest. Ctrl+click to type a value. To seal a face, use Paint Faces.
permeability-presets = Presets
permeability-preset-open = Open air ({ $value })
permeability-preset-grille = Grille ({ $value })
permeability-preset-flap-curtain = Flap curtain ({ $value })
permeability-preset-cracked-window = Cracked window ({ $value })
set-permeability-menu = Set Permeability to { $value }
set-permeability-button = Set Permeability
set-permeability-action = Set permeability to { $value } for
gas-volume-draft-label = Gas volume (m³)
gas-volume-draft-tooltip = A voxel holds { $voxel }. Its gas keeps at least { $minimum }.
gas-volume-mode-compress = Compress
gas-volume-mode-displace = Displace
gas-volume-mode-delete = Delete
gas-volume-mode-compress-tooltip = Keeps the gas, so less room heats it and raises the pressure
gas-volume-mode-displace-tooltip = Pushes the gas that no longer fits into the neighbouring voxels, and pulls gas back from them when the voxel gets room again
gas-volume-mode-delete-tooltip = Removes the gas that no longer fits
set-gas-volume-button = Set Gas Volume
change-gas-volume-button = Change Gas Volume
change-gas-volume-tooltip = Adds the value to the gas volume of each selected voxel. A negative value takes room from the gas.
reset-gas-volume-button = Reset Gas Volume
reset-gas-volume-tooltip = Gives back the room that gas volume edits took, not the room that stages take
set-gas-volume-action = Set gas volume to { $volume } ({ $mode }) for
change-gas-volume-action = Changed gas volume by { $volume } ({ $mode }) on
reset-gas-volume-action = Reset gas volume ({ $mode }) on
face-edit-solid-or-void-skipped =
    Skipped { $skipped } solid or void voxel{ $skipped ->
        [one] {""}
       *[other] s
    }.
face-edit-solid-or-void-only =
    Nothing changed: { $skipped ->
        [one] the voxel is
       *[other] all { $skipped } voxels are
    } solid or void.
