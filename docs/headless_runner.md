# Headless runner

`Numos.Headless` is the viewer without a window. The viewer and the runner both drive one `WorkbenchSession` from
`Numos.Workbench`. The session owns the project, the timeline, and the replay files. A script can do anything a person
does in the viewer, and it can also read data out of the simulation.

The runner speaks newline-delimited JSON (NDJSON). Each nonblank input line is one request. Each request produces one
compact JSON response on standard output. The runner writes the session log to standard error and also serves it
through the `getLog` operation, so you can parse or diff stdout directly.

This is protocol version 3.

## Running the runner

Pick one of three input modes:

```bash
# Interactive: read requests from stdin until `exit` or end of file.
dotnet run --project src/Numos.Headless

# Run a script.
dotnet run --project src/Numos.Headless -- --script examples/headless/two-voxel-flow.jsonl

# A script path can also be the only positional argument.
dotnet run --project src/Numos.Headless -- examples/headless/two-voxel-flow.jsonl

# Serve the protocol on a Unix socket until a client sends `exit`.
dotnet run --project src/Numos.Headless -- --socket /tmp/numos.sock
```

Use a script for a run that you repeat or diff. Use the socket when a person or an agent works step by step. The
project then stays open between commands. See "Socket server".

Add `--quiet` to drop info-level lines from the log. Use `--help` for the summary. When you automate a run, capture
stdout and stderr separately:

```bash
dotnet run --project src/Numos.Headless -- --quiet --script study.jsonl > study.output.jsonl 2> study.log
```

A script holds JSON objects only. It has no comments and no multi-line requests.

## The log stream on stderr

The runner writes one line for each log entry:

```text
2026-10-23T14:03:11.123 INFO  tick=100 branch=main Simulation: Tick 100 (100/400), 0.15 s elapsed.
```

The fields are the local timestamp, level, world tick (`-` outside a project), branch when applicable, source, and
message. The levels are `DEBUG`, `INFO`, `WARN`, `ERROR`, and `FATAL`. The log reports project, simulation, replay, and
topology changes, failures, and tick progress. A region edit writes one summary line, not one line per voxel.

`--quiet` drops `DEBUG` and `INFO`. Warnings and errors always appear. Stdout never carries log text.

The `getLog` operation returns the same entries as data. It works in every mode. See "Session and project".

## Socket server

With `--socket <path>`, the runner listens on a Unix domain socket. It works on Linux and on Windows 10 and later. The
protocol is the same as in stdin mode: one request line in, one response line out.

- The runner removes a stale socket file at startup and deletes its own file when it stops.
- The server serves one client at a time. Other clients wait in the listen backlog until the current client
  disconnects.
- The session lives as long as the server. A client can create a project, disconnect, and let a later client tick it.
- Line numbers in error responses count per connection.
- A disconnect does not stop the server. The `exit` operation responds, shuts the server down, and deletes the socket
  file. Ctrl+C and SIGTERM also stop the server and delete the file.
- The log still goes to stderr. A client reads it with `getLog`.

The socket accepts anyone who can open the file, and the protocol can read and write any path the runner can. Keep the
socket in a directory that only you can use.

### Python client

[`examples/headless/numos_client.py`](../examples/headless/numos_client.py) needs Python 3.10 and nothing else.
`NumosClient.call(op, **fields)` adds `protocolVersion` and an incrementing `id`, and it returns the response. It raises
`NumosError` with `code` and `message` when `ok` is `false`. The client retries the connection for 30 seconds, so you
can start it right after the server.

```python
from numos_client import NumosClient

with NumosClient("/tmp/numos.sock") as client:
    client.call("createProject", chunkDimensions={"x": 2, "y": 1, "z": 1})
    client.call("tick", count=100)
    print(client.call("getLog", minLevel="warn")["result"]["log"]["entries"])
```

`client.solver_state(solver)` returns a dict from member name to value, and
`client.set_solver_state(solver, member, value)` writes one member (see "Catalog solvers and solver state").

The command line runs one operation or streams a script over the socket:

```bash
python3 examples/headless/numos_client.py --socket /tmp/numos.sock tick '{"count": 10}'
python3 examples/headless/numos_client.py --socket /tmp/numos.sock --script examples/headless/two-voxel-flow.jsonl
```

The command line prints each response. Its exit code is 1 when any response has `ok` set to `false`.

## Protocol envelope

Every request needs a version, an id, and an operation:

```json
{"protocolVersion":3,"id":"create","op":"createProject","chunkDimensions":{"x":2,"y":1,"z":1}}
```

- `protocolVersion` must be `3`.
- `id` is a nonblank string. The runner copies it to the response.
- `op` selects an operation from the tables below.
- `simulation` is a name or a numeric id. It is optional on the chunk and voxel operations, `editRegion`,
  `sampleVoxels`, `exportField`, `renderSlice`, `observe`, `tick`, and the simulation component operations. Without
  it, these operations use the active simulation. `tick` uses it only for `probes`. `removeSimulation` and
  `selectSimulation` require it. Other operations reject it.

Every response has `protocolVersion`, `ok`, and the request `id` and `op`. When a project is open, `state` describes it:

| Member                       | Meaning                                                               |
|------------------------------|-----------------------------------------------------------------------|
| `project`                    | The project name.                                                     |
| `simulation`, `simulationId` | The active simulation.                                                |
| `simulationCount`            | Simulations in the world.                                             |
| `tick`                       | The world tick.                                                       |
| `tickRate`                   | Ticks per second of atmospheric time.                                 |
| `simulatedTime`              | Atmospheric time in seconds, the tick count divided by the tick rate. |
| `chunkCount`                 | Chunks in the active simulation.                                      |
| `gasCount`                   | Gases in the registry.                                                |
| `inspecting`                 | `true` while the timeline shows history.                              |

A successful operation can add `result` or `observation`. A failed one sets `ok` to `false` and adds `error` with
`code`, `message`, `line`, and sometimes `exceptionType`. The runner continues with the next line. It rejects unknown
JSON properties, so a misspelled setting fails loudly. It also rejects a property that the operation does not take,
such as `count` on `addChunk`, with `invalidRequest`. A `null` value does not exempt the property.

JSON has no NaN. The runner writes `NaN`, `Infinity`, and `-Infinity` as strings, and it accepts the same strings in
floating-point request fields.

### Exit codes

- `0`: every request succeeded.
- `1`: at least one request failed. The runner still processed the later lines.
- `2`: the arguments were invalid or the script could not be opened.

An unreadable script also produces one error response with code `scriptUnavailable`.

### Error codes

