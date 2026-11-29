# Numos Atmospherics: Physical Model and Architecture

This is the engine-agnostic reference for how Numos stores atmospheric state, advances it each tick, and keeps the
result stable and deterministic. Pressure, thermodynamics, phase changes, and energy transfer use explicit SI units
throughout: pascals, kelvins, moles, joules, and cubic metres.

> **Revision**: 2026-10-21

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
single-argument `AtmosSimulation` constructor creates a private one-simulation world for convenience; multi-grid
integrations create their simulations through a shared world.

The world runs the pipeline. Each simulation's `AtmosKernel` owns its chunk lifecycle and the tick-local solver
context. The physics lives in stage components under `Numos.CoreSim.Solvers`. A chunk (§3.1) is a fixed-size block of
voxels. Numos registers, removes, and sleeps whole chunks.

### 2.2 How the pieces connect

```mermaid
graph TD
    WORLD["AtmosWorld (time, topology, pipeline)"] --> PIPE["AtmosWorldSolverPipeline"]
    WORLD --> SIM["AtmosSimulation (public facade, one per grid)"]
    SIM --> KERNEL["AtmosKernel (chunk lifecycle, tick context)"]
    DANGER["Numos.API.Dangerous (opt-in raw views)"] --> CHUNKS
    PIPE --> EULER["EulerFlowSolver (default transport)"]
    PIPE --> REFRESH["DerivedStateRefresh (legacy)"]
    PIPE --> ADV["AdvectionSolver (legacy)"]
    PIPE --> VAC["VacuumCleanup"]
    PIPE --> EXPL["ExplicitAtmosTransportSolver (gas and thermal)"]
    PIPE --> BOUNDARY["BoundaryFlowSolver (legacy)"]
    PIPE --> THERMO["ThermodynamicsSolver (diffusion + phase change)"]
    PIPE --> THERMAL["ThermalBoundarySolver"]
    PIPE --> REACT["ReactionSolver"]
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
| `Numos.API.Dangerous` | Measured performance-critical solver code | No compatibility guarantee (for now) | Handle-addressed live spans and unchecked state views |

Validated mutations keep pressure and heat-capacity caches, active-voxel indices, sleep state, and observable
revisions coherent. Use the dangerous package only when a solver must traverse or mutate backing storage directly.
Such a solver must also maintain those coupled invariants itself.

Every custom solver is registered through `simulation.World.Solvers` and receives an `AtmosWorldSolverContext`. Its
`AtmosSolverChunk` views from `context.Chunks(simulation)` are part of the supported API. They read live gas,
temperature, momentum, classification, and the pressure and heat capacity caches. Writes go through `chunk.Edit()`, and
Numos repairs each edited chunk after the stage (§12.3). Most solvers need nothing more.

Reference the dangerous package separately and import `Numos.API.Dangerous`. Access begins with
`simulation.Dangerous()` or `chunk.Dangerous()`. A measured hot path can call `simulation.Dangerous().GetChunk(handle)`
from a callback. That call returns stack-scoped live chunk and gas-channel spans. Writes through them get no repair
(examples in §12.4).

The dangerous views are `ref struct` values. They never expose the internal `AtmosChunk` or `GasChannel` CLR types.
Use them inside a solver callback, because there the simulation already prevents concurrent tick and chunk-lifecycle
operations.

---

## 3. Atmospheric state

### 3.1 Chunks and voxel indexing

A chunk is a 3D grid of voxels, parameterized by `Width`, `Height`, and `Depth`. The default is 16×16×16, or 4,096
voxels; `AtmosChunkConstants.MaximumVoxelCount` caps a chunk at 65,535 so voxel indices fit in a `ushort`.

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

| Array               | Type           | Description                                                                                               |
|---------------------|----------------|-----------------------------------------------------------------------------------------------------------|
| `VoxelRoomMap`      | `int[]`        | Classifies each voxel (see §3.3)                                                                          |
| `TotalPressure`     | `float[]`      | Cached pressure per voxel in pascals (Pa), rewritten by the transport stage and refreshed as state changes |
| `Temperature`       | `float[]`      | Temperature in kelvins (K) per voxel                                                                      |
| `TotalHeatCapacity` | `float[]`      | Cached total heat capacity per voxel, in J/K                                                              |
| `MomentumX/Y/Z`     | `float[]`      | Total momentum of the voxel's gas per axis, in kg·m/s. Zero wherever the voxel holds no gas               |
| `IsVacuum`          | `bool[]`       | Marks gasless voxels; vacuum voxels are skipped by thermal conduction                                     |
| `ActiveAirIndices`  | `ushort[]`     | Dense list of non-solid, non-void voxel indices in an awake chunk                                         |
| `ActiveGases`       | `GasChannel[]` | Sparse array of gas-specific mole data (see §3.2)                                                         |

Chunks are keyed by an `Int3 GridPosition` in a `ConcurrentDictionary<Int3, AtmosChunk>` owned by the simulation's
kernel.

**Momentum.** `MomentumX/Y/Z` hold the total momentum of everything in the voxel, not a velocity, so the velocity a
solver derives is `p / m` with `m` the voxel's gas mass from moles and molar masses. The arrays are authoritative
state: they are checkpointed, hashed, and settable through `AtmosSimulation.SetVoxelMomentum` (recorded as an external
operation). Their one invariant is that an empty voxel has zero momentum. Every path that empties a voxel (vacuum
cleanup, a solid or void classification, a mixture write that removes the last mole) zeroes them, and a momentum write
to a voxel with no gas is ignored. Adding gas leaves the stored momentum alone, which simply lowers the implied
velocity. Partial gas removal, gas reactions, and phase change do not scale momentum either. The derived velocity
`p / m` therefore rises when they remove mass, and the Euler stage clamps it with `MaxVelocity`. `euler-flow` reads
and writes the arrays every tick (§5). The legacy transport stages leave them alone, so under that model they only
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
phase-change temperature.

**Active air list.** Physics loops iterate the dense `ActiveAirIndices` list rather than every voxel. Waking a chunk
rebuilds the list by scanning all `VoxelCount` entries and keeping every non-solid, non-void voxel. The rebuild is
O(`VoxelCount`), or 4,096 entries for a default chunk. All later work is proportional to the active list.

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

### 3.4 Gas properties registry

Each gas species is defined by a `GasProperties` struct:

| Field                               | Type     | Purpose                                                                                                                                                                                                                                             |
|-------------------------------------|----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `Name`                              | `string` | Display name, and the key application code uses to address the gas                                                                                                                                                                                  |
| `MolarHeatCapacityAtConstantVolume` | `float`  | Molar `C_v` in J/(mol·K). Controls sensible internal energy during injection, gas flow, thermal diffusion, and condensation. Missing registry entries and non-finite or nonpositive values fall back to `DefaultMolarHeatCapacityAtConstantVolume`. |
| `BoilingPoint`                      | `float`  | Normal boiling temperature (K) at `SaturationReferencePressure`                                                                                                                                                                                     |
| `CondensationEnabled`               | `bool`   | Enables this species in the condensation model                                                                                                                                                                                                      |
| `MolarEnthalpyOfVaporization`       | `float`  | Vaporization enthalpy in J/mol, used by Clausius–Clapeyron and converted to an approximate constant-volume internal-energy change for condensation                                                                                                  |
| `LiquidId`                          | `int`    | Reserved integration ID. The built-in solver does not create liquid state or emit a condensation event.                                                                                                                                             |
| `DiffusionCoefficient`              | `float`  | Effective species diffusivity `D_g` in m²/s (§5.8). Negative values clamp to zero. Non-finite values disable diffusion for the species.                                                                                                             |
| `MolarMass`                         | `float`  | Molar mass in kg/mol, used to convert moles to mass for density, momentum, and sound speed. Zero, negative, and non-finite values mean unknown and normalize to zero. Such a gas weighs `ReferenceMolarMass`.                                        |

The registry is a `GasRegistry` list indexed by gas ID; zero is a valid gas ID.

### 3.5 Configuration and the per-tick snapshot

Tunable parameters live on an editable `AtmosConfig`. Construction and `SetAtmosConfig(...)` capture an immutable
`AtmosConfigSnapshot`. Later edits to the builder do not change the simulation until they are applied again. This
explicit apply boundary lets recording (§13) assign each configuration change a deterministic operation sequence.

`AtmosConfigDefaults` exposes the default literals, and `AtmosPhysicalConstants` holds the immutable SI and reference
values. Fixed-step scheduling values and numerical cutoffs live in the internal `AtmosSolverConstants`. They are not
runtime configuration. `AtmosChunkConstants` holds the default chunk dimensions and initial capacities.
`VoxelClassification` defines the reserved room IDs once. Solver-owned settings, such as gas reactions, go in
`AtmosConfig.SolverConfigurations` rather than new top-level fields.

| Parameter                                  | Default | Description                                                                                                                                                                                                                                              |
|--------------------------------------------|---------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `GlobalTemperature`                        | 293.15  | Reference temperature (K) in the species-diffusion environment factor (§5.8). Non-finite or nonpositive values normalize to 293.15 K.                                                                                                                    |
| `DefaultTemperatureFallback`               | 293.15  | Effective temperature (K) used for pressure and sensible energy when a gas-bearing voxel stores a non-finite or nonpositive temperature. Invalid values normalize to 293.15 K.                                                                           |
| `DefaultMolarHeatCapacityAtConstantVolume` | `5R/2`  | Ideal-diatomic molar `C_v` in J/(mol·K), used for missing registry entries and non-finite or nonpositive gas heat capacities. A non-finite or nonpositive fallback value is normalized to the same value.                                                |
| `VoxelVolume`                              | 1       | Physical volume represented by each voxel (m³). Its cube root is the voxel edge length `Δx` used by diffusion and by the Euler stage's face area and substep length. Invalid values normalize to 1 m³.                                                                                                              |
| `SaturationReferencePressure`              | 101325  | Pressure (Pa) at which each gas's `BoilingPoint` applies, and the reference pressure in the diffusion environment factor. Invalid values normalize to one standard atmosphere.                                                                           |
| `DefaultDiffusionCoefficient`              | 0.02    | Diffusivity in m²/s for gas IDs without a registry entry. Negative values clamp to zero; non-finite values disable fallback diffusion.                                                                                                                   |
| `SpaceTemperature`                         | 2.7     | Temperature of space (K). Not read by the built-in solvers.                                                                                                                                                                                              |
| `BulkFlowCoefficient`                      | 0.125   | Legacy model only: fraction `k` of a pressure difference requested as bulk flow per gas stage step (§6.1). Finite values are clamped to [0, 1] and the solver further caps them at 0.5. Non-finite values disable bulk flow.                                                          |
| `VacuumThreshold`                          | 1.0     | Below this pressure (Pa), voxel contents are zeroed out when every neighboring air voxel is also below the threshold. Invalid or negative values normalize to zero.                                                                                      |
| `SleepDelay`                               | 5 s     | Simulated time below `SleepEpsilon` before a chunk goes to sleep. The solvers convert it to ticks with the tick rate, so the delay in seconds does not change with the rate. Invalid or negative values normalize to zero.                                                                                                |
| `SleepEpsilon`                             | 3.5     | Maximum relative pressure difference considered "at rest" (% of the higher neighboring pressure). Invalid or negative values normalize to zero.                                                                                                          |
| `ThermalConductance`                       | 0.05    | Effective per-face conductance in J/K per tenth of a second, the default thermal interval. A run at another interval scales it by its elapsed time (§7.2). Multiplying it by a temperature difference produces a candidate energy transfer, which is bounded for explicit-solver stability. Invalid or nonpositive values disable thermal diffusion. |
| `CondensationRateFactor`                   | 0.5     | Fraction of the heat-coupled equilibrium condensation amount applied per tenth of a second, the default thermal interval. A run at another interval compounds it over its elapsed time (§8.1). Finite values are clamped to [0, 1]. Non-finite values disable condensation. |
| `MaxPressureTransferFractionPerNeighbor`   | 0.16    | Per gas stage step. Clamped to [0, 1] and checkpointed, but not read by the built-in solvers. The legacy conductance limiter (§6.2) bounds outflow instead.                                                                                                                         |
| `AccumulatorWakeThreshold`                 | 15      | Pressure activity (Pa) intended to wake a sleeping chunk. Captured and checkpointed, but not read by the built-in solvers yet.                                                                                                                           |
| `AccumulatorMaxAliveTicks`                 | 20      | Lifetime in ticks of an accumulated activity value. Captured and checkpointed, but not read by the built-in solvers yet.                                                                                                                                 |
| `ReferenceMolarMass`                       | 0.02897 | Molar mass (kg/mol) assumed for gases whose `MolarMass` is unset. Defaults to dry air. Non-finite or nonpositive values normalize to it.                                                                                                                 |
| `RandomSeed`                               | 0       | Seed of `AtmosWorldSolverContext.Random`, an unsigned 64-bit integer. Every value is valid. The built-in solvers draw no random numbers, so only custom stages see it.                                                                                   |

**Euler transport settings.** The `euler-flow` stage keeps its settings in an `EulerFlowConfig` entry (key
`euler-flow`) of `SolverConfigurations` and runs with `EulerFlowConfig.Default` when there is none. The per-tick
snapshot resolves the entry once per capture. Each setting is normalized at capture. The settings are `[NumosSerialize]`
members, so the entry is checkpointed, hashed, and saved in `.numos` archives. Section 5
explains the physics behind them.

| Setting                   | Default   | What it does                                                                                                                                                                                                                                                                                  |
|---------------------------|-----------|-----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `CourantNumber`           | 0.5       | Largest fraction of a voxel a signal may cross per substep (§5.5). 0.5 is the positivity bound of the split first-order scheme: below it a substep cannot drain more gas than a voxel holds. Up to 0.8 is linearly stable with fewer substeps but can go negative next to vacuum. Clamped to (0, 1]. Invalid values normalize to 0.5. |
| `MaxSubstepsPerSecond`    | 1280      | Cap on substeps per second of gas time. Each call may run `ceil(cap · Interval / TickRate)`: 64 at 20 Hz, 22 at the default 16-tick interval at 960 Hz. 0 removes it. When it engages the call advances less gas time than its span (time dilation, §5.5) and `LastFlowDiagnostics` says so. Negative values normalize to 0. |
| `SettlePeriod`            | 0.05 s    | How often the velocity floor, species diffusion, and sleep scoring run, as `max(1, round(SettlePeriod · TickRate))` ticks. At 20 Hz every call settles. NaN and negative values normalize to 0. |
| `VelocityFloor`           | 0.005 m/s | Speed below which a voxel's momentum is zeroed at the end of the tick, its kinetic energy becoming heat (§5.7). Without it a settled room sloshes at microscopic speeds forever and never sleeps. 0 disables it. A chunk slowed by a factor s uses this value divided by s (§5.11).                                                                                            |
| `SleepSpeed`              | 0.5 m/s   | Speed below which motion no longer holds a chunk awake (§9). A chunk that falls asleep has its momentum stopped and turned into heat. Motion wakes a sleeping neighbour only above `max(VelocityFloor, SleepSpeed)`. 0 keeps any motion above the floor awake. Invalid values normalize to 0. |
| `MaxVelocity`             | 5000 m/s  | Clamp on voxel speed, with a diagnostic counter. Expansion into vacuum tops out near 1700 m/s for room air, so the clamp only fires when a state has already gone wrong. Invalid values normalize to 5000 m/s.                                                                                              |
| `WakePressureDelta`       | 50 Pa     | Pressure difference across a chunk face that activates the inactive side (§5.6). 50 Pa sits above the acoustic pressure of slow residual ringing (0.12 m/s or less), so that ringing does not keep re-waking neighbours that just fell asleep. A sleeping chunk keeps smaller differences frozen in until something wakes it (§9). 0 wakes on any difference.                                                                                       |
| `AllMachCorrection`       | off       | Scales the pressure-dissipation term of the face flux by the local Mach number. Godunov fluxes dissipate at the sound speed, which smears slow flow. The fix keeps it sharp but removes the acoustic damping sleep relies on and admits checkerboards, so it is off until a scene needs it.                 |
| `Reconstruction`          | `FirstOrder` | How face states are built.                                                                                                                                                                                         |
| `MomentumDamping`         | 0 /s      | Exponential decay applied to every voxel's momentum on each call of the stage, `max(0, 1 − α·Δt_call)`. A stand-in for wall friction and furniture drag so a hallway does not ring at its acoustic modes indefinitely. 0 applies none.                                                                                       |
| `DefaultLinkAreaFraction` | 1         | Open fraction of a voxel face assumed for a portal or dock that declares no area (§11.1), under either transport model. Clamped to [0, 1]. 0 closes such links to gas transport.                                                                                                                                                       |
| `MaxSoundSpeedReduction`  | 1         | Largest factor α by which a calm group of chunks slows its sound speed to take α times fewer substeps (§5.11). 1 runs the unscaled solver. Values below 1 and non-finite values normalize to 1. Above 16 clamps to 16. |
| `FullSpeedPressureJump`   | 500 Pa    | Pressure difference across an open face above which a group runs at full speed. A slowed group returns above this value. A full-speed group slows only below half of it. Non-finite and negative values normalize to 500 Pa. |
| `FullSpeedVelocity`       | 2 m/s     | Gas speed above which a group runs at full speed, with the same half-value hysteresis. Non-finite and negative values normalize to 2 m/s. |

- `CourantNumber` (0.5), the positivity bound of the split first-order scheme.
- `MaxSubstepsPerSecond` (1280). Zero removes the cap. When the cap engages, the call advances less than a full step of
  gas time.
- `SettlePeriod` (0.05 s). The velocity floor, diffusion, and sleep scoring run once per period.
- `VelocityFloor` (0.005 m/s). Momentum below it is zeroed at tick end.
- `SleepSpeed` (0.5 m/s). Motion slower than it no longer holds a chunk awake.
- `MaxVelocity` (5000 m/s), a clamp with a diagnostic counter.
- `WakePressureDelta` (50 Pa), the boundary activation threshold.
- `AllMachCorrection` (off).
- `Reconstruction` (`FirstOrder`).
- `MomentumDamping` (0/s).
- `DefaultLinkAreaFraction` (1), the open fraction assumed for links without an area.

The per-tick snapshot resolves the entry once per capture, so the stage never searches the list on the tick path.

At the start of each tick the solver captures normalized inputs from the current `AtmosConfigSnapshot`. Built-in stages
use those values for the whole tick. Custom callbacks receive the live `AtmosSimulation`. A config applied from a
callback updates `simulation.Config` immediately, but built-in stages see it only on the next tick. Solver-originated
applications are deterministic internal work, so the recorder does not log them as external operations.

### 3.6 Container and voxel gas mixtures

`IGasMixture` gives portable containers and individual voxels one interaction model without breaking the solver's
structure-of-arrays layout:

- `AtmosWorld.CreateGasMixture(volume, temperature)` returns a `GasMixture`, a handle to a cell in the world's mixture
  pool. Its `Volume` can change. It suits canisters, tanks, pipes, pumps, and temporary parcels. The caller disposes
  the handle. The same applies to the mixtures that `Remove`, `RemoveRatio`, `RemoveVolume`, and `Clone` return. These
  four calls allocate a pooled mixture even on a voxel mixture. A solver callback cannot allocate, so they throw during
  a tick. Use `TransferTo` or `TransferRatioTo` from a solver.
- `AtmosSimulation.GetVoxelGasMixture(...)` returns an `IGasMixture` capability over one live voxel. It exposes no
  spans, gas-channel arrays, or references into pooled solver memory.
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

Mixtures do not expose velocity. Read it with `AtmosSimulation.GetVoxelVelocity`. That call divides the voxel's stored
momentum by its current gas mass (the sum of moles times molar mass) at the moment of the call.

The `Temperature` setter stores its raw value, also for tooling parity. Pressure and sensible-energy calculations
interpret non-finite and nonpositive stored temperatures through `DefaultTemperatureFallback`. Creation and
incoming-gas operations still require finite, nonnegative temperatures.

This example assumes `"Oxygen"` has been registered:

```csharp
using var canister = simulation.World.CreateGasMixture(volume: 0.07f, temperature: 293.15f);
canister.AddGas("Oxygen", moles: 2f, temperature: 293.15f);

