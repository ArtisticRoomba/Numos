# Fire solver example

`FireMod` is a custom solver written the way a mod outside Numos writes one. It uses only `Numos.API` and the
generator that ships in that package. It never touches `Numos.API.Dangerous` or internal members.

A voxel that stays above an ignition temperature for half a second burns. A burn consumes some of the oxidizer and
heats the gas that remains, up to a flame temperature. One chunk writer call commits the burn. The oxidizer leaves at
the voxel's temperature, the heat of combustion stays, and the writer sets the new temperature and pressure. The
solver also counts the burn per chunk, adds the voxel to a per-simulation log, and tells the host with an event. Each
burn can spread to a random neighbor, and the host can light any voxel with the `Ignite` command.

| File                               | What it shows                                                                                                 |
|------------------------------------|---------------------------------------------------------------------------------------------------------------|
| `FireMod/Fire.cs`                  | A `[ChunkComponent]` with a per-voxel and a per-chunk field                                                   |
| `FireMod/Oxidizer.cs`              | A `[GasComponent]` that marks the gas the solver burns, read through `context.Config.GetGasComponents`        |
| `FireMod/FireLog.cs`               | A `[SimulationComponent]` that only the solver writes                                                         |
| `FireMod/FireSolver.cs`            | `[AtmosSolver]`, settings, scratch, a `[SolverCommand]`, a chunk writer, `context.Random`, and `context.Emit` |
| `FireMod.Tests/FireSolverTests.cs` | `AtmosReplayCheck`, an event subscription, and a replay file loaded into an empty world                       |

`dotnet test examples/FireSolver/FireMod.Tests` runs the tests. [Using Numos](../../docs/using.md) explains each
feature.