| Code                   | Meaning                                                                                                                                                                                                                                                                                                              |
|------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `invalidJson`          | The line is not valid JSON.                                                                                                                                                                                                                                                                                          |
| `invalidRequest`       | The JSON does not match the schema, or it holds a property the operation does not take.                                                                                                                                                                                                                              |
| `unsupportedProtocol`  | `protocolVersion` is not `3`.                                                                                                                                                                                                                                                                                        |
| `missingProperty`      | A required property is missing.                                                                                                                                                                                                                                                                                      |
| `unknownOperation`     | `op` is not an operation name.                                                                                                                                                                                                                                                                                       |
| `simulationNotCreated` | The operation needs a project or an active simulation.                                                                                                                                                                                                                                                               |
| `simulationNotFound`   | The `simulation` name or id matches nothing.                                                                                                                                                                                                                                                                         |
| `invalidGas`           | A gas definition is invalid.                                                                                                                                                                                                                                                                                         |
| `unknownLayout`        | No solver layout in the layout catalog has the `layout` name.                                                                                                                                                                                                                                                        |
| `configNotFound`       | No solver configuration type is registered under the key.                                                                                                                                                                                                                                                            |
| `gasNotFound`          | A gas id is not in the registry.                                                                                                                                                                                                                                                                                     |
| `fieldNotFound`        | A field name is unknown, or `setChunkField` names no registered chunk field with a number or boolean element type.                                                                                                                                                                                                   |
| `invalidRegion`        | A region has `max` below `min`.                                                                                                                                                                                                                                                                                      |
| `invalidTickCount`     | `tick` has both or neither of `count` and `seconds`, or the tick count of `tick` or `verifyDeterminism` is outside 1 to 1000000.                                                                                                                                                                                     |
| `solverNotFound`       | No solver stage has that name, or, for the state commands, no stage with that name holds a class solver. For `addSolver` and `removeSolver`, the solver catalog has no solver with that name.                                                                                                                        |
| `memberNotFound`       | The class solver, simulation component, configuration, or gas component has no state member with that name.                                                                                                                                                                                                          |
| `memberReadOnly`       | Tools cannot write that state member.                                                                                                                                                                                                                                                                                |
| `invalidValue`         | A state member value does not parse for the member's type or is outside its range. A `setChunkField` value does not fit the field's element type. A `blockedFaces` mask or `permeability` is invalid. `displacement` is not `delete` or `displace`, or it is `displace` on an `editRegion` without `classification`. |
| `invalidProperty`      | `getLog` has `maxEntries` outside 1 to 5000, or `minLevel` is not one of the five levels.                                                                                                                                                                                                                            |
| `voxelNotAir`          | `setVoxelBlockedFaces` or `setVoxelPermeability` names a solid or void voxel.                                                                                                                                                                                                                                        |
| `componentNotFound`    | No simulation component or gas component type has that key. `updateGas` also returns it for a removed component that the gas does not hold.                                                                                                                                                                          |
| `branchNotFound`       | No branch has that id.                                                                                                                                                                                                                                                                                               |
| `ioError`              | A file operation failed, such as saving over an existing replay.                                                                                                                                                                                                                                                     |
| `operationRejected`    | Numos rejected the operation or its arguments.                                                                                                                                                                                                                                                                       |
| `internalError`        | The operation failed unexpectedly. The exception is on stderr.                                                                                                                                                                                                                                                       |
| `scriptUnavailable`    | The script path could not be opened.                                                                                                                                                                                                                                                                                 |
| `mixtureNotFound` | No live mixture has the given `mixture` handle, such as a released one. |
| `reactionNotFound` | `reactionId` is not a position in the reaction list. |

## Coordinates and units

A coordinate is an object with `x`, `y`, and `z`. Three kinds of coordinate appear in requests:

- A chunk `position` counts chunks in the grid.
- A `voxel` is local to its chunk.
- Region, sample, and probe points are global voxels. A global voxel is `chunkPosition * chunkDimensions + local`.
  Global coordinates make a duct of many chunks a few lines of script.

Classifications are `-2` for solid, `-1` for void, `0` for unassigned, and positive room ids for air. Temperatures are
in kelvins, pressures in pascals, volumes in cubic metres, and gas amounts in moles. Momentum is in kilogram metres per
second and velocity is in metres per second.

## Operations

### Session and project

| Operation       | Request data                                                                                                                              | Effect                                                                                                                                  |
|-----------------|-------------------------------------------------------------------------------------------------------------------------------------------|-----------------------------------------------------------------------------------------------------------------------------------------|
| `hello`         | None                                                                                                                                      | Returns the protocol number, the host name and version (with the commit), and the CoreSim version.                                      |
| `getLog`        | optional `afterSequence`, `maxEntries`, `minLevel`                                                                                        | Returns session log entries.                                                                                                            |
| `createProject` | `name`, `chunkDimensions`, `includeDefaultGases` (default `false`), `config`, `solverConfig`, `gases`, `gasCatalogPath`, `layout`, `tickRate` (default 960) | Replaces the open project with an empty one at tick zero. |
| `importGasCatalog` | `path` | Replaces the gases and reactions in the open project. The runner returns the absolute file path in `result.path`. |
| `exportGasCatalog` | `path`, optional `overwrite` (default `false`) | Writes the gases and reactions to a YAML file. The runner returns the absolute file path in `result.path`. |
| `listLayouts`   | None                                                                                                                                      | Returns `layouts`, the names in the layout catalog in ordinal order, and `defaultLayout`, the name a new project gets without `layout`. |
| `closeProject`  | None                                                                                                                                      | Closes the project.                                                                                                                     |
| `exit`          | None                                                                                                                                      | Closes the project, responds, and stops reading input. In socket mode it stops the server.                                              |

`createProject` builds the new project first. The old project stays open if a value fails its checks or Numos cannot
build the new world.

To load a [gas catalog](gas_catalog.md) at project creation, set `gasCatalogPath`. Omit `gases`. Leave
`includeDefaultGases` false. The runner loads the catalog before it applies `config` and `solverConfig`.

Run `importGasCatalog` at the live head of the timeline. If a chunk or mixture uses a gas, the new registry must
keep its name at its current ID. A successful change records one configuration operation.

`exportGasCatalog` exports the definitions at the current timeline position. Set `overwrite` to `true` to replace
an existing file.

`layout` names the `AtmosSolverLayoutCatalog` layout that fills the stage list. The match is ordinal. Without it the
project gets the catalog default, `"euler"` unless the host set a different one. A name that the catalog does not hold
fails with `unknownLayout`. `listLayouts` gives the names.

`Numos.Solvers` registers two layouts. `"euler"` is compressible Euler flow (`NumosLayouts.Euler`). `"legacy"` is the
pressure-relaxation stages `advection` and `boundary-flow` (`NumosLayouts.Legacy`). A solver package that the host
loads can register more. The world records the stage list, so a script that pins legacy numbers must say `"legacy"`
and not rely on the default.

`tickRate` is the number of ticks per second of atmospheric time. The default is 960. It must be a multiple of 20 from
20 to 100000, so stage rates of 10 and 20 runs per second get whole tick intervals. Any other value fails with
`invalidRequest`.

`getLog` returns entries in sequence order. `afterSequence` (default `0`) skips entries up to that sequence number.
`maxEntries` (default 200, maximum 5000) caps the reply, and `more` is `true` when entries remain. `minLevel` is
`debug`, `info`, `warn`, `error`, or `fatal`.

Each entry has `sequence`, `timestamp`, `level`, `source`, and `message`, with `tick` and `branch` when applicable.
`latestSequence` is the newest sequence in the log. To follow the log, pass the last `sequence` you saw as
`afterSequence`. The session keeps the newest 5000 entries.

### Simulations

| Operation          | Request data                                                    | Effect                                                                  |
|--------------------|-----------------------------------------------------------------|-------------------------------------------------------------------------|
| `addSimulation`    | `chunkDimensions`, optional `name`, `activate` (default `true`) | Adds a simulation to the world.                                         |
| `removeSimulation` | `simulation`                                                    | Removes a simulation with its chunks and links.                         |
| `selectSimulation` | `simulation`                                                    | Makes it the active simulation.                                         |
| `listSimulations`  | None                                                            | Lists id, name, chunk dimensions, chunk count, and which one is active. |

### Chunks and voxels