IGasMixture voxel = simulation.GetVoxelGasMixture(chunk, x: 4, y: 3, z: 0);
float moved = canister.TransferTo(voxel, moles: 0.5f);
using GasMixture sample = voxel.RemoveRatio(0.1f);
```

The API follows the useful container semantics of
[SS14's `GasMixture`](https://github.com/space-wizards/space-station-14/blob/master/Content.Shared/Atmos/GasMixture.cs)
while replacing its globally sized per-mixture gas array with sparse container storage and locked SoA voxel access.

---

## 4. One tick, start to finish

### 4.1 Fixed timestep accumulator

The simulation runs on a fixed timestep, decoupled from the rendering frame rate. `AtmosWorld.TickRate` sets the tick
length as `1 / TickRate` seconds. The rate defaults to `AtmosWorld.DefaultTickRate` (960 Hz) and must be a multiple of 20
from 20 to 100000. At 960 Hz one tick lasts about 1.04 ms, and a frame at 30 TPS holds 32 ticks.
`AtmosSolverConstants.MaximumUpdateBacklog` is 0.25 s.

`AtmosWorld.Update(elapsedSeconds)` adds the elapsed time to an accumulator. It clamps the accumulator to the backlog
limit, so a frame-rate drop cannot snowball into a "spiral of death." It then runs one world tick per whole tick length
the accumulator holds. The clamp allows 240 ticks at 960 Hz and five at 20 Hz. `Tick()` runs exactly one.

When no stage is due on a tick, the world takes an idle fast path. It advances time, sleep timers, and the tick counter
and skips the solver work. Most ticks of a thermal-only or gas-only schedule are idle.

`SimulatedTime` is the atmospheric time the world has run, in seconds. It equals the tick count divided by the tick rate.

### 4.2 The default stage order and schedule

A world tick snapshots the enabled stages, then runs each stage that is due once, with every simulation at the same tick
boundary. The default pipeline (`AtmosTransportModel.Euler`) has seven stages. A host can disable, reorder, or replace each one:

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
stage. `AtmosSimulation.LastFlowDiagnostics` reports what its latest run cost (§5.7).

`AtmosTransportModel` names the two stage sets. The model is not stored on its own: it is implied by which built-in
stages the pipeline holds. The world records that list and a restore adopts it, so a restored world runs the model it
was captured with. `new AtmosWorld(config, AtmosTransportModel.Legacy)` or
`world.Solvers.ResetToDefaults(AtmosTransportModel.Legacy)` (or `SetLayout`, which also works while recording) installs the pressure-relaxation pipeline that preceded
`euler-flow`. It has eight stages: `derived-refresh` and `advection` in place of `euler-flow`, `boundary-flow` added after
`explicit-gas-transport`, and the last four unchanged. `vacuum-cleanup` follows `advection`.

| Legacy stage                 | Work performed                                                                                                             |
|------------------------------|----------------------------------------------------------------------------------------------------------------------------|
| `derived-refresh`            | Recomputes the pressure and heat capacity caches that `advection` reads (§6.3)                                             |
| `advection`                  | Intra-chunk bulk flow and species diffusion (§6.1–§6.4)                                                                    |
| `boundary-flow`              | Cartesian gas transport across ordinary chunk boundaries (§6.5)                                                            |

Gas reactions are documented at the configuration level on `GasReactionConfig`. The rest of this document covers the
other stages.

One internal table holds each built-in stage's name, default rate, and place in each default layout. The pipeline, the
schedule, and the standalone kernel tick read it, so they cannot disagree. Tools read the same table through
`AtmosWorldSolverPipeline.BuiltInStageNames` (every built-in stage, in canonical order) and
`AtmosWorldSolverPipeline.GetDefaultLayout(model)` (one model's stages, in execution order).

That order is what the default pipeline ships with, not a numerical requirement. Because `explicit-gas-transport` and
`explicit-thermal-transport` are ordinary stages rather than a side effect of the transport and thermodynamics
stages, a host can disable Numos' own portal/dock physics without touching Cartesian flow, and register a
replacement in its place. See [Extending portal and dock transport](#extending-portal-and-dock-transport).

A host can enable, disable, remove, or restore stages with `ResetToDefaults`. It adds a custom stage before or after
any registered stage. The usual form is a class that declares its name, placement, and rate:

```csharp
[AtmosSolver("game/reactions", After = AtmosBuiltInSolvers.EulerFlow, RunsPerSecond = 20)]
public sealed partial class GameReactionSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        AtmosSimulation simulation = context.Simulations[0];
        foreach (AtmosChunkHandle chunk in simulation.GetChunkHandles())
        {
            AtmosChunkSnapshot snapshot = simulation.GetChunkSnapshot(chunk);
            // Inspect the detached snapshot and apply results through validated simulation methods.
        }
    }
}

simulation.World.Solvers.Add<GameReactionSolver>();
simulation.World.Solvers.SetEnabled(AtmosBuiltInSolvers.Thermodynamics, false);
```

`Register` is the manual form. It takes a delegate or a host-owned instance with the same placement options:

```csharp
simulation.World.Solvers.Register("game/decay", context => Decay(context), after: AtmosBuiltInSolvers.EulerFlow);
```

§12 covers the rest of the extension surface.

Both layouts run `vacuum-cleanup` as its own stage. It is not part of `advection` or `euler-flow`, so a host can move,
disable, or replace it. Every built-in stage leaves the pressure and heat capacity caches current to within a few ULP.
That is why the Euler layout has no refresh stage. A custom stage that writes gas or temperature and runs before
`advection` or `vacuum-cleanup` refreshes the caches itself (§12.4).

Some built-in stages hand boundary work to each other through internal tick-tagged batches: `thermodynamics`
publishes for `thermal-boundary`, and under the legacy model `advection` publishes for `boundary-flow`. That
producer/consumer link is an implementation detail, not a public stage boundary. The two stages of each pair must
still share an interval. `euler-flow` has no consumer.

#### Schedule and delta time

Every stage has an integer interval, the number of ticks between its runs. The world tracks each stage's next due tick
and last run tick. A stage runs on the first tick at or after its due tick. Its `DeltaTime` is the gap since
its last run divided by the tick rate, so the stage always integrates the time that actually passed.

The built-in intervals follow from runs per second, so they scale with the rate. The interval is
`max(1, TickRate / runsPerSecond)`, rounded down:

| Stage                                                              | Runs per second | Ticks at 960 Hz |
|--------------------------------------------------------------------|-----------------|-----------------|
| `euler-flow`                                                       | 60              | 16              |
| `derived-refresh`, `advection`, `vacuum-cleanup`, `explicit-gas-transport`, `boundary-flow`, `gas-reactions` | 20 | 48 |
| `thermodynamics`, `explicit-thermal-transport`, `thermal-boundary` | 10              | 96              |

The gas and thermal intervals are exact at every legal tick rate, because the rate is a multiple of 20. The
`euler-flow` interval rounds down when 60 does not divide the rate (1 tick at 20 Hz and at 100 Hz). Its CFL substeps
follow fast gas inside each run. A run on every tick picks up a new disturbance up to 16 ms sooner, but each run pays
a fixed cost to gather and write back its chunks. At 960 Hz a run on every tick costs up to twice as much for the same
gas time. `SetInterval(AtmosBuiltInSolvers.EulerFlow, 1)` restores it for a host that wants the shorter reaction time.

A custom stage takes its interval from the `RunsPerSecond` or `Interval` of its `[AtmosSolver]` declaration. A stage
registered with `Register` defaults to interval 1. `SetInterval` changes one stage. The schedule is checkpointed, so a
restored world runs the same stages on the same ticks.

A producer and its consumer must share an interval, because the consumer drains what the producer published in the
same tick. The pairs are `derived-refresh` with `advection`, `advection` with `boundary-flow`, and `thermodynamics` with `thermal-boundary`. The world does
not check this.

`IgniteVoxel` adds a source that lasts until the next `gas-reactions` pass, so a source added between passes can wait up
to 50 ms before it acts.

At 20 Hz the gas periods are one tick and the thermal period is two. The legacy stages then run as they did before
the tick rate became configurable, and they give the same state at any rate once the same simulated time has elapsed.

### 4.3 How explicit transport fits into a tick

A world tick captures every simulation's pipeline before running any callback. It then advances every simulation
through its gas-transport barrier (`euler-flow`, or `advection` under the legacy model), applies explicit gas
transport once across the compiled world edge set, advances every simulation through thermodynamics, and applies
explicit thermal transport on the thermal cadence. A stage that is not due on the tick is skipped.

Explicit gas transport therefore sees the state `euler-flow` left behind: after its last substep and its diffusion
pass. The default layout runs `vacuum-cleanup` between the two. A link is applied once per run of its stage (every 50 ms by default) from that state, outside the substep loop, which is why it
keeps the bounded duct law instead of a face flux (§11.1). The gas a link moves sits in its destination until the
next run of `euler-flow` picks it up. At 960 Hz that is at most 16 ticks (about 17 ms) by default.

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
first-order finite-volume scheme: one HLLC Riemann problem per voxel face, and as many substeps inside each call
as the fastest wave demands. The class remarks on `EulerFlowSolver`, `EulerSweep`, `HllcFlux`, and `EulerMixture` under
`src/Numos.CoreSim/Solvers/Euler` carry the same arguments next to the code.

### 5.1 Why the legacy model can't carry a wave

The legacy model (§6) moves a fixed fraction of a pressure difference per stage step (50 ms by default). That is a relaxation: the pressure
field decays toward uniform and nothing remembers which way the gas was going. Without inertia it cannot produce
three things a station wants:

- A pressure wave that travels. A breach makes a front that crosses a room at the speed of sound, around 340 m/s;
  relaxation smears it out at a few voxels per step.
- A reflection. Gas hitting a wall piles up and the pressure spike bounces back. A relaxation never overshoots, so
  nothing rebounds.
- A corridor that fills quickly. At `k = 0.125` an isolated pair loses 25% of its difference per step, so a long
  hallway equalises over many steps rather than the fraction of a second sound takes.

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
p = N R T / V                 pressure, Pa
γ = (C + N R) / C             adiabatic index of the mixture
c = sqrt(γ N R T / m)         sound speed, m/s
```

