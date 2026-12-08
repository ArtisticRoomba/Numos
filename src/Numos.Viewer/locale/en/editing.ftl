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
draft-classification = Draft ({ $classification })
set-temperature = Set Temperature to { $temperature } K
frame-voxel = Frame Voxel
portal = Portal
start-portal-here = Start Portal Here
create-portal-to-here = Create Portal to Here
portal-first-endpoint = From: { $cell }
portal-first-endpoint-instruction = Start a portal at its first endpoint.
enable-transport-mode-in-topology = Enable a transport mode in the Topology properties.
inject = Inject
no-gases-registered = No gases registered
moles-context-injection = Moles##context-injection
temperature-kelvin = Temperature: { $temperature } K
inject-context-confirm = Inject##context-confirm
set-classification-action = Set classification { $classification }
push-gas-out = Push gas out
push-gas-out-tooltip = When a voxel turns solid, push its gas into the air voxels next to it instead of deleting it. Applies to Paint Room, Set Classification, Fill Selected Chunk and Seal With Walls.
register-gas-before-injecting-voxels = Register a gas before injecting voxels.
injected-gas-into = Injected { $moles } mol { $gas } into
cleared-gas-from = Cleared gas from
cleared-cells = Cleared
set-temperature-for = Set temperature to { $temperature } K for
voxel-mutation-feedback = { $action } { $edited } voxel{ $edited ->
    [one] .
   *[other] s.
    }

select-box-tool = Select / Box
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
faces-mode-set = Set
faces-mode-block = Block
faces-mode-unblock = Unblock
blocked-faces-mode-tooltip = Set replaces a voxel's mask with the ticked faces. Block adds them, and Unblock clears them. A face stays shut while the neighbour blocks its own side of it. Portals and docks ignore the mask.
set-blocked-faces-menu = Set Faces ({ $faces })
block-faces-menu = Block Faces ({ $faces })
unblock-faces-menu = Unblock Faces ({ $faces })
set-blocked-faces-action = Set blocked faces to { $faces } for
block-faces-action = Blocked faces { $faces } on
unblock-faces-action = Unblocked faces { $faces } on
permeability-tooltip = Permeability: how easily gas crosses the voxel, from 1 (open air) down to 0.001. Ctrl+click to type a value. To seal a face, block it with Paint Faces.
permeability-presets = Presets
permeability-preset-open = Open air ({ $value })
permeability-preset-grille = Grille ({ $value })
permeability-preset-flap-curtain = Flap curtain ({ $value })
permeability-preset-cracked-window = Cracked window ({ $value })
set-permeability-menu = Set Permeability to { $value }
set-permeability-button = Set Permeability
set-permeability-action = Set permeability to { $value } for
face-edit-solid-or-void-skipped = Skipped { $skipped } solid or void voxel{ $skipped ->
    [one] , which holds no face data.
   *[other] s, which hold no face data.
    }
face-edit-solid-or-void-only = Solid and void voxels hold no face data, so { $skipped ->
    [one] the voxel was not
   *[other] none of the { $skipped } voxels were
    } changed.
