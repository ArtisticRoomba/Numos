# Deterministic recording, checkpoints and replay

> [!WARNING]
> Be aware that Replay is an experimental feature, just like everything else in Numos.
> As such, the ways that Numos captures, replays, and saves simulations will probably change.

A checkpoint and the ordered external operations made after it rebuild any later state. Numos restores the
checkpoint, reapplies each operation at its original position, and runs the fixed solver ticks between them. The same
inputs produce the same ticks, at any worker count.

During development, you can replay a bug over and over without rebuilding the test setup or relaunching
`Numos.Viewer`. A networked host can roll back to a checkpoint and resimulate with corrected inputs (see [Roll back for
a late input](#roll-back-for-a-late-input)).

## Record and reconstruct a world

Record on the world. `AtmosWorld.StartRecording()` covers every simulation the world holds, and one operation sequence
orders grid edits, configuration and solver layout changes, simulation creation and destruction, and explicit links:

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

Register matching delegates and host instances before you restore or replay a checkpoint that uses them. Numos
creates `[AtmosSolver]` stages from the solver catalog by name, but it cannot create a host stage (see [Restore
validates the receiving world](#restore-validates-the-receiving-world)).

The replay types fit together like this. An `AtmosWorldCheckpoint` holds one `AtmosSimulationCheckpoint` per
simulation. An `AtmosWorldRecording` holds the operations made after a checkpoint, up to its head position. An
`AtmosWorldReplayArchive` pairs one checkpoint with one recording and the state hashes at both ends, and it is what a
`.numos` file stores. An `AtmosWorldReplayTimeline` keeps several checkpoints of one session so that a tool can seek.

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

`AtmosSimulation.CaptureCheckpoint()` and `RestoreCheckpoint()` cover only the grid. A grid-only restore is a quick
rollback for a lone grid, not a replay start. Its XML docs list when Numos rejects one.

## A position needs both tick and sequence

`AtmosTimelinePosition(Tick, OperationSequence)` describes the state after `Tick` solver ticks and after the external
operation with that sequence. An operation stamped at completed tick `N` happened after tick `N` and before tick
`N + 1`.

Several external operations can happen between the same two ticks. Their sequences distinguish states that a tick
number alone cannot:

```text
(10, 41)  tick 10 complete; operation 41 incorporated
(10, 42)  the next external mutation, still before tick 11
(11, 42)  tick 11 complete
```

Sequences increase while recording, and they stay monotonic when a new recording interval starts. `StartRecording()`
clears the retained operation list for that interval, but not the sequence. Sequence zero means that the world holds
no recorded external operation.

`TickCount` is a `long` and positions use `ulong`. Restore and replay reject targets beyond `long.MaxValue`, and live
tick advancement checks for overflow.

### Ticks count steps, `SimulatedTime` counts seconds

A tick is one fixed step of the world. Its length is `1 / TickRate` seconds, and the default rate is 960 Hz. Positions
and operation stamps use ticks, because a tick is exact and an integer. `AtmosWorld.SimulatedTime` converts to
seconds for display and for host logic.

The tick rate is fixed when the world is created, so tick `N` is always at `N / TickRate` seconds. A checkpoint stores
the rate, and a restore adopts it. `AtmosWorldReplayTimeline.TimeAt(tick)` applies the same division with the start
checkpoint's rate.

### Inspect a tick between solver stages

In the Viewer, **Next Stage** pauses after the next scheduled stage completes. From a stage pause, it waits for a
different stage if more than one is enabled. Every scheduled run still takes place, including repeats of the stage
where you paused. The state readout names the stage, and the caret in the pipeline bar marks its position.
Open the arrow beside **Next Stage** for **Full Round**, which pauses at the next run of the same stage, and
**Finish Pipeline**, which completes the tick so you can edit the world or save a replay.

After a stage step, the pipeline bar shows skipped stages as diagonal marks and stages that ran as taller marks.
Hover over a mark to see the stage's interval and whether it ran, was skipped, or is still due on that tick.
The toolbar shows the tick in progress during a stage pause. The replay timeline stays at the last completed tick.

## Recording stores external causes

The recorder sees synchronous mutations made through the supported world and simulation API while the solver is
idle. Those calls apply at once, and the recorder adds the call's operations after it succeeds.
[Which host calls record](#which-host-calls-record) lists them.

Calls made while a solver tick runs are derived work, so the recorder skips them. Recording them would replay derived
effects as new external causes. A solver command is the other exclusion. Numos records the command as one operation
and skips the host calls inside it, because replay runs the command again (see [Recorded input from a
mod](#recorded-input-from-a-mod)).

`ResumeRecording()` appends to the stopped interval only when the current state hash still equals the stopped-head
hash. That guard stops a reconstructed or hand-edited state from silently taking on the old future.

Stop recording before you call `RestoreCheckpoint` or `ReplayTo`. Numos rejects starting, stopping, capturing a
checkpoint, and replaying from inside a solver tick.

## Checkpoints store continuation state

A checkpoint is a complete, detached state that Numos can restore and resimulate from. It copies the authoritative
state, so retained checkpoint memory grows with the captured world.

The world part holds the timeline position, the applied configuration with its gases, gas components and solver
configurations, the tick rate, the solver layout with each stage's schedule, the `[NumosSerialize]` state of every
class solver, simulation membership, explicit topology, and the gas mixture pool. Each simulation part holds its
chunks, every rollback `ChunkField<T>`, its suspension state, and its simulation components. Gas IDs keep their index
meaning across a restore, and Numos does not remap them. Anything else is outside the checkpoint (see [State outside the
checkpoint](#state-outside-the-checkpoint)).

Numos generates the capture, restore, equality, hash, and wire code from the `[NumosSerialize]` members of the live
types, so a new marked member is checkpointed, hashed, and saved with no other change. §12 of the [technical
documentation](atmospherics_technical_documentation.md) describes the generator.

`AtmosChunkSnapshot` is for presentation and replication reads. It is not a continuation checkpoint.

A custom solver configuration must capture every authoritative value and keep its snapshot immutable, because restore
uses the snapshot as the restored setting.

### Versions and when to bump them

The world checkpoint schema is `AtmosWorldCheckpoint.CurrentFormatVersion` 23. The grid schema inside it is
`AtmosSimulationCheckpoint.CurrentFormatVersion` 16, with `CurrentCompatibilityVersion` 10. Numos rejects data with
any other version instead of translating it.

Restore derives vacuum from the absence of gas. A positive amount of gas can have zero pressure after rounding.
The world version also covers reaction rates and gas mixing in standalone mixtures, even when the world has no
grid. An empty mixture takes the incoming gas temperature directly because interpolation can round a small
positive temperature to zero.

A reader skips field ids it does not know and gives missing fields their default, so a file still parses after a field
is added. Parsing is not the same as replaying the same way. Bump `CurrentFormatVersion` when an older file would
replay differently, or when the hashes stored in that file would no longer match. Every new field moves the hash,
because the hash covers the wire encoding. `CurrentCompatibilityVersion` names the structural and deterministic-math
contract, and it moves when that contract changes.

Built-in stages use [`SimMath`](using.md#use-simulation-math-in-a-custom-solver) for cube roots, powers, logarithms,
and exponentials. When gas changes volume, `GasPhysics.TemperatureAfterVolumeChange` also uses `SimMath.Pow` to
calculate the adiabatic temperature change.

Numos pins `AndanteSoft.CoreMathSharp` to 1.0.0 because the rounding of these functions affects checkpointed state,
including standalone gas mixtures. If you change the package or a call to `SimMath`, replay existing recordings
and check their hashes before deciding which checkpoint versions need to change. The pin alone does not guarantee
identical results across platforms.

`AtmosWorldCheckpoint.SchemaFingerprint` pins one combined fingerprint over every generated state type in
`Numos.CoreSim` and `Numos.API`. A new, removed, or changed member in a checkpoint or configuration type changes it,
and `SchemaFingerprintTests.EngineSchemas_MatchThePinnedFingerprint` fails. The state types in `Numos.Solvers` have
their own pin in `SolversSchemaFingerprintTests.SolverSchemas_MatchThePinnedFingerprint`. The pins exist so that no
format change merges without a decision about the version. When a pin test fails:

1. Decide whether `CurrentFormatVersion` moves, by the rule above.
2. Set the pin to the value in the failure message.

### State outside the checkpoint

Some data stays outside the checkpoint:

- Custom solver delegates, closure state, unmarked fields on `IAtmosWorldSolver` instances, and `world.Services`
  entries belong to the host. Numos never checkpoints, clears, or disposes them. A solver class keeps scratch in
  `[NumosScratch]` members, which Numos resets after a restore, or in `[NumosIgnore]` members that `OnRestored`
  resets. Anything that must survive a restore gets `[NumosSerialize]`.
- Per-tick event queues and solver workspaces are transient. Numos clears or rebuilds them. This includes the events
  that stages emit for `world.Events`, and their subscriptions. A restore discards undelivered events.
- Values cached under a `SolverDataKey<T>` are transient too. Restore and configuration changes discard them, even
  when the configuration is unchanged. Solvers get them again on each callback, and the key's factory rebuilds them
  from authoritative inputs. Per-simulation state that must survive a restore goes in a `[SimulationComponent]` class
  (see [Simulation components are per-simulation solver
  state](#simulation-components-are-per-simulation-solver-state)).
- `ChunkField<T>` storage registered without `rollback: true` is transient. Restore discards it.
- Profiling values, recorder bookkeeping, object identities, chunk generations, and presentation revisions are not
  simulation state.

A custom solver whose result must replay cannot depend on state outside the checkpoint.

Persistent per-chunk state goes in a rollback `ChunkField<T>` (see [Chunk data fields](using.md#chunk-data-fields)).
Numos hashes the fields in ordinal key order, so two processes that registered them in different orders give the same
checkpoint and hash. Values keep their exact bits, struct padding included, so compatible solvers need matching element
types, layout, and byte order.

A write through `simulation.Dangerous().GetChunkField` is not recorded, so use it only before the starting checkpoint
(see [Dangerous API](using.md#dangerous-api)). While a world records, each array it hands to host code counts in
`AtmosWorld.UnrecordedAccessCount`, and a nonzero count means replay may not match.

## Solver state is checkpointed and recorded

A class solver's `[NumosSerialize]` members are world state ([Class solvers](using.md#class-solvers) shows how to mark
them). Replay treats them like this:

- `CaptureCheckpoint` writes them into `AtmosWorldCheckpoint.SolverStates`. Restore writes them back into the
  registered instance, or into the catalog instance it just added, before the topology selectors and `OnRestored` run.
  `OnRestored` therefore sees the restored values.
- The world state hash and the `.numos` file include them.
- Numos records a host edit, such as `fire.IgnitionTemperature = 650f` between ticks, at the next boundary (see
  [Recording at the boundary](#recording-at-the-boundary)). Replay applies it at the same position.
- Edits that the solver makes in `Solve` are derived. Replay recomputes them, so Numos never records them.

Restore is strict about which solvers have state. The checkpoint must hold an entry for exactly the stateful class
solvers the world has once the checkpoint's layout is installed, in pipeline order. Two cases raise an
`ArgumentException`. One is an entry for a solver that is missing, registered as a delegate, or registered as a class
without marked members. The other is a stateful solver with no entry. Either way, the restore would drop state or keep
state from before the restore, and replay would diverge from the history of the checkpoint.

### Schema fingerprints flag state saved with another shape

A mod that renames a marked field or changes its type still restores its old checkpoints, because the reader skips
unknown fields. The restored solver then lacks state it used to have, and replay can drift with no error. To make that
visible, each solver state and component entry stores the schema fingerprint of the type that wrote it.

The fingerprint covers the wire name and codec shape of every marked member, including the members of nested
`[NumosSerialize]` types and of base classes (`INumosStateSchema` has the exact rule). A C# rename that keeps the wire
name with `[NumosSerialize("OldName")]` keeps the fingerprint, and so does a new member order.

Restore compares each stored fingerprint with the fingerprint of the receiving type. A difference does not fail the
restore by default. The overload that takes an `AtmosSchemaCheck` returns the names that differ:

```csharp
IReadOnlyList<string> changed = world.RestoreCheckpoint(checkpoint, AtmosSchemaCheck.Tolerant);
// ["my-mod/fire"]: the saved state of the fire solver has another shape than FireSolver has now.

world.RestoreCheckpoint(checkpoint, AtmosSchemaCheck.Strict); // throws InvalidOperationException instead
```

- `Tolerant` applies every entry and returns the solver names in pipeline order, then the component keys. The
  one-argument `RestoreCheckpoint` is tolerant too, but it returns nothing.
- `Strict` throws an `InvalidOperationException` at the first difference, and the world stays as it was.
- `ReplayTo` restores tolerantly. It puts the same list in `AtmosWorldReplayResult.ChangedSchemas`.
- An entry with no stored fingerprint (0) is never reported.

Use the tolerant list to warn that a save came from another version of a mod. Use `Strict` where replay must match
the recording exactly, such as a test or a server that verifies replays.

### Recording at the boundary

Numos cannot see a field assignment, so it compares hashes. While a recording is live, Numos hashes each stateful
solver's marked members at the end of every tick. At the next boundary it hashes them again. A changed value means the
host edited the solver while it was idle, so Numos records the new state as one operation. Several edits in one idle
window become one operation. The boundaries are the start of every tick, every checkpoint capture (which includes
`ComputeStateHash` and archive captures), `StopRecording`, `CaptureRecording` outside a tick, and a solver command
called between ticks.

`StartRecording` and `ResumeRecording` take fresh baselines without recording, so an edit made before a recording
starts belongs to its starting state. With no recording live, Numos hashes nothing.

The operation lands at the boundary, after the other operations of the same idle window, and not where the assignment
happened. Replay still matches, because no external operation except a solver command reads class solver state, and a
command is a boundary of its own.

Recording costs two hashes of each stateful solver's marked members per tick. Three solvers with a few scalars each
added about 0.15 µs to a tick and allocated nothing. A solver that marks a large array hashes all of it twice a tick,
so keep bulky per-voxel state in a chunk field. A 64-bit hash finds edits, so Numos would miss a change that hashes the
same as the baseline.

A large member that only the solver changes, such as a list that grows every tick, can be
`[NumosSerialize(HostEditable = false)]`. The boundary hash skips it. The checkpoint, the world state hash, and every
recorded state payload still hold it. You must then change it only through a solver command, which replay runs again,
or else the edit is not recorded. A Debug build of Numos hashes such members at each boundary anyway and throws
`InvalidOperationException` naming the member when one changed.

### Simulation components are per-simulation solver state

A `[SimulationComponent]` class is restored, hashed, and recorded like the state of a class solver, with one
instance per simulation and key ([Per-simulation state](using.md#per-simulation-state) shows how to declare one). The
rules that differ come from the fact that a component can come and go:

- A host edit is recorded at the next boundary. A component the host creates has no baseline, so the boundary records
  its whole state.
- `RemoveComponent` records an operation at once, unless the component was created since the last boundary. No
  operation for it is in the recording yet, so replay never sees it.
- A component that a stage or a solver command creates or changes is derived. Numos takes its baseline when the tick
  or the command ends.
- Restore creates a missing component from `SimulationComponentCatalog` and drops one the checkpoint lacks. An
  unknown key fails the restore with an `ArgumentException` that names the key.
- A grid-only `AtmosSimulation.RestoreCheckpoint` restores components with the same rules. It keeps the world's tick
  and stage schedules, so a component whose stage counts ticks continues from the restored count.

## Restore validates the receiving world

`AtmosWorld.RestoreCheckpoint` replaces state only in a compatible, idle world. It validates the checkpoint format,
the gas registry, and the solver pipeline's stages. For each simulation it validates the identity, the fixed chunk
dimensions, and the unique chunk positions. It keeps simulation objects that match the checkpoint, disposes the ones
the checkpoint lacks, and recreates a missing one with its recorded identifier. It also drops the time that `Update` has
banked but not yet run, so the next `Update` call starts from zero.

A host stage name is a promise from the host that the receiving world has the same deterministic implementation.
World services are part of that promise. Restore leaves whatever the host registered in place, so a service whose
answers feed simulation state must behave the same in the receiving world.

A checkpoint stores the stage list, not the `AtmosSolverLayout` the world started with. Numos can create every catalog
stage by name, so restore installs the checkpoint's whole list (order, enabled flags, and intervals). A legacy archive
therefore restores into a world that starts on the Euler stages, and the world runs the legacy stages afterwards.
Restore matches stages by name, so their order can differ:

- A world stage with the name of an entry must have the entry's kind (catalog or host).
- A catalog entry stores the full name of its solver class (`Type.FullName`). The world's stage, or the catalog entry
  when the world lacks the stage, must have that class and the entry's neighbor-selection key. Renaming or moving a
  solver class therefore breaks every saved archive that holds its stage.
- Numos adds a missing catalog stage. It reuses the world's earlier instance of that stage if there is one.
- A host entry needs a registered host stage with the same neighbor-selection key.
- Numos removes a catalog stage that only the world has. A host stage that only the world has fails the restore. Only
  `Unregister` removes such a stage.

Each failure is an `ArgumentException`. The message of a missing stage lists every host stage the world lacks and
every catalog name the catalog lacks. Numos validates everything it can before it changes anything, and it puts the
world back if a later step throws (a catalog solver constructor, a `[NumosSerialize]` setter, or a neighbor
selector). A restore that fails before `OnRestored()` therefore leaves the world as it was. Until it finishes, a
restore holds the old and the new storage at the same time.

Last, restore visits every `IAtmosWorldSolver` in the pipeline, enabled or not. It resets the solver's
`[NumosScratch]` members and then calls `OnRestored()`, which sees time, configuration, and topology already restored.
A hook that throws does not stop the pass, so each later solver still resets its transient state. The exception then
propagates with the restored state in place. When two or more hooks throw, the caller gets one `AggregateException` in
pipeline order.

`OnRestored()` resets the solver's own transient state and must not change world state. Each `world.Solvers` call that
changes the layout, including `SetEnabled`, `Register` and `Unregister`, throws `InvalidOperationException` from the
hook. A replay calls the hooks where the live run did not, so a layout change from a hook would leave the replay on a
different layout.

Address-only `AtmosChunkHandle` values identify the same chunk positions after a restore. Voxel mixture objects are
bound to a chunk generation and go stale, so get them again from the simulation. A `GasMixture` handle can go stale
too. Save `GasMixture.Id` and call `world.TryGetGasMixture(id, out var mixture)` after a restore, a load, or a replay.
Chunk presentation versions and the collection revision also change, which tells renderers to refresh their copies.

## How replay applies operations

`ReplayTo` validates the history before it changes state. The operation batch must have a strictly increasing
sequence and a nondecreasing tick. It must contain every sequence between the checkpoint and the target. The target
cannot omit an operation that happened before its tick. Numos skips entries that the checkpoint already incorporates.

After validation, replay follows this order:

1. Restore the starting checkpoint, including solver state and the `OnRestored()` calls. Class solvers then start the
   first replayed tick with their checkpointed state and clean scratch.
2. Run `Tick()` until the completed tick stamped on the next operation. Each replayed tick injects stale
   `[SolverDependency]` solvers first, the same as a live tick, so a missing dependency surfaces here.
3. Apply that operation and advance the incorporated sequence.
4. Repeat until the target sequence is incorporated, then run ticks up to the target tick.

If an operation, a solver, or dependency injection throws, Numos restores the world state from before the `ReplayTo`
call (calling `OnRestored()` again) and propagates the exception. Each catalog stage comes back with the same
instance, so a reference from `Add<T>` stays valid. Numos cannot undo side effects in host code. If that restore
throws too, the caller gets an `AggregateException` that holds the replay failure first and the restore failure
second. A hook that throws on every restore causes this, because the rollback calls it again.

A solver that drives damage, audio, spawning, or other host effects emits events (see [Tell the host about
something](using.md#tell-the-host-about-something)). Replayed ticks deliver only to `Always` subscriptions, with
`IsReplay` set, so a replay or a timeline seek does not repeat the effects. For an effect that does not fit an event,
read `world.IsReplaying` and skip the effect while it is set. The solver must still make the same Numos mutations on
every run.

## Why regenerated ticks can match

Replay needs the same starting state, external operations, configuration, and solver definitions to produce the same
next state. Numos fixes the order wherever concurrent scheduling could otherwise show: stages run in pipeline order,
each tick sees chunks in grid X, then Y, then Z order, and every parallel phase writes disjoint state or reduces in a
fixed order. §10 of the [technical documentation](atmospherics_technical_documentation.md) gives the rule for each
built-in stage.

The kernel keeps native floating-point operations, so these rules do not certify bitwise identity across runtimes and
CPU architectures.

Custom solvers carry the same responsibility. A stable name must refer to the same implementation. The solver's Numos
result must depend only on checkpointed state and deterministic host inputs.

## Roll back for a late input

For a late authoritative operation, the host merges the operation into a complete ordered batch. It chooses a
checkpoint before that operation and calls `ReplayTo` with the current authoritative target. A state hash at a known
position then confirms convergence. This rolls back the Numos world only. The host must reconcile gameplay state and
any effects that already escaped the simulation on its own.

## Inspect and branch with `AtmosWorldReplayTimeline`

`AtmosWorldReplayTimeline` keeps checkpoints of one session and seeks between them, with no dependency on the Viewer.
It adopts an existing world recording or starts one, and it captures the initial state. It takes another checkpoint
whenever `ObserveLiveState()` sees that the configured spacing has elapsed in simulated time. The default spacing is
2.5 s at any tick rate.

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

`SeekTick` selects a completed-tick boundary before operations stamped after that tick. Operations already in the
timeline's initial checkpoint stay incorporated at its start tick. Use `SeekPosition` when a UI or debugger must select
the state after a particular operation at that same tick.

`IsVerified` is true when the world sits on a retained state: the start, a retained checkpoint, or the head. It is
null between checkpoints. A seek onto a checkpoint compares the restored state with that checkpoint's own hash, so the
check only catches a broken restore. No seek replays onto a stored hash, so the timeline does not detect a replay that
diverges. To check a replay, record a hash trail. `ReplayTo` then checks each trail entry (see [Record a hash trail to
find the first divergent tick](#record-a-hash-trail-to-find-the-first-divergent-tick)).

## State hashes detect divergence

`world.ComputeStateHash()` captures a coherent checkpoint. It returns the exact timeline position with an XxHash3
64-bit digest. `AtmosWorldCheckpoint.ComputeStateHash()` gives the same result without a live world. The hash is a fast
regression and replay check, not a cryptographic authenticity mechanism.

The world hash covers everything the checkpoint holds, through its wire encoding, so floats count by their bits: `0f`
and `-0f` differ. It leaves out the archive's initial and head hashes, which the file keeps outside the checkpoint
payload. `AtmosSimulationCheckpoint.ComputeStateHash()` returns a plain `ulong` over one grid, with no timeline
position. Numos sorts chunks by X, then Y, then Z. It keeps gas-channel order, because the order can affect
floating-point reductions.

The hash excludes profiling data, unused pooled storage, delegates, object identities, and presentation generations.
Matching hashes show only that the states this contract covers match.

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
multiple of `n`. Each entry in `AtmosWorldRecording.Hashes` is an ordinary positioned world hash, taken before any
operation recorded after that tick. Each entry costs one checkpoint capture, so a large world needs a longer interval.
The trail changes nothing that gets recorded.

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

The list is empty exactly when the two state hashes are equal, because the diff walks the same fields as the hash.
Simulations, chunks, solvers, solver states, solver configurations, and rollback chunk fields match by identity
(simulation index, grid position, name, or key). One extra chunk is then one entry, and the chunks after it still line
up. Everything else compares by position. A differing array is one entry, at its first differing element.

A field whose wire name Numos does not know prints as `#id`. A solver state payload is opaque without the solver type.
Its fields print as bytes, and a 4-byte or 8-byte field also prints as an integer and a float. Floats print in
round-trip form. When two floats print the same or compare equal (`0` and `-0`, NaN payloads), the detail adds the raw
bits.

To investigate a divergence, find the first position whose hashes differ. Capture the expected and the replayed
checkpoint at that position and diff them. `maxDifferences` (64 by default) caps the list. The diff copies both
states, so keep it off the tick path.

## Which host calls record

Each supported mutation between ticks records the operations below. A call validates before it changes or records
anything, so a call that throws records nothing. A call from a solver during a tick records nothing, because replay
reruns the solver. The gas volume calls, `MoveVoxelOccupiedVolume`, and an edit that displaces gas into solid voxels
throw during a tick.

| Call                                                                                 | Records                                                                      |
|--------------------------------------------------------------------------------------|------------------------------------------------------------------------------|
| `SetChunkClassification`, `SetChunkBoundaryClassification`, `SetVoxelClassification` | One operation, with the `GasDisplacement` mode.                              |
| `SetVoxelClassification` with a list of `AtmosCellRef`                               | One operation for the whole set.                                             |
| `EditVoxelBox`                                                                       | One operation for the whole box.                                             |
| `SetVoxelBlockedFaces`, `SetVoxelPermeability`                                       | One operation, also when the value does not change.                          |
| `ChangeVoxelGasVolume`, `SetVoxelGasVolume`, `ResetVoxelGasVolume`                   | One operation with the `GasVolumeMode`, or nothing when the value stays.     |
| `MoveVoxelOccupiedVolume`                                                            | One operation, or nothing when the move applies 0.                           |
| `VentGasToVoxel`                                                                     | One operation, or nothing on a solid or void voxel.                          |
| `IgniteVoxel` (`Numos.Solvers.GasReactions`)                                         | A chunk wake and two chunk-data writes, or nothing on a solid or void voxel. |
| `SetChunkData`, `WriteChunkData`, `FillChunkData`                                    | One operation, or nothing for an empty `WriteChunkData` run.                 |
| `GasMixture` calls                                                                   | See [Use standalone gas mixtures](#use-standalone-gas-mixtures).             |
| `SetLayout`, `SetInterval`, `Add<T>`, removal of a catalog stage                     | One layout operation. A `SetLayout` that changes nothing records nothing.    |

A displacement (`GasDisplacement.Displace` or `GasVolumeMode.Displace`) reads only the state before the edit, and the
edit runs between ticks. Replay therefore reruns it from the recorded mode, with no record of where the gas went. The
receivers and their shares are in [the technical
documentation](atmospherics_technical_documentation.md#331-displacing-gas-when-air-turns-solid). A gas volume call
records the request before the floor clamp, and replay clamps it again. A move records the requested volume, and replay
clamps it again to what the two voxels allow.

A classification edit that makes a voxel solid or void resets its blocked faces, permeability, and occupied volume in
the same operation, so replay needs no extra operation for them. `IgniteVoxel` records the merged source, the hotter and
the larger of the new source and one already waiting in the voxel. The source lasts until the next `gas-reactions`
pass, which at the default schedule can be up to 50 ms later.

### Edit a box of voxels with one operation

A per-voxel call records one operation each. A tool that fills a region of 400000 voxels would then record millions
of operations, and the `.numos` file would grow to hundreds of megabytes. `AtmosSimulation.EditVoxelBox` records one
operation for the whole box instead.

The box uses global voxel coordinates, so it can span many chunks. Voxels in chunks that do not exist are skipped, and
the edit never creates a chunk. Inside each chunk the kernel applies the selected parts in a fixed order:
classification, blocked faces, permeability, gas removal, voxel temperature, gas injection. The live call and the
replay run the same kernel code, so both give the same state hash.

With `GasDisplacement.Delete`, the result equals the same edit made with per-voxel calls, with two differences.
Blocked faces, permeability and gas removal skip solid and void voxels, where the per-voxel calls throw.
`AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped` counts the voxels that the blocked-faces and permeability parts
skipped, each voxel once. The kernel also wakes a chunk once, and only when a per-voxel call would have woken it.

With `GasDisplacement.Displace` and a solid classification, the kernel gathers the gas of every air voxel in the box
before it changes any chunk. It deposits the gas into the voxels around the box after every part of every chunk has
run. No box voxel receives gas, so per-voxel calls would give a different result.

### Use standalone gas mixtures

A canister (`GasMixture`) lives in the world's mixture pool, so it is world state. Replay recreates every mixture
exactly, so a saved `GasMixtureId` names the same mixture in the replayed world. A handle does not follow a mixture
into another world, so save the id, not the handle.

Creation (`CreateGasMixture`, `Remove`, `RemoveRatio`, `RemoveVolume`, `Clone`), `Dispose`, the `Volume` setter, and
every other content change record one operation each. A content change records the cell's final state, so replay
writes it exactly. A compound call records its steps in the order it applies them. `voxel.RemoveRatio()` records the
new mixture's creation, the new mixture's content, and then the voxel's new content. A transfer between a container and
a voxel records both sides the same way. If validation fails, Numos creates no mixture, changes no gas amounts,
and records no operation.

During world recording, a host call to `GasMixture.RaiseFieldValues` records one `WriteChunkFieldOperation` for each
field. The pool identifier stores the slot generation, so replay rejects writes to a released allocation. The chunk
position and local index identify the cell. The `Ignite` extension uses these writes for the source temperature and
volume. A checkpoint between ignition and the reaction pass contains the two values.

Reactions and phase change in the pool run inside the tick, so they are not recorded. A mixture call from a solver
during a tick is not recorded either. A solver cannot create, release, or remove from a mixture, because those calls
allocate. Dispose every mixture you create. An undisposed mixture stays in the pool until a restore drops it or the
world is disposed.

## Recorded input from a mod

A mod changes Numos state from game code: a player lights a fire, a machine vents gas, a script marks a room as
burning. Replay does not run the game code, so each change has to reach the recording. The grid, world, and mixture
calls already record themselves. Three more paths cover what a mod adds:

- Chunk-data writes store per-voxel values in a `ChunkField<T>`, one recorded operation per call.
- A solver command runs the mod's own logic as one recorded operation. Replay runs the logic again.
- Numos records a host edit of a `[NumosSerialize]` member on a class solver as solver state at the next boundary (see
  [Recording at the boundary](#recording-at-the-boundary)).

A write through a Dangerous chunk-field array takes none of these paths.

### Write chunk data from host code

`SetChunkData`, `WriteChunkData`, and `FillChunkData` on `AtmosSimulation` write a rollback `ChunkField<T>` and record
the write ([Chunk data fields](using.md#chunk-data-fields) shows the calls). The rules that matter for replay:

- Only rollback fields accept these writes, because a restore clears a transient field. A write to one throws
  `ArgumentException`.
- `FillChunkData` takes a box in global voxel coordinates, like `EditVoxelBox`. It skips chunks that do not exist and
  never creates one. It accepts only per-voxel fields.
- A write advances the revision of each chunk it writes, and it never wakes a sleeping chunk.
- Replay looks the key up in the process-wide field registry. An unregistered key, a transient field, or a different
  element size throws `InvalidOperationException` that names the key. Register the field before the replay, or call
  the declaring assembly's `NumosModule.EnsureRegistered()`.
- A recorded write to a struct field works in memory. `AtmosWorldReplayArchive.UnsupportedFeatures` lists it, and
  saving the archive fails.

### Run mod logic as one recorded solver command

A chunk-data write records the result. A command records the cause. Fire ignition might check a threshold, ignite the
voxel, mark a chunk field, and bump a counter on the solver. As separate calls those are four recorded operations and
a state edit, and the threshold check never reaches the recording. A command records one operation, and replay reaches
the same result because it runs the same code. [Give a solver recorded input with
commands](using.md#give-a-solver-recorded-input-with-commands) shows how to declare one.

A call between ticks follows these steps:

1. Numos records pending host edits of `[NumosSerialize]` solver state, as at the start of a tick.
2. Numos takes the world gate and every gate a tick takes. A host call on another thread waits, so it cannot land
   between two of the command's changes.
3. `Apply{Name}` runs. The grid, chunk-data, world, and mixture calls it makes apply without recording. A Dangerous
   chunk-field array handed out here does not count as unrecorded access.
4. When a recording is live, Numos records one operation with the stage name, the command id, and the arguments. If
   `Apply{Name}` threw, the operation also holds the exception's type name and the world state digest right after the
   throw.
5. When a recording is live, Numos takes fresh solver-state and component baselines, so the command's field writes
   do not come back as a state edit. Numos then releases the gates, and rethrows when `Apply{Name}` threw.

A throw does not undo the calls that `Apply{Name}` made before it, and Numos cannot roll them back. Once the body
starts, the call is in the recording with its outcome. Replay runs the body again, which repeats the partial changes.
The host still gets the original exception object with its stack trace. A throw before the body starts, from an
unregistered instance or from encoding the arguments, records nothing. Validate before the first change, so a rejected
call changes nothing.

For a call recorded as thrown, replay checks three things in order:

1. The replayed body throws.
2. The exception has the recorded type name (`Type.FullName`).
3. The world state digest right after the throw matches the recorded digest. An operation without a digest skips
   this check.

The digest catches a body that throws the same type at another point, after more or fewer changes. It comes from a
full checkpoint capture, live and in replay, which Numos pays for only on a throw. When that capture fails, for
example because a `[NumosSerialize]` getter throws, Numos records the operation without a digest, because the body's
changes stay applied and replay must repeat them. Replay of that operation then checks only the throw and its type.

After a throw, Numos takes the capture, records the operation, and takes fresh baselines. Each step runs even when an
earlier one fails. If any of them fails, the host gets an `AggregateException`. It holds the exception from
`Apply{Name}` first, then each failure in the order it occurred. Numos releases the gates either way.

A body that fails a check, or throws where the recorded call returned, read something that the recording does not hold
(a static field or host state, for example). Replay then restores the state from before `ReplayTo` and throws
`AtmosReplayCommandDivergedException`, as for any other replay failure. The exception names the stage, the wire name,
and the operation's timeline position. `RecordedExceptionType` and `ReplayedExceptionType` give the two exception
types, or `null` for a call that returned. When the two are equal, the digests differ. The inner exception is the one
the replayed body threw, if there is one.

Replay fails before the body runs when it cannot run the command at all. A missing stage, a stage without commands, or
an unknown id throws `InvalidOperationException` with the stage and the command name. A payload that does not decode
throws `InvalidDataException`. Each of these stops the replay, also for a call recorded as thrown.

A command called from a solver during a tick runs and records nothing, because replay reruns the solver. A command
called during a replay, from inside another command, or with no recording live also records nothing. A command cannot
tick, update, replay, restore, or dispose the world, change the solver layout, or start, stop, or resume recording.
Replay could not repeat these calls inside the command, so each one throws. A checkpoint captured inside a command
pairs the command's partial changes with the position before it, so a replay from it applies the command twice.

The command id hashes the wire name, which is the method name or the name passed as `[SolverCommand("OldName")]`.
Keep the old name there after a rename, and old recordings still replay. Each argument is stored under its parameter
name. Replay skips an argument no parameter names and passes `default` for a parameter the recording lacks. Gases
travel by name and resolve against the world's registry. A base class's commands replay through a derived instance.

`Apply{Name}` can take an `AtmosWorld` before the command's parameters. The world is not recorded.
`AtmosWorldReplayTimeline.Import`, or a restore into a world that never had the stage, creates a catalog stage from
its constructor. That instance has no field that points at a simulation, so the world parameter is how its replayed
commands reach the grid. The instance must be a stage of a world when the host calls a command, or the call throws. An
instance with commands can be in only one live world, because the command records into the world that holds it.

## Change the solver layout while recording

A tool such as a pipeline editor needs to switch transport models or reorder stages in the middle of a session. Numos
allows this because each catalog stage, the built-in stages included, is a named piece of code that Numos can
recreate. `AtmosWorldSolverPipeline.SetLayout` takes the full ordered list of `(name, enabled, interval)` entries and
records one operation. An interval of zero keeps the stage's current interval. A call that changes nothing records
nothing. `SetInterval` changes one stage's interval and records the same operation with every interval filled in.
`world.Solvers.Add<T>()` and the removal of a catalog stage record the same operation with the resulting layout. A
`SetLayout` call from inside a solver tick is not recorded, because replay reproduces that work.

The operation stores resolved intervals, never zero, and so does a checkpoint. A replay or restore therefore keeps the
original schedule even when Numos later changes a default interval.

A layout that names a catalog entry the world lacks adds the stage, and a layout that omits a catalog stage removes
it. The world keeps one instance per catalog name, so a stage that comes back holds the same instance and its
constructor state. A checkpoint or a recorded layout that names a stage the catalog lacks fails the restore or the
replay with an `ArgumentException` that names it, and a failed replay puts the world back.

Stages added with `Register` are host stages. The checkpoint stores such a stage's name but not its delegate, so a
replay can only reuse a registration that already exists. `SetLayout` therefore requires every host stage in the list
and keeps its instance, topology, and injected dependencies. While a world records or replays, Numos rejects
`Register`, `Unregister` of a host stage, `ResetToDefaults`, and `ResetToLayout`, because a replay could not reproduce
them. It also rejects `world.Services.Register` and `Unregister`, because a solver that resolved a different service
halfway through a recording would not replay the same way.

## Adding a new replay opcode

Any value that can change a later tick belongs in the checkpoint, or Numos must rebuild it deterministically from
checkpointed state. That includes caches and ordering data as well as physical fields. A new public mutation that is
an external cause needs an operation. It must record under the same state gate as the mutation, define what a call
that changes nothing records, and have a test that replays to an exact position.

The opcode enums live in `Numos.CoreSim` and `Numos.API`, so only Numos adds opcodes. A downstream project records its
input through the paths in [Recorded input from a mod](#recorded-input-from-a-mod). A new opcode alone does not
require a checkpoint or container version change. If the operation adds checkpointed state, follow the
[checkpoint version rules](#versions-and-when-to-bump-them). A reader that predates an opcode rejects a file that
contains it.

An operation's `Apply` must not read class solver state or simulation components. Numos records a host edit of that
state at the next boundary, after the other operations of the same idle window (see [Recording at the
boundary](#recording-at-the-boundary)). An `Apply` that read it would see the edit at a different point in replay than
it did live. Only a solver command reads that state, and a command is a boundary of its own.

Two operation families follow the same recipe:

- `AtmosOperation`/`AtmosOperationCode` for grid mutations, which a world recording wraps in
  `AtmosWorldSimulationOperation`
- `AtmosWorldOperation`/`AtmosWorldOperationCode` for world-level mutations, including configuration and the solver
  layout

1. Add the enum member to `AtmosOperationCode` or `AtmosWorldOperationCode`.
2. Add the operation record deriving from `AtmosOperation` or `AtmosWorldOperation`, with two overrides:

   ```csharp
   public sealed record VentChunkOperation(
       Int3 Position,
       [Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature) : AtmosOperation
   {
       public override AtmosOperationCode Code => AtmosOperationCode.VentChunk;

       internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
   }
   ```

   `Code` must be a plain enum member like that, because the codec generator reads the opcode from it. `Apply` is
   abstract, so forgetting it fails to compile. World operations take an `AtmosWorld` instead.
3. Add the `internal void Apply(VentChunkOperation op)` overload on `AtmosKernel` or `AtmosWorld`. It mutates live
   state when the operation replays.
4. Extend the golden wire-format fixture in `tests/Numos.Serialization.Tests/ReplayWireFormatGoldenTests.cs` to
   exercise the new opcode. Regenerate the pinned base64 constant with the `[Explicit] PrintGoldenBytes` test in the
   same file. `WorldReplay_GoldenBytesDeserializeToTheFullOpcodeSet` checks that the fixture covers every member of
   both enums. Skipping this step fails the suite, not the build.

Most operations need no codec step. `Numos.Replay.Generators` finds every concrete operation type and generates
`WriteOperation`/`ReadOperation` on the family's codec (`AtmosReplayCodec` in `Numos.CoreSim`,
`AtmosWorldReplayCodec` in `Numos.API`). It writes fields in primary-constructor order. Primitives and Magnitudo
quantity aliases go straight through `BinaryWriter`.

Any other field type needs a `Write{TypeName}`/`Read{TypeName}` pair on the family's codec or on `AtmosReplayCodec`.
`Int3`, `string`, `VoxelClassification`, `GasDisplacement`, `VoxelFaces`, `AtmosSimulationId`,
`ExplicitLinkSetHandle`, `AtmosConfigSnapshot`, and a nested `AtmosOperation` already have one.

When the record's shape does not fit (a variable-length list, or a field the reader must check), hand-write
`static void Write{OperationName}(BinaryWriter, TOperation)` and
`static TOperation Read{OperationName}(BinaryReader[, int maxStringBytes])` on the family's codec. The generator then
calls those. `SetVoxelMixtureOperation`, `CreateAtmosLinkSetOperation`, `SetAtmosWorldSolverStateOperation`,
`InvokeAtmosSolverCommandOperation`, and `SetAtmosSimulationComponentStateOperation` are the worked examples.

The generator fails the build in these cases:

| Diagnostic          | Cause                                                        |
|---------------------|--------------------------------------------------------------|
| `NUMOSREPLAYGEN001` | A field type has no `Write{TypeName}`/`Read{TypeName}` pair. |
| `NUMOSREPLAYGEN004` | Two operations return the same code.                         |
| `NUMOSREPLAYGEN007` | A hand-written codec pair has the wrong signature.           |
| `NUMOSREPLAYGEN008` | An enum member has no operation that returns it.             |
| `NUMOSREPLAYGEN011` | `Code` is not a plain enum member.                           |

The [replay benchmark](../benchmarks/README.md) measures checkpoint copy costs and the effect of checkpoint spacing.

## Save portable replay files

A `.numos` file holds one world replay: a provenance header, one complete initial world checkpoint, the world's ordered
operations, and the initial and final state hashes. Project names and per-simulation display names are file metadata,
not replay state. Viewport layout, colors, and camera state are presentation preferences, and the file does not store
them.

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

Saving or loading rejects two things, because the format has no encoding for them: rollback chunk fields whose element
type is not a primitive or an enum, and hand-written solver configurations. The built-in `EulerFlowConfig`,
`GasTransportConfig`, `ThermalConfig`, and `GasReactionConfig` carry `[NumosSerialize]` members, so a world with any
of them is portable. `AtmosWorldReplayArchive.UnsupportedFeatures` lists what an archive depends on.

World solvers are saved by name, with their `[NumosSerialize]` state. A file with only catalog stages loads anywhere
that has the same catalog. `AtmosWorldReplayArchive.RequiredSolvers` lists every stage name that replaying the file
needs, the built-in stages included, from the initial checkpoint and from recorded layout operations.
`AtmosWorldReplayTimeline.Import` accepts the file when the solver catalog holds every one of them, and the restore
creates them. `RequiredSimulationComponents` lists the simulation component keys the file needs.

A stage added with `Register` is a host stage, and the catalog cannot create it. `EnsurePortable` rejects it as
`host world solver 'name' (registered with Register)`, and a catalog name that the catalog lacks as
`world solver 'name' (not in the solver catalog)`. Only a host that registers the same host stages can replay such a
file, through `AtmosWorldReplayTimeline.Restore`.

Opening a file never loads an assembly, because a solver name cannot vouch for the code behind it. The Workbench checks
`RequiredSolvers` first and throws `MissingSolversException`, which lists every host stage and every name the catalog
lacks.

### Load a file that holds your types

Loading turns each saved key back into a registered type: solver configurations, gas components, simulation
components, and chunk fields. The `[ChunkComponent]`, `[GasComponent]`, `[SimulationComponent]`, and solver
configuration generators register an assembly's types from a module initializer, which runs only after something in
the assembly has run. Each such assembly gets a public `NumosModule` class in a namespace named after the assembly
(`MyMod.NumosModule` for an assembly named `MyMod`). Call its `EnsureRegistered()` before the load. A field made with
`ChunkField<T>.Register` registers when that call runs, so make it before the load too:

```csharp
MyMod.NumosModule.EnsureRegistered();
ChunkField<int>.Register("my-mod/fire/counts", rollback: true, length: 1); // hand-registered field, same definition the mod uses
NumosWorldReplayDocument document = NumosReplayFile.Load(path);
```

Numos fails the load instead of dropping data it cannot place, because losing a configuration or a field changes what
the solvers do, and replay would quietly diverge:

- A solver configuration key, gas component key, or chunk field key with no registered type throws
  `NotSupportedException` that names the key.
- A simulation component key that `SimulationComponentCatalog` lacks throws `InvalidDataException`.
- A gas component whose saved schema fingerprint differs from the registered type's throws `InvalidDataException`. A
  gas component has no other version check, so its fields could otherwise load into a changed type.
- A chunk field registered as transient, or with a different element type name, element size, or length, throws
  `InvalidDataException`.
- Two assemblies that claim one configuration or gas component key make that key fail to load until
  `Register<T>()` on `NumosReplayReadOptions.SolverConfigurations` or `NumosReplayReadOptions.GasComponents` picks a
  winner.

Configuration keys are part of the format. Built-in keys are namespaced, like `numos/gas-reactions`, and host keys
should be too (`my-mod/fire`). After a rename, files saved under the old key no longer load.

## File format

This section is the byte layout of a `.numos` file. A host that calls `NumosReplayFile.Load` and `Save` does not need
it.

### Sections and versions

A file holds content kind 2, a world replay. Readers reject any other kind with an `InvalidDataException`.

The checkpoint section holds the world checkpoint format version (`AtmosWorldCheckpoint.CurrentFormatVersion`) and the
archive's initial and head hashes. It ends with the generated payload of the checkpoint and its length. Each
simulation inside carries the grid format version (`AtmosSimulationCheckpoint.CurrentFormatVersion`). A file with
another version fails to load with an unsupported-schema error (see [Versions and when to bump
them](#versions-and-when-to-bump-them)). The operations follow, each length-prefixed.

World operation opcode 18, `SetSimulationSuspended`, carries a simulation ID and a Boolean suspension state. Replay
applies the same transition as `SetSuspended`, including wakes on resume. An unchanged state records no operation.
Loading a checkpoint restores participation without waking linked chunks. The container format version remains 1.

Two optional sections can follow the operations. The serializer writes each one only when it has an entry, so a file
without it keeps its exact bytes. A reader that does not know a section skips it.

- Section 4 is the hash trail. It holds the hash count, then each hash's tick, operation sequence, and digest. The
  reader rejects a trail whose positions do not match the recorded ticks and operations.
- Section 5 holds simulation names from `NumosWorldReplayDocument.SimulationNames`. It holds a count, then each
  simulation's index, generation, and name, in ascending id order. A key can name a simulation that the recording
  creates later. The reader rejects an invalid id, an id out of order, and a repeated id. The names are display
  labels, so they never enter a checkpoint or a state hash.

Readers reject unknown required versions, sections, opcodes, and configuration keys. `NumosReplayReadOptions` sets the
payload limits. The reader checks each length against the bytes left before it allocates, so a corrupt file cannot make
it allocate more than the file holds.

### Values and fields

- Integers are little-endian at their own width.
- Floats are their raw IEEE 754 bits.
- A nullable value is a presence byte followed by the value.
- A string is an `int32` UTF-8 byte length followed by the bytes.

A generated state payload is a run of fields. Each field is an `int32` id, an `int32` length, and the bytes of the
field, in ascending id order. A field's id is FNV-1a (32-bit) over the UTF-8 bytes of its wire name, with the sign bit
cleared and 0 mapped to 1, so ids stay positive. `NumosState.FieldId` computes the same value at run time. The wire name
is the member name unless `[NumosSerialize("Name")]` gives another one, so a rename that passes the old name keeps the
id. Two members of one type with the same id fail the build (`NUMOSSTATE005`).

A nested value is a length followed by its own fields. A reader skips ids it does not know and gives missing ones
their default. Gas references are written by name and resolve against the gas registry decoded just before them. A
name the registry lacks is an `InvalidDataException`.

The state hash reads the same encoding, except the field and object lengths, which follow from the content. A loaded
checkpoint lacks the solver type, so the hash takes a solver state payload as one opaque field, length included. A
hand-written solver configuration has no wire format and contributes its own `ComputeStateHash()`.

### Solver configurations in the file

A configuration appears in two places: the checkpoint's applied configuration and every recorded configuration
change. Both hold the `AtmosConfig` payload (scalars and the gas registry), then the solver configurations in the
ordinal key order of the snapshot.

In the checkpoint the solver configurations sit inside the world's `Config` field, as nested objects whose lengths the
framing supplies. A recorded change writes an `int32` length and the `AtmosConfig` payload, then:

```text
int32  count
repeat count times:
  string key        (int32 UTF-8 byte length, then the bytes)
  int32  length
  bytes  payload    (the generated state payload)
```

A configuration whose decoded `Key` disagrees with the key it was saved under is corrupt data.

### Gas components in the file

Gas components travel with the gas registry, so the checkpoint's configuration and every recorded configuration change
carry them, and the state hash covers them. The registry payload writes every gas first, in gas-ID order, then the
components of each gas, in gas-ID order:

```text
repeat once per gas:
  int32  count
  repeat count times, in ordinal key order:
    string key          (int32 UTF-8 byte length, then the bytes)
    uint64 fingerprint  (the component type's SchemaFingerprint)
    object payload      (the generated state payload, length-prefixed like any nested value)
```

The reader rejects the keys of one gas out of ordinal order with an `InvalidDataException`.

### Solver state in the file

In the checkpoint, solver state is the world's `SolverStates` field, a list in pipeline order. Each entry is a record
with the solver's `Name`, its `State` payload as a length and the bytes, and the `SchemaFingerprint` of the solver type
as a `uint64`. A reader that finds no fingerprint reads 0. Each entry must name a solver in the checkpoint's solver
list, or the reader throws an `InvalidDataException`. A recorded solver state edit carries the name and payload without
a fingerprint:

```text
string name         (int32 UTF-8 byte length, then the bytes)
int32  length
bytes  state        (the generated state payload)
```

Simulation components are the `SimulationComponents` field of each grid checkpoint, in ordinal key order. Each entry
is a record with the component `Key`, the `State` payload, and the `SchemaFingerprint` of the component class. A
recorded component edit carries the simulation identifier, the key, and the payload. A recorded removal carries the
simulation identifier and the key:

```text
int32  simulation index
uint32 simulation generation
string key          (int32 UTF-8 byte length, then the bytes)
int32  length       (edit only)
bytes  state        (edit only, the generated state payload)
```

The reader rejects a blank component key and keys out of ordinal order.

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
`double`) and enums over them can be saved. Their bytes have no padding, and a big-endian host swaps each element.
Numos rejects structs even when they contain no references and no padding, because nothing pins their layout. A
rollback field of any other reference-free type still works for in-memory checkpoints and
`AtmosWorldReplayTimeline.Restore`. Saving it fails with a `NotSupportedException` that names the key. A saved
`[ChunkComponent]` field of such a type is a build error (`NUMOSCOMPONENT006`), so only a field registered by hand can
reach this point.

A recorded chunk-data write holds the field's key, its element size, and the elements in the same byte order.

### Operation payloads

Most operations write their record's fields in primary-constructor order. The ones below have a hand-written codec or
reader checks:

- A classification operation ends with a `GasDisplacement` byte. The reader rejects an unknown value.
- A voxel set classification holds the classification, the displacement byte, and a chunk count. Each chunk then
  writes its position, a voxel count, and its voxel indices as `uint16` values. Chunks are in ascending
  `Int3.CompareXYZ` order and indices ascend within a chunk. The kernel sorts the list and drops repeats before it
  records, and the reader rejects any other order, so a set has one encoding. A set spans at most 1,000,000 chunks. The
  kernel and the writer reject a larger set with `ArgumentException`, and the reader treats a larger count as corrupt.
- A box edit holds the corner voxels, a parts mask, the classification, and the displacement byte (only when
  `AtmosVoxelBoxParts.Classification` is selected). It then holds the blocked-face mask (one byte), the permeability
  (one float), the two temperatures, and a gas list. The reader takes `Delete` when the displacement byte is absent.
  The mask byte and the permeability are written even when their parts are not selected. The permeability is then
  zero, and the reader checks it only when `AtmosVoxelBoxParts.Permeability` is selected.
- A blocked-faces operation holds the mask as one byte. The reader rejects a byte with bit 6 or 7 set.
- A permeability operation holds the value as a float. The reader accepts any float, and replay of an invalid value
  throws `ArgumentOutOfRangeException`, as the live call does.
- A gas volume operation holds the chunk position, the voxel index, the requested host occupied volume as a float, and
  the `GasVolumeMode` as one byte. The reader rejects an unknown mode. A volume move holds both voxels and the
  requested volume.
- A mixture content operation holds the temperature, the cached pressure and heat capacity, and the amount of every
  channel of the cell's pool page in page order, zero amounts included. Replay creates channels in the recorded order,
  because channel order is part of the state hash. Replay of a create operation throws `InvalidOperationException`
  when the pool returns another slot or generation, because the replay has diverged.
- A solver command holds the stage name, the command id, and the arguments as a solver state payload with one field per
  parameter. A command recorded as thrown also holds the exception type name and a nullable state digest.
- A solver layout operation holds each entry's name, enabled flag, and `int32` interval.