The closure is the ideal gas with constant per-species `Cv`: internal energy is `C·T`, and `Cp − Cv = R` per mole
makes `γ = Cp/Cv = (C + NR)/C` for the whole mixture, so air (`Cv = 5R/2`) gives 1.4 and 343 m/s at 293 K. The sound
speed is formed as `γ·NRT/m` rather than `γ·p/ρ` because `1/m` is already computed for the velocities and the volume
drops out.

`E` is a `double`. A cubic metre of room air holds about 250 kJ of thermal energy and about 60 J of kinetic energy at
10 m/s, so a `float` subtraction `E − K` would throw away the low bits of the thermal part every substep. Species,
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
`w = (a + b)/(b − a)`. Equal pressures then give `p* == p` bitwise and `S* = ±0`, so a uniform gas at rest feels
identical pressure on both faces of each cell and never develops a round-off wind. The form is also odd under
reflection (swap the cells, negate the velocities), so a mirrored tube produces the mirrored bits. The shortcut
`p* = p_L + a·(S* − u_L)` is only exact on one side and breaks that.

**Walls.** A face into a solid voxel, the edge of the grid, or a chunk that is not active this sweep (§5.6) is a
reflective wall: the Riemann problem against the cell's own mirror image. Its contact speed is exactly zero, so no
mass, energy, or tangential momentum crosses, and the only flux is the wall pressure:

```
p_wall = max(0, p + ρ·u_n·(u_n − S_L)),    S_L = −(|u_n| + c)
```

where `u_n` is the velocity toward the wall. At rest it is `p`, the same value an interior face of a uniform gas
carries. Gas running into the wall sees `p + ρ·u_n·(2u_n + c)`, the linearised reflected-shock pressure. Gas pulling
away sees `p − ρ·c·|u_n|`, clamped at zero.

**Void and trace cells.** A `RoomVoid` neighbour, and any cell with no mass or fewer than `MinimumTrackedMoles`
moles, is presented to the flux as the vacuum state (all zeros). The Riemann problem against vacuum is the expansion
fan: `a = −ρc`, `b = 0`, `S* = c/γ`, `p* = 0`, and a mass flux of `ρc/(γ + 1)`. For 1 atm air that is about
172 kg/(m²·s) against the 1.2 kg a 1 m³ voxel holds, so a voxel open to space drains in roughly 8 ms, a handful of
substeps rather than the seconds the legacy 25%-per-step law takes.

Whatever crosses into a void voxel is destroyed. A trace cell keeps the moles it has and can only receive. Vacuum never
emits flux, and a face with vacuum on both sides returns zero before any division.

**Species.** Species are not solved per face. The face records which side is upwind (the side the mass flux is drawn
from) and the weight `w = A·G_mass / m_upwind`. The cell update then moves `w · n_k,upwind` of each gas. Every
species travels in the proportion it has in the upwind cell, `Σ_k M_k·G_k = A·G_mass` holds to rounding, and mass
fractions obey a maximum principle, so no gas appears where there was none. This is the Larrouturou form of species
transport.

### 5.4 Dimensional splitting and sweep order

Three-dimensional flow is handled by dimensional splitting: a substep is an X sweep, a Y sweep, and a Z sweep, each a
complete one-dimensional update of every cell along that axis, reading one buffer and writing the other. Every face is
then a one-dimensional Riemann problem, and every update is local to a pencil of cells, which is what makes the
parallel schedule in §10.2 deterministic.

Splitting is not symmetric: the axis swept last has slightly more say in the result, and always sweeping `X, Y, Z`
would give a blast a visible preferred direction. The sweep order therefore cycles through all six permutations,
`XYZ, ZYX, YZX, XZY, ZXY, YXZ`, indexed by the sweep phase, a counter in [0, 6) that advances once per substep. It carries across ticks, so
ticks of one substep still walk all six orders. Over any six consecutive substeps each axis takes each position twice,
so the bias averages out. The phase is checkpointed, so a restored world sweeps in the same order the original run did.

An axis one voxel long with no neighbour chunk on either side is skipped, which saves a depth-one map a third of its
sweeps. The two wall fluxes cancel for gas at rest, so the skip is exact. It is not exact for gas moving along that
axis, which a real sweep would decelerate against the wall. Such momentum can only come from `SetVoxelMomentum` or a
checkpoint, and the velocity floor or damping removes it at the end of the tick.

Within a sweep, work is cut into pencils. A pencil is a set of parallel lines that march along the sweep axis. X and Y
sweeps take one z-slab, and a Z sweep takes one y-sheet. A pencil first solves each of its faces once. It then updates
the species one gas at a time over all of its cells and sums the mixture as it goes. Last, it updates momentum and
energy per cell. Walking gas by gas keeps one row per gas in hand for the whole pencil instead of looking it up per
cell. The tangential momentum components follow the cyclic order `X → Y → Z → X`.

### 5.5 Substeps and the Courant number

An explicit scheme is only stable while no wave crosses more than a cell per step, so the stage cuts each call
into substeps sized from the fastest signal in any active chunk:

```
λ  = max over active cells of (max(|u|, |v|, |w|) + c)
Δt = min(CourantNumber · Δx / λ, remaining)
```

`λ` is recomputed from the refreshed primitives every substep, and `remaining` is accumulated in `double`. The last
substep is whatever is left, however small, so the call lands on exactly its time step. Stretching the previous substep to
absorb the remainder would run it above the Courant number, and that margin is what a face next to vacuum lives on.

Room air at 293 K (`c = 343 m/s`, `Δx = 1 m`) gives 1.46 ms substeps and about 700 per second of gas time (35 per 50 ms). Air at 1000 K needs about
65.

**Why 0.5.** For the split first-order scheme with the `max(|u| + c)` speed definition, `CourantNumber ≤ 0.5` is the
positivity bound: each updated cell is a convex combination of the cells feeding it, so a substep can never drain
more gas from a cell than it holds. Values up to 0.8 are linearly stable and save substeps, but a face next to vacuum
can then produce a negative density that the solver has to repair and count in the diagnostics.

**The cap.** `MaxSubstepsPerSecond` (1280 by default, 0 for none) stops the loop early. The limit for one call is `ceil(cap · Interval / TickRate)`: 22 for the default 16-tick call at 960 Hz, 2 for a 1 ms call, and 64 for a 50 ms call. Stability is
unaffected, since the scheme has no time history, but the call then advances less than its time step of gas time while thermodynamics, reactions,
and everything else still advance a full step, so the flow slows down relative to the rest of the world. That is time
dilation. `AtmosFlowDiagnostics.SubstepCapEngaged` and `SimulatedSeconds` report it, and §14 covers its limits.

**The settle pass.** Some steps act per period, not per call. The velocity floor, species diffusion,
momentum settling, and the sleep decision run once every `SettlePeriod` (0.05 s, 48 ticks at 960 Hz). At the default
interval of 16 ticks that is every third call. The floor needs this because a gradient of a pascal or two accelerates
a voxel by far less than the floor in one short call. Per-call flooring
would zero that momentum before it built up. The stage counts the ticks since the last pass, and the count is
checkpointed. `MaxSubstepsPerSecond` keeps the substep budget per second of gas time
the same at every rate, and the sweep phase carries across ticks (§5.4).

**Worked example.** A 10 m room with its left half 1% over pressure launches a wave that crosses the room in about
30 ms, reflects, and rings. HLLC dissipates at the acoustic scale, so the fundamental mode decays with an e-folding
time of roughly 0.1 s. After 1 s the largest speed is below 1 cm/s and the largest pressure deviation below 0.1%, and
the velocity floor and sleep metric (§9) put the chunk to sleep.

### 5.6 Chunk faces and waking neighbours

A face between two chunks is an ordinary face of the sweep. There is no boundary stage and no reserve-and-merge pass.
Both chunks solve the shared face redundantly from identical inputs. Each side takes its own cell from its read
buffer and the other cell from the neighbour's read buffer (the derived primitive state and the species rows indexed
by gas id, never the neighbour's gas channels, whose order can differ), and calls the HLLC flux with the lower global
coordinate on the left. Two evaluations of the same pure function on the same bits give the same bits, so each chunk
applies its own `F_right − F_left` and the result is exactly what the same tube would produce inside one chunk
(`TwoChunkSod_IsBitwiseTheSingleChunkTube` pins it, diagnostics included). Every chunk advances by the same global
`Δt`, so both sides of a face always see each other at the same gas time.

**Species rows.** Each active chunk's workspace carries a row per gas it holds, plus a row for every gas an active
neighbour across a face of the sweep's axis holds. The neighbour rows are merged on the tick thread between sweeps, so
a gas always has a zero-filled row on the side it is about to cross into and no worker creates one. A zero row adds
nothing to a mixture sum (`x + 0·M` is `x` bitwise), so a cell's totals don't depend on how many absent gases its
chunk lists.

The write-back creates a channel for a row as soon as any voxel holds a positive amount of it, however far below
`MinimumTrackedMoles`. The sweep has already debited the upwind cell, which may be in the other chunk, so dropping a
sub-threshold row would destroy that gas (`TraceGas_CrossingAChunkFaceIsConserved`).

**Activation.** A chunk that is asleep, awake with no gas, or skipped as static (below) has no workspace and is not
swept. An open face from an active chunk into such a chunk is a wall for that sweep. That is exact while the neighbour is at rest at the same
pressure (the wall flux is then `p`, the interior flux of a resting gas, and the mass flux is zero either way) and
wrong as soon as the two sides differ. So when a sweep meets such a face, it requests the neighbour's activation if
the pressures differ by more than `WakePressureDelta` (50 Pa) or the active side moves normal to the face faster than
the wake speed, `max(VelocityFloor, SleepSpeed)`. Slower motion reflects off the wall and carries no gas into the
neighbour. The wake speed is at least `SleepSpeed` so that a ringing neighbour does not wake a chunk that just fell
asleep (§9).

Requests are applied on the tick thread after the barrier that ends the sweep. The chunk is woken if asleep, its live
fields are gathered (exact, since nothing has written them this tick), and it is inserted into the active list in
canonical order. The sweep includes it from the next sweep on at the current substep's `Δt`. The next substep's `Δt` accounts
for its sound speed.

A pre-pass right after the initial gather runs the same test over every boundary face from the live `TotalPressure`
of both sides, repeating for each newly activated chunk until the set is closed. A pressure staircase across several
sleeping chunks therefore wakes all of them before any gas moves. Only a front that arrives mid-tick pays the
one-sweep wall latency. Activation is derived from the chunk fields and the configuration and is never recorded.

**Static chunks.** A resting room would otherwise pay the full substep cost every tick until its sleep timer runs
out. The stage skips an awake chunk when sweeping it could not change one bit of it. The skip changes no bit of any
chunk and no diagnostic, so it needs no configuration field.

A chunk is static when all of these hold, tested on the live fields at tick start:

1. Every air voxel has exactly zero momentum.
2. Every air voxel has bit-identical `TotalPressure`, `Temperature`, and moles of every gas.
3. No voxel is a trace cell, and no open face leads into void.
4. Across every open face into a registered neighbour chunk, asleep or awake, the neighbour cell has the same bits.
   A gas the neighbour has no channel for counts as zero moles.

No pressure threshold takes part. The HLLC flux of two equal resting states is the interior flux of a resting gas,
and the wall flux is the same, so the sweeps give such a chunk its own bits back. Static is not enough, because a
source nearby can still reach the chunk.

*Reach.* A first-order split sweep moves information at most one cell per substep along each axis, and the species
diffusion of a settle pass adds one more cell. A call runs at most `N` substeps (the per-call cap), so a disturbance
moves at most `N + 1` cells along each axis. Along an axis of `n` voxels it therefore stays within `R` chunks of its
source:

```
R_x = ceil((N + 2) / width)      R_y = ceil((N + 2) / height)      R_z = ceil((N + 2) / depth)
```

A chunk more than `R` chunks from the source along some axis has at least `R · n + 1 > N + 1` cells between it and
any source cell. Each axis has its own reach because one shared reach is set by the shortest axis. For a 16x16x1
chunk at 22 substeps that is 24 chunks in every direction, so one disturbed room kept a whole station swept.

The sources are the chunks that are active after the pre-pass. From each source the stage walks the six face
directions through any registered chunk, asleep or awake, and never leaves the box of `R` chunks per axis around
that source. The walk crosses a chunk face only where some voxel pair across it is open: both voxels air (a void
passes nothing on), and the face between them is not blocked. A wall of solid voxels along a chunk edge therefore
stops the walk, and a sealed room stays skipped however close the disturbance is.

The walk misses nothing. A disturbance passes from chunk to chunk only through an open face, and every cell on its
path lies inside the box. A diagonal move inside one substep (an X sweep, then a Y sweep) passes through a cell of a
face-adjacent chunk, so the face walk covers it. The stage activates the static chunks the walk finds through the
normal path, and they join the pre-pass. They are not sources themselves, because they change nothing until a source
reaches them. The rest get no workspace. With `MaxSubstepsPerSecond` set to 0 there is no bound, so the walk has no
box and activates every static chunk that open faces connect to a source.

A skipped chunk can be next to an active one only behind a sealed face. That face is a wall for the sweep whether
the neighbour is swept or not. The sweep, the pre-pass, the diffusion boundary pass, and the sleep score read a
neighbour only across an open face, so they compute the same bits either way. A skipped chunk stays awake. Its sleep
timer advances with a score of zero at the end of the stage, which is the score the sleep metric gives a static chunk:
equal pressures on every open face and no motion. Its sound speed still counts toward the shared `Δt`, computed once
from one cell with the same arithmetic as the gather. `vacuum-cleanup` still visits it, because that stage walks chunks
and not workspaces. When every chunk is skipped the stage reports default `AtmosFlowDiagnostics`.

The test is one read-only pass per chunk with an early exit, run in parallel. A grid of 128 resting chunks costs
about 0.4 ms per tick at 16 workers where it cost 33 ms. A source near the grid adds one walk over its box.

Inside the chunk, conditions 1 to 3 read only the chunk's own fields. The stage stores the chunk version (generation
and revision) at which they last passed and skips them while the version holds. The face checks (condition 4 and void
across a chunk face) and the sound speed still run on every call, because a neighbour or the configuration can change
without touching the chunk. The cache is exact only while
every write to a chunk advances its revision. Supported mutations do. Before every stage but `euler-flow` and `vacuum-cleanup` runs, the
pipeline advances the revision of each awake chunk. `euler-flow` marks each chunk it writes itself: the swept
chunks and skipped chunks whose sleep timer moved. `vacuum-cleanup` marks only the chunks it empties and the sleeping
chunks whose timer it clears, so an awake chunk it leaves alone keeps its revision and its cached static test. A raw write through
`Numos.API.Dangerous` between ticks must call `MarkChanged`. A failed test is not stored, and restores and
configuration changes clear the cache.

### 5.7 Trace cells, repairs, and the write-back