| Operation                 | Request data                                                                 | Effect                                                                                 |
|---------------------------|------------------------------------------------------------------------------|----------------------------------------------------------------------------------------|
| `addChunk`                | `position`, optional `classification` (default `0`)                          | Creates a chunk filled with the classification.                                        |
| `removeChunk`             | `position`                                                                   | Removes a chunk. `result.changed` tells whether it existed.                            |
| `sealChunk`               | `position`, optional `displacement`                                          | Makes the outer faces solid.                                                           |
| `wakeChunk`, `sleepChunk` | `position`                                                                   | Wakes a chunk or puts it to sleep.                                                     |
| `fillChunk`               | `position`, `classification`, optional `displacement`                        | Sets every voxel of a chunk.                                                           |
| `setVoxelClassification`  | `position`, local `voxel`, `classification`, optional `displacement`         | Sets one voxel.                                                                        |
| `setVoxelBlockedFaces`    | `position`, local `voxel`, `blockedFaces`                                    | Sets the faces an air voxel blocks.                                                    |
| `setVoxelPermeability`    | `position`, local `voxel`, `permeability`                                    | Sets the permeability of an air voxel.                                                 |
| `changeGasVolume`         | `position`, local `voxel`, `gasVolumeChangeM3`, `mode`                       | Changes the gas volume of an air voxel by a signed amount.                             |
| `setGasVolume`            | `position`, local `voxel`, `gasVolumeM3`, `mode`                             | Sets the gas volume of an air voxel.                                                   |
| `resetGasVolume`          | `position`, local `voxel`, `mode`                                            | Clears the host occupied volume of an air voxel. The volume that stages occupy stays.  |
| `moveOccupiedVolume`      | `from` and `to`, each with `position` and local `voxel`, and `volumeM3`      | Moves occupied volume from one air voxel to another, with the gas that no longer fits. |
| `setVoxelTemperature`     | `position`, local `voxel`, `temperatureK`                                    | Sets the stored temperature.                                                           |
| `setChunkField`           | `position`, `key`, local `voxel` or element `index`, `value`                 | Writes one element or a run of elements of a registered rollback chunk field.          |
| `injectGas`               | `position`, local `voxel`, `gasId`, `moles`, `temperatureK`, optional `vent` | Adds gas to an air voxel.                                                              |
| `clearVoxelGas`           | `position`, local `voxel`                                                    | Removes the gas from one voxel.                                                        |
| `igniteVoxel` | `position`, local `voxel`, `temperatureK`, `volumeM3` | Adds an ignition source that lasts until the next `gas-reactions` pass. |

All of these take the optional `simulation`.

`displacement` says what happens to the gas of an air voxel that turns solid. `"delete"`, the default, removes it.
`"displace"` pushes it into the air voxels next to the edit, across chunk edges too, in proportion to the open face
they share. The share of a void neighbor is lost, and gas with no open face to leave through is deleted. Use
`"displace"` for a door or wall that closes during play, so closing it does not destroy the gas. A voxel that turns void
always loses its gas.

```json
{"protocolVersion":3,"id":"close","op":"setVoxelClassification","position":{"x":0,"y":0,"z":0},"voxel":{"x":2,"y":1,"z":0},"classification":-2,"displacement":"displace"}
```

