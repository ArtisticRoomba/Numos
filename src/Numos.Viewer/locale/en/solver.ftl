move-up = Move Up
move-down = Move Down
remove-stage = Remove Stage
host-stage-removal-unavailable = Added by the host, so it can't be removed here.
solver-kind-catalog = Catalog
solver-kind-host = Host
every-stage-in-pipeline = All built-in stages are in use.
add-stage-placeholder = Add stage...
transport = Gas transport:
layout-euler = Euler
layout-legacy = Legacy
layout-euler-tooltip = Compressible flow with a velocity in each voxel
layout-legacy-tooltip = Pressure relaxation, no velocity
solver-reset-tooltip = Enable every stage from the starting layout at its default interval. Stages added later are removed.
solver-reset-host-tooltip = Enable every stage at its current interval and position.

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

load-solvers-menu = Load Solvers...
load-solvers-title = Load Solvers
load-solvers-unavailable = This build is compiled ahead of time and can't load solver assemblies. Use a JIT build, such as dotnet run.
load-solvers-purpose = Load custom solvers to add their stages to your simulation.
load-solvers-code-title = Solver assemblies can run arbitrary code
load-solvers-code-warning = Numos runs the code as soon as the assembly loads. Only load assemblies if you know exactly what's in them and what it does.
load-solvers-path-label = Solver .dll or folder
load-solvers-browse-file = Browse File...
load-solvers-browse-folder = Browse Folder...
load-solvers-button = Load Solvers
load-solvers-filter-name = .NET assembly
load-solvers-picker-error = Could not open the solver assembly picker.