A cell with no mass or fewer than `MinimumTrackedMoles` (`0.0001 mol`) is a trace cell: its momentum is dropped, its
energy is just `C·T`, and its primitive state is the vacuum, so its neighbours see it as empty and only push gas into
it. A cell whose heat capacity or energy overflows to a non-finite value is treated the same way and counted in
`AtmosFlowDiagnostics.NonFiniteCellCount`, so one corrupt voxel cannot poison its neighbours through the flux.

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

clamped at zero: a cell whose kinetic energy exceeds its total energy after a lossy rounding is written at 0 K and
counted in `NegativeInternalEnergyCount`. Pressure goes through the same `CalculatePressureAtVoxel` the rest of the
kernel uses, so `IsVacuum` and the thermodynamics stage keep agreeing with it. The cached heat capacity and total moles
are summed in channel order, not gas-id order, so they match what a later refresh would produce bit for bit.

Two more repairs are counted: a species update that went below zero is floored (`NegativeMolesCount`), and a speed
above `MaxVelocity` (5000 m/s) is clamped (`ClampedVelocityCount`). All four counters are bug indicators rather than
physics. Expansion into hard vacuum tops out at `2c/(γ − 1)`, about 1700 m/s for room air.

### 5.8 Diffusion, vacuum cleanup, and momentum settling

The sweeps move species only with the bulk flow, so two gases at equal pressure on either side of a doorway would
never mix. After the write-back the stage runs species diffusion and a momentum post-condition, in
that order, on the chunk fields. The legacy model (§6) runs diffusion inside `advection` with the same kernel. Vacuum
cleanup is a separate stage in both models.

**Species diffusion.** Each voxel sends a fixed share of each gas to every non-solid neighbour. Both voxels of a pair
do this, so the net exchange of gas `g` between `i` and `j` is `q_g,i − q_g,j`, from the richer voxel to the poorer.
For a voxel with total pressure `P`, effective temperature `T`, and `n_g` moles of gas `g`:

```
Δx    = VoxelVolume^(1/3)                                  // voxel edge length
f_env = (T / GlobalTemperature)^(3/2) * (SaturationReferencePressure / P) / Δx²
q_g   = min(D_g * f_env * n_g * DeltaTime, n_g / 7)    // moles sent to each non-solid neighbor
```

This is Fick's law on the grid. The flow through a face is `D_g * (A / d) * c * Δt`. For a cube the face area over
the neighbour distance is `Δx`, and the concentration is `n_g / Δx³`, which leaves `n_g / Δx²`. A room therefore
mixes at the same physical rate whatever the voxel size.

`D_g` is the gas's `DiffusionCoefficient` (or `DefaultDiffusionCoefficient` for unregistered IDs), in m²/s. The
`T^(3/2)/P` scaling is the kinetic-theory dependence of gas diffusivity: faster in hot, thin gas, slower in cold,
dense gas. At the reference temperature and pressure with 1 m³ voxels `f_env = 1 m⁻²`, so the default
`D_g = 0.02 m²/s` sends `0.02 × 0.05 = 0.1%` of a voxel's gas to each neighbour per 50 ms, and the `n_g/7` cap keeps
the six outgoing transfers below the inventory. That default is about a thousand times molecular diffusivity in air
and stands in for convective mixing the grid does not resolve. Tiny deposits into an air voxel are suppressed when both the existing and the transferred amount
stay below `MinimumTrackedMoles`, and the source keeps that share. Transfers into void are lost. Energy travels at the
source temperature. Diffusion carries no momentum (a swap of species at equal pressure has no bulk velocity), so the
momentum arrays are untouched.

Inside a chunk this is the legacy `SpeciesDiffusionKernel`, run on the chunk fields rather than the Euler buffers, so a
chunk at rest diffuses bit for bit what `advection` would have.

Across chunk faces it uses the same symmetric-face idea as the sweeps. For every open face between two active chunks,
both chunks evaluate `q_g` of both cells from the live fields and apply the net to their own cell. The two nets are
exact negatives (`fl(x − y) = −fl(y − x)`), so nothing needs reconciling. Every chunk computes its face amounts before
any chunk applies them, because the cells one chunk writes are the cells its neighbour reads.

A face into a chunk that is not active exchanges nothing and does not wake it (§14). A void voxel across a chunk face
is a sink, as inside a chunk.

**Vacuum cleanup.** The `vacuum-cleanup` stage runs it, after `euler-flow` or `advection` in the default layouts. Trace amounts of gas would otherwise keep chunks awake forever as they spread out. Voxels with
`TotalPressure < VacuumThreshold` (1 Pa) have all gas zeroed, but only when every orthogonally adjacent air voxel is
also below the threshold. Solid walls, void voxels, and missing chunks do not prevent cleanup. The complete pressure
field is classified before any gas is removed, so traversal order cannot turn neighbouring trace voxels into a
cascade. A low-pressure expansion front survives while it is next to pressurised gas, and an isolated region is
removed once it and all of its neighbours fall below the threshold. An emptied voxel has its momentum zeroed with the
rest of its state.

**Momentum settling.** Diffusion changes a voxel's mass, so the stage then
re-establishes the two momentum invariants on the live fields: a vacuum or trace voxel carries no momentum, and a voxel
slower than `VelocityFloor` is brought to rest with its kinetic energy turned into heat, as in the write-back. The
sleep decision (§9) runs last, so it scores the pressures diffusion left behind. Cleanup runs later, in its own stage, so
the score does not see it. A chunk the stage just put to sleep can therefore still hold gas that cleanup removes.
`vacuum-cleanup` covers such a chunk once without waking it (§9). A voxel that cleanup empties carries no momentum,
because every path that empties a voxel zeroes it.

### 5.9 Species contacts and the mixing pressure

Species transport is upwinded by the contact speed, so a contact between two gases smears over a few cells
numerically. Where the two gases differ only in composition, or differ in `Cv` but sit at the same temperature, the
smeared cells stay at the pressure of their neighbours to round-off. Where they differ in both `Cv` and `T`, a mixed
cell does not. With `ν` the mole fraction of gas A in it:

```
p'/p − 1 = ν(1 − ν)(1/T_A − 1/T_B)(Cv_B − Cv_A) / (ν·Cv_A/T_A + (1 − ν)·Cv_B/T_B)
```

This is the exact constant-volume mixing pressure of the two parcels, the pressure change real mixing would produce.
Numos accepts it: the mixing is physical, it just happens at the numerical rate of the contact smearing rather than
the molecular one. Second-order reconstruction would narrow the band of cells it affects (§14).

### 5.10 What the tests pin

The Euler integration tests live in `tests/Numos.CoreSim.IntegrationTests/Euler`. Their numbers are the ones to check
when something changes:

- Sod shock tube (Toro test 1 mapped to a 1 kg/mol gas, 100 cells, five ticks): star-region pressure and velocity
  within 0.35% of the exact Riemann solution (asserted at 2%), star densities within 3%, L1 density error under 0.03
  per cell, moles conserved to `1e-6` relative and energy to `1e-4`.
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
- Static chunks: a 70-chunk line with a pulse at one end and a hotter sea at the other, ticked with diffusion and
  sleep on, gives the same state hash and the same diagnostics every tick whether or not static chunks are skipped, at
  every worker count (`EulerStaticChunkTests`). Grids of flat and cubic chunks, sealed rooms, and sealed rooms with a
  door give the same bits too, at 20 Hz and 960 Hz, and skip exactly the chunks outside the per-axis box or behind
  sealed faces. Gas next to void is never static. Two gases at equal pressure keep mixing across a face.
- Cost: room air needs about 35 substeps per 50 ms of gas time, and one dense awake 16³ chunk of it costs about 19 ms
  per 50 ms single-threaded. That is why skipping static chunks (§5.6), sleep (§9), and the parallel schedule (§10.2) are not optional
  with this model. `benchmarks/README.md` has the cases.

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

- A pressure-driven transient plays in slow motion. A door opening or an expanding hot spot reaches the same end state,
  but its real velocity is α times lower and it takes α times longer.
- A source-driven flow keeps its real velocity. A vent holds the flow it injects, so the pressure it needs grows with α.
  The near-field pressure of a vent therefore rises with α, and its ripples grow by α².

Scaling suits rooms that sit near rest. Do not use it where a host reads exact pressure waves or exact transient speeds.

**Groups.** One α for the whole simulation would let a single explosion force every quiet room back to full speed.
The stage instead splits the active chunks into groups. A group is a set of chunks joined by chunk faces that have at
least one open air face. Groups share no open face when the call starts, so they cannot exchange flux. Each group
picks its own α and needs no change in the kernel. Per-chunk α inside one connected volume
was tried and rejected, because the boundary between a slow and a fast region reflects about 78% of the sound at α = 8.

Groups that picked the same α then run together as a batch: one substep loop, one time step, and one parallel sweep
over all of their chunks. A call has at most two batches in practice, one at full speed and one slowed. Running every
group on its own would serialize a station of one-chunk rooms and leave the workers idle. Each batch starts its sweep
from the same phase (§5.4), which keeps its result independent of the batches that ran before it. After the last batch,
the shared phase advances by the total substep count. A chunk that wakes during a batch's loop joins that batch. Its
links to workspaces of other batches are cut for the rest of the call, so the face acts as a wall and conserves mass.
Two slowed rooms bridged by a woken chunk share a loop and cut nothing. The solver restores the links before the
write-back.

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
group would stop flow whose scaled speed is up to α times the floor, such as the slow expansion around a heated
corner. `SleepSpeed` is not scaled.

**Static chunks.** A static chunk that the stage skips keeps its real signal speed. That speed still bounds the step of
every group, as it does without scaling (§5.6). A slowed group that borders a hot static chunk therefore gains less
than α.

---

## 6. Legacy transport (`AtmosTransportModel.Legacy`)

The pressure-relaxation stages are still selectable (§4.2). `advection` moves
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

### 6.2 Keeping a voxel with many neighbors stable

The pair model is unsafe once a voxel has several neighbors. A voxel surrounded by six empty neighbors would request
`6k` of its pressure. A voxel fed by six neighbors could be pushed well past equilibrium by simultaneous inflows. This
is the classic checkerboard instability of aggressive explicit schemes. Numos rescales every edge with a shared
conductance limiter, the same idea as the thermal limiter in §7.2.

For each voxel and edge:

```
C_i  = n_i / P_i = VoxelVolume / (R * T_i)                 // capacitance, mol/Pa
g_ij = n_ij / |P_i - P_j| = k * VoxelVolume / (R * T_up)   // edge conductance, mol/Pa; T_up is the higher-pressure side
G_i  = k * C_i + sum over air neighbors (g_ij + g_ji) + sum over void neighbors g_ij
s_ij = min(1, C_i / G_i, C_j / G_j)                         // C_j / G_j is taken as 1 for a void neighbor
n'_ij = s_ij * n_ij
```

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

**Derived state.** The `derived-refresh` stage runs right before `advection`. It clears the pressure and heat capacity
caches of every awake chunk with gas, then recomputes them for the active-air voxels. It sums gas channels in channel
order, so its rounding is part of the replay state. Voxels whose moles sum to zero or less are emptied there. `advection`
reads both caches and does not recompute them. The two stages must share an interval. A host that disables
`derived-refresh` must keep the caches current itself.

The refresh also keeps each voxel's mole total, so the legacy layout sums the gas channels once per gas run. `advection`
takes the kept totals only when the refresh ran on the same tick and the chunk's revision has advanced by exactly the one
bump `advection` itself receives. Any stage between the two advances the revision again, so `advection` then sums the
moles itself. The same happens when the refresh is disabled or due on another tick. Both paths give the same bits. The
totals are scratch: a restore or config change drops them, and the next refresh rebuilds them.

**Phases.** Each phase finishes before the next begins:

1. Resolve voxel state and topology. Every tile reads the refreshed pressure and total moles, derives capacitance
   (moles per pascal, `n/P`), and fills its six fixed neighbor slots. Solid directions stay empty. Void directions are marked as
   sinks. Fixed slots preserve the order `-X, +X, -Y, +Y, -Z, +Z` even when some directions are unavailable.
2. Compute and gather conductance. A source tile writes six directed edge conductances indexed by voxel and
   direction. A second phase lets each destination tile gather its own edges and the opposite edge of each active
   neighbor in fixed direction order, which avoids concurrent additions to a shared voxel.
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
   this point, which is why the amount is fixed here rather than recomputed by each of the seven destinations that read
   it. The chunk's sleep decision uses the bulk pressure differences from phase 3, before diffusion starts.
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
The design needs no locks, no atomics, and no full-buffer clears between phases, because the gather writes every slot
it owns rather than accumulating into it. The diffusion transfer buffer is the one scratch buffer a tile writes for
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
boundary batches advection published. Batches are sorted by chunk position, and each batch keeps its chunk's
`ActiveAirIndices` order, so the result matches a fully sequential merge no matter how many workers ran.

Processing runs in three phases:

- Compute (parallel, one worker per source chunk). Every transfer is written into a worker-exclusive pending
  buffer. Nothing outside that buffer is touched, so the inputs are the post-advection state of every chunk.
- Reserve (single-threaded). This pass walks sources in canonical order and claims each source's disjoint write range
  within every target chunk's batch. It wakes a sleeping target the first time anything reserves space in its batch,
  so a target wakes only when a transfer reaches it. This ordered pass keeps the result deterministic.
- Scatter and apply (parallel). Every reserved range is disjoint, so writing events and applying them per target
  chunk cannot conflict.

For each boundary voxel, the compute phase looks at every face that leaves the chunk:

1. Look up the neighboring chunk at `GridPosition + direction`. If it isn't registered, skip the face.
2. Map the out-of-bounds coordinate into the neighbor's local space: `nX = (targetX + neighborWidth) % neighborWidth`.
3. Skip the face if the target voxel is solid (or the source is solid or void).
4. If the source pressure exceeds the target's (void counts as 0 Pa), request bulk flow
   `k * (P_source − P_target)` as in §6.1, converted to moles at the source temperature. Boundary flow does **not**
   apply the conductance limiter from §6.2.
5. For each source species, combine bulk flow with the same diffusion amount the voxel uses inside its chunk (§5.8):
   ```
   molesAdvected = n_bulk * (sourceMoles / totalMoles)
   molesDiffused = min(D_g * f_env * sourceMoles * DeltaTime, sourceMoles / 7)
   molesMoved    = min(sourceMoles, molesAdvected + molesDiffused)
   ```
   Diffusion is evaluated even when bulk flow is zero or points the other way. The neighbor's own boundary event sends
   its share back, so the net diffusive exchange is the difference, as it is inside a chunk. A deposit that would
   leave the target below `MinimumTrackedMoles` is dropped.
6. Queue the moved moles as a debit against the source and, unless the target is void, a credit against the target.
   Each species carries `molesMoved * c_effective * T_source` of sensible energy.

Apply uses the same injection operation as `AddGasToVoxel` (§3.6), with the normalized gas properties and pressure
coefficient captured for that tick. The first event for each target voxel recalculates its heat capacity from its
current moles and the tick's normalized gas registry. This includes a chunk that was asleep before the transfer.
Temperatures and pressures then follow from energy balance. A void target is an energy sink. The moles and their
carried energy leave the source without being added anywhere.

