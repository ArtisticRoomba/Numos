# Deterministic recording, checkpoints and replay

> [!WARNING]
> Be aware that Replay is an experimental feature, just like everything else in Numos.
> As such, the ways that Numos captures, replays, and saves simulations will probably change.

Numos treats multithreaded determinism as a core feature, as far as it can without giving up performance. The same
inputs produce the same ticks. A host can therefore start a recording at any time and capture state. It can roll back to
an earlier tick and resimulate, or rewrite the future from that point with new operations. The idea is similar to
[Box2D's Replay system](https://box2d.org/posts/2026/06/replay/).

During development, you can replay a bug over and over without rebuilding the test setup or relaunching `Numos.Viewer`.
For networking, a remote client could receive an initial snapshot plus a list of mutations and simulate forward to the
present. When client and server disagree, the client can roll back to the last checkpoint and resimulate with the
corrected inputs.

Numos reconstructs an earlier state from two pieces of information. The first is a checkpoint that holds the full
continuation state. The second is an ordered recording of the external mutations made after that checkpoint. Numos
restores the checkpoint, reapplies each mutation at its original position, and runs the fixed solver ticks between them.

## Record and reconstruct a world

Recording, replay, timelines, archives, and positioned state hashes all belong to `AtmosWorld`. The world owns
everything a replay must agree on: time, configuration, the solver pipeline, simulation membership, and explicit
topology. `AtmosWorld.StartRecording()` installs one recorder across every registered simulation. Its single operation
sequence includes grid mutations, shared configuration changes, solver layout changes, simulation creation and
destruction, and explicit link-set creation and removal:

```csharp
using Numos.API;
using Numos.Maths;

using var world = new AtmosWorld();
AtmosSimulation cabin = world.CreateSimulation(8, 8, 1);
AtmosChunkHandle cabinChunk = cabin.CreateAndRegisterChunk(new Int3(0, 0, 0));
AtmosCellRef cabinCell = cabin.GetCellRef(cabinChunk, 0);
AtmosWorldCheckpoint start = world.CaptureCheckpoint();
world.StartRecording();

AtmosSimulation airlock = world.CreateSimulation(8, 8, 1);
AtmosChunkHandle airlockChunk = airlock.CreateAndRegisterChunk(new Int3(0, 0, 0));
AtmosCellRef airlockCell = airlock.GetCellRef(airlockChunk, 0);
AtmosPortalHandle portal = world.CreatePortal(cabinCell, airlockCell);
world.Tick();

AtmosWorldStateHash expected = world.ComputeStateHash();
AtmosWorldRecording recording = world.StopRecording();
world.ReplayTo(start, recording.Operations, recording.Head);
bool matches = world.ComputeStateHash() == expected;
```

`AtmosWorldCheckpoint` captures registry generations and pending or active topology, plus each simulation's grid
checkpoint. Restore keeps simulation objects that match the checkpoint. It disposes simulations that the checkpoint
lacks. It recreates a missing simulation with its recorded identifier.

World solver names, kinds, solver types, and neighbor-selection keys are part of checkpoint compatibility. The whole
stage list is part of the world state hash. So is any `[NumosSerialize]` state a class solver holds (see "Solver state
is checkpointed and recorded" below). Numos adds a missing `[AtmosSolver]` stage from the solver catalog by its name.
Register matching delegates and host instances before you restore or replay a checkpoint that uses them, because Numos
cannot create those.

### One grid is a one-simulation world

A single grid has no separate replay path. The convenience `AtmosSimulation` constructors create a private world, so
record through `simulation.World`:

```csharp
using var simulation = new AtmosSimulation(config, 4, 4, 1);
AtmosWorld world = simulation.World;
var chunk = simulation.CreateAndRegisterChunk(default);

AtmosWorldCheckpoint start = world.CaptureCheckpoint();
world.StartRecording();
simulation.AddGasToVoxel(chunk, 0, gasName: "Air", moles: 2f, temperature: 300f);
world.Tick();

AtmosWorldStateHash expected = world.ComputeStateHash();
AtmosWorldRecording recording = world.StopRecording();
world.ReplayTo(start, recording.Operations, recording.Head);
world.ResumeRecording(); // Replay ended at the unchanged stopped head, so the same recording can continue.
```

`AtmosSimulation.CaptureCheckpoint()` and `RestoreCheckpoint()` cover only the grid: chunks, rollback solver arrays,
and the simulation's components. Restoring one leaves world time, configuration, solver
enablement, and stage schedules alone. It is a quick rollback for a lone grid, not a replay starting point.

Numos rejects a grid-only restore in three cases. The first is while the world is recording or replaying. The second is
when the world has other simulations or explicit links, because those links could point at chunks that no longer exist.
The third is while the world holds a live standalone gas mixture, because the grid checkpoint does not cover it.

The main replay types have separate jobs:

| Type                        | Purpose                                                                                       |
|-----------------------------|-----------------------------------------------------------------------------------------------|
| `AtmosWorldCheckpoint`      | A detached, immutable copy of everything Numos needs to continue a world.                     |
| `AtmosSimulationCheckpoint` | One simulation's grid state inside a world checkpoint, also usable for a grid-only rollback.  |
| `AtmosWorldRecording`       | A detached interval with its start, fixed capture head, and ordered external operations.      |
| `AtmosTimelinePosition`     | An exact point identified by completed tick and incorporated operation sequence.              |
| `AtmosWorldStateHash`       | A timeline position and non-cryptographic digest used to detect divergent continuation state. |
| `AtmosWorldReplayResult`    | Reconstruction diagnostics and changed schemas from a successful `ReplayTo` or timeline seek. |
| `AtmosWorldReplayTimeline`  | An in-memory controller that retains checkpoints and history for inspection or branching.     |
| `AtmosWorldReplayArchive`   | One initial checkpoint, semantic operations, bounds, and initial/final verification hashes.   |

## A position needs both tick and sequence

`AtmosTimelinePosition(Tick, OperationSequence)` describes the state after `Tick` solver ticks and after the external
operation with that sequence. An operation stamped at completed tick `N` happened after
tick `N` and before tick `N + 1`.

Several external operations can happen between the same two ticks. Their sequences distinguish states that a tick number
alone cannot:

```text
(10, 41)  tick 10 complete; operation 41 incorporated
(10, 42)  the next external mutation, still before tick 11
(11, 42)  tick 11 complete
```

Sequences increase while recording, under the same state gate that the mutation uses. They stay monotonic when a new
recording interval starts. `StartRecording()` clears the retained operation list for that interval, but not the
sequence. Sequence zero means that the world holds no recorded external operation.

The public `TickCount` is a `long`, because an `int` overflows after about 25.9 days of simulated time at 960 Hz.
Positions use `ulong`. Restore and replay reject targets beyond `long.MaxValue`, and live tick advancement checks for
overflow.

### Ticks count steps, `SimulatedTime` counts seconds

A tick is one fixed step of the world. Its length is `1 / TickRate` seconds, and the default rate is 960 Hz. Positions
and operation stamps use ticks, because a tick is exact and an integer. `AtmosWorld.SimulatedTime` converts to
seconds for display and for host logic.

The tick rate is fixed when the world is created, so tick `N` is always at `N / TickRate` seconds. A checkpoint stores
the rate, and a restore adopts it. `AtmosWorldReplayTimeline.TimeAt(tick)` applies the same division with the start
checkpoint's rate.

## Recording stores external causes

The recorder observes synchronous mutations made through the supported world and simulation API while the solver is
idle. Those calls still apply immediately, and a query right afterwards sees their effect. After a mutation succeeds,
the recorder adds a canonical operation envelope.

Calls made while a solver tick executes are internal simulation work, so the recorder excludes them. Recording them
would replay derived effects as new external causes. A solver command is the other exclusion. Numos records the
command as one operation and skips the host calls inside it, because replay runs the command again (see
[Recorded input from a mod](#recorded-input-from-a-mod)).

`CaptureRecording()` copies the current interval without stopping it. `StopRecording()` fixes the interval head and
returns another detached copy. Advancing the world after a stop does not move that saved head.

`ResumeRecording()` appends to the stopped interval only when the current state hash still equals the stopped-head hash.
This guard stops a reconstructed or manually changed state from silently acquiring the old future. `StartRecording()`
starts a fresh interval and discards the world's retained operation list. Detached recordings and checkpoints stay
usable.

Stop recording before you call `RestoreCheckpoint` or `ReplayTo`. Numos rejects starting, stopping, capturing a
checkpoint, and replaying from inside a solver tick.

## Checkpoints store continuation state

A checkpoint is a complete continuation state that Numos can restore and resimulate from. It copies the authoritative
grid state, so retained checkpoint memory generally grows with the captured world.

A world checkpoint holds world-owned state once. It also holds one `AtmosSimulationCheckpoint` per simulation for that
grid's data:

| State                 | Where      | Checkpoint behavior                                                                                                                                                                                  |
|-----------------------|------------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Timeline              | World      | Captures the completed tick and last semantic operation sequence.                                                                                                                                    |
| Applied configuration | World      | Captures normalized scalar settings, ordered gas definitions with their gas components, and immutable solver configurations. Gas IDs keep their existing index meaning. Restore does not remap them. |
| Solver pipeline       | World      | Captures names, catalog/host kinds, catalog solver types, execution order, enable flags, and neighbor-selection keys. Restore installs the layout, creating catalog stages.                          |
| Tick rate             | World      | Captures `TickRate`.                                                                                                                                                                                 |
| Stage schedule        | World      | Captures each stage's interval, next due tick, and last run tick.                                                                                                                                    |
| Solver state          | World      | Captures every class solver's `[NumosSerialize]` members and the schema fingerprint of its type, keyed by solver name in pipeline order. Delegates and solvers without marked members have no entry. |
| Membership, topology  | World      | Captures simulation registry generations, link-set slots in every lifecycle state, and the applied topology version.                                                                                 |
| Gas mixtures          | World      | Captures the mixture pool's pages, cell volumes, slot generations, and allocation flags.                                                                                                             |
| Chunk storage         | Simulation | Captures position, dimensions, awake state, sleep stamp, classifications, blocked faces, permeabilities, host and stage occupied volumes, temperatures, valid gas channels, and per-voxel moles. |
| Continuation caches   | Simulation | Captures pressure, heat capacity, and the valid active-air prefix exactly. Disabled stages and sleeping chunks can leave meaningful cached state behind.                                             |
| Solver arrays         | Simulation | Captures `ChunkField<T>` storage registered with `rollback: true`: keys, exact element types, lengths, and values. Transient and private fields are excluded.                                        |
| Simulation components | Simulation | Captures every `[SimulationComponent]` instance as its key, `[NumosSerialize]` members, and schema fingerprint, in ordinal key order.                                                                |
| Pooled storage        | Simulation | Copies only valid entries. Pool capacity and unused array tails are not simulation state.                                                                                                            |

`AtmosChunkSnapshot` is for presentation and replication reads. It is not a continuation checkpoint. Checkpoints use
full detached copies. The current implementation has no copy-on-write storage, delta compression, or incremental hash.
`AtmosSimulationCheckpoint.PayloadBytes` reports bytes in copied chunk and solver arrays. It excludes managed object
headers and field names.

The world checkpoint schema is `AtmosWorldCheckpoint.CurrentFormatVersion` 20. The grid schema inside it is format
version 13, compatibility version 7. Replay is experimental, so Numos rejects older in-memory checkpoint schemas instead
of translating them. The version history is:

- World 6 added the reference and per-gas molar masses to the configuration section.
- World 7 made that section carry the built-in solver configurations that have a wire encoding. After the gas registry
  comes a count, then each entry's key followed by its payload. Before version 7 the count was always zero.
- World 8 gave every explicit link an area fraction. It is one float after the link's flags, in link-set slots and in
  `CreateAtmosLinkSetOperation` payloads. Numos writes NaN when the link defers to
  `GasTransportConfig.DefaultLinkAreaFraction`. Registration never accepts NaN as a value, so the marker cannot
  collide. The hash covers the fraction the same way.
- Grid 7 added the three per-voxel momentum arrays to every chunk. Numos hashed them like any other chunk array, so the
  compatibility version moved with them.
- World 9 and grid 8 moved the configuration, gases, and chunks onto field-id schema payloads. The hash uses the wire
  encoding.
- World 10 and grid 9 replaced the numbered field ids with ids that hash the member names.
- World 11 added the `[NumosSerialize]` state of class solvers.
- World 12 and grid 10 generate the checkpoint types from the live types. Every part is then a field-id record,
  including link slots and solver metadata.
- World 13 moved `EulerFlowConfig` from a fixed hand-written layout to field-id records.
- World 14 added the default and per-gas thermal conductivity, the ignition settings, and the reaction ignition flag to
  the configuration. It also added the `SetIgnitionSource` operation (opcode 15).
- World 15 added the tick rate and the schedule of each solver stage (interval, next due tick, and last run tick). It
  replaced the configuration's `SleepThreshold` (int, ticks) with `SleepDelay` (float, seconds). The `SetSolverLayout`
  operation (opcode 8) writes an int32 interval after each entry's enabled flag.
- Grid 11 and compatibility 5 added the Euler settle count and the Euler sweep phase to the grid checkpoint. The
  settle count is the number of ticks the `euler-flow` stage has covered since its last settle pass. The sweep phase
  is the position in the six-order sweep cycle, in [0, 6), advanced once per substep. `SleepTimer` counted ticks, and
  a stage that ran every `n` ticks added `n` per run.
- World 16 and grid 12 added `EulerFlowConfig.MaxSoundSpeedReduction`, `FullSpeedPressureJump`, and
  `FullSpeedVelocity`, and the per-chunk `EulerMomentumScale`. A missing scale reads as 1 and the new settings read as
  their defaults, so an old checkpoint would replay the same way. The hash covers the wire encoding, so every digest
  moved with the new fields. The bump makes Numos reject older data instead of failing on a digest mismatch.
- World 17 added the gas mixture pool.
- World 18 added `RandomSeed` to the configuration. It also added the `SimulationComponents` list and the
  `SetSimulationComponentState` (15) and `RemoveSimulationComponent` (16) world operations. Each solver state and
  component entry also carries the `SchemaFingerprint` of the type that wrote it.
- World 19 and compatibility 6 hash state with XxHash3 (64-bit, seed 0). The wire layout is the same as World 18. No
  older digest matches, so Numos rejects the older data.
- World 20, grid 13, and compatibility 7 store the reaction ignition state as the `numos/gas-reactions/ignition` chunk
  component, so the four ignition field keys changed. Opcode 15 is gone. A host ignition records a wake and two chunk
  field writes.
- The same versions store the `euler-flow` state as components. Per-voxel momentum is the
  `numos/euler-flow/momentum` chunk component, and the momentum scale is the `numos/euler-flow/acoustic` chunk
  component. The settle count and the sweep phase are the `numos/euler-flow/counters` simulation component. The chunk
  checkpoint has no momentum arrays, and the grid checkpoint has no Euler counters. Opcode 13 (`SetVoxelMomentum`) is
  gone, and `SetVoxelMixtureOperation` carries no momentum. A host momentum write records a chunk field write per axis.
- The same versions move the simulation components from the world checkpoint into each grid checkpoint's
  `SimulationComponents` list. `AtmosWorldCheckpoint.SimulationComponents` is a view of those lists.
- The same versions replace the chunk's sleep timer with its sleep stamp. The stamp moves to the next even value
  when the chunk falls asleep. It moves to the next odd value when a write leaves it asleep, and it never resets. The
  sleep timer of the transport stages is the `numos/transport/sleep` chunk component, which every wake clears.
  `vacuum-cleanup` stores the stamp it last covered in the `numos/vacuum-cleanup/coverage` chunk component, and
  covers a sleeping chunk when the two differ. `euler-flow` and `advection` store the stamp they last looked at in the
  `numos/transport/heat-check` chunk component, so every chunk that fell asleep in either layout carries it.
- The same versions move `SleepDelay`, `SleepEpsilon`, `BulkFlowCoefficient`, `DefaultDiffusionCoefficient`, and
  `VacuumThreshold` from the configuration fields to the `numos/gas-transport` solver configuration
  (`GasTransportConfig`). A configuration without that entry runs with `GasTransportConfig.Default`. They also move
  `ThermalConductance` and `CondensationRateFactor` to the `numos/thermal` solver configuration (`ThermalConfig`), with
  the same fallback to `ThermalConfig.Default`. `FlameSpeedScale`, `MinimumFlameSpeed`, `IgnitionTransferEnabled`,
  `TransferSeedFraction`, and `DefaultThermalConductivity` move into the `numos/gas-reactions` solver configuration
  (`GasReactionConfig`), after its reaction lists. Without an entry they take the defaults of
  `GasReactionConfig.Default`.
- The same versions move the default link area fraction from `EulerFlowConfig` to `GasTransportConfig`, and the
  `EulerFlowConfig` key becomes `numos/euler-flow`. The configuration drops `SpaceTemperature`,
  `MaxPressureTransferFractionPerNeighbor`, `AccumulatorWakeThreshold`, and `AccumulatorMaxAliveTicks`.
- The same versions reduce the solver kinds to `AtmosWorldSolverKind.Catalog` and `AtmosWorldSolverKind.Host`. The
  Numos stages are catalog entries with their neighbor selection key, and each catalog entry stores its `SolverType`.
- The same versions write each gas's components after the gas list of the gas registry (see "Gas components in the
  file"). A gas with no components writes a count of zero, so every configuration payload and world hash moved.
- The same versions drop `DiffusionCoefficient`, `ThermalConductivity`, `BoilingPoint`, `CondensationEnabled`, and
  `MolarEnthalpyOfVaporization` from `GasProperties`. `Numos.Solvers` holds them in the `numos/gas/transport`
  (`GasTransportProperties`) and `numos/gas/phase-change` (`GasPhaseChange`) gas components.
- The same versions add the per-voxel `BlockedFaces` mask (one byte per voxel) to every chunk, so every chunk hash
  moved. A chunk whose solid or void voxels carry a mask fails to load with `InvalidDataException` and fails to
  restore with `ArgumentException`.
- The same versions add the per-voxel `Permeability` (one float per voxel, 1 by default) to every chunk, so every
  chunk hash moved. A chunk fails to load and to restore in the same way when a value is not a normal float in
  (0, 1]. It also fails when a solid or void voxel holds a value other than 1.
- The same versions add the per-voxel `HostOccupiedVolume` and `StageOccupiedVolume` (one float each per voxel, in
  m³, 0 by default) to every chunk, so every chunk hash moved. A chunk fails to load and to restore in the same way
  when a value is not finite. It also fails when a solid or void voxel holds a value other than 0.
- The same versions add `MinimumGasVolumeFraction` (one float) to the configuration, after `ReferenceMolarMass`, so
  every configuration payload and world hash moved.
- The same versions add the blocked-face mask (one byte) and the permeability (one float) to the
  `EditVoxelBoxOperation` (opcode 14) payload, after the classification. Format 20 was never released, so Numos does not
  read a format 20 recording written before this payload change.
- The same versions add a trailing `GasDisplacement` byte to `SetChunkClassificationOperation` (opcode 4),
  `SetChunkBoundaryClassificationOperation` (opcode 5), and `SetVoxelClassificationOperation` (opcode 6). The
  `EditVoxelBoxOperation` payload gains the same byte after the classification, only when the classification part is
  selected. A format 20 recording written before this change does not load either.
- The same versions add `SetVoxelOccupiedVolumeOperation` (opcode 22).
- The same versions add `MoveVoxelOccupiedVolumeOperation` (opcode 23).

`AtmosWorldCheckpoint.SchemaFingerprint`, next to `CurrentFormatVersion`, pins one combined fingerprint over every
generated state type in `Numos.CoreSim` and `Numos.API` (see "Schema fingerprints flag state saved with another
shape"). A new, removed, or changed member in a checkpoint or configuration type changes the value.
`SchemaFingerprintTests.EngineSchemas_MatchThePinnedFingerprint` then fails. The state types in `Numos.Solvers` have
their own pin in `SolversSchemaFingerprintTests.SolverSchemas_MatchThePinnedFingerprint`. That pin is a constant in
the test project that no checkpoint stores, and the steps below apply to it the same way. The pin exists so that no
format change merges without a decision about the version. When the test fails:

1. Decide whether `CurrentFormatVersion` moves. It moves when an older file would replay differently, or when the
   hashes stored in that file would no longer match (see World 16 above).
2. If it moves, add a line to the list above.
3. Set the pin to the value in the failure message.

### Checkpoints are generated from the live types

Hand-written checkpoint types drift from the live types, so Numos generates them. `AtmosChunk`, the kernel,
`AtmosSimulation`, the gas mixture pool, and `AtmosWorld` mark their continuation state `[NumosSerialize]`. Each has a
partial snapshot class that points back at it:

```csharp
[NumosSnapshotOf(typeof(AtmosChunk))]
public sealed partial class AtmosChunkCheckpoint;
```

The generator fills the snapshot with one get-only member per marked live member. It also writes `Capture(live)` and the
state walker (equality, hash, wire read and write). Where every member can be put back, it writes `RestoreInto(live)`.
On a capture-only snapshot, `RestoreInto` is a stub. A call to it is a build error (CS0619) whose message names the
first member that blocks the restore. To add chunk state, mark the live member:

```csharp
// In AtmosChunk:
[NumosSerialize("Charges")]
public FlatArray<float> Charge;
```

Numos then captures, restores, hashes, and saves that array, and `AtmosChunkCheckpoint.Charges` exists. The chunk still
allocates the array with the other per-voxel arrays. A new scalar on the world or a simulation works the same way.

Numos copies a member according to its kind:

- Immutable values (primitives, quantity aliases, enums, strings, `Int3`, immutable serializable types) are copied as
  they are.
- Arrays and `FlatArray<T>` become an `IReadOnlyList<T>` copy, written and hashed as one block. A live array restores in
  place, so its length must match. `[NumosSerialize(Count = nameof(ActiveAirCount))]` keeps only the valid prefix of
  pooled storage and sets the count back on restore.
- Live children with their own snapshot (the kernel's chunks, the world's simulations) are captured through that
  snapshot. A list of them becomes a list of snapshots.
- Adapter properties have a hand-written getter. They cover state that is not stored the way it is saved. Examples are
  the chunk's gas channels (pooled moles sized by the chunk), its rollback `ChunkField<T>` arrays, and the world's link
  slots (live edges and indexes, saved as canonical definitions). The snapshot keeps what the getter returns, so the
  getter must return a fresh value. Restore hands the value back to the setter.

Restore writes members in the declaration order of the live type. It checks everything first. Read-only value members
such as a chunk's `Dimensions` must already match, and so must array lengths.

A list of live children makes a snapshot capture-only, because creating or dropping children is the owner's job. The
kernel and the world therefore restore themselves. The kernel materializes each saved chunk
(`new AtmosChunk(dimensions)`, then `AtmosChunkCheckpoint.RestoreInto`) and swaps the whole map in at once.

The world restores simulation components first. It then restores the tick rate, the solver layout with its enable
flags, and solver state. Last, it restores simulation membership, configuration, grids, the gas mixture pool,
topology, and time, in that order. The pool comes after the configuration, so it holds the restored one. It comes
before the topology, because a link can end at a mixture.

Field ids hash the wire name. On a live type the wire name is the snapshot member's name. That is the member name
unless `[NumosSerialize("Name")]` gives another one, as `AtmosChunk.Temperature` does to keep the `Temperatures` name.
Renaming the live member keeps the wire name when the attribute passes one. A snapshot member has the live member's
visibility. To make an `internal` live member `public` on the snapshot, or to document it separately, declare it on
the snapshot as a get-only partial property. The generator implements it (`AtmosWorldCheckpoint.Solvers` does this).

The snapshot can still carry hand-written members. A hand-written `[NumosSerialize]` member is part of the schema
(`AtmosSimulationCheckpoint.FormatVersion` is one). A `partial void OnCaptured(TLive)` hook fills it. `OnRestored`
rebuilds derived live state after a restore (the chunk rederives `IsVacuum` from pressures there). `OnDecoded` validates
data read from a file.

A snapshot with `FlatArray` members also gets `CheckFlatArrayLengths(long)` and `FlatArrayPayloadBytes`. Members with
a `Count` are skipped, because they hold only a prefix. `AtmosChunkCheckpoint` calls the check from `OnDecoded` and
adds the byte total to `PayloadBytes`. A new per-voxel array on `AtmosChunk` then needs no hand-written list.

Configuration scalars and gas properties use the same schema, but they live on ordinary types instead of snapshots:

- Config scalars are marked on the mutable `AtmosConfig`, along with the gas registry. A snapshot keeps its normalized
  values in a private `AtmosConfig`, so the snapshot and the editable config share one field list. Loading reads into an
  `AtmosConfig` and runs it through `CreateSnapshot()`. A loaded value therefore gets the same normalization as a live
  one. Solver configurations follow as their own keyed section. A new setting also needs normalization in the
  `AtmosConfigSnapshot` constructor and a snapshot property. `ConfigStateFieldTests` fails until both exist.
- Gas properties are `GasProperties` fields. The registry writes each gas by value in gas-ID order, then the gas
  components of each gas (see "Gas components in the file"). A `GasProperties` field on any other schema type is a
  reference and writes only the name.

Equality compares floats bitwise, the way the hash sees them. So `0f` and `-0f` count as different values. Fields carry
ids and lengths, so a reader skips ids it does not know and leaves missing ones at their default. Files therefore still
parse after a field is added. Parsing is not the same as replaying the same way. If ignoring the field or using its
default would change what the simulation does, bump `CurrentFormatVersion`. Numos then rejects older data.

Solver configuration keys and deterministic hashes contribute to the state hash. Their immutable snapshots supply the
restored settings. A custom configuration must capture every authoritative value and keep its snapshot immutable.

### State outside the checkpoint

Some data stays outside the checkpoint:

- Custom solver delegates, closure state, unmarked fields on `IAtmosWorldSolver` instances, and `world.Services`
  entries belong to the host. Numos never checkpoints, clears, or disposes them. A solver class keeps scratch in
  `[NumosScratch]` members, which Numos resets after a restore, or in `[NumosIgnore]` members that `OnRestored`
  resets. Anything that must survive a restore gets `[NumosSerialize]`.
- Per-tick event queues and solver workspaces are transient. Numos clears or rebuilds them. This includes the events
  that stages emit for `world.Events`, and their subscriptions. A restore discards undelivered events.
- Values cached under a `SolverDataKey<T>` are transient too. Restore and configuration changes discard them, even when
  the configuration is unchanged. This includes the built-in boundary event batches and the reaction solver's per-gas
  data. Solvers reacquire them on each callback, and the key's factory rebuilds them from authoritative inputs.
  Per-simulation state that must survive a restore goes in a `[SimulationComponent]` class (see "Simulation components
  are per-simulation solver state").
- `context.SleepRevision` is a process value, not state. Every restore advances it, so a stage that keeps the last
  value it saw in a `[NumosIgnore]` field runs its next scan after a restore. The scan reads the checkpointed sleep
  stamps, so the live run and a replay give the same result. `vacuum-cleanup`, `euler-flow`, and `advection` skip their
  scans this way.
- `ChunkField<T>` storage registered without `rollback: true` is transient. Restore discards it.
- Profiling values, recorder bookkeeping, object identities, chunk generations, and presentation revisions are not
  authoritative simulation state. The `euler-flow` diagnostics (`GetLastFlowDiagnostics`) are one of these. They live
  in solver data, so a restore zeroes them.
- The `euler-flow` stage carries momentum, the momentum scale, the settle count, and the sweep phase between ticks. The
  first two are chunk components and the last two are the `numos/euler-flow/counters` simulation component, so the
  grid checkpoint holds all four. The sweep phase is a counter in [0, 6) that advances once per substep and picks the
  axis order. The stage rebuilds its pooled buffers and activated chunks on every run from the checkpointed state. A
  restored world therefore sweeps exactly as the original run did.

A transfer between a container and a voxel records both sides. The voxel side is a `SetVoxelMixtureOperation`. The
container side is a `SetGasMixtureOperation`. Neither operation carries chunk fields. A mixture write that leaves no
gas resets the `ClearOnVacuum` fields of the voxel or cell. Replay of either operation does the same when no recorded
amount is positive, so it reaches the same field values. A custom solver must not depend on uncheckpointed closure
state if its result needs to replay deterministically.

Store persistent per-chunk solver state in a `ChunkField<T>` registered with
`ChunkField<T>.Register(key, rollback: true)`. Numos then captures and restores it automatically. A rollback field
needs a stable key and elements that contain no managed references. To save it in a replay file, the element type must
also be a primitive or an enum (see "Rollback chunk fields in the file").

Reach the field through `context.Chunks(simulation)` on each callback, because restore replaces the owning chunks. Do
not keep the arrays. See §12.3 of the [technical documentation](atmospherics_technical_documentation.md) for the full
API.

Numos hashes captured fields in ordinal key order, independent of registration and allocation order. Each field also has
a process-local slot index inside every chunk. Numos never persists, hashes, or orders by slot. Two processes that
registered fields in different orders still produce identical checkpoint contents and hashes.

Values use the exact element representation, including floating-point bits and custom struct padding. Compatible solvers
need matching types, layout, and runtime byte order. Host code reads a field through `AtmosSimulation.TryGetChunkField`,
which never allocates storage. It writes a rollback field through `SetChunkData`, `WriteChunkData`, or `FillChunkData`
on `AtmosSimulation`, and those writes are recorded (see "Write chunk data from host code"). A write through
`AtmosSimulation.Dangerous().GetChunkField` bypasses recording. Use that view only to seed state before the starting
checkpoint. Creating a rollback field's storage changes the next checkpoint and state hash.

Numos cannot see a write through a Dangerous array, but it can see the array handed out. While a world records,
`Dangerous().GetChunkField` counts each array it hands to host code outside a tick.
`AtmosWorld.UnrecordedAccessCount` reports the count since `StartRecording`, and
`AtmosWorldRecording.UnrecordedAccessCount` keeps the value from the capture. A nonzero count means replay may not
match the original run. A read-only use also counts, and access from a solver callback does not. The count is not part
of the archive, so a recording loaded from a file reports 0.

## Solver state is checkpointed and recorded

A class solver can keep state in its own fields. Make the class `partial`. Mark the fields `[NumosSerialize]`. Numos
then treats them like any other world state:

```csharp
public sealed partial class FireSolver : IAtmosWorldSolver
{
    [NumosSerialize] public float IgnitionTemperature = 600f; // kelvins, a setting the host can change
    [NumosSerialize] private int _ticksSinceSpread;           // state the solver updates itself
    [NumosScratch] private readonly List<int> _scratch = [];  // not serialized, cleared on restore

    public void Solve(AtmosWorldSolverContext context) { /* ... */ }
}
```

The marked members behave as follows:

- `CaptureCheckpoint` writes each stateful solver's marked members into `AtmosWorldCheckpoint.SolverStates`. Restore
  writes them back into the registered instance, or into the catalog instance it just added, before the topology
  selectors and any `OnRestored` hook run. `OnRestored` therefore sees the restored values. Restore resets
  `[NumosScratch]` members before `OnRestored` and leaves other unmarked fields alone. `OnRestored` resets those.
- The world state hash and the `.numos` checkpoint section include the entries.
- Numos records host edits. Setting `fire.IgnitionTemperature = 650f` between ticks while recording produces a
  `SetAtmosWorldSolverStateOperation` with the new state of the solver. Replay applies it at the same position.
- Solver edits are derived. Whatever `Solve` does to `_ticksSinceSpread` is regular solver work. Replay recomputes it,
  so Numos never records it.

The generated reader skips field ids it does not know. It leaves members missing from the payload at their current
value.

The reader writes into the existing instance. It clears and refills a `List<T>`, `HashSet<T>`, `SortedSet<T>`,
`Dictionary<TKey, TValue>`, or `SortedDictionary<TKey, TValue>` that the solver already holds, and it assigns every
other member. A sorted collection keeps its comparer, so its order survives the refill. A marked member must be
assignable unless it is a non-nullable collection of one of those types. Any other `readonly` field, get-only
property, or `init` property gives `NUMOSSTATE020`.

Restore is strict about which solvers have state. The checkpoint must hold an entry for exactly the stateful class
solvers the world has once the checkpoint's layout is installed, in pipeline order. Two cases raise an
`ArgumentException`. One is an entry for a solver that is missing, registered as a delegate, or registered as a class
without marked members. The other is a stateful solver with no entry. In either case, the restore would drop state
or keep state from before the restore. Replay would then diverge from the history of the checkpoint.

### Schema fingerprints flag state saved with another shape

A mod that renames a marked field or changes its type still restores its old checkpoints, because the reader skips
unknown fields. The restored solver then lacks state it used to have, and replay can drift with no error. To make that
visible, each solver state and component entry stores the schema fingerprint of the type that wrote it.

The generator computes the fingerprint from the wire name and codec shape of every marked member
(`INumosStateSchema` has the exact rule). A C# rename that keeps the wire name with `[NumosSerialize("OldName")]` keeps
the fingerprint, and so does a new member order. A base class shares the derived class's wire object, so a change in a
base class's members changes the derived class's fingerprint.

A nested `[NumosSerialize]` type is part of its parent's schema too, because the parent's payload holds the nested
type's fields. The parent's fingerprint folds in the fingerprint of each nested type it holds, at any depth and through
any list, set, dictionary, or nullable wrapper. A new field on a reading type inside a solver's `List<Reading>`
therefore flags the solver's saved entries. The nested type's name stays out, so renaming the type keeps the value. A
type that holds itself, such as a tree node with a list of child nodes, folds a fixed value where it repeats.

The generator folds the nested types of its own project at build time. It reads a nested type from another assembly
each time Numos asks for the fingerprint. A mod can update that assembly without a rebuild of the parent.

Restore compares each stored fingerprint with the fingerprint of the receiving type. A difference does not fail the
restore by default. The overload that takes an `AtmosSchemaCheck` returns the names that differ:

```csharp
IReadOnlyList<string> changed = world.RestoreCheckpoint(checkpoint, AtmosSchemaCheck.Tolerant);
// ["my-mod/fire"]: the saved state of the fire solver has another shape than FireSolver has now.

world.RestoreCheckpoint(checkpoint, AtmosSchemaCheck.Strict); // throws InvalidOperationException instead
```

The two options and the replay path behave as follows:

- `Tolerant` applies every entry and returns the solver names in pipeline order, then the component keys. The
  one-argument `RestoreCheckpoint` is tolerant too, but it returns nothing.
- `Strict` throws an `InvalidOperationException` at the first difference. The message names the type and says that
  its saved state has another shape. The world stays as it was.
- `ReplayTo` restores tolerantly. It puts the same list in `AtmosWorldReplayResult.ChangedSchemas`.
- An entry with no stored fingerprint (0) is never reported.

Use the tolerant list to warn that a save came from another version of a mod. Use `Strict` where replay must match
the recording exactly, such as a test or a server that verifies replays.

### Recording at the boundary

Numos cannot see a field assignment, so it compares hashes. While a recording is live, Numos hashes each stateful
solver's marked members at the end of every tick. That hash is the baseline.

At the next boundary Numos hashes again. A changed value means the host edited the solver while it was idle. Numos
then records a `SetAtmosWorldSolverStateOperation` with the new payload and takes the new hash as the baseline.
Several edits in one idle window collapse into one operation. The boundaries are:

- the start of every tick, before pending configuration, topology, dependency injection, or any solver runs
- `CaptureCheckpoint`, and so `ComputeStateHash` and every timeline checkpoint and archive capture
- `StopRecording`, before the stop is applied, which also covers the timeline's first seek
- `CaptureRecording`, unless a tick calls it
- a solver command called between ticks, before the command runs

`StartRecording` and `ResumeRecording` take fresh baselines without recording. An edit made before a recording starts
therefore belongs to its starting state. With no recording live, Numos hashes nothing. `ReplayTo` and branching need no
boundary of their own. Both require recording to be stopped, and stopping is a boundary.

The operation lands at the boundary, after any other operations from the same idle window. It does not land where the
assignment happened. This is equivalent because no external operation except a solver command reads class solver
state:

- Grid operations go straight to chunk storage.
- Configuration changes swap the snapshot.
- Solver enablement flips a flag.
- Simulation and link-set operations change membership and queue topology.
- Topology selectors are the only host code that can run near class solver state. Numos compiles them when pending
  topology applies at the start of a tick, which is after the boundary. It also compiles them during a restore, after
  solver state has been written.

Simulation components follow the same rule. No external operation reads them, and a solver command is a boundary.

A solver command reads and writes its solver's state, and that is safe because the command is a boundary of its own.
Numos records pending edits before the command runs, so replay applies them before it too. After the command returns,
Numos takes fresh baselines. Replay makes the command's own writes when it reruns the command, so they must not come
back as a state edit.

A new operation must keep that true. If its `Apply` needed solver state, it would see the edit at a different point in
replay than it did live.

The cost is two hashes of each stateful solver's marked members per recorded tick. For settings and counters this is
negligible. Three solvers with a few scalars each added about 0.15 µs to a tick and allocated nothing. A solver that
marks a large array hashes all of it twice a tick while recording. Keep bulky per-voxel state in a chunk field
instead. A 64-bit hash finds edits, so Numos would miss a change that hashes the same as the baseline. The world state
hash relies on the same digest.

A large member that only the solver changes, such as a list that grows every tick, can be
`[NumosSerialize(HostEditable = false)]`. The boundary hash skips it, so it costs nothing there. The checkpoint, the
world state hash, and every recorded state payload still hold it. The host must then change it only through a solver
command, which replay runs again. A direct edit between ticks would not be recorded. A Debug build of Numos hashes
such members at each boundary anyway and throws `InvalidOperationException` naming the member when one changed.

### Simulation components are per-simulation solver state

A `[SimulationComponent("my-mod/pipes")]` class is restored, hashed, and recorded like the state of a class solver,
with one instance per simulation and key. A stage reaches it with `context.Get<T>(simulation)`, and host code with
`simulation.GetComponent<T>()`. The rules that differ from solver state come from the fact that a component can come
and go:

- Each grid checkpoint's `SimulationComponents` list holds one entry per component the simulation holds: key,
  payload, and schema fingerprint. Entries are in ordinal key order, so two simulations that hold the same components
  hash the same. `AtmosWorldCheckpoint.SimulationComponents` lists the entries of every grid with its simulation.
- Restore validates every entry first. An unknown key fails the restore with an `ArgumentException` that names the key
  and points at `NumosModule.EnsureRegistered()`. In the phase that can fail, Numos restores an existing instance in
  place, creates a missing one from `SimulationComponentCatalog`, and drops one the checkpoint lacks. A later failure
  writes the earlier state back into each instance it restored. After the restore, Numos resets each component's
  `[NumosScratch]` members, before any solver's `OnRestored`.
- A host edit becomes a `SetAtmosSimulationComponentStateOperation` at the next boundary. A component the host
  creates has no baseline, so the boundary records its whole state the same way. `RemoveComponent` records a
  `RemoveAtmosSimulationComponentOperation` at once, unless the component was created since the last boundary. No
  operation for it is in the recording yet, so replay never sees it.
- A component that a stage or a solver command creates or changes is derived. Numos takes its baseline when the tick
  or the command ends.
- Destroying a simulation drops its components. `AtmosSimulation.RestoreCheckpoint` restores them with the same
  rules and the same two phases. The restore keeps the world's tick and stage schedules, so a component whose stage
  counts ticks continues from the restored count.

## Restore validates the receiving world

`AtmosWorld.RestoreCheckpoint` replaces state only in a compatible, idle world. It validates the checkpoint format, the
gas registry, and the solver pipeline's stages. For each simulation it validates the identity, the fixed chunk
dimensions, and the unique chunk positions.

A host stage name is a promise from the host that the receiving world has the same deterministic implementation.
World services are part of that promise. Restore leaves whatever the host registered in place, so a service whose
answers feed simulation state must behave the same in the receiving world.

Each checkpoint entry is a catalog stage, which the world created from an `AtmosSolverCatalog` entry, or a host stage,
which the host registered with `Register`. The built-in stages are catalog stages. Numos can create every catalog stage
by name, so restore installs the checkpoint's whole layout (order, enabled flags, and intervals). A checkpoint stores
that stage list and not the `AtmosSolverLayout` that the world started with, so a restore never reads
`AtmosSolverLayoutCatalog`. A legacy archive therefore restores into a world that starts on the Euler stages, and the
world runs the legacy stages afterwards. Restore matches the stages by name, so their order can differ:

- A world stage with the name of an entry must have the entry's kind, because the layout keeps it.
- A catalog entry stores the full name of its solver class (`Type.FullName`). The world's stage, or the catalog entry
  when the world lacks the stage, must have that class and the entry's neighbor-selection key. Numos adds a missing
  stage with the world's kept instance when the world had the stage before, and a new instance otherwise. Numos reads
  its constructor state with the checkpoint's gas registry.
- A renamed or moved solver class therefore breaks the restore of every saved archive that holds its stage. The
  descriptor rejects a generic solver class, because its full name holds the assembly versions of its type arguments.
- A host entry needs a registered host stage with the same neighbor-selection key. Numos cannot create one.
- The message of a missing stage lists every host stage the world lacks and every catalog name the catalog lacks.
- Numos removes a catalog stage that only the world has. The world keeps its instance.
- A host stage that only the world has fails the restore. Only `Unregister` removes such a stage.

Each failure is an `ArgumentException`. Numos validates everything it can before it changes anything, including the
framing of each solver state payload. The restore then runs in two phases, so a restore that fails before
`OnRestored()` leaves the world as it was.

The first phase does all the work that can fail. Numos materializes the replacement chunk storage of every simulation
and the new mixture pool pages. It builds the simulations that the checkpoint adds, but does not register them yet. It
then adopts the checkpoint's tick rate and solver layout, which adds and removes catalog stages. It writes solver
state back and compiles the explicit topology.

These steps run host code (catalog solver constructors, `[NumosSerialize]` setters, and neighbor selection
predicates). The setters write into the live solver objects, and the selectors must see the restored solver state, so
neither can run on a copy. If anything in this phase throws, Numos puts the previous rate, layout, stage instances,
and solver state back. It then releases the new storage, disposes the new simulations, and rethrows. The world keeps
every catalog instance it created, so the rollback puts the same objects back.

The second phase runs no host code. Numos disposes the simulations that the checkpoint lacks and registers the new
ones. It applies the checkpoint's configuration once and swaps the prepared storage and topology in. Restore keeps
existing simulation objects and host integrations, clears transient solver state, and resets profiling data. Until the
swap, a restore holds the old and the new storage at the same time.

Last, restore visits every `IAtmosWorldSolver` in the pipeline, enabled or not. It resets the solver's `[NumosScratch]`
members and then calls `OnRestored()`. The hook therefore sees time, configuration, and topology already restored. A
hook that throws does not stop the pass, so each later solver still resets its transient state. The exception then
propagates with the restored state already in place. When two or more hooks throw, the caller gets one
`AggregateException` in pipeline order.

Address-only `AtmosChunkHandle` values can still identify the same chunk positions after restore. Voxel mixture objects
are bound to a chunk generation and become stale, so reacquire them from the simulation.

A `GasMixture` handle names a pool slot and a generation. It stays valid when the restored pool holds that same
allocation, and it is stale otherwise. A disposed handle stays disposed, and a handle never moves to another world. To
reach a mixture after a restore, a load, or a replay, save `GasMixture.Id` and call
`world.TryGetGasMixture(id, out var mixture)`. `world.GetGasMixtureIds()` lists every live mixture in slot order.
Chunk presentation versions and the collection revision also change, which tells renderers to refresh their copies.

## How replay applies operations

`ReplayTo` validates the history before it changes state. The operation batch must have a strictly increasing sequence
and a nondecreasing tick. It must contain every sequence between the checkpoint and the target. The target cannot omit
an operation that happened before its tick. Numos skips entries that the checkpoint already incorporates.

After validation, replay follows this order:

1. Restore the starting checkpoint, including solver state and the `OnRestored()` calls. Class solvers then start the
   first replayed tick with their checkpointed state and clean scratch.
2. Run `Tick()` until the completed tick stamped on the next operation. Each replayed tick injects stale
   `[SolverDependency]` solvers first, the same as a live tick, so a missing dependency surfaces here.
3. Apply that operation and advance the incorporated sequence.
4. Repeat until the target sequence is incorporated, then run ticks up to the target tick.

If an operation, a solver, or dependency injection throws, Numos restores the world state from before the `ReplayTo`
call (calling `OnRestored()` again) and propagates the exception. Each catalog stage comes back with the same
instance. Numos cannot undo side effects in host code. If that restore throws too, the caller gets an
`AggregateException` that holds the replay failure first and the restore failure second. A hook that throws on every
restore causes this, because the rollback calls it again.

A replay keeps each catalog stage's instance, so a reference from `Add<T>` stays valid. The restore of the starting
checkpoint removes a stage that the checkpoint lacks, and the world keeps its instance. A recorded layout operation that
adds the stage again puts that instance back with its constructor state, as `Add<T>` does after a removal.

Each catalog stage that a layout inserts gets its scratch reset and `OnRestored()`, whether the instance is new or kept.
The live `Add<T>` and a replay in the same or a new world therefore make the same hook calls. This is true for each
stage that a layout operation inserts. The restore at the start of a replay calls the hook on its own.

`OnRestored()` resets the solver's own transient state and must not change world state. Each `world.Solvers` call that
changes the layout, including `SetEnabled`, `Register` and `Unregister`, throws `InvalidOperationException` from the
hook. The restore at the start of a replay calls the hooks where the live run did not, so a change from a hook would
leave the replay on a different layout. A call that names no stage or changes nothing returns as usual. Numos reads
the constructor state with the gas registry in effect at the insert. A kept instance and a new one therefore fail or
succeed together.

A custom solver that drives damage, audio, spawning, telemetry, or similar host effects emits events through
`context.Emit` (see "Tell the host about something" in `using.md`). Replayed ticks deliver only to `Always`
subscriptions, with `IsReplay` set, so a replay or a timeline seek does not repeat the effects. Events are not
recorded or checkpointed. A handler that changes the world on a live tick records an ordinary operation after that
tick. The solver must still perform the same Numos mutations on every run:

```csharp
world.Solvers.Register("life-support-v1", context =>
{
    RunDeterministicAtmosLogic(context);
    context.Emit(new LifeSupportReport(context.TickCount));
});

world.Events.Subscribe((in LifeSupportReport report) => EmitHostEffects(report));
```

For an effect that does not fit an event, read `world.IsReplaying` (or `simulation.IsReplaying`, which reads the same
flag) and skip the effect while it is set.

A catalog solver (an `[AtmosSolver]` class) can be added and removed while recording. Numos records the change as a
solver layout operation, and replay adds or removes the stage from the catalog by name. Numos rejects registering,
removing, or resetting a stage that `Register` added while recording or replaying. Numos cannot recreate a host
delegate or instance from a name, so a replay could not reproduce the change. See
[Change the solver layout while recording](#change-the-solver-layout-while-recording).

World services follow the same rule. A solver that resolved a different service halfway through a recording would not
replay the same way. Numos therefore also rejects `world.Services.Register` and `Unregister` then.

## Why regenerated ticks can match

Replay needs the same starting state, external operations, configuration, and solver definition to produce the same next
state. Numos fixes the order wherever concurrent scheduling could otherwise become observable:

- Solver stages run in their configured pipeline order.
- Each tick receives chunks ordered by grid X, then Y, then Z.
- `vacuum-cleanup` classifies the whole pressure field before it writes. Tiling therefore cannot change its result.
- Advection runs ordered phases. A voxel tile owns both its delta accumulation and its persistent voxel writes, and
  shared values are gathered in fixed source and gas order.
- Euler sweeps are independent of worker count and tiling. Each pencil writes only its own cells and reduction slot,
  and the two chunks that share a face solve it from the same bits.
- Work inside separate chunks can run in parallel because each chunk owns its local state.
- Thermal boundary work is collected and sorted before a single-threaded application step. Cross-chunk gas flow
  computes and applies transfers in parallel. Before any of those writes happen, one thread reserves each source
  chunk's disjoint write range within a target's batch, in canonical source order.
- Reaction factors use stable ordinal gas-name and parameter order instead of parallel completion order.

The kernel keeps native floating-point operations. These ordering rules therefore do not certify bitwise identity across
every runtime and CPU architecture.

Custom solvers carry the same responsibility. A stable name must refer to the same implementation. The solver's Numos
result must depend only on checkpointed state and deterministic host inputs.

For a late authoritative operation, the host merges the operation into a complete ordered batch. It chooses a checkpoint
before that operation and calls `ReplayTo` with the current authoritative target. A state hash at a known position then
confirms convergence. This rolls back the Numos world only. The host must separately reconcile gameplay state and any
effects that already escaped the simulation.

## Inspect and branch with `AtmosWorldReplayTimeline`

`AtmosWorldReplayTimeline` adds checkpoint retention and seek behavior, and it does not depend on the Viewer. It adopts
an existing world recording or starts one, and it captures the initial state. It takes another checkpoint whenever
`ObserveLiveState()` sees that the configured spacing has elapsed in simulated time. The default spacing is 2.5 s at
any tick rate.

```csharp
var timeline = new AtmosWorldReplayTimeline(world, checkpointSpacingSeconds: 2.5);

world.Update(elapsedSeconds);
timeline.ObserveLiveState(); // Call after each live host-loop update.

timeline.SeekTick(120);      // Inspect the boundary before operations stamped after tick 120.
timeline.ReturnToHead();     // Restore the preserved future and resume its recording.

timeline.SeekPosition(exactPosition);
timeline.SimulateFromHere(); // Discard the later future and record a new continuation.
```

The host must serialize timeline calls with its world loop. It must also disable external mutations while
`IsInspecting` is true. The controller is not an independently synchronized scheduler.

The controller retains checkpoints and operation history for its lifetime, so memory grows with the recorded world and
session length. Reading `Operations` while live copies the recorded history again whenever new operations arrive after
the last read.

`SeekTick` selects a completed-tick boundary before operations stamped after that tick. Operations already present in
the timeline's initial checkpoint stay incorporated at its start tick. Use `SeekPosition` when a UI or debugger must
select the state after a particular operation at that same tick.

A seek normally restores the last retained checkpoint not after the target and replays from there. A seek onto a
retained checkpoint restores it and replays nothing. While `IsInspecting` is true, a forward seek continues from the
current state if no retained checkpoint lies between the current position and the target. Stepping forward one
tick therefore costs one simulated tick.

The first seek stops recording and preserves the live head. `ReturnToHead()` restores that checkpoint and resumes the
same recording. `SimulateFromHere()` destroys the controller's in-memory future. It removes later operations and
checkpoints, makes the selected state the new head, and resumes recording there.

The Viewer uses this controller for its dockable Timeline panel. Seeking pauses live advancement, disables mutation and
configuration controls, and refreshes restored presentation state. Checkpoint markers show each retained checkpoint's
state hash. After a seek, the panel shows the `IsVerified` result.

`IsVerified` is true when the world sits on a retained state: the start, a retained checkpoint, or the head. It is
null between checkpoints. A seek onto a checkpoint compares the restored state with that checkpoint's own hash, so
the check only catches a broken restore. No seek replays onto a stored hash, so the timeline does not detect a replay
that diverges. To check a replay, record a hash trail. `ReplayTo` then checks each trail entry (see
[Record a hash trail to find the first divergent tick](#record-a-hash-trail-to-find-the-first-divergent-tick)).

## State hashes detect divergence

`world.ComputeStateHash()` captures a coherent checkpoint. It returns the exact timeline position with an XxHash3 64-bit
digest. `AtmosWorldCheckpoint.ComputeStateHash()` gives the same result without access to a live world. The hash is a
fast regression and replay check. It is not a cryptographic authenticity mechanism.

The canonical encoding covers the format version, timeline position, topology version, and normalized configuration. It
also covers solver identities, enable flags, solver state, simulation registry generations, link-set slots, every
simulation's grid, and the gas mixture pool (pages, cell volumes, slot generations, and allocation flags).
`AtmosSimulationCheckpoint.ComputeStateHash()` returns the digest of one grid. That digest is a plain `ulong` over the
grid's format version, compatibility version, dimensions, and chunk continuation data. It has no timeline position.
Numos sorts chunks by X, then Y, then Z. It preserves gas-channel order because the order can affect floating-point
reductions.

The hash input is the wire encoding. Every checkpoint type is generated, and its walker writes into either a
`StateBinarySink` for bytes or a `StateHashSink` for the hash. The hash sink sees what the binary sink writes, except
the field and object lengths, which follow from the content. A loaded checkpoint lacks the solver type, so it cannot
walk a solver state payload. Numos hashes that payload as an opaque byte field, length included. A hand-written solver
configuration has no wire format and contributes its own `ComputeStateHash()` instead. The encoding follows these
rules:

- Integers are little-endian at their own width.
- Floats are their raw IEEE 754 bits.
- A nullable value is a presence byte followed by the value.
- A string is an `int32` UTF-8 byte length followed by the bytes.

The world hash starts with the format version. It leaves out the archive's initial and head hashes, which the file keeps
outside the checkpoint payload.

The hash excludes profiling data, unused pooled storage, delegates, object identities, and presentation generations. The
digest is not a serialized checkpoint format. Matching hashes show only that the states covered by this contract match.

The test suite covers these cases:

- concurrent capture
- cross-chunk flow
- multiple gases
- configuration and registry changes
- sleep and wake state
- topology replacement
- mixture transfers
- exact same-tick sequences
- custom solvers
- late inputs
- invalid histories
- repeated backward and forward reconstruction

Run the determinism tests on a new runtime or instruction-set architecture before you claim bitwise compatibility
there. Investigate the first divergent position before you change a golden value.

### Record a hash trail to find the first divergent tick

A head hash only says that a replay went wrong somewhere in a long recording. A hash trail narrows that to an interval.
Start the recording with a hash interval, and the world takes `ComputeStateHash()` at regular ticks while it records:

```csharp
AtmosWorldCheckpoint start = world.CaptureCheckpoint();
world.StartRecording(new AtmosRecordingOptions { HashInterval = 20 });
// ... tick and edit as usual ...
AtmosWorldRecording recording = world.StopRecording();

world.ReplayTo(start, recording);
```

With an interval of `n`, the world hashes at the end of every tick whose distance from the recording start is a
multiple of `n`. Each entry in `AtmosWorldRecording.Hashes` is an ordinary positioned world hash. It is taken before
any operation recorded after that tick. Each entry costs one checkpoint capture, so a large world needs a longer
interval. The trail changes nothing that gets recorded. The capture skips the solver-state boundary, because no host
edit can be pending at the end of a tick.

`ReplayTo(start, recording)` replays through `recording.Head`. After each replayed tick that has a trail entry, it
compares the hashes. On the first mismatch it restores the pre-call state and throws `AtmosReplayDivergedException`.
The exception's `Position` is the first trail position after the divergence, so the divergence lies between it and
the previous entry. Replay to that position with `ReplayTo(start, operations, target)`, which never checks a trail.
Then compare the state with a checkpoint from the original run.

`ResumeRecording` keeps the interval and the trail. `StartRecording` starts an empty trail. The parameterless
`StartRecording()` and an interval of 0 record no hashes. An `AtmosWorldReplayTimeline` created with recording options
carries the trail into the archives it captures. A branch from `SimulateFromHere` keeps the entries up to the branch
position. Its new recording counts hash ticks from the branch position.

## Find where two states differ

Two different hashes say only that two states differ. `AtmosWorldCheckpoint.Diff(other)` says where. It returns one
`AtmosStateDifference` per place, with a path and a detail. The left value comes first:

```text
Position / Tick: 0 vs 1
Config / VoxelVolume: 1 vs 2
Config / SolverConfigurations / numos/euler-flow / CourantNumber: 0.5 vs 0.4
SolverStates / my-mod/fire / SpreadRate: 1056964608 vs 1061158912 as int32, 0.5 vs 0.75 as float32
Simulations / 0 / Chunks / (1,0,0) / Temperatures[412]: 300 vs 301.5; 17 of 4096 elements differ
Simulations / 0 / Chunks / (1,0,0): present only on the right
```

The list is empty exactly when the two state hashes are equal. The diff drives the generated state walker that the
hash uses, with a sink that records the structure instead of hashing it. It therefore covers every hashed field,
including fields added later. Simulations, chunks, solvers, solver states, solver configurations, and rollback chunk
fields match by identity (simulation index, grid position, name, or key). One extra chunk is then one entry, and the
chunks after it still line up. Everything else compares by position. A differing array is one entry, at its first
differing element.

Generated module initializers register each field's wire name, and a field with no registered name prints as `#id`. A
solver state payload is opaque without the solver type. Its fields print as bytes, and a 4-byte or 8-byte field also
prints as an integer and a float. Floats print in round-trip form. When two floats print the same or compare equal
(`0` and `-0`, NaN payloads), the detail adds the raw bits.

To investigate a divergence, find the first position whose hashes differ. Capture the expected and the replayed
checkpoint at that position and diff them. `maxDifferences` (64 by default) caps the list. The diff copies both
states, so keep it off the tick path.

## Keep new state inside the replay contract

Any value that can change a later tick belongs in the checkpoint, or Numos must rebuild it deterministically from
captured state. This includes caches and ordering data as well as physical fields. Transient queues, delegates, and
presentation caches stay out.

When you add a public mutation, decide whether it represents an external cause. If it does, take four steps:

- Give it a canonical operation payload.
- Record it under the same state transaction as the mutation.
- Define its no-op behavior.
- Add coverage for replay to an exact position.

Writes through a `Numos.API.Dangerous` chunk-field array bypass recording and invalidate the guarantee. The exceptions
are deterministic solver work, writes inside a solver command (replay repeats the command), and writes followed by a new
authoritative checkpoint.

The replay benchmark shows checkpoint-copy costs and the effect of checkpoint spacing:

```bash
dotnet run --project benchmarks/Numos.Replay.Benchmarks -c Release
dotnet run --project benchmarks/Numos.Replay.Benchmarks -c Release -- --quick
```

### Edit a box of voxels with one operation

A per-voxel call records one operation each. A tool that fills a region of 400000 voxels would then record millions
of operations, and the `.numos` file would grow to hundreds of megabytes. `AtmosSimulation.EditVoxelBox` records one
`EditVoxelBoxOperation` (opcode 14) for the whole box instead.

The box uses global voxel coordinates, so it can span many chunks. Voxels in chunks that do not exist are skipped, and
the edit never creates a chunk. Inside each chunk the kernel applies the selected parts in a fixed order:
classification, blocked faces, permeability, gas removal, voxel temperature, gas injection. The live call and the replay
run the same kernel code, so both give the same state hash.

With `GasDisplacement.Delete`, the result equals the same edit made with per-voxel calls. Two differences are
deliberate. Blocked faces, permeability and gas removal skip solid and void voxels, where the per-voxel calls throw.
`AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped` counts the voxels that the blocked-faces and permeability parts
skipped, each voxel once. The kernel also wakes a chunk once and only when a per-voxel call would have woken it.

With `GasDisplacement.Displace` and a solid classification, the kernel gathers the gas of every air voxel in the box
before it changes any chunk. It deposits the gas into the voxels around the box after every part of every chunk has
run. No box voxel receives gas, so per-voxel calls would give a different result.

The operation holds the corner voxels, a parts mask, the classification, and the displacement (one byte, only when
`AtmosVoxelBoxParts.Classification` is selected). It also holds the blocked-face mask (one byte), the permeability
(one float), the two temperatures, and a gas list. The reader takes `Delete` when the displacement byte is absent, and
it rejects an unknown value with `InvalidDataException`. The mask byte and the permeability are on the wire even when
their parts are not selected. The permeability is then zero, and the reader checks it only when its part
(`AtmosVoxelBoxParts.Permeability`, value 32) is selected. A hand-written codec pair writes the list, because the
generator cannot encode a variable-length field. Numos validates the whole edit before it changes state, so an invalid
edit throws and records nothing.

Numos adds opcodes without a checkpoint or file format bump, because a checkpoint holds the same fields as before. A
reader that predates an opcode rejects a file that contains it.

### Use standalone gas mixtures

A canister (`GasMixture`) lives in the world's mixture pool, so it is world state. The pool hands out the lowest free
slot, which makes slot numbers a pure function of the call sequence. Replay can therefore recreate every slot and
generation exactly, so a saved `GasMixtureId` names the same mixture in the replayed world.

The world records four operations:

| Opcode | Operation                       | Recorded when                                                           |
|--------|---------------------------------|-------------------------------------------------------------------------|
| 10     | `CreateGasMixtureOperation`     | `CreateGasMixture`, `Remove`, `RemoveRatio`, `RemoveVolume`, or `Clone`  |
| 11     | `ReleaseGasMixtureOperation`    | `Dispose` frees a live slot                                             |
| 12     | `SetGasMixtureVolumeOperation`  | The `Volume` setter succeeds                                            |
| 13     | `SetGasMixtureOperation`        | Any other content change, with the cell's resolved final state          |

`SetGasMixtureOperation` holds the temperature and the cached pressure and heat capacity. It also holds the amount of
every channel of the cell's pool page in page order, zero amounts included. Replay writes those values exactly and
creates channels in the recorded order, because channel order is part of the state hash. A hand-written codec pair
writes the gas list. Replay of a create operation throws `InvalidOperationException` when the pool returns a
different slot or generation, because that means the replay has diverged.

A compound call records its steps in application order. `voxel.RemoveRatio()` records the new mixture's creation, the
new mixture's content, and then the voxel's `SetVoxelMixtureOperation`. Numos validates the whole call before it
allocates, so a failed call allocates nothing.

Reactions and phase change in the pool run inside the tick, so they are not recorded. Numos also skips recording for a
mixture call made from a solver during a tick. A solver cannot create, release, or remove from a mixture, because those
calls allocate. A host that forgets to dispose a mixture keeps its slot until a restore drops it or the world is
disposed. The pool has no finalizer to free it.

### Ignite a voxel

`IgniteVoxel` is an extension on `AtmosSimulation` in `Numos.Solvers.GasReactions`. It records three operations: a
`WakeChunkOperation` (opcode 9), then a `WriteChunkFieldOperation` (opcode 17) for each of
`ReactionIgnition.SourceTemperature` and `ReactionIgnition.SourceVolume`. Each write holds the merged value, the hotter
and the larger of the new source and one already waiting in the voxel. Replay applies the three in order before the
next tick, so it reaches the same state. A solid or void voxel records nothing. The source lasts until the next
`gas-reactions` pass, which at the default schedule can be up to 50 ms later.

### Classify voxels

`SetChunkClassification`, `SetChunkBoundaryClassification`, and `SetVoxelClassification` record
`SetChunkClassificationOperation` (opcode 4), `SetChunkBoundaryClassificationOperation` (opcode 5), and
`SetVoxelClassificationOperation` (opcode 6). Each holds the chunk position, the voxel index for opcode 6, the
classification, and a `GasDisplacement` byte. The reader rejects an unknown displacement with `InvalidDataException`.
A displacement reads only the state before the edit, and the edit runs between ticks. Replay therefore reruns it from
the recorded byte, with no record of where the gas went. The receivers and their shares are in
[the technical documentation](atmospherics_technical_documentation.md#331-displacing-gas-when-air-turns-solid).

The overload of `SetVoxelClassification` that takes a list of `AtmosCellRef` records one
`SetVoxelSetClassificationOperation` (opcode 21) for the whole set. Its payload is the classification, the
displacement byte, and a chunk count. Each chunk then writes its position, a voxel count, and its voxel indices as
`uint16` values. Chunks are in ascending `Int3.CompareXYZ` order and indices ascend within a chunk. The kernel sorts the
list and drops repeats before it records, and the codec rejects any other order, so a set has one encoding.

A set spans at most 1,000,000 chunks. The kernel and the writer reject a larger set with `ArgumentException`, and the
reader treats a larger count as corrupt. Replay gathers the displaced gas of the whole set once, as the live call does.

### Block the faces of a voxel

`AtmosSimulation.SetVoxelBlockedFaces` records one `SetVoxelBlockedFacesOperation` (opcode 19), also when the mask does
not change. The mask is one byte on the wire, and a reader rejects a byte with bit 6 or 7 set. Only air voxels carry a
mask, so the call throws `InvalidOperationException` on a solid or void voxel and records nothing. A classification
edit that makes a voxel solid or void resets its mask in the same recorded operation. Replay therefore needs no extra
operation for it.

### Set the permeability of a voxel

`AtmosSimulation.SetVoxelPermeability` records one `SetVoxelPermeabilityOperation` (opcode 20), also when the value
does not change. The generated codec writes the permeability as a float. The reader accepts any float, and replay of an
invalid value throws `ArgumentOutOfRangeException`, as the live call does. The live call checks the value and the
classification before it records, so a recording made through the API never holds an invalid value. The reset rule is
the same as for the mask: a classification edit that makes a voxel solid or void sets its permeability back to 1.

### Change the gas volume of a voxel

`AtmosSimulation.ChangeVoxelGasVolume`, `SetVoxelGasVolume`, and `ResetVoxelGasVolume` record one
`SetVoxelOccupiedVolumeOperation` (opcode 22). Its payload is the chunk position, the voxel index, the host occupied
volume that the call requested as a float, and the `GasVolumeMode` as one byte. The reader rejects an unknown mode with
`InvalidDataException`. The three calls differ only in how they compute the request, so one opcode covers them.

The request is the value before the floor clamp. Replay clamps it again and reruns the mode, so a `Displace` gathers
its receivers from the replayed state, as a displacing classification edit does. A call that leaves the stored value
unchanged records nothing. The calls throw inside a tick, so the host field holds only recorded writes.

### Move occupied volume between two voxels

`AtmosSimulation.MoveVoxelOccupiedVolume` records one `MoveVoxelOccupiedVolumeOperation` (opcode 23). Its payload is
the chunk position and voxel index of the voxel that the object leaves, the same pair for the voxel that it enters, and
the requested volume as a float. Replay clamps the volume again to the host occupied volume of the first voxel and to
the room above the floor in the second, so it moves what the live call moved. A move that applies 0 records nothing.

### Vent gas into a voxel

`AtmosSimulation.VentGasToVoxel` records one `VentGasToVoxelOperation` (opcode 16). It has the same fields as
`AddGasToVoxelOperation`. Replay differs only in the energy rule: the voxel gains the gas's enthalpy.

### Recorded input from a mod

A mod changes Numos state from game code: a player lights a fire, a machine vents gas, a script marks a room as
burning. Replay does not run the game code, so each change has to reach the recording. The grid, world, and mixture
calls already record themselves. Three more paths cover what a mod adds:

- Chunk-data writes store per-voxel values in a `ChunkField<T>`, one recorded operation per call.
- A solver command runs the mod's own logic as one recorded operation. Replay runs the logic again.
- Numos records a host edit of a `[NumosSerialize]` member on a class solver as solver state at the next boundary (see
  [Recording at the boundary](#recording-at-the-boundary)).

A write through a Dangerous chunk-field array takes none of these paths. Numos counts each array handed out in
`UnrecordedAccessCount`, except inside a command.

#### Write chunk data from host code

A mod often keeps per-voxel state in a `ChunkField<T>` and changes it from game code between ticks. A write through a
Dangerous chunk-field array would not replay. Three calls on `AtmosSimulation` write the field and record the write:

```csharp
simulation.SetChunkData(chunk, FireData.BurnCount, 0, 3);
simulation.WriteChunkData(chunk, FireData.Exposure, exposureRow, start: 0);
simulation.FillChunkData(new Int3(0, 0, 0), new Int3(15, 15, 0), FireData.Exposure, 0f);
```

`SetChunkData` and `WriteChunkData` record one `WriteChunkFieldOperation` (opcode 17). `FillChunkData` records one
`FillChunkFieldBoxOperation` (opcode 18) for a box in global voxel coordinates, like `EditVoxelBox`. The fill skips
chunks that do not exist and never creates one. It accepts only per-voxel fields.

Only rollback fields accept these writes. A restore clears a transient field, so a recorded write to one would mean
nothing. Such a call throws `ArgumentException`. An index outside the field's array also throws before anything
changes. A write advances the revision of each chunk it writes, and it never wakes a sleeping chunk. A call from a
solver callback applies and is not recorded, because replay reruns the solver.

Each operation holds the field's key, its element size, and the elements in the byte order of the checkpoint's
chunk-field arrays (each element little-endian). Replay resolves the key in the process-wide field registry. An
unregistered key, a transient field, or a different element size throws `InvalidOperationException` that names the key,
because the replay has no such field. Register the field before the replay, or call the declaring assembly's
`NumosModule.EnsureRegistered()`.

A recorded write to a struct field works in memory. `AtmosWorldReplayArchive.UnsupportedFeatures` lists it, and saving
fails as it does for a struct field in a checkpoint. Hand-written codec pairs write the element bytes, because the
generator cannot encode a byte run.

#### Run mod logic as one recorded solver command

A chunk-data write records the result. A command records the cause. Fire ignition might check a threshold, ignite the
voxel, mark a chunk field, and bump a counter on the solver. As separate calls those are four recorded operations
(three from `IgniteVoxel`, one for the chunk field) and a state edit, and the threshold check never reaches the
recording. A command records one operation, and replay reaches the same result because it runs the same code.

A class solver declares a command as a partial method. The generator writes the method. The author writes the body as
`Apply{Name}`:

```csharp
[AtmosSolver("my-mod/fire", After = NumosStages.Thermodynamics, RunsPerSecond = 20)]
public sealed partial class FireSolver : IAtmosWorldSolver
{
    [NumosSerialize] public float IgnitionTemperature = 600f;
    [NumosSerialize] public int Ignitions;

    [SolverCommand]
    public partial void Ignite(AtmosCellRef cell, float temperature);

    // The world parameter is optional. The generated code passes the world that holds this instance.
    private void ApplyIgnite(AtmosWorld world, AtmosCellRef cell, float temperature)
    {
        if (temperature < IgnitionTemperature || !world.TryGetSimulation(cell.Simulation, out AtmosSimulation? station))
            return;

        // Ordinary host calls. Inside a command they apply but are not recorded on their own.
        station.IgniteVoxel(cell.Chunk, cell.LocalVoxelIndex, temperature, 0.01f);
        station.SetChunkData(cell.Chunk, FireData.Burning, cell.LocalVoxelIndex, true);
        Ignitions++;
    }

    public void Solve(AtmosWorldSolverContext context) { /* ... */ }
}

world.Solvers.Get<FireSolver>().Ignite(cell, 900f); // between ticks: applied, then recorded as one operation
```

`Apply{Name}` takes the command's parameters, optionally after an `AtmosWorld`. The world is not part of the
recording. `AtmosWorldReplayTimeline.Import`, or a restore into a world that never had the stage, creates a catalog
stage from its constructor. That instance has no field that points at a simulation. The world parameter is how its
replayed commands reach the grid.

A call between ticks follows these steps:

1. Numos records pending host edits of `[NumosSerialize]` solver state, as at the start of a tick.
2. Numos takes the world gate and every gate a tick takes. A host call on another thread waits, so it cannot land
   between two of the command's changes.
3. `Apply{Name}` runs. The grid, chunk-data, world, and mixture calls it makes apply without recording. A Dangerous
   chunk-field array handed out here does not count as unrecorded access.
4. When a recording is live, Numos records one `InvokeAtmosSolverCommandOperation` (world opcode 14). If
   `Apply{Name}` threw, Numos records an `InvokeAtmosSolverCommandThrownOperation` (world opcode 17) instead. That
   operation also holds the exception's type name and the world state digest right after the throw.
5. When a recording is live, Numos takes fresh solver-state and component baselines, so the command's field writes
   do not come back as a state edit. Numos then releases the gates, and rethrows when `Apply{Name}` threw.

A throw does not undo the calls that `Apply{Name}` made before it, and Numos cannot roll them back. Once the body
starts, the call is therefore in the recording with its outcome. Replay runs the body again, which repeats the partial
changes. The host still gets the original exception object with its stack trace. A throw before the body starts, from
an unregistered instance or from encoding the arguments, records nothing. Validate before the first change, so a
rejected call changes nothing.

Replay compares the outcome with the recorded one. For a call recorded as thrown, replay checks three things in order:

1. The replayed body throws.
2. The exception has the recorded type name (`Type.FullName`).
3. The world state digest right after the throw matches the recorded digest. An operation without a digest skips
   this check.

The digest catches a body that throws the same type at another point, after more or fewer changes. It comes from a
full checkpoint capture, live and in replay. Thrown commands are rare, so Numos pays that cost on each one. The
capture reads the live solver members and records nothing, so no operation lands ahead of the command.

The capture can fail, for example when a `[NumosSerialize]` getter throws. Numos then records the operation with a
null `StateDigest`, because the body's changes stay applied and replay must repeat them. Replay of that operation
takes no capture, so it cannot catch a throw of the same type at another point.

A body that fails a check, or throws where the recorded call returned, read something that the recording does not hold
(a static field or host state, for example). Replay then restores the state from before `ReplayTo` and throws
`AtmosReplayCommandDivergedException`, as for any other replay failure. The exception names the stage, the wire name,
and the operation's timeline position. `RecordedExceptionType` and `ReplayedExceptionType` give the two exception types,
or `null` for a call that returned. When the two are equal, the digests differ. The inner exception is the one the
replayed body threw, if there is one.

After a throw, Numos takes the capture, records the operation, and takes fresh baselines. Each step runs even when an
earlier one fails. If any of them fails, the host gets an `AggregateException`. It holds the exception from
`Apply{Name}` first, then each failure in the order it occurred. Numos releases the gates either way.

A command called from a solver during a tick runs and records nothing, because replay reruns the solver. A command
called during a replay, from inside another command, or with no recording live also records nothing. A command cannot
tick, update, replay, restore, or dispose the world, change the solver layout, or start, stop, or resume recording.
Replay could not repeat these calls inside the command, so each one throws. A checkpoint captured inside a command pairs
the command's partial changes with the position before it, so a replay from it applies the command twice.

The operation holds the stage name, the command id, and the arguments. The id is `NumosState.FieldId` of the wire name,
which is the method name or the name passed as `[SolverCommand("OldName")]`. Keep the old name there after a rename,
and old recordings still replay. The arguments use the solver-state encoding: one field per parameter, keyed by the
parameter name. Replay skips an argument no parameter names and passes `default` for a parameter the recording lacks.

Gases travel by name and resolve against the world's registry. A hand-written codec pair writes the payload, like
`SetAtmosWorldSolverStateOperation`.

Replay finds the stage by name and calls the generated `IAtmosSolverCommands.InvokeCommand`. The dispatch decodes the
arguments before the body runs. It hands back only an exception that `Apply{Name}` threw, so replay can tell that
exception from a failure to run the command at all. A missing stage, a stage without commands, or an unknown id throws
`InvalidOperationException` with the stage and the command name. A payload that does not decode throws
`InvalidDataException`. Each of these stops the replay, also for a call recorded as thrown, because the body never ran.

The instance must be a stage of a world when the host calls a command, or the call throws. An instance with commands can
be in only one live world, because the command records into the world that holds it. Commands work on catalog stages and
on instances passed to `Register`.

A stage class can derive from a class that has commands of its own. The derived dispatch falls back to the base's for
an id it doesn't know, so a base command replays through a derived instance. A derived command with the id of a base
command is `NUMOSCOMMAND005`.

### Change the solver layout while recording

A tool such as a pipeline editor needs to switch transport models or reorder stages in the middle of a session. Numos
allows this because each catalog stage, the built-in stages included, is a named piece of code that Numos can
recreate. `AtmosWorldSolverPipeline.SetLayout` takes the full ordered list of `(name, enabled, interval)` entries and
records one `SetAtmosWorldSolverLayoutOperation` (opcode 8). An interval of zero keeps the stage's current interval. A
call that changes nothing records nothing. `SetInterval` changes one stage's interval and records the same operation
with every interval filled in. `world.Solvers.Add<T>()` and the removal of a catalog stage record the same operation
with the resulting layout.

The operation stores resolved intervals, never zero. A checkpoint stores them too. A replay or restore therefore keeps
the original schedule even when a later Numos version changes a default interval. For example, an archive from before
`euler-flow` defaulted to 60 runs per second still runs it on every tick.

The same rule applies to the stage list. Vacuum cleanup became its own `vacuum-cleanup` stage. A checkpoint or archive
saved before that change keeps its saved list, with no `vacuum-cleanup`. Replaying it is not guaranteed to match the
original run. The format version did not change.

A catalog stage that the catalog no longer has cannot load. The legacy layout had a `derived-refresh` stage before
`advection`. An archive from a release that had the stage has world checkpoint format 19 or older, so loading it fails
on the format version first. A checkpoint object that lists the stage fails the restore with an `ArgumentException`
that names it. A recorded layout change that names it fails the replay the same way, and the replay puts the world
back. Every commit and every host write keeps the pressure and heat capacity caches current, so no layout needs the
stage.

A layout that names a catalog entry the world lacks adds the stage, and a layout that omits a catalog stage removes it.
The world keeps one instance per catalog name, so a stage that comes back holds the same instance. A replay that needs
a name the catalog lacks fails with an `ArgumentException` that names it.

Stages added with `Register` are different. The checkpoint stores such a stage's name but not its delegate, so a replay
can only reuse a registration that already exists. `SetLayout` therefore requires every such stage in the list and
keeps its instance, topology, and injected dependencies. `Register`, `Unregister` of such a stage, `ResetToDefaults`,
and `ResetToLayout` stay rejected during recording.

The same rule makes restore adopt the checkpoint's layout. Replay applies the operation through the non-recording core
of the pipeline. A host that calls `SetLayout` from inside a solver tick is not recorded, because replay reproduces that
work. A hand-written codec pair writes the entry list, because the generator cannot encode a variable-length field.

### Adding a new replay opcode

The opcode enums live in Numos.CoreSim and Numos.API, so only Numos adds opcodes. A downstream project records its
input through the paths in [Recorded input from a mod](#recorded-input-from-a-mod).

Two operation families follow the same recipe:

- `AtmosOperation`/`AtmosOperationCode` for grid mutations, which a world recording wraps in
  `AtmosWorldSimulationOperation`
- `AtmosWorldOperation`/`AtmosWorldOperationCode` for world-level mutations

Configuration and the solver layout are world state, so they exist only as world operations. Simulation opcodes 1 and
11 used to carry them and stay unassigned. Simulation opcodes 13 and 15 are unassigned too.

1. Add the enum member to `AtmosOperationCode` or `AtmosWorldOperationCode`.
2. Add the operation record deriving from `AtmosOperation` or `AtmosWorldOperation`, with two overrides:

   ```csharp
   public sealed record VentChunkOperation(Int3 Position, Kelvin Temperature) : AtmosOperation
   {
       public override AtmosOperationCode Code => AtmosOperationCode.VentChunk;

       internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
   }
   ```

   `Code` must be a plain enum member like that, because the codec generator reads the opcode from it
   (`NUMOSREPLAYGEN011` otherwise). `Apply` is abstract, so forgetting it fails to compile. World operations take an
   `AtmosWorld` instead.
3. Add the `internal void Apply(VentChunkOperation op)` overload on `AtmosKernel` or `AtmosWorld`. It mutates live
   state when the operation replays.
4. Extend the golden wire-format fixture in `tests/Numos.Serialization.Tests/ReplayWireFormatGoldenTests.cs` to
   exercise the new opcode. Regenerate the pinned base64 constant with the `[Explicit] PrintGoldenBytes` test in the
   same file. `WorldReplay_GoldenBytesDeserializeToTheFullOpcodeSet` checks that the fixture covers every member of both
   enums. Skipping this step fails the suite, not the build.

Most operations need no codec step. `Numos.Replay.Generators` finds every concrete operation type and generates
`WriteOperation`/`ReadOperation` on the family's codec (`AtmosReplayCodec` in Numos.CoreSim, `AtmosWorldReplayCodec` in
Numos.API). It writes fields in primary-constructor order. Primitives and Magnitudo quantity aliases go straight
through `BinaryWriter`.

Any other field type needs a `Write{TypeName}`/`Read{TypeName}` pair on the family's codec or on `AtmosReplayCodec`.
`Int3`, `string`, `VoxelClassification`, `GasDisplacement`, `VoxelFaces`, `AtmosSimulationId`,
`ExplicitLinkSetHandle`, `AtmosConfigSnapshot`, and a nested `AtmosOperation` already have one. A field type without
one fails the build with `NUMOSREPLAYGEN001`.

When the record's shape does not fit (a variable-length list, or a field the reader must check), hand-write
`static void Write{OperationName}(BinaryWriter, TOperation)` and
`static TOperation Read{OperationName}(BinaryReader[, int maxStringBytes])` on the family's codec. The generator then
calls those. A mismatched signature is `NUMOSREPLAYGEN007`. `SetVoxelMixtureOperation`, `CreateAtmosLinkSetOperation`,
`SetAtmosWorldSolverStateOperation`, `InvokeAtmosSolverCommandOperation`, and
`SetAtmosSimulationComponentStateOperation` are the worked examples.

The generator also fails the build for an enum member that no operation returns (`NUMOSREPLAYGEN008`). It fails the
build for two operations that return the same code (`NUMOSREPLAYGEN004`).

## Save portable replay files

A `.numos` file holds one world replay: content kind 2, a complete world checkpoint, and globally ordered world
operations. Kind 1 used to be a single-simulation replay. Readers now reject it with an `InvalidDataException` that says
so. To fix this, re-record through the simulation's world.

Project names and per-simulation display names are file metadata, not deterministic replay state. Viewport layout,
colors, and camera state are presentation preferences, and the file does not store them.

`Numos.Serialization` turns an `AtmosWorldReplayArchive` into a versioned binary stream through
`NumosWorldReplaySerializer`, without opening files. The separate `Numos.Serialization.FileSystem` package adds
`NumosReplayFile.Load` and an atomic `NumosReplayFile.Save`.

```csharp
using Numos.API;
using Numos.CoreSim;
using Numos.Serialization;

AtmosWorldReplayArchive replay = timeline.CaptureReplay();
var metadata = new NumosReplayMetadata(
    "Pressure test",
    DateTimeOffset.UtcNow,
    "MyGame",
    "1.0.0",
    CoreSimBuildInfo.PackageVersion);

using Stream destination = GetHostOwnedStream();
NumosWorldReplaySerializer.Serialize(destination, new NumosWorldReplayDocument(metadata, replay));
```

A `.numos` replay contains a small provenance header, one complete initial world checkpoint, and length-prefixed
semantic opcodes. It stores initial and final state hashes. The Viewer verifies both hashes. After loading, the Viewer
generates scrub checkpoints every 2.5 s of simulated time, so those large acceleration snapshots never enter the file.

The checkpoint section holds the world checkpoint format version (`AtmosWorldCheckpoint.CurrentFormatVersion`) and the
archive's initial and head hashes. It ends with the generated payload of the checkpoint and its length. Each simulation
inside carries the grid format version (`AtmosSimulationCheckpoint.CurrentFormatVersion`). A file from an older layout
fails to load with an unsupported-schema error. Numos does not misread it. The version history above lists the layout
changes.

A recording with a hash trail adds an optional fourth section after the operations. The section holds the hash count,
then each hash's tick, operation sequence, and digest. The serializer writes it only when the trail is not empty, so a
file without a trail keeps its exact bytes. A reader that does not know the section skips it and loads the file
without the trail. The current reader rejects a trail whose positions do not match the recorded ticks and operations.

A document with simulation names adds an optional section 5 after the operations and the hash trail. The section holds
a count, then each simulation's index, generation, and name, in ascending id order. The names come from
`NumosWorldReplayDocument.SimulationNames`. They are display labels, so they never enter a checkpoint or a state hash. A
key can name a simulation that the recording creates later.

The serializer writes the section only when the dictionary has an entry, so a file without names keeps its exact
bytes. A reader that does not know the section skips it. The current reader rejects an invalid id, an id out of
order, and a repeated id.

Viewer branch graphs are session state. Saving writes the selected branch, either through its preserved head or through
the current inspection position. Save branches individually when more than one future must survive closing the project.

Saving or loading rejects two things: rollback chunk fields whose element type is not portable (see below), and
hand-written solver configurations. The format has no encoding for them. The built-in `EulerFlowConfig`,
`GasTransportConfig`, `ThermalConfig`, and `GasReactionConfig` all carry `[NumosSerialize]` members, so a world with
any of them is portable.

World solvers are saved by name, with their `[NumosSerialize]` state. A file with only catalog stages loads anywhere
that has the same catalog. `AtmosWorldReplayArchive.RequiredSolvers` lists every stage name that replaying the file
needs, the built-in stages included, from the initial checkpoint and from recorded layout operations.
`AtmosWorldReplayTimeline.Import`, which the Viewer uses, accepts the file when the solver catalog holds every one of
them, and the restore creates them. Load the declaring assembly, or call its `NumosModule.EnsureRegistered()`, before
the import.

A stage added with `Register` is a host stage, and the catalog cannot create it. `EnsurePortable` rejects it as
`host world solver 'name' (registered with Register)`, and a catalog name that the catalog lacks as
`world solver 'name' (not in the solver catalog)`. Only a host that registers the same host stages can replay such a
file, through `AtmosWorldReplayTimeline.Restore`. `RequiredSimulationComponents` lists the simulation component keys
that the file needs, from the initial checkpoint and from recorded component operations.

Opening a file never loads an assembly, because a solver name cannot vouch for the code behind it. The Workbench checks
`RequiredSolvers` first and throws `MissingSolversException`, which lists every host stage and every name the catalog
lacks. A JIT build of the Viewer loads the assemblies the user names, through `--solvers <path>` or File > Load
Solvers. The release archives and `dotnet run` are JIT builds. A NativeAOT or trimmed publish turns both off.
NativeAOT cannot run a loaded assembly, and trimming can remove members that the assembly calls.

Readers reject unknown required versions, sections, opcodes, and configuration keys. Future readers can skip optional
length-prefixed metadata. `NumosReplayReadOptions` configures the payload limits.
`AtmosWorldReplayArchive.UnsupportedFeatures` lists what an archive depends on.

### Solver configurations in the file

A solver configuration with `[NumosSerialize]` members saves itself. That covers the built-in `GasReactionConfig`, so a
world with gas reactions is portable. It also covers any host configuration built the same way. A configuration appears
in two places: the checkpoint's applied configuration and every recorded `SetAtmosConfig` change. Both hold the same
pieces. First comes the `AtmosConfig` schema payload (scalars and gas registry). The solver configurations follow in
the ordinal key order of the snapshot.

In the checkpoint the solver configurations sit inside the world's `Config` field. The schema payload and each
configuration are nested objects there, and the framing supplies their lengths. A recorded change spells the lengths
out. It writes an `int32` length and the schema payload, then:

```text
int32  count
repeat count times:
  string key        (int32 UTF-8 byte length, then the bytes)
  int32  length
  bytes  payload    (the generated WriteState walk through StateBinarySink)
```

The payload is a run of fields. Each field is an `int32` id, an `int32` length, and the bytes of the field, in ascending
id order. A field's id is FNV-1a (32-bit) over the UTF-8 bytes of its wire name. The wire name is the member name unless
`[NumosSerialize("name")]` overrides it. Numos clears the sign bit and maps 0 to 1, so ids stay positive.
`NumosState.FieldId` computes the same value at run time.

Two members of one type with the same id fail the build (`NUMOSSTATE005`). A nested value is a length followed by its
own fields. Every field carries its length, so a reader skips ids it does not know and gives missing ones their
default. Adding or removing a member therefore does not break older files. Numos writes gas references by name and
resolves them against the gas registry decoded just before them. A name the registry lacks is an
`InvalidDataException`.

Loading has to turn a key back into a type. The generator reads each configuration's constant `Key` at build time. It
adds a module initializer to the assembly of the configuration, which registers the type process-wide. Every
configuration whose assembly has run is then known to every `SolverConfigurationTypes`, built-in ones included.
Calling the generated `MyMod.NumosModule.EnsureRegistered()` of an assembly (see "Rollback chunk fields in the file")
registers its configurations before a load that comes first. `Register<T>()` on
`NumosReplayReadOptions.SolverConfigurations` also picks a winner when two assemblies claim one key (loading that key
fails until one does).

A key with no registered type fails the load with a `NotSupportedException` that names it. Numos does not drop the
configuration, because losing it changes what the solvers do. Replay would quietly diverge from the recording. A
configuration whose decoded `Key` disagrees with the key it was saved under is corrupt data.

Built-in configuration keys are namespaced, like `numos/gas-reactions`. Host keys should be too (`my-mod/fire`). The key
is part of the format, so after a rename, files saved under the old name no longer load.

### Gas components in the file

A gas component is typed per-gas data on the gas registry (see "Attach your own data to a gas" in
[using.md](using.md)). It travels with the registry, so the checkpoint's configuration and every recorded
`SetAtmosConfig` change carry it, and the state hash covers it. Numos needs no extra operation for it.

The registry payload writes every gas first, in gas-ID order. Then it writes the components of each gas, in gas-ID
order:

```text
repeat once per gas:
  int32  count
  repeat count times, in ordinal key order:
    string key          (int32 UTF-8 byte length, then the bytes)
    uint64 fingerprint  (the component type's SchemaFingerprint)
    object payload      (the generated WriteState walk, length-prefixed like any nested value)
```

The fingerprint is there because a component has no other version check. Its fields could load into a changed type,
and the solver would then run with values the host never set. A load therefore fails with an `InvalidDataException`
when the saved fingerprint differs from the registered type's. It also fails when the keys of one gas are out of order.
A key with no registered type fails the load with a `NotSupportedException`, as a solver configuration key does.

Loading resolves keys through `NumosReplayReadOptions.GasComponents`. The generator registers every `[GasComponent]`
struct from the module initializer of its assembly, so `GasComponentTypes` knows it after code in that assembly runs.
`MyMod.NumosModule.EnsureRegistered()` covers a load that comes first. When two assemblies claim one key, the load
fails with an `InvalidOperationException` until `Register<T>()` picks a winner. Two structs in one assembly cannot
share a key, because the build fails (`NUMOSSTATE049`).

### Solver state in the file

In the checkpoint, solver state is the world's `SolverStates` field. It is a list of entries. Each entry is a record
with the solver's `Name`, its `State` payload as a length and the bytes, and the `SchemaFingerprint` of the solver
type. The fingerprint is a uint64. A reader that finds no fingerprint reads 0. A recorded
`SetAtmosWorldSolverStateOperation` carries the name and payload without a fingerprint:

```text
string name         (int32 UTF-8 byte length, then the bytes)
int32  length
bytes  state        (the generated WriteState walk through StateBinarySink)
```

Entries are in pipeline order. Each one must name a solver in the checkpoint's solver list, or the reader throws
an `InvalidDataException`. A world with no stateful solvers has an empty list. Numos learns whether the receiving
world's solver can take the payload only at restore.

Simulation components are the `SimulationComponents` field of each grid checkpoint. Each entry is a record with the
component `Key`, the `State` payload, and the `SchemaFingerprint` of the component class. A recorded
`SetAtmosSimulationComponentStateOperation` carries the simulation identifier, the key, and the payload. A
`RemoveAtmosSimulationComponentOperation` carries the simulation identifier and the key:

```text
int32  simulation index
uint32 simulation generation
string key          (int32 UTF-8 byte length, then the bytes)
int32  length       (set operation only)
bytes  state        (set operation only, the generated WriteState walk through StateBinarySink)
```

Loading needs a class behind every key. A key that `SimulationComponentCatalog` lacks, in the checkpoint or in an
operation, fails the load with an `InvalidDataException` that names it. The reader also rejects a blank key and keys
out of ordinal order.

### Rollback chunk fields in the file

Every rollback `ChunkField<T>` a chunk holds (a `[NumosSerialize]` field of a `[ChunkComponent]`, or
`ChunkField<T>.Register(key, rollback: true)`) is saved with the chunk. Numos never saves transient fields
(`[NumosScratch]`, or `rollback: false`). The saved fields form the chunk's `SolverArrays` field. It holds a count,
then one entry per field in ordinal key order, the same order the state hash uses:

```text
int32  count
repeat count times:
  string key          (int32 UTF-8 byte length, then the bytes)
  string element type (the type's full name, as the state hash records it)
  int32  element size
  int32  element count
  bytes  elements     (element size * count bytes, little-endian, voxel order)
```

Only primitives (`bool`, `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `Half`, `float`,
`double`) and enums over them can be saved. Their bytes have no padding. A big-endian host converts them by swapping
each element, the same way the codec handles the built-in float arrays. Numos rejects structs even when they contain no
references and no padding, because nothing pins their layout. A rollback field of any other reference-free type still
works for in-memory checkpoints and `AtmosWorldReplayTimeline.Restore`. `UnsupportedFeatures` lists it, and saving fails
with a `NotSupportedException` that names the key. A saved `[ChunkComponent]` field of such a type is a build error
(`NUMOSCOMPONENT006`), so only a field registered by hand can reach this point.

Loading looks each key up in the process-wide `ChunkField<T>` registry. Every field the file might contain must be
registered before the load. The `[ChunkComponent]` generator emits a module initializer that registers every component
field the assembly declares. That initializer runs only after something in the assembly has run.

The generator also emits a public `NumosModule` class in a namespace named after the assembly (`MyMod.NumosModule`
for an assembly named `MyMod`). Its `EnsureRegistered()` method forces the initializer. An assembly that registers
solver configurations gets the same class. Call it before loading. A field made with `ChunkField<T>.Register`
registers when that call runs, so call it before loading too:

```csharp
MyMod.NumosModule.EnsureRegistered();
ChunkField<int>.Register("my-mod/fire/counts", rollback: true, length: 1); // hand-registered field, same definition the mod uses
NumosWorldReplayDocument document = NumosReplayFile.Load(path);
```

A key with no registered field fails the load with a `NotSupportedException` that names it. Skipping it would drop state
the solvers depend on, and replay would diverge. These mismatches raise an `InvalidDataException`:

- a key registered as transient
- a different element type name or size
- a length that does not match (the chunk's voxel count for a per-voxel field, the registered length otherwise)

Numos checks a length against the bytes left before it allocates anything, so a corrupt file cannot make the reader
allocate more than it holds.

Numos does not yet provide compression, network transport, replay of `Register` and `Unregister` calls, or certified
bitwise compatibility across runtime and CPU architectures.
