using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;

namespace Numos.CoreSim.Replay;

/// <summary>
///     Creates an empty sleeping chunk using the simulation’s fixed dimensions and wakes sleeping face neighbors.
/// </summary>
/// <param name="Position">Chunk-grid address to create.</param>
public sealed record CreateChunkOperation(Int3 Position) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.CreateChunk;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Removes a chunk and releases its storage.
/// </summary>
/// <param name="Position">Chunk-grid address to remove.</param>
public sealed record RemoveChunkOperation(Int3 Position) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.RemoveChunk;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Classifies each voxel and refreshes awake topology. The kernel deletes the gas of a voxel that changes to void.
///     For a voxel that changes to solid, it deletes the gas or pushes it into the voxels around the edit, as the
///     displacement selects.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="Classification">Air classification value or reserved voxel classification.</param>
/// <param name="Displacement">What occurs to the gas of an air voxel that changes to solid.</param>
public sealed record SetChunkClassificationOperation(
    Int3 Position,
    VoxelClassification Classification,
    GasDisplacement Displacement = GasDisplacement.Delete) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetChunkClassification;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Classifies outer chunk faces. Single-layer chunks use only the X/Y perimeter.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="Classification">Air classification value or reserved voxel classification.</param>
/// <param name="Displacement">What occurs to the gas of an air voxel that changes to solid.</param>
public sealed record SetChunkBoundaryClassificationOperation(
    Int3 Position,
    VoxelClassification Classification,
    GasDisplacement Displacement = GasDisplacement.Delete) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetChunkBoundaryClassification;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Classifies one voxel and refreshes awake topology.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="Classification">Air classification value or reserved voxel classification.</param>
/// <param name="Displacement">What occurs to the gas of the voxel when it changes from air to solid.</param>
public sealed record SetVoxelClassificationOperation(
    Int3 Position,
    ushort LocalVoxelIndex,
    VoxelClassification Classification,
    GasDisplacement Displacement = GasDisplacement.Delete) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelClassification;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Classifies a set of voxels, in one or more chunks of one simulation, as one edit.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="Voxels" /> is in canonical order: ascending by <see cref="AtmosVoxelAddress.CompareTo" />, with
