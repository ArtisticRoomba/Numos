no-simulation-loaded = No simulation is loaded.

simulation-viewer-title = Numos Simulation Viewer

slice-viewport-title = 2D Slice
viewport-3d-title = { $name } 3D
viewport-3d-title-active = { $name } 3D (Active)
start-page-title = Start
pane-no-project = No project is open.
pane-no-simulation = No simulation is active.
toolbar-tick = TICK
toolbar-tick-in-flight = The replay timeline stays at tick { $tick } until this tick finishes.
toolbar-no-value = -
toolbar-messages-tooltip = Messages
toolbar-realtime = SPEED
toolbar-realtime-tooltip = Simulated seconds per real second.
toolbar-busy-advance = Stepping
toolbar-busy-seek = Seeking
toolbar-busy-load-replay = Loading replay
toolbar-busy-branch = Switching branch
toolbar-busy-other = Working
toolbar-next-stage = Next Stage
toolbar-next-stage-tooltip = From a stage pause, waits for a different stage if more than one is enabled.
toolbar-stage-steps = Stage Steps
toolbar-finish-pipeline = Finish Pipeline
toolbar-finish-pipeline-tooltip = At a tick boundary, advances through the next tick that runs a stage.
toolbar-full-round = Full Round
toolbar-full-round-tooltip = From a stage pause, stops after the next run of that same stage.
toolbar-paused-after-stage = Paused after { $stage }
toolbar-pipeline-start = Start of tick
toolbar-pipeline-end = End of tick
toolbar-pipeline-stage = { $stage } ({ $position } of { $count })
toolbar-stage-skipped = Skipped on tick { $tick }
toolbar-stage-completed = Completed on tick { $tick }
toolbar-stage-scheduled = Scheduled on tick { $tick }
toolbar-pipeline-empty = No stages are enabled.
pipeline-read-only-notice = Finish the pipeline to edit the simulation.
layout-reset-menu = Reset Layout...
layout-reset-title = Reset Layout?
layout-reset-confirmation = Closed panels will reopen.
layout-reset-confirm = Reset Layout

legend-pane-title = Legend

# Standalone gas mixtures.

tree-kind-mixtures = Mixtures
tree-kind-mixture = Mixture
tree-mixture = Mixture { $number }
tree-menu-add-mixture = Create Mixture...
tree-menu-ignite-mixture-tooltip = { $temperature } over { $volume }

mixtures-none = No mixtures.
mixtures-new = New mixture
mixtures-create = Create Mixture
mixtures-create-tooltip = Mixtures react independently of the grid.
mixtures-column-mixture = Mixture
mixtures-column-volume = Volume
mixture-volume-field = Volume (m³)
mixture-edit-group = Manual edits
mixture-set = Set
mixture-revert = Revert
mixture-amount-field = Amount (mol)
mixture-add-gas = Add Gas
mixture-add-gas-tooltip = The final temperature is a weighted average based on heat capacity.
mixture-set-amount = Set Amount
mixture-set-amount-tooltip = Zero removes this gas. The temperature stays the same.
mixture-fill-group = Fill from reaction
mixture-no-reactions = No reactions are configured.
mixture-reaction-field = Reaction
mixture-extent-field = Extent (mol)
mixture-extent-tooltip = Other gases and the mixture temperature stay the same.
mixture-target-amounts = Target amounts
mixture-fill = Set Reactants
mixture-ignite-group = Ignite
mixture-ignite = Ignite
mixture-reactions-disabled = The gas reaction stage is disabled.
mixture-reactions-missing = This pipeline has no gas reaction stage.
mixture-ignite-tooltip = Ignition source lasts until the next reaction pass.
mixture-release = Release Mixture

mixture-volume-invalid = Enter a volume above 0 m³.
mixture-temperature-invalid = Enter a temperature of 0 K or higher.
mixture-gas-invalid = Select a registered gas.
mixture-add-amount-invalid = Add Gas needs more than 0 mol.
mixture-set-amount-invalid = Enter 0 mol or more.
mixture-reaction-invalid = Select a configured reaction.
mixture-extent-invalid = Enter an extent of 0 mol or more.

message-mixture-created = Created mixture { $number }.
message-mixture-create-failed = Could not create the mixture: { $message }
message-mixture-volume-set = Set the volume to { $volume }.
message-mixture-temperature-set = Set the temperature to { $temperature }.
message-mixture-gas-added = Added { $amount } of { $gas } at { $temperature }.
message-mixture-gas-set = Set { $gas } to { $amount }.
message-mixture-cleared = Cleared the gas.
message-mixture-filled = Set reactants for { $extent } ({ $equation }).
message-mixture-ignited = Queued { $volume } at { $temperature } for the next reaction pass.
message-mixture-released = Released mixture { $number }.
message-mixture-edit-failed = Could not change mixture { $number }: { $message }

