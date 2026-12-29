# Dimensional analysis

[Magnitudo](https://github.com/ArtisticRoomba/Magnitudo) is a C# library that checks the physical dimensions of
expressions at compile time. Numos stores a voxel's pressure and temperature as `float` values, so C# accepts
either value wherever a method expects a `float`. Numos uses the aliases `Pascal` and `Kelvin` to tell Magnitudo
which quantity each value represents.

With those declarations, Magnitudo can flag a pressure passed to a temperature parameter. It can also follow
the units through a calculation, much as you would cancel them by hand, and check the result against the
method's return type.

## How Numos uses Magnitudo

The [Numos catalog](../src/Numos.CoreSim/Numos.CoreSim.magnitudo) gives each quantity an ID, a C# alias, a
storage type and a set of dimensions. The two entries for temperature show how the same physical quantity
can have two different precisions.

```text
temperature | Kelvin | global::System.Single | temperature=1
temperature64 | Kelvin64 | global::System.Double | temperature=1
```

Magnitudo's source generator reads these entries and generates a `global using` for each alias. Here, `Kelvin`
stands for `float` and `Kelvin64` stands for `double`. The analyzer uses the last column to recognize both as
temperatures when a calculation mixes the two precisions.

`Numos.CoreSim` references `Magnitudo` and `Magnitudo.Analyzers` and includes the catalog as an `AdditionalFiles`
item. `Numos.Solvers` and `Numos.SimDrawer` link the same file and run the same analyzer. To add a quantity to
all three projects, define it once in the shared catalog. If you're [writing a mod](#using-numos-quantities-in-a-mod),
your project needs its own catalog.

## Checking a pressure calculation

Numos calculates the pressure in a voxel from the ideal gas law, `P = nRT/V`. Here `n` is the amount of gas,
`T` is its temperature and `V` is the volume available to it. For voxels with the same gas volume, Numos can
divide the gas constant `R` by `V` once and pass the result to [`GasLaw.Pressure`](../src/Numos.CoreSim/GasLaw.cs).

```csharp
internal static Pascal Pressure(
    Mole moles, Kelvin validatedTemperature, PascalPerMoleKelvin pressurePerMoleKelvin)
{
    return moles * validatedTemperature * pressurePerMoleKelvin;
}
```

The units of `R/V` are Pa/(mol·K). Multiplying by the amount in mol and the temperature in K cancels the mol
and K, leaving Pa. That agrees with the method's return type.

Suppose you used `AtmosPhysicalConstants.MolarGasConstant` in the multiplication and forgot to divide by the
volume. The product `nRT` would be in joules. Since 1 J = 1 Pa·m³, Magnitudo reports `QNT004` on the return
expression and points out the extra factor of m³.

## Using quantities in solvers

Use the quantity alias for each parameter, return value and array element whose unit you know. A plain
`float` parameter accepts both a pressure and a temperature. When you test for a mismatch, pass a variable
with a known quantity. A literal like `1f` can stand for either.

### Converting input values

A value in kJ/mol has the same dimensions as a value in J/mol, so a dimensional check alone can't catch a
missing factor of 1,000. Convert the value when you read the input. For example, if a reaction releases
483.6 kJ/mol, `UnitConversions.FromKilojoulePerMole(483.6f)` gives you the molar energy in J/mol.

Magnitudo generates the methods on [`Numos.CoreSim.UnitConversions`](../src/Numos.CoreSim/UnitConversions.cs)
from the conversion entries in the catalog.

### Taking the logarithm of a quantity

During condensation, [`PhaseChangeSolver`](../src/Numos.Solvers/PhaseChangeSolver.cs) compares the amount of
vapor left in a voxel with the amount at saturation. It subtracts their logarithms, so it needs both amounts
expressed in the same unit.

```csharp
Scalar64 logRemainingMoles = SimMath.Log(remainingMoles / UnitConversions.Units.Mole64);
```

`UnitConversions.Units.Mole64` is 1 mol. The ratio has the same numerical value as the amount in moles and has no units.
Passing `remainingMoles` directly would give `QNT003`. To recover the amount at saturation from its logarithm,
the solver multiplies by the same unit.

```csharp
Mole64 saturationMoles = SimMath.Exp(logSaturationMoles) * UnitConversions.Units.Mole64;
```

The quantity attributes on [`SimMath`](../src/Numos.CoreSim/SimMath.cs) tell Magnitudo that the inputs and results
of `Log` and `Exp` are dimensionless.

### Keeping units in vector operations

Loading a `Vector<Pascal>` from a `Pascal[]` gives each lane a pressure. When
[`EulerSweep`](../src/Numos.Solvers/Euler/EulerSweep.cs) has fewer values left than fit in a vector, it
reuses one `Span<float>` for several quantities. It suppresses `QNT002` around the copies because the buffer
has no single unit. Each copy out goes to an array with the appropriate quantity.

## Passing quantities between projects

C# aliases are local to the project that declares them. In a compiled assembly, a `Kelvin` parameter and a
`Pascal` parameter both appear as `float`. Magnitudo reads attributes on the public API to tell them apart.

### Annotating a public API

Use `[Quantity]` for a scalar and `[ElementQuantity]` for the elements of a collection. The string in the attribute
is the ID in the first column of the catalog. If a public member uses a quantity alias without the corresponding
attribute, Magnitudo reports `QNT009`.

For a positional record, callers can supply a value to the constructor and read it back through the generated
property. C# puts the first attribute on the parameter. The `property:` prefix puts the second on the property.

```csharp
public sealed record Reading(
    [Quantity("temperature")] [property: Quantity("temperature")] Kelvin Temperature);
```

### Using Numos quantities in a mod

To use quantity aliases in a mod, reference `Magnitudo` and `Magnitudo.Analyzers`. Include your own
[`.magnitudo` catalog](https://github.com/ArtisticRoomba/Magnitudo/blob/master/docs/catalog.md) as an
`AdditionalFiles` item. The Numos generators also read that file to find the storage types of command parameters
and state members.

For each Numos quantity you use, keep the same ID and dimensions in your catalog. For example,
[`AtmosChunkWriter.ApplyHeat`](../src/Numos.API/AtmosChunkWriter.cs) takes a `ReadOnlySpan<double>` marked
with `[ElementQuantity("energy64")]`. Magnitudo looks up `energy64` in your mod's catalog. With that entry,
it accepts a span of `Joule64` and reports `QNT003` if you pass a span of `Kelvin64`. Without it, Magnitudo
can't check the units and the same mistake compiles.
