# Using Numos

Start with `Numos.API`. It is the supported facade around the simulator. It gives you handles, validated operations, and
detached snapshots instead of direct access to the kernel's mutable data. Numos has no engine dependencies. An
integration maps your world onto chunks and drives ticks from your game loop.

> [!WARNING]
> The packages are still prerelease while Numos is a prototype. Include prerelease versions when you install them. The
> `0.x` API surface will keep changing.

## Packages

Numos has two independently versioned package families:

- The CoreSim family contains `Numos.Maths`, `Numos.Collections`, `Numos.CoreSim`, `Numos.API`, `Numos.API.Dangerous`,
  `Numos.Solvers`, `Numos.Testing`, `Numos.Serialization`, and `Numos.Serialization.FileSystem`.
- The Viewer family contains `Numos.SimDrawer`, `Numos.Workbench`, and `Numos.Viewer`.

Most consumers add `Numos.API` and `Numos.Solvers`. NuGet restores the CoreSim and maths packages they need. An engine
adapter can reference `Numos.Maths` directly to use `Int3`, which the API exposes.

```shell
dotnet add package Numos.API --prerelease
dotnet add package Numos.Solvers --prerelease
```

`Numos.API` also carries the source generators and analyzers behind `[ChunkComponent]`, `[AtmosSolver]`,
`[SolverCommand]`, `[NumosSerialize]`, and the other attributes on this page. They ship in the package's
`analyzers/dotnet/cs` folder. `Numos.API.Dangerous` and the serialization packages pass them through, so referencing
any of them is enough.

A project that builds against the Numos source tree with a `ProjectReference` does not get them that way. A project
reference does not pass analyzers on. Reference the generator project as an analyzer next to `Numos.API`:

```xml
<ProjectReference Include="..\Numos\src\Numos.API\Numos.API.csproj"/>
<ProjectReference Include="..\Numos\src\Numos.API.Generators\Numos.API.Generators.csproj"
                  OutputItemType="Analyzer"
                  ReferenceOutputAssembly="false"/>
```