`blockedFaces` is either an integer mask or an array of face names. The names are `NegX`, `PosX`, `NegY`, `PosY`,
`NegZ` and `PosZ`, with the bits 1, 2, 4, 8, 16 and 32. Thus `["NegX","PosX"]` and `3` block the two X faces, and `63`
blocks all six. The face between two voxels is blocked when either voxel blocks its side of it. A blocked face stops gas
and conducted heat like a solid wall. `permeability` is a number above 0 and at most 1 that slows gas through every face
of the voxel. The face between two voxels lets through a fraction `2ab / (a + b)` of an open face, where `a` and `b` are
their permeabilities. Portals and docks ignore the mask. The physical model is in
[using.md](using.md#block-faces-and-slow-gas-with-permeability).

Only air voxels hold face data. The two operations fail with `voxelNotAir` on a solid or void voxel. They fail with
`invalidValue` on a mask outside 0 to 63, an unknown face name, or a permeability outside (0, 1]. Making a voxel solid
or void resets its mask and permeability, so send them again when it turns back into air.

```json
{"protocolVersion":3,"id":"wall","op":"setVoxelBlockedFaces","position":{"x":0,"y":0,"z":0},"voxel":{"x":3,"y":0,"z":0},"blockedFaces":["PosX"]}
```

The three gas volume operations move the part of an air voxel that the host occupies, so the gas fills less or more
of it. `mode` is required and says what a shrink does with the gas: `"compress"` keeps it and heats it, `"displace"`
pushes what no longer fits into the voxels around it, and `"delete"` removes it. A growth under `"displace"` pulls
gas back from the voxels around it. A volume never drops below
`MinimumGasVolumeFraction` of `VoxelVolume`. `result.gasVolumeM3` is the gas volume after the call, and
`changeGasVolume` also returns `result.gasVolumeChangeM3`, the change it applied after that floor. The operations fail
with `voxelNotAir` on a solid or void voxel, `missingProperty` without `mode`, and `invalidValue` on another `mode`.
Making a voxel solid or void sets its occupied volume back to 0. The model is in
[using.md](using.md#take-room-from-the-gas-with-occupied-volume).

```json
{"protocolVersion":3,"id":"piston","op":"setGasVolume","position":{"x":0,"y":0,"z":0},"voxel":{"x":0,"y":0,"z":0},"gasVolumeM3":0.5,"mode":"compress"}
```

`moveOccupiedVolume` moves an object that displaces gas from the voxel `from` into the voxel `to`. The gas that no
longer fits in `to` goes into `from`, which gains the same room. `from` and `to` are in the request's simulation and
should be adjacent. `volumeM3` must be 0 or more. The call moves no more than the host occupies in `from`, and no more
than `to` can give before the floor. `result.volumeM3` is the volume that it moved. The operation takes no `mode` and
fails with `voxelNotAir` when either voxel is solid or void.

```json
{"protocolVersion":3,"id":"move","op":"moveOccupiedVolume","from":{"position":{"x":0,"y":0,"z":0},"voxel":{"x":3,"y":0,"z":0}},"to":{"position":{"x":0,"y":0,"z":0},"voxel":{"x":4,"y":0,"z":0}},"volumeM3":0.6}
```

`setChunkField` finds the field by its key. The element type must be a number type or `bool`. `voxel` gives the first
element as local voxel coordinates, and `index` gives it as an element index. `value` is one JSON value, or an array
that fills consecutive elements. The write is recorded and advances the chunk's revision. The runner then wakes the
chunk, so a sleeping chunk runs again.

Momentum is the `numos/euler-flow/momentum` chunk component, one field per axis: `numos/euler-flow/momentum/X`, `/Y`,
and `/Z`. Each holds the total momentum of the voxel's gas in kg·m/s, not a velocity. The reported velocity is that
momentum divided by the gas mass in the voxel (moles times `molarMassKgPerMol`, or the configured `ReferenceMolarMass`
for gases without one). Inject the gas first. Then multiply the velocity you want by that mass. `euler-flow` treats
momentum on a solid, void, or empty voxel as zero. It also treats a non-finite value as zero.

```json
{"protocolVersion":3,"id":"push","op":"setChunkField","position":{"x":0,"y":0,"z":0},"key":"numos/euler-flow/momentum/X","voxel":{"x":0,"y":0,"z":0},"value":0.06}
```

`injectGas` adds the gas with its internal energy by default. Set `vent` to `true` to add it as a vent does, with its
enthalpy. An empty voxel then settles at gamma times `temperatureK`. Use `vent` for pressurized sources, because a
source voxel fed by the default form settles at `temperatureK` divided by gamma.

### Regions and sampling

| Operation      | Request data                             | Effect                             |
|----------------|------------------------------------------|------------------------------------|
| `editRegion`   | `min`, `max`, and the edit members below | Edits every voxel in a global box. |
| `sampleVoxels` | `points` (global voxels), `fields`       | Returns field values inline.       |

`editRegion` is the tool for building a geometry or a flow state. The box is inclusive and global. The edit runs in this
order:

1. `createChunks`: when `true`, create each missing chunk inside the box with classification `0`.
2. `classification`: set it on every voxel. With `displacement` set to `"displace"`, Numos pools the gas of the air
   voxels that turn solid. It pushes that gas into the voxels just outside the box after steps 3 to 7, so the gas
   steps below do not see it. `"displace"` without `classification` fails with `invalidValue`.
3. `blockedFaces`: set the mask on every air voxel, in the form `setVoxelBlockedFaces` takes.
4. `permeability`: set it on every air voxel.
5. `clearGas`: when `true`, remove the gas from every voxel.
6. `temperatureK`: set the stored temperature.
7. `gas`: add an array of `{gasId, moles}` or `{gasId, partialPressurePa}` to every voxel.
8. `velocity`: set the bulk velocity `{x, y, z}` in m/s of the gas in every air voxel.

`gasTemperatureK` sets the temperature of the added gas. It defaults to `temperatureK`, then to the configured fallback
temperature. Give each gas exactly one of `moles` and `partialPressurePa`.

`velocity` starts a flow state, such as the gas behind a shock. The runner stores momentum equal to the gas mass in each
voxel times the velocity. It applies the velocity last, so the mass includes the gas you just added. Solid, void, and
empty voxels ignore it, and `result.region.velocityVoxels` counts the voxels that took it. A later `injectGas` or `gas`
edit lowers the velocity of a voxel, because the new gas starts at rest. The runner rejects a missing component with
`missingProperty` and a non-finite one with `invalidRequest`.

A partial pressure converts to moles with the ideal-gas law, `n = pV / (RT)`. `V` is the gas volume of each voxel and
`T` is the gas temperature. A gas added at the same temperature as the voxel keeps that temperature. Use `clearGas` when
you
want the pressure you asked for and not the sum with the gas already there.

The result reports `voxelsEdited`, `voxelsSkipped` (inside the box but outside every chunk), `chunksTouched`,
`chunksCreated`, and `molesPerVoxel` for each gas. For a partial pressure, `molesPerVoxel` is the amount for a voxel
with the full `VoxelVolume`. A solid voxel counts as edited but ignores gas.
`solidOrVoidVoxelsSkipped` counts the solid and void voxels that `blockedFaces` and `permeability` left alone, after
the classification step. An invalid mask or permeability fails with `invalidValue` before anything changes.

`sampleVoxels` reads detached snapshots and never changes the simulation. `result.samples.values[i][j]` is field `j` at
point `i`. A point outside every chunk is NaN. A solid voxel is NaN for every field except `classification` and
`gasVolume`.

The built-in fields are:

| Field                                 | Unit  | Meaning                                                                                                                              |
|---------------------------------------|-------|--------------------------------------------------------------------------------------------------------------------------------------|
| `temperature`                         | K     | Stored voxel temperature.                                                                                                            |
| `pressure`                            | Pa    | Total pressure.                                                                                                                      |
| `totalMoles`                          | mol   | Sum of all gases.                                                                                                                    |
| `moles:<gasId>`                       | mol   | One gas, such as `moles:0`.                                                                                                          |
| `classification`                      |       | The voxel classification.                                                                                                            |
| `blockedFaces`                        |       | The voxel's own face mask as an integer, from 0 to 63.                                                                               |
| `permeability`                        |       | The voxel's permeability, in (0, 1].                                                                                                 |
| `gasVolume`                           | m3    | The volume that the voxel's gas fills: `VoxelVolume` less the occupied volume. 0 in a solid voxel and `VoxelVolume` in a void voxel. |
| `density`                             | kg/m3 | Mass density, the sum of moles times molar mass over the gas volume.                                                                 |
| `velocityX`, `velocityY`, `velocityZ` | m/s   | One component of the bulk velocity.                                                                                                  |
| `speed`                               | m/s   | The magnitude of the bulk velocity.                                                                                                  |
| `densityGradient`                     | kg/m4 | The magnitude of the density gradient.                                                                                               |
| `schlieren`                           |       | Numerical schlieren brightness, from 0 (dark) to 1 (no gradient).                                                                    |
| `schlieren:<k>`                       |       | The same, with steepness `k` instead of 15.                                                                                          |

A solver package can register more fields through `WorkbenchSession.Fields`.

`density` uses `molarMassKgPerMol` of each gas, or `ReferenceMolarMass` when a gas has none. It is NaN in solid and
void voxels. The velocity fields are zero in a voxel with no gas.

`densityGradient` and `schlieren` need the neighbors of a voxel, so the runner computes them over a whole region.
The runner reads the density over the region plus a one-voxel halo, and the halo can lie in a neighboring chunk. A
voxel on a chunk border therefore gets the same gradient as one inside a chunk. Each axis uses a central difference when
both neighbors have air. It uses a one-sided difference when a neighbor is solid, void, or missing. It uses zero when
neither has air. The voxel edge is the cube root of `VoxelVolume`.

`schlieren` is `exp(-k * g / g_ref)`, where `g` is `densityGradient` and `k` is 15 by default. Values of `k` from 10 to
20 draw shocks as thin dark lines. The reference `g_ref` is the largest gradient inside the exported region or slice.
Two exports of one simulation can therefore differ in brightness, and so can two frames of a time series. Pass
`schlierenReference` (a positive number in kg/m4) to `exportField`, `sampleVoxels`, or `renderSlice` to fix `g_ref`.
Use the same value for every frame of a series. A single voxel has no region, so `sampleVoxels` and probes reject
`schlieren` without a `schlierenReference`. They compute `densityGradient` from the 27 voxels around each point.

### Data extraction

Three operations move data out of the simulation. They read detached snapshots, so they never change the state or the
state hash. Output files go to the path you give. The runner creates missing directories and replaces existing files.
A relative path starts at the working directory, and the response reports the full path.

| Operation            | Request data                                                                                                          | Effect                                           |
|----------------------|-----------------------------------------------------------------------------------------------------------------------|--------------------------------------------------|
| `exportField`        | `fields`, `region` or `slice`, optional `format` (`npy` or `json`), `path` (for `npy`), optional `schlierenReference` | Writes fields over a box or a slice.             |
| `renderSlice`        | `axis`, `index`, `path`, optional `visualization`, `scale`, `range`, `levels`, `schlierenReference`                   | Writes a PNG of a slice.                         |
| `tick` with `probes` | `probes` object, see below                                                                                            | Writes a time series of fields at chosen voxels. |

`exportField` takes either a `region` (`{min, max}`, inclusive, global) or a `slice` (`{axis, index}`). The `axis` is
`x`, `y`, or `z` and `index` is a global voxel index. A slice covers the bounding box of all chunks, so a chunk-sized
hole in the middle reads as NaN.

- A region has shape `(z, y, x)`, in C order, so `x` changes fastest. A region only one voxel thick in `z` is still a
  three-dimensional array of shape `(1, y, x)`.
- A slice has shape `(v, u)`. For a `z` slice, `u` is `x` and `v` is `y`. For a `y` slice, `u` is `x` and `v` is `z`.
  For an `x` slice, `u` is `z` and `v` is `y`. These are the axes of the viewer's slice view, so a file and a viewer
  slice of the same plane agree. The rows run from the bottom of the picture.
- With `npy`, the runner writes one file per field. `path` must contain `{field}` when `fields` has more than one
  entry. The runner puts the field name there and turns `:` into `_`, so `moles:0` becomes `moles_0`.
- With `json`, the response carries each field's `values` inline in the same order. The runner allows up to 65536 values
  per field. Use `npy` for more.

The files use NumPy format version 1.0, little-endian `float32`. Load one with `numpy.load(path)`. Each entry in
`result.export.files` has the `path`, the `shape`, the `unit`, and the `min` and `max` of the finite values.

```json
{"protocolVersion":3,"id":"p","op":"exportField","fields":["pressure","temperature"],"region":{"min":{"x":0,"y":0,"z":0},"max":{"x":2399,"y":149,"z":0}},"path":"out/duct-{field}.npy"}
```

`tick` accepts a `probes` object. The object takes an optional `schlierenReference` for `schlieren` columns:

```json
{"protocolVersion":3,"id":"run","op":"tick","count":2000,"probes":{"points":[{"name":"wall1","voxel":{"x":100,"y":1,"z":0}}],"fields":["pressure"],"path":"out/probes.csv","every":10}}
```

The file is a CSV with the columns `tick`, `timeSeconds`, and then `name.field` for each probe and field, in the order
given. `timeSeconds` is the world's simulated time. The runner writes a row for the state before the first
tick and then a row every `every` ticks (default 1). It also writes a row for the last tick when that tick is not a
multiple of `every`. Sampling copies only the fields it needs from the chunks that hold probes. Probe names cannot
contain commas or quotes. A voxel outside every chunk reads as NaN.

`renderSlice` colors every voxel of a slice with a SimDrawer visualization, so the picture matches the viewer. The
`visualization` is a visualization id such as `pressure` (the default), `temperature`, `voxel-classification`,
`permeability`, or `gas-volume`. `temperature` uses a blackbody ramp from black through dark red, orange and yellow to
white. `permeability` colors air voxels from dark gray to pale blue-gray on a fixed 0 to 1 range. `gas-volume` colors
the volume that the gas of each air voxel fills, in m³. `scale` is the pixel size of one voxel. `levels` is the number
of color steps (default 256).

`renderSlice` draws a voxel whose value is NaN or infinite in the error color, #F28B82. With a fixed `range`, a value
outside it gets the color of the nearer end. A visualization leaves out the voxels of a chunk that has no data for a
field it needs, such as velocity.

The flow visualizations are `density`, `velocity-x`, `velocity-y`, `velocity-z`, and `schlieren`. `density` uses a
sequential color ramp. The velocity components use a brown, white, and teal ramp, and the automatic range is symmetric
around 0. For these maps, the builder adds one to an even `levels`, so 0 gets white on a symmetric range.

`schlieren` is grayscale, with white for no gradient and black for the steepest gradient. Its range maximum is `g_ref`,
and its automatic range is 0 to the largest gradient in the slice. If the slice has no positive finite gradient, the
maximum is the largest finite gradient in the full chunks that intersect the slice. If those chunks have no positive
finite gradient, the maximum is 1. To use the same color scale across frames, set `range.max` or `schlierenReference`.
If you set both, `range.max` sets the maximum. The color scale starts at 0. The runner validates `range.min` and
reports it as `rangeMin` when you give a range.

By default, the color range spans the finite values of the air voxels in the slice. Solid and void voxels do not count.
Pass `range` as `{min, max}` to fix it. The response reports the range used. The image has `u` left to right and `v`
bottom to top. Hidden solid voxels are gray. Voxels without a chunk are black.

### Gases and configuration

| Operation           | Request data                              | Effect                                                                                           |
|---------------------|-------------------------------------------|--------------------------------------------------------------------------------------------------|
| `addGas`            | `gas` definition                          | Appends a gas. `result.gasId` is its id.                                                         |
| `removeGas`         | `gasId`                                   | Removes a gas when no chunk holds it or a later gas and no standalone mixture is live.                                             |
| `updateGas`         | `gasId`, `components`, `removeComponents` | Adds, changes, and removes the gas components of a registered gas.                               |
| `listGases`         | None                                      | Lists the registry.                                                                              |
| `updateConfig`      | `config`, `solverConfig`                  | Sets the given members.                                                                          |
| `getConfig`         | None                                      | Returns the configuration and the registry.                                                      |
| `describeConfig`    | None                                      | Lists every configuration member, solver configuration, and gas component type with its members. |
| `resetSolverConfig` | `key`                                     | Removes one solver configuration entry, so its stages use their defaults.                        |

A configuration has three parts, and a request addresses each part by name. `config` holds `AtmosConfig` members by
declared name. `solverConfig` holds solver configurations by key, and each one holds members by declared name. A gas
definition's `components` holds gas components the same way. A solver package's configurations and components appear
here once its assembly loads, with no runner change.

```json
{"protocolVersion":3,"id":"create","op":"createProject","layout":"legacy","chunkDimensions":{"x":2,"y":1,"z":1},
 "config":{"VoxelVolume":8.31446262,"DefaultTemperatureFallback":300},
 "solverConfig":{"numos/gas-transport":{"BulkFlowCoefficient":0.25,"SleepDelay":1e9},"numos/thermal":{"ThermalConductance":0.05}},
 "gases":[{"name":"Air","molarHeatCapacityAtConstantVolume":20.786,"molarMassKgPerMol":0.02897,
           "components":{"numos/gas/transport":{"DiffusionCoefficient":0.02,"ThermalConductivity":0.024}}}]}
{"protocolVersion":3,"id":"faster","op":"updateConfig","solverConfig":{"numos/euler-flow":{"MaxSubstepsPerSecond":20000}}}
```

The example wraps the first request for reading. A script puts each request on one line.

A value follows the rules of `setSolverState` (see "Catalog solvers and solver state"). A member outside its declared
`[Range]` fails with `invalidValue`. An unknown key fails with `configNotFound` or `componentNotFound`, and an unknown
member with `memberNotFound`. Collection members, such as the reaction lists of `numos/gas-reactions`, are read-only to
tools and fail with `memberReadOnly`. Each error message names the key and the member.

The runner checks every value of a request before it applies any. `updateConfig` and `updateGas` then apply all of
their edits as one recorded configuration change, in request order. If the world rejects the result, nothing changes.
`createProject` sets `config` and `solverConfig` before the new world exists, so they record no configuration change.
If the world rejects them, the old project stays open.

A solver configuration that the configuration does not hold runs with its registered default. Setting one member adds
the default with that member changed. `resetSolverConfig` removes the entry and reports `changed`. It fails with
`configNotFound` for a key that is neither registered nor held.

A gas definition has a `name`, `molarHeatCapacityAtConstantVolume`, `liquidId`, `molarMassKgPerMol`, and optional
`components`. A member that a component leaves out takes the default that `describeConfig` lists under
`gasComponentTypes`. Gas ids follow insertion order and stay stable. A molar mass of 0
or an omitted one means unknown. Such a gas weighs `ReferenceMolarMass`.

`numos/gas/transport` holds `DiffusionCoefficient` and `ThermalConductivity`. `numos/gas/phase-change` holds
`BoilingPoint`, `CondensationEnabled`, and `MolarEnthalpyOfVaporization`. A gas without a component behaves the same
as one whose members are all 0.

`updateGas` changes the components of the gas with id `gasId`. `components` has the shape of a gas definition's
`components`. A key that the gas holds gets the given members. A key that the gas does not hold starts from the
same defaults and then gets the given members, so `{}` adds the default.

`removeComponents` is an array of keys to remove. The request needs one of the two. A key in both fails with
`invalidRequest`, and a removed key that the gas does not hold fails with `componentNotFound`. The result has
`changed`.

```json
{"protocolVersion":3,"id":"components","op":"updateGas","gasId":0,"components":{"numos/gas/transport":{"ThermalConductivity":0.03}},"removeComponents":["numos/gas/phase-change"]}
```

`getConfig`, `listGases`, and the observation report the configuration in the same shape. `config.members` holds the
scalar `AtmosConfig` members, and `config.solverConfig` the scalar members of each entry the configuration holds. A key
without an entry is absent. Each gas lists its `components` by key. `RandomSeed` is the seed of
`AtmosWorldSolverContext.Random` and takes any unsigned 64-bit integer. `MinimumGasVolumeFraction` takes a value in (0,
1].

`describeConfig` returns `configMembers`, `solverConfigs`, and `gasComponentTypes`. Each solver configuration has
`key`, `present`, and `members`, which show the registered default while `present` is `false`. Each gas component type
has `key` and `members` with the tool default values. A member has the fields of a solver state member (see the next
section) and, when the declaration gives them, `description`, `minimum`, `maximum`, `minimumExclusive`,
`maximumExclusive`, and `itemCount`. A bound at the smallest or largest `double` is left out. `listSolverCatalog` lists
the keys each stage reads in `configurations`.

Defaults change between versions. Set every member a study depends on.

### Mixtures and reactions

A standalone mixture is a gas container with a volume, a temperature, and gas amounts but no chunk. It lives in the
world's mixture pool and ticks with `thermodynamics` and `gas-reactions`. A mixture handle is `{slot, generation}`.
`createMixture` returns it, and `listMixtures` reports it. A released handle names nothing afterwards. The runner then
answers `mixtureNotFound`. Releasing a mixture frees its slot, and the next mixture in that slot gets a new generation.

| Operation | Request data | Effect |
| --- | --- | --- |
| `createMixture` | `volumeM3`, optional `temperatureK` | Creates an empty mixture. `result.mixture` is its handle. |
| `releaseMixture` | `mixture` | Frees the mixture. |
| `clearMixture` | `mixture` | Removes every gas. The volume and temperature stay. |
| `listMixtures` | None | `result.mixtures[]`: `mixture`, `volumeM3`, `temperatureK`, `pressurePa`, `totalMoles`, and `gases[{gasId, moles}]`. |
| `setMixtureVolume` | `mixture`, `volumeM3` | Sets the container volume. |
| `setMixtureTemperature` | `mixture`, `temperatureK` | Sets the temperature. |
| `addMixtureGas` | `mixture`, `gasId`, `moles`, `temperatureK` | Adds gas at its own temperature. The mixture temperature becomes the heat-capacity-weighted average. |
| `setMixtureGas` | `mixture`, `gasId`, `moles` | Sets one gas amount and keeps the temperature. Zero removes the gas. |
| `fillMixtureFromReaction` | `mixture`, `reactionId`, `extent` | Sets each input gas to its coefficient times `extent` (mol). |
| `igniteMixture` | `mixture`, `temperatureK`, `volumeM3` | Adds an ignition source that lasts until the next `gas-reactions` pass. |

`fillMixtureFromReaction` validates each gas quantity and the new mixture totals before changing the mixture.
It sets the quantities in one operation, leaving the temperature and other gas quantities unchanged. If validation
fails, the runner returns `operationRejected` and leaves the mixture unchanged.

`setMixtureTemperature` takes a finite, nonnegative `temperatureK`. This limit also applies to the optional
`temperatureK` in `createMixture`.
The resulting pressure must be finite after `setMixtureTemperature` or `setMixtureVolume`.
The runner returns `operationRejected` if the temperature or pressure is outside these limits.

`volumeM3` in `igniteVoxel` and `igniteMixture` is the volume the source ignites. The reaction pass clamps it to the
container. A source starts a flame in a reaction with `requiresIgnition`, even when the gas is far below its ignition
temperature.

Reactions are a list, and a reaction's id is its position. Linear reactions come first and standard reactions after
them, so adding or rewriting a reaction can change the ids of others. `addReaction` and `setReaction` return the id the
reaction ends up with.

| Operation | Request data | Effect |
| --- | --- | --- |
| `listReactions` | None | `result.reactions[]` in id order. |
| `addReaction` | `reaction` | Appends a reaction. `result.reactionId` is its id. |
| `setReaction` | `reactionId`, `reaction` | Replaces a reaction. `result.reactionId` is its new id. |
| `removeReaction` | `reactionId` | Removes a reaction. |

A reaction has `kind`, `inputs` and `outputs` as `[{gasId, moles}]`, `energyJPerMol`, and
`requiresIgnition`. A `standard` reaction adds `arrheniusFactor`, `activationEnergyJPerMol`, and
`exponents[{gasId, exponent}]`. A `linear` reaction adds `lowTemperatureK`, `highTemperatureK`, `lowSpeed`, `highSpeed`,
`lowStrict`, `highStrict`, and `speedFactors[{gasId, lowBound, highBound, lowFactor, highFactor, lowStrict,
highStrict}]`. `listReactions` leaves out the members of the other kind.

The runner accepts `standard` and `linear` as case-insensitive values for `kind`. For a different string, the
runner returns `invalidRequest`. Each gas ID must identify a gas in the registry. Different speed factors can use
the same gas ID.
The runner returns `operationRejected` if a linear reaction has a duplicate entry in `speedFactors`.

### Solvers and topology

| Operation              | Request data                                                                          | Effect                                                                                                                              |
|------------------------|---------------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------|
| `listSolvers`          | None                                                                                  | Lists the stages in execution order. Each entry has `name`, `isEnabled`, `kind` (`"catalog"` or `"host"`), and `interval` in ticks. |
| `setSolverEnabled`     | `solver`, `enabled`                                                                   | Enables or disables a stage.                                                                                                        |
| `setSolverInterval`    | `solver`, `interval`                                                                  | Sets how many ticks pass between runs of a stage.                                                                                   |
| `setSolverLayout`      | `stages` (array of `name`, `enabled`, optional `interval`)                            | Sets the order, enabled flags, and intervals of every stage in one step.                                                            |
| `applyTransportPreset` | `layout` (`euler` or `legacy`)                                                        | Swaps the transport stages and keeps every other stage as it is.                                                                    |
| `resetSolvers`         | optional `layout`                                                                     | Restores the stage defaults of one layout, or of the project's layout.                                                              |
| `createPortal`         | `first`, `second`, optional `flags` and `areaFraction`                                | Links two voxels, possibly in different simulations.                                                                                |
| `createDock`           | `first`, `second`, optional `rotation`, `flipU`, `flipV`, `flags`, and `areaFraction` | Links two chunk faces voxel by voxel.                                                                                               |
| `destroyLinkSet`       | `linkSet` (`index`, `generation`)                                                     | Queues a portal or dock for removal.                                                                                                |
| `listLinkSets`         | None                                                                                  | Lists portals and docks with kind, state, link count, flags, and `areaFraction`.                                                    |

The built-in stages, in default order, are `euler-flow`, `vacuum-cleanup`, `explicit-gas-transport`,
`thermodynamics`, `explicit-thermal-transport`, `thermal-boundary`, and `gas-reactions`. The legacy model runs
`advection`, `vacuum-cleanup`, `explicit-gas-transport`, `boundary-flow`, and then the same last four. At 960 Hz
`euler-flow` runs every 16 ticks by default. Send `setSolverInterval` with an `interval` of 1 to run it on every tick.

`setSolverLayout` lists every stage, and no name repeats. Each name is a solver in the catalog (`AtmosSolverCatalog`) or
a stage the world holds. The built-in stages are catalog solvers. Numos creates a catalog stage that the world does not
hold. It drops a catalog stage that the list omits. A host stage, which the host registered with `Register`, must still
appear.

A bad list fails with `operationRejected` and changes nothing.

`applyTransportPreset` replaces `euler-flow` with `advection` at the same position and adds `boundary-flow` after
`explicit-gas-transport`. The reverse puts one `euler-flow` at the position of the first of the two. `layout` is
required there, and a layout other than `euler` or `legacy` fails with `unknownLayout`. Both commands report
`changed: false` when the layout already matches.

An `interval` of zero or a missing `interval` keeps the current interval of a registered stage and gives a new catalog
stage its default. Give `advection` and `boundary-flow` the same interval. Give `thermodynamics` and
`thermal-boundary` the same interval. The stages hand data over within a tick.

When the world holds only catalog stages, `resetSolvers` installs the layout that `layout` names. Without it, it
installs the layout that `createProject` used, even after `applyTransportPreset` changed the transport stages. A
project from `loadReplay` has no such layout. The reset then uses the Numos layout of the transport model that the
stage list runs. When the list runs neither model or both, it uses the catalog default. Each stage gets its default
interval, and `resetSolvers` drops each catalog stage outside that layout. When the world holds a host stage,
`resetSolvers` enables every stage, leaves the order and the intervals alone, and returns `changed: false`.

`areaFraction` is the open area of each link as a fraction of one voxel face, from 0 to 1. Without it the link follows
`DefaultLinkAreaFraction` of `numos/gas-transport`, and `listLinkSets` omits the field.

A portal endpoint is `{simulation, position, voxel}`. A dock endpoint is `{simulation, position, face}`, where `face`
is `negativeX`, `positiveX`, `negativeY`, `positiveY`, `negativeZ`, or `positiveZ`. `flags` is `all` (default), `gas`,
`thermal`, or `none`. Topology changes apply at the next tick.

### Catalog solvers and solver state

A class solver marked `[AtmosSolver]` is in the solver catalog once its assembly loads. The runner loads no plugin
assemblies, so the catalog holds only the solvers compiled into the process that hosts the session. A study can add
such a solver by name and then read and edit its `[NumosSerialize]` members. The commands also cover the members of
simulation components. Each edit goes through the session like any other host edit.

| Operation                     | Request data                                       | Effect                                                                                                                                                                              |
|-------------------------------|----------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `listSolverCatalog`           | None                                               | Lists the catalog solvers, the built-in stages included, with `name`, `added`, and any declared `before`, `after`, `runsPerSecond`, `interval`, `configurations`, or `description`. |
| `addSolver`                   | `name`, optional `before`, `after`, and `interval` | Adds a catalog solver's stage. The world creates the instance the first time and reuses it after `removeSolver`.                                                                    |
| `removeSolver`                | `name`                                             | Removes a catalog solver's stage.                                                                                                                                                   |
| `getSolverState`              | `solver`                                           | Lists the state members of the class solver that a stage holds.                                                                                                                     |
| `setSolverState`              | `solver`, `member`, `value`                        | Writes one state member.                                                                                                                                                            |
| `getSimulationComponents`     | optional `simulation`                              | Lists the simulation components of a simulation with their state members.                                                                                                           |
| `setSimulationComponentState` | `key`, `member`, `value`, optional `simulation`    | Writes one state member of a simulation component.                                                                                                                                  |

`addSolver` and `removeSolver` return `changed` and the new stage list in `solvers`. Without `before` and `after`, the
stage goes where `AtmosSolverLayoutCatalog.GetInsertionIndex` puts it. The first registered layout that lists the
stage decides, starting with the project's layout and then the catalog default. The stage goes next to its nearest
neighbor from that layout, or last when no layout lists it. An `interval` of zero or a missing `interval` keeps the
declared rate.

`removeSolver` accepts only catalog solvers, the built-in stages included, and reports `changed: false` when the
pipeline does not hold the stage. `getSolverState` returns an empty `members` list for a class solver that declares no
`[NumosSerialize]` members.

Each state member has `name`, `wireName`, `type` (C# spelling, such as `float` or `List<int>`), `unit` (the quantity
alias, such as `Kelvin`, when there is one), `canWrite`, `scalar`, and `value`. A scalar is a number, boolean, string,
or enum, or a nullable one. Its `value` is the JSON value, and an enum value is its name. Any other member is read-only,
and its `value` is summary text, such as `"3 items"` for a collection.

`value` in a set request is a number, a boolean, a string, or `null`. Numbers parse with the invariant culture, and an
enum takes one of its names, matched exactly. `null` works only on a nullable member. The result has `changed` and the
member after the write in `member`. A member marked `[NumosSerialize(HostEditable = false)]` reports `canWrite: false`,
because a host edit of that member does not survive a replay. Change it through a solver command.

```json
{"protocolVersion":3,"id":"add","op":"addSolver","name":"my-mod/fire","before":"gas-reactions"}
{"protocolVersion":3,"id":"rate","op":"setSolverState","solver":"my-mod/fire","member":"SpreadRate","value":0.5}
{"protocolVersion":3,"id":"read","op":"getSolverState","solver":"my-mod/fire"}
```

### Time and timeline

| Operation           | Request data                                                                  | Effect                                                                                                                  |
|---------------------|-------------------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------|
| `tick`              | `count` (1 to 1000000) or `seconds`, optional `progressInterval` and `probes` | Runs fixed ticks, and writes probe samples when `probes` is set.                                                        |
| `stepForward`       | None                                                                          | Ticks one step on the head or seeks one tick in history.                                                                |
| `seekTick`          | `tick`                                                                        | Shows the state at a past tick. The timeline then inspects history.                                                     |
| `returnToHead`      | None                                                                          | Moves to the newest tick.                                                                                               |
| `createBranch`      | None                                                                          | Forks a branch at the current tick.                                                                                     |
| `selectBranch`      | `branchId`, optional `tick`                                                   | Switches to a branch.                                                                                                   |
| `continueBranch`    | None                                                                          | Ends inspection so the branch can tick and take edits.                                                                  |
| `listBranches`      | None                                                                          | Lists branches.                                                                                                         |
| `timelineInfo`      | None                                                                          | Returns head, position, their times in seconds (`headTime`, `positionTime`), checkpoints, branches, and the state hash. |
| `verifyDeterminism` | `ticks` (1 to 1000000)                                                        | Runs the same ticks twice from the current state and reports where the two end states differ.                           |

`tick` takes exactly one of `count` and `seconds`. The runner converts `seconds` to `round(seconds × tickRate)` ticks
at the current rate. The result must be from 1 to 1000000 ticks, which covers over 1000 s at 960 Hz. `tick` writes a
progress line to the log every `progressInterval` ticks (default about 5 s of atmospheric time, `0` for none). It
calls the world tick directly, so a script runs the same number of solver steps on every machine. See "Data
extraction" for `probes`.

While the timeline inspects history, every operation that edits the world fails with `operationRejected`. First call
`returnToHead`. Then call `continueBranch`.

`timelineInfo` reports the XxHash3 state hash as 16 hex digits. Two runs that end in the same state have the same hash.

`verifyDeterminism` checks that the world reaches the same state when it runs the same ticks twice. The first run is an
ordinary recorded `tick`. The runner then restores the state from before that run and runs the ticks again without
recording. The session stays on the first run, at the recorded head, so the next `tick` continues the same history. The
command costs about twice as much as `tick`.

The result has `deterministic`, `startTick`, `endTick`, `firstHash`, and `secondHash`. It also has `differences`, with
at most 64 entries. Each entry has a `path`, such as `Simulations / 0 / Chunks / (1,0,0) / Temperatures[412]`, and a
`detail` that gives the first run's value first. A mismatch still returns `"ok":true`, so a script reads
`result.determinism.deterministic`. The usual cause is a custom solver that keeps state outside the checkpoint (see
"Find where two states differ" in `docs/deterministic_replay.md`).

### Replay files

| Operation    | Request data                                                                | Effect                                                          |
|--------------|-----------------------------------------------------------------------------|-----------------------------------------------------------------|
| `saveReplay` | `path`, optional `throughCurrentPosition` and `overwrite` (default `false`) | Writes the selected branch to a `.numos` file.                  |
| `loadReplay` | `path`, optional `atHead`                                                   | Replaces the project with the replay, verified by replaying it. |

`loadReplay` blocks until the replay is verified. It leaves the timeline at the start of the replay in inspection mode,
like the viewer. Call `returnToHead` to reach the saved final state. Its `timelineInfo.stateHash` equals the hash that
was current when you saved. Call `continueBranch` to keep ticking. With `"atHead":true`, `loadReplay` does both
steps, so the next `tick` extends the branch.

`saveReplay` fails with `ioError` when the file exists, unless `overwrite` is `true`. `loadReplay` fails with
`operationRejected` when the replay needs host stages, or catalog solvers that the solver catalog lacks. The message
lists them.

`saveReplay` stores the simulation names, and `loadReplay` restores them. A script can then address a loaded simulation
by name, such as `"simulation":"Deck"`.

### Observation

`observe` captures a coherent report of one simulation. `result.stateHash` carries the world state hash. The report has
these parts:

- `tick`, `tickRate`, `simulatedTime`, and `simulationChunkCount`. `tickRate` is the world's tick rate.
  `simulationRate` holds the same value for older scripts.
- `config`, in the shape that `getConfig` returns.
- `solverPipeline` in execution order.
- `flow`, what `euler-flow` did on its latest run, as `NumosToolDefaults.GetStageDiagnostics` lists it:
  `substepsLastTick`, `simulatedSeconds`, `substepCapEngaged`, `maxCourantNumber`, `maxSignalSpeedMps`,
  `clampedVelocityCount`, `negativeInternalEnergyCount`, `negativeMolesCount`, `nonFiniteCellCount`,
  `soundSpeedReduction` (the largest acoustic scaling factor, 1 when off), `flowGroups`, and `slowedChunks`. The
  values stay the same on the ticks between runs. All values are zero before the first run and under the legacy
  model. Alert on `substepCapEngaged`, the four counts, and a `maxCourantNumber` above 1. The rest are for tuning
  `numos/euler-flow`.
- `global`, with topology counts, total moles, estimated sensible energy, pressure, temperature, and speed
  statistics, totals by gas, and anomaly counts.
- `chunks`, sorted by `(x, y, z)`, each with its own summary and optional `voxels`.
- `issueLocations`, a bounded sample of voxels with non-finite or negative values, plus non-finite velocity.

Gas totals and definitions are in gas id order. Statistics report the full sample count, the finite and non-finite
counts, and a nullable finite minimum, maximum, and mean. Invalid samples stay visible.

Dense voxel data is opt-in because it can dominate output for normal chunk sizes. Set `includeVoxels` to `true` for
it. Set `onlyGasBearingVoxels` to keep occupied voxels only. A chunk `position` limits the report to one chunk. With
`position` and a local `voxel`, the report returns that voxel even when `includeVoxels` is `false`. A `voxel` without
`position` is invalid.

`maxIssueLocations` caps the coordinate samples on invalid-value diagnostics (default 32, maximum 1024).

Each voxel has a stable local index, local coordinates, a classification, gas-capable and gas-bearing flags, raw
pressure and temperature, total moles, estimated sensible energy, per-gas moles, `permeability`, and `gasVolumeM3`.
`blockedFaces`
lists the names of the faces that its own mask blocks. `faceFactors` holds the fraction of an open face that each face
lets through, in the order `NegX`, `PosX`, `NegY`, `PosY`, `NegZ`, `PosZ`. A face factor counts both voxels of the
face. It is 0 toward a solid voxel, across a blocked face, and toward a chunk that does not exist. `gasVolumeM3` is 0
in a solid voxel and `VoxelVolume` in a void voxel.

Each voxel also reports the derived velocity vector (`velocityMps`) and its magnitude (`speedMps`). Numos derives
velocity from the voxel's momentum and gas mass at observation time. A voxel with no gas reports zero.

## Determinism and comparison

The runner emits chunks, gases, and voxels in a stable order, and it leaves timing out of observations. To get useful
diffs:

1. Add gases in an explicit order and use their returned ids.
2. Set every configuration field the study depends on.
3. Compare `stateHash` values for a quick check. Compare parsed JSON for details.

The runner reports state. It does not assert conservation. Void flow, vacuum cleanup, phase change, and thermal
boundaries can remove mass or energy on purpose.

## Example scripts

Each script in [`examples/headless`](../examples/headless) runs with `--script`. `Numos.Headless.Tests` runs
`blocked-faces`, `door-displacement`, `piston`, `pulse`, and `moving-tank` and checks the results in the table.

| Script                                                                | What it shows                                                                                           | Result                                                                                       |
|-----------------------------------------------------------------------|---------------------------------------------------------------------------------------------------------|----------------------------------------------------------------------------------------------|
| [`two-voxel-flow`](../examples/headless/two-voxel-flow.jsonl)         | Legacy flow between two voxels after gas goes into the left one.                                        | `observe` before and after 0.05 s of flow.                                                   |
| [`euler-shock-tube`](../examples/headless/euler-shock-tube.jsonl)     | An `8 x 1 x 1` Euler tube with the left half at twice the pressure.                                     | The `flow` block and voxel velocities after 0.05 s, 0.25 s, and 1 s.                         |
| [`euler-moving-shock`](../examples/headless/euler-moving-shock.jsonl) | A shock in a 400-voxel tube, set up with `velocity` in `editRegion`.                                    | Six exported fields and a schlieren picture at the start and after each of two 0.05 s steps. |
| [`blocked-faces`](../examples/headless/blocked-faces.jsonl)           | A blocked `PosX` face in one row and two voxels with permeability 0.05 in another.                      | The blocked face holds its pressure difference. The porous strip slows the flow.             |
| [`door-displacement`](../examples/headless/door-displacement.jsonl)   | A door voxel that closes and opens ten times with `"displace"`, then ten times with the default delete. | `totalMoles` stays level with `"displace"` and falls with delete.                            |
| [`piston`](../examples/headless/piston.jsonl)                         | One closed voxel squeezed to half its volume with `"compress"`, then released.                          | 395.85 K and 2.64 times the pressure (the isentrope of air), then back to the start.         |
| [`pulse`](../examples/headless/pulse.jsonl)                           | One voxel of a 64-voxel tube squeezed for one `euler-flow` run, then reset.                             | The pressure samples show a wave that leaves the voxel and travels down the tube.            |
| [`moving-tank`](../examples/headless/moving-tank.jsonl)               | A 0.6 m³ tank moved along a closed air row with `moveOccupiedVolume`.                                   | Every sample stays at 300 K and 101325 Pa, and the total moles do not change.                |
| [`shock-tube-1d`](../examples/headless/shock-tube-1d.jsonl)           | A 2000-voxel tube at 2 atmospheres on the left and 1 on the right, run for 20 s with four probes.       | `.npy` slices, a probe CSV, and a pressure PNG in `artifacts/headless/`.                     |

Load the `shock-tube-1d` result in Python:

```python
import numpy as np
pressure = np.load("artifacts/headless/shock-tube-t400-pressure.npy")[1]  # row y = 1 is the tube
```

The default Euler solver keeps the waves sharp, so the tube rings. Sound speed is about 347 m/s. By 20 s the waves
cross the 2 km tube several times, and the profile is a mix of reflections. To see the first passage, tick for less
time. At 1 s, read from the left, the pressure falls through a rarefaction fan from the driver pressure to a plateau
near 142 kPa. It then jumps back to 101 kPa across a steep shock front. The total moles stay constant.

[`examples/headless/mixture-combustion.jsonl`](../examples/headless/mixture-combustion.jsonl) creates a 1 m³ mixture,
fills it with the fuel of the default hydrogen fire (20 mol hydrogen and 10 mol oxygen), ignites it, ticks 1 s, and lists
the mixture before and after. Afterwards the mixture holds water vapour instead of fuel.

## Writing a study

A validation study is a script that builds geometry, runs, and exports. For a 2D duct about 150 by 2400 voxels and one
voxel thick in `z`:

1. Send `createProject` with chunks of `150 x 100 x 1` voxels. A chunk can hold at most 65535 voxels.
2. Send one `editRegion` with `createChunks` and a solid classification to fill the bounding box. Send a second one
   with classification `1` to open the interior.
3. Send `editRegion` with `clearGas` and `partialPressurePa` to set the initial state of each region.
4. Send `tick` with `probes` to record wall pressure over time.
5. Write the fields and pictures with `exportField` and `renderSlice`. For schlieren frames, export `density` and
   `schlieren`. Give the same `schlierenReference` to every frame.

For a moving shock, fill the shocked region with `clearGas`, `partialPressurePa`, `gasTemperatureK`, and `velocity` in
one `editRegion`. The Euler solver substeps inside each run. Its default `MaxSubstepsPerSecond` can stop a call early
on a fine grid. If `flow.substepCapEngaged` is set, raise `MaxSubstepsPerSecond` of `numos/euler-flow`.

`editRegion` adds one replay operation for the whole box, plus one for each chunk that `createChunks` creates. A large
region therefore adds little to the replay file.
