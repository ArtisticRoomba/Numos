# Gas catalogs

A gas catalog keeps gas properties, per-gas components, and reactions together in one UTF-8 YAML file. For example,
you can export the definitions from a Viewer project and use the same gases and reactions in a
[headless test](headless_runner.md#session-and-project).

## Gas IDs in an open project

In a new project, Numos assigns gas IDs from zero in the order of the `gases` list. In an open project, chunks and
standalone mixtures already store gas amounts by ID. If an import gave hydrogen's ID to oxygen, the simulation
would count the stored hydrogen as oxygen.

To preserve those amounts, Numos matches gases by exact name and keeps each ID that fits in the new registry.
It assigns the remaining IDs in file order and resolves the reactions against the resulting registry.

Numos rejects an import if the new registry cannot keep the ID of a gas present in a chunk or mixture. For example,
if a mixture contains `Hydrogen` at ID 5, the catalog must include `Hydrogen` and have at least six gases. An import
also cannot reuse an unregistered ID if a chunk or mixture still holds gas under that ID. Empty channels impose
no restriction.

## Catalogs and the timeline

An export captures the definitions at the current timeline position, so you can recover an earlier catalog by
seeking to that point. An import replaces the gases and reactions at the live head and leaves other solver settings
alone. To change the definitions at an earlier position, fork a branch there.

Editing the YAML file has no effect on an open project until you import it again. Checkpoints and recorded
configuration changes contain the definitions themselves, so replay works even if the file changes or disappears.

## YAML format

The [default catalog](../src/Numos.Workbench/default-gases.yaml) defines the gases that ship with Numos and a
reaction that burns hydrogen in oxygen. Each catalog consists of one YAML document with `version: 1`, a `gases`
sequence, and an optional `reactions` sequence.

The reader rejects YAML anchors, aliases, tags, merge keys, and nonzero numbers that round to zero in the target
floating-point type.

| Gas field | Value |
|---|---|
| `name` | Required unique name. The reader removes whitespace from each end. |
| `molarMassKgPerMol` | Nonnegative molar mass in kg/mol. The default is zero. |
| `molarHeatCapacityAtConstantVolume` | Nonnegative heat capacity in J/(mol·K). The default is zero. |
| `liquidId` | Integer ID for custom liquid integrations. The default is −1. |
| `components` | Map from a registered component key to its scalar members. |

Use the declared component and member names. The reader checks field types and declared ranges. If you omit a member,
the reader checks the default value against its declared range. Export requires component members with editable scalar
values that the catalog can preserve.

| Component key | Member | Unit or value |
|---|---|---|
| `numos/gas/transport` | `DiffusionCoefficient` | Effective diffusivity in m²/s. |
| `numos/gas/transport` | `ThermalConductivity` | Thermal conductivity at 300 K in W/(m·K). |
| `numos/gas/phase-change` | `BoilingPoint` | Boiling temperature at the saturation reference pressure in K. |
| `numos/gas/phase-change` | `CondensationEnabled` | Boolean that enables the condensation model for this gas. |
| `numos/gas/phase-change` | `MolarEnthalpyOfVaporization` | Molar enthalpy of vaporization in J/mol. |

### Reactions

The same reaction can run in projects with different gas IDs because the catalog refers to gases by name.
For example, the default reaction produces `Water Vapour`. Its entry in `outputs` must match that spelling,
including the space and capitalization.

Both [reaction kinds](using.md#gas-reactions-and-ignition) use gas names as keys in `inputs` and `outputs`.
A `standard` reaction also uses them as keys in `exponents`. In a `linear` reaction, each `speedFactors` entry
identifies its gas in the `gas` field.

## Loading a catalog in C#

The reader looks up each component by its registered key to check the types and ranges of its members. Register
the Numos defaults and any custom components before loading the file. The catalog supplies the entire gas registry,
so the configuration must start with an empty one.

```csharp
using Numos.API;
using Numos.CoreSim;
using Numos.Workbench;

NumosToolDefaults.EnsureRegistered();
GasCatalog catalog = GasCatalogYaml.Load("gases.yaml");
var config = new AtmosConfig();
catalog.ApplyTo(config);
using var world = new AtmosWorld(config);
```
