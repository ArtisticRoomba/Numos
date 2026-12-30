timeline-window = Timeline
timeline-branches = Branches
timeline-operations = Operations ({ $count })
timeline-replay-details = Replay details
timeline-elapsed = Elapsed
timeline-selected-tick = Selected tick
timeline-visible-window = Window
timeline-keep-playhead-centered = Keep playhead centered
timeline-first-visible-tick = First visible tick
timeline-simulate-while-scrubbing = Simulate while scrubbing
timeline-show-branch-history = Show branch history
timeline-show-branch-history-tooltip = Operations and checkpoints show only on the selected branch.
timeline-fork-tick = Fork tick { $tick }
timeline-start = START
timeline-head = HEAD
timeline-selected = SELECTED
timeline-read-only = Read-only
timeline-live-recording = Live recording
timeline-head-tick = Head tick { $tick }
timeline-branch-from-tick = Branch from Tick
timeline-branch-from-tick-tooltip = Starts a new branch at the selected tick, before that tick's operations. This branch is kept.
timeline-continue-branch = Continue Branch
timeline-continue-branch-effect = Makes this branch editable without starting the simulation.
timeline-tick = Tick { $tick }
timeline-through-operation = After operation #{ $sequence }
timeline-start-button = Start
timeline-back-button = Back
timeline-step-milliseconds = ms per step
timeline-step-description = Rounded to whole ticks ({ $ticks } at this tick rate).
timeline-play-button = Play
timeline-forward-button = Forward
timeline-return-to-head-button = Return to Head
timeline-checkpoint = CHECKPOINT
timeline-re-simulated = RE-SIMULATED
timeline-verified = Verified
timeline-replay-matches-reference-hash = Replay matches the reference hash.
timeline-divergent = Divergent
timeline-replay-does-not-match-reference-hash = Replay does not match the reference hash.
timeline-unverified = Unverified
timeline-no-reference-hash-available = No reference hash is available.
timeline-done-in-tick = Operations at tick { $tick } ({ $count })
timeline-no-external-operations-recorded = No operations were recorded in this tick.
timeline-recorded-data = Recorded data
timeline-operation = Operation
timeline-operation-sequence = Operation #{ $sequence }
timeline-order = Order
timeline-inspect-after-operation = Inspect After Operation
timeline-recorded-mixture-empty = The recorded mixture is empty.
timeline-recorded-amount = Recorded amount { $amount } mol
timeline-create-chunk = Add chunk { $position }
timeline-remove-chunk = Remove chunk { $position }
timeline-classify-chunk = Fill chunk { $position } with { $classification }
timeline-set-solver-layout =
    SetSolverLayout ({ $count ->
        [one] { $count } stage
       *[other] { $count } stages
    })
timeline-initial-solver-stages = Initial solver stages
timeline-requested-solver-layout = Requested solver layout
timeline-error-create-branch = Could not create the replay branch
timeline-error-select-branch = Could not select the replay branch
timeline-error-continue-branch = Could not continue the replay branch
timeline-error-seek-tick = Could not seek the replay to tick { $tick }
timeline-error-seek-position = Could not seek the replay
timeline-error-return-to-head = Could not return the replay to its head
replay-stage-table-column-index = #
replay-stage-table-column-stage = Stage
replay-stage-table-column-kind = Kind
replay-stage-table-column-enabled = Enabled
replay-applied-configuration = Applied configuration
replay-configuration-column-setting = Setting
replay-configuration-column-value = Value
replay-configuration-column-unit = Unit
replay-gas-registry = Gas registry
replay-no-gases-registered = No gases.
replay-gas-column-id = ID
replay-gas-column-name = Name
replay-gas-column-heat-capacity = Cv (J/(mol·K))
replay-gas-column-liquid-id = Liquid ID
replay-no-gas-components = No gas components.
replay-solver-configurations = Solver configurations
replay-solver-configuration = Solver configuration
replay-timeline-axis-title = SIMULATION TIME / TICK
replay-legend-checkpoint = Checkpoint
replay-legend-operation = Operation
replay-legend-restorable = Restorable
replay-legend-selected = Selected tick
replay-legend-divergent = Divergent
replay-restorable-tick-range-tooltip = Restorable: ticks { $startTick } to { $endTick }
replay-single-operation-tooltip = { $code }
    Recorded at tick { $tick }
    Order 1
replay-multiple-operations-tooltip = { $count } operations in tick { $tick }
replay-checkpoint-tooltip = Checkpoint at tick { $tick }, after operation #{ $operationSequence }
    Reference hash { $digest }
replay-divergent-checkpoint-tooltip = The replayed state doesn't match this checkpoint's hash.
replay-session-branches-title = SESSION BRANCHES
replay-branch-history-tooltip = { $name }
    Fork tick { $forkTick }
    Head tick { $headTick }
replay-inspect-branch-tooltip = Click to inspect this tick

# Standalone gas mixture operations.

timeline-create-mixture = Create mixture { $number }: { $volume }, { $temperature }
timeline-release-mixture = Release mixture { $number }
timeline-set-mixture-volume = Set mixture { $number } volume to { $volume }
timeline-set-mixture = Set mixture { $number } to { $amount } at { $temperature }
timeline-write-mixture-field = Set mixture field { $field }