Any source that moves gas is kept awake with its sleep timer reset, because the intra-chunk sleep scan cannot see a
cross-chunk gradient.

---

## 7. Heat

### 7.1 When heat moves

Thermodynamics runs every 100 ms by default (96 ticks at 960 Hz) to save computation. Each run integrates the time
since the last one. `ThermalConductance` and `CondensationRateFactor` are defined per default interval. Each run
scales them by `r = elapsedTicks / defaultInterval`. A host that calls `SetInterval` on the thermal stages therefore
changes the step size and not the physics. The ratio comes from whole ticks, and at the default cadence it is exactly 1.

A thermodynamics run executes these steps:

1. Each awake chunk solves intra-chunk thermal diffusion and records its boundary voxels.
2. Still within that per-chunk pass, phase changes (§8) run on the post-diffusion voxel state, after intra-chunk
   temperatures have been applied and before thermal-boundary events are drained.
3. After every chunk is done, `thermal-boundary` deduplicates cross-chunk faces and solves them from one snapshot.
   Boundary handling recalculates heat capacity and effective temperature, so it sees post-phase-change state.

How the per-chunk pass splits across workers is covered in §10.2.

### 7.2 Thermal diffusion inside a chunk

The goal is to move heat between adjacent voxels without the explicit update overshooting. A voxel with a tiny heat
capacity next to a large one must not swing past its neighbor's temperature. A voxel with six neighbors must not
receive six independent "full" transfers.

Numos solves every edge from one immutable snapshot of temperature `T` and heat capacity `C`. For each undirected edge
`(i, j)` between gas-bearing, non-vacuum voxels:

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

Because `s_ij` keeps the total conductance applied at either endpoint at or below that endpoint's heat capacity, each
new temperature is a convex combination of snapshot temperatures. The update conserves energy, has no
traversal-direction bias, and cannot create new temperature extrema. Voxels with zero heat capacity do not participate
and keep their stored temperature.

### 7.3 Thermal diffusion across chunk faces

`thermal-boundary` is single-threaded. It deduplicates boundary faces, sorts them by chunk position and voxel index,
snapshots their post-phase-change temperatures and heat capacities, and applies the same `g`, `G`, `s`, and `Q`
equations across the whole boundary set (with `G` summed over boundary edges only). Equal-and-opposite energy deltas
are buffered before any boundary temperature is written.

Solid, void, and vacuum voxels do not conduct, and a missing adjacent chunk receives no heat. A depth-one chunk's
single layer is both its top and bottom Z face, so it conducts through both when chunks are stacked on either side.
Thermal transfer can update a sleeping neighbor without waking it.

---

## 8. Condensation

### 8.1 How much vapor condenses

How much of a supersaturated vapor should turn to liquid this tick? It isn't a simple threshold, because condensing
releases latent heat. That heat warms the remaining gas, which both raises its partial pressure and raises the
saturation pressure it is compared against. Condensing too much in one step can heat the gas well above its boiling
point, which is unphysical, so Numos solves for the amount that lands exactly on saturation after accounting for the
warming, then applies a fraction of it.

**Saturation pressure.** For a gas with normal boiling point `T_b` (at `SaturationReferencePressure`) and molar
vaporization enthalpy `ΔH_vap`, the integrated Clausius–Clapeyron relation gives:

```
P_sat(T) = SaturationReferencePressure * exp(-(ΔH_vap / R) * (1/T - 1/T_b))
```

Dividing molar enthalpy by `R` makes the exponent dimensionless. This form assumes ideal vapor and approximately
constant vaporization enthalpy over the modeled temperature range, so a gas condenses at any temperature where it is
supersaturated rather than only below a fixed temperature. The approximation matches the integrated ideal-vapor
derivation summarized in [NISTIR 5321](https://nvlpubs.nist.gov/nistpubs/Legacy/IR/nistir5321.pdf).

**Which voxels condense.** A gas is considered only if it is registered, has `CondensationEnabled`, and has a finite
positive `BoilingPoint` and `MolarEnthalpyOfVaporization`. Within a voxel, a gas needs more than `0.01` mol and must
exceed its saturation amount at the voxel's effective temperature (`T_effective` is the stored temperature, or
`DefaultTemperatureFallback` when that is non-finite or nonpositive). Gases in a voxel are processed in the chunk's
fixed gas-channel order, because one gas's condensation changes the temperature the next gas sees.

**How much condenses.** Let `n0` and `T0` be the initial vapor amount and temperature, `x` the candidate condensed
amount, `Cv` the condensing species' effective molar heat capacity, `C_other` the heat capacity of every other gas, and
`K = R / VoxelVolume`:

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

The solve works on the remaining vapor amount in logarithmic mole space. A bounded Newton iteration (at most 24 steps)
with a bisection fallback keeps the solution inside `[0, n0]`. It uses double-precision intermediates and avoids an
overflow-prone pressure round trip for large inventories. The solve returns the supersaturated side of its bracket,
and the conversion back to `float` rounds toward more remaining vapor, so the step never overshoots saturation. The
same temperature curve picks the condensed amount and applies its energy change.

### 8.2 Where the latent heat goes

Condensation removes the condensed gas's heat capacity and the sensible energy that gas carried. It releases latent
heat into the remaining gas. Clausius–Clapeyron uses vaporization enthalpy, but the voxel is a constant-volume
system. Numos therefore approximates the released energy per mole as the internal-energy change
`ΔU_vap = max(0, ΔH_vap − RT)`.
The `RT` term is the `pV` work of the vapor, which disappears when it condenses into a liquid of negligible volume.

Let `n_condensed` be the moles condensed and `C_after` the heat capacity of the remaining composition:

```
C_after = sum(remainingMoles[g] * c_effective[g])
if C_after > 0:
    T_after = max(0, T_effective + (n_condensed / C_after) * ΔU_vap)
```

This is the constant-volume energy equation after the departing vapor's sensible energy has canceled out:
`(T * C_after + n_condensed * ΔU_vap) / C_after`, with the division done first so neither `T * C` term can overflow.
The temperature changes at once, so the next gas in the voxel sees it. The voxel's cached `TotalHeatCapacity` and
`TotalPressure` are current once the voxel's last condensing gas is done.

The first gas in a voxel that reaches the solve sums `C_after` in `float`. The second and later gases in the same
voxel build `C_other` from partial sums and sum `C_after` in double precision. Their results can therefore differ
slightly from a pass that condenses one gas at a time. Temperatures differ only by rounding. The remaining vapor can
differ by up to the solve's stopping tolerance, `max(1e-7 mol, n0 / 2^23)`. A voxel where only one gas reaches the
solve gives the same result either way.

**Liquid-system integration.** Numos removes condensed moles from the gas channel and applies their energy effect
immediately. It exposes no liquid state or precipitation-event output. A game that models liquids must provide that
state and coordinate it with a custom solver.

---

## 9. Sleep

Sleep is how Numos meets the work-proportional-cost goal: in a station with 500 chunks, only the handful with active
pressure gradients consume CPU. Under the Euler model it matters even more, since a disturbed chunk pays for tens of
substeps per 50 ms (§5.10). A static awake chunk out of reach of any source is skipped (§5.6), but it still counts
down to sleep.
Each chunk keeps a
`SleepTimer` in ticks, updated at the end of the transport stage:

1. For each neighbor pair, divide the absolute pressure difference by the higher pressure. The largest percentage in the
   chunk is tracked. A gas-to-vacuum edge counts as a 100% difference.
2. If that maximum is at least `SleepEpsilon` (3.5%), reset `SleepTimer` to 0.
3. Otherwise add the stage's interval in ticks to `SleepTimer`. Once it exceeds `SleepDelay` converted to ticks
   (`round(SleepDelay * TickRate)`: 4800 by default at 960 Hz, 100 at 20 Hz), the chunk sleeps and is skipped by every built-in stage.

The transport stage decides sleep before `vacuum-cleanup` runs, so a chunk can fall asleep holding gas that cleanup
would remove. `vacuum-cleanup` therefore covers each chunk once after it falls asleep. Sleeping keeps the timer above
the delay, and the stage sets it to zero once it has covered the chunk. A sleeping chunk with a positive timer is one
the stage still owes. The timer is checkpointed, so a restored or replayed world covers the same chunks. The stage
does not wake the chunk. It advances the chunk's revision, because snapshots carry the timer. Cleanup does not wake
neighbours either, since every voxel it empties already had only sub-threshold air neighbours.

An awake chunk with no gas still advances its timer on every run of the transport stage, so an emptied chunk falls asleep on schedule. A
skipped Euler chunk does the same with a score of zero. The
criterion is relative, so scaling every pressure in a chunk by the same factor does not change its sleep decision.
Only pressure counts. A temperature gradient alone does not wake a chunk or keep it active (§14).

A sleeping chunk is woken by:

- a gas mutation through the public API, such as `AddGasToVoxel` or a write through a voxel gas mixture;
- an explicit `AtmosSimulation.WakeChunk`;
- activation by the Euler stage, when an open face from an active chunk finds the two sides differing by more than
  `WakePressureDelta` or the active side moving faster than `max(VelocityFloor, SleepSpeed)` (§5.6);
- under the legacy model, a boundary-flow transfer that reaches one of its voxels (§6.5);
- explicit-link gas or thermal transport that changes one of its cells, or activation of a link that ends in it (§11);
- registration of a chunk on one of its six faces.

Waking resets the sleep timer and rebuilds the active-air list. Under the legacy model a chunk that sends gas across
a boundary is also kept awake with its timer reset (§6.5), because its intra-chunk scan cannot see that gradient.

The Euler stage uses the same percentage metric with two additions. Open faces into neighbouring chunks are scored
too, against the neighbour's written-back pressure (or its untouched live pressure if it never activated), which
replaces the legacy keep-awake rule. And motion holds a chunk awake: the metric is forced to at least `SleepEpsilon`
while the chunk's fastest voxel, after the velocity floor (§5.7), moves at `SleepSpeed` or faster. That rule is why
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
time of 0 m/s and 10 Pa. The cost is accuracy at rest. A chunk falls asleep with its pressure differences against its
neighbours still in place, and they stay frozen in until something wakes it. In a station-sized room they reach about
75 Pa. Total energy is conserved either way. A `SleepSpeed` of 0 restores the old rule: any momentum after the floor
holds a chunk awake.

`EulerRoomSleepTests` pins the rule with an explicit `SleepSpeed` of 0.25 m/s. A 2% pressure step across a 6x6 grid
of flat 16x16x1 chunks falls asleep within 48 s, and does not with a `SleepSpeed` of 0. A chunk that falls asleep
while it moves keeps its total energy, and a neighbour that rings below `SleepSpeed` does not wake it.

Integration tests (`SimulationStabilityTests`) fill one voxel of L-shaped, donut-shaped, and zigzag rooms and check
that after 400 ticks every open voxel is within 0.002 mol of the mean, with no negative inventories and total moles
conserved to the same tolerance.

---

## 10. Determinism, parallelism, and precision

### 10.1 Cross-chunk passes read snapshots

Intra-chunk work is ordered by the delta buffers and fixed reduction order of §6.4 under the legacy model, and by
the pencil rule of §5.4 under the Euler model. The cross-chunk passes are snapshot-based as well. Legacy boundary gas
flow computes every transfer from post-advection state and applies them afterward in canonical order (§6.5);
boundary thermal diffusion deduplicates edges, snapshots their states, and buffers equal-and-opposite energy deltas
before writing any temperature (§7.3). Explicit-link transport follows the same rule (§4.3). The Euler stage needs
no snapshot pass for its shared faces at all: both sides read buffers no sweep writes, and both compute the same
flux (§5.6).

### 10.2 What runs in parallel

- Euler sweeps dispatch every active chunk's pencils (z-slabs for X and Y, y-sheets for Z) across the pool, one
  `ParallelPhase` per axis sweep, three per substep. With at least as many active chunks as workers each work item is
  a whole chunk. Otherwise the pencils of all chunks are tiled into equal ranges so one dense chunk still fills the
  pool. Both schedules call the same per-pencil routine in the same per-chunk pencil order, a pencil writes only its
  own cells and its own reduction slot, and every read is from a buffer no sweep writes (including the neighbour's
  across a chunk face), so the bits do not depend on the schedule or the worker count. The tick thread reduces the
  per-pencil signal speeds and repair counts (max and sum, order free), swaps buffers, and applies activation
  requests between sweeps. Gather, write-back, momentum settling, and the sleep scoring run as one parallel phase each,
  with one item per chunk. Each item touches only its own chunk and workspace, and the tick thread sums the counters.
  Binding, topology, list insertion, and the sleep policy call stay on the tick thread.
- Euler species diffusion reuses the two schedules: one item per chunk running the kernel's phases back to back
  when chunks fill the pool, otherwise voxel tiles with a barrier between phases. The cross-chunk exchange is two
  parallel phases over chunks, compute then apply, because the cells a chunk writes are the cells its neighbour reads
  (§5.8).
- `derived-refresh` uses the same two schedules as advection: one item per chunk when chunks fill the pool, otherwise
  voxel tiles. A tile writes only its own voxels. `vacuum-cleanup` always runs voxel tiles, with a barrier between
  its two phases. It classifies the complete pressure field before it empties a voxel.
  `AtmosParallel` in `Numos.API.Dangerous` gives a custom stage the same scheduler and worker limit (§12.4).
- Advection (legacy) dispatches voxel tiles across all awake chunks, so a single dense chunk can use multiple
  workers. Once the awake chunks already saturate the worker pool, it dispatches whole chunks to avoid extra barriers
  (§6.3).
- Thermodynamics dispatches chunks in parallel. When there are fewer awake chunks than workers, diffusion and phase
  change also split each chunk's voxels across workers, using a gather form that reproduces the sequential summation
  order bit for bit.
- Thermal boundary processing is sequential: it works over a deduplicated, sorted edge set in dictionaries keyed
  by voxel address.
- Gas boundary processing (legacy) computes and applies transfers in parallel, but first reserves each source
  chunk's disjoint write range within a target's batch in a single-threaded pass. That ordered reservation is what
  removes the write race without giving up the parallel apply (§6.5).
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
  them before narrowing. A voxel whose primitive state still does not fit in `float` (its energy density is the usual
  casualty) is swept as a vacuum with no momentum, keeps its gas, and is counted in
  `AtmosFlowDiagnostics.NonFiniteCellCount`. It also accumulates the energy flux difference and the remaining tick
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
is the open area as a fraction of one voxel face, `dx²`. Leave it unset and the link follows
`EulerFlowConfig.DefaultLinkAreaFraction` from the applied configuration (1, a full face), resolved every run, so one
configuration change resizes every unsized link at once. `explicit-gas-transport` multiplies both the bulk and the
diffusion request through the link by that fraction before the shared per-cell limiter sees them, so a half-open hatch
moves exactly half of what a full face would under the same pressure difference and several narrow links still cannot
overdraw a shared cell. A fraction of 0 is a closed valve that keeps its place in the topology. This holds under both
transport models: links are the same duct whether the grid runs `euler-flow` or legacy `advection`, and the default
lives on `EulerFlowConfig` only because that is where link geometry was introduced, so a host on the legacy model
that sets it to something other than 1 sees its unsized links scale too. Conduction through `ThermalTransport` is not
scaled: the conductance law in §7 is a heat-capacity-bounded relaxation rather than an area-based flux, and shrinking
it with the opening is a separate modeling question.