///         no duplicates. The kernel records it in that order, and the codec rejects a list that is not. Replay throws
///         <see cref="KeyNotFoundException" /> when a chunk is not registered, before it changes any voxel.
///     </para>
///     <para>
///         With <see cref="GasDisplacement.Displace" /> and a solid classification, the kernel collects the gas of each
///         air voxel in the set before it changes a voxel. It then puts that gas into the open voxels adjacent to the
///         set. No voxel of the set receives gas, so one call for each voxel gives a different result.
///     </para>
/// </remarks>
/// <param name="Voxels">The voxels to classify, in canonical order.</param>
/// <param name="Classification">Air classification value or reserved voxel classification.</param>
/// <param name="Displacement">What occurs to the gas of an air voxel that changes to solid.</param>
public sealed record SetVoxelSetClassificationOperation(
    IReadOnlyList<AtmosVoxelAddress> Voxels,
    VoxelClassification Classification,
    GasDisplacement Displacement = GasDisplacement.Delete) : AtmosOperation
{
    /// <summary>
    ///     The maximum number of chunks in one voxel set. The kernel rejects a larger set, the codec does not write
    ///     one, and the reader rejects a larger count as corrupt data.
    /// </summary>
    internal const int MaxChunkCount = 1_000_000;

    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelSetClassification;

    /// <summary>
    ///     Counts the chunks of a voxel list in canonical order, where the voxels of each chunk are adjacent.
    /// </summary>
    internal static int CountChunks(IReadOnlyList<AtmosVoxelAddress> voxels)
    {
        int count = 0;
        for (int index = 0; index < voxels.Count; index++)
        {
            if (index == 0 || voxels[index].Chunk != voxels[index - 1].Chunk)
                count++;
        }

        return count;
    }

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Stores the blocked faces of one air voxel.
/// </summary>
/// <remarks>
///     A change wakes the chunk and each sleeping neighbour chunk across a changed face on the chunk edge. Replay
///     throws <see cref="InvalidOperationException" /> when the voxel is solid or void.
/// </remarks>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="Faces">The mask to store. It has no reserved bit set.</param>
public sealed record SetVoxelBlockedFacesOperation(Int3 Position, ushort LocalVoxelIndex, VoxelFaces Faces)
    : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelBlockedFaces;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Stores the permeability of one air voxel.
/// </summary>
/// <remarks>
///     A change wakes the chunk and each sleeping neighbour chunk across a chunk edge that the voxel is on. Replay
///     throws <see cref="InvalidOperationException" /> when the voxel is solid or void, and
///     <see cref="ArgumentOutOfRangeException" /> when <paramref name="Permeability" /> does not pass
///     <see cref="VoxelPermeability.IsValid" />.
/// </remarks>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="Permeability">The permeability to store, in (0, 1].</param>
public sealed record SetVoxelPermeabilityOperation(Int3 Position, ushort LocalVoxelIndex, float Permeability)
    : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelPermeability;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Stores the host occupied volume of one air voxel and applies <paramref name="Mode" /> to its gas.
/// </summary>
/// <remarks>
///     <para>
///         The three host gas volume calls record this operation with the host occupied volume that they request,
///         before the floor clamp. Replay clamps the value again, so it stores the value of the live call. A call that
///         leaves the stored value unchanged records nothing.
///     </para>
///     <para>
///         A change wakes the chunk and each sleeping neighbour chunk across a chunk edge that the voxel is on. Replay
///         throws <see cref="InvalidOperationException" /> when the voxel is solid or void, and
///         <see cref="ArgumentOutOfRangeException" /> when the volume or the gas volume that it gives is not finite.
///     </para>
/// </remarks>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="HostOccupiedVolume">The requested host occupied volume, in m³, before the floor clamp.</param>
/// <param name="Mode">What the change does with the voxel's gas.</param>
public sealed record SetVoxelOccupiedVolumeOperation(
    Int3 Position, ushort LocalVoxelIndex, CubicMetre HostOccupiedVolume, GasVolumeMode Mode)
    : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelOccupiedVolume;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Moves host occupied volume from the voxel at <paramref name="FromVoxel" /> to the voxel at
///     <paramref name="ToVoxel" />. The gas that no longer fits in the second voxel goes into the first.
/// </summary>
/// <remarks>
///     <para>
///         The move call records this operation with the volume that it requests, before the clamps. Replay clamps the
///         volume again to the host occupied volume of the first voxel and to the room above the floor in the second.
///         A move that applies 0 records nothing.
///     </para>
///     <para>
///         A move wakes both chunks and each sleeping neighbour chunk across a chunk edge that a voxel is on. Replay
///         throws <see cref="InvalidOperationException" /> when a voxel is solid or void, and
///         <see cref="ArgumentOutOfRangeException" /> when the volume is negative or not finite.
///     </para>
/// </remarks>
/// <param name="FromPosition">The chunk-grid address of the voxel that the object leaves.</param>
/// <param name="FromVoxel">The canonical flat local index of the voxel that the object leaves.</param>
/// <param name="ToPosition">The chunk-grid address of the voxel that the object enters.</param>
/// <param name="ToVoxel">The canonical flat local index of the voxel that the object enters.</param>
/// <param name="Volume">The requested volume, in m³, before the clamps.</param>
public sealed record MoveVoxelOccupiedVolumeOperation(
    Int3 FromPosition, ushort FromVoxel, Int3 ToPosition, ushort ToVoxel, CubicMetre Volume) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.MoveVoxelOccupiedVolume;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Stores raw voxel temperature and refreshes its pressure cache.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="Temperature">Raw kelvins, preserved without eager normalization.</param>
public sealed record SetVoxelTemperatureOperation(Int3 Position, ushort LocalVoxelIndex, Kelvin Temperature) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelTemperature;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Injects gas immediately using heat-capacity-weighted temperature mixing and wakes its chunk.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="GasId">Nonnegative simulation gas ID.</param>
/// <param name="Moles">Positive finite amount to add, in moles.</param>
/// <param name="Temperature">Nonnegative finite incoming temperature, in kelvins.</param>
public sealed record AddGasToVoxelOperation(Int3 Position, ushort LocalVoxelIndex, int GasId, Mole Moles, Kelvin Temperature)
    : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.AddGasToVoxel;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Vents gas into a voxel and wakes its chunk. The voxel gains the gas's enthalpy, not only its internal energy.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="LocalVoxelIndex">Canonical flat local voxel index.</param>
/// <param name="GasId">Nonnegative simulation gas ID.</param>
/// <param name="Moles">Positive finite amount to add, in moles.</param>
/// <param name="Temperature">Nonnegative finite temperature of the incoming gas, in kelvins.</param>
public sealed record VentGasToVoxelOperation(Int3 Position, ushort LocalVoxelIndex, int GasId, Mole Moles, Kelvin Temperature)
    : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.VentGasToVoxel;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Wakes a chunk and resets its clear-on-wake fields, such as the sleep counter of a stage.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
public sealed record WakeChunkOperation(Int3 Position) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.WakeChunk;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Makes a chunk ineligible for subsequent solver processing until woken.
/// </summary>
/// <param name="Position">Target chunk-grid address.</param>
public sealed record SleepChunkOperation(Int3 Position) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SleepChunk;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     The optional parts of an <see cref="EditVoxelBoxOperation" />.
/// </summary>
/// <remarks>
///     The kernel applies the parts in this order: classification, blocked faces, permeability, gas removal,
///     temperature, gas injection. Gas injection has no flag, because a nonempty gas list selects it. The value 8 is
///     unassigned.
/// </remarks>
[Flags]
public enum AtmosVoxelBoxParts : byte
{
    /// <summary>
    ///     No optional part.
    /// </summary>
    None = 0,

    /// <summary>
    ///     Assign the classification to every voxel.
    /// </summary>
    Classification = 1,

    /// <summary>
    ///     Remove the gas from every air voxel before anything is added.
    /// </summary>
    ClearGas = 2,

    /// <summary>
    ///     Store the voxel temperature in every voxel.
    /// </summary>
    Temperature = 4,

    /// <summary>
    ///     Store the blocked faces in each air voxel. The kernel ignores solid and void voxels.
    /// </summary>
    BlockedFaces = 16,

    /// <summary>
    ///     Store the permeability in each air voxel. The kernel ignores solid and void voxels.
    /// </summary>
    Permeability = 32
}

/// <summary>
///     Edits every voxel of a box in global voxel coordinates with one recorded operation.
/// </summary>
/// <remarks>
///     <para>
///         The kernel ignores the voxels in chunks that do not exist. It goes to the existing chunks in z, y, x order
///         of their grid positions. Inside a chunk it applies the parts in this order: classification, blocked faces,
///         permeability, gas removal, temperature, and gas injection. With <see cref="GasDisplacement.Delete" />, the
///         result is the same as the same edit made with one voxel call for each part and voxel.
///     </para>
///     <para>
///         With <see cref="GasDisplacement.Displace" /> and a solid classification, the kernel collects the gas of each
///         air voxel in the box before it changes a chunk. It puts that gas into the voxels around the box after all
///         parts run. No voxel of the box receives gas, so the voxel calls give a different result.
///     </para>
///     <para>
///         A field is read only when its part is selected. The other fields hold zero.
///     </para>
/// </remarks>
/// <param name="Min">Inclusive minimum corner, in global voxel coordinates.</param>
/// <param name="Max">Inclusive maximum corner, in global voxel coordinates.</param>
/// <param name="Parts">The selected parts.</param>
/// <param name="Classification">The classification to assign when <see cref="AtmosVoxelBoxParts.Classification" /> is set.</param>
/// <param name="BlockedFaces">
///     The mask to store in each air voxel when <see cref="AtmosVoxelBoxParts.BlockedFaces" /> is set.
/// </param>
/// <param name="Permeability">
///     The permeability to store in each air voxel when <see cref="AtmosVoxelBoxParts.Permeability" /> is set. In that
///     condition, <see cref="VoxelPermeability.IsValid" /> must return true for it.
/// </param>
/// <param name="VoxelTemperature">The stored temperature, in kelvins, when <see cref="AtmosVoxelBoxParts.Temperature" /> is set.</param>
/// <param name="GasTemperature">The temperature of the injected gas, in kelvins. It matters when <paramref name="Gases" /> is not empty.</param>
/// <param name="Gases">The gases to add to every air voxel, in injection order. Each amount is positive and finite.</param>
/// <param name="Displacement">
///     What occurs to the gas of the air voxels that a solid <paramref name="Classification" /> covers. It must be
///     <see cref="GasDisplacement.Delete" /> when <see cref="AtmosVoxelBoxParts.Classification" /> is not set, because
///     the wire format stores it only with that part.
/// </param>
public sealed record EditVoxelBoxOperation(
    Int3 Min,
    Int3 Max,
    AtmosVoxelBoxParts Parts,
    VoxelClassification Classification,
    VoxelFaces BlockedFaces,
    float Permeability,
    Kelvin VoxelTemperature,
    Kelvin GasTemperature,
    IReadOnlyList<AtmosGasAmount> Gases,
    GasDisplacement Displacement = GasDisplacement.Delete) : AtmosOperation
{
    /// <summary>
    ///     All defined parts. A kernel or codec that finds a different bit rejects the operation.
    /// </summary>
    internal const AtmosVoxelBoxParts KnownParts = AtmosVoxelBoxParts.Classification | AtmosVoxelBoxParts.ClearGas |
                                                   AtmosVoxelBoxParts.Temperature | AtmosVoxelBoxParts.BlockedFaces |
                                                   AtmosVoxelBoxParts.Permeability;

    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.EditVoxelBox;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Writes a run of elements into one chunk's storage for a rollback chunk field.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="Values" /> holds the elements in the encoding of the checkpoint's chunk-field arrays: each element
///         little-endian, one after another. Replay resolves <see cref="Key" /> in the process-wide field registry.
///         It throws <see cref="InvalidOperationException" /> when no rollback field with that element size is
///         registered under the key.
///     </para>
///     <para>
///         The write creates the field's storage in the chunk when it has none. It does not wake the chunk.
///     </para>
/// </remarks>
/// <param name="Position">Target chunk-grid address.</param>
/// <param name="Key">The field's registered key.</param>
/// <param name="ElementSize">The size of one element, in bytes.</param>
/// <param name="Start">The index of the first element written.</param>
/// <param name="Values">The elements, a whole number of <paramref name="ElementSize" />-byte elements.</param>
public sealed record WriteChunkFieldOperation(
    Int3 Position,
    string Key,
    int ElementSize,
    int Start,
    ReadOnlyMemory<byte> Values) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.WriteChunkField;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Stores one element in every voxel of a box, in global voxel coordinates, for a per-voxel rollback chunk field.
/// </summary>
/// <remarks>
///     Voxels in chunks that do not exist are skipped, and the fill never creates a chunk. It creates the field's
///     storage in each chunk the box touches. <see cref="Value" /> uses the encoding of
///     <see cref="WriteChunkFieldOperation.Values" />. Replay fails the same way when the key does not resolve.
/// </remarks>
/// <param name="Min">Inclusive minimum corner, in global voxel coordinates.</param>
/// <param name="Max">Inclusive maximum corner, in global voxel coordinates.</param>
/// <param name="Key">The field's registered key.</param>
/// <param name="ElementSize">The size of one element, in bytes.</param>
/// <param name="Value">The element stored in every voxel, exactly <paramref name="ElementSize" /> bytes.</param>
public sealed record FillChunkFieldBoxOperation(
    Int3 Min,
    Int3 Max,
    string Key,
    int ElementSize,
    ReadOnlyMemory<byte> Value) : AtmosOperation
{
    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.FillChunkFieldBox;

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     Sets a voxel's resolved gas and thermal state, with caches and channel order. The operation does not depend on
///     detached mixture identity.
/// </summary>
public sealed record SetVoxelMixtureOperation : AtmosOperation
{
    internal SetVoxelMixtureOperation(AtmosChunk chunk, ushort index)
    {
        Position = chunk.GridPosition;
        LocalVoxelIndex = index;
        Temperature = chunk.Temperature[index];
        Pressure = chunk.TotalPressure[index];
        HeatCapacity = chunk.TotalHeatCapacity[index];
        var gases = new AtmosGasAmount[chunk.ActiveGasCount];
        for (int gas = 0; gas < gases.Length; gas++)
            gases[gas] = new AtmosGasAmount(chunk.ActiveGases[gas].GasId, chunk.ActiveGases[gas].Moles[index]);

        Gases = Array.AsReadOnly(gases);
    }

    internal SetVoxelMixtureOperation(
        Int3 position,
        ushort localVoxelIndex,
        Kelvin temperature,
        Pascal pressure,
        JoulePerKelvin heatCapacity,
        IEnumerable<AtmosGasAmount> gases)
    {
        ArgumentNullException.ThrowIfNull(gases);
        Position = position;
        LocalVoxelIndex = localVoxelIndex;
        Temperature = temperature;
        Pressure = pressure;
        HeatCapacity = heatCapacity;
        Gases = Array.AsReadOnly(gases.ToArray());
    }

    /// <inheritdoc />
    public override AtmosOperationCode Code => AtmosOperationCode.SetVoxelMixture;

    /// <summary>
    ///     Gets the chunk-grid address receiving the resolved mutation.
    /// </summary>
    public Int3 Position { get; }

    /// <summary>
    ///     Gets the canonical flat local voxel index.
    /// </summary>
    public ushort LocalVoxelIndex { get; }

    /// <summary>
    ///     Gets the exact resulting temperature, in kelvins.
    /// </summary>
    public Kelvin Temperature { get; }

    /// <summary>
    ///     Gets the exact resulting cached pressure, in pascals.
    /// </summary>
    public Pascal Pressure { get; }

    /// <summary>
    ///     Gets the exact resulting cached heat capacity, in joules per kelvin.
    /// </summary>
    public JoulePerKelvin HeatCapacity { get; }

    /// <summary>
    ///     Gets all allocated channels at the affected voxel in reduction order, including zero amounts.
    /// </summary>
    public IReadOnlyList<AtmosGasAmount> Gases { get; }

    internal override void Apply(AtmosKernel kernel) => kernel.Apply(this);
}

/// <summary>
///     One resolved species amount in a voxel operation payload.
/// </summary>
/// <param name="GasId">Nonnegative simulation gas ID.</param>
/// <param name="Moles">Stored amount in moles, including zero for retained channels.</param>
public readonly record struct AtmosGasAmount(int GasId, Mole Moles);
/// <summary>
///     One voxel of a simulation: its chunk's grid position and its flat local index.
/// </summary>
/// <param name="Chunk">The chunk-grid address.</param>
/// <param name="LocalVoxelIndex">The canonical flat local voxel index.</param>
public readonly record struct AtmosVoxelAddress(Int3 Chunk, ushort LocalVoxelIndex) : IComparable<AtmosVoxelAddress>
{
    /// <summary>
    ///     Orders addresses by chunk position (<see cref="Int3.CompareXYZ" />), then by voxel index. This is the
    ///     canonical order of <see cref="SetVoxelSetClassificationOperation.Voxels" />.
    /// </summary>
    /// <param name="other">The address to compare with.</param>
    /// <returns>A negative number, zero, or a positive number as this address sorts before, with, or after
    /// <paramref name="other" />.</returns>
    public int CompareTo(AtmosVoxelAddress other)
    {
        int comparison = Int3.CompareXYZ(Chunk, other.Chunk);
        return comparison != 0 ? comparison : LocalVoxelIndex.CompareTo(other.LocalVoxelIndex);
    }
}