Add `Numos.Testing` to a test project to check that a world and its custom solvers replay deterministically (see
[Test a custom solver](#test-a-custom-solver)).

### Register assemblies at startup

An assembly registers its `[AtmosSolver]` stages, chunk components, solver configurations, simulation components, and
gas components from its module initializer. The runtime runs that initializer only after code in the assembly has run.
The generator therefore adds a `NumosModule` class to each such assembly, in a namespace named after the assembly, so
an assembly named `MyMod` gets `MyMod.NumosModule`. Its `EnsureRegistered()` method runs the initializer if it has not
run yet.

Call `Numos.Solvers.NumosModule.EnsureRegistered()` once at startup, before the first world or simulation. Without it,
the constructor throws an `InvalidOperationException` that names the call. Call your mod's `EnsureRegistered()` at
startup too, or at least before you load a `.numos` file that holds its data. A file with a key that no assembly
registered fails to load.

```csharp
Numos.Solvers.NumosModule.EnsureRegistered();
MyMod.NumosModule.EnsureRegistered();
```

### Pick a solver layout

`Numos.Solvers` registers two layouts, `NumosLayouts.Euler` and `NumosLayouts.Legacy`, and makes `euler` the default
unless a default is already set. A world starts with the default layout, or with the layout you pass:

```csharp
using var world = new AtmosWorld(config);                      // NumosLayouts.Euler, the default
using var legacy = new AtmosWorld(config, NumosLayouts.Legacy);
```

A solver package can register its own layout, and a host can make one on the spot. A layout is a name and an ordered
list of stage names. Every name needs a catalog entry when a world installs the layout:

```csharp
var thermalOnly = new AtmosSolverLayout(
    "my-mod/thermal-only",
    [NumosStages.Thermodynamics, NumosStages.ThermalBoundary]);
AtmosSolverLayoutCatalog.Register(thermalOnly); // optional, so tools can find it by name
using var world = new AtmosWorld(config, thermalOnly);
```

A process has one default layout, which `new AtmosWorld(config)` and `ResetToDefaults()` install. To choose it, the
host registers its layout and calls `SetDefault` after `EnsureRegistered()`:

```csharp
Numos.Solvers.NumosModule.EnsureRegistered();
AtmosSolverLayoutCatalog.Register(thermalOnly);
AtmosSolverLayoutCatalog.SetDefault(thermalOnly.Name);
```

`Register(layout, isDefault: true)` throws when a different layout is already the default. A module initializer that
throws leaves its assembly unusable. A package that registers layouts from its module initializer must therefore pass
`isDefault: AtmosSolverLayoutCatalog.Default is null`, as `Numos.Solvers` does. A host default then stays in place,
whichever assembly loads first.

Built-in stages are catalog stages, the same as a mod's `[AtmosSolver]` stages. `Get<T>`, `Remove<T>`, and
`[SolverDependency]` members find them, and you can remove one during recording.

## Creating a simulation

An `AtmosSimulation` owns its registered chunks and the buffers its solver uses. Dispose it when the game world or
simulation session ends. The constructor takes fixed chunk dimensions, and every chunk in the simulation has those
dimensions.

```csharp
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;

using var simulation = new AtmosSimulation(
    chunkWidth: 16,
    chunkHeight: 16,
    chunkDepth: 16);

AtmosChunkHandle chunk = simulation.CreateAndRegisterChunk(new Int3(0, 0, 0));
```

The `Int3` passed to `CreateAndRegisterChunk` is a position in the chunk grid, not a voxel position. A chunk handle is
only that position. It does not expose the chunk's internal arrays and is not bound to a simulation. Passed to another
simulation, it addresses that simulation's chunk at the same position. A handle kept after `UnregisterChunk` addresses
whatever chunk is later registered there.

Register a chunk when its world region becomes relevant. Call `UnregisterChunk` when you no longer need the chunk, which
disposes it.

The constructor above creates a private, one-simulation `AtmosWorld` for compatibility. An integration with multiple
grids, portals, or docking creates one world explicitly and creates each simulation through it:

```csharp
using var world = new AtmosWorld(config);
AtmosSimulation station = world.CreateSimulation(16, 16, 16);
AtmosSimulation shuttle = world.CreateSimulation(16, 16, 16);
```

Every simulation in a world shares one immutable configuration snapshot. Calling `SetAtmosConfig` through the
world or any registered simulation replaces that snapshot for all of them. Each chunk belongs to exactly one
simulation.

### Suspend a simulation

Suspend a grid to pause its atmosphere while the rest of the world keeps ticking.

```csharp
shuttle.SetSuspended(true);
// Resume the shuttle when its map becomes active again.
shuttle.SetSuspended(false);
```

Solver contexts omit suspended grids and edges touching their voxels. Solver callbacks cannot edit a suspended grid or
use its voxel mixture handles. A host or mod that retained a mutable field or component reference must also refrain from
changing it in a callback. Pending topology changes still apply. When a grid resumes, Numos wakes sleeping endpoints of
newly usable retained links, except links pending removal.

## Block faces and slow gas with permeability

Classification makes a whole voxel air, solid, or void. A thin window, a windoor, or an edge firelock needs less: it
blocks one edge of a tile and keeps the tile's air. Each air voxel stores two values for this. A mask of blocked faces
stops gas at those faces. A permeability in (0, 1] scales how easily gas crosses the voxel, where 1 is open air.

```csharp
using Numos.CoreSim.Datatypes.Primitives;

// A thin window on the +Y edge of voxel (3, 4, 0).
simulation.SetVoxelBlockedFaces(chunk, 3, 4, 0, VoxelFaces.PosY);

// A closed airlock: a sealed pocket that keeps its gas.
simulation.SetVoxelBlockedFaces(chunk, 5, 4, 0, VoxelFaces.All);

// A plastic flap curtain lets about a tenth as much gas through.
simulation.SetVoxelPermeability(chunk, 7, 4, 0, 0.1f);
```

A face is blocked when either voxel blocks its own side of it, so the window above also seals the voxel at
`(3, 5, 0)` from below. The mask never writes to the neighbour. A permeability must be a normal float greater than 0
and at most 1. Use the mask `All` to seal a voxel, because 0 is rejected. The face between two voxels combines their
permeabilities as a harmonic mean. An open voxel beside the 0.1 curtain gives a face of about 0.18. The
[technical documentation](atmospherics_technical_documentation.md#34-blocked-faces-and-permeability) says what each
stage does with a blocked or partly open face.

`EditVoxelBox` sets either value over a box with one recorded operation. The two parts write air voxels only, and the
result counts the solid and void voxels they skipped:

```csharp
var result = simulation.EditVoxelBox(
    new Int3(0, 8, 0),
    new Int3(15, 8, 0),
    new AtmosVoxelBoxEdit { BlockedFaces = VoxelFaces.PosY | VoxelFaces.NegY });

// Walls inside the box keep no mask. result.SolidOrVoidVoxelsSkipped counts them.
```

Three calls read the values back:

```csharp
VoxelFaces faces = simulation.GetBlockedFaces(chunk, localVoxelIndex);
float permeability = simulation.GetPermeability(chunk, localVoxelIndex);
float k = simulation.GetFaceFactor(chunk, localVoxelIndex, VoxelFaces.PosX);
```

`GetBlockedFaces` and `GetPermeability` return the voxel's own value, without its neighbours'. `GetFaceFactor` returns
the factor of one face from both sides, in [0, 1]. It is 0 when either voxel is solid, when both are void, or when a
mask blocks the face. It is also 0 when the neighbour's chunk is not registered. It crosses chunk edges inside one
simulation, and it ignores portals and docks. A machine that reaches into the neighbouring tiles, such as a scrubber,
can use `k > 0` to find the tiles it can reach.

Only air voxels carry a mask or a permeability. Making a voxel solid or void removes its gas (see the next section) and
resets both values to `None` and 1. When the voxel turns back into air its faces are open, so send its mask and
permeability again, after the classification. The single-voxel setters throw `InvalidOperationException` on a solid or
void voxel and record nothing.

A change wakes the voxel's chunk, and the sleeping neighbour chunk across each changed face on the chunk edge. A
classification edit that turns a voxel between air, solid, and void wakes the same way. A move from one air room to
another wakes nothing. Numos applies each edit at once, between ticks, so the stages see it from the next tick on.

### Push gas out when a voxel turns solid

A shutter that closes over a room should not eat the air under it. Each classification setter has an overload that
takes a `GasDisplacement`, and `AtmosVoxelBoxEdit` has a `Displacement` property:

```csharp
// A shutter closes: its gas moves into the voxels around it.
simulation.SetVoxelClassification(chunk, 5, 4, 0, VoxelClassification.RoomSolid, GasDisplacement.Displace);

// A map edit: the gas is deleted.
simulation.SetVoxelClassification(chunk, 5, 4, 0, VoxelClassification.RoomSolid);
```

Close a door or shutter that covers several voxels with one call. The overload that takes a list of `AtmosCellRef`
gathers the gas of the whole set before it changes any voxel. With one call per voxel, a voxel pushes its gas into a
neighbour that a later call closes. A voxel whose open neighbours all closed earlier loses its gas:

```csharp
// A door two voxels wide closes as one edit.
simulation.SetVoxelClassification(
    [simulation.GetCellRef(chunk, 5), simulation.GetCellRef(chunk, 6)],
    VoxelClassification.RoomSolid,
    GasDisplacement.Displace);
```

`Delete` is the default of the box edit and of every setter but the list overload, which always takes a mode.
`Displace` acts only on a voxel that changes from air to solid. A voxel that turns void always loses its gas, because
void is a sink. A move between two air rooms keeps the gas.

With `Displace`, Numos pushes the gas into the first ring of voxels around the edit:

- The open neighbours share the gas, weighted by the face factor `k` of the faces they share with the edit. The gas
  arrives at the mean temperature of the gas it came from.
- A void neighbour takes its share, and that share is lost.
- Gas with no open neighbour is lost, as with `Delete`. This happens to a sealed pocket and to an edit that fills its
  whole room. It also happens when the only exit is a portal or a dock, because displacement does not cross explicit
  links.

The [technical documentation](atmospherics_technical_documentation.md#331-displacing-gas-when-air-turns-solid) gives
the exact rule.

The voxels that turn solid lose their chunk fields that clear on vacuum, such as Euler momentum and ignition state. The
receivers keep their own. Each chunk that receives gas wakes. A solver callback that makes a solid edit with `Displace`,
through a classification setter or `EditVoxelBox`, gets `InvalidOperationException`, and nothing changes. A solver
callback can make `Delete` edits.

The gas moves in one step. A door in a corridor one voxel wide gives its gas to two voxels, so each gains half a voxel
of gas. A large region next to a small rim raises the rim pressure much more. The transport stages spread the step on
the following ticks.

### Map Space Station 14 airtight data

SS14 stores airtightness per tile as an `AtmosDirection` mask on `Airtight` entities. Convert each direction bit to a
face. Do not cast, because the two enums use different bit values:

| `AtmosDirection` | `VoxelFaces` |
|------------------|--------------|
| `North`          | `PosY`       |
| `South`          | `NegY`       |
| `East`           | `PosX`       |
| `West`           | `NegX`       |

```csharp
static VoxelFaces ToVoxelFaces(AtmosDirection directions)
{
    var faces = VoxelFaces.None;
    if ((directions & AtmosDirection.North) != 0) faces |= VoxelFaces.PosY;
    if ((directions & AtmosDirection.South) != 0) faces |= VoxelFaces.NegY;
    if ((directions & AtmosDirection.East) != 0) faces |= VoxelFaces.PosX;
    if ((directions & AtmosDirection.West) != 0) faces |= VoxelFaces.NegX;
    return faces;
}
```

A diagonal wall blocks two cardinal directions, so it becomes two faces. Numos stores one mask per voxel and knows
nothing about entities. The host keeps the union of every airtight entity on a tile, applies each entity's rotation,
and sends the result when any of them changes.

A fully blocked tile has two forms in SS14, and each has its own Numos form:

- With `noAirWhenFullyAirBlocked` set, make the voxel `RoomSolid`.
- Without it, set the mask `All` on the air voxel. The voxel keeps its gas as a sealed pocket. Airlocks, holofans,
  foamed metal and tiny fans take this form.

SS14 deletes the gas of a `RoomSolid` tile. Pick the displacement by the cause of the change instead:

- A blocker that closes or appears during play passes `Displace`. This covers firelocks, shutters, blast doors, and
  material, secret and inflatable doors. It also covers walls, full windows and inflatable walls that are spawned or
  anchored in play, and force walls, mime walls and airtight flaps.
- Map load, a floor that is removed or turned into map atmosphere, and admin resets such as `fixgridatmos` pass
  `Delete`.

Numos has no `FixVacuum`. A solid voxel that turns back into air starts as vacuum, and flow from its neighbours refills
it. With `Displace` the gas that the door pushed out is still in the room, so the room keeps it across the cycle.

## Take room from the gas with occupied volume

A crate, a tank, or a piston can fill part of a voxel without making it solid. The gas then has less room, so its
pressure goes up or some of it has to leave. Five calls read and change the volume that gas fills in an air voxel:

```csharp
// A crate fills 40% of a voxel. The gas that no longer fits moves into the voxels around it.
float applied = simulation.ChangeVoxelGasVolume(chunk, 3, 4, 0, -0.4f * voxelVolume, GasVolumeMode.Displace);

// A piston squeezes the gas into half the voxel.
float reached = simulation.SetVoxelGasVolume(chunk, 5, 4, 0, 0.5f * voxelVolume, GasVolumeMode.Compress);

// The crate moves one voxel along x. The gas in the way goes into the voxel that it left.
float moved = simulation.MoveVoxelOccupiedVolume(chunk, 3, 4, 0, chunk, 4, 4, 0, 0.4f * voxelVolume);

// The crate leaves. The voxel gets back the room that the crate took and pulls gas from the voxels around it.
simulation.ResetVoxelGasVolume(chunk, 4, 4, 0, GasVolumeMode.Displace);

float gasVolume = simulation.GetVoxelGasVolume(chunk, 4, 4, 0);
```

Each call takes a `GasVolumeMode`, which says what happens to the gas when the voxel shrinks or grows:

- `Compress` keeps the gas, so a shrink heats it and a growth cools it. Use it for a pressure pulse or a piston.
- `Displace` pushes the gas that no longer fits into the first ring of voxels around it. A growth pulls gas back
  from that ring, so the voxel keeps its pressure and temperature. Use it for furniture that appears or goes away in
  play.
- `Delete` removes the gas that no longer fits. A growth keeps the gas, so the pressure falls and flow fills the voxel.
  Use it for map loads, so that loading a map does not push gas around.

A voxel always keeps `MinimumGasVolumeFraction` of `VoxelVolume` (0.1 by default) for its gas. A shrink stops there,
so `ChangeVoxelGasVolume` returns the change that it applied and the other two return the gas volume they reached.

`GetVoxelGasVolume` reads 0 for a solid voxel, which has no room for gas, and `VoxelVolume` for a void voxel.
`AtmosVoxelSnapshot.GasVolume`, `AtmosConfig.GetGasVolume` on a chunk snapshot, and the `Volume` and `GetSnapshot` of
the voxel's `IGasMixture` read the same. The mixture of a solid voxel has pressure 0, its writes throw, and the
removals and transfers out of it move nothing.

A `Displace` growth never takes more than a quarter of a neighbour's gas, and it takes nothing from a neighbour at a
lower pressure. A voxel that the ring cannot fill stays below the pressure of the room until flow fills it.

To move an object, call `MoveVoxelOccupiedVolume` each time it crosses into the next voxel. The gas that no longer fits
in the voxel it enters goes into the voxel it leaves, which gains the same room, so both keep their pressure and
temperature in still air. The call takes no mode, because a move always displaces. It moves no more than the host
occupies in the voxel the object leaves, and no more than the entered voxel can give before the floor. Use adjacent
voxels, because the move carries the gas with no flow between. An object larger than one voxel's room needs several
voxels, and each of them moves with its own call. Do not use a reset and a `Displace` shrink for a move, or else flow
refills the dips the reset leaves by compression and the air around the object heats and cools.

The calls throw `InvalidOperationException` inside a tick and on a solid or void voxel. They throw
`ArgumentOutOfRangeException` on a volume that is not finite, and the move also on a negative volume. A classification
edit to solid or void sets the occupied volume back to 0. Each change wakes the chunk. Euler flow skips a furnished room
at
rest as it skips an empty one. The
[technical documentation](atmospherics_technical_documentation.md#38-occupied-volume) gives the temperature and
pressure rules of each mode and the cost.

## Use standalone gas mixtures

A canister, a tank, or any other container that is not part of a chunk grid is a `GasMixture` in the world. Create it
from the world and dispose it when the entity that owns it goes away. A mixture that you never dispose stays in the
world until the world is disposed or a restore drops it. `GetVoxelGasMixture` gives the same `IGasMixture` calls on
one voxel, so gas moves between a canister and a room with one call:

```csharp
using GasMixture canister = simulation.World.CreateGasMixture(volume: 0.07f, temperature: 293.15f); // m³, K
canister.AddGas("Oxygen", moles: 2f, temperature: 293.15f);

IGasMixture voxel = simulation.GetVoxelGasMixture(chunk, x: 4, y: 3, z: 0);
float moved = canister.TransferTo(voxel, moles: 0.5f); // the moles that actually moved
using GasMixture sample = voxel.RemoveRatio(0.1f);     // a new mixture, which you dispose
```

Use `canister.SetMoles(amounts)` to set gas quantities in one operation, leaving the temperature and other gas
quantities unchanged. If an entry is incorrect or a new total overflows, the mixture stays the same. During recording,
the world records one mixture content operation if the call succeeds and the
list has at least one entry.

When you add or transfer gas to an empty mixture, it takes the incoming temperature. For gas with positive heat
capacity, Numos uses `DefaultTemperatureFallback` in place of zero kelvin. If the calculation gives a negative or
non-finite temperature, the call throws `InvalidOperationException` before it changes either mixture.

When you transfer, remove, or clone gas, the world checks the new mole totals, heat capacities, and pressures
before it changes either mixture or allocates a new one. If a value is NaN or infinity, the call throws
`InvalidOperationException`.

If the registry does not contain a gas ID from the source mixture, `Clone` can copy that gas only if the
destination page has its channel. If the channel is missing, `Clone` throws `ArgumentOutOfRangeException`
before it allocates a mixture.

A handle belongs to one world and stops working when a restore drops its mixture. Save `canister.Id` with the entity
that owns the canister. After a restore, a load, or a replay, call `world.TryGetGasMixture(id, out GasMixture? mixture)`
to get a new handle. `world.GetGasMixtureIds()` lists every live mixture, so a loader can also find mixtures it has no
id for. [Use standalone gas mixtures](deterministic_replay.md#use-standalone-gas-mixtures) covers what a recording
holds.

A standalone mixture uses one slot in a mixture page. `AtmosWorld.GasMixturePageSize` gives the number of slots in
each page. `world.GasMixturePageCount` counts all allocated pages. The count includes pages with no mixtures.

A mixture call waits for a running tick. A stage can call it on the tick thread, but not from a worker thread that the
stage starts, or the call deadlocks. Inside a tick, `CreateGasMixture`, `Remove`, `RemoveRatio`, `RemoveVolume`, and
`Clone` throw `InvalidOperationException`, because they create a mixture. A stage moves gas with `TransferTo` or
`TransferRatioTo` into a mixture that already exists. [Keep per-mixture data in a custom
solver](#keep-per-mixture-data-in-a-custom-solver) shows how a stage reads mixtures in bulk.

## Connect cells with portals and docks

Ordinary neighbors stay implicit Cartesian neighbors. A sparse explicit link connects cells that chunk coordinates
cannot infer, including cells in different simulations. Get a stable, value-only cell reference from each owner, then
create the portal:

```csharp
AtmosCellRef stationCell = station.GetCellRef(stationChunk, stationVoxelIndex);
AtmosCellRef shuttleCell = shuttle.GetCellRef(shuttleChunk, shuttleVoxelIndex);

AtmosPortalHandle portal = world.CreatePortal(stationCell, shuttleCell);
```

A link is as wide as one voxel face unless you say otherwise. The optional `areaFraction` argument sets the open area as
a fraction of a face, from 0 to 1. `ExplicitLinkDefinition.AreaFraction` does the same for docks and link batches. Gas
transport through the link scales with the fraction. Thermal conduction does not. Unset links follow
`GasTransportConfig.DefaultLinkAreaFraction`, under either transport model.

```csharp
// A hatch open to half of one voxel face.
AtmosPortalHandle hatch = world.CreatePortal(hallwayCell, maintenanceCell, areaFraction: 0.5f);
```

`CreatePortal`, `CreateDock`, and `CreateLinks` make the same kind of link, and a link has no direction. A dock is a
batch of corresponding surface-cell links that you remove as one unit:

```csharp
AtmosDockHandle dock = world.CreateDock(surfaceLinks);
// Later:
world.DestroyDock(dock);
```

Creation and removal wait in a queue. They take effect at the start of the next world tick, when `TopologyVersion`
advances. Numos accepts each pair of cells only once, so `CreatePortal(b, a)` after `CreatePortal(a, b)` throws
`ArgumentException`. After the removal takes effect, Numos rejects the stale handle. Removing a chunk or simulation
removes the link sets that use it. When a new link takes effect and neither endpoint belongs to a suspended grid,
Numos wakes each voxel endpoint's chunk.

`ExplicitLinkFlags.GasTransport` permits pressure flow, diffusion, and the thermal energy that gas carries.
`ThermalTransport` permits conductive heat transfer without gas movement. Combine them with `All` for an open
atmospheric connection.

The default `explicit-gas-transport` and `explicit-thermal-transport` stages handle available links with the
matching flag. Both stages are ordinary pipeline stages. `world.Solvers.SetEnabled` can turn either one off world-wide.
A link can
also carry a host-defined flag bit beyond `GasTransport` and `ThermalTransport`, so that only a host-registered
solver's selector picks it up. See
[Extending portal and dock transport](atmospherics_technical_documentation.md#extending-portal-and-dock-transport)
for the full pattern, including how to replace default transport entirely or per link.

### Link a canister to a voxel or another canister

A `GasMixture` has a `CellRef`, so a canister can take part in any link. It can end a portal, a dock edge, or an
edge in `CreateLinks`. The other end is a voxel or another mixture. A world with no simulation can still link
canisters to each other.

```csharp
// The host keeps the canister as long as the entity exists and disposes it when the entity is deleted.
GasMixture canister = world.CreateGasMixture(volume: 0.1f);
canister.AddGas("Oxygen", 40f, 293.15f);

// The valve opens at the next tick. Gas and heat then flow until the pressures match.
AtmosPortalHandle valve = world.CreatePortal(canister.CellRef, station.GetCellRef(stationChunk, stationVoxelIndex));
```

The canister keeps its own volume, so the pressure settles where both containers hold the same pressure. A 0.1 m³
canister next to a 1 m³ voxel ends with about a tenth as many moles as the voxel. To close the valve, call
`world.DestroyPortal(valve)`. Disposing the mixture destroys every link set that uses it, and the links leave the
solver at the next tick boundary. A `CellRef` kept after the mixture is disposed throws `ArgumentException`, also
after a new mixture is created.

Custom solvers see the mixture as an explicit neighbor of the voxel. The mixture has no chunk, so
`context.TryGetChunk` returns `false` for its reference. Use `context.GasMixtures.TryGetPage` to reach its data (see
"Keep per-mixture data in a custom solver").

## Use portals from a custom solver

A plain `world.Solvers.Register(...)` stage cannot see portals or docks. `context.Topology` is an empty view for it,
so `GetOwnedEdges()` returns nothing. To see explicit links, pass an `AtmosNeighborSelection` as `neighbors`. An
explicit edge can join cells in two different simulations, so the view covers the whole world, not one simulation.

```csharp
world.Solvers.Register(
    "game/fire-spread",
    context =>
    {
        foreach (AtmosNeighborEdge edge in context.Topology.GetOwnedEdges())
            ProcessFireEdge(edge.First, edge.Second);
    },
    new AtmosNeighborSelection(
        "game/fire-spread/v1",
        includeCartesian: true,
        static link => (link.Flags & ExplicitLinkFlags.GasTransport) != 0),
    after: NumosStages.EulerFlow);
```

Fire uses `includeCartesian: true` because it spreads through ordinary open doorways as well as portals. A solver
that acts only on portals and docks sets `includeCartesian: false`:

```csharp
world.Solvers.Register(
    "game/pressure-valve",
    context =>
    {
        foreach (AtmosNeighborEdge edge in context.Topology.GetOwnedEdges())
            ProcessValveEdge(edge.First, edge.Second);
    },
    new AtmosNeighborSelection(
        "game/pressure-valve/v1",
        includeCartesian: false, // no ordinary walls — this only ever acts on explicit links
        static link => (link.Flags & ExplicitLinkFlags.GasTransport) != 0));
```

With `includeCartesian: true`, `GetOwnedEdges()` walks all six directions of every voxel in participating chunks
to find the ordinary boundaries. With `false`, it visits only the sparse explicit edge list. Pick the one the stage
needs, because the wasted Cartesian walk is easy to miss until you profile.

`GetOwnedEdges()` returns a struct enumerable. A `foreach` over an explicit-only view allocates nothing, so a stage can
walk it on every run and does not need to cache the edges. Do not keep `context.Topology` or its edges between runs.
Read them again from the context on each run.

`GetOwnedEdges` visits each physical adjacency once, which suits conservative transfer. An explicit edge carries its
link's `AreaFraction`, or `null` when the link uses `GasTransportConfig.DefaultLinkAreaFraction`. A stencil solver can
instead acquire a chunk view once and call `GetNeighborCount` or `GetNeighbors` for each source cell. Both forms emit
Cartesian and selected explicit adjacency through the same solver code.

Numos calls the link selector when topology or solver registration changes, not on every tick. The selector must
therefore be a pure function of the link's flags and endpoints, and it cannot read per-tick state.

The topology view omits edges touching suspended grids, but it does not filter out solid or void endpoints. Direct
topology queries for a suspended grid throw `ArgumentException`. A solver that moves gas or heat must check the current
voxel classification before it touches an edge, as the built-in transport stages do.

A cell can carry any number of explicit links, unlike a Cartesian voxel's fixed six neighbors. A solver that mutates
gas or energy across links follows the shape of the built-in stages:

1. Compute every edge's request from one unchanged snapshot of the tick's starting state.
2. Cap everything that leaves one cell for one gas with a single shared limiter.
3. Commit the results.

Reading and writing one edge at a time lets edge order decide which edge drains a shared cell first. That breaks the
determinism guarantee. See [Writing a custom solver that touches
portals](atmospherics_technical_documentation.md#writing-a-custom-solver-that-touches-portals) for the full reasoning.

The topology view returns value-only cell references. `context.TryGetChunk(cell, out var chunk)` resolves one to a
chunk view, which reads the cell's gas. `context.TryGetTransferCell(cell, out var transferCell)` resolves one for a
transfer batch, and returns `false` for a solid or void voxel. A batch moves gas or heat between two cells in any
chunk, simulation, or mixture page. It keeps the caches current and wakes the chunks it changes (see "Move gas and
heat between cells with a transfer batch" below).

A world checkpoint holds the links and the simulations they join:

```csharp
AtmosWorldCheckpoint checkpoint = world.CaptureCheckpoint();
// mutate and tick the world
world.RestoreCheckpoint(checkpoint);
```

A stage passed to `Register` must already be registered when you restore, because the checkpoint does not store its
host delegate. [Deterministic replay](deterministic_replay.md) says what a checkpoint holds and what a restore does.

## Driving ticks from the game loop

Numos uses a fixed tick rate, 960 Hz by default. In a normal engine loop, pass the elapsed real time to the world. The
world keeps partial steps and processes complete ticks.

```csharp
void UpdateAtmospherics(float deltaSeconds)
{
    world.Update(deltaSeconds);
}
```

`AtmosWorld.Update` keeps at most a quarter second of elapsed time and discards the rest, so a long frame cannot stall
the solver without bound. When no stage is due on a tick, the world only advances time. For deterministic
step-by-step control, such as a test or a lockstep simulation, call `Tick()` instead. `Tick()` runs exactly one fixed
solver tick and does not use the elapsed-time accumulator. `AtmosSimulation.Update` and `AtmosSimulation.Tick` drive
that simulation's owning world. Use the world directly when it contains multiple simulations.

### Tick rate and stage intervals

The built-in stages do not all run every tick. Each stage has an interval, the number of ticks between its runs. The
defaults are set in runs per second. `euler-flow` runs 60 times a second (16 ticks at 960 Hz), the gas stages 20 times
(48 ticks), and the thermal stages 10 times (96 ticks). `vacuum-cleanup` counts as a gas stage. A frame at 30 TPS covers
32 ticks.

`euler-flow` substeps inside each run, so it follows fast gas at any interval. A host that wants the shortest reaction
time can call `world.Solvers.SetInterval(NumosStages.EulerFlow, 1)`, at a higher cost per simulated second (see
[the schedule](atmospherics_technical_documentation.md#schedule-and-delta-time)).

A stage reads `AtmosWorldSolverContext.DeltaTime` to learn how much atmospheric time its run covers. That is the time
since the stage last ran, in seconds. `ElapsedTicks` is the same gap in ticks, and `Interval` is the scheduled tick
count. The two can differ on the first run after `SetInterval`. `world.SimulatedTime` is the total simulated seconds,
and `world.TickRate` is the rate.

```csharp
var world = new AtmosWorld(config, NumosLayouts.Euler, tickRate: 240); // multiple of 20, from 20 to 100000

world.Solvers.SetInterval(NumosStages.Thermodynamics, 8);
world.Solvers.SetInterval(NumosStages.ThermalBoundary, 8); // a producer and its consumer share an interval

double seconds = world.SimulatedTime;
```

The thermal stages scale `ThermalConfig.ThermalConductance` and `ThermalConfig.CondensationRateFactor` by the time since
their last run. Both values are defined per tenth of a second, the default thermal interval. A longer interval is a
coarser step of the same physics.

The tick rate is fixed when the world is created. A checkpoint restore adopts the checkpoint's rate. The rate is a
multiple of 20 so that stage rates of 10 and 20 runs per second get whole tick intervals.

A producer and its consumer must share an interval, because they pass data within one tick. The pairs are `advection`
with `boundary-flow`, and `thermodynamics` with `thermal-boundary`. Each consumer names its producer in
`SharesIntervalWith`, and the workbench warns when the intervals differ. Numos does not check this.

A custom stage with no declared rate runs every tick, 48 times as often as a 20 Hz stage at 960 Hz. Scale its rates by
`DeltaTime`. Declare `RunsPerSecond = 20` in `[AtmosSolver]`, or pass `interval: 48` to `Register`.

`SetInterval` and `Add<T>` work while recording. `Register` takes an `interval` argument, but the world rejects it while
it records.

Tests that count ticks should pin the rate, as the Numos tests do with a rate of 20.

Decide which system owns an `AtmosSimulation`'s lifecycle and update order before other systems call into it. Numos
parallelizes work inside the simulation. The engine integration must still present one coherent sequence of topology
changes, gas injections, and ticks.

### Choosing the transport model

A new world runs the compressible Euler solver. One `euler-flow` stage moves gas within and between chunks, carries
per-voxel momentum, and substeps inside each run as often as the local sound speed demands. Its settings
live in an `EulerFlowConfig` entry of `AtmosConfig.SolverConfigurations` (see
[Solver configurations](#solver-configurations)), and
`simulation.GetLastFlowDiagnostics()` reports what the latest run cost:

```csharp
using Numos.Solvers.Euler;

simulation.Tick();
AtmosFlowDiagnostics flow = simulation.GetLastFlowDiagnostics();
if (flow.SubstepCapEngaged)
    Log($"flow fell behind: {flow.Substeps} substeps covered {flow.SimulatedSeconds:F4} s of the run");
if (flow.ClampedVelocityCount + flow.NegativeMolesCount + flow.NegativeInternalEnergyCount + flow.NonFiniteCellCount > 0)
    Log("the Euler stage had to repair a cell on its latest run");
```

By default, the fastest signal sets the step for the simulation. With acoustic scaling, the diagnostics report the
largest batch step count and the shortest time advanced by any batch. At 960 Hz, a default 16-tick run with room air
takes about 12 substeps. When `MaxSubstepsPerSecond` cuts a run short,
`SubstepCapEngaged` is set and `SimulatedSeconds` is less than the run's span. The gas then falls behind the rest of the
world. The four counters indicate bugs and are normally zero. The diagnostics keep their values on the ticks between
runs. They read all zeros before the first run, under the legacy model, after a restore, and after a configuration
change.

For truly distinct closed grids with no intended Cartesian connection, put each grid in its own `AtmosSimulation`
within the world to give each its own CFL step and flow diagnostics. Portals and docks use separate transport stages
and do not replace Euler faces. Different step sizes, sweep order, and cap engagement can change transients.

The older pressure-relaxation stages (`advection` and `boundary-flow`) are `AtmosTransportModel.Legacy`, and
`NumosLayouts.Legacy` holds them. Vacuum cleanup is its own stage in both layouts, so a host can move, disable, or
replace it. The [stage table](atmospherics_technical_documentation.md#42-the-default-stage-order-and-schedule) lists
the stages of each layout.

Pick the layout when you construct the world or simulation. `ResetToLayout` switches a world that is not recording:

```csharp
using var world = new AtmosWorld(config, NumosLayouts.Legacy);
using var standalone = new AtmosSimulation(config, 16, 16, 16, NumosLayouts.Legacy);
// Later, on a world that is not recording:
world.Solvers.ResetToLayout(NumosLayouts.Euler);
```

`SetLayout` also works while recording, and records the change as one operation. It takes every stage in order with
its enabled flag. A catalog name that the world does not hold is created,
and a catalog stage that the list omits is dropped. The built-in stages are catalog stages. Every stage that the host
registered with `Register` must appear. `SetLayout` does not pair stages, so a legacy list names `advection` and
`boundary-flow` itself. `NumosLayouts.ConvertTransportModel` adds or drops the two together.

An entry without an interval keeps the interval of a stage that the world holds. To put a stage back on its declared
rate, pass `world.Solvers.GetDefaultInterval(name)` as the interval.

`RestoreCheckpoint` installs the checkpoint's layout, so a legacy archive restores into a world that started on Euler.
Only the host stages have to match.

After a switch to legacy, the reported velocity is the stored Euler momentum divided by the mass that remains, because
the legacy stages do not move momentum. A switch back to Euler resumes from the same values. The
[technical documentation](atmospherics_technical_documentation.md#5-moving-gas-with-the-euler-model) covers how the
two models differ.

## Registering gases and adding them to voxels

Register each gas before you inject it. Then use its exact, case-sensitive name. A new `AtmosConfig` has an empty gas
registry, and Numos does not reserve ID 0 for a built-in gas. The application chooses the gases and their physical
properties.

This example adds oxygen to the running simulation's configuration and injects it into a voxel. Amounts are in moles
and temperatures are in kelvins.

```csharp
var config = new AtmosConfig(simulation.Config);
int oxygen = config.GasRegistry.Count;
config.GasRegistry.Add(new GasProperties
{
    Name = "Oxygen",
    MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume
});
config.GasRegistry.SetComponent(oxygen, new GasTransportProperties { DiffusionCoefficient = 0.02f });
simulation.SetAtmosConfig(config);

simulation.AddGasToVoxel(
    chunk,
    x: 8,
    y: 8,
    z: 0,
    gasName: "Oxygen",
    moles: 500f,
    temperature: 293.15f);
```

`AddGasToVoxel` adds gas with its internal energy, as if the gas appeared in the voxel at the given temperature. A vent
pushes gas in and also does flow work, so call `VentGasToVoxel` for vents and other pressurized sources. It takes the
same arguments, and its XML doc gives the temperature the voxel reaches.

For initial setup, populate an `AtmosConfig` and pass it to the simulation constructor. Later changes to the builder
apply only after `SetAtmosConfig`, because the simulation keeps an immutable copy.

`GasMixture` and `IGasMixture` also accept names in `GetMoles`, `SetMoles`, `AdjustMoles`, and `AddGas`. Unknown names
throw `KeyNotFoundException`. The numeric overloads throw `ArgumentOutOfRangeException` for negative or unregistered
IDs, before they change gas state. Prefer names in application code. Numeric IDs depend on registration order, and they
remain useful for snapshots, replay, and solver storage.

A registered gas can use the configured heat-capacity fallback if you leave its heat capacity unset. The fallback does
not make an unregistered ID valid for injection.

`GasProperties` holds only what the engine needs: the name, heat capacity, molar mass, and a reserved liquid ID. The
Numos stages read the rest from two gas components in `Numos.Solvers`, `GasTransportProperties` and `GasPhaseChange`
(see the next section). A gas without `GasTransportProperties` does not diffuse, and a gas without `GasPhaseChange`
never condenses. The
[technical documentation](atmospherics_technical_documentation.md#35-gas-properties-registry) lists the fields and
their rules.

### Attach your own data to a gas

A gas component is typed data that a mod attaches to a gas, such as how strongly the gas absorbs radiation. Use one
when the data belongs to a gas. A solver configuration can also hold a table keyed by gas name, but that table does
not follow a gas that the host renames or removes.

Declare the component as a `partial record struct` with `[GasComponent]` and a namespaced key. Mark each member
`[NumosSerialize]`:

```csharp
using Numos.CoreSim.State;

[GasComponent("my-mod/radiation")]
public partial record struct RadiationGas
{
    [NumosSerialize] public float AbsorptionCoefficient; // per metre
}
```

A member holds a primitive, an enum, a quantity alias, a string, or `Int3`, or a nullable one of those. Arrays,
collections, nested state types, and gas references fail the build (`NUMOSSTATE047`). Every copy of a configuration
shares the component, so a mutable member could change a configuration that a world already runs with. Treat the key
like a save-format name, as for solver configurations.

Attach the component through the registry of an editable configuration. Then apply the configuration:

```csharp
var config = new AtmosConfig(world.Config);
int plasma = config.GasRegistry.GasIdToIndex("Plasma");
config.GasRegistry.SetComponent(plasma, new RadiationGas { AbsorptionCoefficient = 0.3f });
world.SetAtmosConfig(config);
```

A gas holds at most one component per key. `SetComponent` replaces it, and `RemoveComponent<T>` removes it.
`RemoveComponent(gasId, key)` removes it by key, for a tool that lists components by key. `Replace` keeps the components
of a gas, and `RemoveAt` removes them with the gas. Numos stores each component as given and does not validate it.

A solver reads a column from the configuration snapshot. A read is an array lookup:

```csharp
GasComponentColumn<RadiationGas> radiation = context.Config.GetGasComponents<RadiationGas>();
for (int gasId = 0; gasId < context.Config.GasPropertyCount; gasId++)
{
    if (radiation.TryGet(gasId, out RadiationGas gas))
        absorption += gas.AbsorptionCoefficient * moles[gasId];
}
```

A gas without the component is absent from the column. Decide what that means in your solver. Validate the values when
you build a table from the column. Cache that table for the snapshot it came from (see "Caching data derived from the
configuration"). `IGasRegistry.TryGetComponent<T>` and `GetComponents` read one gas at a time, for tools.

Copy a registry with `new GasRegistry(source)`. A loop that adds each `GasProperties` of another registry leaves the
components behind. `.numos` files carry the components, and loading one needs the component type registered (see
[Register assemblies at startup](#register-assemblies-at-startup)). When two assemblies claim one key, the load throws
`InvalidOperationException` until you call `NumosReplayReadOptions.GasComponents.Register<T>()` for the type to load.

### Gas reactions and ignition

To load reaction definitions and their gases from YAML, see [gas catalogs](gas_catalog.md).

The `gas-reactions` stage lives in `Numos.Solvers`, with its configuration types in `Numos.Solvers.GasReactions`. Add a
`GasReactionConfig` of `LinearGasReaction` and `StandardGasReaction` definitions to `AtmosConfig.SolverConfigurations`.
A reaction created with `requiresIgnition: true` also burns inside a flame, at the flame temperature, when that is
faster than the bulk rate. A cold mixture that is too slow to react on average needs a source to start a flame. The same
configuration holds the flame settings (`FlameSpeedScale`, `MinimumFlameSpeed`, `IgnitionTransferEnabled`,
`TransferSeedFraction`) and the `DefaultThermalConductivity` for gases without one. The copy constructor,
`new GasReactionConfig(current) { FlameSpeedScale = 2f }`, changes one setting and keeps the reactions.

```csharp
using Numos.Solvers.GasReactions;

config.SolverConfigurations.Add(new GasReactionConfig(standardReactions: [hydrogenFire]));
simulation.SetAtmosConfig(config);

// A spark: 0.01 cubic metres at 1500 K, for the next gas-reactions pass.
simulation.IgniteVoxel(chunk, voxel, temperature: 1500f, volume: 0.01f);
```

Use `canister.Ignite(temperature: 1500f, volume: 0.01f)` to ignite a standalone mixture.
If you add two or more sources before the next reaction pass, the mixture keeps the highest temperature and the
largest volume. The stage clears the source when it processes the mixture. Call `Ignite` before each pass to model
a continuous source.

`IgniteVoxel` is an extension method. It wakes the chunk, and the source lasts one gas-reactions pass, so a torch
calls it before every pass. The stage keeps each voxel's flame fraction and flame temperature in the `ReactionIgnition`
chunk
component. Host code
reads them with `simulation.TryGetChunkField(chunk, ReactionIgnition.Fields.Percent, out var percents)`. A chunk that
goes to sleep and a voxel that turns to vacuum lose their flame state.

## Chunk data fields

Custom solvers usually need state of their own, such as fire exposure per voxel or a burn counter per chunk. Declare it
as a chunk component, a `partial struct` whose fields describe the storage. The source generator in `Numos.API`
registers one chunk field per struct field and adds accessors to the chunk view that the solver receives each tick:

```csharp
using Numos.API;
using Numos.CoreSim.State;

[ChunkComponent("my-mod/fire", ClearOnVacuum = true)]
public partial struct Fire
{
    [NumosSerialize] public float Exposure;          // per voxel, saved
    [NumosSerialize, PerChunk] public int BurnCount; // one value per chunk, saved
    [NumosScratch] public float Heat;                // per voxel, zeroed after a restore, never saved
}

[AtmosSolver("my-mod/fire", After = NumosStages.Thermodynamics, RunsPerSecond = 20)]
public sealed partial class FireSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (AtmosSimulation simulation in context.Simulations)
        {
            foreach (AtmosSolverChunk chunk in context.Chunks(simulation))
            {
                Fire.View fire = chunk.GetFire();
                for (int voxel = 0; voxel < fire.Exposure.Length; voxel++)
                    fire.Exposure[voxel] += fire.Heat[voxel];

                fire.BurnCount[0]++;
            }
        }
    }
}

world.Solvers.Add<FireSolver>();
```

The struct is a schema. Numos never stores a `Fire`. Each field is its own array in each chunk, keyed
`{component key}/{field name}`, so `Exposure` above is `my-mod/fire/Exposure`. Solver loops therefore keep the
structure-of-arrays layout. `GetFire()` returns a `Fire.View`, a `ref struct` with one live `Span<T>` per field.
Writes through it go straight to the chunk's storage.

A per-voxel span has one element per voxel of the chunk, in x-fastest order. The local voxel index that
`AtmosCellRef.LocalVoxelIndex` and the `localVoxelIndex` parameters use is the same index:
`index = x + y * width + z * width * height`, with the sizes from `chunk.Dimensions`. Going back, `x = index % width`,
`y = index / width % height`, and `z = index / (width * height)`. In a solver, `AtmosSolverChunk.GetVoxelIndex` and
`GetVoxelPosition` do both conversions and throw `ArgumentOutOfRangeException` for a voxel outside the chunk. The voxel
edits on `AtmosSimulation`, such as `SetVoxelTemperature` and `AddGasToVoxel`, also have an overload that takes `x`,
`y`, and `z`. `FlatArray<T>.GetIndex` and `GetPosition` in `Numos.Collections` use the same order.

A `[NumosSerialize]` field is saved: checkpoints, state hashes, and `.numos` files hold it, so it must have a primitive
or enum type. Checkpoints store its key, so treat the component key like a save-format name, with your mod as the
prefix. `[NumosSerialize("OldName")]` keeps the old key after a rename.

A `[NumosScratch]` field starts zeroed after every restore. Use it only for data a solver rebuilds every tick. Its type
can be any unmanaged type.

Every field needs one of the two marks. An unmarked field is a build warning (`NUMOSCOMPONENT004`) and gets no storage.

`[PerChunk]` gives a field one value per chunk instead of one per voxel. `[PerChunk(Length = 4)]` gives it four.
`ClearOnSleep = true` resets every field of the component when the chunk goes to sleep. `ClearOnWake = true` resets
them on every wake, also of an awake chunk by a host write. `ClearOnVacuum = true` resets a voxel's element when any
of these happens:

- The voxel becomes vacuum.
- A mixture write leaves the voxel or the `GasMixture` without gas. A temperature or volume write to an empty one
  counts.
- An `EditVoxelBox` edit with `ClearGas = true` covers the voxel, even when the same edit adds gas back.

A per-chunk field ignores these single-voxel events and resets only when the whole chunk becomes vacuum.

`chunk.GetFire()` creates the storage of every field the chunk lacks. For a saved field, that adds an array to the next
checkpoint and changes the state hash.

To look without creating anything, call `chunk.TryGetFire(out Fire.View fire)`. It returns `false` when the chunk has
no storage for the first declared saved field, here `Exposure`. A restore keeps saved storage, so the answer after a
restore matches the live run.

A component with only scratch fields stays present through a restore, and its fields start at zero again. For such a
component, `TryGetFire` can allocate, because it creates any scratch storage the chunk lacks.

`chunk.HasFire` gives the same answer as `TryGetFire` without the view. To visit only the chunks that have the
component, enumerate `WithFire()`:

```csharp
foreach (var (chunk, fire) in context.Chunks(simulation).WithFire())
    fire.BurnCount[0]++;
```

Mixture pages have `GetFire()`, `TryGetFire`, and `HasFire` too. `AccessorName = "Burn"` renames them all to
`GetBurn()`, `TryGetBurn`, `HasBurn`, and `WithBurn()`.

`Fire.Fields` holds the registered `ChunkField<T>` of each field. Host code uses them to change a saved field between
ticks with `SetChunkData`, `WriteChunkData`, or `FillChunkData` on `AtmosSimulation`:

```csharp
simulation.SetChunkData(chunk, Fire.Fields.BurnCount, 0, 5);
simulation.FillChunkData(new Int3(0, 0, 0), new Int3(15, 15, 0), Fire.Fields.Exposure, 0f);
```

The calls accept only saved fields, because a restore clears a transient one. `FillChunkData` takes a box in global
voxel coordinates, like `EditVoxelBox`, and works on per-voxel fields only. A write does not wake a sleeping chunk.
Read the field back with `simulation.TryGetChunkField`.

A write through `simulation.Dangerous().GetChunkField` is not recorded, so a replay misses it. Each `GetChunkField`
call for a saved field advances the chunk's revision, so get the array again for each batch of writes, or else a
renderer misses them.

### Register one field by hand

A field that stands alone can skip the component and register with `ChunkField<T>.Register`. Each key holds a slot
for the life of the process, so store the result in a `static readonly` field:

```csharp
using Numos.API;
using Numos.Collections;

public static class FireData
{
    public static readonly ChunkField<float> Exposure =
        ChunkField<float>.Register("my-mod/fire/exposure", rollback: true);

    public static readonly ChunkField<int> BurnCount =
        ChunkField<int>.Register("my-mod/fire/burn-count", rollback: true, length: 1);
}

// In a stage:
FlatArray<float> exposure = chunk.Get(FireData.Exposure); // one value per voxel
chunk.Get(FireData.BurnCount)[0]++;                       // length 1: one value per chunk
```

`rollback: true` makes a saved field, and the default makes a transient one. `length`, `clearOnSleep`, `clearOnWake`,
and `clearOnVacuum` work as `[PerChunk]` and the component settings do. A saved field can have any unmanaged element
type here, but only a primitive or enum fits in a `.numos` file.

`chunk.TryGet(field, out var values)` reads a single field without creating it, and `chunk.Has(field)` answers
without the view. Both work on component fields too, such as `Fire.Fields.Exposure`. A component field and a
registered field with the same key and definition are the same field.

### Load replay files that hold your fields

Saved fields of primitive or enum element type also go in `.numos` replay files. Loading one needs the field
registered first. A saved field of struct type works for in-memory rollback, but a `.numos` file cannot hold it. [Load
a file that holds your types](deterministic_replay.md#load-a-file-that-holds-your-types) gives the calls to make before
the load and the errors a missing key throws.

The accessors are C# 14 extension members. A project pinned to an older `LangVersion` gets a compile error. The
[technical documentation](atmospherics_technical_documentation.md#123-per-chunk-solver-state-with-chunkfieldt) covers
keys, allocation, the generator's diagnostics, and the hand-written `ChunkField<T>.Register` equivalent.

### Read gas from a stage

A chunk view shows the chunk's own state as live read-only spans, such as `Temperature`, `Pressure`, and
`Moles(gasId)`. Reads are always allowed during a stage. Get the span once before the voxel loop. An empty span
means the chunk has no column for the gas.

A chunk keeps its columns in the order it created them, even when a column contains only zeros. Two chunks can
order the same gases differently. `ColumnOf(gasId)` looks up a gas in the chunk's index and returns -1 if the gas
has no column. `ColumnMoles(column)` reads a column directly.

`ActiveAirIndices` lists every voxel that is neither solid nor void, in ascending order. The range calls of a
chunk writer take positions in this list.

`ResolveNeighbors(position, indices, kinds)` finds the in-chunk neighbors of a voxel. It fills the slots in the order
of `NeighborDirections` (-X, +X, -Y, +Y, -Z, +Z), which is the order the built-in stages sum in. Each slot is an
`AtmosVoxelNeighborKind`: `Blocked`, `Air`, or `Void`. A direction that leaves the chunk reads `Blocked`, and so does
a face that a mask blocks. `IsBoundary(position)` tells you which voxels can have a neighbor in another chunk.

`HasRestrictedFaces` says whether any voxel of the chunk has a blocked face or a permeability below 1. When it is
false, every face between two air voxels of the chunk is fully open, so a stage can skip the face data.
`GetFaceFactor(voxel, slot)` returns the factor of one face inside the chunk, and the overload that takes the
neighbour chunk covers a face on the chunk edge. Built-in stages scale gas transport by that factor.

`Version` changes on every write to the chunk's gas or temperature, so a stage can key a cache of the chunk's state on
it. `AirTopologyVersion` changes when the classification, the blocked faces, the permeability, or the active-air list
changes. Momentum is the `EulerMomentum` chunk component, so a stage reads and writes it like any other chunk field.

### Commit gas and heat with a chunk writer

A stage changes gas and temperature only through a chunk writer or a transfer batch (see the next section). A writer
stores the moles and the temperature, and it rebuilds the heat capacity, the pressure, and the vacuum flag in the same
call. A later read in the same stage sees the new state.

A writer has three steps:

1. `chunk.BeginWrite(gasIds)` opens the writer. It creates a column for each listed gas that the chunk does not have
   yet, in list order. Pass `[]` when every gas you write already has a column.
2. Commit calls change the voxels. Each call writes its voxels before it returns.
3. `writer.Complete()` closes the writer. When any voxel was written, the chunk's revision advances once.

Pick the commit call by what happened to the gas:

| What happened                                             | Call                                        | Energy argument                            |
|-----------------------------------------------------------|---------------------------------------------|--------------------------------------------|
| Gas arrived or left: diffusion, a scrubber, a burn        | `Apply` on a range, `ApplyVoxel` on a voxel | `ΔE′`, relative to the voxel's temperature |
| Gases reacted inside the voxel                            | `React`                                     | the reaction heat `Q`                      |
| Heat moved and the moles stayed                           | `ApplyHeat`                                 | the heat                                   |
| The stage computed the whole new state in its own buffers | `SetState`                                  | the internal energy `U`                    |
| The voxel must hold no gas                                | `ClearToVacuum`                             | none                                       |

Every energy is in joules, as a `double`. The `FireMod` example ([examples/FireSolver](../examples/FireSolver)) is the
reference for a small stage. A burn there consumes `n` moles of oxidizer and releases `n · ΔH` of heat, in one call:

```csharp
AtmosChunkWriter writer = chunk.BeginWrite([]);
writer.ApplyVoxel(voxel, oxidizerId, -consumed, consumed * (double)HeatOfCombustion);
writer.Complete();
```

The oxidizer leaves at the voxel's temperature and takes its own sensible heat with it. The heat of combustion stays.
The writer computes the new heat capacity, and from it the temperature and the pressure.

A range call commits the voxels at active-air positions `[firstActive, endActive)`. This stage scrubs 1% of the carbon
dioxide from every awake chunk on each run:

```csharp
world.Solvers.Register("my-mod/scrubber", context =>
{
    foreach (AtmosSimulation simulation in context.Simulations)
    {
        foreach (AtmosSolverChunk chunk in context.Chunks(simulation))
        {
            int column = chunk.ColumnOf(carbonDioxideId);
            if (!chunk.IsAwake || column < 0)
                continue;

            AtmosChunkWriter writer = chunk.BeginWrite([]);
            ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
            ReadOnlySpan<float> moles = chunk.ColumnMoles(column);
            int stride = chunk.ColumnCount;
            float[] deltas = new float[activeAir.Length * stride];
            double[] energy = new double[activeAir.Length];
            for (int position = 0; position < activeAir.Length; position++)
                deltas[position * stride + column] = -0.01f * moles[activeAir[position]];

            writer.Apply(0, activeAir.Length, GasRows.Interleaved(deltas, stride, GasKey.Column), energy);
            writer.Complete();
        }
    }
}, interval: 48);
```

The scrubbed gas leaves at the voxel's temperature, so `energy` stays zero. `Apply` reads `deltas` in place, one run of
`stride` values per active-air position, keyed by column. Read `ColumnCount` after `BeginWrite`, because `BeginWrite`
can add columns. A real stage keeps the two buffers between runs instead of allocating them for each chunk.

Workers can commit disjoint ranges of one writer at the same time. The writer is a handle, so a `struct` action can
capture it. `GasRows` is a `ref struct`, so build it inside the item:

```csharp
readonly struct ScrubRange(AtmosChunkWriter writer, float[] deltas, double[] energy, int stride, int size)
    : IAtmosParallelAction
{
    public void Invoke(int index)
    {
        int first = index * size;
        int end = Math.Min(first + size, energy.Length);
        writer.Apply(first, end, GasRows.Interleaved(deltas, stride, GasKey.Column), energy);
    }
}

int size = 1024; // active-air positions per item
AtmosParallel.Run((energy.Length + size - 1) / size, new ScrubRange(writer, deltas, energy, stride, size));
writer.Complete();
```

Call `Complete()` once, after the last range call has returned on every worker. A chunk has one open writer at a
time. A stage must complete every writer it opens, or the pipeline throws after the stage returns. Numos does not
record the writes, so your stage must give the same result when replay runs it again. Do not read clocks or unseeded
random numbers.

#### What each call takes

The [technical documentation](atmospherics_technical_documentation.md#the-commit-rule) gives the arithmetic of each
call and the values it repairs.

`Apply` takes a mole change per column and an energy `ΔE′` per active-air position. `ΔE′` is relative to the voxel's
own temperature `T`. Gas that arrives at `T_in` brings `Δn · Cv · (T_in − T)`. Gas that leaves goes at `T`, so it
brings nothing.

`ApplyVoxel(voxel, deltaByColumn, ΔE′)` commits one voxel like `Apply`, and `ApplyVoxel(voxel, gasId, Δn, ΔE′)`
changes one gas. Use them for changes scattered over a chunk, such as its faces. Each call adds its counts to the
writer's totals with an interlocked add, so a loop over most of the chunk is cheaper as one range call.

`React` takes a mole change per gas and the reaction heat `Q` per active-air position. Use it when gas is consumed in
the voxel, because a consumed gas leaves its sensible heat behind, and `Apply` cannot express that unless you know `Cv`
and `T`. `GasRows.Interleaved(deltas, stride, GasKey.GasId)` keys each run by gas ID, so a run can hold every
registered gas. The writer does not read a key that the chunk has no column for, so list each produced gas in
`BeginWrite`.

`ApplyHeat` takes the heat each voxel gains, indexed by voxel. A vacuum voxel drops the heat.

`SetState` takes the new moles as voxel-indexed rows and an internal energy `U` per voxel at a 0 K reference.
`GasRows.Columns(rows, GasKey.GasId)` keys the rows by gas ID. The writer does not read a gas-ID row for a gas that the
chunk has no column for. List such a gas in `BeginWrite` when its row holds any gas.

`ClearToVacuum(voxel)` empties one voxel, whatever it held. It never wakes a sleeping chunk. A stage that replaces
`vacuum-cleanup` empties voxels this way (see "Sleep and wake from a stage").

`ChangeGasVolume(voxel, change)` takes room from the gas, or gives it back, for something the stage owns, such as
liquid. It always uses `Compress`, so the gas keeps its moles and heats up. Gas that must leave goes later, through flow
or through the stage's own transfer batch after `Complete()`. The stage's share is apart from the host's (see "Take
room from the gas with occupied volume"), so `ResetVoxelGasVolume` leaves it. Do not run any other call of the same
writer at the same time as `ChangeGasVolume`. The call can switch the chunk between the configured coefficient and the
per-voxel one, so read `GasVolume` and `PressurePerMoleKelvin` again after it.

A mixture page from `context.GasMixtures` has the same writer, from `page.BeginWrite(gasIds)`. Its active-air list
holds the allocated cells, and each cell's pressure comes from the cell's own volume. A page writer supports the range
`Apply` and `React` only. A page has no `ColumnOf`, so find a column with `GetColumnGasId`, or key `React` by gas ID. A
page never sleeps, so its `Complete()` only advances the revision.

### Move gas and heat between cells with a transfer batch

A chunk writer changes one chunk. Gas that moves between two cells changes two, and they can be in different chunks,
simulations, or mixture pages. A transfer batch handles that case. Each record names both cells, so the gas one cell
loses is the gas the other gets, and Numos moves the heat that the gas carries.

This stage runs a set of pumps between arbitrary cells, such as a portal endpoint and a canister:

```csharp
world.Solvers.Register("my-mod/pumps", context =>
{
    AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
    foreach (Pump pump in pumps)
    {
        if (context.TryGetTransferCell(pump.Inlet, out AtmosTransferCell inlet) &&
            context.TryGetTransferCell(pump.Outlet, out AtmosTransferCell outlet))
        {
            transfers.Move(inlet, outlet, oxygenId, pump.MolesPerSecond * context.DeltaTime);
        }
    }

    AtmosCommitDiagnostics result = transfers.Apply();
});
```

A batch takes these records:

- `Move(from, to, gasId, moles)` moves gas from one cell to another.
- `Move(from, to, moles)` takes a span of amounts indexed by gas ID. It appends one `Move` per gas, in gas ID order,
  but checks the batch and the cells once. Use it when a stage moves many gases between the same two cells.
- `Vent(from, gasId, moles)` removes gas from the world, for example into space.
- `Conduct(from, to, heat)` moves heat. A negative heat flows the other way.

`context.TryGetTransferCell` resolves an `AtmosCellRef`, such as a link endpoint or `mixture.CellRef`. It returns
`false` for a solid or void voxel, a missing chunk, and a disposed mixture. `new AtmosTransferCell(chunk, voxel)` and
`new AtmosTransferCell(page, cell)` make a cell from a view.

Gas arrives at its source cell's validated temperature. The batch reads it when a record takes from the cell. No commit
may change a debited cell before `Apply`, so every record of a cell reads the same value. Gas that leaves goes at the
cell's own temperature, so a source keeps its temperature. A cell that only conducts keeps its moles, and its
temperature uses its cached heat capacity.

#### Append from many threads with lanes

The result does not depend on the thread that appended a record or on the worker count, so replay gives the same
result. For parallel work, open one lane per source chunk on the callback thread. Then let the workers append to the
lanes. Every record of a lane takes from the lane's source, so a lane names its source voxel by index. One thread at a
time appends to a lane.

```csharp
AtmosSolverChunks chunks = context.Chunks(simulation);
AtmosTransferBatch transfers = context.BeginTransfers(AtmosOverdraw.Share);
var lanes = new AtmosTransferLane[chunks.Count];
for (int index = 0; index < chunks.Count; index++)
    lanes[index] = transfers.Lane(chunks[index]);

Parallel.For(0, chunks.Count, index => FindLeaks(chunks[index], lanes[index]));
transfers.Apply();
```

A batch with a lane takes no direct `Move` or `Vent`, so every debit of a cell sits in one lane.

#### When the debits ask for more than a cell holds

Two records can each compute their amount from the same moles, so together they can ask for more than the cell holds.
`Apply` sums each cell's debits of a gas before it writes anything. When the sum is larger than the stored amount,
every debit of that cell and gas becomes `n · held / requested`, rounded toward zero. No cell goes below zero, and
mass stays conserved. `result.DebitsScaled` and `result.SmallestScale` report the scaling.

The overdraw mode says whether a scale is a bug:

- `AtmosOverdraw.Fail`, the default, is for amounts that you computed from what the cell holds. With checked commits
  on, a scale below 1 − 2⁻¹⁹ throws, because rounding cannot explain it.
- `AtmosOverdraw.Share` is for requests that share what a cell holds, such as the pumps above. It never throws.

#### Rules for using a batch

- Open one batch at a time, on the callback thread and outside an `AtmosParallel.Run` item. Apply it before the stage
  returns, or the pipeline throws.
- `Apply` reads each cell's moles when it starts. Do not commit to a debited cell between `BeginTransfers` and
  `Apply`.
- `Apply` throws when a chunk writer is open on a chunk or page that the batch changes.
- A changed chunk advances its revision once. To learn whether the batch wrote a chunk, compare `chunk.Version` before
  and after `Apply`. Do not call `chunk.MarkChanged()` between the two reads, or every chunk looks written.

### Sleep and wake from a stage

A stage decides when a chunk may sleep, but Numos applies the decision. `chunk.RequestSleep()` asks for sleep, and Numos
puts the chunk to sleep when the stage returns. The chunk stays awake for the rest of the stage, so a later pass of the
same stage can still write it. Any worker can call it. `chunk.Wake()` wakes a sleeping chunk at once, and
`chunk.QueueWake()` queues the wake. Both cancel a sleep request of the same stage.

Writes wake chunks too. A writer's `Complete()` or a batch's `Apply()` wakes a sleeping chunk when a commit changed a
stored amount or temperature. The same test cancels a sleep request of the running stage, so a stage that decides sleep
and then writes the chunk leaves it awake. `ApplyHeat`, transfer `Conduct` records, and `ClearToVacuum` never wake a
chunk. If heat woke chunks, two chunks with a temperature difference across their face would keep waking each other.
The [technical documentation](atmospherics_technical_documentation.md#revisions-wakes-and-the-sleep-stamp) gives the
exact wake test.

A commit's wake and `QueueWake()` wait in a queue, which runs in grid order when the stage returns. The chunks that end
up awake therefore do not depend on the worker count. Call them as follows:

- Use `QueueWake()` in every parallel item, including `Parallel.For` and other schedulers.
- Call `context.RunQueuedWakes()` between two passes when the later pass must see the queued chunks awake.
- Call `Wake()` when the stage must read the chunk as awake right after its own commit. Call it after `Complete()` or
  `Apply()`.

`Wake()` and `RunQueuedWakes()` run only on the callback thread with no `AtmosParallel.Run` open. Anywhere else they
throw, because a wake rebuilds the active-air list while workers can read the chunk. The check sees only
`AtmosParallel.Run`. A `Parallel.For` item that runs on the callback thread passes it, so a `Wake()` there would depend
on the worker count.

To visit only awake chunks, get `chunks = context.Chunks(simulation)` and give `chunks.CopyAwakeIndices(indices)` space
for `chunks.AwakeCount` entries. The call returns the number written. Each entry is a `chunk.GridIndex`, so
`chunks[indices[i]]` visits the awake chunks in X, then Y, then Z order. Use the indices only in this tick. Adding a
chunk can shift the others to new indices even when their `DenseId` values stay the same.

`chunks.AwakeCount` and the world total `context.AwakeChunkCount` change as soon as a chunk wakes or sleeps.
Queued requests count only when they run. Copy the indices again after `context.RunQueuedWakes()` if the next pass
needs to include the chunks that just woke.

Numos tracks only whether a chunk is awake. The policy is the stage's, and so is its state:

- A sleep timer lives in a chunk component with `ClearOnWake = true`. Every wake clears the field, also the wake of an
  awake chunk by a host write. A host edit thus keeps the chunk awake for the delay.
- `chunk.SleepStamp` changes when the chunk goes to sleep or when a write changes a voxel and leaves the chunk asleep.
  A clear-to-vacuum write alone does not change the stamp. A stage that must look at a sleeping chunk again stores the
  stamp it last saw in its own component and compares. `FindSleepStampChanged` returns the number of grid indices it
  wrote. It reports sleeping chunks whose stamps differ from the first integer in the field, plus all awake chunks when
  `includeAwake` is true. Give it space for `chunks.Count` indices. The query does not acknowledge any chunk.
  After processing a chunk that stays asleep, call `chunk.AcknowledgeSleepStamp(field)` on the callback thread
  outside a parallel phase. This writes the stamp to a field of one integer per chunk and marks the chunk changed.
  Use a separate stamp field for each stage that tracks its own work.
- `context.SleepRevision` advances with every stamp, every change of the chunk or simulation set, and every restore.
  If a stage acknowledged every sleeping chunk and only that stage writes its field, it can skip the sleeping
  chunks while the revision stays the same.

Numos scans small grids directly. On larger grids the callback thread can index a field of one integer without
clear policies when a scan finds few chunks to check. It resumes direct scans when many chunks need work. A
change to the chunk collection or a restore discards the index. If you get a writable array for the field,
Numos checks that chunk's value on each query while it sleeps because the array can change later. Queries in
a parallel phase or on other threads scan the grid directly.

A stage that replaces `vacuum-cleanup` must cover every awake chunk and every sleeping chunk whose `SleepStamp` changed
since it last covered the chunk. Heat can cool a sleeping voxel below the vacuum threshold, and a transport stage can
ask for sleep before cleanup runs.

```csharp
[ChunkComponent("my-mod/settle", ClearOnWake = true)]
public partial struct Settle
{
    [NumosSerialize, PerChunk] public int QuietRuns;
}

Span<int> quiet = chunk.GetSettle().QuietRuns;
quiet[0]++;
chunk.MarkChanged();
if (quiet[0] > 20)
    chunk.RequestSleep();
```

After you write a rollback chunk field, call `chunk.MarkChanged()` once per chunk and run, so that the chunk's revision
advances. Skip the call when a writer wrote a voxel of that chunk in the same run, because its `Complete()` already
advanced the revision. `Get` and the generated accessors do not mark the chunk.

### Catch bad values with checked commits

A commit checks each value it stores and repairs a bad one in one defined way:

- A negative or non-finite mole result stores 0. In `React`, so does a positive result below 1e-10 mol.
- A temperature at or below 0 K stores the configured fallback temperature. In `SetState`, a negative `U` becomes 0,
  which stores the fallback too.
- A non-finite temperature keeps the old one.
- Heat sent to a vacuum voxel is dropped.

The counts come back as an `AtmosCommitDiagnostics`. A writer's `Complete()` returns its totals, and a batch's
`Apply()` returns the batch's, with the counts in `result.Repairs`. `world.Solvers.GetCommitDiagnostics(stageName)`
sums every writer and batch of a stage's latest run, so a test or a tool can read them after a tick. Its
`DebitsScaled` is always zero, so read the overdraw counts from the batch's own result.

Rounding alone can cause a repair. A float sum that drains a voxel can end a few ulps below zero. With
`world.Solvers.CheckedCommits` on, a repair larger than rounding throws instead, and the message names the stage,
chunk, voxel, and gas. Rounding here is a relative error up to 2⁻¹⁹, about 16 float ulps. A non-finite value always
throws. `SetState` takes absolute values, so a negative row value or `U` always throws too. In a transfer batch, a
negative or non-finite amount throws when you append it. Outside checked mode, the batch drops it. The switch defaults
to the `Numos.CheckedCommits` `AppContext` switch, so a test project can turn it on for every world:

```csharp
AppContext.SetSwitch("Numos.CheckedCommits", true);
```

### Estimate a commit ahead with `GasPhysics`

`GasPhysics` in `Numos.CoreSim` holds the rules that the commits use, as pure methods that write nothing. A stage can
estimate ahead with them, for example a limiter that must know the temperature a commit will store.
`TransportPhysics` in `Numos.Solvers.Transport` holds the transport rules of the built-in stages, such as bounded
conduction and the moles that bulk flow moves. Call it when a stage must give the same results as a built-in stage.
Each method's XML doc gives its arguments and the order to call it in.

This estimates the temperature that `Apply` stores for one voxel:

```csharp
AtmosConfigSnapshot config = context.Config;
float heatCapacity = 0f;
for (int column = 0; column < chunk.ColumnCount; column++)
{
    float moles = chunk.ColumnMoles(column)[voxel] + deltaByColumn[column];
    float cv = config.GetMolarHeatCapacityAtConstantVolume(chunk.GetColumnGasId(column));
    heatCapacity = GasPhysics.AddHeatCapacity(heatCapacity, moles, cv);
}

float temperature = GasPhysics.TemperatureAfterHeat(
    config.GetValidatedTemp(chunk.Temperature[voxel]), heatCapacity, excessEnergy,
    config.DefaultTemperatureFallback);
```

### Use simulation math in a custom solver

Use `SimMath` from `Numos.CoreSim` to match the rounding of the built-in stages. Even a small rounding difference
can change later ticks and the [state hash](deterministic_replay.md#state-hashes-detect-divergence).

For example, to get the same voxel edge length in metres as the Euler stage, pass the volume in cubic metres.

```csharp
var voxelEdge = SimMath.CubeEdge(context.Config.VoxelVolume);
```

`Exp` and `Pow` have `float` and `double` overloads. To reproduce a stage's result, use the same overload and calculate
its inputs in the same order and at the same precision. For example, if the stage divides two `float` values in
double precision, convert one operand to `double` before dividing. Converting the result leaves the rounding from
the `float` division in place.

### Keep per-mixture data in a custom solver

A standalone `GasMixture` is not in any simulation, so `context.Chunks(simulation)` never lists it. Use
`context.GasMixtures` instead. It gives the solver pages of mixture cells. Cells in a page never neighbor each other,
so a transport solver that walks chunks can ignore mixtures.

A page works like a chunk view with one element per cell. `page.Get(field)` returns the field's array, and the field's
rollback setting applies. `page.IsAllocated(cell)` tells whether a mixture uses the cell. The view works in a world
with no simulation.

This stage keeps a running heat exposure for every mixture. A page reads gas, temperature, and the pressure and heat
capacity caches the same way a chunk view does.

```csharp
using Numos.API;

public static class HeatData
{
    public static readonly ChunkField<float> Exposure =
        ChunkField<float>.Register("my-mod/heat/exposure", rollback: true);
}

world.Solvers.Register("my-mod/heat-exposure", context =>
{
    foreach (AtmosSolverGasMixturePage page in context.GasMixtures)
    {
        Span<float> exposure = page.Get(HeatData.Exposure).AsSpan();
        ReadOnlySpan<float> temperature = page.Temperature;
        for (ushort cell = 0; cell < page.CellCount; cell++)
        {
            if (page.IsAllocated(cell) && temperature[cell] > 400f)
                exposure[cell] += 1f;
        }
    }
});
```

`page.BeginWrite(gasIds)` opens a chunk writer on the page (see "Commit gas and heat with a chunk writer").

Check `IsAllocated` before you trust an element, because a solver can still write a free cell. To find the page of one
mixture, call `context.GasMixtures.TryGetPage(canister.CellRef, out var page)`. Index the field with
`canister.CellRef.LocalVoxelIndex`. The call returns `false` for a grid cell and for a disposed mixture.

## Per-simulation state

Some solver state belongs to one grid and not to a voxel. Examples are a pipe network, the list of fires on a station,
and a counter per shuttle. A solver's own fields hold state for the whole world, and a `SolverDataKey<T>` value is
dropped on every restore. A simulation component holds per-simulation state, and Numos saves and replays it like the
state of a class solver ([replay rules](deterministic_replay.md#simulation-components-are-per-simulation-solver-state)).

```csharp
using Numos.API;
using Numos.CoreSim.State;

[SimulationComponent("my-mod/pipes")]
public sealed partial class PipeNetwork
{
    [NumosSerialize] public int NextId;
    [NumosSerialize(HostEditable = false)] public readonly List<PipeNode> Nodes = [];
}

[AtmosSolver("my-mod/pipes", After = NumosStages.EulerFlow, RunsPerSecond = 20)]
public sealed partial class PipeSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (AtmosSimulation simulation in context.Simulations)
        {
            PipeNetwork pipes = context.Get<PipeNetwork>(simulation); // created on first use
            pipes.Nodes.Add(new PipeNode(pipes.NextId++));
        }
    }
}

// Host code, between ticks:
PipeNetwork pipes = station.GetComponent<PipeNetwork>();
pipes.NextId = 1000; // recorded at the next tick boundary
bool found = shuttle.TryGetComponent(out PipeNetwork? other);
bool removed = shuttle.RemoveComponent<PipeNetwork>();
```

The key is part of the save format, like a solver name, so prefix it with your mod. The class must be `partial`, and
it needs a public or internal parameterless constructor. Numos calls that constructor the first time a stage or the
host asks for the component, and during a restore or replay that needs one. The marked members follow the rules of a
class solver (see [Class solvers](#class-solvers)). A restore writes into the existing instance and refills its
collections in place, so a reference to the component stays valid. An unmarked mutable member gives `NUMOSSTATE016`. A
component can keep part of its state in a base class, as a class solver can (see [Keep shared state in a base
class](#keep-shared-state-in-a-base-class)).

A simulation holds at most one instance per key. Destroying the simulation drops its components. `context.Get` and
`context.TryGet` are safe on `Parallel.For` workers. The host calls take the world's lock, so they wait for a running
tick and must not run on a stage's workers.

Numos records what the host does to a component between ticks, including creating and removing it. What a stage does
to a component inside a tick is derived, so Numos does not record it.

Mark a member `HostEditable = false` when only the solver changes it and it grows large, like `Nodes` above. Numos then
does not check it for host edits, so the list costs nothing between ticks. The checkpoint still holds it. Change such a
member from host code only through a [solver command](#give-a-solver-recorded-input-with-commands). Replay runs the
command again but has no record of a direct edit. A Debug build of Numos checks this and throws an
`InvalidOperationException` that names the member. The same flag works on a class solver's members.

Register your assembly before you load a replay file that holds its components (see [Register assemblies at
startup](#register-assemblies-at-startup)). A file with an unknown key fails to load with an `InvalidDataException`
that names the key.

## Solver configurations

A custom solver's tunables, such as an ignition temperature or a spread rate, can live in a `[NumosSerialize]` field on
the solver itself (see "Class solvers" below). The other option is a solver configuration in
`AtmosConfig.SolverConfigurations`. Use it for settings that travel with the world's configuration or that several
solvers share. Do not put a setting in an unmarked field on a solver. Numos does not save or record that field, so a
replay runs with whatever value it holds then.

In the Viewer, **World → Atmosphere settings** has one editor per configuration key. A stage's Properties links to
the configuration groups it uses. An edit or reset in a group applies to the world, including all stages that read
the key.

The built-in stages read `EulerFlowConfig` (key `numos/euler-flow`), `GasTransportConfig` (`numos/gas-transport`),
`ThermalConfig` (`numos/thermal`), and `GasReactionConfig` (`numos/gas-reactions`). Each stage runs with the type's
`Default` when none is registered. The properties are init-only, so the copy constructor changes one setting of an
applied configuration:

```csharp
using Numos.Solvers.Euler;

var config = new AtmosConfig(world.Config);
var current = config.SolverConfigurations.OfType<EulerFlowConfig>().FirstOrDefault() ?? EulerFlowConfig.Default;
config.SolverConfigurations.RemoveAll(entry => entry is EulerFlowConfig);
config.SolverConfigurations.Add(new EulerFlowConfig(current) { CourantNumber = 0.4f, MaxVelocity = 2000f });
world.SetAtmosConfig(config);
```

Numos normalizes out-of-range values when it captures the configuration, so the snapshot a solver reads is always
usable. Most hosts touch only `CourantNumber`, `MaxSubstepsPerSecond`, and `SleepSpeed`. The
[technical documentation](atmospherics_technical_documentation.md#36-configuration-and-the-per-tick-snapshot)
tabulates every setting with its default and the physics behind it.

Each entry implements `IAtmosSolverConfiguration`. Mark each setting `[NumosSerialize]`, and the generator that ships
with `Numos.API` writes the equality, hash, snapshot, and save code:

```csharp
using System.Collections.Frozen;
using Numos.CoreSim.State;

public sealed partial class FireSettings : IAtmosSolverConfiguration
{
    public string Key => "my-mod/fire";

    [NumosSerialize] public float IgnitionTemperature { get; init; } = 600f; // kelvins
    [NumosSerialize] public FrozenDictionary<string, float> SpreadRates { get; init; } = FrozenDictionary<string, float>.Empty;
}

var config = new AtmosConfig(world.Config);
config.SolverConfigurations.Add(new FireSettings { IgnitionTemperature = 650f });
world.SetAtmosConfig(config);
```

The type must be `partial`. `Key` must return a constant string (a literal or a `const`),
because the generator reads it at build time to register the type for loading (`NUMOSSTATE018` otherwise). Treat the
key like a save-format name. Renaming it means old files no longer load.

Numos captures a snapshot when the configuration is applied, and solvers read the snapshot. If every marked member is
fixed (`readonly`, get-only, or `init`) and of an immutable type, the snapshot is the instance itself, as above.
Immutable types are primitives, strings, enums, quantity aliases, `Int3`, `GasProperties`, `Frozen*` and `Immutable*`
collections, and other types like this one. Otherwise the snapshot is a copy, with gas references resolved against the
gas registry. For validation, implement `partial void OnSnapshot(IGasRegistry gases)`. It runs on the snapshot.

Marking is opt-in, with a safety net. A mutable field, or an auto-property with a `set` or `init` accessor, that has
neither `[NumosSerialize]` nor `[NumosIgnore]` is a build warning (`NUMOSSTATE016`). The warning catches a setting
that is missing from the hash. Put `[NumosIgnore]` on caches, scratch, and fields that a marked adapter property saves.
The generator does not flag readonly fields and get-only auto-properties, because they are usually derived in the
constructor. The live type of a `[NumosSnapshotOf]` snapshot gets the same warning, except for a member that a `Count`
argument names.

Solvers read the applied snapshot from the tick context:

```csharp
if (context.Config.TryGetSolverConfiguration(out FireSettings? fire))
    ignitionTemperature = fire.IgnitionTemperature;
```

The by-type lookup throws if two entries share a type. `TryGetSolverConfiguration("my-mod/fire", out FireSettings?
fire)` looks up by key instead. Both search the captured snapshots, so ask for the type `CreateSnapshot` returns. Keys
are unique, nonempty strings.

A hand-written implementation still works, but Numos cannot save it to a `.numos` file. Put every execution-relevant
field in both `SemanticallyEquals` and the hash. Do not use process-randomized hashes such as `HashCode` or
`string.GetHashCode()`.

### Saving and loading solver configurations

A configuration with `[NumosSerialize]` members goes into `.numos` replay files and comes back out. Loading maps each
saved key to a type through `NumosReplayReadOptions.SolverConfigurations`. That table already holds every configuration
whose assembly has run, including Numos's own `GasReactionConfig` (`numos/gas-reactions`). A file holding a key nothing
registered fails with a `NotSupportedException` naming it. Numos does not load the file without that configuration,
because replay would then differ. Register your assembly before the load (see [Register assemblies at
startup](#register-assemblies-at-startup)).

Call `options.SolverConfigurations.Register<T>()` only when two assemblies claim the same key and you need to pick one.

The reader rebuilds your object through a constructor. Each parameter binds to the marked member of the same name,
ignoring case. Members that no parameter covers are set through `init` or `set`. A parameter can be a looser collection
type than its member, such as `IEnumerable<T>` or `IDictionary<TKey, TValue>` for a frozen one. The reader copies into
it when it has to. If no constructor fits, the build fails with `NUMOSSTATE014`, which says what did not match.

Reordering members keeps old files readable. Renaming one does not, unless you pass the old name:
`[NumosSerialize("OldName")]`. A member that older data lacks gets one of three values:

- the constructor parameter's default value, if it has one
- its initializer, if it has a plain `set` accessor
- `default`, an empty string, or an empty collection, otherwise

The reader skips members it does not know, so removing a member keeps old files readable.

When a member's type is not one the schema handles, or you want it written differently,
`[NumosSerialize(Codec = typeof(...))]` names an `IStateCodec<T>` (in `Numos.CoreSim.State.Advanced`) for that member.
Numos uses it to keep `GasProperties.Name` nullable on disk and to save chunk solver arrays. The reader sets a member
with a codec through its setter.

To save one configuration by itself, say a preset or something to attach to a bug report, use
`NumosStateSerializer` (streams, in `Numos.Serialization`) or `NumosStateFile` (paths, with an atomic save, in
`Numos.Serialization.FileSystem`). The file records the `Key` of the type, and `Load` checks it:

```csharp
using Numos.Solvers.GasReactions;
using Numos.Serialization.FileSystem;

NumosStateFile.Save("presets/fire.numosstate", fire);
FireSettings preset = NumosStateFile.Load<FireSettings>("presets/fire.numosstate");

// Anything that references gases needs a registry to resolve the names against.
GasReactionConfig reactions = NumosStateFile.Load<GasReactionConfig>("presets/reactions.numosstate", world.Config.GasRegistry);
```

## Class solvers

A stage can be a class instead of a lambda. Mark it `[AtmosSolver]` with a stable name, and add it to a world with
`world.Solvers.Add<T>()`:

```csharp
using Numos.API;
using Numos.CoreSim.State;

[AtmosSolver("my-mod/fire", After = NumosStages.Thermodynamics, RunsPerSecond = 20,
    Neighbors = AtmosSolverNeighbors.All)]
public sealed partial class FireSolver : IAtmosWorldSolver
{
    [NumosSerialize] public float IgnitionTemperature = 600f;  // kelvins, a setting the host can change
    [NumosSerialize] private int _ticksSinceSpread;            // state the solver updates itself
    [NumosSerialize] private readonly List<int> _burning = []; // refilled on restore
    [NumosScratch] private readonly List<int> _scratch = [];   // not serialized, cleared on restore

    public void Solve(AtmosWorldSolverContext context)
    {
        _ticksSinceSpread++;
        foreach (AtmosSimulation simulation in context.Simulations)
        foreach (AtmosSolverChunk chunk in context.Chunks(simulation))
        {
            _scratch.Clear();
            ReadOnlySpan<float> temperature = chunk.Temperature;
            for (int voxel = 0; voxel < temperature.Length; voxel++)
            {
                if (temperature[voxel] > IgnitionTemperature)
                    _scratch.Add(voxel);
            }

            // ...spread fire from the voxels in _scratch...
        }
    }
}

FireSolver fire = world.Solvers.Add<FireSolver>();
fire.IgnitionTemperature = 650f; // Numos records this edit at the next tick boundary
```

The attribute is the solver's identity. The name goes into checkpoints and replay files. Treat it like a save-format
name, with your mod as the prefix. `Add<T>` can override the placement and the rate with its `before`, `after`, and
`interval` arguments:

| Setting              | Meaning                                                                                                                                                                                                                                                                                |
|----------------------|----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| `After`, `Before`    | The stage the new stage runs right after or before. Without either, `Add` places it by a layout (see below).                                                                                                                                                                           |
| `RunsPerSecond`      | Converted to an interval at the world's tick rate, like the built-in stages.                                                                                                                                                                                                           |
| `Interval`           | A fixed interval in ticks. Set this or `RunsPerSecond`, not both. With neither, the stage runs every tick and the build warns (`NUMOSSOLVER017`).                                                                                                                                      |
| `Neighbors`          | What `context.Topology` holds: `None` (the default), `Cartesian`, `ExplicitLinks`, or `All`.                                                                                                                                                                                           |
| `SharesIntervalWith` | The stage that hands data to this one within a tick. Numos does not enforce it, but tools warn when the two intervals differ.                                                                                                                                                          |
| `Configurations`     | The keys of every solver configuration the stage reads, main one first. The Viewer links to the editors in this order. Several stages can name one key, and Numos does not check that a key is registered. A blank or repeated key fails the build (`NUMOSSOLVER022`). |

Without `After` or `Before`, `Add` places the stage where a registered layout puts it, trying the world's own layout
first. So `thermodynamics` goes back where it was when you remove it and add it again by name. A stage that no layout
lists goes last. `AtmosSolverLayoutCatalog.GetInsertionIndex` gives the exact lookup order and applies the same rule
to a draft list in a tool. The recording holds the resulting stage order, so a replay does not depend on the layouts.

A static `bool M(AtmosExplicitLinkInfo link)` method marked `[SolverNeighborSelector("my-mod/fire/v1")]` replaces
`Neighbors` with a custom link filter. [Use portals from a custom solver](#use-portals-from-a-custom-solver) explains
what the Cartesian part of a view costs.

Every `[AtmosSolver]` class goes into the process-wide `AtmosSolverCatalog`, so a world can create the stage by name.
That covers `world.Solvers.Add("my-mod/fire")`, a layout, a replay, and a restore, and a file that uses catalog solvers
loads with no setup. The assembly must be registered first (see
[Register assemblies at startup](#register-assemblies-at-startup)).

A catalog stage belongs to its world. The world creates one instance per stage name, so the reference that `Add<T>`
returns stays valid until the world is disposed. The world then disposes the instance if it is `IDisposable`. Removing
the stage does not dispose it, and a later `Add<T>`, layout, restore, or replay puts the same instance back with its
state reset (see the field kinds below). A constructor that sets a `GasProperties` member must name a gas in the
world's registry, or the checkpoint's registry for a restore. Otherwise the call throws `InvalidDataException`.
`Add<T>`,
`Remove<T>`, and `Unregister` of a catalog stage work while recording, because replay can add and remove the stage the
same way.

The manual form registers an instance you create:

```csharp
var fire = new FireSolver();
world.Solvers.Register("my-mod/fire", fire, after: NumosStages.Thermodynamics);
```

`Register` takes the same `neighbors`, `before`, `after`, and `interval` options as a delegate stage, and the pipeline
order and checkpoint metadata are the same. The instance stays yours. Numos never clones or disposes it, and it cannot
recreate it. Numos therefore rejects a registration or removal of such a stage while the world records or replays, and a
restore needs it registered already. An instance with `[NumosSerialize]` members or solver commands can be in one live
world at a time, under one name. `Register` rejects an instance that `Add<T>` returned, also after you remove its stage.

A class solver's fields come in three kinds:

- State fields carry `[NumosSerialize]`. Numos checkpoints them, hashes them, and saves them in `.numos` files. It
  records a change the host makes between ticks, so a replay makes the edit at the same point. Settings the host
  tweaks and counters the solver keeps both belong here. When a catalog stage comes back, these fields get the values
  the constructor gave them, and a restore then writes the checkpoint's state over them.
- Scratch fields carry `[NumosScratch]`. Numos never saves them, so they must not change what the solver does on a
  later tick. After a restore, and when a catalog stage is added, Numos clears each `readonly` collection and sets
  every other scratch field to `default`.
- Fields with `[NumosIgnore]` are invisible to Numos, and they keep their values. Use it for references to services
  and other solvers, and for scratch that the reset rules cannot reach. `OnRestored` resets that scratch by hand.

Numos calls `OnRestored` on every class solver, enabled or not, after a checkpoint restore and before the first
replayed tick. Numos also calls it on each catalog stage that `Add<T>` or a layout operation inserts, live or
replayed. By then the marked members are restored and the scratch members are reset. One host call can trigger it more
than once (a failed `ReplayTo` restores twice), so make it idempotent.

`OnRestored` resets the solver's own transient state and must not change world state. A hook that changes the solver
layout gets `InvalidOperationException`, because a replay could not repeat the change. This covers every
`world.Solvers` call that changes the layout, `SetEnabled` and `Register` among them.

The examples on this page declare temperatures as `float`. A unit alias such as `Kelvin` works too, but only in a
project with the `Magnitudo` and `Magnitudo.Analyzers` packages. The project also needs its own `.magnitudo` catalog
(see [dimensional analysis](dimensional_analysis.md#how-numos-uses-magnitudo)).

The class must be `partial`. It can derive from a class that holds part of its state (see
[Keep shared state in a base class](#keep-shared-state-in-a-base-class)). The member types that solver configurations
support work here.

A class solver also takes `List<T>`, `HashSet<T>`, `SortedSet<T>`, and `SortedDictionary<TKey, TValue>`, so it can keep
a list that grows every tick. `Dictionary<TKey, TValue>` works on every state type. Solver configurations still reject
the four mutable types (`NUMOSSTATE007`), because their snapshots must be immutable.

A restore refills a hash set or dictionary in a canonical order, not in the order the live instance had. Code that
can see that order would act differently after a restore, so the build rejects it (`NUMOSSTATE042`). The rule covers
every `[NumosSerialize]` set or dictionary with no `Codec`, on any state type:

- `foreach`, `Keys`, `Values`, most LINQ, and handing the collection to another method or variable are errors.
- Lookups, `Count`, edits, set operations, and LINQ that ignores order (`Any`, `All`, `Contains`) are fine.
- A sort with no ties is fine: `Order()`, `OrderBy(x => x)` on a set, or `OrderBy(entry => entry.Key)` on a
  dictionary. To sort by your own key, sort by the element first: `set.Order().OrderBy(Score)`.
- A sort has no ties when the element or key is an integral type, `char`, `bool`, an enum, `float`, `double`,
  `decimal`, `AtmosSimulationId`, `AtmosCellRef`, `GasMixtureId`, or a value tuple of these. Any other type reports.
- Sort strings with `StringComparer.Ordinal`. The default string comparer follows the current culture, so a replay
  on another machine can sort differently (`NUMOSSTATE043`).
- A set or dictionary inside a list, an array, a set, or a dictionary value is an error (`NUMOSSTATE044`). Use a
  `List<T>`, or move the inner collection into a `[NumosSerialize]` member of a nested state type.

When the order matters, use a non-nullable `SortedSet<T>` or `SortedDictionary<TKey, TValue>`, with
`StringComparer.Ordinal` for strings. A restore refills the instance the solver holds and keeps its comparer, so the
order survives. A `List<T>` keeps insertion order. The
[authoring diagnostics](atmospherics_technical_documentation.md#authoring-diagnostics) list every allowed use.

A restore writes into the existing instance instead of building a new one. It clears and refills each mutable
collection the solver holds, so other references to them stay valid. It assigns every other member, so each marked
member must be assignable. A `readonly` field or a get-only or `init` property gives `NUMOSSTATE020`, except for a
non-nullable `List<T>`, `HashSet<T>`, `SortedSet<T>`, `Dictionary<TKey, TValue>`, or `SortedDictionary<TKey, TValue>`.

An unmarked mutable field gives the usual `NUMOSSTATE016` warning on any class solver, including one that marks nothing
and is not `partial`. On a class solver the warning also covers a `readonly` field or get-only auto-property that holds
an array or a mutable `System.Collections.Generic` collection. Its contents survive a restore. The build also warns
about solver code that reads the clock or a random source, and about fields that keep a tick's views (see [authoring
diagnostics](atmospherics_technical_documentation.md#authoring-diagnostics)).

A solver with `[NumosScratch]` members must be `partial` too, because the generator writes the reset into it. One with
scratch members and no `[NumosSerialize]` member is not a stateful solver, so it has no checkpoint entry. An
assignable scratch member with an initializer is a build error, because the reset would leave it at `default` instead
of the initial value. A `readonly` scratch member whose type has no `Clear()`, such as an array, is a build error too.
Mark such a member `[NumosIgnore]`. Reset it in `OnRestored`.

Numos records an edit that the host makes to a marked member between ticks. Changes made inside `Solve` are solver
work, so Numos does not record them, and replay computes them again. Numos finds host edits by hashing every marked
member twice a tick while a recording is live, so per-voxel state belongs in a chunk field. A large member that only
the solver changes can be `[NumosSerialize(HostEditable = false)]`, which the hash skips (see
[Per-simulation state](#per-simulation-state)). [Recording at the
boundary](deterministic_replay.md#recording-at-the-boundary) explains why this is safe and what it costs.

A file with custom solvers saves and loads like any other. `AtmosWorldReplayTimeline.Import` replays it when every
custom solver it names is in the catalog. A file with a solver passed to `Register` needs
`AtmosWorldReplayTimeline.Restore` in a host that registers that solver. `archive.RequiredSolvers` lists the names a
file needs.

### Keep shared state in a base class

Solvers that share behavior often share state too, such as a spread counter or the list of burning cells. A class
solver or a `[SimulationComponent]` class can derive from a base class that holds that state. Numos then checkpoints,
restores, hashes, and records the base class's marked members with the derived class's own.

```csharp
public abstract partial class SpreadingSolver
{
    [NumosSerialize] private int _ticksSinceSpread;
    [NumosSerialize] protected readonly List<int> Burning = [];
    [NumosScratch] private readonly List<int> _scratch = [];

    protected void Spread() { /* uses _ticksSinceSpread, Burning, and _scratch */ }
}

[AtmosSolver("my-mod/fire", After = NumosStages.Thermodynamics, RunsPerSecond = 20)]
public sealed partial class FireSolver : SpreadingSolver, IAtmosWorldSolver
{
    [NumosSerialize] public float IgnitionTemperature = 600f;

    public void Solve(AtmosWorldSolverContext context) => Spread();
}
```

The base class does not have to be a solver. In the same project, it must be `partial` when it marks a member, because
the generator writes code into it. A base class that marks nothing needs no `partial`. Its unmarked mutable members
still give `NUMOSSTATE016`, because a restore keeps them. A base class from another assembly must be a class solver or
component that the Numos generator built. Any other base class from another assembly gives `NUMOSSTATE013`, because the
generator cannot see its private fields. A type that Numos builds from data, such as a solver configuration, must still
derive from `object` (also `NUMOSSTATE013`).

The base class and the derived class write one state object. Moving a member between them keeps saved data readable.
A derived member whose wire name clashes with a base member gives `NUMOSSTATE005`. A change in the base class also
changes the schema fingerprint of every derived class. A class solver or component that is not `sealed` gets
generated `protected virtual` hooks, so a mod can derive from it in another assembly. Do not call or override the
hooks by hand.

### Let tools read and edit solver state

An inspector or a script needs to show a solver's state without knowing its class. The generator gives every class
solver and `[SimulationComponent]` class with marked members a list of `AtmosStateMember` descriptors, in declaration
order with a base class's members first. The descriptors use no reflection, so they work under Native AOT.

```csharp
if (world.Solvers.TryGetState("my-mod/fire", out object? fire, out var members))
{
    AtmosStateMember ignition = members.Single(member => member.Name == "IgnitionTemperature");
    ignition.SetValue!(fire, 650f);   // recorded at the next tick, like any host edit
}

foreach (string key in simulation.ComponentKeys)
    simulation.TryGetComponentState(key, out object? component, out var componentMembers);
```

Only a number, `bool`, `string`, or enum member, or a nullable one, has a `SetValue`. Collections and nested state are
read-only through the descriptor. A `HostEditable = false` member is read-only too, because the boundary hash skips it
and would miss the edit. Change those through a [solver command](#give-a-solver-recorded-input-with-commands).
`SetValue` does not convert, so pass a boxed value of exactly `ValueType`. The headless runner's `getSolverState` and
`setSolverState` commands use these descriptors (see [headless
runner](headless_runner.md#catalog-solvers-and-solver-state)).

A solver configuration, a gas component, `AtmosConfig`, and any other type that Numos builds from data list their
members in `NumosState.StateMembers<T>()`. The world copies these values and does not change them in place.
Their descriptors therefore have a `WithValue` instead of a `SetValue`, and it returns a copy with one member changed.
Numos builds the copy from the state members alone, as a load does. A `[NumosIgnore]` member gets its constructor
value, so a copy of an `AtmosConfig` has no solver configurations.

```csharp
AtmosStateMember ignition = NumosState.StateMembers<FireSettings>()
    .Single(member => member.Name == nameof(FireSettings.IgnitionTemperature));
var hotter = (FireSettings)ignition.WithValue!(settings, 700f); // settings is unchanged
```

Each descriptor also carries the member's `[Description]` text and its `[Range]` bounds (`Minimum`, `Maximum`, and
whether each is exclusive), from the BCL attributes in `System.ComponentModel` and
`System.ComponentModel.DataAnnotations`. A tool shows the description and checks the range before an edit. Numos does
not check the range, so the world's own validation still applies. A `[Range]` on a member that is not a number gives
the warning `NUMOSSTATE050`.

A tool that has only a key finds the members through a registry. `SolverConfigurationTypes` and `GasComponentTypes`
each have `TryGetMembers(key, out members)` and `TryCreateDefault(key, ...)`. A `GasComponentEntry` lists its
`Members`, and `entry.With(member, value)` returns a new entry with one member changed:

```csharp
var types = new GasComponentTypes();
if (types.TryCreateDefault("my-mod/radiation", out GasComponentEntry? entry))
{
    AtmosStateMember absorption = entry.Members.Single(member => member.Name == "AbsorptionCoefficient");
    config.GasRegistry.SetComponent(plasma, entry.With(absorption, 0.3f));
}
```

### Give a solver recorded input with commands

Game code often drives a solver: a player lights a fire, and the fire solver checks a threshold, ignites the voxel,
and marks it burning. Replay does not run game code. A field edit records only its result, and the threshold check is
lost. A command records the call instead, and replay runs the same logic again:

```csharp
using Numos.API;
using Numos.CoreSim.State;

[AtmosSolver("my-mod/fire", After = NumosStages.Thermodynamics, RunsPerSecond = 20)]
public sealed partial class FireSolver : IAtmosWorldSolver
{
    [NumosSerialize] public float IgnitionTemperature = 600f;

    [SolverCommand]
    public partial void Ignite(AtmosCellRef cell, float temperature);

    private void ApplyIgnite(AtmosWorld world, AtmosCellRef cell, float temperature)
    {
        if (temperature < IgnitionTemperature || !world.TryGetSimulation(cell.Simulation, out AtmosSimulation? station))
            return;

        station.IgniteVoxel(cell.Chunk, cell.LocalVoxelIndex, temperature, 0.01f);
        station.SetChunkData(cell.Chunk, FireData.Burning, cell.LocalVoxelIndex, true);
    }

    public void Solve(AtmosWorldSolverContext context) { /* ... */ }
}

world.Solvers.Get<FireSolver>().Ignite(cell, 900f);
```

The generator implements `Ignite`. You write `ApplyIgnite` with the same parameter types. Called between ticks, the
command records one operation, and the host calls inside `ApplyIgnite` are not recorded on their own. Numos records any
pending `[NumosSerialize]` edits first, so the body sees in replay what it saw live. Called from a solver during a tick,
the command runs and records nothing, because replay reruns the solver. While a tick runs, any other thread gets an
`InvalidOperationException` instead, because a worker that waited for the tick's lock would deadlock.

An optional first parameter of type `AtmosWorld` receives the world that holds the solver. The world is not recorded.
Use it to reach simulations. `AtmosWorldReplayTimeline.Import`, or a restore into a world that never had the stage,
creates a catalog stage from its constructor. That instance holds no reference of its own.

Validate before the first change, so a rejected call leaves the world as it was. Numos cannot undo the calls a body
made before it threw. It records the call with its throw, and replay runs the body again and expects the same throw at
the same point. The throw must therefore depend only on the arguments and recorded state. The body cannot tick,
update, replay, restore, or dispose the world, change the solver layout, or start, stop, or resume recording.

Parameters take the types a `[NumosSerialize]` member can have, including `AtmosCellRef`, `AtmosChunkHandle`, gases,
and the supported collections. They cannot be `ref`, `out`, `in`, or `params`. Replay decodes a set or dictionary
argument in canonical order, so `ApplyIgnite` must not depend on its order (`NUMOSSTATE042`). The recording names
the command by its method name. After a rename, keep the old name with `[SolverCommand("Ignite")]` so old recordings
still replay. The instance has to be a stage of a world
before you call a command, through `Add<T>` or `Register`.

[Solver command diagnostics](atmospherics_technical_documentation.md#solver-command-diagnostics) lists the build
errors. [Run mod logic as one recorded solver
command](deterministic_replay.md#run-mod-logic-as-one-recorded-solver-command) explains how replay runs a command and
what happens when a replayed command throws differently.

### Draw random numbers that replay

A solver that rolls dice, such as a fire that spreads with some chance, needs numbers that a replay draws again.
`System.Random` keeps its position outside the checkpoint, so the build warns about it (`NUMOSSOLVER003`). Draw from
the context instead:

```csharp
AtmosRandom random = context.Random(stream: (ulong)cell.LocalVoxelIndex);
if (random.NextSingle() < SpreadChance)
    Ignite(cell);
```

The sequence depends only on `AtmosConfig.RandomSeed`, the tick, the stage's name, and the stream. A replay, a restored
world, and a second world with the same seed all draw the same numbers. Give each independent draw its own stream. A
voxel index or a decision number works. Two calls with the same stream in one tick and stage return the same numbers.
The call never locks, so
`Parallel.For` workers can draw per voxel. The result does not depend on which thread runs which voxel.

`AtmosRandom` has `NextUInt64`, `NextUInt32`, `NextInt32(exclusiveMax)`, `NextSingle`, `NextDouble`, and
`NextBoolean(probability)`. They use integer arithmetic, so every platform gets the same values. The seed is an ordinary
setting. The default is 0. Numos records a change to it, and the next tick draws from the new seed.

### Threading inside a stage

A worker thread that a stage starts must not call world or simulation members. The tick thread holds their locks until
all stages finish, so the worker waits for a tick that waits for the worker. Workers can read the context (`Config`,
`TickCount`, `DeltaTime`, `ElapsedTicks`, `Interval`, `Topology`, `Simulations`, chunk and mixture views, `Random`),
`World.Config`, `simulation.Config`, and `World.Services` lookups, which never lock. Mutations and `GetSolverData` (see
[Share a `SolverDataKey`](#share-a-solverdatakey)) belong on the callback thread. A configuration change made from the
callback applies when the tick ends.

`AtmosParallel.Run` runs a phase on the scheduler that the built-in stages use. Prefer it to `Parallel.For` in a custom
stage. A steady-state phase allocates nothing. `AtmosParallel.WorkerCount` gives its worker limit, which is the
processor count unless a test sets another with `AtmosWorkerCountScope` from `Numos.Testing`. The built-in stages use
the same limit.

An item implements `IAtmosParallelAction`, must write only its own outputs, and cannot rely on item order. A wake in an
item waits in a queue until the stage returns, so the chunk stays asleep for the rest of the phase. Call
`context.RunQueuedWakes()` after the phase when the code after it must see the woken chunks awake. Use `QueueWake()` in
an item, because `Wake()` throws there. Use `Parallel.For` for work that does not fit this shape. Its queued wakes
follow the same rule.

## Test a custom solver

A solver that breaks replay usually still runs fine. The break shows up later, as a replay or a rollback that does
not match the original run. The `Numos.Testing` package finds these mistakes in a unit test. `AtmosReplayCheck.Run`
builds the world, drives it, and reports where the state first differs. It uses no test framework, so it works under
NUnit, xUnit, or a console host.

```csharp
using Numos.API;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Testing;

var room = new AtmosChunkHandle(Int3.Zero);
AtmosReplayCheckResult result = AtmosReplayCheck.Run(
    () =>
    {
        var world = new AtmosWorld(config);
        var station = world.CreateSimulation(16, 16, 1);
        station.CreateAndRegisterChunk(room.Position);
        station.SetChunkClassification(room, new VoxelClassification(1));
        world.Solvers.Add<FireSolver>();
        return world;
    },
    (world, tick) =>
    {
        AtmosSimulation station = world.Simulations[0];
        if (tick == 30)
            station.AddGasToVoxel(room, 0, "Plasma", 5f, 600f);
        if (tick == 60)
            world.Solvers.Get<FireSolver>().Ignite(station.GetCellRef(room, 0), 900f);
    },
    ticks: 300);
result.ThrowIfFailed();
```

`createWorld` must build the same world on every call, because the check builds several and compares them. The script
runs before each tick with the one-based tick number. Put every host edit there. Its edits must depend only on the
world and the tick, because the checks run the same tick more than once. The script looks the solver up with
`world.Solvers.Get<T>()` on every call. Each check has its own world, so a reference kept from one world's `Add<T>`
points at the wrong solver in the next.

The check runs up to five comparisons. Each one stops at its first divergence and names the tick:

| Check          | What it does                                      | What it catches                                                       |
|----------------|---------------------------------------------------|-----------------------------------------------------------------------|
| `RecordReplay` | Replays a recording of the run in the same world. | State outside the checkpoint, such as an unmarked counter.            |
| `SyncTest`     | Runs short windows twice from one checkpoint.     | Scratch that `OnRestored` does not reset.                             |
| `SaveLoad`     | Replays an in-memory replay file in a new world.  | State that the `.numos` file drops or reads back differently.         |
| `SecondWorld`  | Runs a second world with the same script.         | Statics, process-wide caches, and anything else shared across worlds. |
| `WorkerCount`  | Runs a new world at each count of `WorkerCounts`. | Results that depend on the worker count.                              |

A failure lists the differing fields from `AtmosWorldCheckpoint.Diff`, such as
`Simulations / 0 / Chunks / (1,0,0) / Gases / 0 / Moles[0]: 3.001 vs 3.022`. `ThrowIfFailed` puts all of them in its
exception message. A world whose replay file cannot hold its state, for example a hand-written solver configuration,
lists `SaveLoad` in `result.Skipped` instead. A custom solver does not cause a skip, because the check restores the file
into a world that `createWorld` built.

A replayed solver command with another outcome than the recorded call fails `RecordReplay` and `SaveLoad` at the
command's position. It returned where the recorded call threw, or the reverse, or it threw another type or at another
point. Such a command read state that the recording does not hold. That failure lists no fields. Its message names the
stage, the command, and both outcomes.

> [!WARNING]
> `SyncTest` only catches state that is non-default while one of its windows is open. By default a window covers 10
> ticks out of every 50. A scenario where the solver rarely does anything can pass without proving much. Lower
> `AtmosReplayCheckOptions.SyncInterval`, or make the scenario busier.

`AtmosReplayCheckOptions.HashInterval` sets the trail spacing (1 by default). The check keeps one full checkpoint per
trail entry, so a large world or a long run needs a longer interval. The failure then names the first trail tick after
the divergence instead of the exact tick.

`AtmosReplayCheckOptions.WorkerCounts` turns on the `WorkerCount` check. For each count, the check builds a world from
`createWorld` and runs it inside an `AtmosWorkerCountScope`. It compares that world with the recorded run, which uses
the worker limit in effect when `Run` starts. The failure names the first count that differs. Use `[1, 4]` for a
stage that runs on `AtmosParallel` or on its own threads.

`Numos.Testing` also has two scopes for tests that change process-wide state. Each one saves the state when you
create it and sets it back when you dispose it:

- `AtmosWorkerCountScope` sets the worker limit of every parallel phase in the process. A limit of 1 runs every phase
  on the tick thread.
- `AtmosSolverLayoutCatalogScope` removes the layouts and the default that a test registers. With
  `clearDefault: true`, it also hides the default layout for the life of the scope.

```csharp
using (new AtmosWorkerCountScope(1))
    hashAtOne = RunScenario();
```

Both states are process-wide, so a test that uses a scope must not run at the same time as a test that ticks a world.
With NUnit, mark the fixture `[NonParallelizable]`.

`result.Archive` is the archive of the `RecordReplay` run: the start checkpoint, the recording, and both state hashes.
Save it to open a failed run in the viewer or to attach it to a bug report:

```csharp
using Numos.Serialization;

using FileStream file = File.Create("fire-check.numos");
var metadata = new NumosReplayMetadata("Fire check", DateTimeOffset.UtcNow, "MyMod.Tests", "1.0.0", "1.0.0");
NumosWorldReplaySerializer.Serialize(file, new NumosWorldReplayDocument(metadata, result.Archive!));
```

## World services

`world.Services` holds host objects that solvers look up by type, such as a game clock, an event bus, or a shared
lookup table. The key is the exact type argument. Register through the interface that solvers will ask for:

```csharp
world.Services.Register<IFireEvents>(fireBus);

// Inside Solve, on any thread:
context.World.Services.Get<IFireEvents>().Publish(context.TickCount);
```

Lookups never lock, so `Parallel.For` workers can call them. Numos rejects registering and unregistering during a
tick and while recording or replaying. Services survive checkpoint restores. The world never disposes them.

Services are not part of the checkpoint. If a service's answers feed into simulation state, the host that replays must
supply a service that behaves the same. To tell the host about something, emit an event instead of calling an
output-only service (see the next section). A service call needs its own `IsReplaying` check, and a forgotten check
plays every sound again when a timeline seeks.

## Tell the host about something

A stage that finds a fire spreading or a tile that should break emits an event. The host subscribes to it on
`world.Events`. Numos keeps replayed events away from handlers that only want live ones, so the stage needs no
`IsReplaying` check.

```csharp
public readonly record struct FireSpread(AtmosCellRef Cell, float Temperature);

// In a stage, on the callback thread:
context.Emit(new FireSpread(cell, temperature));

// Host:
IDisposable sound = world.Events.Subscribe<FireSpread>(static (in FireSpread e) => PlaySound(e.Cell));
world.Events.Subscribe<FireSpread>(
    (in FireSpread e, AtmosEventInfo info) => log.Write(info.Tick, info.IsReplay, e.Cell),
    AtmosEventDelivery.Always);
```

An event type is any struct. A subscription matches the exact type. Dispose the returned `IDisposable` to stop
delivery. Subscribing and disposing are safe from any thread at any time, also while recording and inside a handler.

Numos buffers the events of a tick and delivers them when the tick completes:

- Delivery runs on the tick thread after the simulation locks are released. It follows emit order across all event
  types.
- `Update` delivers the events of each tick before it runs the next tick. A handler always sees `world.TickCount`
  equal to `info.Tick`.
- A `LiveOnly` subscription (the default) gets nothing from `ReplayTo`, a timeline seek, or any other replayed tick.
  An `Always` subscription gets those events with `info.IsReplay` set.
- Numos drops an event that no subscription would receive at the emit, so a new subscription never sees older events.

`Emit` throws on a worker thread. Handlers see events in emit order, and a worker would make that order differ from
run to run. A parallel stage collects its events per chunk inside the loop. After the loop, it emits them in grid
order.

A handler can call world and simulation mutators. A live recording records the change as an ordinary operation, after
the tick that emitted the event, so replay applies it at the same place. A handler cannot call `Tick`, `Update`,
`ReplayTo`, a timeline seek, or `Dispose`. Each of those throws `InvalidOperationException`, because a nested tick
would deliver its events before the rest of the current tick's events. An `Always` handler must not change the world
while `info.IsReplay` is set. Numos does not record that change, and the replay no longer matches the recording.

Events are not state, and a checkpoint restore discards any that are not delivered yet. A stage must not rely on a
handler to change the world, because a `LiveOnly` handler does not run during a replay.

Two failures drop events. If a handler throws, the exception leaves `Tick` or `Update` with the emitting tick already
complete, and Numos drops the remaining events of that tick. `Update` keeps its unspent time for the next call. If a
stage throws, Numos drops every event that its tick emitted.

## Declaring dependencies with `[SolverDependency]`

A class solver can receive its services, and any class solvers it talks to, instead of looking them up each tick. Make
the class `partial` and declare each dependency as a get-only partial property:

```csharp
sealed partial class FireSolver : IAtmosWorldSolver
{
    [SolverDependency]
    private partial IFireEvents Events { get; }

    [SolverDependency(Optional = true)]
    private partial ExposureSolver? Exposure { get; }

    public void Solve(AtmosWorldSolverContext context)
    {
        Events.Publish(context.TickCount);
        // Exposure is null when no ExposureSolver is registered.
    }
}
```

The `Numos.API` generator implements `IAtmosSolverDependencies` for the class. A dependency of type `T` resolves to:

1. The service registered under exactly `T`, if there is one.
2. Otherwise, another registered class solver that is a `T`. Disabled solvers are still candidates, so a resolved
   producer did not necessarily run this tick. A solver never resolves to itself. One instance registered under two
   names counts once. Two different instances are ambiguous and throw. Register a service under `T` to pick one.

Numos injects at the start of a tick, before anything changes. It injects the first time a solver runs, and again
after the solver set or the services change. A disabled solver gets its injection when it is next enabled and ticked.
In practice:

- Dependency properties are null until the first injection. Do not read them from the constructor.
- Re-injection can set an optional dependency to null when its service or solver is removed. Check it every tick.
- A missing or ambiguous required dependency makes `Tick` throw and leaves the world untouched. The next tick retries.
  Call `world.Solvers.ResolveDependencies()` after setup to get that error immediately.

The [technical
documentation](atmospherics_technical_documentation.md#declaring-solver-dependencies-with-solverdependency) covers the
generated code, inheritance, and the `NUMOSDEP` diagnostics.

## Sharing data between solvers

Two solvers that exchange data every tick have two options. The consumer can depend on the producer directly, or both
sides can share a `SolverDataKey<T>`. Neither option orders stages. Place producers before consumers. Decide what
the consumer does when its producer is disabled.

### Depend on the producer

When the two solvers are one feature split into stages, the consumer declares the producer as a dependency and
calls its public members:

```csharp
[AtmosSolver("my-mod/exposure", After = NumosStages.Thermodynamics, RunsPerSecond = 20)]
sealed partial class ExposureSolver : IAtmosWorldSolver
{
    public void Solve(AtmosWorldSolverContext context)
    {
        // ...accumulate FireData.Exposure...
    }

    public bool IsExposed(AtmosSolverChunk chunk, int voxel) => chunk.Get(FireData.Exposure)[voxel] > 1f;
}

[AtmosSolver("my-mod/fire", After = "my-mod/exposure", RunsPerSecond = 20)]
sealed partial class FireSolver : IAtmosWorldSolver
{
    [SolverDependency]
    private partial ExposureSolver Exposure { get; }

    public void Solve(AtmosWorldSolverContext context)
    {
        foreach (AtmosSimulation simulation in context.Simulations)
        foreach (AtmosSolverChunk chunk in context.Chunks(simulation))
        {
            for (int voxel = 0; voxel < chunk.VoxelCount; voxel++)
            {
                if (Exposure.IsExposed(chunk, voxel))
                    Ignite(chunk, voxel);
            }
        }
    }
}

world.Solvers.Add<ExposureSolver>();
world.Solvers.Add<FireSolver>();
```

A missing producer fails on the first tick (or in `ResolveDependencies`), so the consumer always has its producer when
it runs.

### Share a `SolverDataKey`

Use a key when the two sides should not know about each other. Examples are two mods, a delegate stage, or several
producers that feed one consumer. A `SolverDataKey<T>` carries its factory. Each simulation builds and caches its own
value on first read:

```csharp
public static class FireData
{
    public static readonly SolverDataKey<Queue<AtmosCellRef>> Ignitions =
        new("my-mod/fire/ignitions", static _ => new Queue<AtmosCellRef>());
}

// my-mod/fire, a FireSolver method:
public void Solve(AtmosWorldSolverContext context)
{
    foreach (AtmosSimulation simulation in context.Simulations)
    {
        Queue<AtmosCellRef> ignitions = simulation.GetSolverData(FireData.Ignitions);
        ignitions.Clear();
        // ...enqueue the cells that caught fire this tick...
    }
}

// Another mod, registered after my-mod/fire:
world.Solvers.Register(
    "other-mod/smoke",
    context =>
    {
        foreach (AtmosSimulation simulation in context.Simulations)
        {
            Queue<AtmosCellRef> ignitions = simulation.GetSolverData(FireData.Ignitions);
            while (ignitions.TryDequeue(out AtmosCellRef cell))
                EmitSmoke(simulation, cell);
        }
    },
    after: "my-mod/fire");
```

Keys follow these rules:

- The key instance is the identity. Two keys with the same name are different slots, so unrelated mods cannot collide.
  Each key holds its slot for the life of the process. Declare keys as `static readonly` fields, never per tick or
  per simulation.
- During a tick, `GetSolverData` works only on the tick's own thread. Resolve values before you start worker tasks.
  Synchronize access to mutable values yourself. A `ConcurrentQueue<T>` works for parallel producers. Consumers still
  need a stable order when processing order affects results.
- Factories run under the simulation's lock and must not mutate the simulation. They can read other keys. A cycle
  throws. A factory that throws or returns null caches nothing, so the next read tries again.
- Values are transient. Snapshots, checkpoints, recordings, and state hashes leave them out. A restore or a
  configuration change drops them without disposing them. Reacquire them on each callback. Rebuild anything
  replay-relevant from authoritative inputs. State that must roll back belongs in a
  [chunk data field](#chunk-data-fields). Values survive ticks, solver removal, and pipeline resets.

## Caching data derived from the configuration

Numos drops every key whenever the applied configuration changes. A key is therefore the place for per-gas tables and
anything else derived from the gas registry or solver settings:

```csharp
static readonly SolverDataKey<float[]> CoolingFactors = new(
    "my-mod/cooling-factors",
    static simulation =>
    {
        var gases = simulation.Config.GasRegistry;
        var factors = new float[gases.Count];
        for (int gasId = 0; gasId < factors.Length; gasId++)
            factors[gasId] = 1f / gases[gasId].MolarHeatCapacityAtConstantVolume;

        return factors;
    });

float[] factors = simulation.GetSolverData(CoolingFactors);
```

Any configuration change drops the value, even one that only touches reaction definitions. A cached gas index
therefore cannot point at the wrong entry after a registry edit. The built-in reaction solver's per-gas tables follow
the same rule. A configuration applied from a solver callback takes effect at the next tick. Inside a tick, the factory
always sees the tick-start configuration through `simulation.Config`.

### Use the snapshot's gas law

The gas law needs no cache of your own. `simulation.Config.MolarHeatCapacitiesAtConstantVolume` is a span of the `Cv`
of each registered gas, indexed by gas ID. The snapshot builds it once, so a read in a voxel loop costs no registry
lookup. `simulation.Config.CalculatePressure(moles, temperature)` validates the temperature and applies `P = nRT/V`
as the built-in stages do, so it matches the pressure they store. A mixture cell has its own volume, so pass its `R / V`
to the three-argument overload.

```csharp
AtmosConfigSnapshot config = simulation.Config;
ReadOnlySpan<float> cv = config.MolarHeatCapacitiesAtConstantVolume;
float oxygenHeatCapacity = oxygenMoles * cv[oxygenId];
float pressure = config.CalculatePressure(totalMoles, chunk.Temperature[voxel]);
```

The span ends at the last registered gas. For a gas ID that can lie outside the registry, call
`GetMolarHeatCapacityAtConstantVolume(gasId)`, which falls back to `DefaultMolarHeatCapacityAtConstantVolume`.

## Reading simulation state with snapshots

The facade returns detached snapshots for presentation, networking, and gameplay decisions. You can keep a snapshot
after the call, but it is not live. Request another snapshot when a consumer needs newer state.

```csharp
var snapshot = simulation.GetChunkSnapshot(chunk);
var voxel = simulation.GetVoxelSnapshot(chunk, localVoxelIndex: 0);
```

A renderer that knows which revision it presented can call `TryGetVoxelSnapshot` to read a voxel only while its chunk is
still at that revision. A mismatch returns `false` without copying gas data, so a tooltip never shows state newer than
the frame under it. A chunk's revision advances when a host call changes the chunk, and when a stage writes it through
a chunk writer or a transfer batch. A stage that writes a rollback chunk field calls `MarkChanged`, so the revision
covers the solver arrays too. `TryGetChunkHandles` lets a retained consumer refresh its handle list only when chunks
are added or removed. Use these APIs instead of holding internal data or scanning the simulation every frame.

Velocity is derived, not stored. `euler-flow` keeps the total momentum of each voxel's gas, in kg·m/s, in the
`EulerMomentum` chunk component (`numos/euler-flow/momentum`), one field per axis. A chunk without storage for an axis
has zero momentum on it. Velocity is that momentum divided by the mass of the gas in the voxel. Each gas uses its
`MolarMass`, or `ReferenceMolarMass` when none is registered. `EulerMomentum.GetVelocity` reads one voxel in m/s. For a
whole chunk, take a snapshot with the gas channels and the solver arrays. Then call `EulerMomentum.TryGetVelocity`. A
vacuum voxel always reads as zero.

```csharp
using System.Numerics;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Solvers.Euler;

Vector3 velocity = EulerMomentum.GetVelocity(simulation, chunk, localVoxelIndex: 1);

simulation.TryGetChunkSnapshot(
    chunk, default, AtmosChunkSnapshotFields.Gases | AtmosChunkSnapshotFields.SolverArrays, out var snapshot);
float[] x = new float[voxelCount], y = new float[voxelCount], z = new float[voxelCount];
EulerMomentum.TryGetVelocity(in snapshot, simulation.Config, x, y, z);
```

To give gas a velocity, multiply the velocity by the gas mass. Write the result as momentum with `SetChunkData` or
`WriteChunkData`. Both are recorded. The write advances the chunk's revision, so `euler-flow` does not skip an awake
chunk as static after it. A sleeping chunk does not run, and the write does not wake it. Call `WakeChunk` after the
write when the chunk can be asleep.

Adding gas keeps the momentum and lowers the velocity. Emptying a voxel or making it solid clears its momentum.

```csharp
simulation.AddGasToVoxel(chunk, 0, "Air", 10f, 293.15f);
float mass = 10f * airMolarMass;                                       // kg, from the registry's kg/mol
simulation.SetChunkData(chunk, EulerMomentum.Fields.X, 0, mass * 2f); // 2 m/s along +x
```

`EditVoxelBox` changes a whole box of voxels in global voxel coordinates with one call and one recorded operation. Use
it instead of a loop of per-voxel calls when you fill or reshape a region. The edit applies the selected parts in a
fixed order: classification, blocked faces, permeability, gas removal, temperature, gas injection. It skips voxels in
chunks that do not exist. The blocked-faces and permeability parts skip solid and void voxels and count each one once in
`result.SolidOrVoidVoxelsSkipped`.

A temperature or gas edit wakes each chunk it changes. A classification edit wakes each chunk where a voxel changes
between air, solid, and void. It also wakes the sleeping neighbour chunks across the faces of those voxels.

A solid classification with `Displacement = GasDisplacement.Displace` pools the gas of the whole box before any chunk
changes. After every other part has run, it gives that gas to the voxels around the box. No voxel of the box receives
gas, so the gas parts of the same edit do not see it. `Displace` without a classification throws. `TemperatureK` sets
the temperature of every voxel in the box. `GasTemperatureK` is only the temperature of the gas that `Gases` adds, so it
does nothing without `Gases`.

```csharp
using Numos.CoreSim.Replay;

var result = simulation.EditVoxelBox(
    new Int3(0, 0, 0),
    new Int3(63, 15, 0),
    new AtmosVoxelBoxEdit
    {
        ClearGas = true,
        Gases = [new AtmosGasAmount(airId, 0.04f)],
        GasTemperatureK = 293.15f
    });
```

## Using the viewer

`Numos.Viewer` is the optional desktop viewer, built with raylib and ImGui. Use it to watch a simulation, edit voxels
and the solver pipeline by hand, and step through a replay file. It draws temperature, pressure, gas composition,
velocity, density, schlieren, voxel classification, and permeability.

When building frames with `Numos.SimDrawer`, set `SimulationFrameBuilder.GradientRangeSlice` to a slice axis and
global voxel index to scale a schlieren image by that plane. If the plane has no positive finite gradient, the range
uses all mapped chunks. An explicit range takes precedence.

```shell
dotnet add package Numos.Viewer --prerelease
```

The viewer needs a desktop environment with graphics support. To host it from C#, construct a `SimulationViewer` and
call `Run()`. The About dialog shows the package versions and commit hashes, so a tester can identify the exact build.

The viewer loads mod solver assemblies from `--solvers <path>` or File > Load Solvers. Both need the JIT, so they work
in the release archives and under `dotnet run`, and a NativeAOT or trimmed build turns them off. Branches that you
make on the timeline are session state. Saving a replay writes only the selected branch, as a linear replay.

`Numos.Workbench` is the UI-free session layer under the viewer. `WorkbenchSession` owns one project (world,
configuration, replay timeline, and branches) and runs every operation the viewer offers. `Numos.Headless` is a second
front end on the same session, so a script can do whatever a person does in the viewer (see
[headless runner](headless_runner.md)). The session writes a log, which a front end streams through
`WorkbenchLog.EntryWritten`.

### Testing a reaction

In **World > Reactions**, select a reaction equation. To change the reaction, open **Edit reaction**.
If you change the reaction, select **Apply** or **Revert** before you start the test.
To add a reaction, open **New reaction** or select **Add Reaction...** from the context menu for **Reactions**.
Enter the reaction data. Then select **Add Reaction**.

The world records each reaction edit as one configuration change. A reaction's ID is its position in the list,
with linear reactions first. If you add a linear reaction or change a reaction's type, the IDs can change.

A standalone mixture has its own volume, temperature, and gas composition. It occupies no grid voxels.

1. Open **Test in Mixture...**.
2. Select a mixture from the menu. For a new mixture, select **Create Mixture...**.
3. If you selected **Create Mixture...**, select **Create Mixture** under **New mixture**. A new mixture starts empty.
4. Set **Extent (mol)** in **Fill from reaction**. The viewer selects the reaction that you chose for the test.
   **Target amounts** shows each input gas coefficient multiplied by the extent.
5. Select **Set Reactants**. The viewer sets the target quantities in one operation.
   The other gases and the temperature stay the same.
6. If ignition is necessary, select **Ignite**. The viewer adds an ignition source for the next pass of the enabled
   `gas-reactions` stage.
7. Use **Step** or **Run** until the next `gas-reactions` pass. At the default tick rate of 960 Hz, the default
   reaction interval is 48 ticks.
8. Examine the mixture's temperature, pressure, and composition.

The **Mixtures** viewport shows each mixture page as a virtual chunk with 16 rows of 16 slots in numerical order.
Adjacent slots do not connect mixtures. **Inspect Mixture** shows the selected mixture as a square, alongside its
thermal energy, heat capacity, mass, density, and each gas's partial pressure. At widths below 465 pixels the data
appears below the square. **Show in Chunk** shows the selected slot in its virtual chunk.

**Total concentration** shows the total quantity of gas in mol/m³. If you select a gas concentration field, the
readout also shows the concentration of that gas in mol/m³.

**Clear Gas...** removes all gas from the mixture and keeps its volume and temperature. **Release Mixture...**
removes the mixture and its connections. Each command opens a confirmation dialog. The timeline records each edit.
A timeline seek to a position before an edit shows the mixture before that edit. Before you remove a gas from
the registry, release all standalone mixtures.

To test a reaction in a room, use **Paint Gas** to fill voxels with the input gases. Then use **Ignite** on one voxel.
A flame in a room can ignite gas in adjacent voxels.

The headless runner has the same operations. Refer to "Mixtures and reactions" in [headless runner](headless_runner.md).
The script
[`examples/headless/mixture-combustion.jsonl`](../examples/headless/mixture-combustion.jsonl) starts a hydrogen fire in
a mixture.

### Running a session off the UI thread

A slow tick must not freeze a window. `WorkbenchHost` takes ownership of a session and runs it on a dedicated thread
named "Numos simulation". It does not use a pool thread, because the solver's parallel phases use the pool. After
construction, only the host thread calls the session. A front end sends work with `Submit` or `Post` and draws from the
latest `WorkbenchFrame`.

Commands run between ticks, in the order they were submitted. The world records each edit at the tick boundary where it
applied, so a replay reproduces it. An edit sent while the host runs lands on whatever tick the host has reached. That
tick is usually a frame newer than the one on screen. A command closure must copy what it needs when it is submitted,
because the front end keeps changing its own state while the command waits.

The host loop keeps three rules:

- While running, it ticks one tick at a time against the wall clock and drains commands between ticks. `Pause` and edits
  therefore wait at most one tick.
- It keeps at most 0.25 s of backlog, the same cap as `AtmosWorld.Update`. A world slower than real time falls behind,
  and `WorkbenchFrame.RealtimeFactor` drops below 1.
- `Step(n)` ticks the same way, so other commands run between its ticks and `Pause` stops it. A scrub bar calls
  `SeekLatest` every frame, and the host runs only the newest target.

The host builds a frame only after `RequestFrame`, so a paused or hidden front end costs nothing. A frame is immutable.
It holds the run state, detached chunk snapshots, link sets, solver steps, gases, a configuration copy, and the
timeline. A section that did not change keeps the same object, and a front end compares references to skip its own
rebuild. `RequestFrame(fields, gasTotals: true)` also fills `WorkbenchSimulationFrame.GasTotal`, the moles in each
simulation, and the host does no gas work for a request without it.

```csharp
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Workbench;

using var host = new WorkbenchHost(session);
host.Submit(s => s.AddChunk(new Int3(1, 0, 0)), result => ShowError(result.Exception));
host.Run();

// Once per UI frame:
host.DrainCompletions();                // runs Submit callbacks on this thread
host.RequestFrame(AtmosChunkSnapshotFields.Pressure);
WorkbenchFrame frame = host.Frame;      // the latest published frame
```

`SubmitJob` queues a long job, such as loading a replay. The host cannot tick or drain commands while it runs. It
publishes copies of the last frame with `RunState` set to `Busy`, the job's `BusyLabel`, and its `BusyProgress`. A front
end can then show what it waits for. A step on the live head reports `WorkbenchHost.AdvanceJobLabel` the same way.
A client without a frame loop, such as a script runner, blocks on `WaitForCompletions` until a result is ready.

After a rewind, `Run` plays the recording in real time through the last edit and resumes live simulation at the head.
On an imported or restored timeline, playback pauses at the head. Call `WorkbenchSession.ContinueBranch` there to
make the branch writable. During inspection, `Step` seeks forward only as far as the last recorded tick.

A command that throws comes back as a failed `HostResult<T>`, and the host thread keeps running. `ProjectEpoch`
increases when a project is created, opened, or closed, so a front end knows when to drop its per-project state.
`Dispose` waits for the thread to stop and then disposes the session.

## Dangerous API

`Numos.API.Dangerous` is a separate package from `Numos.API` by design.

```shell
dotnet add package Numos.API.Dangerous --prerelease
```

The package adds one call, `simulation.Dangerous().GetChunkField(chunk, field)`. It hands host code the live array of
a chunk field outside a tick, transient fields included, and creates the storage on first use. The recorded calls
(`SetChunkData`, `WriteChunkData`, and `FillChunkData`) take rollback fields only.

Writes through the array are not recorded, so a recording replays to a different state. Write a rollback field through
it only before the host captures the starting checkpoint. Creating a rollback field's storage adds a zero-filled array
to the next checkpoint and changes the state hash. While a world records, each call outside a tick raises
`AtmosWorld.UnrecordedAccessCount`, and the `NUMOSSOLVER005` warning flags a call from host code.

A solver does not need the package. It reads and writes chunk fields through the chunk view, and it changes gas and
temperature through a chunk writer or a transfer batch (see "Commit gas and heat with a chunk writer").

## Recording and deterministic replay

Recording and replay belong to the world. A single grid is a one-simulation world, so use `simulation.World` or create
the world yourself. `AtmosSimulation` also has grid-only `CaptureCheckpoint` and `RestoreCheckpoint` for quick
rollback of one grid outside a recording. See [deterministic replay](deterministic_replay.md).