# Gas reactions.

tree-kind-reactions = Reactions
tree-kind-reaction = Reaction
tree-menu-add-reaction = Add Reaction...

reactions-none = No reactions.
reactions-new = New reaction
reactions-add = Add Reaction
reactions-add-tooltip = Adding a linear reaction shifts standard reaction IDs up by one.
reactions-reset-form = Reset Form
reactions-column-id = ID
reactions-column-kind = Kind
reactions-column-equation = Equation
reactions-column-energy = Energy (J/mol)
reactions-column-ignition = Ignition

reaction-kind-field = Kind
reaction-kind-standard = Standard
reaction-kind-linear = Linear
reaction-kind-tooltip = Standard reactions use the Arrhenius equation. Linear reactions use rates at two temperatures.
reaction-inputs = Inputs
reaction-outputs = Outputs
reaction-column-gas = Gas
reaction-column-coefficient = mol per mol
reaction-add-input = Add Input
reaction-add-output = Add Output
reaction-energy-field = Energy (J/mol)
reaction-energy-tooltip = Positive values heat the gas. Negative values cool it.
reaction-requires-ignition = Requires ignition
reaction-rate-group = Rate
reaction-arrhenius-field = Arrhenius factor
reaction-arrhenius-tooltip = A in k(T) = A·exp(-Ea/(R·T)), with units that depend on the sum of the exponents. Zero stops the reaction.
reaction-activation-field = Activation energy (J/mol)
reaction-exponents = Exponents
reaction-column-exponent = Exponent
reaction-add-exponent = Add Exponent
reaction-exponents-tooltip = Concentrations are in mol/m³. Gases without an exponent don't affect the rate.
reaction-low-temperature = Low temperature (K)
reaction-low-speed = Rate at low (mol/(m³·s))
reaction-low-strict = Stop below the low temperature
reaction-high-temperature = High temperature (K)
reaction-high-speed = Rate at high (mol/(m³·s))
reaction-high-strict = Stop above the high temperature
reaction-linear-tooltip = The rate extrapolates beyond both temperatures unless a stop is set.
reaction-speed-factors = Speed factors
reaction-add-speed-factor = Add Speed Factor
reaction-speed-factors-tooltip = Strict sets the factor to zero beyond that concentration limit.
reaction-column-concentration = Concentration (mol/m³)
reaction-column-factor = Factor
reaction-column-strict = Strict
reaction-row-low = Low
reaction-row-high = High
reaction-apply = Apply
reaction-apply-tooltip = Changing the reaction type can change its ID.
reaction-revert = Revert
reaction-unapplied = Unapplied changes
reaction-edit = Edit reaction
reaction-remove = Remove Reaction

reaction-inputs-required = A reaction needs at least one input gas.
reaction-gas-invalid = Select a registered gas in every row.
reaction-gas-duplicate = A gas can appear once in the inputs, once in the outputs, and once in the exponents.
reaction-amount-invalid = Enter a coefficient above 0.
reaction-value-invalid = Every number must be finite.
reaction-temperatures-equal = The low and high temperatures must differ.
reaction-factor-bounds-equal = Each speed factor needs different low and high concentrations.

message-reaction-added = Added reaction #{ $id }: { $equation }.
message-reaction-add-failed = Could not add the reaction: { $message }
message-reaction-applied = Updated reaction #{ $id }.
message-reaction-applied-moved = Updated reaction #{ $old }. Its new ID is #{ $id }.
message-reaction-removed = Removed reaction #{ $id }: { $equation }.
message-reaction-edit-failed = Could not change reaction #{ $id }: { $message }

reaction-test-in-mixture = Test in Mixture...
reaction-remove-title = Remove Reaction?
reaction-remove-body = Reaction #{ $id } ({ $equation }) will stop in every simulation and mixture. Later reaction IDs will shift down by one.
mixture-clear-title = Clear Gas?
mixture-clear-body = Mixture { $number } will lose all its gas. Its volume and temperature will stay the same.
mixture-release-title = Release Mixture?
mixture-release-body = Mixture { $number }, its gas and its connections will be removed from the project.
reaction-action-stale = The selection has changed. Cancel and select the item again.