Under the Euler transport solver a link stays a duct. It moves mass and the energy that mass carries, never momentum,
using the legacy bulk law (§6.1): a fraction of the pressure difference per run, limited by what the source holds,
applied once per run of `explicit-gas-transport` after the sweeps (§4.3). Putting an HLLC face flux on the link
instead would look more consistent, but that flux is a rate, and a link is applied once per 50 ms with no CFL substepping. Through a 1 m² opening at room conditions the one-tick mass is
`ρ · c · A · Δt ≈ 1.2 kg/m³ · 340 m/s · 1 m² · 0.05 s ≈ 20 kg`, about 17 times the 1.2 kg an entire 1 m³ voxel holds,
so the duct would overdraw its source by an order of magnitude before the limiter clipped it to something arbitrary.
Cartesian faces avoid that because the Euler stage substeps them. Links are not part of that loop.

A link can also end at a standalone `GasMixture` (see `GasMixture.CellRef`), whose volume differs from the voxel
volume. Each endpoint then computes its pressure from its own `R / V`. Bulk flow moves

`Δn = coeff · ΔP / (R · T_hi) · V_h`, with `V_h = 2 / (1 / V₁ + 1 / V₂)`,

where `T_hi` is the temperature of the higher-pressure cell and `V_h` is the harmonic mean of the two volumes.
Moving `Δn` changes the pressure difference by `Δn · R · T · (1 / V₁ + 1 / V₂)`. At `coeff = 0.5` the difference
therefore drops to zero in one step. When both volumes are equal the formula gives `coeff · ΔP · V / (R · T)`.

A link between two grid voxels keeps that single-volume expression. `2 / (2 / V)` does not round back to `V` in every
case, and grid-only worlds must stay bit-identical. Diffusion for a mixture cell keeps the configured voxel spacing,
and its rate scales by `V_voxel / V_cell`. Without the scale, two cells of unequal volume settle on equal moles and
not on equal concentration.

The per-edge cap of one seventh needs care on such a link. A grid voxel caps its outflow on its own. A canister much
smaller than the voxel would then hit the cap while the voxel's inflow to it stays uncapped. The canister would settle
above room pressure: a 1 L canister on a 1 m³ voxel ends at about three times the room pressure. So a link with a
mixture endpoint computes both uncapped diffusion fractions `d₁` and `d₂` and scales both by one factor:

`λ = min(1, (1/7) / max(d₁, d₂))`.

The ratio of the two flows survives the cap, so the net flow is zero exactly at equal concentration. Each scaled
fraction is at most one seventh, so one tick closes at most two sevenths of the concentration difference. The pair
therefore relaxes without overshoot. The shared availability limiter still keeps every amount nonnegative and conserves
moles. A link between two grid voxels keeps the separate cap per side. Thermal conductance has no volume term.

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
process-wide `AtmosSolverCatalog` when the assembly loads, so Numos can create the stage from its name alone. That is
what replay and restore need. `world.Solvers.Add<T>()` and `Remove<T>()` work while recording, because Numos records
them as a solver layout operation and replay creates or removes the stage the same way. A restore creates each
catalog stage the checkpoint names and the world lacks, and removes each one the checkpoint lacks. A portable archive
can use catalog solvers, and `AtmosWorldReplayTimeline.Import` creates them in the receiving world. The world owns a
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
`Numos.API` source generator, the same one behind `[ChunkData]` (§12.3), fills them in:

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
`resolver.Resolve<T>("Name")` or `resolver.ResolveOptional<T>()`. A class with no injecting base implements
`IAtmosSolverDependencies` explicitly and introduces the method as `protected virtual` (`private` when sealed). A class
that derives from one emits `protected override` and calls `base.InjectSolverDependencies` first. The base can be in
the same project or a referenced assembly. Base and derived dependencies are then both assigned. Generic and nested
classes work as long as every containing type is `partial`.

