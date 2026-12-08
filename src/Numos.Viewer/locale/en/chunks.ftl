remove-chunk-tools = Remove Chunk?##tools
selected-chunk-no-longer-exists = The selected chunk no longer exists.
remove-chunk-confirmation = Remove chunk { $chunkPosition }, its gas, and any portal or dock links that touch it? The removal is recorded, so you can branch from an earlier tick in the Timeline to get the chunk back.
remove-chunk = Remove Chunk

new-chunk = New chunk
new-chunk-x = X##new-chunk
new-chunk-y = Y##new-chunk
new-chunk-z = Z##new-chunk
initial-room-id = Initial room ID##new-chunk
chunk-grid-position-tooltip = Chunk-grid position, not voxels. Neighbouring chunks differ by one on one axis.
new-chunk-classification-tooltip = Classification written to every voxel of the new chunk. 0 unassigned, -2 solid, -1 void, positive values are room IDs.
add-chunk = Add Chunk
move-camera = Move Camera
seal-with-walls = Seal With Walls
seal-with-walls-tooltip = Replace the chunk's simulated outer faces with solid voxels.
unsleep = Unsleep
unsleep-tooltip = Wake the chunk so it participates in subsequent simulation ticks.
remove-chunk-menu = Remove...
awake = Awake
sleeping = Sleeping
unknown = Unknown
select-chunk-to-act = Select a chunk to act on it.
move-camera-chunk-action = Move Camera##chunk-action
unsleep-chunk-action = Unsleep##chunk-action
seal-with-walls-chunk-action = Seal With Walls##chunk-action
remove-chunk-action = Remove Chunk...##chunk-action
remove-chunk-tooltip = Remove the chunk, its gas, and any portal or dock links that touch it.
classification-chunk-fill = Classification##chunk-fill
fill-selected-chunk = Fill Selected Chunk

message-project-add-chunk = Added chunk { $position }.
message-project-add-chunk-failed = Could not add chunk { $position }: { $message }
message-project-remove-chunk = Removed chunk { $position }.
message-project-remove-chunk-failed = Could not remove chunk { $position }: { $message }
message-project-remove-chunk-not-found = Chunk { $position } no longer exists.
message-project-seal-chunk = Replaced the outer faces of chunk { $position } with solid walls.
message-project-seal-chunk-failed = Could not seal chunk { $position }: { $message }
message-project-unsleep-chunk = Unslept chunk { $position }.
message-project-fill-chunk = Filled chunk { $position } with classification { $classification }.
message-project-fill-chunk-failed = Could not fill chunk { $position }: { $message }
chunk-faces-section = Faces and permeability
fill-chunk-faces = Fill Chunk Faces
clear-chunk-faces = Clear Chunk Faces
chunk-faces-tooltip = Fill Chunk Faces gives every air voxel in the chunk the ticked faces. Clear Chunk Faces unblocks them all. Solid and void voxels are skipped.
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
