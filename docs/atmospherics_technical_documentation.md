# Numos Atmospherics: Physical Model and Architecture

This is the engine-agnostic reference for how Numos stores atmospheric state, advances it each tick, and keeps the
result stable and deterministic. Pressure, thermodynamics, phase changes, and energy transfer use explicit SI units
throughout: pascals, kelvins, moles, joules, and cubic metres.

> **Revision**: 2026-12-08

---

## Contents

1. [Goals](#1-goals)
2. [How the pieces fit together](#2-how-the-pieces-fit-together)
3. [Atmospheric state](#3-atmospheric-state)
4. [One tick, start to finish](#4-one-tick-start-to-finish)
5. [Moving gas with the Euler model](#5-moving-gas-with-the-euler-model)
6. [Legacy transport](#6-legacy-transport-atmostransportmodellegacy)
7. [Heat](#7-heat)
8. [Condensation](#8-condensation)
9. [Sleep](#9-sleep)
10. [Determinism, parallelism, and precision](#10-determinism-parallelism-and-precision)
11. [Portals, docks, and explicit links](#11-portals-docks-and-explicit-links)
12. [Extending the pipeline](#12-extending-the-pipeline)
13. [Networking, replication, and recording](#13-networking-replication-and-recording)
14. [Known limitations](#14-known-limitations)
15. [Porting guidance](#15-porting-guidance)

---

## 1. Goals

Numos simulates atmospheric gas dynamics for a space-station or sealed-environment game. Its priorities are:

1. Performance with auditable units. The simulation uses the ideal-gas law `P = nRT/V` with one configurable,
   uniform voxel volume. Pressure is stored in pascals, temperature in kelvins, amount in moles, and sensible energy in
   joules. The default transport is a compressible Euler finite-volume model, inviscid and without body forces
   (§5). The older cellular pressure-relaxation model stays available as a selectable approximation (§6).
2. Work-proportional cost. CPU time goes to regions with active pressure gradients. Stable rooms should cost
   effectively nothing. Under the Euler stage this is essential: a disturbed awake chunk costs tens of substeps per
   tick. An awake chunk at rest costs only a short test (§5.6), and sleep (§9) is what keeps a station affordable.
3. Engine independence. The core has no dependency on a game engine, rendering framework, or platform API. It is a
   standalone module driven from any engine's update loop.
4. Multi-gas support. Numos tracks any number of gas species with distinct physical properties. Memory is
   allocated lazily per gas, per chunk.

---

## 2. How the pieces fit together

### 2.1 Why interacting simulations share a world

`AtmosWorld` is the root of an interacting atmospheric system. It owns fixed-step time, one shared immutable physics
configuration, stable simulation registrations, the solver pipeline, and sparse topology such as portals and docks
(§11). Simulations that exchange gas or heat must agree on all of those, so they share one world.

Each `AtmosSimulation` is a separate storage domain, and every chunk has exactly one owning simulation. The
single-argument `AtmosSimulation` constructor creates a private one-simulation world for convenience. Multi-grid
integrations create their simulations through a shared world.

The world runs the pipeline. Each simulation's `AtmosKernel` owns its chunk lifecycle and the tick-local solver
context. The built-in stages live in `Numos.Solvers` and use only `Numos.API`, the same surface a custom stage
uses. A chunk (§3.1) is a fixed-size block of voxels. Numos registers, removes, and sleeps whole chunks.

### 2.2 How the pieces connect

```mermaid
graph TD
    WORLD["AtmosWorld (time, topology, pipeline)"] --> PIPE["AtmosWorldSolverPipeline"]
    WORLD --> SIM["AtmosSimulation (public facade, one per grid)"]
    SIM --> KERNEL["AtmosKernel (chunk lifecycle, tick context)"]
    DANGER["Numos.API.Dangerous (host access to chunk fields)"] --> CHUNKS
    PIPE --> EULER["EulerFlowStage (default transport, Numos.Solvers)"]
    PIPE --> ADV["AdvectionSolver (legacy, Numos.Solvers)"]
    PIPE --> VAC["VacuumCleanupSolver (Numos.Solvers)"]
    PIPE --> EXPL["ExplicitGasTransportSolver, ExplicitThermalTransportSolver (Numos.Solvers)"]
    PIPE --> BOUNDARY["BoundaryFlowSolver (legacy, Numos.Solvers)"]
    PIPE --> THERMO["ThermodynamicsSolver (diffusion + phase change, Numos.Solvers)"]
    PIPE --> THERMAL["ThermalBoundarySolver (Numos.Solvers)"]
    PIPE --> REACT["ReactionSolver (Numos.Solvers)"]
    PIPE --> CUSTOM["Host-registered stages"]
    KERNEL --> CHUNKS["AtmosChunk[] (tick snapshot)"]
    ADV -->|"Tick-tagged boundary batches"| BOUNDARY
    THERMO -->|"Tick-tagged boundary batches"| THERMAL
    CHUNKS --> GAS["GasChannel[] (SoA gas data)"]
    CHUNKS --> ROOM["VoxelRoomMap (classification)"]
    CONFIG["AtmosConfig (editable builder)"] -->|"Explicit immutable snapshot"| SIM
    REG["GasRegistry (GasProperties)"] --> CONFIG
```

### 2.3 Public and Dangerous API boundaries

Numos exposes two package-level integration surfaces:

| Package | Intended use | Compatibility                        | State access                                      |
|---------|--------------|--------------------------------------|---------------------------------------------------|
| `Numos.API` | Normal engine and game integration | Supported public contract            | Handles, validated operations, detached snapshots |
| `Numos.API.Dangerous` | Host code that seeds chunk fields outside the recording | No compatibility guarantee (for now) | Live, unrecorded chunk-field arrays |

Validated mutations keep pressure and heat-capacity caches, active-voxel indices, sleep state, and observable
revisions coherent. Solvers get the same guarantee. A solver cannot write gas or temperature storage directly, so no
stage can leave those invariants broken.

Every custom solver is registered through `simulation.World.Solvers` and receives an `AtmosWorldSolverContext`. Its
`AtmosSolverChunk` views from `context.Chunks(simulation)` read live gas, temperature, classification, and the pressure
and heat capacity caches. They also read and write the solver's own chunk fields. A stage changes gas and temperature
through a chunk writer (`chunk.BeginWrite`) or a transfer batch (`context.BeginTransfers`). Each commit stores the new
values and rebuilds the caches at once (§12.4). The built-in stages use the same calls.

The dangerous package has one call, `simulation.Dangerous().GetChunkField(handle, field)`. It hands host code the live
array of a chunk field outside a tick, transient fields included. Writes through it are not recorded (§12.3).

---

## 3. Atmospheric state

### 3.1 Chunks and voxel indexing

A chunk is a 3D grid of voxels, parameterized by `Width`, `Height`, and `Depth`. The default is 16×16×16, or 4,096
voxels. `AtmosChunkConstants.MaximumVoxelCount` caps a chunk at 65,535 so voxel indices fit in a `ushort`.

All per-voxel data is stored in flat 1D arrays indexed by:

```
index = x + (y * Width) + (z * Width * Height)
```

The inverse mapping is:

```
x = index % Width
y = (index / Width) % Height
z = index / (Width * Height)
```

Each chunk stores:

| Array               | Type                        | Description                                                                                               |
|---------------------|-----------------------------|-----------------------------------------------------------------------------------------------------------|
| `VoxelRoomMap`      | `FlatArray<int>`            | Classifies each voxel (see §3.3)                                                                          |
| `BlockedFaces`      | `FlatArray<VoxelFaces>`     | Faces of each air voxel that block gas flow (see §3.4)                                                    |
| `Permeability`      | `FlatArray<float>`          | How easily gas crosses each air voxel, relative to open air (see §3.4)                                    |
| `TotalPressure`     | `FlatArray<Pascal>`         | Cached pressure per voxel in pascals (Pa), rewritten by the transport stage and refreshed as state changes |
| `Temperature`       | `FlatArray<Kelvin>`         | Temperature in kelvins (K) per voxel                                                                      |
| `TotalHeatCapacity` | `FlatArray<JoulePerKelvin>` | Cached total heat capacity per voxel, in J/K                                                              |
| `IsVacuum`          | `FlatArray<bool>`           | Marks gasless voxels. Thermal conduction skips vacuum voxels.                                             |
| `ActiveAirIndices`  | `ushort[]`                  | Dense list of non-solid, non-void voxel indices in an awake chunk                                         |
| `ActiveGases`       | `GasChannel[]`              | Sparse array of gas-specific mole data (see §3.2)                                                         |

Chunks are keyed by an `Int3 GridPosition` in a `ConcurrentDictionary<Int3, AtmosChunk>` owned by the simulation's
kernel.

**Momentum.** The chunk itself stores no momentum. `euler-flow` keeps it in the `EulerMomentum` chunk component
(`numos/euler-flow/momentum`, in `Numos.Solvers.Euler`), one rollback field per axis. Each field holds the total
momentum of everything in the voxel, not a velocity. A solver derives the velocity as `p / m`, with `m` the voxel's
gas mass from moles and molar masses. The fields are authoritative state: they are checkpointed and hashed like any
rollback chunk field. A host writes them with `SetChunkData` or `WriteChunkData`, which record the write and advance
the chunk's revision. A host that writes into a chunk that can be asleep then wakes it. A chunk without storage for an
axis has zero momentum on it. The stage creates the storage the first time it writes a nonzero value.

The one invariant is that an empty voxel has zero momentum. The component clears on vacuum, so every path that empties
a voxel (vacuum cleanup, a solid or void classification, a mixture write that removes the last mole) zeroes it.
`euler-flow` also reads momentum on a voxel with no gas as zero, and a non-finite component as a zero vector. A bad
host write therefore cannot reach the flux. Adding gas leaves the stored momentum alone, which lowers the implied
velocity. Partial gas removal, gas reactions, and phase change do not scale momentum either. The derived velocity
`p / m` therefore rises when they remove mass, and the Euler stage clamps it with `MaxVelocity`. `euler-flow` reads
and writes the fields every tick (§5). The legacy transport stages leave them alone, so under that model they only
ever hold what the host wrote.

**Heat capacity, energy, and pressure.** A voxel's heat capacity, sensible energy, and pressure all follow from its
composition. Every gas uses an effective molar heat capacity at constant volume, falling back to a configured default
when the registry has no usable value:

```
c_fallback = isFinite(DefaultMolarHeatCapacityAtConstantVolume) && DefaultMolarHeatCapacityAtConstantVolume > 0
    ? DefaultMolarHeatCapacityAtConstantVolume
    : 5R/2
c_effective = gasIsRegistered && isFinite(MolarHeatCapacityAtConstantVolume) && MolarHeatCapacityAtConstantVolume > 0
    ? MolarHeatCapacityAtConstantVolume
    : c_fallback
C_voxel = sum(moles[g] * c_effective[g])
E_voxel = C_voxel * effectiveTemperature
P_voxel = totalMoles * R * effectiveTemperature / VoxelVolume
```

`C_voxel` is a total heat capacity in J/K, not a molar heat capacity. `E_voxel` is the sensible internal energy of the
voxel, which is why the model uses constant-volume heat capacity (`C_v`) rather than constant-pressure heat capacity
(`C_p`). `R` is the molar gas constant (`8.31446262 J/(mol·K)`, per the
[NIST reference value](https://physics.nist.gov/cgi-bin/cuu/Value?r)) and `VoxelVolume` is in m³, so `P_voxel` is in
pascals. `DefaultMolarHeatCapacityAtConstantVolume` defaults to the ideal-diatomic `5R/2` (`20.786... J/(mol·K)`).

The heat-capacity cache is updated whenever gas composition changes. When a gas-bearing voxel's stored temperature is
non-finite or nonpositive, pressure and energy calculations use `DefaultTemperatureFallback` as the effective
temperature. An invalid fallback is normalized to `293.15 K`. The next energy update stores the blended, diffused, or
phase-change temperature. Every energy update stores a finite, positive temperature. A result at or below 0 K stores
`DefaultTemperatureFallback`, and a non-finite result keeps the old temperature.

**Active air list.** Physics loops iterate the dense `ActiveAirIndices` list rather than every voxel. Waking a chunk
rebuilds the list by scanning all `VoxelCount` entries and keeping every non-solid, non-void voxel. The rebuild is
O(`VoxelCount`), or 4,096 entries for a default chunk. A host gas or temperature write to an awake chunk keeps the
list, because only a classification change or a wake from sleep changes it. All later work is proportional to the
active list.

### 3.2 Gas channels: one array per gas

Each gas species present in a chunk is represented by a `GasChannel`:

```
struct GasChannel {
    int GasId;
    float[] Moles;  // Length == VoxelCount, allocated per channel
}
```

- Lazy allocation. A channel is created the first time a gas is written to a chunk. A chunk containing only oxygen
  has one channel. A chunk containing oxygen, nitrogen, and plasma has three.
- Exact allocation. Each channel allocates its own `Moles` array of exactly `VoxelCount` entries, all zero.
  `Release()` drops the array.
- Growable channel table. `ActiveGases` starts with `AtmosChunkConstants.InitialGasChannelCapacity` slots (16). It
  doubles only when another distinct gas ID reaches the chunk. Existing per-gas arrays stay where they are, so the
  structure-of-arrays layout holds for any gas IDs and counts.

### 3.3 Voxel classification

Each voxel in `VoxelRoomMap` holds an integer that determines its behavior:

| Value | Constant              | Behavior                                                                                                                                     |
|-------|-----------------------|----------------------------------------------------------------------------------------------------------------------------------------------|
| `0`   | `RoomUnassigned`      | Open, pressurizable volume. Gas can exist here.                                                                                              |
| `> 0` | *(classification ID)* | Open, pressurizable volume. IDs are retained as topology metadata and do not partition solver work.                                          |
| `-1`  | `RoomVoid`            | Infinite sink / true vacuum. Gas entering this voxel is destroyed. Used for map boundaries or active vents. Pressure is always treated as 0. |
| `-2`  | `RoomSolid`           | Solid obstruction (wall/floor). Blocks gas flow and conduction completely.                                                                   |

A voxel that turns void loses its gas. A voxel that turns solid loses its gas too, unless the edit asks for
displacement (§3.3.1). A solid voxel that turns air starts as vacuum, and the transport stages fill it from its
neighbours. A move between two air rooms changes no gas.

#### 3.3.1 Displacing gas when air turns solid

A door that closes during play should not delete the air under it, or a room loses gas every time the door cycles.
Every classification edit takes a `GasDisplacement` mode. `Delete` (the default) removes the gas. `Displace` moves the
gas of each voxel that changes from air to solid into the first ring of voxels around the edit. The mode is part of
the recorded operation, and the rule reads only the state before the edit. Replay therefore reruns it exactly.

The rule lives in the kernel and not in a stage. It defines what a recorded host classification edit does, as gas
deletion and host gas injection do, and replay reruns it from the mode alone. It is not transport physics, so no layout
replaces it. A mod that wants another rule classifies with `Delete` and adds the gas itself through the host API.

`ClassificationDisplacement` in `Numos.CoreSim` runs in three phases, all between ticks under the kernel's state gate:

1. Gather, before any voxel changes. The sources are the voxels that the edit moves from air to solid. Two sources
   join one region when the face factor `k` (§3.4) between them is above 0. Each region pools its gas per gas ID, its
   heat capacity `C = Σ n·Cv`, and its internal energy `E = Σ n·Cv·T`, in double. Each voxel outside the edit that
   shares a face with `k > 0` with a source is a receiver of that source's region. Its weight `w` is the sum of `k`
   over those faces. Air and void voxels both qualify. A solid voxel has `k = 0`. A face into a chunk that is not
   registered has no receiver.
2. Store the classification. The chunk setters delete the sources' gas and reset their face data and their chunk
   fields that clear on vacuum, as with `Delete`.
3. Deposit. Each region with total weight `W = Σ w > 0` sends the gas in at `T_in = E / C`. An air receiver gets
   `n_g · w / W` of every gas `g`. A void receiver's share is dropped.

The deposit uses the chunk commit arithmetic (§12.4), so the receiver mixes at constant volume and conserves energy:

```
ΔE    = Σ_g Δn_g · Cv_g · (T_in − T_old)
T_new = T_old + ΔE / C_new
```

`T_old` is the receiver's stored temperature, or the configuration's fallback temperature when that is not a finite
positive value. Each receiver chunk gets one commit. The chunk then wakes, or clears its clear-on-wake fields when it
is already awake, and advances its revision. The revision makes the Euler static-chunk test see the new gas. The
receivers keep their momentum, so added gas at rest lowers their velocity.

The result does not depend on hash-map or call order. Sources, receivers, and the deposit sort by chunk position
(`Int3.CompareXYZ`) and then by voxel index. Each region takes the number of its first source in that order. Shares are
computed in double and stored as float, so the per-gas totals and the energy are conserved to float rounding per
receiver.

A region with `W = 0` loses its gas, as with `Delete`. That covers a sealed pocket, a region that fills its whole room,
and a region whose only exit is a portal or a dock.

**The box edit.** `EditVoxelBox` with a solid classification and `Displace` gathers the whole box before the first
chunk changes. It then runs every part of every chunk, and deposits once at the end. Every box voxel is in the edit, so
the receivers always lie outside the box. A per-chunk gather would push gas into a box chunk that a later chunk of the
same edit then fills. The other parts of the edit write box voxels only, so they never touch a receiver.

### 3.4 Blocked faces and permeability

Classification works on whole voxels. A thin window, a windoor, or an edge firelock blocks one edge of a tile and
leaves the tile's air in place. A plastic flap curtain or a grille lets some gas through. Two per-voxel chunk fields
describe these cases. `BlockedFaces` marks faces that gas cannot cross, and `Permeability` scales how easily gas
crosses a voxel. Both are checkpointed, and the host changes them only through recorded operations
([deterministic_replay.md](deterministic_replay.md)).

**The mask.** `BlockedFaces` holds one `VoxelFaces` byte per voxel. Bit `i` is the face toward direction slot `i`, in
the order −X, +X, −Y, +Y, −Z, +Z. That is the order of `AtmosSolverChunk.NeighborDirections`, so the opposite of slot
`i` is `i ^ 1`. Bits 6 and 7 are reserved, and every setter and reader rejects them.

The face between two voxels is blocked when either voxel blocks its own side of it. Setting a bit never writes to the
neighbour, so a thin window belongs to the voxel it sits in. Removing the window touches that voxel only. An air
voxel's bit toward a solid neighbour or toward a missing chunk still counts. It has no effect while the wall stands or
the chunk is missing, and it blocks the face once the neighbour is air.

**Permeability.** `Permeability` holds one float `φ` per voxel, relative to open air. `1` is open air and the default.
Rough starting points are `0.02` for a cracked window, `0.1` for a flap curtain, and about `0.7` for a grille. A
permeability must be a normal float in (0, 1]. Zero is not allowed, because the mask already seals a voxel. A
second way to say the same thing would give every stage two cases to handle. Subnormals are rejected so that the face
factor below never divides by infinity and never rounds to 0.

#### Only air voxels carry face data

A solid or void voxel always holds the mask `None` and `φ = 1`. Every stage can then skip the face data of a solid or
void voxel, and the face rule needs no case for a void neighbour. Each write path keeps the invariant:

- A classification edit that makes a voxel solid or void resets its mask and permeability. The same recorded
  operation deletes or displaces its gas. This covers the voxel and chunk setters, the classification part of
  `EditVoxelBox`, and the replay of each. A voxel that turns back into air has open faces until the host sends its
  data again.
- `SetVoxelBlockedFaces` and `SetVoxelPermeability` throw `InvalidOperationException` on a solid or void voxel, and
  record nothing.
- The `BlockedFaces` and `Permeability` parts of `EditVoxelBox` apply after its classification part and write air
  voxels only. `AtmosVoxelBoxEditResult.SolidOrVoidVoxelsSkipped` counts the voxels they skip, so painting faces over
  a room with walls in it is not silent.
- A checkpoint restore throws `ArgumentException`, and a `.numos` load throws `InvalidDataException`, for a chunk whose
  solid or void voxels carry face data. The same happens for a reserved mask bit or an invalid permeability.

There are two deliberate ways to stop flow out of a voxel. An air voxel with the mask `All` is a sealed pocket that
keeps its gas, such as a closed airlock or a holofan. A solid voxel holds no gas at all, and making a voxel solid
deletes the gas it held or pushes it out (§3.3.1). The gas in the voxel is the difference, so both exist. They match
SS14's two cases for a fully blocked tile ([using.md](using.md#map-space-station-14-airtight-data)).

#### The face rule

`VoxelFaceRule` in `Numos.CoreSim` gives the factor `k` of the face between a voxel `A` and its neighbour `B`:

```
k = 0                       if A or B is solid
k = 0                       if A and B are both void
k = 0                       if A's mask blocks the face, or B's mask blocks the opposite face
k = 1                       if φA = 1 and φB = 1
k = 2·φA·φB / (φA + φB)     otherwise, in (0, 1]
```

Gas that crosses a face passes through half of each voxel. The two halves act as resistances in series, so `k` is
their harmonic mean. The tighter side dominates. An open voxel beside a 0.1 flap curtain gives `k ≈ 0.18`. The code
evaluates `2 / (1/φA + 1/φB)`, which cannot underflow and gives the same float from either side. A face between air
and void takes the air side's value, because the void voxel holds `None` and `1`.

A stage reads the rule through `AtmosSolverChunk.GetFaceFactor(voxel, slot)`, or the overload that takes the neighbour
chunk for a face on the chunk edge. The host reads it through `AtmosSimulation.GetFaceFactor`. `ResolveNeighbors`
reports a face that a mask blocks as `AtmosVoxelNeighborKind.Blocked`, the same as a solid neighbour. Permeability
does not change its result.

**The open-chunk gate.** `AtmosChunk.RestrictedVoxelCount` counts the voxels with any mask bit or `φ < 1`. The setters
keep it, a restore rebuilds it, and it is not checkpointed. `AtmosSolverChunk.HasRestrictedFaces` reads it. Every
built-in stage tests the gate for the chunk, and for the neighbour chunk at a chunk face, before it reads any face
data. A chunk without restricted faces therefore runs the unscaled arithmetic, and its result does not depend on the
face fields. The legacy phases compile one copy per case through a struct type argument, so the open copy pays no
per-face test. A change to either field advances the chunk's `AirTopologyVersion` and revision, so cached Euler face
geometry rebuilds.

#### What each stage does with a face

| Stage | Blocked face (`k = 0`) | Partly open face (`0 < k < 1`) |
|---|---|---|
| `euler-flow`, bulk flux | A wall on each side. A blocked face toward void is a wall, not a sink. | Split by area into an open part and a wall part (§5.3). The mixture crosses as one fluid through the open area `k·o·A`, where `o` is the open fraction of occupied voxels (§5.3). |
| `euler-flow`, species diffusion | No exchange. | Each gas scales by `k_eff·o`, with `o` the open fraction of occupied voxels (§5.8). |
| `advection`, bulk flow and diffusion | No transfer. | Bulk flow scales each gas by its `k_eff` and converts with the face volume `o·V` (§6.1). Diffusion scales by `k_eff·o` (§5.8). The limiter uses `k_eff(k, f_max)` (§6.2). |
| `boundary-flow` | The face is skipped. | Bulk flow scales each gas by its `k_eff` and converts with the face volume `o·V` (§6.1). Diffusion scales by `k_eff·o` (§6.5). |
| `explicit-gas-transport` | Masks do not apply to a link. | The request scales by the face factor of the endpoints' `φ` (§11.1). |
| `thermodynamics`, `thermal-boundary` | No conduction. | Full conduction. |
| `explicit-thermal-transport` | Masks do not apply to a link. | Full conduction. |
| `vacuum-cleanup` | The neighbour does not count. | The neighbour counts as across an open face. |
| Sleep score and heat wake, both models | The face is not scored. | The face is scored as open. |
| Flame spread in `gas-reactions` | The flame does not cross. | The flame crosses. |

Permeability scales gas only. Conduction uses a heat-capacity-bounded relaxation (§7.2), not an area flux, so a partly
open face conducts the full amount and a blocked face conducts nothing.

**Graham's term.** A light gas leaks through a crack faster than a heavy one. Graham's law scales effusion through a
small opening by `1/√M`, so each gas gets the factor `f = √(M_ref / M)`, with `M_ref` the configuration's
`ReferenceMolarMass` (dry air, 0.02897 kg/mol). A face is only partly a small opening. Its resistance `R₀/k` splits into
the open-face part `R₀`, which every gas sees alike, and the extra `R₀(1/k − 1)` that the restriction adds. Only the
extra part divides by `f`:

```
k_eff = f·k / (f·k + 1 − k)
```

A narrow crack passes about `f·k`, and a wide grille barely separates gases. `k = 1` gives exactly 1, `k = 0` gives
exactly 0, and `f = 1` gives exactly `k`. Through a face with `k = 0.1`, hydrogen (`f ≈ 3.8`) gets `k_eff ≈ 0.30`, and
carbon dioxide (`f ≈ 0.81`) gets about 0.083. `TransportPhysics` in `Numos.Solvers` holds both formulas.

The legacy model applies `k_eff` to bulk flow and to diffusion. The Euler model applies it to species diffusion only.
Its bulk flux moves every gas in the proportion it has in the upwind cell (§5.3). A per-gas factor on that flux
would break the proportion. The two layouts differ here on purpose.

**The legacy limiter.** The conductance limiter of §6.2 sums one conductance per edge, but each gas now crosses an
edge with its own factor. The limiter scales each edge by `k_eff(k, f_max)`, where `f_max` is the largest Graham
factor among the gases the chunk holds, so the lightest gas. `k_eff` grows with `f`, so no gas moves a larger share of
an edge's flow than the limiter assumed. The bounds of §6.2 therefore hold for every gas. A heavier gas moves less
than the limiter allowed for it, which errs on the safe side.

### 3.5 Gas properties registry

A `GasProperties` struct defines each gas species. It holds the data that the engine itself needs:

| Field                               | Type     | Purpose                                                                                                                                                                                                                                             |
|-------------------------------------|----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Name`                              | `string` | Display name, and the key application code uses to address the gas                                                                                                                                                                                  |
| `MolarHeatCapacityAtConstantVolume` | `float`  | Molar `C_v` in J/(mol·K). Controls sensible internal energy during injection, gas flow, thermal diffusion, and condensation. Missing registry entries and non-finite or nonpositive values fall back to `DefaultMolarHeatCapacityAtConstantVolume`. |
| `LiquidId`                          | `int`    | Reserved integration ID. The built-in solver does not create liquid state or emit a condensation event.                                                                                                                                             |
| `MolarMass`                         | `float`  | Molar mass in kg/mol, used to convert moles to mass for density, momentum, and sound speed. Zero, negative, and non-finite values mean unknown and normalize to zero. Such a gas weighs `ReferenceMolarMass`.                                        |

Data that only the Numos stages read lives in two gas components from `Numos.Solvers` (see "Attach your own data to
a gas" in [using.md](using.md)). A gas without one of these components behaves as if each field of that component were
zero or `false`. It does not diffuse, the reaction stage gives it `DefaultThermalConductivity`, and it never condenses.
Numos stores the values as given, and each stage applies the rules below when it builds its table for a configuration.

`GasTransportProperties` (key `numos/gas/transport`):

| Field                  | Type    | Purpose                                                                                                                                       |
|------------------------|---------|-----------------------------------------------------------------------------------------------------------------------------------------------|
| `DiffusionCoefficient` | `float` | Effective species diffusivity `D_g` in m²/s (§5.8). Negative values clamp to zero. Non-finite values disable diffusion for the species.     |
| `ThermalConductivity`  | `float` | Reference thermal conductivity at 300 K in W/(m·K), read by the reaction stage. Non-finite and nonpositive values use `DefaultThermalConductivity`. |

`GasPhaseChange` (key `numos/gas/phase-change`):

| Field                         | Type    | Purpose                                                                                                                                            |
|-------------------------------|---------|----------------------------------------------------------------------------------------------------------------------------------------------------|
| `BoilingPoint`                | `float` | Normal boiling temperature (K) at `SaturationReferencePressure`                                                                                    |
| `CondensationEnabled`         | `bool`  | Enables this species in the condensation model                                                                                                     |
| `MolarEnthalpyOfVaporization` | `float` | Vaporization enthalpy in J/mol, used by Clausius–Clapeyron and converted to an approximate constant-volume internal-energy change for condensation |

The registry is a `GasRegistry` list indexed by gas ID. Zero is a valid gas ID.

### 3.6 Configuration and the per-tick snapshot

Tunable parameters live on an editable `AtmosConfig`. Construction and `SetAtmosConfig(...)` capture an immutable
`AtmosConfigSnapshot`. Later edits to the builder do not change the simulation until they are applied again. This
explicit apply boundary lets recording (§13) assign each configuration change a deterministic operation sequence.
A change to the voxel volume, the temperature fallback, or a gas's heat capacity rebuilds the pressure and heat
capacity caches. This covers every chunk that holds gas and every pooled `GasMixture`. The caches then match the new
configuration before the next stage reads them.

`AtmosConfigDefaults` exposes the default literals, and `AtmosPhysicalConstants` holds the immutable SI and reference
values. The update backlog limit (§4.1) lives in the internal `AtmosSolverConstants`. It is not runtime
configuration. `AtmosChunkConstants` holds the default chunk dimensions and initial capacities.
`VoxelClassification` defines the reserved room IDs once. Solver-owned settings, such as gas reactions, go in
`AtmosConfig.SolverConfigurations` rather than new top-level fields.

| Parameter                                  | Default | Description                                                                                                                                                                                                                                              |
|--------------------------------------------|---------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `GlobalTemperature`                        | 293.15  | Reference temperature (K) in the species-diffusion environment factor (§5.8). Non-finite or nonpositive values normalize to 293.15 K.                                                                                                                    |
| `DefaultTemperatureFallback`               | 293.15  | Effective temperature (K) used for pressure and sensible energy when a gas-bearing voxel stores a non-finite or nonpositive temperature. Invalid values normalize to 293.15 K.                                                                           |
| `DefaultMolarHeatCapacityAtConstantVolume` | `5R/2`  | Ideal-diatomic molar `C_v` in J/(mol·K), used for missing registry entries and non-finite or nonpositive gas heat capacities. A non-finite or nonpositive fallback value is normalized to the same value.                                                |
| `VoxelVolume`                              | 1       | Physical volume represented by each voxel (m³). Its cube root is the voxel edge length `Δx` used by diffusion and by the Euler stage's face area and substep length. Invalid values normalize to 1 m³.                                                                                                              |
| `SaturationReferencePressure`              | 101325  | Pressure (Pa) at which per-gas data such as each `GasPhaseChange.BoilingPoint` applies, and the reference pressure in the diffusion environment factor. Invalid values normalize to one standard atmosphere. |
| `ReferenceMolarMass`                       | 0.02897 | Molar mass (kg/mol) assumed for gases whose `MolarMass` is unset. Defaults to dry air. Non-finite or nonpositive values normalize to it.                                                                                                                 |
| `MinimumGasVolumeFraction`                 | 0.1     | Smallest gas volume that an occupied-volume write can leave in a voxel, as a fraction of `VoxelVolume`. Non-finite or nonpositive values normalize to 0.1, and values above 1 normalize to 1. |
| `RandomSeed`                               | 0       | Seed of `AtmosWorldSolverContext.Random`, an unsigned 64-bit integer. Every value is valid. The built-in solvers draw no random numbers, so only custom stages see it.                                                                                   |

**Gas transport settings.** The stages that move gas (`euler-flow`, `advection`, `boundary-flow`,
`explicit-gas-transport`, and `vacuum-cleanup`) share a `GasTransportConfig` entry (key `numos/gas-transport`) of
`SolverConfigurations`. They run with `GasTransportConfig.Default` when there is none. Each setting is normalized at
capture, and the entry is checkpointed, hashed, and saved in `.numos` archives like the Euler entry below.

| Setting                       | Default | What it does                                                                                                                                                                                                                                             |
|-------------------------------|---------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `SleepDelay`                  | 5 s     | Simulated time below `SleepEpsilon` before a chunk goes to sleep. The stages convert it to ticks with the tick rate, so the delay in seconds does not change with the rate. Positive infinity means chunks never sleep. NaN and negative values normalize to zero. |
| `SleepEpsilon`                | 3.5     | Maximum relative pressure difference considered "at rest" (% of the higher neighboring pressure). Invalid or negative values normalize to zero.                                                                                                          |
| `BulkFlowCoefficient`         | 0.125   | Legacy model and explicit links only: fraction `k` of a pressure difference requested as bulk flow per gas stage step (§6.1). Finite values are clamped to [0, 1] and the solver further caps them at 0.5. Non-finite values disable bulk flow.          |
| `DefaultDiffusionCoefficient` | 0.02    | Diffusivity in m²/s for gas IDs without a registry entry. Negative values clamp to zero. Non-finite values disable fallback diffusion.                                                                                                                   |
| `VacuumThreshold`             | 1 Pa    | Below this pressure, `vacuum-cleanup` zeroes a voxel's contents when every neighboring air voxel that no blocked face separates is also below the threshold. Invalid or negative values normalize to zero.                                                  |
| `DefaultLinkAreaFraction`     | 1       | Open fraction of a voxel face assumed for a portal or dock that declares no area (§11.1). Clamped to [0, 1]. 0 closes such links to gas transport.                                                                                                       |

**Thermal settings.** The thermal stages (`thermodynamics`, `thermal-boundary`, and `explicit-thermal-transport`)
share a `ThermalConfig` entry (key `numos/thermal`) of `SolverConfigurations`. They run with `ThermalConfig.Default`
when there is none. Each setting is normalized at capture, and the entry is checkpointed, hashed, and saved in `.numos`
archives like the entries around it.

| Setting                  | Default | What it does                                                                                                                                                                                                                                                                                                                                         |
|--------------------------|---------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `ThermalConductance`     | 0.05    | Effective per-face conductance in J/K per tenth of a second, the default thermal interval. A run at another interval scales it by its elapsed time (§7.2). Multiplying it by a temperature difference produces a candidate energy transfer, which is bounded for explicit-solver stability. Invalid or nonpositive values disable thermal diffusion. |
| `CondensationRateFactor` | 0.5     | Fraction of the heat-coupled equilibrium condensation amount applied per tenth of a second, the default thermal interval. A run at another interval compounds it over its elapsed time (§8.1). Finite values are clamped to [0, 1]. Non-finite values disable condensation.                                                                          |

**Gas reaction settings.** The `gas-reactions` stage keeps its flame and conductivity settings next to its reaction
lists in a `GasReactionConfig` entry (key `numos/gas-reactions`) of `SolverConfigurations`. It runs with
`GasReactionConfig.Default`, which has no reactions, when there is none. Each setting is normalized at capture, and the
entry is checkpointed, hashed, and saved in `.numos` archives like the entries around it. The stage reads the settings
once for each captured configuration.

| Setting                      | Default      | What it does                                                                                                                                                                           |
|------------------------------|--------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `FlameSpeedScale`            | 1            | Dimensionless multiplier on the speed of every flame kernel. Non-finite and negative values normalize to zero.                                                                        |
| `MinimumFlameSpeed`          | 0.01 m/s     | Slowest flame speed that still sustains a flame. Below it a flame kernel recedes, and a voxel that burns across its whole volume stops counting as ignited. Non-finite and negative values normalize to zero. |
| `IgnitionTransferEnabled`    | `true`       | Whether a fully ignited voxel may start a flame kernel in its face neighbors. A blocked face stops it (§3.4).                                                                          |
| `TransferSeedFraction`       | 0.01         | Fraction of a voxel that a transferred flame kernel starts with. Non-finite and negative values normalize to zero.                                                                    |
| `DefaultThermalConductivity` | 0.024 W/(m·K) | Thermal conductivity of a gas whose `ThermalConductivity` is not finite and positive. Non-finite and nonpositive values normalize to the default.                                      |

**Euler transport settings.** The `euler-flow` stage keeps its settings in an `EulerFlowConfig` entry (key
`numos/euler-flow`) of `SolverConfigurations` and runs with `EulerFlowConfig.Default` when there is none. The per-tick
snapshot resolves the entry once per capture, so the stage never searches the list on the tick path. Each setting is
normalized at capture. The settings are `[NumosSerialize]` members, so the entry is checkpointed, hashed, and saved in
`.numos` archives. Section 5
explains the physics behind them.

| Setting                   | Default   | What it does                                                                                                                                                                                                                                                                                  |
|---------------------------|-----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `CourantNumber`           | 0.5       | Largest fraction of a voxel a signal may cross per substep (§5.5). 0.5 is the positivity bound of the split first-order scheme: below it a substep cannot drain more gas than a voxel holds. Up to 0.8 is linearly stable with fewer substeps but can go negative next to vacuum. Clamped to (0, 1]. Invalid values normalize to 0.5. |
| `MaxSubstepsPerSecond`    | 1280      | Cap on substeps per second of gas time. Each call may run `ceil(cap · Interval / TickRate)`: 64 at 20 Hz, 22 at the default 16-tick interval at 960 Hz. 0 removes it. When it engages the call advances less gas time than its span (time dilation, §5.5) and `GetLastFlowDiagnostics()` says so. Negative values normalize to 0. |
| `SettlePeriod`            | 0.05 s    | How often the velocity floor, species diffusion, and sleep scoring run, as `max(1, round(SettlePeriod · TickRate))` ticks. At 20 Hz every call settles. NaN and negative values normalize to 0. |
| `VelocityFloor`           | 0.005 m/s | Speed below which a voxel's momentum is zeroed at the end of the tick, its kinetic energy becoming heat (§5.7). Without it a settled room sloshes at microscopic speeds forever and never sleeps. 0 disables it. A chunk slowed by a factor s uses this value divided by s (§5.11).                                                                                            |
| `SleepSpeed`              | 0.5 m/s   | Speed below which motion no longer holds a chunk awake (§9). A chunk that falls asleep has its momentum stopped and turned into heat. Motion wakes a sleeping neighbour only above `max(VelocityFloor, SleepSpeed)`. 0 keeps any motion above the floor awake. Invalid values normalize to 0. |
| `MaxVelocity`             | 5000 m/s  | Clamp on voxel speed, with a diagnostic counter. Expansion into vacuum tops out near 1700 m/s for room air, so the clamp only fires when a state has already gone wrong. Invalid values normalize to 5000 m/s.                                                                                              |
| `WakePressureDelta`       | 50 Pa     | Pressure difference across a chunk face that activates the inactive side (§5.6). 50 Pa sits above the acoustic pressure of slow residual ringing (0.12 m/s or less), so that ringing does not keep re-waking neighbours that just fell asleep. A sleeping chunk keeps smaller differences frozen in until something wakes it (§9). 0 wakes on any difference.                                                                                       |
| `AllMachCorrection`       | off       | Scales the pressure-dissipation term of the face flux by the local Mach number. Godunov fluxes dissipate at the sound speed, which smears slow flow. The fix keeps it sharp but removes the acoustic damping sleep relies on and admits checkerboards, so it is off until a scene needs it.                 |
| `Reconstruction`          | `FirstOrder` | How face states are built.                                                                                                                                                                                         |
| `MomentumDamping`         | 0 /s      | Exponential decay applied to every voxel's momentum on each call of the stage, `max(0, 1 − α·Δt_call)`. A stand-in for wall friction and furniture drag so a hallway does not ring at its acoustic modes indefinitely. 0 applies none.                                                                                       |
| `MaxSoundSpeedReduction`  | 1         | Largest factor α by which a calm group of chunks slows its sound speed to take α times fewer substeps (§5.11). 1 runs the unscaled solver. Values below 1 and non-finite values normalize to 1. Above 16 clamps to 16. |
| `FullSpeedPressureJump`   | 500 Pa    | Pressure difference across an open face above which a group runs at full speed. A slowed group returns above this value. A full-speed group slows only below half of it. Non-finite and negative values normalize to 500 Pa. |
| `FullSpeedVelocity`       | 2 m/s     | Gas speed above which a group runs at full speed, with the same half-value hysteresis. Non-finite and negative values normalize to 2 m/s. |

At the start of each tick the solver captures normalized inputs from the current `AtmosConfigSnapshot`. Built-in stages
use those values for the whole tick. Custom callbacks receive an `AtmosWorldSolverContext`. A config applied from a
callback waits in a queue, and the world applies it after the last stage of the tick. `simulation.Config` and every
stage see it from the next tick. Solver-originated
applications are deterministic internal work, so the recorder does not log them as external operations.

`AtmosConfigSnapshot.CalculatePressure` is the public form of `P = nRT/V`. It validates the temperature with
`GetValidatedTemp` and multiplies `n · T · R/V` in that order, the order of every built-in pressure write.
`MolarHeatCapacitiesAtConstantVolume` holds the `Cv` of each registered gas that the built-in stages sum.

### 3.7 Container and voxel gas mixtures

`IGasMixture` gives portable containers and individual voxels one interaction model without breaking the solver's
structure-of-arrays layout:

- `AtmosWorld.CreateGasMixture(volume, temperature)` returns a `GasMixture`, a handle to a cell in the world's mixture
  pool. Its `Volume` can change. It suits canisters, tanks, pipes, pumps, and temporary parcels. The caller disposes
  the handle. The same applies to the mixtures that `Remove`, `RemoveRatio`, `RemoveVolume`, and `Clone` return. These
  four calls allocate a pooled mixture even on a voxel mixture. A solver callback cannot allocate, so they throw during
  a tick. Use `TransferTo` or `TransferRatioTo` from a solver.
- `AtmosSimulation.GetVoxelGasMixture(...)` returns an `IGasMixture` capability over one live voxel. It exposes no
  spans, gas-channel arrays, or references into pooled solver memory. Its `Volume` is the voxel's gas volume, which is
  less than `VoxelVolume` when part of the voxel is occupied (section 3.8). A `Clone` gets the same volume.
- A solid voxel holds no gas, so its mixture reads `Volume` 0 and pressure 0, also in `GetSnapshot`. A void voxel reads
  `VoxelVolume`. This matches SS14, where a blocked tile has no air and space has the full cell volume. Writes to
  either throw `InvalidOperationException`, and so does a transfer that moves gas into one. `Remove`, `RemoveRatio`,
  `RemoveVolume`, and the transfers out of either move nothing. A pooled mixture needs a positive volume, so the empty
  mixture that `Clone` or a removal returns for a solid voxel has the full `VoxelVolume`.
- Every mixture belongs to one `AtmosWorld`. Transfers require both endpoints to be in the same world, so one applied
  configuration snapshot defines the gas IDs and molar heat capacities. A canister can transfer into a voxel of any
  simulation in its world, and a voxel can transfer into a voxel of another simulation.
- `IGasMixture` is a common capability surface, not an extension point. Transfer endpoints must be mixtures created by
  Numos. Numos rejects external implementations before either endpoint changes.
- A voxel capability records the chunk generation at creation. If the chunk is removed and recreated at the same
  position, the old capability becomes stale instead of retargeting to unrelated state.
- A `GasMixture` records a slot and a generation. Disposing it frees the slot and makes later use throw
  `ObjectDisposedException`. A restore can drop the slot, and the handle then throws `InvalidOperationException` until
  a restore or replay brings back the same allocation. `GasMixture.Id` holds the same slot and generation as a value.
  `AtmosWorld.TryGetGasMixture` turns it back into a new handle, also in a world that replayed the history.
- Pool cells are 256-cell pages of ordinary chunk storage, each with its own volume. The world runs phase change in
  the `thermodynamics` stage and reactions in the `gas-reactions` stage. A canister of hot fuel and oxidizer therefore
  reacts without any simulation in the world.
  Cells never exchange gas with each other or with a grid. Only a transfer or an explicit link (section 11.1) moves
  gas.
- A host that forgets to dispose a mixture keeps its slot until the world is disposed or a restore drops it. The pool
  has no finalizer, because finalizer timing would make slot allocation nondeterministic. While a mixture is live, a
  grid-only `AtmosSimulation.RestoreCheckpoint` throws.
- Every operation enters its locks in a fixed order, so it waits for an in-progress tick instead of racing it. A solver
  callback runs on the tick thread, so it can call mixture members. A worker thread that a callback starts must not
  call mixture members, because the tick thread holds the locks that the call needs.
  Multi-endpoint transfers capture and validate both results before committing, so a tick never observes a
  half-applied transfer.
- Solid and void voxels can be inspected but reject mutation. Disposing the world invalidates container mixtures.
  Disposing a simulation invalidates its voxel mixtures.

A pool page is an ordinary chunk, but no grid owns it. A mixture placed in a grid chunk would break in several ways.
Vacuum cleanup empties an isolated cell below 1 Pa. Sleep follows transport activity and clears the ignition fields.
Ignition transfer spreads fire to face neighbors, which would be unrelated canisters. All chunks of one grid also share
dimensions and one voxel volume. Outside the grid, a page runs only the per-cell stages, and each cell uses its own
`R / V`. A sealed cell whose volume equals the configured voxel volume therefore gives bit-identical results to a sealed
grid voxel.

Application code identifies gases by their registered names. Injection and mixture mutation reject unregistered gases.
The numeric overloads also validate registry membership. Names resolve against the world's current configuration, while
snapshots and replay retain numeric IDs.

The common surface exposes volume, temperature, pressure, total moles, sparse gas lookup, snapshots, proportional
removal, and transfer operations. `SetMoles` and `AdjustMoles` preserve the stored temperature for low-level tooling
parity. `AddGas` and transfers instead conserve sensible internal energy, using each gas's effective constant-volume
molar heat capacity. Pressure is always derived from `P = nRT/V` and cannot be set independently.

Injecting into a voxel directly with `AtmosSimulation.AddGasToVoxel` follows the same energy rule. It recalculates the
target voxel's total heat capacity from its gas composition before temperature mixing.

A vent also does flow work, because it pushes the gas in against the voxel's pressure. The voxel then gains the
enthalpy `n * (cv + R) * T_in` instead of `n * cv * T_in`, where `R` is the molar gas constant. Without that term, a
source cell fed by repeated `AddGasToVoxel` calls settles at `T_in / gamma`. `AtmosSimulation.VentGasToVoxel` takes
the same arguments and adds the enthalpy. It injects at the effective temperature `T_in * (cv + R) / cv`, so the
heat capacity still grows by `n * cv`. An empty voxel lands at `gamma * T_in`, the result for filling an evacuated rigid
tank.

Mixtures do not expose velocity. Read it with `EulerMomentum.GetVelocity`. That call divides the voxel's stored
momentum by its current gas mass (the sum of moles times molar mass) at the moment of the call.

The `Temperature` setter stores its raw value, also for tooling parity. Pressure and sensible-energy calculations
interpret non-finite and nonpositive stored temperatures through `DefaultTemperatureFallback`. Creation and
incoming-gas operations still require finite, nonnegative temperatures.

This example assumes that the registry holds a gas named `"Oxygen"`:

```csharp
using var canister = simulation.World.CreateGasMixture(volume: 0.07f, temperature: 293.15f);
canister.AddGas("Oxygen", moles: 2f, temperature: 293.15f);

IGasMixture voxel = simulation.GetVoxelGasMixture(chunk, x: 4, y: 3, z: 0);
float moved = canister.TransferTo(voxel, moles: 0.5f);
using GasMixture sample = voxel.RemoveRatio(0.1f);
```

The API follows the useful container semantics of
[SS14's `GasMixture`](https://github.com/space-wizards/space-station-14/blob/master/Content.Shared/Atmos/GasMixture.cs).
It replaces the globally sized per-mixture gas array with sparse container storage and locked SoA voxel access.

### 3.8 Occupied volume

Part of a voxel can hold something that is not gas, such as furniture, a tank that the host moves through a room, or
liquid. The gas in that voxel has less room. Numos stores the volume that each voxel loses as occupied volume, and the
commit loops compute the voxel's pressure from the volume that is left.

#### Two fields, one gas volume

Each chunk has two engine fields in m³, indexed like `VoxelRoomMap`:

- `HostOccupiedVolume` holds what the host takes. Only host calls write it, and they throw inside a tick.
- `StageOccupiedVolume` holds what stages take, such as liquid.

Two fields keep the two writers apart. A host reset sets the host field to 0 and leaves what a stage took. With `V` the
configured `VoxelVolume`, the voxel's gas volume is:

```
V_i = max(V − host − stage, V · MinimumGasVolumeFraction)
```

Only air voxels carry occupied volume. A classification change to solid or void resets both fields to 0, and the
fields store +0 for -0 so that equal states hash the same. Checkpoints carry both fields. Each chunk keeps a cache of
`V_i` and `R / V_i`, and a voxel without occupied volume gets the bits of the configured `PressurePerMoleKelvin`.

The cache holds `VoxelVolume` for a solid or void voxel, so its `R / V_i` stays finite, and stages do not read those
entries. Host reads follow the classification instead: `GetVoxelGasVolume`, `AtmosVoxelSnapshot.GasVolume`,
`AtmosConfig.GetGasVolume`, and a voxel mixture's `Volume` read 0 for a solid voxel, which has no room for gas, and
`VoxelVolume` for a void voxel.

#### The floor

`MinimumGasVolumeFraction` (0.1 by default) sets the smallest gas volume a write can leave. A write that asks for more
stops at the floor and returns what it applied. A configuration change can raise the floor above a voxel's stored
gas volume. The fields then keep their values and the cache reads the floor. A later write can give that voxel room
back, but it never takes more. There is no lower limit on an occupied volume, so a negative value grows the voxel past
`V`. The values only have to stay finite.

#### What a change does with the gas

The host names one of three modes (`GasVolumeMode`) for each change. "Shrink" means less room for the gas:

| Mode       | Shrink                                                                        | Growth                                                 |
|------------|-------------------------------------------------------------------------------|--------------------------------------------------------|
| `Compress` | Keeps the moles and heats the gas adiabatically.                              | Cools the gas adiabatically.                           |
| `Displace` | Keeps `p` and `T` and pushes the gas that no longer fits into the neighbours. | Keeps `p` and `T` and pulls the missing gas from them. |
| `Delete`   | Keeps `p` and `T` and deletes the gas that no longer fits.                    | Keeps the moles and `T`.                               |

Use `Compress` for a piston or a pressure pulse, `Displace` for furniture that appears or goes away, and `Delete` for
map loads. To move an object to the next voxel, use the move call (see "A move hands the gas to the voxel the object
leaves" below). A stage writes its field through `AtmosChunkWriter.ChangeGasVolume`, which always uses `Compress`. A writer
changes one chunk, so it cannot push gas into the neighbours as `Displace` does. The gas leaves afterwards, through
flow or through the stage's own transfer batch. Numos does not record stage writes, because replay runs the stage
again. Under each mode, the voxel then stores its pressure from its moles, its temperature and the new `R / V_i`. A
growth under `Delete` lowers the pressure, and flow fills the voxel again. A vacuum voxel only stores the field.

`Compress` treats the change as reversible and adiabatic. For a voxel with `N` total moles and total heat capacity `C`
in J/K:

```
T' = T · (V_old / V_new)^(N·R / C)
```

`N·R / C` is `γ − 1` of the mixture, so this is the ideal-gas isentrope `T·V^(γ−1) = const`. Numos computes it in double
precision. Halving the gas volume of air at 300 K (`γ = 1.4`) gives `300 · 2^0.4 ≈ 395.85 K`, and the pressure rises by
`2^1.4 ≈ 2.639`. Giving the volume back returns the first temperature and pressure to within float rounding.

`Delete` and `Displace` remove `n_g · (1 − V_new / V_old)` of each gas at constant temperature. The pressure
`(n · V_new / V_old) · T · R / V_new` is then the pressure before the change.

#### Displace pushes to the first ring and pulls from it

`Displace` moves the removed gas with the machinery of a classification edit (§3.3.1). The shrinking voxel is the only
source. It gives its removed share and stays air, and it is never a receiver. Receivers, face-factor weights, the share
of a void receiver and the deposit are the ones that a displacing classification edit uses. Numos gathers the share from
the state before the change, removes it from the voxel, and then deposits it.

A voxel with no receiver keeps the gas and compresses it, as `Compress` does. A displacing classification edit deletes
the gas in that case. Here the voxel stays air, so the gas has somewhere to be. A void receiver discards its share, as
it does for a classification edit.

A growth under `Displace` is the mirror of the push. The voxel pulls the gas that keeps its pressure from the
receivers that a push from it would use, with the same face-factor weights. If the voxel only refilled through flow,
the gas that flows in would compress the gas already in the voxel. A 0.3·V table that goes away from air at 293 K would
then leave its voxel about 30 K warmer. Gas that the pull moves keeps the temperature of its
supplier, so a ring at the voxel's temperature leaves every temperature as it was.

With `n` the voxel's total moles, the voxel wants `n · (V_new / V_old − 1)` moles. Each supplier `j`, with weight `w_j`
and `n_j` moles, gives the fraction `min(want · w_j / (Σw · n_j), 1/4)` of each of its gases:

- A void or vacuum neighbour gives nothing, and `Σw` counts only the suppliers.
- A neighbour whose pressure is below the voxel's gives nothing, so gas never flows uphill. A voxel that a `Compress`
  shrink left above its ring keeps its moles when it grows. A margin of 1e-5 of the voxel's pressure keeps a ring at
  the same pressure from dropping out by float rounding.
- The 1/4 cap keeps each supplier at 3/4 of its gas or more. A large growth beside a small ring then leaves a dip in
  the voxel and does not empty the ring.

A supplier keeps its temperature bits and loses pressure. Flow then refills the supplier, and that refill compresses
the supplier's gas in the same way. The pull thus spreads the dip over the ring and does not remove it. The voxel gets
the pulled gas through the deposit of a push, so it mixes at constant volume. Moles and energy are conserved to float
rounding. Only the voxel and its suppliers change. When the cap cuts a share, the voxel ends below its pressure, and flow fills the rest. With no supplier, the
voxel keeps its moles and `T`, as `Delete` does. Replay runs the same rule again from the state it reached.

For an object that appears or goes away, `Displace` is the whole model: the shrink pushes and the growth pulls. An
object that moves needs both at once, and two calls cannot give that. A reset of the left voxel followed by a shrink of
the entered voxel leaves dips in the ring. Flow refills them by compression. A 0.6·V tank that moves this way at 2 m/s
through a closed tube of air at 300 K swings its temperatures from 272 K to 319 K.

#### A move hands the gas to the voxel the object leaves

A real object that moves through air pushes the air ahead of it around itself into the space that it just left. At
walking speed the pressure changes by a few Pa and the temperature by about 0.002 K, and the gas volume of the room
does not change. `AtmosSimulation.MoveVoxelOccupiedVolume(from, to, volume)` models that in one step. The gas that no
longer fits in `to` goes straight into `from`, which gains exactly that room.

The call moves `v' = min(volume, max(host_from, 0), room_to)`, where `room_to` is the room in `to` above the floor. It
returns `v'`. A move of a voxel to itself, or one with `v' = 0`, changes nothing and records nothing. Any other move
does three things:

1. `to` shrinks by `v'` as `Delete` shrinks it. It keeps `p` and `T` and gives `n_g · (1 − V_new / V_old)` of each gas.
2. `from` grows by `v'` as `Delete` grows it, and then receives that gas through the deposit of a push. The gas mixes
   at constant volume, so `from` ends at the heat-capacity-weighted mean temperature.
3. The host field of `from` loses `v'`, and that of `to` gains it, through the same clamp and store as the other calls.

Moles and energy are conserved to float rounding. When both voxels hold the same gas at the same `p` and `T`, both keep
them: `T` keeps its bits, and `p` moves by a few ulps. A vacuum `to` gives nothing, so `from` only gains room. A vacuum
`from` takes the gas at the temperature of `to`. When stages hold `from` at the floor, its gas volume grows by less
than `v'`, and its pressure rises by the difference. Only the two voxels change. The call wakes both chunks and the
sleeping neighbour chunk across each chunk edge that a voxel is on.

Use two adjacent voxels, because the move carries the gas with no flow between. Each voxel keeps
`MinimumGasVolumeFraction` of its volume for gas, so an object larger than that room takes several voxels. The host
moves each of them with its own call. A 1.5 m³ tank in two 1 m³ voxels that crosses a room at 2 m/s with Euler flow
between the moves changes no temperature by more than 3.1e-5 K and no pressure by more than 0.008 Pa. Those are one
float step of each.

#### Reactions

The `gas-reactions` stage reacts an occupied voxel as a mixture cell of volume `V_i`. The concentrations `n_g / V_i`,
the moles that react in a pass (`rate · Δt · V_i`) and the thermal diffusivity use `V_i`. So does the ignited fraction
`sourceVolume / V_i` of `IgniteVoxel`, which treats the source volume as a volume of gas. The same spark thus ignites a
larger fraction of an occupied voxel.

The flame front measures its travel against the edge of the whole voxel, `cbrt(V)`. The model takes the occupied
volume as evenly spread through the voxel, so the gas has the cross-section `(V_i / V)·A` over the full edge `Δx`. A
front of depth `d` then burns `d / Δx` of the gas. An occupied voxel and a full voxel with the same concentrations and
the same ignited fraction therefore burn at the same pace. A mixture cell has no voxel around it, so its front crosses
`cbrt` of the cell volume, and a cell of volume `V_i` burns faster than an occupied voxel of the same `V_i`.

#### Cost

A world without occupied volume runs the scalar code of each commit loop and stage and gives the same bits as before.
A chunk with occupied volume costs more in two ways:

- The Euler stage scales each face that touches a voxel below `V` by its open fraction and adds a pressure term for
  each side (§5.3). The vector face kernel does this lane by lane, so it adds a few operations per face.
- The static skip (§5.6) compares concentrations, so it skips a furnished room at rest like an empty one. Each
  change wakes the chunk. A change that sets the gas moving makes the stage sweep the chunk at full cost until the
  motion settles.

A chunk with occupied volume takes the same substeps as a chunk without it (§5.5).

#### Momentum

Euler momentum (`EulerMomentum`) is content, so the engine cannot see it. It holds the total momentum of the voxel's gas
and clears only when the voxel becomes vacuum. A `Delete` or `Displace` shrink removes gas and leaves the momentum, so
the voxel's velocity rises by `V_old / V_new`. Every engine write that removes part of a voxel's gas does the same, such
as `IGasMixture.RemoveRatio` on a voxel. A receiver gets gas at rest and keeps its momentum, so its velocity drops. A
`Displace` growth works the same way in reverse. Each supplier keeps its momentum, so its velocity rises by at most 4/3.
The growing voxel gets the pulled gas at rest, so its velocity drops. A move does both: `to` keeps its momentum as a
shrink does, and `from` gets the gas at rest.
`Compress` keeps the moles and the momentum, so the velocity does not change.

---

## 4. One tick, start to finish

### 4.1 Fixed timestep accumulator

The simulation runs on a fixed timestep, decoupled from the rendering frame rate. `AtmosWorld.TickRate` sets the tick
length as `1 / TickRate` seconds. The rate defaults to `AtmosWorld.DefaultTickRate` (960 Hz). It must be a multiple
of 20 from 20 to 100000, so stage rates of 10 and 20 runs per second get whole tick intervals. At 960 Hz one tick lasts
about 1.04 ms, and a frame at 30 TPS holds 32 ticks.
`AtmosSolverConstants.MaximumUpdateBacklog` is 0.25 s.

`AtmosWorld.Update(elapsedSeconds)` adds the elapsed time to an accumulator. It clamps the accumulator to the backlog
limit, so a frame-rate drop cannot snowball into a "spiral of death." It then runs one world tick per whole tick length
the accumulator holds. The clamp allows 240 ticks at 960 Hz and five at 20 Hz. `Tick()` runs exactly one.

When no stage is due on a tick, the world takes an idle fast path. It advances time and the tick counter and skips the
solver work. Most ticks of a thermal-only or gas-only schedule are idle.

`SimulatedTime` is the atmospheric time that the world simulated, in seconds. It equals the tick count divided by the
tick rate.

### 4.2 The default stage order and schedule

A world tick snapshots the enabled stages, then runs each stage that is due once, with every simulation at the same
tick boundary. The engine holds no stage list of its own. A new world starts with `AtmosSolverLayoutCatalog.Default`,
which `Numos.Solvers` registers as `NumosLayouts.Euler`, or with the `AtmosSolverLayout` that the host passes. The
default pipeline has seven stages. A host can disable, reorder, or replace each one:

| Stage                        | Work performed                                                                                                             |
|------------------------------|----------------------------------------------------------------------------------------------------------------------------|
| `euler-flow`                 | Compressible Euler transport within and across chunks, then species diffusion (§5)                                         |
| `vacuum-cleanup`             | Empties isolated cells below the vacuum threshold (§5.8)                                                                   |
| `explicit-gas-transport`     | Sparse gas transport across explicit links flagged `GasTransport` (§11)                                                    |
| `thermodynamics`             | Intra-chunk thermal diffusion and phase changes, every 100 ms (§7, §8)                                                |
| `explicit-thermal-transport` | Sparse thermal transport across explicit links flagged `ThermalTransport`, every 100 ms, like `thermodynamics` |
| `thermal-boundary`           | Cartesian thermal transport across ordinary chunk boundaries (§7.3)                                                        |
| `gas-reactions`              | Per-cell gas reactions configured through a `GasReactionConfig` in `AtmosConfig.SolverConfigurations`                      |

`euler-flow` solves species, momentum, and energy per voxel with dimensionally split sweeps, an HLLC flux at every
face, and CFL substeps (§5). Faces between chunks are ordinary faces of the sweep, so there is no separate boundary
stage. `simulation.GetLastFlowDiagnostics()` reports what its latest run cost (§5.7).

`Numos.Solvers.AtmosTransportModel` names the two stage sets. The model is not stored on its own: it is implied by
which stages the pipeline holds. The world records that list and a restore adopts it, so a restored world runs the
model it was captured with.

`new AtmosWorld(config, NumosLayouts.Legacy)` or `world.Solvers.ResetToLayout(NumosLayouts.Legacy)` (or `SetLayout`,
which also works while recording) installs the legacy pressure-relaxation pipeline. It has eight stages: `advection`
in place of `euler-flow`, `boundary-flow` added after `explicit-gas-transport`, and the last four unchanged.
`vacuum-cleanup` follows `advection`.

| Legacy stage                 | Work performed                                                                                                             |
|------------------------------|----------------------------------------------------------------------------------------------------------------------------|
| `advection`                  | Intra-chunk bulk flow and species diffusion (§6.1–§6.4)                                                                    |
| `boundary-flow`              | Cartesian gas transport across ordinary chunk boundaries (§6.5)                                                            |

Gas reactions are documented at the configuration level on `GasReactionConfig`. The rest of this document covers the
other stages.

`Numos.Solvers` holds the stage names and rates in `NumosStages` and the two layouts in `NumosLayouts`. Each stage's
`[AtmosSolver]` declaration sets its rate, its `Description`, and, for `boundary-flow` and `thermal-boundary`, the
producer it `SharesIntervalWith`. The pipeline creates each stage of a layout from its `AtmosSolverCatalog` entry, as
it creates a mod's `[AtmosSolver]` stage. Every step of a default layout therefore reports
`AtmosWorldSolverKind.Catalog`.

That order is what the default pipeline ships with, not a numerical requirement. `explicit-gas-transport` and
`explicit-thermal-transport` are ordinary stages, not a side effect of the transport and thermodynamics stages. A host
can therefore disable Numos' own portal and dock physics without touching Cartesian flow. It can then register a
replacement in its place. See [Extending portal and dock transport](#extending-portal-and-dock-transport).

A host can enable, disable, or remove stages, and restore them with `ResetToDefaults` or `ResetToLayout`. It adds a
custom stage before or after any registered stage. The usual form is a class that declares its name, placement, and
rate:

```csharp
[AtmosSolver("game/reactions", After = NumosStages.EulerFlow, RunsPerSecond = 20)]
public sealed partial class GameReactionSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (AtmosSolverChunk chunk in context.Chunks(context.Simulations[0]))
        {
            // Read the chunk's gas through the view, then commit through chunk.BeginWrite (§12.4).
        }
    }
}

simulation.World.Solvers.Add<GameReactionSolver>();
simulation.World.Solvers.SetEnabled(NumosStages.Thermodynamics, false);
```

`Register` is the manual form. It takes a delegate or a host-owned instance with the same placement options:

```csharp
simulation.World.Solvers.Register("game/decay", context => Decay(context), after: NumosStages.EulerFlow);
```

§12 covers the rest of the extension surface.

Both layouts run `vacuum-cleanup` as its own stage. It is not part of `advection` or `euler-flow`, so a host can move,
disable, or replace it. Every built-in stage and every host write leave the pressure and heat capacity caches with the
bits of a full refresh. As a result, neither layout has a refresh stage. A custom stage writes gas and temperature
through a chunk writer or a transfer batch, which keep the caches current the same way (§12.4).

Some built-in stages hand boundary work to each other through internal tick-tagged batches: `thermodynamics`
publishes for `thermal-boundary`, and under the legacy model `advection` publishes for `boundary-flow`. That
producer/consumer link is an implementation detail, not a public stage boundary. `euler-flow` has no consumer.

#### Schedule and delta time

Every stage has an integer interval, the number of ticks between its runs. The world tracks each stage's next due tick
and last run tick. A stage runs on the first tick at or after its due tick. Its `DeltaTime` is the gap since
its last run divided by the tick rate, so the stage always integrates the time that actually passed.

The built-in intervals follow from runs per second, so they scale with the rate. The interval is
`max(1, TickRate / runsPerSecond)`, rounded down:

| Stage                                                              | Runs per second | Ticks at 960 Hz |
|--------------------------------------------------------------------|-----------------|-----------------|
| `euler-flow`                                                       | 60              | 16              |
| `advection`, `vacuum-cleanup`, `explicit-gas-transport`, `boundary-flow`, `gas-reactions`          | 20              | 48              |
| `thermodynamics`, `explicit-thermal-transport`, `thermal-boundary` | 10              | 96              |

The gas and thermal intervals are exact at every legal tick rate, because the rate is a multiple of 20. The
`euler-flow` interval rounds down when 60 does not divide the rate (1 tick at 20 Hz and at 100 Hz). Its CFL substeps
follow fast gas inside each run. A run on every tick picks up a new disturbance up to 16 ms sooner. But each run pays
a fixed cost to gather and write back its chunks. At 960 Hz a run on every tick costs up to twice as much for the same
gas time. `SetInterval(NumosStages.EulerFlow, 1)` restores it for a host that wants the shorter reaction time.

A custom stage takes its interval from the `RunsPerSecond` or `Interval` of its `[AtmosSolver]` declaration. A stage
registered with `Register` defaults to interval 1. `SetInterval` changes one stage. The schedule is checkpointed, so a
restored world runs the same stages on the same ticks.

A producer and its consumer must share an interval, because the consumer drains what the producer published in the
same tick. The pairs are `advection` with `boundary-flow`, and `thermodynamics` with `thermal-boundary`. The world does
not check this.

`IgniteVoxel` (an extension in `Numos.Solvers.GasReactions`) adds a source that lasts until the next `gas-reactions`
pass. A source added between passes can therefore wait up to 50 ms before it acts.

At 20 Hz the gas periods are one tick and the thermal period is two. The legacy stages give the same state at any rate
after the same simulated time.

### 4.3 How explicit transport fits into a tick

A world tick captures every simulation's pipeline before running any callback. It then advances every simulation
through its gas-transport barrier (`euler-flow`, or `advection` under the legacy model). Next it applies explicit gas
transport once across the compiled world edge set. Last it advances every simulation through thermodynamics and
applies explicit thermal transport on the thermal cadence. A stage that is not due on the tick is skipped.

Explicit gas transport therefore sees the state `euler-flow` left behind: after its last substep and its diffusion
pass. The default layout runs `vacuum-cleanup` between the two. `explicit-gas-transport` applies a link once per run
(every 50 ms by default) from that state, outside the substep loop. For that reason a link keeps the bounded duct law
instead of a face flux (§11.1). The gas a link moves sits in its destination until the next run of `euler-flow` picks
it up. At 960 Hz that is at most 16 ticks (about 17 ms) by default.

Later stages, including custom ones, always see the completed result of both transport passes. Registration order
cannot decide which endpoint of a link updates first, because the explicit solver computes every edge's request
before committing any of them.
[Writing a custom solver that touches portals](#writing-a-custom-solver-that-touches-portals) explains why this
matters for your own solver.

### 4.4 What a stage callback can't do

Numos rejects recursive `Tick` and `Update`, simulation disposal, and chunk registration or removal during a callback,
because they would invalidate the current chunk snapshot. Do these outside the solver tick.

A callback can edit the pipeline. The edit takes effect on the next tick, because the current tick already captured
its stage list.

---

## 5. Moving gas with the Euler model

`euler-flow` is the stage that moves gas under the default transport model. It solves the compressible Euler
equations (conservation of species moles, momentum, and total energy, with no viscosity and no body forces) with a
first-order finite-volume scheme. The scheme solves one HLLC Riemann problem per voxel face, and takes as many
substeps inside each call as the fastest wave demands. The class remarks on `EulerFlowSolver`, `EulerSweep`,
`HllcFlux`, and `EulerMixture` under `src/Numos.Solvers/Euler` carry the same arguments next to the code.

### 5.1 Why the legacy model can't carry a wave

The legacy model (§6) moves a fixed fraction of a pressure difference per stage step (50 ms by default). That is a
relaxation: the pressure field decays toward uniform and nothing remembers which way the gas moved. Without inertia it
cannot produce three things a station wants:

- A pressure wave that travels. A breach makes a front that crosses a room at the speed of sound, around 340 m/s.
  Relaxation smears it out at a few voxels per step.
- A reflection. Gas hitting a wall piles up and the pressure spike bounces back. A relaxation never overshoots, so
  nothing rebounds.
- A corridor that fills quickly. At `k = 0.125` an isolated pair loses 25% of its difference per step. A long hallway
  therefore equalises over many steps, not in the fraction of a second that sound takes.

Momentum as state fixes all three, and once momentum is state the natural solver is a compressible one.

### 5.2 Per-voxel state and derived quantities

The authoritative state is moles per gas `n_k`, temperature `T`, and the three momentum components
`P = (Px, Py, Pz)` (§3.1). Everything else is rebuilt from those at the start of every tick:

```
m = Σ n_k · M_k               mass, kg (M_k is the gas's MolarMass, or ReferenceMolarMass)
N = Σ n_k                     moles
C = Σ n_k · Cv_k              heat capacity, J/K
u = P / m                     velocity, m/s
K = ½ (Px·u + Py·v + Pz·w)    kinetic energy, J
E = C·T + K                   total energy, J (double)
p = N R T / V_i               pressure, Pa
γ = (C + N R) / C             adiabatic index of the mixture
c = sqrt(γ N R T / m)         sound speed, m/s
```

The closure is the ideal gas with constant per-species `Cv`, so internal energy is `C·T`. `Cp − Cv = R` per mole
makes `γ = Cp/Cv = (C + NR)/C` for the whole mixture. Air (`Cv = 5R/2`) therefore gives 1.4 and 343 m/s at 293 K. The
sound speed is formed as `γ·NRT/m` rather than `γ·p/ρ` because `1/m` is already computed for the velocities and the
volume drops out.

`V_i` is the voxel's gas volume (§3.8). The density `ρ = m / V_i`, the energy density `E / V_i` and the pressure use
it, and the pressure takes the voxel's `R / V_i` entry, so it matches the pressure that the commit stores. A face of
an occupied voxel lets gas through only on its open part (§5.3). A chunk without occupied volume uses the configured
`V` and `R / V` and does not read the per-voxel values.

`E` is a `double`. A cubic metre of room air holds about 250 kJ of thermal energy and about 60 J of kinetic energy at
10 m/s. A `float` subtraction `E − K` would throw away the low bits of the thermal part every substep. Species,
momentum, and fluxes are `float`.

The sums over `k` run in ascending gas id over the chunk's species list. `m`, `N`, and `C` are never transported on
their own. They are re-derived from the species after every update, so mass and moles cannot drift apart.

### 5.3 Face fluxes: HLLC, walls, vacuum, and species

A voxel is a finite-volume cell. Over one substep `Δt`, each conserved quantity `U` changes by the fluxes through its
two faces along the sweep axis:

```
U_i ← U_i − Δt · A · (F_{i+½} − F_{i−½})
```

with `A = Δx²` the face area and `F` the flux per unit area, positive from the lower coordinate to the higher one.
Each face flux is evaluated once and used by both of its cells, so what leaves one cell arrives in its neighbour
exactly. Moles, momentum, and energy are conserved to rounding.

**The HLLC face flux.** The flux through a face comes from the Riemann problem between the two cell states
`(ρ, u, p)` on either side. HLLC approximates its fan as three waves (left, contact, right) and returns the flux of
whichever of the four regions sits on the face. With Davis wave speeds:

```
S_L = min(u_L − c_L, u_R − c_R)      S_R = max(u_L + c_L, u_R + c_R)
a   = ρ_L (S_L − u_L) ≤ 0            b   = ρ_R (S_R − u_R) ≥ 0
S*  = ((p_R − p_L) + (a·u_L − b·u_R)) / (a − b)
p*  = (b·p_L − a·p_R + a·b·(u_R − u_L)) / (b − a)
```

The face sees `F(U_L)` if `S_L ≥ 0`, `F(U_R)` if `S_R ≤ 0`, and otherwise the star flux adjacent to the contact's
side.

The star pressure is evaluated as `½(p_L + p_R) + ½·w·(p_L − p_R) + a·b·(u_R − u_L)/(b − a)` with
`w = (a + b)/(b − a)`. Equal pressures then give `p* == p` bitwise and `S* = ±0`. A uniform gas at rest therefore
feels identical pressure on both faces of each cell and never develops a round-off wind. The form is also odd under
reflection (swap the cells, negate the velocities), so a mirrored tube produces the mirrored bits. The shortcut
`p* = p_L + a·(S* − u_L)` is only exact on one side and breaks that.

**Walls.** Four kinds of face are a reflective wall: a face into a solid voxel, a face that a mask blocks (§3.4), the
edge of the grid, and a face into a chunk that is not active this sweep (§5.6). The wall is the Riemann problem against
the cell's own mirror image. Its contact speed is exactly zero, so no mass, energy, or tangential momentum crosses,
and the only flux is the wall pressure:

```
p_wall = max(0, p + ρ·u_n·(u_n − S_L)),    S_L = −(|u_n| + c)
```

where `u_n` is the velocity toward the wall. At rest it is `p`, the same value an interior face of a uniform gas
carries. Gas running into the wall sees `p + ρ·u_n·(2u_n + c)`, the linearised reflected-shock pressure. Gas pulling
away sees `p − ρ·c·|u_n|`, clamped at zero.

**Partly open faces.** A face with factor `0 < k < 1` (§3.4) is split by area. The open part `k·A` takes the two-sided
HLLC flux. The rest, `(1 − k)·A`, is a wall, and each cell takes the wall flux of its own state over it:

```
F_lower = k·F_open + (1 − k)·F_wall(lower)
F_upper = k·F_open + (1 − k)·F_wall(upper)
```

The wall flux carries no mass, species, tangential momentum, or energy, so those cross only through the open part and
stay conserved. Only the normal momentum differs between the two sides, because each cell pushes on the wall with its
own pressure. A thin wall with `k = 0` holds a pressure difference indefinitely, and `k = 1` takes the open-face path
exactly. A face into void with `k < 1` is split the same way, with the vacuum state on the open part. These are the
faces between voxels without occupied volume. The next paragraph gives the general rule.

The code adds the normal momentum of each side as `F_wall·A + (F_open − F_wall)·k·A`. Gas at rest has
`F_open = F_wall = p`, so the second term is exactly zero and the face gives the bits of an open face, `p·A`. The two
products of `k·F_open + (1 − k)·F_wall` round on their own and can miss `p·A` by an ulp. That would give resting gas
momentum, and a uniform chunk with a partly open face would never become static.

**Faces of occupied voxels.** A voxel with gas volume `V_i < V` (§3.8) has the open fraction `s_i = min(1, V_i / V)`.
You can think of it as furniture spread evenly through the voxel, so the gas fills `s_i·A` of each face. A void
neighbour counts as `s = 1`. With the face factor `k`, the face flux `O`, and the wall flux `W_i` of side `i`:

```
o     = min(s_a, s_b)                                  open fraction of the face
A_o   = (k·o)·A                                        open area
A_w,i = ((1 − k)·s_i)·A                                wall area of side i
R_i   = p_i·A + (W_i − p_i)·A_w,i + (O − p_i)·A_o      normal momentum rate of side i
R_i   = p_i·A + (W_i − p_i)·(s_i·A)                    wall face
```

Mass, species, tangential momentum, and energy cross only through `A_o`, so both sides get the same rate and stay
conserved. At `k = 1` the wall term drops out. Each side also pushes with its own pressure on the rest of the face.
That is the `p·dA` term of a duct that narrows: it moves no mass. A wall face is a face into a solid voxel, a blocked
face, the grid edge, or a face into an inactive neighbour.

The code adds `R_i` from left to right. Gas at rest has `O = W_i = p_i` bitwise, so both differences are zero and
`R_i` has the bits of `p_i·A`. A face with `o = 1` (for a wall face, `s_i = 1`) takes the path of a chunk without
occupied volume. A voxel that is partly occupied therefore changes only its own faces.

The vector kernel has no wall part. A chunk with restricted faces, or one beside such a chunk, therefore solves its
faces one at a time. A chunk with a voxel below `V` and no restricted faces has `k = 1` on every face. There the
vector kernel scales the open flux by `o` and adds `R_i` for each side, lane by lane. It does the same operations in
the same order as the scalar path, so it gives the same bits. A boundary row of a Y or Z sweep takes the vector kernel
when it and the facing row of the neighbour are all air. A chunk without occupied volume beside an occupied one solves
that row one face at a time. The species and cell passes keep their vector kernels. At a chunk face both chunks read
the same `k` and `o` and solve the same open flux, so what crosses still matches bit for bit. A face into an inactive
neighbour is a wall whatever its factor.

**Void and trace cells.** A `RoomVoid` neighbour, and any cell with no mass or fewer than `MinimumTrackedMoles`
moles, is presented to the flux as the vacuum state (all zeros). The Riemann problem against vacuum is the expansion
fan: `a = −ρc`, `b = 0`, `S* = c/γ`, `p* = 0`, and a mass flux of `ρc/(γ + 1)`. For 1 atm air that is about
172 kg/(m²·s) against the 1.2 kg that a 1 m³ voxel holds. A voxel open to space therefore drains in roughly 8 ms. That
is a handful of substeps, not the seconds that the legacy 25%-per-step law takes.

Whatever crosses into a void voxel is destroyed. A trace cell keeps the moles it has and can only receive. Vacuum never
emits flux, and a face with vacuum on both sides returns zero before any division.

**Species.** Species are not solved per face. The face records which side is upwind (the side the mass flux is drawn
from) and the weight `w = A·G_mass / m_upwind`. The cell update then moves `w · n_k,upwind` of each gas. Every
species travels in the proportion it has in the upwind cell, and `Σ_k M_k·G_k = A·G_mass` holds to rounding. Mass
fractions obey a maximum principle, so no gas appears where there was none. This is the Larrouturou form of species
transport.

### 5.4 Dimensional splitting and sweep order

The stage handles three-dimensional flow by dimensional splitting. A substep is an X sweep, a Y sweep, and a Z sweep.
Each sweep is a complete one-dimensional update of every cell along that axis, which reads one buffer and writes the
other. Every face is then a one-dimensional Riemann problem, and every update is local to a pencil of cells. That
locality makes the parallel schedule in §10.2 deterministic.

Splitting is not symmetric: the axis swept last has slightly more say in the result. A fixed `X, Y, Z` order would
give a blast a visible preferred direction. The sweep order therefore cycles through all six permutations,
`XYZ, ZYX, YZX, XZY, ZXY, YXZ`, indexed by the sweep phase, a counter in [0, 6) that advances once per substep. It
carries across ticks, so ticks of one substep still walk all six orders. Over any six consecutive substeps each axis
takes each position twice, so the bias averages out. The phase is checkpointed, so a restored world sweeps in the same
order the original run did.

An axis one voxel long with no neighbour chunk on either side is skipped, which saves a depth-one map a third of its
sweeps. The two wall fluxes cancel for gas at rest, so the skip is exact. It is not exact for gas moving along that
axis, which a real sweep would decelerate against the wall. Such momentum can only come from a host write or a
checkpoint. The velocity floor or damping removes it at the end of the tick.

Within a sweep, work is cut into pencils. A pencil is a set of parallel lines that march along the sweep axis. X and Y
sweeps take one z-slab, and a Z sweep takes one y-sheet. A pencil first solves each of its faces once. It then updates
the species one gas at a time over all of its cells and sums the mixture as it goes. Last, it updates momentum and
energy per cell. Walking gas by gas keeps one row per gas in hand for the whole pencil instead of looking it up per
cell. The tangential momentum components follow the cyclic order `X → Y → Z → X`.

### 5.5 Substeps and the Courant number

An explicit scheme is only stable while no wave crosses more than a cell per step. The stage therefore cuts each call
into substeps sized from the fastest signal in any active chunk:

```
λ  = max over active cells of (max(|u|, |v|, |w|) + c)
Δt = min(CourantNumber · Δx / λ, remaining)
```

Occupied volume needs no factor in the step. A voxel with the open fraction `s_i` (§5.3) has a velocity area of at
most `s_i·A` on each face, so a wave changes its velocity no faster than that of a full voxel. Its open rate
`k·o·A / (s_i·V)` is at most `A / V`, because `k ≤ 1` and `o ≤ s_i`, so it also drains no faster. Between two walls
the wall rates of a voxel at any `s_i` add up to `2·CourantNumber = 1` per substep, as they do for a full voxel.
`AtmosFlowDiagnostics.MaxCourantNumber` reports `λ·Δt / Δx`.

`λ` is recomputed from the refreshed primitives every substep, and `remaining` is accumulated in `double`. The last
substep is whatever is left, however small, so the call lands on exactly its time step. Stretching the previous
substep to absorb the remainder would run it above the Courant number. A face next to vacuum depends on that margin.

Room air at 293 K (`c = 343 m/s`, `Δx = 1 m`) gives 1.46 ms substeps and about 700 per second of gas time (35 per
50 ms). Air at 1000 K needs about 65.

**Why 0.5.** For the split first-order scheme with the `max(|u| + c)` speed definition, `CourantNumber ≤ 0.5` is the
positivity bound. Each updated cell is a convex combination of the cells feeding it, so a substep can never drain
more gas from a cell than it holds. Values up to 0.8 are linearly stable and save substeps. But a face next to vacuum
can then produce a negative density, which the solver repairs and counts in the diagnostics.

**The cap.** `MaxSubstepsPerSecond` (1280 by default, 0 for none) stops the loop early. The limit for one call is
`ceil(cap · Interval / TickRate)`. That is 22 for the default 16-tick call at 960 Hz, 2 for a 1 ms call, and 64 for a
50 ms call. Stability does not change, because the scheme has no time history. But the call then advances less than
its time step of gas time, while thermodynamics, reactions, and everything else advance a full step. The flow
therefore slows down relative to the rest of the world. That is time dilation.
`AtmosFlowDiagnostics.SubstepCapEngaged` and `SimulatedSeconds` report it, and §14 covers its limits.

**The settle pass.** Some steps act per period, not per call. The velocity floor, species diffusion,
momentum settling, and the sleep decision run once every `SettlePeriod` (0.05 s, 48 ticks at 960 Hz). At the default
interval of 16 ticks that is every third call. The floor needs this because a gradient of a pascal or two accelerates
a voxel by far less than the floor in one short call. Per-call flooring
would zero that momentum before it built up. The stage counts the ticks since the last pass, and the count is
checkpointed. `MaxSubstepsPerSecond` keeps the substep budget per second of gas time
the same at every rate, and the sweep phase carries across ticks (§5.4).

**Worked example.** A 10 m room with its left half 1% over pressure launches a wave that crosses the room in about
30 ms, reflects, and rings. HLLC dissipates at the acoustic scale, so the fundamental mode decays with an e-folding
time of roughly 0.1 s. After 1 s the largest speed is below 1 cm/s and the largest pressure deviation is below 0.1%.
The velocity floor and the sleep metric (§9) then put the chunk to sleep.

### 5.6 Chunk faces and waking neighbours

A face between two chunks is an ordinary face of the sweep. There is no boundary stage and no reserve-and-merge pass.
Both chunks solve the shared face redundantly from identical inputs. Each side takes its own cell from its read
buffer and the other cell from the neighbour's read buffer (the derived primitive state and the species rows indexed
by gas id, never the neighbour's gas channels, whose order can differ). It calls the HLLC flux with the lower global
coordinate on the left. Two evaluations of the same pure function on the same bits give the same bits. Each chunk
applies its own `F_right − F_left`, and the result is exactly what the same tube would produce inside one chunk
(`TwoChunkSod_IsBitwiseTheSingleChunkTube` pins it, diagnostics included). Every chunk advances by the same global
`Δt`, so both sides of a face always see each other at the same gas time.

**Species rows.** Each active chunk's workspace carries a row per gas it holds. It also carries a row for every gas
that an active neighbour across a face of the sweep's axis holds. The tick thread merges the neighbour rows between
sweeps. A gas therefore always has a zero-filled row on the side it is about to cross into, and no worker creates one.
A zero row adds
nothing to a mixture sum (`x + 0·M` is `x` bitwise), so a cell's totals don't depend on how many absent gases its
chunk lists.

The write-back creates a channel for a row as soon as any voxel holds a positive amount of it, however far below
`MinimumTrackedMoles`. The sweep already debited the upwind cell, which can be in the other chunk, so dropping a
sub-threshold row would destroy that gas (`TraceGas_CrossingAChunkFaceIsConserved`).

**Activation.** A chunk that is asleep, awake with no gas, or skipped as static (below) has no workspace and is not
swept. An open face from an active chunk into such a chunk is a wall for that sweep. That is exact while the
neighbour is at rest at the same pressure (the wall flux is then `p`, the interior flux of a resting gas, and the mass
flux is zero either way) and wrong as soon as the two sides differ. So when a sweep meets such a face, it can request
the neighbour's activation. It does so if the pressures differ by more than `WakePressureDelta` (50 Pa), or if the
active side moves normal to the face faster than the wake speed, `max(VelocityFloor, SleepSpeed)`. Slower motion
reflects off the wall and carries no gas into the neighbour. The wake speed is at least `SleepSpeed` so that a ringing
neighbour does not wake a chunk that just fell asleep (§9).

Requests apply on the tick thread after the barrier that ends the sweep. The stage wakes the chunk if it is asleep,
gathers its live fields (exact, because nothing wrote them in this tick), and inserts it into the active list in
canonical order. The sweep includes it from the next sweep on at the current substep's `Δt`. The next substep's `Δt`
accounts for its sound speed.

A pre-pass right after the initial gather runs the same test over every boundary face, from the live `TotalPressure`
of both sides. It repeats the test for each newly activated chunk until the set is closed. A pressure staircase across
several sleeping chunks therefore wakes all of them before any gas moves. Only a front that arrives mid-tick pays the
one-sweep wall latency. Activation is derived from the chunk fields and the configuration and is never recorded.

Both tests start from an active chunk, so they never see a sleeping chunk whose neighbours all sleep. Heat can still
reach such a chunk through a thermal portal or dock. Heat never wakes a chunk by itself (§7). A heat-only commit on a
sleeping chunk moves its `SleepStamp` to the next odd value instead, and a fall moves it to the next even value.

Before it binds its chunks, the stage looks at each sleeping chunk whose stamp differs from the one in its
`TransportHeatCheck` component. `advection` shares that component (§9). The stage checks a chunk with an odd stamp. It
wakes the chunk when a face between two of its air voxels, with no mask on it, differs in pressure by more than
`WakePressureDelta`. A chunk that stays asleep stores its stamp, so the next heat triggers the next check. A fall alone
leaves an even stamp, so it triggers no check, and a frozen-in step does not wake the chunk without heat.

Both values are checkpointed, so a restored world checks the same chunks. The world's `SleepRevision` advances with
every stamp and on every restore. It tells the stage when to look, so a run with no new stamp costs one compare. A
single cell heated through a portal at 0.5 J/K wakes its chunk 208 ticks after the first heat at 960 Hz
(`EulerHeatWakeTests`).

The check reads only faces inside the chunk. A face into a sleeping neighbour can hold a step that was frozen in when
both chunks fell asleep (§9). The heat did not cause that step. A step frozen in inside the chunk still wakes it at
the first heat. A chunk heated evenly stays asleep.

**Static chunks.** A resting room would otherwise pay the full substep cost every tick until its sleep timer runs
out. The stage skips an awake chunk when a sweep could change it by no more than float noise. "Float noise" here is the
relative tolerance `τ = 1e-6` (`EulerStaticChunk.RelativeTolerance`). It is a constant, not a configuration field.

A chunk is static when all of these hold, tested on the live fields at tick start. The first air voxel is the
reference `r`:

1. Every air voxel has exactly zero momentum. `-0` counts as rest and NaN as motion.
2. Every air voxel has `|p_i − p_r| ≤ τ·p_r` and `|T_i − T_r| ≤ τ·T_r`. A NaN or an infinity fails.
3. For each gas, a reference holding `+0` moles needs `+0` in every voxel. Otherwise every voxel has
   `|n_i/V_i − c_r| ≤ τ·c_r`, with `c_r = n_r/V_r` and `V` the voxel's gas volume. The concentration, not the mole
   count, is compared, so a furnished voxel with less gas volume and proportionally fewer moles passes.
4. The reference voxel is a finite gas cell, no air voxel is trace, and no open face leads into void. The trace test is
   the rule of the gather: no mass, or fewer than `MinimumTrackedMoles` moles. The trace limit is a mole count, so a
   voxel with a small gas volume can be trace where the reference is not. Conditions 2 and 3 already reject a NaN or
   an infinity, so the other voxels need no primitive conversion.
5. Across every open face into a registered neighbour chunk, asleep or awake, the neighbour cell meets conditions 2
   and 3 against this chunk's reference, with its own gas volume. A gas the neighbour has no channel for counts as
   `+0`, and a neighbour gas this chunk has no channel for must be `+0` in every face cell. A face cell of an occupied
   neighbour must also not be trace.

A chunk whose cells share the same bits passes trivially. Its sweep gives it its own bits back, because the HLLC flux
of two equal resting states is the interior flux of a resting gas, and the wall flux is the same. For a chunk that
only passes within `τ`, the skip and the sweep differ by about `τ`. A sweep of such a chunk moves at most about `0.7τ`
of a cell's mass and gives speeds of at most about `5·10⁻⁴ m/s`. That is below `VelocityFloor`, so the next settle pass
zeroes them. Rooms whose fields carry a few float steps of noise, and furnished rooms (§3.8), are therefore skipped too.
The tests (§5.10) bound the gap between the two at a few `τ`.

The tolerance has three consequences that a configuration can expose:

- Each chunk has its own reference, so a line of static chunks can hold a gradient of up to about `2τ` per chunk. Over
  20 chunks at 101 kPa that is about 4 Pa. It is below `WakePressureDelta` (50 Pa) and far inside the steps that
  sleep already freezes in (§9).
- With `WakePressureDelta` below about `2τ·p` (0.2 Pa at 101 kPa), including 0, a swept chunk would wake a sleeping
  neighbour over float noise across their face. A skipped chunk does not.
- With `VelocityFloor` and `SleepSpeed` both 0, a swept noisy chunk would keep its tiny speeds and stay awake. A skipped
  one sleeps.

Static is not enough, because a source nearby can still reach the chunk.

*Reach.* A first-order split sweep moves information at most one cell per substep along each axis. The species
diffusion of a settle pass adds one more cell. A call runs at most `N` substeps (the per-call cap), so a disturbance
moves at most `N + 1` cells along each axis. Along an axis of `n` voxels it therefore stays within `R` chunks of its
source:

```
R_x = ceil((N + 2) / width)      R_y = ceil((N + 2) / height)      R_z = ceil((N + 2) / depth)
```

A chunk more than `R` chunks from the source along some axis has at least `R · n + 1 > N + 1` cells between it and
any source cell. Each axis has its own reach. One shared reach would be set by the shortest axis: for a 16x16x1 chunk
at 22 substeps that is 24 chunks in every direction, which would keep a whole station swept.

The sources are the chunks that are active after the pre-pass. From each source the stage walks the six face
directions through any registered chunk, asleep or awake. The walk never leaves the box of `R` chunks per axis around
that source. It crosses a chunk face only where some voxel pair across it is open. Both voxels must be air (a void
passes nothing on), and the face between them must not be blocked. A wall of solid voxels along a chunk edge therefore
stops the walk, and a sealed room stays skipped however close the disturbance is.

The walk misses nothing. A disturbance passes from chunk to chunk only through an open face, and every cell on its
path lies inside the box. A diagonal move inside one substep (an X sweep, then a Y sweep) passes through a cell of a
face-adjacent chunk, so the face walk covers it. The stage activates the static chunks the walk finds through the
normal path, and they join the pre-pass. They are not sources themselves, because they change nothing until a source
reaches them. The rest get no workspace. With `MaxSubstepsPerSecond` set to 0 there is no bound. The walk then has
no box and activates every static chunk that open faces connect to a source.

A skipped chunk can be next to an active one only behind a sealed face. That face is a wall for the sweep whether
the neighbour is swept or not. The sweep, the pre-pass, the diffusion boundary pass, and the sleep score read a
neighbour only across an open face. They compute the same bits either way. A skipped chunk stays awake. At the end of
the stage its sleep timer advances with the score `100·(p_max − p_min)/p_max`, in percent, over its air voxels and the
neighbour cells across its open chunk faces. That is the unit of the swept score (§9), and it is not less than the
score of any face that a sweep would compare. A chunk with the same bits everywhere scores 0. A noisy chunk scores at
most about `2·10⁻⁴` percent, far below the default `SleepEpsilon` of 3.5%, so it sleeps on the same schedule.

Its signal speed still counts toward the shared `Δt`. The stage computes the speed of the reference voxel only, with
the same arithmetic as the gather. When every air voxel has the bits of the reference in pressure, temperature, moles,
and gas volume, each voxel has that speed, and the substeps match those of a sweep. Otherwise the chunk reports the
reference speed times `1 + 8τ` (`EulerStaticChunk.SignalSpeedMargin`), which bounds the speed of each voxel:

```
c = sqrt(γ·R·T / M̄)
```

Within the tolerances each mole fraction is within about `2τ`, so `M̄` and `γ` are within about `2τ`, and `T` is
within `τ`. The square root halves the sum, so `c` is within about `2.5τ` plus a few float rounding steps. The fastest
voxel that the tests can build (more of a light gas, less of a heavy one, and a higher temperature) is about `0.94τ`
above its reference. A near-uniform skipped chunk can therefore make `Δt` up to `8τ` shorter than a sweep would. That
changes the substep count only when the count is at a boundary. `vacuum-cleanup` still visits a skipped chunk, because
that stage walks chunks and not workspaces. When every chunk is skipped the stage reports default
`AtmosFlowDiagnostics`.

The test is one read-only pass per chunk with an early exit, run in parallel. A grid of 128 resting chunks costs
about 0.4 ms per tick at 16 workers. A source near the grid adds one walk over its box.

Inside the chunk, conditions 1 to 4 read only the chunk's gas, temperature, pressure, room map, and gas volumes, and
the configuration for the signal speed. The stage stores the chunk version (generation and revision) at which they
last passed, with the signal speed and the pressure range of the chunk. It skips the scan while the version holds.
The cache is exact only while every write to those fields advances the revision. Supported mutations do, and so do the
chunk writer and the transfer batch, which are the only way a stage writes those fields. A stage that writes nothing to
a chunk leaves its revision alone, so a resting chunk keeps its cached test across the other stages.

Momentum is a public chunk field, and a custom stage can write it in place without `MarkChanged`. The momentum check
therefore runs on every call for a chunk with momentum storage. Creating that storage advances the revision, so a chunk
that had none when its test passed still has none. The face checks (condition 5 and void across a chunk face) and the
pressure range across the faces also run on every call, because a neighbour can change without touching the chunk. A
failed test is not stored. Restores clear the cache, and so do configuration changes, because the stored signal speed
depends on the molar masses and the voxel volume.

### 5.7 Trace cells, repairs, and the write-back

A cell with no mass or fewer than `MinimumTrackedMoles` (`0.0001 mol`) is a trace cell. The stage drops its momentum,
its energy is only `C·T`, and its primitive state is the vacuum. Its neighbours therefore see it as empty and only
push gas into it. The stage treats a cell whose heat capacity or energy overflows to a non-finite value the same way,
and counts it in `AtmosFlowDiagnostics.NonFiniteCellCount`. One corrupt voxel therefore cannot poison its neighbours
through the flux.

A species update that comes out non-finite is written as zero and counted the same way, so a NaN never reaches a gas
channel. A non-finite written-back pressure is counted too and scores as a gas-to-void face in the sleep metric (§9).

After the last substep the read buffer is written back to the chunk. Momentum below `VelocityFloor` (0.005 m/s) is
zeroed first, and `MomentumDamping`, if set, scales the rest by `max(0, 1 − α·Δt_call)`. Both run before the
temperature is computed, so the kinetic energy they remove becomes heat instead of vanishing. The floor runs once per
settle pass rather than per substep because zeroing per substep would stall every gradient below about 2 Pa/m. The
temperature is then

```
T = (E − K) / C
```

clamped at zero. A cell whose kinetic energy exceeds its total energy after a lossy rounding gets 0 K, which is not a
valid stored temperature. The write-back stores `DefaultTemperatureFallback` instead and counts the cell in
`NegativeInternalEnergyCount`. The write-back is a chunk writer's `SetState` with `U = E − K` (§12.4). The commit sums
the heat capacity and total moles in channel order, not gas-id order. It computes the pressure and the vacuum flag in
the same loop, so they match what every other stage writes bit for bit.

Two more repairs are counted: a species update that went below zero is floored (`NegativeMolesCount`), and a speed
above `MaxVelocity` (5000 m/s) is clamped (`ClampedVelocityCount`). All four counters are bug indicators rather than
physics. Expansion into hard vacuum tops out at `2c/(γ − 1)`, about 1700 m/s for room air.

### 5.8 Diffusion, vacuum cleanup, and momentum settling

The sweeps move species only with the bulk flow, so two gases at equal pressure on either side of a doorway would
never mix. After the write-back the stage runs species diffusion and a momentum post-condition, in
that order, on the chunk fields. The legacy model (§6) runs diffusion inside `advection` with the same kernel. Vacuum
cleanup is a separate stage in both models.

**Species diffusion.** Each voxel sends a fixed share of each gas to every non-solid neighbour across a face that no
mask blocks. Both voxels of a pair do this. The net exchange of gas `g` between `i` and `j` is then `q_g,i − q_g,j`,
from the richer voxel to the poorer. For a voxel with total pressure `P`, effective temperature `T`, and `n_g` moles
of gas `g`:

```
Δx    = VoxelVolume^(1/3)                                  // voxel edge length
f_env = (T / GlobalTemperature)^(3/2) * (SaturationReferencePressure / P) / Δx²
q_g   = min(D_g * f_env * n_g * DeltaTime, n_g / 7)    // moles sent to each non-solid neighbor
```

This is Fick's law on the grid. The flow through a face is `D_g * (A / d) * c * Δt`. For a cube the face area over
the neighbour distance is `Δx`, and the concentration is `n_g / Δx³`, which leaves `n_g / Δx²`. A room therefore
mixes at the same physical rate whatever the voxel size.

A voxel with occupied volume (§3.8) holds its gas in `V_i`, so its concentration is `n_g / V_i`. Gas also crosses only
the open part `o·A` of each face, with the open fraction `o = min(s_i, s_j)` and `s = min(1, V_i / V)` of §5.3. A face
into void takes `o = s_i`. The share of such a voxel is capped first and then scaled to its gas volume:

```
q_g = min(D_g * f_env * n_g * DeltaTime, n_g / 7) * (V / V_i)
```

Under the cap, `q_g·k_eff·o` is Fick's flux `D_g·f_T·(o·A / Δx)·(n_g / V_i)·Δt` through the open area, where `f_T` is
`f_env` without the `1/Δx²`. Each voxel of a face uses its own `V_i`, inside a chunk and across a chunk face. `o ≤ s_i`
gives `(V / V_i)·o ≤ 1`, and `k_eff ≤ 1`, so the six faces still take at most `6·n_g/7`.

The cap comes before the volume scale so that two voxels at equal temperature with the same concentrations exchange
nothing at any pressure. In thin gas both shares hit the cap, and each voxel sends `(c·V / 7)·o`. A cap after the
scale would hold the smaller voxel at `n_g / 7` and let gas drift into it. Unequal temperatures still exchange through
`f_env`, as they do between full voxels. A chunk without occupied volume computes `q_g` without the factor and with
`o = 1`.

`D_g` is the gas's `DiffusionCoefficient` (or `GasTransportConfig.DefaultDiffusionCoefficient` for unregistered
IDs), in m²/s. The `T^(3/2)/P` scaling is the kinetic-theory dependence of gas diffusivity: faster in hot, thin gas,
slower in cold, dense gas. At the reference temperature and pressure with 1 m³ voxels, `f_env = 1 m⁻²`. The default
`D_g = 0.02 m²/s` then sends `0.02 × 0.05 = 0.1%` of a voxel's gas to each neighbour per 50 ms. The `n_g/7` cap keeps
the six outgoing transfers below the inventory.

That default is about a thousand times molecular diffusivity in air and stands in for convective mixing the grid does
not resolve. Tiny deposits into an air voxel are suppressed when both the existing and the transferred amount stay
below `MinimumTrackedMoles`, and the source keeps that share. Transfers into void are lost. Energy travels at the
source temperature. Diffusion carries no momentum (a swap of species at equal pressure has no bulk velocity), so the
momentum arrays are untouched.

Each share across a face is multiplied by one face scale `k_eff·o` before the deposit test. `k_eff` is the gas's
factor for a partly open face (§3.4), and 1 for an open face. The voxel's own debit is the sum of the scaled shares it
sends, so the two sides of each face agree on the amount.

Inside a chunk this is the legacy `SpeciesDiffusionKernel`, run on the chunk fields and not on the Euler buffers. A
chunk at rest therefore diffuses bit for bit what `advection` would diffuse.

Across chunk faces it uses the same symmetric-face idea as the sweeps. For every open face between two active chunks,
both chunks evaluate `q_g` of both cells from the live fields. Each chunk applies the net to its own cell. The two
nets are exact negatives (`fl(x − y) = −fl(y − x)`), so nothing needs reconciling. Every chunk computes its face
amounts before any chunk applies them, because the cells one chunk writes are the cells its neighbour reads.

A face into a chunk that is not active exchanges nothing and does not wake it (§14). A void voxel across a chunk face
is a sink, as inside a chunk.

**Vacuum cleanup.** The `vacuum-cleanup` stage runs it, after `euler-flow` or `advection` in the default layouts.
Trace amounts of gas would otherwise keep chunks awake forever as they spread out. Voxels with
`TotalPressure < VacuumThreshold` (1 Pa) have all gas zeroed, but only when every orthogonally adjacent air voxel is
also below the threshold. A neighbour behind a blocked face does not count, and a partly open face counts as open.
Solid walls, void voxels, blocked faces, and missing chunks do not prevent cleanup. The complete pressure
field is classified before any gas is removed, so traversal order cannot turn neighbouring trace voxels into a
cascade. A low-pressure expansion front survives while it is next to pressurised gas. An isolated region goes once it
and all of its neighbours fall below the threshold. An emptied voxel has its momentum zeroed with the
rest of its state.

**Momentum settling.** Diffusion changes a voxel's mass, so the stage then restores the two momentum invariants on the
live fields. A vacuum or trace voxel carries no momentum. A voxel slower than `VelocityFloor` comes to rest, and its
kinetic energy turns into heat, as in the write-back. The sleep decision (§9) runs last, so it scores the pressures
diffusion left behind. Cleanup runs later, in its own stage, so the score does not see it. A chunk the stage just put
to sleep can therefore still hold gas that cleanup removes. `vacuum-cleanup` covers such a chunk once without waking
it (§9). A voxel that cleanup empties carries no momentum, because every path that empties a voxel zeroes it.

### 5.9 Species contacts and the mixing pressure

Species transport is upwinded by the contact speed, so a contact between two gases smears over a few cells
numerically. Where the two gases differ only in composition, the smeared cells stay at the pressure of their
neighbours to round-off. The same is true where they differ in `Cv` but sit at the same temperature. Where they
differ in both `Cv` and `T`, a mixed cell does not. With `ν` the mole fraction of gas A in it:

```
p'/p − 1 = ν(1 − ν)(1/T_A − 1/T_B)(Cv_B − Cv_A) / (ν·Cv_A/T_A + (1 − ν)·Cv_B/T_B)
```

This is the exact constant-volume mixing pressure of the two parcels, the pressure change real mixing would produce.
Numos accepts it: the mixing is physical, it just happens at the numerical rate of the contact smearing rather than
the molecular one. Second-order reconstruction would narrow the band of cells it affects (§14).

### 5.10 What the tests pin

The Euler integration tests live in `tests/Numos.Solvers.Tests/Euler`. Their numbers are the ones to check when
something changes:

- Sod shock tube (Toro test 1 mapped to a 1 kg/mol gas, 100 cells, five ticks): star-region pressure and velocity
  are within 0.35% of the exact Riemann solution (asserted at 2%), and star densities are within 3%. The L1 density
  error is under 0.03 per cell. Moles are conserved to `1e-6` relative and energy to `1e-4`.
- Wall reflection: air at Mach 0.1 into a wall gives the reflected-shock plateau `p/p0 = 1.1485` against the
  Rankine-Hugoniot value 1.1486. A 1 m/s pulse gives a rise of 414 Pa against the acoustic `ρ·c·u0 = 413 Pa`.
- Rest and drain: a uniform room with no source is skipped, so it is swept zero substeps and is bitwise static. It
  is bitwise static when swept as well. A tube open to void drains
  monotonically to below `MinimumTrackedMoles` with no negative moles. A trace cell next to air never more than
  doubles the substep count.
- Mixing pressure: a gas with `Cv = 200 J/(mol·K)` against air, both at `p0` and 10 m/s, holds `|p − p0|/p0 < 1e-5`
  over 200 substeps. The first mixed cell of a hot A | cold air contact matches the §5.9 formula to `1e-3`.
- Chunks and workers: the two-chunk Sod tube is bitwise equal to the one-chunk tube. Mirrored data gives
  mirror-equal bits. A corner blast across a 2×2×2 block of chunks keeps the cube's symmetry. The whole-chunk and
  tiled schedules agree bitwise at every worker count. The corner-blast digest is pinned per architecture, because x64
  and arm64 differ through `TensorPrimitives`' use of fused multiply-add (issue #87).
- Static chunks: a 70-chunk line has a pulse at one end and a hotter sea at the other, and ticks with diffusion and
  sleep on (`EulerStaticChunkTests`). It gives the same state hash and the same diagnostics every tick, with or
  without the static-chunk skip, at every worker count. Grids of flat and cubic chunks, sealed rooms, and sealed rooms
  with a door give the same bits too, at 20 Hz and 960 Hz. The tests skip exactly the chunks outside the per-axis box
  or behind sealed faces. Gas next to void is never static. Two gases at equal pressure keep mixing across a face.
- Static tolerance (`EulerStaticToleranceTests`): a shift of 0.5 τ in a concentration, the pressure, or the
  temperature of one voxel passes, and a shift beyond τ fails. Pressure is `c·R·T`, so the pressure and temperature
  cases fail at 4/3 τ with the other two quantities at 2/3 τ. `10⁻³⁰` mol of a gas the reference lacks fails. So does
  a half-volume voxel below the trace limit. An occupied neighbour within τ passes, and one 2 τ off fails. The skipped
  chunk reports the largest signal speed of its voxels, and the stored pass matches a rescan. A grid with up to three
  float steps of noise per voxel takes the same substeps with and without the skip and stays within 1.4 τ (asserted
  at 4 τ). A noisy chunk sleeps on the default schedule and stays awake under a threshold below its score. A restore
  mid-run follows the uninterrupted run bit for bit. A furnished room and a dragged tank are skipped.
- Cost: room air needs about 35 substeps per 50 ms of gas time. One dense awake 16³ chunk of it costs about 19 ms per
  50 ms single-threaded. That is why skipping static chunks (§5.6), sleep (§9), and the parallel schedule (§10.2) are
  not optional with this model. `benchmarks/README.md` has the cases.

### 5.11 Acoustic scaling: fewer substeps for calm rooms

A calm room spends most of its substeps resolving sound that nobody watches. At 293 K the Courant limit makes about 700
substeps per second of gas time, and a quiet room changes little in any of them. `MaxSoundSpeedReduction` (α) trades
that cost for slow motion. The idea is pressure-gradient scaling (Ramshaw, O'Rourke and Stein, 1985).

**The model.** For a uniform factor α ≥ 1 the Euler equations map onto themselves in scaled variables:

```
ũ = α·u        Ẽ = ρe + ½ρ|ũ|²        t̃ = t / α
```

The sound speed `c` is unchanged, so the signal speed `|ũ| + c` falls relative to the time the call must cover. The
existing HLLC sweep runs untouched on this valid gas state for `Δt / α` of scaled time, and takes about α times fewer
substeps. Mass and every species stay exact, because `F̃ · Δt/α = F · Δt`. Temperature and composition stay per
voxel, so a hot corner is still resolved.

**What a host sees.** Two effects follow, and both are physical consequences of the mapping.

- A pressure-driven transient plays in slow motion. A door opening or an expanding hot spot reaches the same end state.
  But its real velocity is α times lower, and it takes α times longer.
- A source-driven flow keeps its real velocity. A vent holds the flow it injects, so the pressure it needs grows with α.
  The near-field pressure of a vent therefore rises with α, and its ripples grow by α².

Scaling suits rooms that sit near rest. Do not use it where a host reads exact pressure waves or exact transient speeds.

**Groups.** One α for the whole simulation would let a single explosion force every quiet room back to full speed.
The stage instead splits the active chunks into groups. A group is a set of chunks joined by chunk faces that have at
least one open air face. Groups share no open face when the call starts, so they cannot exchange flux. Each group
picks its own α and needs no change in the kernel. A per-chunk α inside one connected volume does not work. The
boundary between a slow and a fast region reflects about 78% of the sound at α = 8.

Groups that picked the same α then run together as a batch. A batch has one substep loop, one time step, and one
parallel sweep over all of its chunks. A call has at most two batches in practice, one at full speed and one slowed.
Running every group on its own would serialize a station of one-chunk rooms and leave the workers idle. Each batch
starts its sweep from the same phase (§5.4), which keeps its result independent of the batches that ran before it.
After the last batch, the shared phase advances by the total substep count.

A chunk that wakes during a batch's loop joins that batch. Its links to workspaces of other batches are cut for the
rest of the call, so the face acts as a wall and conserves mass. Two slowed rooms bridged by a woken chunk share a
loop and cut nothing. The solver restores the links before the write-back.

**Choosing α.** A group runs slowed only when its state is calm. The stage measures two things on the gathered real
state: the largest pressure difference across an open face (`jump`, including faces to inactive chunks and to void),
and the largest cell speed (`speed`). A group that ran slowed on the last call returns to α = 1 when `jump` exceeds
`FullSpeedPressureJump` or `speed` exceeds `FullSpeedVelocity`. A group at full speed slows down to the maximum only
when both are below half of those values. The gap keeps a group from flipping every call.

**Changing α between calls.** Each chunk stores real momentum and the α it was last written with. A rise in α carries
the scaled velocity, because keeping the real velocity would add energy. A fall keeps the real velocity, because
carrying the scaled one would turn a 1.5 m/s draft into 12 m/s at α = 8. Both directions only remove kinetic energy, so
no sequence of switches can add any.

**The velocity floor.** The floor compares the solver's working velocity. A chunk written at factor s uses
`VelocityFloor / s` as its real-velocity threshold, in the write-back and in the settle pass. Without this a slowed
group would stop flow whose scaled speed is up to α times the floor. The slow expansion around a heated corner is an
example. `SleepSpeed` is not scaled.

**Static chunks.** A static chunk that the stage skips keeps its real signal speed. That speed still bounds the step of
every group, as it does without scaling (§5.6). A slowed group that borders a hot static chunk therefore gains less
than α.

---

## 6. Legacy transport (`AtmosTransportModel.Legacy`)

The pressure-relaxation stages are selectable (§4.2). `advection` moves
gas inside each awake chunk in two passes, bulk flow down pressure gradients and then species diffusion. The
`vacuum-cleanup` stage runs after it. `boundary-flow` carries the same bulk law across chunk faces. Diffusion and
cleanup are the kernels described in §5.8. The model never reads or writes momentum.

Advection is a first-order explicit cellular automaton, and those ring or blow up when a tick moves more than the
local state can absorb. The bulk-flow coefficient (§6.1) and the shared conductance limiter (§6.2) are what keep each
tick bounded.

### 6.1 How much gas a pressure difference moves

Given a pressure difference between two neighbors, how much gas should move this tick? Take voxel `i` at pressure
`P_i` next to voxel `j` at `P_j < P_i` (a void neighbor counts as `P_j = 0`). Numos requests a pressure-equivalent
transfer proportional to the difference, then converts it to moles at the source temperature:

```
k        = min(BulkFlowCoefficient, 0.5)
ΔP_req   = k * (P_i - P_j)
n_ij     = ΔP_req * VoxelVolume / (R * T_i)
```

For an isolated pair at equal temperature, `i` drops by `ΔP_req` and `j` rises by `ΔP_req`, so the remaining
difference is `(1 − 2k)(P_i − P_j)`. At `k = 0.5` the pair equalizes in a single step. A larger `k` would flip the
sign of the difference and ring, so the solver caps `k` at 0.5 regardless of configuration. The default `k = 0.125`
shrinks an isolated pair's difference by 25% per step.

Bulk flow only runs from high to low pressure. Each voxel computes its own outflows, and its inflows arrive as the
outflows of its higher-pressure neighbors.

**Voxels with occupied volume (§3.8).** Moving `n` moles at `T_i` closes the difference by
`n · R · T_i · (1/V_i + 1/V_j)`. Gas crosses only the open part `o·A` of the face, with the open fraction
`o = min(s_i, s_j)` and `s = min(1, V_i / V)` of §5.3. The face therefore converts with the face volume

```
V_f = o · VoxelVolume = min(V_i, V_j, VoxelVolume)
```

in place of `VoxelVolume`. One step closes the pair's difference by `k · V_f · (1/V_i + 1/V_j)`. That is the rate of
the Euler model through the open area `o·A`: `2k` for two voxels of the same `s`, and `1.1k` for `s = 0.1` beside a
full voxel. `V_f ≤ min(V_i, V_j)` keeps it at most `2k ≤ 1`, so the pair does not overshoot. The conductance takes no
separate factor `o`, because `V_f` already carries it. A face into void uses the source's own `V_i`. Numos computes
`R / V_f` as the largest of the two voxels' `R / V` entries and the configured `PressurePerMoleKelvin`. A face between
two chunks without occupied volume reads the configured `PressurePerMoleKelvin`, so those chunks keep their bits.

### 6.2 Keeping a voxel with many neighbors stable

The pair model is unsafe once a voxel has several neighbors. A voxel surrounded by six empty neighbors would request
`6k` of its pressure. A voxel fed by six neighbors could be pushed well past equilibrium by simultaneous inflows. This
is the classic checkerboard instability of aggressive explicit schemes. Numos rescales every edge with a shared
conductance limiter, the same idea as the thermal limiter in §7.2.

For each voxel and edge:

```
C_i  = n_i / P_i = V_i / (R * T_i)                         // capacitance, mol/Pa
g_ij = n_ij / |P_i - P_j| = k * V_f / (R * T_up)           // edge conductance, mol/Pa; T_up is the higher-pressure side
G_i  = k * C_i + sum over air neighbors (g_ij + g_ji) + sum over void neighbors g_ij
s_ij = min(1, C_i / G_i, C_j / G_j)                         // C_j / G_j is taken as 1 for a void neighbor
n'_ij = s_ij * n_ij
```

`V_f` is the face volume of §6.1: `VoxelVolume` between voxels without occupied volume, and the source's `V_i` into
void. The edge conductance and the bulk amount use the same `V_f`.

`n'_ij` is stored as a fraction of `n_i` and applied to every species in proportion to its mole fraction. Bulk flow
changes a voxel's amount of gas but not its composition.

The source term bounds total outflow by the voxel's inventory. Since `P_i − P_j ≤ P_i` and `G_i` exceeds the sum of
`i`'s own directed edges:

```
sum_j n'_ij ≤ (C_i / G_i) * sum_j g_ij * (P_i - P_j) ≤ (C_i / G_i) * P_i * sum_j g_ij < C_i * P_i = n_i
```

When `s_ij = 1` the same chain holds with `G_i ≤ C_i`. The neighbor term applies the same bound from the receiving
side, which limits how far simultaneous inflows can raise a destination in one tick. The self term `k C_i` and the
doubled air-edge count make both bounds strictly conservative.

In a chunk with restricted faces, the stage multiplies each gas's amount on an edge by its `k_eff`. The limiter scales
each edge conductance by `k_eff(k, f_max)` (§3.4). A blocked face is not an edge.

Cross-chunk boundary flow does not use this limiter (§14).

### 6.3 How the advection stage runs

**Scheduling.** When there are fewer awake chunks than workers (including the common single-dense-chunk case), the
solver builds one work list across all awake chunks and runs ordered parallel phases. Each phase partitions active
voxels into tiles. The tile size divides the total active-voxel count evenly across `Environment.ProcessorCount`
workers, so one dense chunk can occupy several workers. There is no separate per-gas dispatch, because a tile handles
every gas for the voxels it owns.

When the awake chunks already fill the worker pool, the solver runs the same phases sequentially inside each chunk and
assigns whole chunks to workers. This avoids global barriers. It also lets a worker return a chunk's scratch buffers
before taking another. Both schedules use the same source, direction, gas, and reduction order, so the choice never
changes simulation results.

**Derived state.** `advection` reads the pressure and heat capacity caches and does not recompute them. Every
commit and every host write through the supported API leaves them with the bits of a full refresh. The gas channels
are summed in channel order, and a voxel whose moles sum to zero or less is emptied. That rounding is part of the
replay state.

**Phases.** Each phase finishes before the next begins:

1. Resolve voxel state and topology. Every tile reads the refreshed pressure and total moles, derives capacitance
   (moles per pascal, `n/P`), and fills its six fixed neighbor slots. Solid directions stay empty. Void directions are
   marked as sinks. Fixed slots preserve the order `-X, +X, -Y, +Y, -Z, +Z` even when some directions are unavailable.
2. Compute and gather conductance. A source tile writes six directed edge conductances indexed by voxel and
   direction. A second phase lets each destination tile gather its own edges and the opposite edge of each active
   neighbor, in fixed direction order. This prevents concurrent additions to a shared voxel.
3. Compute bulk-flow fractions. Tiles compute each voxel's outward bulk transfer from the bulk-flow coefficient
   (§6.1) and scale it with the shared conductance limiter (§6.2). The result is stored as a fraction of the voxel's
   total moles per direction. The same pass records the maximum relative pressure difference used by the sleep system.
4. Gather bulk transfer. Each tile computes, for every gas, the net mole and sensible-energy delta of the voxels it
   owns. Each air neighbor whose outgoing fraction points at a destination credits it. The destination is debited once
   per direction it sends gas in. A transfer into void produces the debit but no matching credit, which is how gas
   leaves the chunk. Sources are visited in ascending voxel index (the three negative neighbor offsets, the voxel
   itself, then the three positive offsets). Per-gas energy is folded into one `double` per voxel in gas order.
5. Apply bulk deltas and fix diffusion transfers. The tile that gathered a voxel's delta performs all its
   persistent writes: composition, heat capacity, temperature, and pressure. It then computes, from that post-bulk
   state, how many moles of each gas the voxel will diffuse (§5.8). Every input is local to the voxel and final at
   this point. For that reason the tile fixes the amount here, and each of the seven destinations that read it does
   not compute it again. The chunk's sleep decision uses the bulk pressure differences from phase 3, before
   diffusion starts.
6. Gather diffusion. Each destination sums the transfers of its air neighbors and pays its own once per non-solid
   neighbor. The phase only adds, it does not recompute amounts. Source order and the energy fold match the bulk
   gather.
7. Apply diffusion and publish boundaries. Tiles apply the second delta set exactly as they applied the first,
   then publish. Each chunk publishes its boundary voxels into its own batch for `boundary-flow`, in
   parallel by chunk. `BoundaryFlowSolver` sorts the batches by chunk position before doing any cross-chunk work, so
   publication order is not observable simulation state.

Bulk application must stay before diffusion, because diffusion reads the pressure, composition, and temperature that
bulk flow produced. Each gather is a barrier away from its apply phase. A destination reads its neighbors' fractions,
moles, and temperatures, and those neighbors can belong to another tile.

### 6.4 Delta buffers and reduction order

The solver never applies mole and sensible-energy transfers within a chunk during the neighbor scan. Mole deltas are
voxel-major, stored at `activeIndex * ActiveGasCount + gasIndex`, so one voxel's whole composition delta is contiguous.
Sensible energy is a single `double` per active voxel, already summed over gases.

One voxel tile owns both the gather and the apply for its voxels. Exactly one worker writes and reads each delta slot.
The design needs no locks, no atomics, and no full-buffer clears between phases. The gather writes every slot it owns
and does not accumulate into it. The diffusion transfer buffer is the one scratch buffer a tile writes for
others to read. It is voxel-indexed at `voxelIndex * ActiveGasCount + gasIndex`. Like the fraction and neighbor-count
buffers, a tile writes it before a barrier and other tiles read it only after.

Floating-point order is fixed wherever several values meet. Each destination visits its sources in ascending voxel
index and each source's own contributions in fixed direction order. A single-threaded scatter over `ActiveAirIndices`
would produce the same order. Incident conductance gathers fixed direction slots, and per-gas energy is folded in gas
order. Parallel completion order therefore cannot change a result. Phase barriers keep bulk advection ahead of
diffusion. They also keep a gather from reading a neighbor's half-written fractions or moles.

All workspace arrays are rented from `ArrayPool<T>` and returned even when a phase throws.

### 6.5 Moving gas across chunk faces (`boundary-flow`)

Advection only moves gas between voxels of the same chunk. `boundary-flow` moves it across chunk faces, using the
boundary batches advection published. Each simulation's transfers go through one transfer batch with
`AtmosOverdraw.Share` (§12.4). The batch commits them in a fixed order, so the result matches a fully sequential merge
no matter how many workers ran.

Processing runs in two steps:

- Compute (parallel, one worker per source chunk). Each source chunk appends its transfers to its own lane of the
  batch. The step only reads chunk state, so its inputs are the post-advection state of every chunk.
- `Apply` (§12.4). The batch orders the lanes by chunk position, scales overdrawn debits, nets each voxel's records in
  that order, and commits each target chunk once.

For each boundary voxel, the compute step looks at every face that leaves the chunk:

1. Look up the neighboring chunk at `GridPosition + direction`. If it isn't registered, skip the face.
2. Map the out-of-bounds coordinate into the neighbor's local space: `nX = (targetX + neighborWidth) % neighborWidth`.
3. Skip the face if the target voxel is solid (or the source is solid or void), or if a mask blocks the face.
4. If the source pressure exceeds the target's (void counts as 0 Pa), request bulk flow
   `k * (P_source − P_target)` as in §6.1, converted to moles at the source temperature with the face's `V_f`. The
   source reads the target's gas volume from the neighbor chunk. Boundary flow does **not** apply the conductance
   limiter from §6.2.
5. For each source species, combine bulk flow with the same diffusion amount the voxel uses inside its chunk (§5.8):
   ```
   molesAdvected = n_bulk * (sourceMoles / totalMoles)
   molesDiffused = min(D_g * f_env * sourceMoles * DeltaTime, sourceMoles / 7)
   molesMoved    = min(sourceMoles, molesAdvected + molesDiffused)
   ```
   Across a partly open face both amounts are first multiplied by the gas's `k_eff` (§3.4). When either chunk has
   occupied volume, the diffusion amount is capped first and then multiplied by the source's `V / V_i` and by
   `k_eff·o`, in the order of §5.8. A face into void takes `o = s_source`.
   Diffusion is evaluated even when bulk flow is zero or points the other way. The neighbor's own boundary event sends
   its share back, so the net diffusive exchange is the difference, as it is inside a chunk. A deposit that would
   leave the target below `MinimumTrackedMoles` is dropped.
6. Append the moved moles as a move from the source voxel to the target voxel, or as a vent when the target is void.

Each face computes its request from the same source moles. A voxel with two or three outward faces can therefore ask for
more of a gas than it holds. The batch then scales every debit of that voxel and gas by `held / requested`, so no voxel
goes negative and mass stays conserved. The batch adds the heat the gas carries from the source temperature. A target
gets its new heat capacity, temperature, and pressure from the commit rule of §12.4, also a chunk that was asleep before
the transfer. A void target is an energy sink. The moles and their energy leave the source without being added anywhere.

The batch wakes a sleeping chunk whose stored values the transfer changed. The stage also resets the sleep timer of
every chunk that gave or got gas, because the intra-chunk sleep scan cannot see a cross-chunk gradient.

---

## 7. Heat

### 7.1 When heat moves

Thermodynamics runs every 100 ms by default (96 ticks at 960 Hz) to save computation. Each run integrates the time
since the last one. `ThermalConfig.ThermalConductance` and `ThermalConfig.CondensationRateFactor` are defined per
default interval. Each run scales them by `r = elapsedTicks / defaultInterval`. A host that calls `SetInterval` on the
thermal stages therefore changes the step size and not the physics. The ratio comes from whole ticks, and at the
default cadence it is exactly 1.

A thermodynamics run executes these steps:

1. Each awake chunk solves intra-chunk thermal diffusion and records its boundary voxels.
2. Phase changes (§8) run in the same per-chunk pass, on the post-diffusion voxel state. They run after the
   intra-chunk temperatures are applied and before the thermal-boundary events are drained.
3. After every chunk is done, `thermal-boundary` deduplicates cross-chunk faces and solves them from one snapshot.
   Boundary handling reads each voxel's cached heat capacity and validated temperature. Phase change commits through a
   chunk writer, which keeps the cache current, so boundary handling sees post-phase-change state.

How the per-chunk pass splits across workers is covered in §10.2.

### 7.2 Thermal diffusion inside a chunk

The goal is to move heat between adjacent voxels without the explicit update overshooting. A voxel with a tiny heat
capacity next to a large one must not swing past its neighbor's temperature. A voxel with six neighbors must not
receive six independent "full" transfers.

Numos solves every edge from one immutable snapshot of temperature `T` and heat capacity `C`. For each undirected edge
`(i, j)` between gas-bearing, non-vacuum voxels whose face no mask blocks (§3.4):

```
g_ij = min(r * ThermalConductance, C_i * C_j / (C_i + C_j))   // pair conductance, J/K
G_i  = sum(g_ij for every edge incident to i)                 // total conductance at voxel i
s_ij = min(1, C_i / G_i, C_j / G_j)                           // shared limiter
Q_ij = s_ij * g_ij * (T_i - T_j)                              // energy moved from i to j, J
```

`C_i C_j / (C_i + C_j)` is the conductance that would bring an isolated pair exactly to equilibrium in one step, so
`g_ij` never asks for more than that. The step scale `r` (§7.1) applies before this cap, so a long interval still
cannot overshoot. One run is one explicit step. A run that covers twice the default interval is therefore a coarser step
and not two default runs. For example, two voxels of 2 J/K each start at 300 K and 600 K, with a 0.05 J/K conductance
between them. After one second they reach 360.19 K and 539.81 K at the default interval, and 361.43 K and 538.57 K at
twice the interval.

The first pass accumulates every voxel's `G`. The second pass recomputes the same edges
and buffers equal-and-opposite energy deltas.

`s_ij` keeps the total conductance applied at either endpoint at or below that endpoint's heat capacity. Each new
temperature is therefore a convex combination of snapshot temperatures. The update conserves energy, has no
traversal-direction bias, and cannot create new temperature extrema. Voxels with zero heat capacity do not participate
and keep their stored temperature. Permeability does not scale conduction, so a partly open face conducts the full
amount.

### 7.3 Thermal diffusion across chunk faces

`thermal-boundary` is single-threaded. It deduplicates boundary faces, sorts them by chunk position and voxel index,
and snapshots their post-phase-change temperatures and heat capacities. It then applies the same `g`, `G`, `s`, and
`Q` equations across the whole boundary set (with `G` summed over boundary edges only). Each edge's heat goes into one
transfer batch per simulation as a `Conduct` record, in edge order. The batch nets the heat per voxel and commits it
with the `ApplyHeat` arithmetic (§12.4), so no boundary temperature changes before every edge is solved.

Solid, void, and vacuum voxels do not conduct, a face that a mask blocks conducts nothing, and a missing adjacent chunk
receives no heat. A depth-one chunk's
single layer is both its top and bottom Z face, so it conducts through both when chunks are stacked on either side.
Thermal transfer can heat a sleeping neighbor without waking it. The heat advances the neighbor's `SleepStamp`
instead, and the transport stage decides whether it wakes (§9).

### 7.4 Temperature differences that flow leaves behind

The sweeps of `euler-flow` conserve energy but do not mix gas of different temperatures. Gas that a wave compresses
heats up and gas that expands cools, as in an adiabatic process. Pressure evens out within seconds, but the temperature
difference stays. Only species diffusion (§5.8) and the conduction of §7.2 can remove it, and the two stop when the
chunk sleeps. For example, a closed 16 × 16 chunk of air starts at 293.15 K. Five additions of gas into one corner
increase its pressure to four times the initial value. Then that corner is at 171 K, and the far corner is at 455 K. The
hot end is above the 436 K of an isentropic compression because the waves are shocks. The mole-weighted mean temperature
stays at 293 K.

Two things keep the difference in place:

- While the chunk stays awake, the difference in the example falls with a time constant of about 47 minutes of
  simulated time, mostly because of species diffusion (§5.8). At the default `ThermalConductance`, conduction alone
  needs many hours of simulated time to make the temperatures in a chunk equal. A 1 m³ air voxel at room pressure has
  a heat capacity of approximately 860 J/K. The default conductance is 0.05 J/K per face for each tenth of a second.
- Conduction inside a chunk runs only while the chunk is awake (§7.1), and species diffusion also stops when the
  chunk sleeps. The chunk sleeps `SleepDelay` after its pressure and motion settle (§9). A temperature difference
  does not wake it, so from then on the difference does not change.

The legacy model carries heat with each transfer of gas, so its temperatures end even. To make the temperatures more
equal with `euler-flow`, a host raises `ThermalConductance`. It also keeps the chunk awake long enough for conduction to
act, for example with a longer `SleepDelay`. A higher conductance alone is not sufficient. At 100 times the default
conductance and the default `SleepDelay`, the chunk in the example sleeps with most of the difference still there.

---

## 8. Condensation

### 8.1 How much vapor condenses

How much of a supersaturated vapor should turn to liquid this tick? It isn't a simple threshold, because condensing
releases latent heat. That heat warms the remaining gas, which both raises its partial pressure and raises the
saturation pressure it is compared against. Condensing too much in one step can heat the gas well above its boiling
point, which is unphysical. Numos therefore solves for the amount that lands exactly on saturation after the warming.
It then applies a fraction of that amount.

**Saturation pressure.** For a gas with normal boiling point `T_b` (at `SaturationReferencePressure`) and molar
vaporization enthalpy `ΔH_vap`, the integrated Clausius–Clapeyron relation gives:

```
P_sat(T) = SaturationReferencePressure * exp(-(ΔH_vap / R) * (1/T - 1/T_b))
```

Dividing molar enthalpy by `R` makes the exponent dimensionless. This form assumes ideal vapor and approximately
constant vaporization enthalpy over the modeled temperature range. A gas therefore condenses at any temperature where
it is supersaturated, not only below a fixed temperature. The approximation matches the integrated ideal-vapor
derivation summarized in [NISTIR 5321](https://nvlpubs.nist.gov/nistpubs/Legacy/IR/nistir5321.pdf).

**Which voxels condense.** The `thermodynamics` stage considers a gas only if it is registered and has a
`GasPhaseChange` component. The component must have `CondensationEnabled` and a finite positive `BoilingPoint` and
`MolarEnthalpyOfVaporization`. Within a voxel, a gas needs more than `0.01` mol and must exceed its saturation amount
at the voxel's effective temperature (`T_effective` is the stored temperature, or `DefaultTemperatureFallback` when
that is non-finite or nonpositive). Gases in a voxel are processed in the chunk's fixed gas-channel order, because one
gas's condensation changes the temperature the next gas sees.

**How much condenses.** The solve uses these values:

- `n0` and `T0`: the initial vapor amount and temperature
- `x`: the candidate condensed amount
- `Cv`: the condensing species' effective molar heat capacity
- `C_other`: the heat capacity of every other gas
- `K = R / V`, with `V` the cell's gas volume: `V_i` for a voxel (§3.8), or the volume of a mixture cell

```
ΔU       = max(0, ΔH_vap - R * T0)              // per-mole internal-energy release, see §8.2
C_after(x) = C_other + (n0 - x) * Cv
T_after(x) = T0 + x * ΔU / C_after(x)
P_vapor(x) = (n0 - x) * K * T_after(x)
solve P_vapor(x_eq) = P_sat(T_after(x_eq)),  0 <= x_eq <= n0

f = 1 - (1 - CondensationRateFactor)^r            // r from §7.1, f = CondensationRateFactor when r = 1
x = x_eq * f
if x_eq - x <= 0.1 mol: x = x_eq                  // finish the tail at once instead of decaying forever
```

`f` is the fraction that `r` default runs condense toward a fixed `x_eq`. With a fixed `x_eq`, the vapor left after
one second then does not depend on the interval.

A voxel with occupied volume holds its vapor in `V_i`, so it saturates at `V_i / VoxelVolume` of the moles that a full
voxel holds at the same temperature. It condenses as a mixture cell of volume `V_i` does, bit for bit. A chunk without
occupied volume uses the configured `PressurePerMoleKelvin` for `K`.

The solve works on the remaining vapor amount in logarithmic mole space. A bounded Newton iteration (at most 24 steps)
with a bisection fallback keeps the solution inside `[0, n0]`. It uses double-precision intermediates and avoids an
overflow-prone pressure round trip for large inventories. The solve returns the supersaturated side of its bracket.
The conversion back to `float` rounds toward more remaining vapor, so the step never overshoots saturation. In a
voxel with one condensing gas, the same temperature curve picks the condensed amount and applies its energy change.

### 8.2 Where the latent heat goes

Condensation removes the condensed gas's heat capacity and the sensible energy that gas carried. It releases latent
heat into the remaining gas. Clausius–Clapeyron uses vaporization enthalpy, but the voxel is a constant-volume
system. Numos therefore approximates the released energy per mole as the internal-energy change
`ΔU_vap = max(0, ΔH_vap − RT)`.
The `RT` term is the `pV` work of the vapor, which disappears when it condenses into a liquid of negligible volume.

Each voxel gets one commit after its last condensing gas. Let `n_c[g]` be the moles of gas `g` that condense, and
`C_after` the heat capacity of the remaining composition. Let `T_effective` be the voxel's temperature before the pass:

```
ΔE′     = sum(n_c[g] * ΔU_vap[g])          // double, in channel order
C_after = sum(remainingMoles[g] * c_effective[g])
T_after = T_effective + ΔE′ / C_after
```

The condensate leaves at `T_effective` and takes its own sensible energy with it, so only the latent heat stays. This
is the constant-volume energy equation `(T * C_after + ΔE′) / C_after`, with the division done first so neither
`T * C` term can overflow. It is the same commit rule that diffusion and flow use for gas that leaves a voxel. A result
at or below 0 K stores `DefaultTemperatureFallback`. The commit also writes the voxel's `TotalHeatCapacity`,
`TotalPressure`, and vacuum flag.

To pick each gas's amount, the pass keeps a running temperature that it does not store. Each condensing gas warms the
running temperature by `(n_c / C_after) * ΔU_vap`, so the next gas in the voxel solves against the warmer gas. Each
`ΔU_vap` also uses the running temperature its gas saw. The first gas in a voxel that reaches the solve sums `C_after`
in `float`. The second and later gases build `C_other` from partial sums and sum `C_after` in double precision. Their
amounts can therefore differ from a pass that condenses one gas at a time by up to the solve's stopping tolerance,
`max(1e-7 mol, n0 / 2^23)`.

With two or more condensing gases, the final temperature is higher than a pass that commits one gas at a time. In that
pass, the second gas's condensate leaves at the temperature that the first gas's latent heat raised. It therefore
takes part of that heat away. Let `E1` be the first gas's latent heat, and `C1` and `C2` the heat capacities after
the first and the second gas. The one-commit temperature is then higher by `E1 * n_c2 * Cv2 / (C1 * C2)`. The
difference is large when the second gas holds most of `C1`: in the fuzz test of the solver, it reaches 38% of the
pressure. A voxel where only one gas reaches the solve gives the same result either way.

**Liquid-system integration.** Numos removes condensed moles from the gas channel and applies their energy effect
immediately. It exposes no liquid state or precipitation-event output. A game that models liquids must provide that
state and coordinate it with a custom solver.

---

## 9. Sleep

Sleep is how Numos meets the work-proportional-cost goal: in a station with 500 chunks, only the handful with active
pressure gradients consume CPU. Under the Euler model it matters even more, since a disturbed chunk pays for tens of
substeps per 50 ms (§5.10). A static awake chunk out of reach of any source is skipped (§5.6), but it still counts
down to sleep.
Numos tracks only whether a chunk is awake. The transport stages own the sleep policy and its state. Each chunk
keeps a sleep timer in ticks, in the `TransportSleep` chunk component, updated at the end of the transport stage:

1. For each neighbor pair across a face that no mask blocks, divide the absolute pressure difference by the higher
   pressure. The largest percentage in the
   chunk is tracked. A gas-to-vacuum edge counts as a 100% difference.
2. If that maximum is at least `SleepEpsilon` (3.5%), reset the timer to 0.
3. Otherwise add the stage's interval in ticks to the timer. Once it exceeds `SleepDelay` converted to ticks
   (`round(SleepDelay * TickRate)`: 4800 by default at 960 Hz, 100 at 20 Hz), the stage asks Numos to put the chunk
   to sleep. Numos does so when the stage returns, and every built-in stage then skips the chunk.

`advection` decides sleep between its bulk-flow commit and its diffusion commit. A diffusion commit that still changes
the chunk cancels the request, so a chunk sleeps only once diffusion stops changing its bits. The score reads pressure
only, so two gases mixing at one pressure would otherwise freeze their front. The cost is that such a chunk stays awake
until the mix settles to float resolution. A test chunk of 8 by 8 by 4 voxels, half one gas and half another, slept
after about 2700 s.

The transport stage decides sleep before `vacuum-cleanup` runs, so a chunk can fall asleep holding gas that cleanup
would remove. `vacuum-cleanup` therefore covers a sleeping chunk each time its `SleepStamp` advances. The stamp
advances when the chunk falls asleep and when heat changes it while it sleeps, since cooling can drop a voxel below
the threshold. The stage stores the stamp it last covered in its own `VacuumCleanupCoverage` component, and covers a
sleeping chunk whose two stamps differ. Both are checkpointed, so a restored or replayed world covers the same chunks.

The stage does not wake the chunk, and it sets the transport timer to zero. Its `ClearToVacuum` writes leave the stamp
alone, or else each cover would cause the next. Cleanup does not wake neighbours either, since every voxel it empties
already had only sub-threshold air neighbours across its unblocked faces. A world where every chunk sleeps costs the
stage one pass that counts the awake chunks. When the world's `SleepRevision` did not move since that run, it returns
there.

The stage does not look at a covered sleeping chunk again until it wakes or its stamp advances. Three events move no
stamp: a new `VacuumThreshold`, a grid restore that brings back older stamps, and the removal of a neighbour chunk. A
covered sleeping chunk therefore keeps its gas through each of them. Awake chunks use the new threshold on the next
run, and so does every chunk that the stage did not cover yet.

Heat never wakes a chunk by itself (§7). Heat that `thermal-boundary` or a thermal portal sends into a sleeping chunk
therefore stays in the voxels it reached. Under the legacy model, `advection` checks each sleeping chunk whose
`SleepStamp` turned odd before it looks at the awake chunks. It scores the faces inside the chunk by the rule of step
1, and wakes the chunk when a face reaches `SleepEpsilon`. The woken chunk joins the same run. A chunk that stays
asleep stores its stamp in the `TransportHeatCheck` component, which `euler-flow` shares (§5.6), so the next heat
triggers the next check.

The threshold is the sleep threshold. A lower one would wake a chunk that the stage puts back to sleep after
`SleepDelay`, and then again at the next heat. A sleeping chunk beside one 107 K hotter warms its face layer by about
0.6 K in 10 s at the default `ThermalConductance`. That is a 0.2% step, and the chunk stays asleep. At 100 times that
conductance the face layer passes 3.5% about 2 s after the first heat, and the chunk wakes (`LegacyHeatWakeTests`).

An awake chunk with no gas still advances its timer on every run of the transport stage, so an emptied chunk falls
asleep on schedule. A skipped Euler chunk does the same with the pressure spread of its static test (§5.6), which is
0 for a chunk with the same bits everywhere. The criterion is relative, so scaling every pressure in a chunk by the same
factor does not change its sleep decision. Only pressure counts. A temperature gradient alone does not wake a chunk or
keep it active (§14).

These events wake a sleeping chunk:

- a gas mutation through the public API, such as `AddGasToVoxel` or a write through a voxel gas mixture
- an explicit `AtmosSimulation.WakeChunk`
- a classification edit that turns one of its voxels between air, solid and void (a move between air rooms wakes
  nothing)
- the same edit on a neighbour's voxel on the face that the two chunks share
- a blocked-face or permeability edit that changes one of its voxels, or a neighbour's voxel on the shared chunk face
  (§3.4)
- activation by the Euler stage across an open face from an active chunk, when the pressure difference is more than
  `WakePressureDelta` or the active side moves faster than `max(VelocityFloor, SleepSpeed)` (§5.6)
- under the legacy model, a boundary-flow transfer that changes one of its voxels (§6.5)
- explicit-link gas transport that changes one of its cells, or activation of a link that ends in it (§11)
- the transport stage's check after heat reaches it while it sleeps (§5.6 for Euler, above for legacy)
- registration of a chunk on one of its six faces.

Waking rebuilds the active-air list, and it clears the sleep timer, because the timer component clears on every wake.
A host write wakes an awake chunk too, so it restarts the timer. Under the legacy model, `boundary-flow` also keeps a
chunk that sends gas across a boundary awake and resets its timer (§6.5). The intra-chunk scan cannot see that
gradient.

The Euler stage uses the same percentage metric with two additions. Open faces into neighbouring chunks are scored
too, against the neighbour's written-back pressure (or its untouched live pressure if it never activated), which
replaces the legacy keep-awake rule. Motion also holds a chunk awake. The metric is at least `SleepEpsilon` while the
chunk's fastest voxel moves at `SleepSpeed` or faster, after the velocity floor (§5.7). That rule is why
the floor matters for cost. Without it, a settled room sloshing at microscopic speeds would stay awake and
substepping forever.

**Why slow motion may sleep.** Sound in a large open room dies slowly. After a pressure step across a station-sized
room, the residual ringing still moves at 0.3 to 1 m/s after 20 s. The pressure spread is by then far below
`SleepEpsilon`. With a `SleepSpeed` of 0, any motion above the velocity floor still holds every chunk awake. Small
rooms escape this because their ringing dies sooner.

`SleepSpeed` lets a chunk whose fastest voxel is slower than it sleep on its pressure differences alone. When the
policy puts such a chunk to sleep, the stage stops every voxel through the momentum-settling code (§5.8) with an
infinite floor. The kinetic energy becomes heat and the pressure is recomputed, so total energy is conserved. A
sleeping chunk therefore still has zero momentum everywhere. A non-finite speed never counts as slow.

Motion wakes a sleeping neighbour only above `max(VelocityFloor, SleepSpeed)`, so a chunk that fell asleep beside a
neighbour ringing below `SleepSpeed` stays asleep. The pressure test at `WakePressureDelta` still applies. An acoustic
wave at speed `u` carries a pressure swing of about `ρ·c·u`, which is 50 Pa at about 0.12 m/s in room air. So a
neighbour ringing much above that speed can still wake the chunk through pressure.

**Why the defaults are 0.5 m/s and 50 Pa.** The two settings work as a pair. `SleepSpeed` stops slow motion from
waking a neighbour, but its pressure swing still can. At a 10 Pa threshold, ringing faster than 0.024 m/s keeps waking
neighbours that just fell asleep. At 50 Pa only ringing faster than about 0.12 m/s does, so the rest of the station
falls asleep around the few chunks that still ring. In a station-sized open room the pair needs less than half the CPU
time of 0 m/s and 10 Pa.

The cost is accuracy at rest. A chunk falls asleep with its pressure differences against its neighbours still in
place, and they stay frozen in until something wakes it. In a station-sized room they reach about 75 Pa. Total energy
is conserved either way. With a `SleepSpeed` of 0, any momentum after the floor holds a chunk awake.

`EulerRoomSleepTests` pins the rule with an explicit `SleepSpeed` of 0.25 m/s. A 2% pressure step across a 6x6 grid
of flat 16x16x1 chunks falls asleep within 48 s, and does not with a `SleepSpeed` of 0. A chunk that falls asleep
while it moves keeps its total energy, and a neighbour that rings below `SleepSpeed` does not wake it.

Integration tests (`SimulationStabilityTests`) fill one voxel of L-shaped, donut-shaped, and zigzag rooms. After 400
ticks every open voxel must be within 0.002 mol of the mean. No inventory can be negative, and total moles stay
conserved to the same tolerance.

---

## 10. Determinism, parallelism, and precision

### 10.1 Cross-chunk passes read snapshots

Under the legacy model, the delta buffers and fixed reduction order of §6.4 order the intra-chunk work. Under the
Euler model, the pencil rule of §5.4 orders it. The cross-chunk passes are snapshot-based as well. Legacy boundary gas
flow computes every transfer from post-advection state and applies them afterward in canonical order (§6.5).
Boundary thermal diffusion deduplicates edges, snapshots their states, and buffers equal-and-opposite energy deltas
before it writes any temperature (§7.3). Explicit-link transport follows the same rule (§4.3). The Euler stage needs
no snapshot pass for its shared faces. Both sides read buffers that no sweep writes, and both compute the same flux
(§5.6).

### 10.2 What runs in parallel

- Euler sweeps dispatch every active chunk's pencils (z-slabs for X and Y, y-sheets for Z) across the pool, one
  `ParallelPhase` per axis sweep, three per substep. With at least as many active chunks as workers each work item is
  a whole chunk. Otherwise the pencils of all chunks are tiled into equal ranges so one dense chunk still fills the
  pool. Both schedules call the same per-pencil routine in the same per-chunk pencil order. A pencil writes only its
  own cells and its own reduction slot. Every read is from a buffer that no sweep writes, including the neighbour's
  buffer across a chunk face. The bits therefore do not depend on the schedule or the worker count. The tick thread
  reduces the per-pencil signal speeds and repair counts (max and sum, order free), swaps buffers, and applies
  activation requests between sweeps. Gather, write-back, momentum settling, and the sleep scoring run as one parallel
  phase each, with one item per chunk. Each item touches only its own chunk and workspace, and the tick thread sums
  the counters. Binding, topology, list insertion, and the sleep policy call stay on the tick thread.
- Euler species diffusion reuses the two schedules. When chunks fill the pool, each item is one chunk that runs the
  kernel's phases back to back. Otherwise the items are voxel tiles with a barrier between phases. The cross-chunk
  exchange is two parallel phases over chunks, compute then apply, because the cells a chunk writes are the cells its
  neighbour reads (§5.8).
- `vacuum-cleanup` classifies voxel tiles in parallel, then empties the marked voxels on the stage thread through one
  writer per chunk. It classifies the complete pressure field before it empties a voxel.
  `AtmosParallel` in `Numos.API` gives a custom stage the same scheduler and worker limit (§12.4).
- Advection (legacy) dispatches voxel tiles across all awake chunks, so a single dense chunk can use multiple
  workers. Once the awake chunks already saturate the worker pool, it dispatches whole chunks to avoid extra barriers
  (§6.3).
- Thermodynamics dispatches chunks in parallel. When there are fewer awake chunks than workers, diffusion and phase
  change also split each chunk's voxels across workers. A gather form reproduces the sequential summation order bit
  for bit.
- Thermal boundary processing is sequential: it works over a deduplicated, sorted edge set in dictionaries keyed
  by voxel address, and commits through one transfer batch.
- Gas boundary processing (legacy) computes transfers in parallel, one lane per source chunk (§6.5). The batch's
  `Apply` then reserves each lane's disjoint range in every target's entry buffer on the tick thread, in lane order. The
  scatter and the commits run in parallel, because no two ranges overlap. That ordered reservation is what removes
  the write race without giving up the parallel apply (§12.4).
- Boundary event production (legacy) runs in parallel because each chunk writes only its own batch and the
  consumer sorts batches before applying cross-chunk work.

### 10.3 Running without threads

On a platform without threading (single-threaded WASM, for example), the simulation runs sequentially. The same
phase barriers and reduction order apply at every worker count, so results are identical.

### 10.4 Where Numos uses double precision

Persistent voxel state (temperatures, pressures, heat capacities, and gas inventories) is `float`, as are advection
work buffers. A few intermediates would lose a representable result in single precision. These use `double` or a
rearranged formula instead:

- Advection folds per-gas sensible energy into one `double` per voxel. An intermediate `moles * C_v * T` can exceed
  the `float` range even when the final temperature is ordinary.
- The Euler stage keeps each voxel's total energy and heat capacity in `double`, and derives the temperature from
  them before narrowing. A voxel whose primitive state still does not fit in `float` is swept as a vacuum with no
  momentum. It keeps its gas and counts in `AtmosFlowDiagnostics.NonFiniteCellCount`. The energy density is the usual
  casualty. The stage also accumulates the energy flux difference and the remaining tick
  time in `double` (§5.2, §5.5).
- Thermal diffusion accumulates incident conductance and energy deltas in `double`.
- The pair conductance is evaluated as `C_small / (1 + C_small / C_large)` rather than forming `C_i * C_j`.
- Heat-capacity-weighted mixing uses bounded interpolation, and condensation computes its temperature increment
  directly instead of subtracting two large sensible energies (§8.2).
- The condensation equilibrium solve runs in double precision in log-mole space (§8.1).
- The Euler stage's HLLC flux is scalar `float` with no fused multiply-add, so its bits do not depend on the platform
  (§5.3).

---

## 11. Portals, docks, and explicit links

### 11.1 Links beyond the grid

Most of a station's atmosphere is a plain 3D grid, and Numos never stores the fact that one voxel sits next to another.
±X/±Y/±Z adjacency is implicit, computed from chunk coordinates on demand. This works because the grid is Euclidean,
so arithmetic on a coordinate gives its neighbors.

A door between two docked ships breaks that assumption. The voxels on either side are not Cartesian neighbors of
anything. They can be on opposite ends of the map, or in a different `AtmosSimulation` with its own coordinate
system. Numos calls this general case an **explicit link**: an undirected, value-type edge between two `AtmosCellRef`s.
`AtmosWorld` holds explicit links in a sparse overlay instead of inferring them from geometry.

`CreatePortal`, `CreateDock`, and `CreateLinks` are three constructors over the same edge representation. A portal is a
one-edge link set. A dock is a link set covering a whole mated surface. `CreateLinks` is the batch API the other two
use. `ExplicitLinkSetKind` records which constructor made a batch, so tooling and replay can tell a portal from a
dock. It has no effect on how the edge behaves physically.

Every link carries `ExplicitLinkFlags` that decide what can cross it. `GasTransport` and `ThermalTransport` are the two
bits Numos' built-in stages look for. The rest of that `byte` is reserved for hosts (see
[Extending portal and dock transport](#extending-portal-and-dock-transport)). A link must carry at least one bit, so
Numos rejects `ExplicitLinkFlags.None`. A link with only host-defined bits is valid. It is inspectable, checkpointed,
and shows up in topology enumeration. It carries nothing through Numos' default gas or heat solvers, which suits a
connection that a custom solver owns entirely.

A link also has an opening size. `ExplicitLinkDefinition.AreaFraction` (the `areaFraction` argument on `CreatePortal`)
is the open area as a fraction of one voxel face, `dx²`. If the definition has no area fraction, the link uses
`GasTransportConfig.DefaultLinkAreaFraction` from the applied configuration (1, a full face).
`explicit-gas-transport` reads it every run, so one configuration change resizes every unsized link at once.

`explicit-gas-transport` multiplies the bulk request and the diffusion request through the link by that fraction. It
does so before the shared per-cell limiter sees them. A half-open hatch therefore moves exactly half of what a full
face moves under the same pressure difference. Several narrow links still cannot overdraw a shared cell. A fraction of
0 is a closed valve that keeps its place in the topology.

This holds under both transport models: links are the same duct whether the grid runs `euler-flow` or legacy
`advection`. `explicit-thermal-transport` does not scale conduction through `ThermalTransport`. The conductance law
in §7 is a heat-capacity-bounded relaxation, not an area-based flux. Shrinking it with the opening is a separate
modeling question.

The gas request also scales by the face factor of the two endpoints' permeabilities, `2·φ₁·φ₂ / (φ₁ + φ₂)` (§3.4). A
mixture endpoint counts as open, and the request carries no Graham term. An endpoint voxel's blocked faces do not
apply, because a link is not one of the voxel's six faces. A link into a voxel with the mask `All` still moves gas and
heat (§14). To close a link, remove it, or create it with an area fraction of 0.

Under the Euler transport solver a link stays a duct. It moves mass and the energy that mass carries, never momentum.
It uses the legacy bulk law (§6.1): a fraction of the pressure difference per run, limited by what the source holds.
`explicit-gas-transport` applies it once per run, after the sweeps (§4.3). An HLLC face flux on the link would look
more consistent. But that flux is a rate, and the stage applies a link once per 50 ms with no CFL substepping.
Through a 1 m² opening at room conditions the mass in one run is
`ρ · c · A · Δt ≈ 1.2 kg/m³ · 340 m/s · 1 m² · 0.05 s ≈ 20 kg`. That is about 17 times the 1.2 kg that a 1 m³ voxel
holds. The duct would overdraw its source by an order of magnitude, and the limiter would then clip it to an
arbitrary value. Cartesian faces avoid that because the Euler stage substeps them. Links are not part of that loop.

A link can also end at a standalone `GasMixture` (see `GasMixture.CellRef`), whose volume differs from the voxel
volume. Each endpoint then computes its pressure from its own `R / V`. Bulk flow moves

`Δn = coeff · ΔP / (R · T_hi) · V_h`, with `V_h = 2 / (1 / V₁ + 1 / V₂)`,

where `T_hi` is the temperature of the higher-pressure cell and `V_h` is the harmonic mean of the two volumes.
Moving `Δn` changes the pressure difference by `Δn · R · T · (1 / V₁ + 1 / V₂)`. At `coeff = 0.5` the difference
therefore drops to zero in one step. When both volumes are equal the formula gives `coeff · ΔP · V / (R · T)`.

A grid voxel uses its gas volume `V_i` (§3.8). Numos computes `R / V_h` as the mean of the two `R / V`
(`TransportPhysics.FacePressurePerMoleKelvin`). For two equal volumes the mean returns `R / V` exactly, so a link
between two full voxels keeps the bits of the single-volume expression. Diffusion keeps the configured voxel spacing,
and the rate of a mixture cell, or a voxel whose `V_i` is not `VoxelVolume`, scales by `VoxelVolume / V`. Without the
scale, two cells of unequal volume settle on equal moles and not on equal concentration.

The per-edge cap of one seventh needs care on such a link. A grid voxel caps its outflow on its own. A canister much
smaller than the voxel would then hit the cap while the voxel's inflow to it stays uncapped. The canister would settle
above room pressure: a 1 L canister on a 1 m³ voxel ends at about three times the room pressure. So a link with a
mixture endpoint, or a voxel whose `V_i` is not `VoxelVolume`, computes both uncapped diffusion fractions `d₁` and `d₂`
and scales both by one factor:

`λ = min(1, (1/7) / max(d₁, d₂))`.

The ratio of the two flows survives the cap, so the net flow is zero exactly at equal concentration. Each scaled
fraction is at most one seventh, so one tick closes at most two sevenths of the concentration difference. The pair
therefore relaxes without overshoot. The shared availability limiter still keeps every amount nonnegative and conserves
moles. A link between two full voxels keeps the separate cap per side. A full voxel decides this from its own
`V_i`, so a voxel with occupied volume elsewhere in its chunk does not change its links. Thermal conductance has no
volume term.

The solver reads its configuration from a snapshot the world captures when a tick runs a stage. A world with no
simulation therefore still moves gas between linked mixtures. Releasing a mixture destroys every link set that
uses it, the same way removing a chunk does. Replay repeats the destruction when it applies the recorded release.

### 11.2 Creating and removing links

Creating or destroying a link is queued, not immediate. The change lands at the next tick boundary, when
`TopologyVersion` advances. Chunk registration is queued for the same reason. A tick iterates a fixed set of chunks
and edges. An insertion mid-traversal would make solver results depend on when exactly the caller invoked
`CreatePortal` relative to the current tick.

Endpoint order is canonicalized on registration, so `CreatePortal(a, b)` and `CreatePortal(b, a)` are the same edge.
A physical pair of cells can be linked only once. Numos rejects a second edge between the same two voxels. It also
rejects a link that would duplicate an ordinary Cartesian neighbor.

Simulation and link-set IDs are generational. A handle to a removed portal therefore fails loudly instead of silently
reattaching to whatever reused that storage slot next.

Activating a link wakes both endpoint chunks immediately, so a pressurized room on the far side of a portal cannot hide
behind a sleeping peer. After that, explicit links interact with sleep the same way Cartesian boundaries do (§9).

### 11.3 Seeing links in the Viewer

The Viewer shows every registered simulation in its own dockable 3D surface with an independent camera. One active
simulation supplies the shared 2D slice, which cuts a plane through all of its chunks, and the voxel tools. The World
node's properties create simulations, and a Simulation node's properties remove that simulation. The Topology node's
properties create portals from two voxels picked in the viewports. They also map complete rectangular chunk faces into
docks, with quarter-turn and axis-flip controls.

Inter-simulation connections use matching colored endpoint markers. Intra-simulation connections also draw a local
line. These displays do not imply shared chunk ownership. Every chunk belongs to exactly one simulation, and a dock
remains a sparse batch of cell links.

---

## 12. Extending the pipeline

Host stages run exactly like the built-in ones. §4.2 shows the basic add, register, and disable calls.

A class marked `[AtmosSolver]` is a catalog solver. The generator registers its `AtmosSolverDescriptor` in the
process-wide `AtmosSolverCatalog` from the assembly's module initializer, so Numos can create the stage from its name
alone. That is what replay and restore need. `world.Solvers.Add<T>()` and `Remove<T>()` work while recording,
because Numos records them as a solver layout operation and replay creates or removes the stage the same way. A
restore creates each catalog stage the checkpoint names and the world lacks, and removes each one the checkpoint
lacks. A portable archive can use catalog solvers, and `AtmosWorldReplayTimeline.Import` creates them in the receiving
world. The world owns a
catalog stage's instance, one per stage name for the world's life.

A stage registered with `Register` stays host-owned. Numos cannot create it from a name, so registering or removing
one is rejected while recording or replaying, and a restore needs it registered already. Use it for delegates and
for instances that need constructor arguments.

### 12.1 Sharing data between stages

Custom stages have four ways to reach data outside their own chunk fields:

- A `SolverDataKey<T>` names a transient per-simulation value, read with `simulation.GetSolverData(key)`. The key
  instance is the identity and carries the factory. Values survive ticks and pipeline edits. Numos rebuilds them
  after a configuration change or a restore. Per-chunk state that must roll back belongs in a `ChunkField<T>`
  instead (§12.3).
- A `[SimulationComponent]` class is per-simulation state that rolls back, read with `context.Get<T>(simulation)`.
  The section below describes it.
- `AtmosWorld.Services` holds host objects keyed by exact type. Lookups are lock-free, and services are never
  checkpointed or disposed by the world.
- A class solver (`IAtmosWorldSolver`) can declare services and other class solvers as `[SolverDependency]`
  properties and have them injected, as described below.

None of these schedule stages, so producers and consumers still need explicit pipeline ordering.
[Using Numos](using.md#sharing-data-between-solvers) explains when to depend on a producer solver and when to share a
key. It also gives the ownership and threading rules for each.

#### Per-simulation state with `[SimulationComponent]`

A solver's own `[NumosSerialize]` fields are world state, and a `ChunkField<T>` is per-voxel state. State that belongs
to one grid, such as a pipe network or a list of fires, goes in a simulation component:

```csharp
[SimulationComponent("my-mod/pipes")]
public sealed partial class PipeNetwork
{
    [NumosSerialize] public int NextId;
    [NumosSerialize(HostEditable = false)] public readonly List<PipeNode> Nodes = [];
}
```

The state generator treats the class like a class solver. It writes `INumosStateTarget`, so a restore writes the marked
members into the existing instance and refills a `List<T>`, `HashSet<T>`, `SortedSet<T>`, `Dictionary<TKey, TValue>`,
or `SortedDictionary<TKey, TValue>` in place. It writes `ISimulationComponentDefinition<TSelf>`, whose static
`ComponentKey` and `CreateComponent` let the generic accessors work without reflection. `[NumosScratch]` members get a
`ResetScratch`, which a world restore calls. A module initializer adds every component class to the process-wide
`SimulationComponentCatalog`. A key held by two classes throws from the second module initializer, the same rule
`AtmosSolverCatalog` has. The assembly gets `NumosModule`.

A simulation holds at most one instance per key. A stage reads it with `context.Get<T>(simulation)`, which creates it
on first use, or `context.TryGet`. Host code between ticks uses `simulation.GetComponent<T>()`, `TryGetComponent`, and
`RemoveComponent<T>()`. Destroying the simulation drops its components. The world checkpoint lists every component as a
`(Simulation, Key, State, SchemaFingerprint)` entry, by simulation and then ordinal key, and the world state hash
covers the entries. Restore creates a missing component from the catalog and drops one the checkpoint lacks. It also
reports a key whose class now has another schema fingerprint (`deterministic_replay.md`, "Schema fingerprints flag
state saved with another shape"). Recording finds host edits at the same boundaries as solver state
(`deterministic_replay.md`, "Recording at the boundary").

`HostEditable = false` keeps a member out of the boundary hash, so a list that grows every tick costs nothing there. The
checkpoint and the world state hash still cover it. The host changes such a member only through a solver command. A
Debug build of Numos checks this at each boundary and throws `InvalidOperationException` naming the member.

#### Declaring solver dependencies with `[SolverDependency]`

A class solver declares the world services and other class solvers it needs as instance partial properties. The
`Numos.API` source generator, the same one behind `[ChunkComponent]` (§12.3), fills them in:

```csharp
public sealed partial class FireSolver : IAtmosWorldSolver
{
    [SolverDependency]
    private partial IFireEvents Events { get; }

    [SolverDependency(Optional = true)]
    private partial ExposureSolver? Exposure { get; }

    public void Solve(AtmosWorldSolverContext context) => Events.Publish(context.TickCount);
}
```

For each class the generator emits three members. Each property gets a private `__numosDependency_{Name}` field and a
getter that returns it with no null check. The class also gets an
`InjectSolverDependencies(AtmosSolverDependencyResolver)` method. That method assigns the fields through
`resolver.Resolve<T>("Name")` or `resolver.ResolveOptional<T>()`.

A class with no injecting base implements `IAtmosSolverDependencies` explicitly and introduces the method as
`protected virtual` (`private` when sealed). A class that derives from one emits `protected override` and calls
`base.InjectSolverDependencies` first. The base can be in the same project or a referenced assembly. Base and derived
dependencies are then both assigned. Generic and nested classes work as long as every containing type is `partial`.

Injection is lazy. Every stage change (`Add`, `Remove`, `Register`, `Unregister`, `SetLayout`, or `ResetToDefaults`)
bumps a pipeline epoch, and every service change bumps the services version. Each registration remembers the pair it
was last injected against. At the start of a tick, before pending configuration is applied or any stage runs, Numos
injects the enabled registrations that are stale. A missing dependency therefore throws with the world untouched.
Numos stamps a registration only after its injection returns, so the next tick retries a failure.
[Using Numos](using.md#declaring-dependencies-with-solverdependency) gives the resolution order and what it means for
solver code.

The generator reports the diagnostics below. As with a compiler warning, `#pragma warning disable` or `.editorconfig`
can turn off any warning in this section.

| ID            | Severity | Raised when                                                                                                                                      |
|---------------|----------|--------------------------------------------------------------------------------------------------------------------------------------------------|
| `NUMOSDEP001` | Error    | The class, or a type it's nested in, isn't `partial`.                                                                                            |
| `NUMOSDEP002` | Error    | The property is declared in a struct, record struct, or interface.                                                                               |
| `NUMOSDEP003` | Error    | The property isn't a bodiless `partial` declaration with only a `get` accessor (no `set`/`init`, not an indexer or `ref` return).                |
| `NUMOSDEP004` | Error    | The property is `static`.                                                                                                                        |
| `NUMOSDEP005` | Error    | The property type isn't a reference type.                                                                                                        |
| `NUMOSDEP006` | Warning  | `Optional` and the `?` annotation disagree. Not reported when nullable annotations are disabled.                                                 |
| `NUMOSDEP007` | Warning  | A non-abstract class doesn't implement `IAtmosWorldSolver`, so nothing will inject it.                                                           |
| `NUMOSDEP008` | Error    | A base class implements `IAtmosSolverDependencies` with no overridable `InjectSolverDependencies`, so generated injection would hide the base's. |
| `NUMOSDEP009` | Error    | The class already declares `InjectSolverDependencies` or implements `IAtmosSolverDependencies.InjectDependencies` itself.                        |
| `NUMOSDEP010` | Error    | The class, or a type it's nested in, is `file`-local, so the generator can't reopen it from another file.                                        |

#### Authoring diagnostics

The analyzer that ships with `Numos.API` reports solver mistakes that compile but break replay or a tick. A solver
lambda is a lambda or anonymous method passed directly as the `solver` argument of `Register`. Solver code is a solver
lambda, the lambdas nested in it, and every member of a type that implements `IAtmosWorldSolver`. The analyzer does not
follow calls into other types, so a helper that reads the clock is not reported.

`NUMOSSTATE042` and `NUMOSSTATE043` check each use of a marked member wherever it appears, in host code too. A value
that the host reads can flow back in through an edit or a command. They also check members from referenced
assemblies. `NUMOSSTATE044` checks declarations, and covers what the use check cannot follow.

| ID               | Severity | Raised when                                                                                                                                                                                                                                                                                                                                                |
|------------------|----------|------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `NUMOSSOLVER001` | Warning  | A solver lambda assigns, increments, or passes by `ref` or `out` a local or parameter it captures. Replay can't see or restore that variable. Reads and calls on captured objects aren't reported.                                                                                                                                                         |
| `NUMOSSOLVER002` | Warning  | A solver lambda reads `context.Topology`, but its `Register` call passes no `neighbors` (or `null`), so the view is empty. A member of an `[AtmosSolver]` class that sets no `Neighbors` and has no `[SolverNeighborSelector]` method gets the same warning.                                                                                               |
| `NUMOSSOLVER003` | Warning  | Solver code uses `new Random(...)`, `Random.Shared`, `Guid.NewGuid()`, `DateTime.Now`, `UtcNow`, or `Today`, `DateTimeOffset.Now` or `UtcNow`, `Environment.TickCount` or `TickCount64`, a `HashCode` member, or `string.GetHashCode()`. Each one differs between a run and its replay, or keeps state outside the checkpoint. Draw random numbers from `context.Random(stream)` instead. `Stopwatch` isn't reported. |
| `NUMOSSOLVER004` | Warning  | A field or auto-property has type `AtmosWorldSolverContext`, `AtmosSolverChunk`, `AtmosSolverChunks`, `AtmosSolverGasMixtures`, or `AtmosSolverGasMixturePage`. These views are valid only during the tick that handed them out. An instance field of a struct isn't reported, and neither is a field of a `ref struct`.                                                                              |
| `NUMOSSOLVER005` | Warning  | Host code calls `GetChunkField` on `simulation.Dangerous()`. Writes through the view bypass recording, so a replay reaches a different state. Write with `SetChunkData` or `WriteChunkData`, or send a solver command. Solver code and the `Apply{Name}` method of a `[SolverCommand]` aren't reported.                                      |
| `NUMOSSTATE042`  | Error    | Code can see the order of a `[NumosSerialize]` member with no `Codec`, or of a parameter of a `[SolverCommand]` method or its `Apply{Name}`. The rule covers members and parameters of type `HashSet<T>`, `Dictionary<TKey, TValue>`, `IReadOnlySet<T>`, `IReadOnlyDictionary<TKey, TValue>`, `FrozenSet<T>`, or `FrozenDictionary<TKey, TValue>`. A restore or replay fills such a collection in canonical order, not in the live order. The check allows these uses: `Count`, `Comparer`, the indexer, `Contains`, `ContainsKey`, `ContainsValue`, `TryGetValue`, `GetValueOrDefault`, `Add`, `TryAdd`, `Remove`, `Clear`, `EnsureCapacity`, and `TrimExcess`. It also allows the set operations and set predicates called on the member (`UnionWith`, `IntersectWith`, `ExceptWith`, `SymmetricExceptWith`, `RemoveWhere`, `IsSubsetOf`, `IsSupersetOf`, `IsProperSubsetOf`, `IsProperSupersetOf`, `Overlaps`, `SetEquals`), and `CollectionsMarshal.GetValueRefOrNullRef` and `GetValueRefOrAddDefault`. The member can be the argument of a set predicate on another set, of `new SortedSet<T>`, or of `new SortedDictionary<TKey, TValue>`. The allowed LINQ methods are `Count`, `LongCount`, `Any`, `All`, and `Contains`. The check also allows a sort with no ties, `Min` and `Max` with no ties, an assignment to the member, `nameof`, and a null check. A sort with no ties is `Order` or `OrderDescending`. It can be `OrderBy` or `OrderByDescending`, with a key selector that returns the element (`x => x`) of a set or the `Key` of a dictionary entry. Its comparer must be `StringComparer.Ordinal`, or the default comparer (none, or `Comparer<T>.Default`) of a tie-free type or `string`. A tie-free type is an integral type, `char`, `bool`, an enum, `float`, `double`, `decimal`, `AtmosSimulationId`, `AtmosCellRef`, `GasMixtureId`, or a value tuple of tie-free types. Two of its values that compare equal are equal values, so a set cannot hold both. `Min` and `Max` with no selector follow the same comparer rule, except that `string` needs `StringComparer.Ordinal`. With a selector, the selector must return an integral type, `char`, `bool`, or an enum. A sort, `Min`, or `Max` on any other type reports, with a message that says two elements can compare equal. The check reads only the element type, so it cannot see a set built with an equality comparer looser than the default one. The check ends there, so `set.Order().OrderBy(...)` and `dictionary.OrderBy(entry => entry.Key).ThenBy(...)` are fine. Every other use reports, including `foreach`, `GetEnumerator`, `Keys`, `Values`, `CopyTo`, other sorts, other LINQ, `string.Join`, and storing, returning, or passing it on. |
| `NUMOSSTATE043`  | Warning  | A `[NumosSerialize]` member's initializer or an assignment gives it a `SortedSet<string>` or `SortedDictionary<string, TValue>` without a comparer. A sort that `NUMOSSTATE042` allows gets the same warning when it orders string elements or keys with no comparer or with `Comparer<string>.Default`. The default string comparer follows the current culture, which can differ on the machine that replays. Pass `StringComparer.Ordinal`. |
| `NUMOSSTATE044`  | Error    | A `[NumosSerialize]` member with no `Codec`, or a `[SolverCommand]` parameter, holds a set or dictionary (any of the kinds above, or `SortedSet<T>` or `SortedDictionary<TKey, TValue>`) inside another collection. The inner one is a list or array element, a set element, or a dictionary value, at any depth. A restore rebuilds the inner collection in canonical order, and `NUMOSSTATE042` cannot follow it. Use a `List<T>`, or a nested state type whose own member holds the inner collection. A nullable `SortedSet<T>` or `SortedDictionary<TKey, TValue>` member gets the same error, because a restore that finds it null builds one with the canonical comparer. |

#### Solver declaration diagnostics

The `[AtmosSolver]` generator implements `IAtmosSolverDefinition<TSelf>` on each marked class and registers its
descriptor in `AtmosSolverCatalog` from the assembly's module initializer. It reports these diagnostics.

| ID               | Severity | Raised when                                                                                                                                                                                                                                      |
|------------------|----------|--------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `NUMOSSOLVER010` | Error    | The class, or a type it's nested in, isn't `partial`.                                                                                                                                                                                            |
| `NUMOSSOLVER011` | Error    | The class is abstract, static, generic, nested in a generic type, or `file`-local. A nested class that is `private` or `protected`, or sits inside such a type, is reported too, because the module initializer can't name it.                   |
| `NUMOSSOLVER012` | Error    | The class doesn't implement `IAtmosWorldSolver`.                                                                                                                                                                                                 |
| `NUMOSSOLVER013` | Error    | The class has no public or internal parameterless constructor for the generated factory to call.                                                                                                                                                 |
| `NUMOSSOLVER014` | Error    | The name is blank.                                                                                                                                                                                                                               |
| `NUMOSSOLVER015` | Error    | Both `After` and `Before` are set.                                                                                                                                                                                                               |
| `NUMOSSOLVER016` | Error    | Both `RunsPerSecond` and `Interval` are set, or either is negative.                                                                                                                                                                              |
| `NUMOSSOLVER017` | Warning  | Neither `RunsPerSecond` nor `Interval` is set, so the stage runs every tick.                                                                                                                                                                     |
| `NUMOSSOLVER018` | Error    | Two classes in the compilation declare the same name. Each gets its partial, and neither is registered.                                                                                                                                          |
| `NUMOSSOLVER019` | Error    | A `[SolverNeighborSelector]` method isn't `static bool M(AtmosExplicitLinkInfo)`, its key is blank, the class has more than one, or `Neighbors` is also set. A selector on a local function and an undefined `Neighbors` value are reported too. |
| `NUMOSSOLVER020` | Error    | The class already declares `Descriptor` or implements `IAtmosSolverDefinition<T>` itself.                                                                                                                                                        |
| `NUMOSSOLVER021` | Error    | `[SolverNeighborSelector]` is on a method of a class without `[AtmosSolver]`.                                                                                                                                                                    |
| `NUMOSSOLVER022` | Error    | `Description` or `SharesIntervalWith` is set but blank, `SharesIntervalWith` names the solver's own stage, or `Configurations` lists a blank or repeated key.                                                                                    |

#### Solver command diagnostics

A `[SolverCommand]` method is a recorded input of a class solver (see
[Recorded input from a mod](deterministic_replay.md#recorded-input-from-a-mod)). The generator implements the declared
partial method and `IAtmosSolverCommands` on the class. Each command method encodes its arguments, runs the author's
`Apply{Name}` inside an `AtmosSolverCommandScope`, and records one `InvokeAtmosSolverCommandOperation`. When
`Apply{Name}` throws, the method records an `InvokeAtmosSolverCommandThrownOperation` and rethrows. `InvokeCommand`
decodes a recorded payload and calls `Apply{Name}` for replay. It hands back what `Apply{Name}` threw through an `out`
parameter, so replay can compare the outcome with the recorded one.

An `Apply{Name}` whose first parameter is an `AtmosWorld` gets the world that holds the solver in both calls. The world
is not part of the payload. The switch lives in an `InvokeSolverCommand` hook. A class whose base classes have commands
overrides the hook and passes an unknown id to the base. A base command therefore still replays through a derived
instance. A module initializer registers the wire names, so a replay error prints the command name instead of its id.

The generator reports these diagnostics.

| ID                | Severity | Raised when                                                                                                                                         |
|-------------------|----------|-----------------------------------------------------------------------------------------------------------------------------------------------------|
| `NUMOSCOMMAND001` | Error    | The class, or a type it's nested in, isn't `partial` or is `file`-local. Or the type isn't a class, or doesn't implement `IAtmosWorldSolver`.        |
| `NUMOSCOMMAND002` | Error    | The method isn't an instance `partial void` declaration without a body, or it's generic.                                                            |
| `NUMOSCOMMAND003` | Error    | A parameter is `ref`, `out`, `in`, or `params`, or has a type the state schema doesn't handle. Two parameters whose names hash to one id are reported too. The message names the parameter. |
| `NUMOSCOMMAND004` | Error    | The class has no non-generic instance `Apply{Name}` method with the same by-value parameter types, with or without a leading `AtmosWorld` parameter. |
| `NUMOSCOMMAND005` | Error    | Two commands of one class have the same command id. Neither is generated. A command with the id of a base class command is reported too, and only the base command is generated. |
| `NUMOSCOMMAND006` | Error    | The wire name passed to `[SolverCommand]` is blank.                                                                                                 |

### 12.2 Solver-specific configuration

Solver settings go in one of two places. One is a `[NumosSerialize]` member on the solver object (see "Class solvers" in
`docs/using.md`). The other is `AtmosConfig.SolverConfigurations`. Numos records and restores both with checkpoints. An
unmarked property that the host sets on a solver instance is neither. Replay re-runs the recorded ticks with whatever
value the instance holds at replay time, and the result diverges. A configuration is read from the tick context:

```csharp
public sealed partial class CombustionSettings(float rate) : IAtmosSolverConfiguration
{
    public string Key => "game/combustion";

    [NumosSerialize] public float Rate { get; } = rate;
}

[AtmosSolver("game/combustion", After = NumosStages.EulerFlow, RunsPerSecond = 20)]
public sealed partial class CombustionSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        if (!context.Config.TryGetSolverConfiguration(out CombustionSettings? settings))
            return;

        // Read snapshots and apply validated mutations, scaled by settings.Rate.
    }
}

world.Solvers.Add<CombustionSolver>();

var config = new AtmosConfig(world.Config);
config.SolverConfigurations.Add(new CombustionSettings(rate: 0.5f));
world.SetAtmosConfig(config); // recorded, so replay changes the rate at the same tick
```

`[NumosSerialize]` members have the `Numos.API` generator write `SemanticallyEquals` and `ComputeStateHash`. The
generated code walks members in id order through one `WriteState` method that drives an `IStateSink`. The hash is that
walk fed into `StateHashSink`. The saved bytes are the same walk fed into `StateBinarySink`. All three types are in
`Numos.CoreSim.State.Advanced`. Floats compare by bits, dictionaries and sets go in canonical key order, and
`GasProperties` references are identified by name. `GasReactionConfig` and both reaction types are built this way, as
are Numos's own configuration scalars and `GasProperties`.

`[NumosSnapshotOf(typeof(AtmosChunk))]` on a partial class generates the whole snapshot from the marked members of the
live type. Chunk, grid, and world state is declared on the live type (see "Checkpoints are generated from the live
types" in `docs/deterministic_replay.md`).

The generator also writes a `ReadState` that rebuilds the object through a constructor. It binds parameters to marked
members by name (ignoring case) and sets the rest through `init` or `set` accessors. That lets a world archive carry
the configuration (see "Save portable replay files" in `docs/deterministic_replay.md`). The generator writes
`CreateSnapshot` unless the type has one. The snapshot is `this` when every marked member is fixed and of an immutable
type, as in the `CombustionSettings` example above. Otherwise it is a write-and-read copy against the gas registry,
followed by an optional `partial void OnSnapshot(IGasRegistry gases)`. One module initializer per assembly registers
every configuration with `SolverConfigurationTypes` for loading. That needs the key at build time, so `Key`
must return a constant string.

Each of these types also gets the static `INumosState<T>.StateMembers`, one `AtmosStateMember` per marked member in
declaration order. A number, `bool`, `string`, or enum member, or a nullable one, gets a `WithValue`. It fills the
`ReadState` locals from the instance, replaces one, and builds the result through the same constructor and
initializers. A type restored in place gets `SetValue` descriptors through `INumosStateDescribed` instead. Every
descriptor carries the text of the member's `[Description]` and the bounds of its `[Range]`, which the generator reads
at build time. A generated checkpoint snapshot returns an empty list.

A member's wire id is FNV-1a over its name, or over the name passed as `[NumosSerialize("OldName")]` after a rename.
Membership is opt-in. `[NumosIgnore]` marks a member as deliberately not state. On a class solver or a simulation
component, `[NumosScratch]` marks a member that Numos resets after a restore, through a generated
`INumosScratchTarget.ResetScratch`.

Every type the generator writes state code for also implements `INumosStateSchema`. Its `SchemaFingerprint` starts as
FNV-1a 64 over each member's wire name and codec shape, in id order. It then folds in the fingerprint of each nested
state type the members hold, in field id order, with `NumosState.CombineSchemaFingerprint`. A world checkpoint stores
the result in each solver state and component entry. A restore can then report each entry that a type with another
schema wrote (`deterministic_replay.md`, "Schema fingerprints flag state saved with another shape").

The generator folds the nested types of its own compilation at build time. When every nested type is in that
compilation, the whole value is the generated constant `__numosSchemaFingerprint`. A nested type from another assembly
folds in at run time, through the static `INumosState<T>.SchemaFingerprint`, because that assembly can change after the
build. The constant then covers the member entries alone. Where a type reaches itself, the fold takes 0 instead of
recursing.

A class solver or simulation component can keep part of its state in a base class. The base class and every class
derived from it write one wire object. Its bytes are the bytes that one class with all of their fields would write. The
fingerprint of a derived class covers the same fields in id order. The generator chains the classes through
`protected virtual` hooks, as it does for `InjectSolverDependencies`:

| Hook                  | What an override does                                                                                  |
|-----------------------|--------------------------------------------------------------------------------------------------------|
| `WriteNumosState`     | Writes the fields with ids in a range. The base writes its own fields in the gaps between the override's, so the ids still ascend. |
| `ReadNumosStateField` | Decodes one field into a pending object, or passes an id it doesn't know to the base.                  |
| `ApplyNumosState`     | Writes the pending values into the instance, base class first, after the whole payload decodes.        |
| `HashNumosBulkState`  | Hashes the fields marked `HostEditable = false`, base class first.                                     |
| `DescribeNumosState`  | Adds the member descriptors and bulk member names, base class first.                                   |
| `ResetNumosScratch`   | Resets the `[NumosScratch]` members, base class first.                                                 |

A base class that is neither a solver nor a component gets only the hooks, from the class restored in place that
derives from it. Two such classes that share a base emit its hooks once. A class restored in place implements
`INumosStateSchema`, `INumosStateDescribed`, and `INumosBulkStateTarget` again even when its base does, because those
answers are per type. `INumosStateTarget` and `INumosScratchTarget` stay with the topmost class that implements them,
and they reach a derived class through the virtual hooks. A sealed class with no stateful base keeps the inline code.

A class restored in place that is not sealed also gets a `protected const string __numosSchemaFields`. It lists the
wire name and codec shape of every field in its chain. A derived class in another assembly can't see the base's
private fields. Its generator reads this constant for the fingerprint and for the id collision check. The class also
gets a `protected static` method, `FoldNumosSchema`, which folds in the nested types of the chain's fields in an id
range. The derived class calls it for the ranges between its own fields, like `WriteNumosState`. Its fingerprint then
matches one class that holds every field, even when a nested type in the base is `internal` to the base's assembly.

The generator reports:

| ID              | Severity | Raised when                                                                                                   |
|-----------------|----------|---------------------------------------------------------------------------------------------------------------|
| `NUMOSSTATE001` | Error    | The type, or a type it's nested in, isn't `partial`. This includes a class solver with only `[NumosScratch]` members. |
| `NUMOSSTATE002` | Error    | The type is generic or nested in a generic type.                                                              |
| `NUMOSSTATE005` | Error    | Two members' wire names hash to the same id, in one class or across a class and its base classes. The message names both. |
| `NUMOSSTATE007` | Error    | A member's type is not supported (delegates, `object`, `List<T>`, `HashSet<T>`, `SortedSet<T>`, or `SortedDictionary<TKey, TValue>` outside a class solver or simulation component, unknown quantity aliases, and other unsupported types). |
| `NUMOSSTATE008` | Error    | A solver configuration hand-writes `SemanticallyEquals`/`ComputeStateHash`, a snapshot `Capture`/`RestoreInto`, a class solver `ResetScratch`, or a class declares one of the state hooks it would get. |
| `NUMOSSTATE009` | Error    | `[NumosSerialize]` is on a struct that implements `IAtmosWorldSolver`. Stateful solvers must be classes.       |
| `NUMOSSTATE011` | Error    | A member has both `[NumosSerialize]` and `[NumosIgnore]`.                                                     |
| `NUMOSSTATE012` | Error    | `[NumosSerialize]` is on a static or const member.                                                            |
| `NUMOSSTATE013` | Error    | A type built from data (a configuration or value type) derives from a class other than `object`. Or a class solver or simulation component that marks a member derives from a class in another assembly. That class has no generated state or none of the hooks above. |
| `NUMOSSTATE014` | Error    | No constructor binds: a parameter matches no member, can't take its type, or a member has no setter.          |
| `NUMOSSTATE015` | Error    | `Key` returns a blank string.                                                                                 |
| `NUMOSSTATE016` | Warning  | A mutable field, or an auto-property with `set`/`init`, has neither `[NumosSerialize]` nor `[NumosIgnore]`. This includes a snapshot's live type, except a member a `Count` names. A class solver gets it even when it marks nothing. On a class solver or simulation component, and on a base class of one in the same project, it also covers a `readonly` field or get-only auto-property that holds an array or a mutable `System.Collections.Generic` collection. `[NumosScratch]` silences it too. |
| `NUMOSSTATE017` | Error    | `[NumosSerialize("...")]` passes a blank wire name.                                                           |
| `NUMOSSTATE018` | Error    | A solver configuration's `Key` doesn't return a compile-time constant.                                        |
| `NUMOSSTATE019` | Warning  | A solver configuration is private or protected (or nested in one), so the module initializer can't name it.   |
| `NUMOSSTATE020` | Error    | A marked member of a solver or simulation component is `readonly`, get-only, or `init`, so a restore cannot assign it in place. A non-nullable `List<T>`, `HashSet<T>`, `SortedSet<T>`, `Dictionary<TKey, TValue>`, or `SortedDictionary<TKey, TValue>` is exempt, because the restore refills it. |
| `NUMOSSTATE021` | Error    | A `[NumosSnapshotOf]` snapshot, or a type it's nested in, isn't `partial`.                                      |
| `NUMOSSTATE022` | Error    | The snapshot is a struct, record, generic, abstract, or static, or derives from a class other than `object`.    |
| `NUMOSSTATE023` | Error    | The live type isn't a non-generic class in the same project, or it is `file`-local or nested in a `file` type.  |
| `NUMOSSTATE024` | Error    | The live type has no `[NumosSerialize]` members.                                                                |
| `NUMOSSTATE025` | Error    | A marked live member is private or protected, so the generated snapshot can't read it.                          |
| `NUMOSSTATE026` | Error    | A marked live member is mutable and not an array, a live type with a snapshot, or an adapter property.          |
| `NUMOSSTATE027` | Error    | The snapshot declares a generated member's name itself, other than as a get-only partial property.              |
| `NUMOSSTATE028` | Error    | `Count` names something other than a settable instance `int` the snapshot can reach.                            |
| `NUMOSSTATE029` | Error    | `Count` is on a member that isn't an array, `FlatArray<T>`, or list of live children.                           |
| `NUMOSSTATE030` | Error    | Two snapshots name the same live type.                                                                          |
| `NUMOSSTATE031` | Error    | `Count` is on a member of an ordinary serializable type, where it means nothing.                                |
| `NUMOSSTATE032` | Error    | A serializable type, class solver, or snapshot is `file`-local or nested in a `file` type.                      |
| `NUMOSSTATE033` | Error    | A property has `[field: NumosSerialize]`. The mark lands on the backing field, which the generator doesn't read. Use `[NumosSerialize]` on the property. |
| `NUMOSSTATE034` | Error    | `[NumosSerialize]` is on an indexer, which doesn't hold one value.                                              |
| `NUMOSSTATE035` | Error    | A member has `[NumosScratch]` together with `[NumosSerialize]` or `[NumosIgnore]`.                              |
| `NUMOSSTATE036` | Error    | `[NumosScratch]` is outside a class solver, a simulation component, or a base class of one, or on a static, const, indexer, or backing-field target. |
| `NUMOSSTATE037` | Error    | A `[NumosScratch]` member is `readonly`, get-only, or `init`, and its type is not a class or interface with a parameterless `Clear()`. |
| `NUMOSSTATE038` | Error    | An assignable `[NumosScratch]` member has an initializer. The reset sets the member to `default` and does not repeat the initializer. |
| `NUMOSSTATE039` | Error    | A `[SimulationComponent]` class is a record, static, or abstract, or has no public or internal parameterless constructor. Or it is private or protected (or nested in such a type), or also implements `IAtmosWorldSolver` or `IAtmosSolverConfiguration`. |
| `NUMOSSTATE040` | Error    | The key passed to `[SimulationComponent]` is blank.                                                             |
| `NUMOSSTATE041` | Warning  | `[NumosSerialize(HostEditable = false)]` is on a member of a type that is neither a class solver nor a simulation component, where it has no effect. |
| `NUMOSSTATE045` | Error    | A `[GasComponent]` struct is not a record struct, is private or protected (or nested in such a type), or also implements `IAtmosSolverConfiguration`. |
| `NUMOSSTATE046` | Error    | The key passed to `[GasComponent]` is blank.                                                                    |
| `NUMOSSTATE047` | Error    | A `[NumosSerialize]` member of a `[GasComponent]` struct is not a primitive, enum, quantity alias, string, or `Int3`, or a nullable one of those. Arrays and collections are not allowed, because every copy of the configuration shares the component. Nested state types and `GasProperties` are not allowed either. |
| `NUMOSSTATE048` | Error    | A `[GasComponent]` struct has no `[NumosSerialize]` member.                                                     |
| `NUMOSSTATE049` | Error    | Two `[GasComponent]` structs in one assembly pass the same key.                                                 |
| `NUMOSSTATE050` | Warning  | A `[NumosSerialize]` member with `[Range]` is not a number, a quantity alias, or a nullable one of those. Its member descriptor gets no range. |

A solver can cache anything derived from the settings or the gas registry under a `SolverDataKey<T>`. Numos drops
that value whenever the configuration changes.

The world owns the instance of a catalog solver. Removing the stage keeps the instance, and adding the stage again
puts the same instance back. Its `[NumosSerialize]` members get the values they had right after the constructor ran,
and its `[NumosIgnore]` members keep theirs. The world disposes an `IDisposable` instance when the world is disposed.
An instance passed to `Register` stays caller-owned, and the caller disposes it.

### 12.3 Per-chunk solver state with `ChunkField<T>`

Solvers often need their own per-voxel or per-chunk state, such as fire exposure or a burn counter. A `ChunkField<T>`
names one kind of that storage. Each chunk gets its own array for the field. Numos restores rollback fields
automatically.

Declare fields once, in `static readonly` members:

```csharp
static class FireData
{
    // Captured in checkpoints and state hashes, restored on rollback.
    public static readonly ChunkField<float> Exposure =
        ChunkField<float>.Register("my-mod/fire/exposure", rollback: true);

    // One fixed-size array per chunk instead of one element per voxel.
    public static readonly ChunkField<int> BurnCount =
        ChunkField<int>.Register("my-mod/fire/burn-count", rollback: true, length: 1);

    // Scratch storage. Never captured.
    public static readonly ChunkField<float> Scratch = ChunkField<float>.Register("my-mod/fire/scratch");
}
```

Solvers reach the storage through the tick context. `context.Chunks(simulation)` returns a view per chunk, and
`chunk.Get(field)` returns the live array as a `FlatArray<T>`. It is shaped like the chunk for per-voxel fields and
one-dimensional for fixed-length ones. `AsSpan()` is the cheapest way to sweep the whole field.

```csharp
world.Solvers.Register("my-mod/fire", context =>
{
    foreach (AtmosSimulation simulation in context.Simulations)
    {
        AtmosSolverChunks chunks = context.Chunks(simulation);
        Parallel.For(0, chunks.Count, index =>
        {
            AtmosSolverChunk chunk = chunks[index];
            Span<float> exposure = chunk.Get(FireData.Exposure).AsSpan();
            chunk.Get(FireData.Scratch).Clear();
            for (int voxel = 0; voxel < exposure.Length; voxel++)
                exposure[voxel] += 1f;

            chunk.Get(FireData.BurnCount)[0]++;
        });
    }
});
```

The views never take the simulation's state lock, so handing them to `Parallel.For` workers is safe. The facade does
take that lock, so calling it from a worker mid-tick throws. Several workers that touch the same field on the same
chunk for the first time still get one shared array. Synchronizing writes to that array is the solver's job. Views
are valid only until the tick ends, and using one later throws. Ask the context again in each callback instead of
keeping views.

`chunk.Get(field)` creates the storage when the chunk has none. A solver that only looks at a field should call
`chunk.TryGet(field, out var values)` instead. It returns `false` and `default` when the chunk has no storage, and it
never allocates. `chunk.Has(field)` answers the same question without the view. A mixture page has the same two
members. Both calls take no lock and throw like `Get` when the view is default or its tick ended.

Outside a tick, `simulation.TryGetChunkField(handle, field, out var values)` gives host code a read-only view of the
same storage. It never allocates. It returns `false` when the chunk has no storage for the field yet, which reads as
every element being `default`. Reading therefore cannot change a checkpoint or a state hash.

Host code writes a rollback field through three recorded calls:

- `simulation.SetChunkData(handle, field, index, value)` stores one element.
- `simulation.WriteChunkData(handle, field, values, start)` copies a run of elements.
- `simulation.FillChunkData(min, max, field, value)` stores one value in every voxel of a box in global voxel
  coordinates. It works on per-voxel fields only, and it skips chunks that do not exist.

Each call records one operation, so replay reproduces the write. The calls reject transient fields, because a restore
clears those. A write creates the storage when the chunk has none, as `Get` does. It never wakes a sleeping chunk.
"Write chunk data from host code" in `docs/deterministic_replay.md` covers the operations and their replay failures.

`simulation.Dangerous().GetChunkField(handle, field)` also returns a writable view and creates the storage on first
use. Writes through it are not recorded, so a recording replays to a different state if a host writes between
recorded ticks. Creating a rollback field's storage also adds a zero-filled array to the next checkpoint and changes
the state hash. Use the view only to seed rollback fields before capturing the starting checkpoint. After that point,
change them through the recorded calls or deterministic solver callbacks. Replay re-runs the solver to regenerate its
writes.

While the world records, each `Dangerous().GetChunkField` call outside a tick raises
`AtmosWorld.UnrecordedAccessCount`. The count measures views handed out, so a read-only use also counts. Calls from a
solver callback do not count. `AtmosWorldRecording.UnrecordedAccessCount` holds the value at capture or stop. A
nonzero value means replay of that recording may not match the original run. `StartRecording` resets the count and
`ResumeRecording` keeps it. The count is not serialized, so a recording read from a file reports 0.

#### Lifetime and allocation

A chunk allocates a field's array, filled with default values, the first time anything calls `Get` or
`Dangerous().GetChunkField` for it. A recorded write also allocates it. A chunk does not allocate up front for every
registered field. Zero-filled rollback arrays would then show up in every checkpoint and change state hashes for
chunks no solver touched. `TryGet` and `Has` never allocate, so a solver can look at every chunk without creating the
field in each one. Arrays survive ticks, sleep, and solver removal. Unregistering a chunk or restoring a checkpoint
detaches them, so earlier references still point at the old storage.

On restore, rollback fields get independent copies of their checkpoint values. Fields first created after the
checkpoint disappear, and asking for them again allocates fresh defaults. Transient fields always start fresh.

#### Keys and registration conflicts

The field registry is process-wide. Every simulation, world, and loaded assembly shares it, so a key registered by one
mod is the same field everywhere. Namespace keys (`my-mod/fire/exposure`, not `exposure`).

Registering a key that already exists returns the same `ChunkField<T>` if the definition matches in element type,
length, rollback policy, and clear flags. Any difference throws `InvalidOperationException` that names both
definitions. Two solvers cannot share incompatible storage. Each key holds a slot for the life of the process, so
register fields once, not per tick or per simulation.

An assembly registers its `[ChunkComponent]` fields, solver configurations, and gas components
from module initializers. The CLR runs them when something in the assembly first runs. A host that loads a `.numos`
file before that point gets a `NotSupportedException` for an unknown key. To avoid it, call the generated
`MyMod.NumosModule.EnsureRegistered()` first. The class is public and lives in a namespace built from the assembly name
(`MyMod` here), with each part made a valid identifier. Numos emits it once per assembly that has any of these
registrations. An assembly that declares its own
`NumosModule` in that namespace gets none. `Numos.CoreSim` gets none either, because any load runs its code first.

#### Rollback keys are a compatibility contract

Checkpoints capture rollback fields by key. Checkpoints and state hashes include the key, element type, length, and the
exact bytes of every element. Changing any of these breaks compatibility with saved checkpoints and recorded hashes.
Elements must contain no managed references. Numeric types, enums, and reference-free structs work, and registration
rejects anything else. Keep custom struct layout, padding, and byte order stable too. Only primitive and enum fields
can be saved in a `.numos` replay file. See "Rollback chunk fields in the file" in `docs/deterministic_replay.md`.

Captured arrays are ordered by ordinal key. Each field also has a slot index in every chunk, assigned in registration
order, which depends on static initialization order. Numos never writes slots to checkpoints or hashes, and slots
never affect their order.

#### Snapshots

A conditional snapshot request copies a chunk only when its version differs from the known one, also when the request
includes `AtmosChunkSnapshotFields.SolverArrays`. That works because every rollback field write advances the revision:

- A recorded host write (`SetChunkData`, `WriteChunkData`, `FillChunkData`) advances it.
- Each `Dangerous().GetChunkField` call for a rollback field advances it. A write through an array kept past the next
  snapshot does not, so the host gets the array again for each batch of writes.
- A stage that writes a rollback field in place calls `AtmosSolverChunk.MarkChanged()` once per chunk and run. A writer
  on the chunk that wrote a voxel in the same run already advanced it. The built-in stages follow this rule, and a
  custom stage that skips the call leaves renderers with stale solver arrays.

Snapshot entries expose `Key` and `CopyValues<T>()`. `CopyValues<T>()` returns a copy, so inspecting a snapshot cannot
change the saved state.

#### Grouping fields with `[ChunkComponent]`

A solver's fields usually belong together, and it reads them together. A `[ChunkComponent]` struct declares the group
once. Each instance field lowers to one `ChunkField<T>`, so the storage stays one array per field and per chunk. Numos
never allocates an array of the struct, and a voxel loop over one field touches only that field's memory.

```csharp
[ChunkComponent("my-mod/fire", ClearOnVacuum = true)]
public partial struct Fire
{
    [NumosSerialize] public float Exposure;              // my-mod/fire/Exposure, per voxel, saved
    [NumosSerialize, PerChunk] public int BurnCount;     // my-mod/fire/BurnCount, one per chunk, saved
    [NumosScratch] public float Heat;                    // my-mod/fire/Heat, per voxel, never saved
}
```

The key of a field is `{component key}/{wire name}`. The wire name is the field name, or the name passed to
`[NumosSerialize("...")]`, which keeps a key stable through a rename. The fields map onto `Register` like this:

- `[NumosSerialize]` is `rollback: true`. The element type must be a primitive or an enum, so a `.numos` file can
  hold every saved component field. A struct element is an error. A field registered by hand can hold one, but
  then a `.numos` file cannot.
- `[NumosScratch]` is `rollback: false`. The element type must be unmanaged.
- `[PerChunk]` is `length: 1`, and `[PerChunk(Length = n)]` is `length: n`. Without it the field is per-voxel.
- `ClearOnSleep`, `ClearOnWake`, and `ClearOnVacuum` on the attribute apply to every field.

Fields are opt-in. Every instance field needs `[NumosSerialize]` or `[NumosScratch]`. An unmarked field is a warning,
and the generator leaves it out. A mark on a static field or a property is an error. `[NumosIgnore]` on a field is an
error too, because the field would have no meaning. The state generator ignores the struct, although its fields carry
state marks. `[NumosScratch]` on a component field is therefore not `NUMOSSTATE036`.

Nothing reads or writes the struct's own fields. The generator ships a diagnostic suppressor that removes the
compiler's unused-field warnings (CS0649, CS0169, CS0414) from marked fields, so an `internal` component builds with
warnings as errors. An unmarked field keeps them.

The generator adds two nested types to the struct and one accessor class next to it:

- `Fire.Fields` holds one `ChunkField<T>` property per field. Host code passes `Fire.Fields.Exposure` to
  `TryGetChunkField` and to the recorded `SetChunkData`, `WriteChunkData`, and `FillChunkData` calls. The class
  initializes on first access, and the module initializer runs it when code in the assembly first runs.
- `Fire.View` is a `readonly ref struct` with one live `Span<T>` per field. Each extension member that returns it looks
  every field up once.
- `FireComponentAccessors` holds C# 14 extension members on `AtmosSolverChunk`, `AtmosSolverGasMixturePage`, and
  `AtmosSolverChunks`. `AccessorName` replaces `Fire` in their names.

| Member                      | On                       | Does                                                              |
|-----------------------------|--------------------------|-------------------------------------------------------------------|
| `GetFire()`                 | chunk view, mixture page | Returns the view and creates the storage of every missing field.  |
| `TryGetFire(out Fire.View)` | chunk view, mixture page | Returns `false` and creates nothing when the component is absent. |
| `HasFire`                   | chunk view, mixture page | Tells whether the chunk has the component. Never creates storage. |
| `WithFire()`                | `AtmosSolverChunks`      | Enumerates the chunks that have the component, with their views.  |

The storage of the first declared `[NumosSerialize]` field records whether a chunk has the component. A restore drops
scratch storage and keeps saved storage, so a saved field answers the same in a live run and after a restore.

A component with only scratch fields gets a hidden saved field instead, the presence marker. Its key is
`{component key}#present`. It holds one `byte` per chunk and has the component's `ClearOnSleep`, `ClearOnWake`, and
`ClearOnVacuum`.
A clear zeroes the byte but keeps its storage, and only the storage counts. So presence lasts exactly as long as it
does for a component with a saved field.

The marker sits in a file-local class next to the accessors. It is not in
`Fire.Fields`, so no recorded host call can target it. The view constructor creates the marker, so every view comes
with presence. A `TryGetFire` that finds the marker after a restore creates zeroed scratch storage, so it can allocate.

A field key has a slash after the component key, so no field of a component with the same key can produce the marker
key. A shorter component key still can. A declaration that shares the marker's storage makes the
component present wherever the declared field has storage. Thus, any declaration of the marker key is an error
(`NUMOSCOMPONENT016`), even one identical to the marker.

`GetFire()` creates every field at once, so one `Has` check is enough, and it costs one lookup instead of one per field.
A host can still create one field alone with `SetChunkData`. A `TryGetFire` that then succeeds creates the other fields,
as `GetFire()` does. So does each view that `WithFire()` yields. Each item from `WithFire()` has `Chunk` and `Fire` and
deconstructs into both:

```csharp
foreach (var (chunk, fire) in context.Chunks(simulation).WithFire())
{
    for (int voxel = 0; voxel < fire.Exposure.Length; voxel++)
        fire.Exposure[voxel] += fire.Heat[voxel];
}
```

The generator checks field keys across the components of one compilation. One key with two identical definitions is
`NUMOSCHUNK012`, and one key with two different definitions is `NUMOSCHUNK011`. A component with a conflicting key
generates nothing. A conflict between two assemblies throws `InvalidOperationException` when the second one registers.
The component diagnostics are:

| ID                  | Severity | Raised when                                                                                         |
|---------------------|----------|-----------------------------------------------------------------------------------------------------|
| `NUMOSCOMPONENT001` | Error    | The type isn't a struct, or it or a type around it isn't `partial`, is generic, or is `file`-local. |
| `NUMOSCOMPONENT002` | Error    | The struct or a type around it isn't `public` or `internal`, so the accessors can't reach it.       |
| `NUMOSCOMPONENT003` | Error    | The component key is blank.                                                                         |
| `NUMOSCOMPONENT004` | Warning  | An instance field has neither `[NumosSerialize]` nor `[NumosScratch]`.                              |
| `NUMOSCOMPONENT005` | Error    | A mark sits on a property or a static field, a field has `[NumosIgnore]`, or a mark is invalid.     |
| `NUMOSCOMPONENT006` | Error    | A saved field's type isn't a primitive or an enum.                                                  |
| `NUMOSCOMPONENT007` | Error    | A scratch field's type isn't unmanaged.                                                             |
| `NUMOSCOMPONENT008` | Error    | A `PerChunk` length is negative.                                                                    |
| `NUMOSCOMPONENT009` | Error    | `AccessorName` isn't a valid C# identifier.                                                         |
| `NUMOSCOMPONENT010` | Warning  | An accessor name collides with a view member or another accessor. The component gets no accessors.  |
| `NUMOSCOMPONENT011` | Error    | Two fields have the same wire name, so they would share a key.                                      |
| `NUMOSCOMPONENT012` | Error    | The project uses C# 13 or earlier. `Fields` and `View` are still generated.                         |
| `NUMOSCOMPONENT013` | Error    | The struct has no marked instance field.                                                            |
| `NUMOSCOMPONENT014` | Error    | A member of the struct is named `Fields` or `View`, which the generated nested types use.           |
| `NUMOSCOMPONENT015` | Warning  | A marked field has an initializer. Storage starts at the default value and never runs it.           |
| `NUMOSCOMPONENT016` | Error    | Every field is scratch, and another declaration uses the presence key `{component key}#present`.    |

Each of these is an invalid mark under `NUMOSCOMPONENT005`: both marks on one field, a blank wire name, a `Codec` or
`Count` setting, a `ref` field, and a fixed-size buffer.

The generator ships inside the `Numos.API` package under `analyzers/dotnet/cs`. `Numos.API.Dangerous`,
`Numos.Solvers`, `Numos.Testing`, `Numos.Serialization`, `Numos.Workbench`, and `Numos.Viewer` pass it on. Projects
in this repository that reference `src/Numos.API` with a `ProjectReference` do not get it that way. They reference
`src/Numos.API.Generators` directly with `OutputItemType="Analyzer"`, as `tests/Numos.API.Tests` does.

#### Reading gas through the chunk view

A stage usually needs the gas state next to its own fields. The chunk view gives it read-only live spans:

| Member                                  | Chunk view | Mixture page | Unit            |
|-----------------------------------------|------------|--------------|-----------------|
| `Temperature`                           | yes        | yes          | K               |
| `Pressure`                              | yes        | yes          | Pa              |
| `HeatCapacity`                          | yes        | yes          | J/K             |
| `Moles(gasId)`, `ColumnMoles(column)`   | yes        | yes          | mol             |
| `IsVacuum`                              | yes        | no           | flag            |
| `Classification`                        | yes        | no           | room ID         |

Reads are always allowed during a stage. The spans are the chunk's own storage, so a read after a commit sees the new
values. The view also gives the active-air list, the gas columns, `Version`, and `AirTopologyVersion`. Its in-chunk
neighbor helpers are `ResolveNeighbors`, `IsBoundary`, and `NeighborDirections`. "Read gas from a stage" in
[Using Numos](using.md#read-gas-from-a-stage) covers them.

### 12.4 How a stage writes gas state

Gas, temperature, and the three caches (pressure, heat capacity, and the vacuum flag) must agree after every write.
`advection`, `vacuum-cleanup`, and the thermal stages read the caches and do not recompute them, so one stale cache
changes every later stage. A stage therefore writes gas and temperature through two calls only:

- A chunk writer (`chunk.BeginWrite` or `page.BeginWrite`) commits changes inside one chunk or mixture page.
- A transfer batch (`context.BeginTransfers`) moves gas and heat between cells in any chunk, simulation, or page.

Both run the same commit loop. It stores each voxel's moles and temperature and rebuilds its caches before the call
returns, so no stage ever reads a stale cache. The built-in stages use the same two calls.
[Using Numos](using.md#commit-gas-and-heat-with-a-chunk-writer) is the authoring guide. This section states the rules.

#### The commit rule

A delta commit (`Apply`, `ApplyVoxel`, and the cells of a transfer batch that move gas) takes a mole change per gas
and an energy `ΔE′` relative to the voxel's own temperature:

```
n_new   = n_old + Δn                                  // per column, in float
C_new   = Σ max(n_new, 0) * Cv                         // GasPhysics.AddHeatCapacity, in column order
ΔE′     = Q + Σ arrivals Δn * Cv * (T_in − T_old)      // heat added, plus what arriving gas brings
T_new   = T_old + ΔE′ / C_new                          // GasPhysics.TemperatureAfterHeat
P_new   = Σ n_new * T_new * R / V
```

Gas that leaves goes at `T_old`, so it adds nothing to `ΔE′`, and a drained voxel keeps its temperature bit for bit.
The rule avoids the blend `(C_old * T_old + ΔE) / C_new`. In a nearly drained voxel that blend divides the rounding
error of `C_old * T_old − Σ debits` by a near-zero heat capacity. The temperature can then be off by hundreds of
kelvins.

The other calls feed the same temperature rule:

- `React` sets `ΔE′ = Q − Σ Δn * Cv * T_old` in column order, so `U = C * T` gains exactly the reaction heat `Q`. A
  consumed gas leaves its sensible heat behind, and a produced gas takes its share from the mixture.
- `ApplyHeat` and a transfer cell that only receives `Conduct` records keep their moles and read `C` from the cache.
- `SetState` takes an internal energy `U` at a 0 K reference and stores `T = U / C`, with `C` summed in double. The
  `euler-flow` write-back uses it with `U = E − K`.

Phase change (§8.2) commits once per voxel with `ΔE′ = Σ n_c * ΔU_vap`, so the condensate leaves at `T_old`.

Every commit reads `T_old` through `GetValidatedTemp`, and it never stores an invalid temperature. A result at or below
0 K stores `DefaultTemperatureFallback`. A non-finite result keeps `T_old`. A mole result that is negative or not
finite stores 0, and `React` also stores 0 for a positive result below 1e-10 mol.

A voxel whose moles sum to zero or less takes the vacuum branch. Its moles, pressure, and heat capacity become zero,
its vacuum flag is set, and its `ClearOnVacuum` field values reset. Its temperature keeps its value, because no gas is
left to hold another one. `ClearToVacuum` takes the same branch for one voxel, whatever it held. On a mixture page,
`R / V` comes from each cell's own volume.

#### Order and threading

A voxel's new state reads only that voxel, so the order of voxels and of range calls does not change a writer's
result. Workers can commit disjoint ranges of one writer at the same time. A chunk has one open writer at a time.

A transfer batch must not depend on the worker that appended a record. `Apply` takes the direct records in append
order, then each lane in storage order: grid chunks by simulation and position, then mixture pages by index. Each cell
sums its debits and credits in that order, in double. The debits of one gas can add up to more than the cell holds.
The batch then scales each of them by `held / requested`, so the cell cannot go negative and mass stays conserved. The
batch reserves each lane's range in every target's entry buffer on the tick thread, in lane order. The scatter and the
per-chunk commits then run in parallel, because no two ranges overlap.

`AtmosParallel.Run` runs a custom stage's phase on the scheduler the built-in stages use, and
`AtmosParallel.WorkerCount` is its worker limit. A phase must give the same result for any worker count and any item
order.

#### Revisions, wakes, and the sleep stamp

A writer's `Complete()` and a batch's `Apply()` advance the revision of each chunk they wrote, once. A stage that
changes a rollback chunk field without such a write calls `MarkChanged()`. That call only advances the revision: it
wakes nothing, leaves the sleep stamp alone, and cancels no sleep request. `Complete()` and `Apply()` also decide
whether a sleeping chunk wakes:

- A gas commit wakes a chunk that slept when the writer opened, under one condition. The commit stores a mole amount
  or a temperature with different bits, or leaves a voxel without gas.
- A heat-only commit (`ApplyHeat`, or a cell that only receives `Conduct` records) never wakes a chunk. Chunks with a
  temperature difference across their face would otherwise keep waking each other and never sleep.
- `ClearToVacuum` never wakes a chunk, so `vacuum-cleanup` can empty a chunk that just fell asleep.

A write that leaves a sleeping chunk asleep moves its `SleepStamp` to the next odd value, once per writer or batch. A
writer that only cleared voxels leaves the stamp alone. `euler-flow` and `advection` look at each chunk whose stamp
turned odd. They wake it when heat opened a pressure step across a face inside it (§5.6, §9).

A stage asks for sleep with `RequestSleep()`. Numos applies the requests when the stage returns, simulations in tick
order and chunks in grid order. A later commit in the same stage that changes the chunk by the wake test cancels the
request. A commit's wake and `QueueWake()` wait in a queue on every thread, also on the callback thread. The queue
runs in grid order when the stage returns, or earlier when the stage calls `RunQueuedWakes()`. `Wake()` wakes the
chunk at once. `Wake()` and `RunQueuedWakes()` run only on the callback thread with no `AtmosParallel.Run` open, and
throw anywhere else. A host can tick a world from a phase item, so the check counts only the phases that the tick
opened.

#### Repairs, diagnostics, and checked mode

Each check is a compare next to a load the commit loop already does. A repair is counted in an
`AtmosCommitDiagnostics`, together with the moles and energy it created or removed. `Complete()` and `Apply()` return
the counts, and `AtmosWorldSolverPipeline.GetCommitDiagnostics(stageName)` sums a stage's latest run.

Rounding alone causes some repairs, such as a drained voxel that ends a few ulps below zero. With
`AtmosWorldSolverPipeline.CheckedCommits` on, a repair larger than a relative error of 2⁻¹⁹ throws instead, and the
message names the stage, chunk, voxel, and gas. A non-finite value always throws. So does an overdraw beyond rounding
in an `AtmosOverdraw.Fail` batch. The default comes from the `Numos.CheckedCommits` `AppContext` switch, which the
Numos test suites turn on. The switch is not state, so a run that throws nowhere gives the same bits with it on or off.

### 12.5 Stages that touch portals and docks

#### Writing a custom solver that touches portals

To see explicit links, a custom stage must pass an `AtmosNeighborSelection` as `Register`'s `neighbors` argument. A
stage registered without a selection gets an *empty* topology view. `context.Topology.GetOwnedEdges()` silently
returns nothing, and `GetNeighbors(cell)` returns no explicit neighbors. No exception warns you that a portal-aware
stage forgot to ask for a selection.

This stage replaces Numos' built-in portal and dock gas physics with its own:

```csharp
// Disable Numos' own portal/dock gas physics world-wide. Cartesian flow keeps running unaffected.
world.Solvers.SetEnabled(NumosStages.ExplicitGasTransport, false);

world.Solvers.Register(
    "game/custom-portal-gas",
    context =>
    {
        AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
        foreach (AtmosNeighborEdge edge in context.Topology.GetOwnedEdges())
        {
            // edge.First and edge.Second are the two AtmosCellRef endpoints of one portal or dock link.
            // TryGetTransferCell returns false for a solid or void endpoint, which then moves nothing.
            if (!context.TryGetTransferCell(edge.First, out AtmosTransferCell first) ||
                !context.TryGetTransferCell(edge.Second, out AtmosTransferCell second))
            {
                continue;
            }

            // Compute the request from the state at the start of the run, then append it. The batch commits
            // every record at once, so no link sees another link's result.
            transfers.Move(first, second, oxygenId, ValveRequest(edge, context));
        }

        transfers.Apply();
    },
    new AtmosNeighborSelection(
        "game/custom-portal-gas/v1",
        includeCartesian: false, // this solver only ever cares about explicit links, not ordinary walls
        static link => (link.Flags & ExplicitLinkFlags.GasTransport) != 0),
    after: NumosStages.EulerFlow);
```

`AtmosNeighborSelection` has two knobs. Picking the wrong one is the most common mistake.

- `includeCartesian` adds every ordinary ±X/±Y/±Z neighbor to the compiled view alongside explicit links. Set it to
  `false` for a solver that only cares about portals and docks, like the example above. This keeps `GetOwnedEdges()`
  cheap, because the view walks only the sparse explicit edge list instead of every voxel in every chunk.
  `AtmosNeighborSelection.All(...)` also works for a portal-only stage. It compiles in every ordinary Cartesian edge.
  `GetOwnedEdges()` then walks all six directions of every voxel in every chunk and discards them with a
  `Kind != Explicit` check. Use `All`, or set `includeCartesian` to `true`, only when the same interaction must also
  travel through ordinary walls. Fire or sound spreading through both open doorways and portals is an example (see
  [Use portals from a custom solver](using.md#use-portals-from-a-custom-solver)).
- The `explicitLinks` selector decides which links are "yours." Numos calls it once per link, only when topology or
  solver registration changes, never per tick. It must therefore be a pure function of the link's `Flags` and
  endpoints, with no captured per-tick state. `ExplicitLinkFlags` reserves bits beyond
  `GasTransport` and `ThermalTransport` for this reason. If you give a link a host-defined bit, your selector alone
  can pick it out. One link can then opt in or out of your interaction independently of Numos' own physics.

The selection's `Key` string is more than a label. Numos checkpoints it as part of that solver's registration and
folds it into world state hashing. Two builds that use the same key must agree on what the selector matches. Bump the
key (`"v1"` → `"v2"`) when you change what a selection includes. A reused key on a semantically different selection
makes a restored checkpoint compile the wrong topology.

`GetOwnedEdges()` re-derives current chunk membership on every enumeration and visits each physical adjacency
exactly once. This suits a *conservative* transfer, where gas removed from one endpoint is added to the other exactly
once, whichever endpoint you started from. It returns a struct enumerable. A `foreach` over an explicit-only view
allocates nothing, and the Cartesian walk copies the simulation list and each simulation's chunk handles once. A
performance-sensitive tiled solver should instead call `context.Topology.GetChunk(simulation, chunk)` once per chunk
and then `GetNeighbors(voxelIndex)` per voxel. That enumerable is allocation-free and does not re-derive chunk
membership on every voxel.

The compiled topology describes only structural adjacency. Solid and void cells still appear as neighbors, so a
portal endpoint in a wall is still a valid edge in `GetOwnedEdges()`. `context.TryGetTransferCell` returns `false` for
such an endpoint, so a stage that resolves its cells that way cannot move gas into a solid voxel. A transfer batch also
keeps the caches current and wakes each sleeping chunk whose gas it changed (§12.4).

If your stage moves gas or energy across a link, treat a cell with multiple explicit neighbors the way the built-in
stage does. Compute every edge's request from one unchanged snapshot of the tick's starting state. Cap everything
that leaves one cell for one gas with a single shared limiter, so the sum cannot exceed what the cell had. Then commit
the results. A transfer batch does the last two steps. It reads each cell's moles when `Apply` starts, scales the
debits of an overdrawn cell and gas, and commits every record at once.

A cell can have any number of portals attached to it, while a Cartesian voxel has at most six neighbors. Consider a
naive loop that reads one edge, writes it, and moves to the next. The first edge drains a shared cell dry and starves
every later edge. The result then depends on edge iteration order. Numos' determinism contract forbids that order
dependence.

#### Extending portal and dock transport

`explicit-gas-transport` and `explicit-thermal-transport` are Numos' default implementation of transport across
explicit links (portals, docks, and arbitrary `CreateLinks` batches). The pipeline does not special-case them. A host
can replace them as it would replace any other stage, as the example above does for gas.

Replacing a stage world-wide is not the only option. `ExplicitLinkFlags` reserves `GasTransport` and `ThermalTransport`
for Numos' own stages, but a `[Flags] byte` has six more bits. A link can carry a host-defined bit,
`(ExplicitLinkFlags)(1 << 2)` for example, so that a host-registered `AtmosExplicitLinkSelector` can pick it out.
Numos' built-in stages look only at the bits they know. A host therefore has three ways to combine its own physics
with theirs:

- A link mixes a built-in capability with a host-defined one. Default gas physics runs, and a custom effect layers on
  top with `Register(..., after: ...)`.
- A link uses only a host-defined bit. It opts out of default physics for that one link, and every other portal keeps
  using Numos' implementation.
- The host disables a built-in stage world-wide (as in the example above) and implements every portal's physics
  from scratch.

### 12.6 Reading velocity, momentum, and flow cost from a stage

Velocity is derived, not stored. A custom stage that wants it reads momentum and divides by the voxel's gas mass.
`EulerMomentum.GetVelocity` and `EulerMomentum.TryGetVelocity` do this from outside a tick. Inside one, a stage reads
the `EulerMomentum` fields through the chunk view like any chunk field (§12.3), in kg·m/s for the voxel's whole gas
content. `TryGet` reads a field without creating storage, and a chunk without storage for an axis has zero momentum
on it. A vacuum voxel must end the tick with zero momentum (the Euler stage asserts it in debug builds). The component
clears on vacuum, so a commit that leaves a voxel without gas zeroes its momentum. Momentum writes from a stage are
not recorded, so they only replay as deterministic solver work.

`simulation.GetLastFlowDiagnostics()` is the cost report of the latest `euler-flow` run (§5.7). It gives the
substeps, the simulated seconds, whether the cap engaged, the largest Courant number and signal speed, and the repair
counters. It keeps its values on the ticks between runs. It is a measurement, not state: zero before the first run,
under the legacy model, after a restore, and after a configuration change. A stage that runs after `euler-flow` can
read it when the cap engaged. It can then scale its own work by the gas time that the run covered.

---

## 13. Networking, replication, and recording

Numos has no networking layer. It provides the pieces a host can build replication from:

- `AtmosChunkSnapshot` is a detached copy of a chunk's state: grid position, dimensions, pressure, heat capacity,
  temperature, per-gas moles, classification, sleep state, and optionally rollback `ChunkField<T>` storage. Snapshots
  carry a chunk version, so a host can skip chunks that did not change after the last send. Momentum is a rollback
  chunk field, so a snapshot with `AtmosChunkSnapshotFields.SolverArrays` carries it, and
  `EulerMomentum.TryGetVelocity` derives the per-voxel velocity from it and the gas.
- Checkpoints and recordings (see [deterministic_replay.md](deterministic_replay.md)) describe a full continuation
  state plus the external operations since it. `Numos.Serialization` encodes them in the versioned `.numos` binary
  format. Replaying operations against a shared checkpoint is an alternative to streaming voxel state.

Recording belongs to `AtmosWorld`. Call `world.StartRecording()` to begin an operation interval across every
registered simulation. `SetAtmosConfig(...)` records a `SetAtmosWorldConfigOperation` only when the applied semantic
snapshot changes (§3.6). `CaptureRecording()` reads the interval without stopping it. `StopRecording()` returns the
detached operations. Each operation carries the completed world tick and a monotonically increasing operation
sequence. See [Deterministic replay state model](deterministic_replay.md).

The host owns wire serialization of individual snapshots, transport, quantization, and client reconciliation.

---

## 14. Known limitations

- No viscosity, no gravity. The Euler equations are inviscid and the stage applies no body forces. Boundary layers,
  drag on furniture, and stratification of heavy gases are not modelled. `MomentumDamping` is the only knob that
  removes momentum, and it does so uniformly.
- The substep cap is time dilation. When `MaxSubstepsPerSecond` engages, gas time falls behind world time while
  thermodynamics, reactions, and host code advance a full tick (§5.5). One `Δt` is global per simulation. One hot or
  light gas anywhere, such as a tritium fire at 1500 K, therefore slows the flow in every active chunk. Acoustic
  scaling (§5.11) gives each connected group its own step count, but it does not change the step of one group.
- Acoustic scaling changes the transient. Within a slowed group, real velocity is α times lower and a vent's near-field
  pressure grows with α (§5.11). The default of 1 is exact. A static chunk beside a slowed group still bounds its step.
- The static skip is exact only for a chunk whose cells share the same bits. A chunk that matches its reference to
  within `τ = 1e-6` is skipped too, and its state then differs from a swept one by about `τ`. With `WakePressureDelta`
  near 0, or with `VelocityFloor` and `SleepSpeed` both 0, it also wakes and sleeps differently from a swept chunk
  (§5.6).
- Species contacts carry a mixing pressure. A contact between gases that differ in both `Cv` and temperature
  develops the constant-volume mixing pressure of §5.9 over the cells the contact smears across. It is physical, but it
  happens at the numerical mixing rate rather than the molecular one.
- First-order smearing. Piecewise-constant reconstruction smears a contact over about ten cells and a shock over
  four or five at `Δx = 1 m`.
- Float32 at high Mach. Conserved variables and fluxes are `float`. Only the energy is `double`. Strong blasts
  push the ratio of thermal to kinetic energy, and of star to ambient pressure, into the range where single precision
  rounding shows. The negative-moles and negative-internal-energy counters then tick over (§5.7).
- Mid-tick activation is one sweep late. A chunk activated inside a tick is swept from the next sweep on. The face
  that woke it was a wall for the sweep that found it (§5.6). The wall is an approximation for that one sweep.
- Euler sleep ignores diffusion-only traffic. The Euler sleep metric is pressure and momentum (§9). Two chunks that
  mix at equal pressure across a face can therefore fall asleep mid-mix, as voxels inside one chunk can. The stage
  also exchanges diffusion only between active chunks and never wakes a chunk for it. A composition gradient across a
  face into a sleeping chunk therefore waits for another event to wake that chunk (a pressure difference, an API
  mutation). Under the legacy model the same face is one-way for a tick instead: a sleeping chunk publishes no
  boundary events until a transfer wakes it.
- Sleep is pressure-driven. Thermal diffusion can update a sleeping neighbor across a boundary. But a temperature
  gradient alone does not wake a chunk or keep its thermodynamics stage running. The heat wakes the chunk once the
  pressure step it causes inside the chunk passes the transport stage's threshold: `WakePressureDelta` under Euler
  (§5.6), `SleepEpsilon` under legacy (§9). Heat that reaches every voxel of a sleeping chunk alike opens no step, so
  it stays there until something else wakes the chunk.
- Euler flow leaves temperature differences. Compression heats gas and expansion cools it. Only species diffusion and
  conduction make the temperatures equal again, and both stop when a chunk sleeps (§7.4). At the default
  `ThermalConductance`, conduction takes hours.
- Legacy boundary flow has no shared limiter. Inside a chunk, the conductance limiter (§6.2) bounds a voxel's total
  outflow. Across chunk faces, the stage caps each face at the source's inventory on its own, after the intra-chunk
  outflow. An edge or corner voxel can therefore request more than it holds when `BulkFlowCoefficient` approaches
  0.5. The transfer batch then scales the voxel's requests down to what it holds
  (§6.5), so mass stays conserved. The faces split the gas by request, not by the limiter of §6.2. At the default
  0.125 the total stays well below inventory.
- Permeability is per voxel, not per face. A mask can block one face, but `φ` applies to all six faces of its voxel. A
  cracked thin window on one edge of a tile therefore also slows flow through the tile's other five faces. Per-face
  permeability would need six values per voxel.
- Explicit links ignore masks. A portal or dock endpoint in a voxel with blocked faces, even the mask `All`, still
  carries gas and heat through the link (§11.1). The host closes the link itself.
- A restricted face costs a neighbour read even when the voxel blocks the face itself. The face rule reads both voxels
  before it tests either mask. A test of the voxel's own bit first would skip the neighbour lookup for every face
  that the voxel blocks. At a chunk edge it would also skip the chunk lookup. Numos does not do that yet. Chunks
  without restricted faces pay nothing either way. Under `euler-flow` a restricted chunk and its neighbours also solve
  their faces one at a time instead of with the vector kernel (§5.3).
- Displacement reaches the first ring only (§3.3.1). A large region that turns solid next to a small rim puts all its
  gas into the rim in one step. The rim pressure can then jump far above the room's. The transport stages spread it on
  the following ticks.
- Displacement does not cross portals or docks. A region whose only exit is an explicit link loses its gas. So does a
  region with no open face at all, such as a sealed pocket or a fill of a whole room.
- Chunk ordering after a change. After a chunk is added or removed, or after a restore, the next tick sorts the
  simulation's chunks by grid position and allocates a new array. With many chunks that is an O(n log n) sort.

---

## 15. Porting guidance

To implement this system in another engine or language, start from these pieces:

- `AtmosWorld` and `AtmosSimulation`: the supported public facade (`Numos.API`).
- `AtmosKernel`: the internal per-simulation lifecycle and tick context.
- `Numos.Solvers`: the built-in stages and their boundary event batches. `Numos.Solvers.Transport` holds the chunk
  view, gas property table, schedule, and pressure and diffusion helpers that the transport and thermal stages share.
- `Numos.CoreSim.Solvers`: the solver math that the kernel itself uses (`AtmosSolverMath`), such as gas injection.
  It also holds the derived-state refresh that restores and configuration changes run, and the commit loops behind
  `AtmosChunkWriter`. `GasPhysics` in `Numos.CoreSim` holds the heat capacity and temperature rules that the
  commits use. `TransportPhysics` in `Numos.Solvers.Transport` holds the conduction, bulk-flow, and diffusion rules of
  the built-in stages.
- `Numos.CoreSim.Solvers.Pipeline`: the stage framework. It holds the execution context, the rate and tick
  conversions, solver data and chunk field storage, and parallel phases.
- `AtmosWorldSolverPipeline`: the world pipeline in `Numos.API`. `AtmosSolverLayoutCatalog` holds the layouts that a
  world can start with. The stage names and the two Numos layouts are `NumosStages` and `NumosLayouts` in
  `Numos.Solvers`.
- `AtmosChunk`: the parameterized voxel grid.
- `AtmosConfig`: all tunable parameters.
- `GasChannel` and `GasProperties`: simulation data structures.
- `Numos.Maths`: `Int3`, `FlatArray`, and float helpers.

§10 covers what runs in parallel and how results stay identical without threads.

### 15.1 What to build

| Component               | Status                    | Action Required                                                                                                                                                |
|-------------------------|---------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Tick driver integration | Provided                  | Call `Update(deltaSeconds)` on the world or simulation from your engine's update loop.                                                                         |
| Chunk lifecycle         | Provided                  | Call `CreateAndRegisterChunk` / `UnregisterChunk`. The simulation owns its chunks.                                                                             |
| Voxel topology          | API provided              | Populate topology through `SetChunkClassification` and `SetVoxelClassification`, and thin barriers through `SetVoxelBlockedFaces` and `SetVoxelPermeability`. |
| Gas source API          | API provided              | Use `VentGasToVoxel` for pipes and vents, and `AddGasToVoxel` or voxel gas mixtures for fires.                                                                  |
| Liquid system           | Not provided              | Condensation updates atmospheric state only. Build liquid state and integration if needed.                                                                     |
| Visualization           | Not provided in the core  | Pressure, temperature, and gas composition are available per voxel. `Numos.SimDrawer` extracts render data. The overlays, particle effects, and fog are yours. |
| Networking              | Snapshots and replay only | See §13. Wire serialization, transport, and client reconciliation are not implemented.                                                                         |

### 15.2 Memory

At 16×16×16 with one gas:

- Per chunk: about **112 KB** for `VoxelRoomMap`, `BlockedFaces`, `Permeability`, `TotalPressure`, `Temperature`,
  `TotalHeatCapacity`, `IsVacuum`, `ActiveAirIndices`, and one `GasChannel`, excluding smaller metadata.
- Per chunk with moving gas: +48 KB for the three `EulerMomentum` fields. `euler-flow` creates them the first time a
  voxel in the chunk moves.
- Per additional gas: +16 KB.
- 512 chunks (8×8×8 grid): about **56 MB** before metadata, or **80 MB** when every chunk holds moving gas.
- Checkpoints copy the same per-voxel arrays, so each voxel costs 21 bytes of built-in chunk state there. Each gas
  channel adds 4 bytes, and momentum fields add 12 bytes when the chunk has them.
- The Euler stage adds scratch per *active* chunk, pooled and reused across ticks, not per registered chunk. It uses
  two conserved buffers of 72 bytes per voxel (primitive state, energy, mass, moles, heat capacity, momentum). Each
  buffer adds 4 bytes per voxel per gas row. For a 16³ chunk that is about 600 KB plus 32 KB per gas, and two 4 KB
  face masks. A station with a few hundred chunks and a handful awake pays for the handful.

Gas channel arrays are exactly `VoxelCount` long, so these figures hold for the moles. A released channel's array
stays in memory until the garbage collector reclaims it.