Injection is lazy. Every stage change (`Add`, `Remove`, `Register`, `Unregister`, `SetLayout`, or `ResetToDefaults`)
bumps a pipeline epoch, and every service change bumps the services version. Each registration remembers the pair it was last injected against. At the start of
a tick, before pending configuration is applied or any stage runs, Numos injects the enabled registrations that are
stale. A missing dependency therefore throws with the world untouched. Numos stamps a registration only after its
injection returns, so the next tick retries a failure. [Using Numos](using.md#declaring-dependencies-with-solverdependency)
gives the resolution order and what it means for solver code.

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
| `NUMOSSOLVER004` | Warning  | A field or auto-property has type `AtmosWorldSolverContext`, `AtmosSolverChunk`, `AtmosSolverChunks`, `AtmosSolverGasMixtures`, or `AtmosSolverGasMixturePage`. These views are valid only during the tick that handed them out. A field of a `ref struct` isn't reported.                                                                                 |
| `NUMOSSOLVER005` | Warning  | Host code calls `GetChunk` or `GetChunkField` on `simulation.Dangerous()`. Writes through the view bypass recording, so a replay reaches a different state. Write with `SetChunkData` or `WriteChunkData`, or send a solver command. Solver code and the `Apply{Name}` method of a `[SolverCommand]` aren't reported.                                      |
| `NUMOSSTATE042`  | Error    | Code can see the order of a `[NumosSerialize]` member with no `Codec`, or of a parameter of a `[SolverCommand]` method or its `Apply{Name}`. The rule covers members and parameters of type `HashSet<T>`, `Dictionary<TKey, TValue>`, `IReadOnlySet<T>`, `IReadOnlyDictionary<TKey, TValue>`, `FrozenSet<T>`, or `FrozenDictionary<TKey, TValue>`. A restore or replay fills such a collection in canonical order, not in the live order. The check allows these uses: `Count`, `Comparer`, the indexer, `Contains`, `ContainsKey`, `ContainsValue`, `TryGetValue`, `GetValueOrDefault`, `Add`, `TryAdd`, `Remove`, `Clear`, `EnsureCapacity`, and `TrimExcess`. It also allows the set operations and set predicates called on the member (`UnionWith`, `IntersectWith`, `ExceptWith`, `SymmetricExceptWith`, `RemoveWhere`, `IsSubsetOf`, `IsSupersetOf`, `IsProperSubsetOf`, `IsProperSupersetOf`, `Overlaps`, `SetEquals`), and `CollectionsMarshal.GetValueRefOrNullRef` and `GetValueRefOrAddDefault`. The member can be the argument of a set predicate on another set, of `new SortedSet<T>`, or of `new SortedDictionary<TKey, TValue>`. The allowed LINQ methods are `Count`, `LongCount`, `Any`, `All`, and `Contains`. The check also allows a sort with no ties, `Min` and `Max` with no ties, an assignment to the member, `nameof`, and a null check. A sort with no ties is `Order` or `OrderDescending`. It can be `OrderBy` or `OrderByDescending`, with a key selector that returns the element (`x => x`) of a set or the `Key` of a dictionary entry. Its comparer must be `StringComparer.Ordinal`, or the default comparer (none, or `Comparer<T>.Default`) of a tie-free type or `string`. A tie-free type is an integral type, `char`, `bool`, an enum, `float`, `double`, `decimal`, `AtmosSimulationId`, `AtmosCellRef`, `GasMixtureId`, or a value tuple of tie-free types. Two of its values that compare equal are equal values, so a set cannot hold both. `Min` and `Max` with no selector follow the same comparer rule, except that `string` needs `StringComparer.Ordinal`. With a selector, the selector must return an integral type, `char`, `bool`, or an enum. A sort, `Min`, or `Max` on any other type reports, with a message that says two elements can compare equal. The check reads only the element type, so it cannot see a set built with an equality comparer looser than the default one. The check ends there, so `set.Order().OrderBy(...)` and `dictionary.OrderBy(entry => entry.Key).ThenBy(...)` are fine. Every other use reports, including `foreach`, `GetEnumerator`, `Keys`, `Values`, `CopyTo`, other sorts, other LINQ, `string.Join`, and storing, returning, or passing it on. |
| `NUMOSSTATE043`  | Warning  | A `[NumosSerialize]` member's initializer or an assignment gives it a `SortedSet<string>` or `SortedDictionary<string, TValue>` without a comparer. A sort that `NUMOSSTATE042` allows gets the same warning when it orders string elements or keys with no comparer or with `Comparer<string>.Default`. The default string comparer follows the current culture, which can differ on the machine that replays. Pass `StringComparer.Ordinal`. |
| `NUMOSSTATE044`  | Error    | A `[NumosSerialize]` member with no `Codec`, or a `[SolverCommand]` parameter, holds a set or dictionary (any of the kinds above, or `SortedSet<T>` or `SortedDictionary<TKey, TValue>`) inside another collection. The inner one is a list or array element, a set element, or a dictionary value, at any depth. A restore rebuilds the inner collection in canonical order, and `NUMOSSTATE042` cannot follow it. Use a `List<T>`, or a nested state type whose own member holds the inner collection. A nullable `SortedSet<T>` or `SortedDictionary<TKey, TValue>` member gets the same error, because a restore that finds it null builds one with the canonical comparer. |

#### Solver declaration diagnostics

The `[AtmosSolver]` generator implements `IAtmosSolverDefinition<TSelf>` on each marked class and registers its descriptor
in `AtmosSolverCatalog` from the assembly's module initializer. It reports these diagnostics.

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

[AtmosSolver("game/combustion", After = AtmosBuiltInSolvers.EulerFlow, RunsPerSecond = 20)]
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

`[NumosSerialize]` members have the `Numos.API` generator write `SemanticallyEquals` and `ComputeStateHash`. The generated
code walks members in id order through one
`WriteState` method that drives an `IStateSink`. The hash is that walk fed into `StateHashSink`. The saved bytes are the
same walk fed into `StateBinarySink`. All three types are in `Numos.CoreSim.State.Advanced`. Floats compare by bits,
dictionaries and sets go in canonical key order, and `GasProperties` references are identified by name.
`GasReactionConfig` and both reaction types are built this way, as are Numos's own configuration scalars and
`GasProperties`. `[NumosSnapshotOf(typeof(AtmosChunk))]` on a partial class generates the whole snapshot from the marked members of the
live type. Chunk, grid, and world state is declared on the live type (see "Checkpoints are generated from the live types" in
`docs/deterministic_replay.md`).

The generator also writes a `ReadState` that rebuilds the object through a constructor. It binds parameters to marked
members by name (ignoring case) and sets the rest through `init` or `set` accessors. That lets a world archive carry
the configuration (see "Save portable replay files" in `docs/deterministic_replay.md`). The generator writes
`CreateSnapshot` unless the type has one. The snapshot is `this` when every marked member is fixed and of an immutable
type, as in `CombustionSettings`. Otherwise it is a write-and-read copy against the gas registry, followed by an
optional `partial void OnSnapshot(IGasRegistry gases)`. One module initializer per assembly registers every
configuration with `SolverConfigurationTypes` for loading. That needs the key at build time, so `Key`
must return a constant string.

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
derived from it write one wire object, with the bytes that one class holding all of their fields would write. The
fingerprint of a derived class covers the same fields in id order. The generator chains the classes through
`protected virtual` hooks, as it does for `InjectSolverDependencies`:

| Hook                  | What an override does                                                                                  |
|-----------------------|--------------------------------------------------------------------------------------------------------|
| `WriteNumosState`     | Writes the fields with ids in a range. The base writes its own fields in the gaps between the override's, so the ids still ascend. |
| `ReadNumosStateField` | Decodes one field into a pending object, or passes an id it doesn't know to the base.                  |
| `ApplyNumosState`     | Writes the pending values into the instance, base class first, after the whole payload has decoded.    |
| `HashNumosBulkState`  | Hashes the fields marked `HostEditable = false`, base class first.                                     |
| `DescribeNumosState`  | Adds the member descriptors and bulk member names, base class first.                                   |
| `ResetNumosScratch`   | Resets the `[NumosScratch]` members, base class first.                                                 |

A base class that is neither a solver nor a component gets only the hooks, from the class restored in place that
derives from it. Two such classes that share a base emit its hooks once. A class restored in place implements
`INumosStateSchema`, `INumosStateDescribed`, and `INumosBulkStateTarget` again even when its base does, because those
answers are per type. `INumosStateTarget` and `INumosScratchTarget` stay with the topmost class that implements them,
and they reach a derived class through the virtual hooks. A sealed class with no stateful base keeps the inline code.

A class restored in place that is not sealed also gets a `protected const string __numosSchemaFields`, which lists the
wire name and codec shape of every field in its chain. A derived class in another assembly can't see the base's private
fields, so its generator reads this constant for the fingerprint and for the id collision check. The class also gets a
`protected static` method, `FoldNumosSchema`, which folds in the nested types of the chain's fields in an id range. The
derived class calls it for the ranges between its own fields, like `WriteNumosState`. Its fingerprint then matches one
class that holds every field, even when a nested type in the base is `internal` to the base's assembly.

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
| `NUMOSSTATE013` | Error    | A type built from data (a configuration or value type) derives from a class other than `object`. A class solver or simulation component that marks a member derives from a class in another assembly with no generated state or none of the hooks above. |
| `NUMOSSTATE014` | Error    | No constructor binds: a parameter matches no member, can't take its type, or a member has no setter.          |
| `NUMOSSTATE015` | Error    | `Key` returns a blank string.                                                                                 |
| `NUMOSSTATE016` | Warning  | A mutable field, or an auto-property with `set`/`init`, has neither `[NumosSerialize]` nor `[NumosIgnore]`. This includes a snapshot's live type, except a member a `Count` names. A class solver gets it even when it marks nothing. On a class solver or simulation component, and on a base class of one in the same project, it also covers a `readonly` field or get-only auto-property that holds an array or a mutable `System.Collections.Generic` collection, and `[NumosScratch]` silences it too. |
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
| `NUMOSSTATE038` | Error    | A `[NumosScratch]` initializer reads a primary constructor parameter, is an array initializer, or holds a preprocessor directive. |
| `NUMOSSTATE039` | Error    | A `[SimulationComponent]` class is a record, static, or abstract, has no public or internal parameterless constructor, is private or protected (or nested in such a type), or also implements `IAtmosWorldSolver` or `IAtmosSolverConfiguration`. |
| `NUMOSSTATE040` | Error    | The key passed to `[SimulationComponent]` is blank.                                                             |
| `NUMOSSTATE041` | Warning  | `[NumosSerialize(HostEditable = false)]` is on a member of a type that is neither a class solver nor a simulation component, where it has no effect. |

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
members. Both calls take no lock and throw like `Get` when the view is default or its tick has ended.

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

While the world records, each `Dangerous().GetChunk` or `GetChunkField` call outside a tick raises
`AtmosWorld.UnrecordedAccessCount`. The count measures views handed out, so a read-only use also counts. Calls from a
solver callback do not count. `AtmosWorldRecording.UnrecordedAccessCount` holds the value at capture or stop. A
nonzero value means replay of that recording may not match the original run. `StartRecording` resets the count and
`ResumeRecording` keeps it. The count is not serialized, so a recording read from a file reports 0.

#### Lifetime and allocation

A chunk allocates a field's array the first time anything calls `Get` or `Dangerous().GetChunkField` for it, or
writes it through a recorded call, filled with default values. It does not allocate up front for every registered field. Zero-filled rollback arrays would then
show up in every checkpoint and change state hashes for chunks no solver touched. `TryGet` and `Has` never allocate,
so a solver can look at every chunk without creating the field in each one. Arrays survive ticks, sleep, and solver removal. Unregistering a chunk or
restoring a checkpoint detaches them, so earlier references still point at the old storage.

On restore, rollback fields get independent copies of their checkpoint values. Fields first created after the
checkpoint disappear, and asking for them again allocates fresh defaults. Transient fields always start fresh.

#### Keys and registration conflicts

The field registry is process-wide. Every simulation, world, and loaded assembly shares it, so a key registered by one
mod is the same field everywhere. Namespace keys (`my-mod/fire/exposure`, not `exposure`).

Registering a key that already exists returns the same `ChunkField<T>` if the definition matches in element type,
length, rollback policy, and clear flags. Any difference throws `InvalidOperationException` that names both
definitions. Two solvers cannot share incompatible storage. Each key holds a slot for the life of the process, so
register fields once, not per tick or per simulation.

An assembly registers its `[ChunkComponent]` fields, `[ChunkData]` fields, and solver configurations from one module
initializer. The CLR runs it when something in the assembly first runs. A host that loads a `.numos` file before that
point gets a `NotSupportedException` for an unknown key. To avoid it, call the generated
`MyMod.NumosModule.EnsureRegistered()` first. The class is public and lives in a namespace built from the assembly name
(`MyMod` here), with each part made a valid identifier. Numos emits it once per assembly that has any of these
registrations. An assembly that declares its own
`NumosModule` in that namespace gets none. `Numos.CoreSim` gets none either, because any load runs its code first.

#### Rollback keys are a compatibility contract

Checkpoints capture rollback fields by key. Checkpoints and state hashes include the key, element type, length, and the
exact bytes of every element. Changing any of these breaks compatibility with saved checkpoints and recorded hashes.
Elements must contain no managed references. Numeric types, enums, and reference-free structs work, and registration
rejects anything else. Keep custom struct layout, padding, and byte order stable too. Only primitive and enum fields can be saved in a
`.numos` replay file. See "Rollback chunk fields in the file" in `docs/deterministic_replay.md`.

Captured arrays are ordered by ordinal key. Each field also has a slot index in every chunk, assigned in registration
order, which depends on static initialization order. Numos never writes slots to checkpoints or hashes, and slots
never affect their order.

#### Snapshots

Field writes cannot advance chunk revisions. Conditional snapshot requests that include
`AtmosChunkSnapshotFields.SolverArrays` therefore copy rollback fields every time. Requests for physical fields alone
keep the usual revision check. Snapshot entries expose `Key` and `CopyValues<T>()`. `CopyValues<T>()` returns a copy,
so inspecting a snapshot cannot change the saved state.

#### Declaring fields with `[ChunkData]`

Calling `ChunkField<T>.Register` and then `chunk.Get(FireData.Exposure)` everywhere is repetitive. `Numos.API` ships a
source generator that writes both halves. Put `[ChunkData]` on a `static partial` property, and the generator
supplies the registration and a typed accessor on the chunk view.

```csharp
namespace MyMod;

public static partial class FireChunkData
{
    [ChunkData("my-mod/fire/exposure")]
    public static partial ChunkField<float> Exposure { get; }

    [ChunkData("my-mod/fire/burn-count", Length = 1)]
    public static partial ChunkField<int> BurnCount { get; }

    // Keyed "MyMod.FireChunkData.Scratch".
    [ChunkData(Transient = true)]
    public static partial ChunkField<float> Scratch { get; }
}
```

The generated property body calls `ChunkField<T>.Register` with the same arguments you would pass by hand.
`[ChunkData("my-mod/fire/exposure")]` and `ChunkField<float>.Register("my-mod/fire/exposure", rollback: true)` return
the same instance, so mods can mix the two styles. Registration lives in a nested holder class that initializes on first
access. The property is therefore never null, even from one of the type's own static initializers. A generated module
initializer also runs every holder when the assembly loads, so a replay file can load before any property has been read.
It runs the holders only, not the declaring types' static constructors. A registration that conflicts with one from
another assembly then fails there. The runtime reports a `TypeInitializationException` for `<Module>`, and its inner
`InvalidOperationException` names the declaring type and the key.

The attribute maps onto `Register` like this:

- The constructor argument is the key. If you leave it out, the key becomes the property's full name,
  `{Namespace}.{Type}.{Property}`. The name changes when someone renames the type or namespace, so a keyless field
  requires `Transient = true`.
- `Transient` is the inverse of `rollback:`. Fields are saved by default, which means an explicit key and an unmanaged
  element type. `Transient = true` makes the field scratch space. Numos clears it on restore and never saves it.
- `Length` makes a fixed-size field. The generator checks whether `Length` was assigned, not its value. Without it
  the field is per-voxel, and `Length = 0` is a valid empty field.
- `ClearOnSleep` is `clearOnSleep:`. The chunk resets the whole array when it goes to sleep.
- `ClearOnVacuum` is `clearOnVacuum:`. Vacuuming a voxel resets that voxel's element of a per-voxel field.
  Vacuuming a whole chunk resets any opted-in array, including a fixed-length one.
- `AccessorName` renames the generated accessor. Use it when the property name clashes with a member of
  `AtmosSolverChunk` or with another field's accessor in the same namespace.

For each declaring type the generator also emits a `{Type}ChunkAccessors` class in the same namespace (a nested
`Outer.Inner` gets `OuterInnerChunkAccessors`). It holds extension properties on `AtmosSolverChunk` that return the
same `FlatArray<T>` as `chunk.Get(field)`:

```csharp
Parallel.For(0, chunks.Count, index =>
{
    AtmosSolverChunk chunk = chunks[index];
    FlatArray<float> exposure = chunk.Exposure;
    for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
        exposure[voxel] += 1f;

    chunk.BurnCount[0]++;
});
```

`FlatArray<T>` indexers return by reference, so a one-off write like `chunk.Exposure[voxel] += 1f` goes straight to
the chunk's storage. Every accessor call looks the field up again, so hoist it out of a voxel loop as above.

Extension properties need C# 14, the default for `net10.0`. A project pinned to an older `LangVersion` gets a
`NUMOSCHUNK013` error and no accessors.

The generator catches most mistakes at compile time, before they can throw at registration:

| ID              | Severity | Raised when                                                                                      |
|-----------------|----------|--------------------------------------------------------------------------------------------------|
| `NUMOSCHUNK001` | Error    | The property isn't a bodiless `partial` declaration with only a `get` accessor.                  |
| `NUMOSCHUNK002` | Error    | The property isn't `static`.                                                                     |
| `NUMOSCHUNK003` | Error    | The property type isn't `ChunkField<T>`.                                                         |
| `NUMOSCHUNK004` | Error    | The containing type, or a type it's nested in, isn't `partial`.                                  |
| `NUMOSCHUNK005` | Error    | A containing type is generic, which would register one field per construction.                   |
| `NUMOSCHUNK006` | Error    | The key is blank.                                                                                |
| `NUMOSCHUNK007` | Error    | A saved (non-`Transient`) field has no explicit key.                                             |
| `NUMOSCHUNK008` | Error    | A saved (non-`Transient`) field's element type isn't unmanaged.                                  |
| `NUMOSCHUNK009` | Error    | `Length` is negative.                                                                            |
| `NUMOSCHUNK010` | Error    | The property or a containing type isn't `public` or `internal`, so the accessors can't reach it. |
| `NUMOSCHUNK011` | Error    | Two declarations share a key with different element types, lengths, or rollback settings.        |
| `NUMOSCHUNK012` | Warning  | Two declarations share a key with identical definitions; one is redundant.                       |
| `NUMOSCHUNK013` | Error    | The project uses C# 13 or earlier; the accessors are C# 14 extension properties.                 |
| `NUMOSCHUNK014` | Warning  | An accessor name collides with a chunk view member or another accessor.                          |
| `NUMOSCHUNK015` | Error    | `AccessorName` isn't a valid C# identifier.                                                      |
| `NUMOSCHUNK016` | Warning  | A saved field's element type isn't a primitive or enum, so a `.numos` file can't hold it.        |

The key checks only see one compilation. A conflict between two assemblies still throws `InvalidOperationException`
when the second one registers.

The generator ships inside the `Numos.API` package under `analyzers/dotnet/cs`. `Numos.API.Dangerous`,
`Numos.Serialization`, and `Numos.Viewer` pass it on. Projects in this repository that reference `src/Numos.API` with a
`ProjectReference` do not get it that way. They reference `src/Numos.API.Generators` directly with
`OutputItemType="Analyzer"`, as `tests/Numos.API.Tests` does.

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
  hold every saved component field. A struct element is an error here, where `[ChunkData]` only warns
  (`NUMOSCHUNK016`).
- `[NumosScratch]` is `rollback: false`. The element type must be unmanaged.
- `[PerChunk]` is `length: 1`, and `[PerChunk(Length = n)]` is `length: n`. Without it the field is per-voxel.
- `ClearOnSleep` and `ClearOnVacuum` on the attribute apply to every field.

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
  initializes on first access, and the module initializer runs it when the assembly loads.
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
`{component key}#present`. It holds one `byte` per chunk and has the component's `ClearOnSleep` and `ClearOnVacuum`.
A clear zeroes the byte but keeps its storage, and only the storage counts. So presence lasts exactly as long as it
does for a component with a saved field.

The marker sits in a file-local class next to the accessors. It is not in
`Fire.Fields`, so no recorded host call can target it. The view constructor creates the marker, so every view comes
with presence. A `TryGetFire` that finds the marker after a restore creates zeroed scratch storage, so it can allocate.

A field key has a slash after the component key, so no field of a component with the same key can produce the marker
key. A shorter component key or a `[ChunkData]` key still can. A declaration that shares the marker's storage makes the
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

A component field and a `[ChunkData]` property go through the same key checks. One key with two identical definitions
is `NUMOSCHUNK012`, and one key with two different definitions is `NUMOSCHUNK011`. A component with a conflicting key
generates nothing. The component accessors also share the name check with `[ChunkData]` accessors in the same
namespace. The component diagnostics are:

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

An invalid mark under `NUMOSCOMPONENT005` is both marks on one field, a blank wire name, a `Codec` or `Count` setting,
a `ref` field, or a fixed-size buffer.

#### Reading and writing gas through the chunk view

A stage usually needs the gas state next to its own fields. The chunk view gives it read-only live spans, the same
arrays that the dangerous view exposes:

| Member                                  | Chunk view | Mixture page | Unit            |
|-----------------------------------------|------------|--------------|-----------------|
| `Temperature`                           | yes        | yes          | K               |
| `Pressure`                              | yes        | yes          | Pa              |
| `HeatCapacity`                          | yes        | yes          | J/K             |
| `Moles(gasId)`, `HasGas(gasId)`         | yes        | yes          | mol             |
| `Classification`                        | yes        | no           | room ID         |
| `MomentumX`, `MomentumY`, `MomentumZ`   | yes        | no           | kg·m/s          |

Reads are always allowed during a stage. Writes go through `Edit()`. `chunk.Edit()` returns an
`AtmosSolverChunkEditor` with writable `Temperature`, `Moles(gasId)`, and momentum spans. `page.Edit()` returns an
`AtmosSolverGasMixturePageEditor` with `Temperature` and `Moles(gasId)`.

`Edit()` marks the chunk. When the stage returns, the pipeline repairs every marked chunk on the tick thread, in chunk
grid order:

1. A sleeping chunk wakes, and its sleep timer restarts. A gas or temperature write through the facade does the same.
2. Gas and momentum written into solid or void voxels are cleared.
3. Pressure, heat capacity, and the vacuum flags are rebuilt with the arithmetic of `derived-refresh`.
4. A voxel left without gas becomes vacuum, which zeroes its momentum.
5. The chunk revision advances, and the mark is cleared.

A marked mixture page gets the pool's own refresh instead. Each allocated cell gets the pressure, heat capacity, and
vacuum flag that its gas, temperature, and volume imply. Gas written into a free cell is cleared.

The repair runs after built-in stages too, and also when a stage throws, so a mark never outlives its stage. A stage
that opened no editor pays one read of a flag on the tick scope. A stage that opened editors pays one pass over each
opened chunk, whether or not it wrote anything. Until the repair, `Pressure` and `HeatCapacity` show the state from
before the edit.

`Edit()` is safe on `Parallel.For` workers when each worker edits its own chunks, as with chunk fields. Each repair
reads only its own chunk, so the result does not depend on which worker made the edit. `Moles(gasId)` scans the
chunk's short channel list. The read returns an empty span for a gas the chunk has never held. The editor creates the
channel at the end of the list, as `AddGasToVoxel` does. A new channel enters the checkpoint and the state hash even if
it stays zero.

Editor writes are not recorded. Replay re-runs the stage, so they must be deterministic, like field writes.

### 12.4 Live storage through Numos.API.Dangerous

Solvers with a measured need to avoid copying physical fields can opt into live storage from the same callback (§2.3
covers what that gives up):

```csharp
simulation.World.Solvers.Register(
    "fast-reaction",
    context =>
    {
        AtmosSimulation simulation = context.Simulations[0];
        foreach (AtmosChunkHandle handle in simulation.GetChunkHandles())
        {
            AtmosDangerousChunk chunk = simulation.Dangerous().GetChunk(handle);
            Span<float> oxygen = chunk.GetGasChannel(0).Moles;
            // Raw writes are unchecked. Repair affected caches/topology and call MarkChanged as required.
        }
    },
    after: AtmosBuiltInSolvers.EulerFlow);
```

From an `AtmosSolverChunk` view, `chunk.Dangerous()` gives the same live chunk without a handle lookup. It is safe
on `Parallel.For` workers. Custom fields stay on the safe view it came from. Reads of gas, temperature, momentum, and
the caches are on the safe view too (§12.3), so a stage only needs the dangerous chunk for writes without repair or for
the members below.

The dangerous view keeps what the chunk view leaves out:

- Raw writable spans for gas, temperature, momentum, the caches, and `VoxelRoomMap`. Numos repairs none of these
  writes.
- `SleepTimer`, `ActiveAirIndices`, `RebuildActiveAirIndices`, `Wake`, `Sleep`, and `MarkChanged`.
- The derived-state and neighbor helpers in the list further down.
- Cell volumes of a mixture page.

Standalone gas mixtures are pool cells, so they are not in `context.Chunks(simulation)`. Use
`context.GasMixtures` for their pages. `page.Dangerous()` gives the live page storage plus a `Volumes` span, and
`context.Dangerous().GetGasMixturePage(cell)` resolves one mixture. Raw writes there must keep each cell's pressure
and heat-capacity caches equal to what its gas, temperature, and volume imply. `page.Edit()` keeps them equal for you.

The dangerous chunk also exposes the kernel's derived-state and neighbor helpers. They let a custom stage reuse the
built-in arithmetic instead of copying it:

- `AtmosDangerousChunk.RefreshDerivedState()` rebuilds the pressure and heat capacity caches with the arithmetic of
  `derived-refresh`. It also clears or sets `IsVacuum` per voxel, as the built-in refresh does.
- `ResolveNeighbors`, `IsBoundary`, and `NeighborDirections` resolve the in-chunk neighbors of a voxel in the slot order
  the built-in solvers use. `AtmosVoxelNeighborKind` classifies each slot as blocked, air, or void.
- `context.Dangerous().ApplyVacuumCleanup(simulation)` runs the `vacuum-cleanup` pass on one simulation.
- `AtmosParallel.Run` runs a phase on the scheduler the built-in stages use. `AtmosParallel.WorkerCount` is its worker
  limit.

A write through `Edit()` gets this refresh automatically. A stage that writes temperature through raw spans and runs
before `advection` or `vacuum-cleanup` must itself refresh the caches that those stages read:

```csharp
readonly struct RefreshAction(AtmosSolverChunks chunks) : IAtmosParallelAction
{
    public void Invoke(int index) => chunks[index].Dangerous().RefreshDerivedState();
}

world.Solvers.Register(
    "game/heater-refresh",
    context =>
    {
        foreach (AtmosSimulation simulation in context.Simulations)
        {
            var chunks = context.Chunks(simulation);
            // ...raw temperature writes through chunks[i].Dangerous() go here...
            AtmosParallel.Run(chunks.Count, new RefreshAction(chunks));
        }
    },
    before: AtmosBuiltInSolvers.VacuumCleanup);
```

### 12.5 Stages that touch portals and docks

#### Writing a custom solver that touches portals

To see explicit links, a custom stage must pass an `AtmosNeighborSelection` as `Register`'s `neighbors` argument. A
stage registered without a selection gets an *empty* topology view. `context.Topology.GetOwnedEdges()` silently
returns nothing, and `GetNeighbors(cell)` returns no explicit neighbors. No exception warns you that a portal-aware
stage forgot to ask for a selection.

This stage replaces Numos' built-in portal and dock gas physics with its own:

```csharp
// Disable Numos' own portal/dock gas physics world-wide. Cartesian flow keeps running unaffected.
world.Solvers.SetEnabled(AtmosBuiltInSolvers.ExplicitGasTransport, false);

world.Solvers.Register(
    "game/custom-portal-gas",
    context =>
    {
        foreach (AtmosNeighborEdge edge in context.Topology.GetOwnedEdges())
        {
            // edge.First and edge.Second are the two AtmosCellRef endpoints of one portal or dock link.
            AtmosDangerousChunk first = context.Dangerous().GetChunk(edge.First);
            AtmosDangerousChunk second = context.Dangerous().GetChunk(edge.Second);
            // Read and mutate both endpoints directly to implement custom valve, filter, or reaction behavior.
            // Skip solid/void endpoints, call Wake() on anything you change, and share one per-tick limiter
            // across a cell's links; the rest of this section explains why.
        }
    },
    new AtmosNeighborSelection(
        "game/custom-portal-gas/v1",
        includeCartesian: false, // this solver only ever cares about explicit links, not ordinary walls
        static link => (link.Flags & ExplicitLinkFlags.GasTransport) != 0),
    after: AtmosBuiltInSolvers.EulerFlow);
```

`AtmosNeighborSelection` has two knobs. Picking the wrong one is the most common mistake.

- `includeCartesian` adds every ordinary ±X/±Y/±Z neighbor to the compiled view alongside explicit links. Set it to
  `false` for a solver that only cares about portals and docks, like the example above. This keeps `GetOwnedEdges()`
  cheap, because the view walks only the sparse explicit edge list instead of every voxel in every chunk.
  `AtmosNeighborSelection.All(...)` also works for a portal-only stage. It compiles in every ordinary Cartesian edge,
  so `GetOwnedEdges()` walks all six directions of every voxel in every chunk and discards them with a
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

`GetOwnedEdges()` is a convenience. It re-derives current chunk membership on every call and visits each physical
adjacency exactly once. This suits a *conservative* transfer, where gas removed from one endpoint is added to the
other exactly once, whichever endpoint you started from. A performance-sensitive tiled solver should instead call
`context.Topology.GetChunk(simulation, chunk)` once per chunk and then `GetNeighbors(voxelIndex)` per voxel. That
enumerable is allocation-free and does not re-derive chunk membership on every voxel.

The compiled topology describes only structural adjacency, so two obligations stay with you:

- Solid and void cells still appear as neighbors. A portal endpoint in a wall or a vacuum voxel is still a
  valid edge in `GetOwnedEdges()`. Numos' own transport stages check `VoxelRoomMap` before moving anything. A
  custom stage needs the same guard, or it will inject gas into a solid voxel.
- Waking is your job after a raw write. A write through `chunk.Edit()` wakes the chunk for you (§12.3). If your stage
  mutates gas or heat through `Numos.API.Dangerous` (see §2.3), call `Wake()` on every chunk you changed. Nothing else
  notices a raw span write. A chunk that was asleep before your mutation stays marked asleep unless you wake it, so
  Numos never re-evaluates its new pressure.

If your stage moves gas or energy across a link, treat a cell with multiple explicit neighbors the way the built-in
stage does. Compute every edge's request from one unchanged snapshot of the tick's starting state. Apply a single
shared limiter per `(cell, gas)` pair, so the sum of everything leaving a cell this tick cannot exceed what it had.
Only then write the results.

A cell can have any number of portals attached to it, while a Cartesian voxel has at most six neighbors. A naive loop
that reads one edge, writes it, and moves to the next lets the first edge drain a shared cell dry and starve every
later edge. The result then depends on edge iteration order. Numos' determinism contract forbids that order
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

Velocity is derived, not stored. A custom stage that wants it reads momentum and divides by the voxel's gas mass,
which is what `AtmosSimulation.GetVoxelVelocity` and `AtmosChunkSnapshotFields.Velocity` do for you from outside a
tick. Inside one, the chunk view has `MomentumX`, `MomentumY`, and `MomentumZ` as read-only live spans next to the
other physical fields (§12.3), in kg·m/s for the voxel's whole gas content. A vacuum voxel must end the tick with zero
momentum (the Euler stage asserts it in debug builds). Writes through `chunk.Edit()` keep that rule, because the repair
zeroes the momentum of every voxel left without gas. Raw writes through the dangerous view (§12.4) must keep it
themselves. Neither kind is recorded, so both only replay as deterministic solver work. `SetVoxelMomentum` through the
facade follows the same invariant by ignoring writes to empty voxels. A call from a callback is applied but not
recorded.

`AtmosSimulation.LastFlowDiagnostics` is the cost report of the latest `euler-flow` run (§5.7): substeps, simulated
seconds, whether the cap engaged, the largest Courant number and signal speed, and the repair counters. It keeps its
values on the ticks between runs. It is a measurement, not state: zero before the first run, under the legacy model,
and after a restore. A stage that runs after `euler-flow` can read it to scale its own work by the gas time the run
actually covered when the cap engaged.

---

## 13. Networking, replication, and recording

Numos has no networking layer. It provides the pieces a host can build replication from:

- `AtmosChunkSnapshot` is a detached copy of a chunk's state: grid position, dimensions, pressure, heat capacity,
  temperature, per-gas moles, classification, sleep state, and optionally rollback `ChunkField<T>` storage. Snapshots
  carry a chunk version, so a host can skip chunks that have not changed since the last send. Requesting
  `AtmosChunkSnapshotFields.Velocity` adds per-voxel velocity arrays. Numos derives them from momentum and gas mass at
  capture time. Momentum itself is only in checkpoints.
- Checkpoints and recordings (see [deterministic_replay.md](deterministic_replay.md)) describe a full continuation
  state plus the external operations since it. `Numos.Serialization` encodes them in the versioned `.numos` binary
  format. Replaying operations against a shared checkpoint is an alternative to streaming voxel state.

Recording belongs to `AtmosWorld`. Call `world.StartRecording()` to begin an operation interval across every
registered simulation. `SetAtmosConfig(...)` records a `SetAtmosWorldConfigOperation` only when the applied semantic
snapshot changes (§3.5). `CaptureRecording()` reads the interval without stopping it. `StopRecording()` returns the
detached operations. Each operation carries the completed world tick and a monotonically increasing operation
sequence. See [Deterministic replay state model](deterministic_replay.md).

The host owns wire serialization of individual snapshots, transport, quantization, and client reconciliation.

---

## 14. Known limitations

- No viscosity, no gravity. The Euler equations are inviscid and the stage applies no body forces. Boundary layers,
  drag on furniture, and stratification of heavy gases are not modelled. `MomentumDamping` is the only knob that
  removes momentum, and it does so uniformly.
- The substep cap is time dilation. When `MaxSubstepsPerSecond` engages, gas time falls behind world time while
  thermodynamics, reactions, and host code advance a full tick (§5.5). One `Δt` is global per simulation, so one hot
  or light gas anywhere, a tritium fire at 1500 K say, slows the flow in every active chunk. Acoustic scaling (§5.11)
  gives each connected group its own step count, but it does not change the step of one group.
- Acoustic scaling changes the transient. Within a slowed group, real velocity is α times lower and a vent's near-field
  pressure grows with α (§5.11). The default of 1 is exact. A static chunk beside a slowed group still bounds its step.
- Species contacts carry a mixing pressure. A contact between gases that differ in both `Cv` and temperature
  develops the constant-volume mixing pressure of §5.9 over the cells the contact smears across. It is physical, but it
  happens at the numerical mixing rate rather than the molecular one.
- First-order smearing. Piecewise-constant reconstruction smears a contact over about ten cells and a shock over
  four or five at `Δx = 1 m`.
- Float32 at high Mach. Conserved variables and fluxes are `float`. Only the energy is `double`. Strong blasts
  push the ratio of thermal to kinetic energy and of star to ambient pressure into the range where single precision
  rounding shows up as the negative-moles and negative-internal-energy counters ticking over (§5.7).
- Mid-tick activation is one sweep late. A chunk activated inside a tick is swept from the next sweep on, and the
  face that woke it was a wall for the sweep that found it (§5.6). The wall is an approximation for that one sweep.
- Euler sleep ignores diffusion-only traffic. The Euler sleep metric is pressure and momentum (§9), so two chunks
  mixing at equal pressure across a face can fall asleep mid-mix, the same way voxels inside one chunk always could.
  The stage also exchanges diffusion only between active chunks and never wakes a chunk for it, so a composition
  gradient across a face into a sleeping chunk waits for something else (a pressure difference, an API mutation) to
  wake that chunk. Under the legacy model the same face is one-way for a tick instead: a sleeping chunk publishes no
  boundary events until a transfer has woken it.
- Sleep is pressure-driven. Thermal diffusion can update a sleeping neighbor across a boundary, but a temperature
  gradient alone does not wake a chunk or keep its thermodynamics stage running.
- Legacy boundary flow has no shared limiter. Inside a chunk, the conductance limiter (§6.2) bounds a voxel's total
  outflow. Across chunk faces, each face is only capped at the source's inventory on its own, and the intra-chunk
  outflow has already been applied, so an edge or corner voxel can request more than it holds when
  `BulkFlowCoefficient` approaches 0.5. At the default 0.125 the total stays well below inventory.
- Unused configuration fields. `MaxPressureTransferFractionPerNeighbor`, `AccumulatorWakeThreshold`,
  `AccumulatorMaxAliveTicks`, and `SpaceTemperature` are captured, normalized, and checkpointed but not read by any
  built-in solver.
- Per-tick chunk ordering. Every world tick builds each simulation's chunk array by sorting the chunk map by grid
  position and copying it (`OrderBy(...).ToArray()`). With many chunks that is an O(n log n) sort and an array
  allocation per simulation per tick.

---

## 15. Porting guidance

To implement this system in another engine or language, start from these pieces:

- `AtmosWorld` and `AtmosSimulation`: the supported public facade (`Numos.API`).
- `AtmosKernel`: the internal per-simulation lifecycle and tick context.
- `Numos.CoreSim.Solvers`: the physics stages and shared solver math (`AtmosSolverMath`).
- `Numos.CoreSim.Solvers.Pipeline`: the stage framework. It holds the execution context, the built-in stage table and
  schedule, solver data and chunk field storage, boundary event batches, and parallel phases.
- `AtmosChunk`: the parameterized voxel grid.
- `AtmosConfig`: all tunable parameters.
- `GasChannel` and `GasProperties`: simulation data structures.
- `Numos.Maths`: `Int3`, `FlatArray`, and float helpers.

§10 covers what runs in parallel and how results stay identical without threads.

### 15.1 What to build

| Component               | Status                    | Action Required                                                                                                                                                |
|-------------------------|---------------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------|
| Tick driver integration | Provided                  | Call `Update(deltaSeconds)` on the world or simulation from your engine's update loop.                                                                         |
| Chunk lifecycle         | Provided                  | Call `CreateAndRegisterChunk` / `UnregisterChunk`; chunks remain owned by the simulation.                                                                      |
| Voxel topology          | API provided              | Populate topology through `SetChunkClassification` and `SetVoxelClassification`.                                                                               |
| Gas source API          | API provided              | Use `VentGasToVoxel` for pipes and vents, and `AddGasToVoxel` or voxel gas mixtures for fires.                                                                  |
| Liquid system           | Not provided              | Condensation updates atmospheric state only. Build liquid state and integration if needed.                                                                     |
| Visualization           | Not provided in the core  | Pressure, temperature, and gas composition are available per voxel. `Numos.SimDrawer` extracts render data; the overlays, particle effects, and fog are yours. |
| Networking              | Snapshots and replay only | See §13. Wire serialization, transport, and client reconciliation are not implemented.                                                                         |

### 15.2 Memory

At 16×16×16 with one gas:

- Per chunk: about **140 KB** for `VoxelRoomMap`, `TotalPressure`, `Temperature`, `TotalHeatCapacity`,
  `MomentumX/Y/Z`, `IsVacuum`, `ActiveAirIndices`, and one `GasChannel`, excluding smaller metadata.
  The three momentum arrays account for 48 KB of that.
- Per additional gas: +16 KB.
- 512 chunks (8×8×8 grid): about **70 MB** before metadata.
- Checkpoints copy the same per-voxel arrays, so each voxel costs 28 bytes of built-in chunk state there (12 of them
  momentum) plus 4 bytes per gas channel.
- The Euler stage adds scratch per *active* chunk, pooled and reused across ticks rather than per chunk registered:
  two conserved buffers of 72 bytes per voxel (primitive state, energy, mass, moles, heat capacity, momentum) plus
  4 bytes per voxel per gas row in each, so about 600 KB plus 32 KB per gas for a 16³ chunk, and two 4 KB face masks.
  A station with a few hundred chunks and a handful awake pays for the handful.

Gas channel arrays are exactly `VoxelCount` long, so these figures hold for the moles. A released channel's array
stays in memory until the garbage collector reclaims it.
