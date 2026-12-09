remove-chunk-tools = Remove Chunk?##tools
selected-chunk-no-longer-exists = The selected chunk no longer exists.
remove-chunk-confirmation = Chunk { $chunkPosition } will be removed with its gas and any portal or dock links on it. To undo, branch from an earlier tick in the Timeline.
remove-chunk = Remove Chunk

new-chunk = New chunk
new-chunk-x = X##new-chunk
new-chunk-y = Y##new-chunk
new-chunk-z = Z##new-chunk
initial-room-id = Initial room ID##new-chunk
chunk-grid-position-tooltip = In chunks, not voxels.
new-chunk-classification-tooltip = Set on every voxel of the new chunk. 0 unassigned, -1 void, -2 solid, above 0 a room ID.
add-chunk = Add Chunk
move-camera = Frame Chunk
seal-with-walls = Seal With Walls
seal-with-walls-tooltip = Makes the voxels along the chunk's outer faces solid.
unsleep = Wake
remove-chunk-menu = Remove...
awake = Awake
sleeping = Sleeping
unknown = Unknown
select-chunk-to-act = No chunk selected.
move-camera-chunk-action = Frame Chunk##chunk-action
unsleep-chunk-action = Wake##chunk-action
seal-with-walls-chunk-action = Seal With Walls##chunk-action
remove-chunk-action = Remove Chunk...##chunk-action
classification-chunk-fill = Classification##chunk-fill
fill-selected-chunk = Fill Selected Chunk

message-project-add-chunk = Added chunk { $position }.
message-project-add-chunk-failed = Could not add chunk { $position }: { $message }
message-project-remove-chunk = Removed chunk { $position }.
message-project-remove-chunk-failed = Could not remove chunk { $position }: { $message }
message-project-remove-chunk-not-found = Chunk { $position } no longer exists.
message-project-seal-chunk = Sealed chunk { $position }.
message-project-seal-chunk-failed = Could not seal chunk { $position }: { $message }
message-project-unsleep-chunk = Woke chunk { $position }.
message-project-fill-chunk = Filled chunk { $position } with classification { $classification }.
message-project-fill-chunk-failed = Could not fill chunk { $position }: { $message }
chunk-faces-section = Faces and permeability
fill-chunk-faces = Fill Chunk Faces
clear-chunk-faces = Clear Chunk Faces
chunk-faces-tooltip = Applies the ticked faces to every air voxel in the chunk.
fill-chunk-permeability = Fill Chunk Permeability
reset-chunk-permeability = Reset Chunk Permeability
message-project-fill-chunk-faces = Set blocked faces { $faces } on { $edited } voxel{ $edited ->
    [one] {""}
   *[other] s
    } in chunk { $position }.
message-project-fill-chunk-permeability = Set permeability { $value } on { $edited } voxel{ $edited ->
    [one] {""}
   *[other] s
    } in chunk { $position }.
message-project-chunk-faces-failed = Could not edit the faces of chunk { $position }: { $message }
