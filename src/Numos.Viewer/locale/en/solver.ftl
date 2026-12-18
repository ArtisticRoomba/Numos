move-up = Move Up
move-down = Move Down
remove-stage = Remove Stage
solver-interval-tooltip = Ticks between runs of this stage.
host-stage-removal-unavailable = Added by the host, so it can't be removed here.
solver-kind-catalog = Catalog
solver-kind-host = Host
select-stage-description-settings = No stage selected.
every-stage-in-pipeline = All built-in stages are in use.
solver-edit-reactions = Edit Reactions
add-stage-placeholder = Add stage...
add-stage-help = Adds the stage, enabled, in its usual spot.
transport = Gas transport:
layout-euler = Euler
layout-legacy = Legacy
layout-euler-tooltip = Compressible flow with a velocity in each voxel
layout-legacy-tooltip = Pressure relaxation, no velocity
solver-reset-tooltip = Restore the stage list the project started with and enable every stage. Custom stages are kept.

catalog-solvers = More solvers:
catalog-solvers-empty = No other solvers are loaded.
catalog-solvers-all-added = All loaded solvers are in use.
catalog-solver-before = Runs before { $stage }.
catalog-solver-after = Runs after { $stage }.
catalog-solver-last = Runs last.
catalog-solver-runs-per-second =
    { $rate ->
        [one] { $rate } run per second.
       *[other] { $rate } runs per second.
    }
catalog-solver-interval =
    { $interval ->
        [one] Runs every { $interval } tick.
       *[other] Runs every { $interval } ticks.
    }
catalog-solver-every-tick = Runs every tick.

solver-state = Solver state
solver-state-loading = Loading...
solver-state-none = This stage has no state.
solver-state-set-feedback = Set { $member } of { $stage } to { $value }.

load-solvers-menu = Load Solvers...
load-solvers-title = Load Solvers
load-solvers-unavailable = This build is compiled ahead of time and can't load solver assemblies. Use a JIT build, such as dotnet run.
load-solvers-description = Pick a .dll with Numos solvers, or a folder of them. Loading runs the assembly's code, and it stays loaded until you quit. Only load assemblies you trust.
load-solvers-browse-file = Browse File...
load-solvers-browse-folder = Browse Folder...
load-solvers-button = Load
load-solvers-filter-name = .NET assembly
load-solvers-loaded = Loaded.
load-solvers-failed = Some assemblies failed to load.
