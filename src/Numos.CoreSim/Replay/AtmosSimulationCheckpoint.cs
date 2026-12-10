using System.Runtime.InteropServices;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim.Replay;

/// <summary>
///     Holds the detached grid state of one simulation: its chunk dimensions and every chunk's continuation data.
/// </summary>
/// <remarks>
///     <para>
///         Time, configuration, and the solver pipeline are part of the world, so they are in the world checkpoint that
///         contains this one, not here. Restore uses this data with an existing compatible simulation, so host
///         integrations and custom solver implementations stay where they are. The checkpoint does not include
///         delegates, detached mixture identity, presentation state, and other host-owned state. It includes the
///         simulation's <c>[SimulationComponent]</c> state in <see cref="SimulationComponents" />.
///     </para>
///     <para>
///         The generator makes this type from the kernel's <see cref="NumosSerializeAttribute" /> members. The chunk
///         list is capture-only: a restore replaces all of the kernel's chunks, and the kernel does that work.
///     </para>
/// </remarks>
[NumosSnapshotOf(typeof(AtmosKernel))]
public sealed partial class AtmosSimulationCheckpoint
{
    /// <summary>
    ///     Identifies the in-memory checkpoint schema used to interpret this data.
    /// </summary>
    /// <remarks>
    ///     The version history of the grid checkpoint is in <c>docs/deterministic_replay.md</c>, under "Checkpoints
    ///     store continuation state".
    /// </remarks>
    public const int CurrentFormatVersion = 13;

    /// <summary>
    ///     Identifies the structural and deterministic-math contract required to restore this data.
    /// </summary>
    /// <remarks>
    ///     The version history is in <c>docs/deterministic_replay.md</c>, adjacent to the format history.
    /// </remarks>
    public const int CurrentCompatibilityVersion = 7;

    // Every member is immutable once constructed, so the digest only needs computing once. The flag is written after
    // the digest so a reader that sees it set also sees the digest.
    [NumosIgnore]
    private ulong _digest;

    [NumosIgnore]
    private volatile bool _hasDigest;

    /// <summary>
    ///     Gets the checkpoint schema version.
    /// </summary>
    [NumosSerialize]
    public int FormatVersion { get; private set; } = CurrentFormatVersion;

    /// <summary>
    ///     Gets the deterministic simulation compatibility version.
    /// </summary>
    [NumosSerialize]
    public int CompatibilityVersion { get; private set; } = CurrentCompatibilityVersion;

    /// <summary>
    ///     Gets the state of each simulation component that the simulation had, in ordinal key order.
    /// </summary>
    /// <remarks>
    ///     A restore writes each entry into the receiving simulation's component in place, makes a missing component
    ///     from the component catalog, and removes a component that the list does not contain. The component catalog
    ///     must contain each key.
    /// </remarks>
    [NumosSerialize]
    public IReadOnlyList<AtmosComponentCheckpoint> SimulationComponents
    {
        get;
        internal set => field = StateArray.Wrap(value);
    } = StateArray<AtmosComponentCheckpoint>.Empty;

    /// <summary>
    ///     Bytes in copied chunk and solver arrays, excluding managed object headers and keys.
    /// </summary>
    public long PayloadBytes => Chunks.Sum(static chunk => chunk.PayloadBytes);

    /// <summary>
    ///     Computes a digest of this grid state without access to a live simulation.
    /// </summary>
    /// <returns>
    ///     A non-cryptographic XxHash3 64-bit digest, for divergence detection and not for authentication.
    /// </returns>
    /// <remarks>
    ///     The digest covers grid state only, and is the hash of exactly the bytes the checkpoint saves as. Use the
    ///     owning world's state hash when timeline position, configuration, solver enablement, or topology must match
    ///     too.
    /// </remarks>
    public ulong ComputeStateHash()
    {
        if (!_hasDigest)
        {
            _digest = NumosState.ComputeHash(this);
            _hasDigest = true;
        }

        return _digest;
    }

    partial void OnDecoded()
    {
        if (FormatVersion != CurrentFormatVersion)
            throw new InvalidDataException("The simulation checkpoint schema is unsupported.");

        if (CompatibilityVersion != CurrentCompatibilityVersion)
            throw new InvalidDataException("The simulation checkpoint compatibility version is unsupported.");

        // The key catalog is in Numos.API, which examines each key when it decodes a world checkpoint and again on
        // restore.
        string? previous = null;
        foreach (var component in SimulationComponents)
        {
            if (string.IsNullOrWhiteSpace(component.Key) ||
                previous is not null && string.CompareOrdinal(previous, component.Key) >= 0)
            {
                throw new InvalidDataException(
                    "The simulation checkpoint's components have a blank key, a duplicate key, or the wrong order.");
            }

            previous = component.Key;
        }
    }
}

/// <summary>
///     Holds the state of one simulation component, as its generated state walker writes it.
/// </summary>
/// <param name="Key">The <c>[SimulationComponent]</c> key.</param>
/// <param name="State">
///     The component's state payload: its marked members as field-id records, the same encoding that solver state uses.
///     Without the component class, the payload is opaque, so the state hash covers these bytes as they are.
/// </param>
public readonly partial record struct AtmosComponentCheckpoint(
    [property: NumosSerialize] string Key,
    [property: NumosSerialize] ReadOnlyMemory<byte> State)
{
    /// <summary>
    ///     Gets the schema fingerprint of the component class that wrote <see cref="State" />, or 0 when it was not
    ///     recorded.
    /// </summary>
    /// <remarks>
    ///     A restore compares it with the fingerprint of the class registered for <see cref="Key" />. With
    ///     <c>AtmosSchemaCheck.Tolerant</c> (the default), a difference does not stop the restore. With
    ///     <c>AtmosSchemaCheck.Strict</c>, the restore throws <see cref="InvalidOperationException" />.
    /// </remarks>
    [NumosSerialize]
    public ulong SchemaFingerprint { get; init; }
}

/// <summary>
///     Holds the exact continuation data for one chunk.
/// </summary>
/// <remarks>
///     <para>
///         Generated from the <see cref="NumosSerializeAttribute" /> members of the live chunk, which define its
///         members, capture, restore, hash, equality, and wire layout. To checkpoint more chunk state, mark the live
///         member. Nothing here changes.
///     </para>
///     <para>
///         Gas-channel order is retained because floating-point reductions can observe that order.
///         This is continuation data, not a compact presentation snapshot. For display, use
///         <see cref="AtmosChunkSnapshot" /> instead.
///     </para>
/// </remarks>
[NumosSnapshotOf(typeof(AtmosChunk))]
public sealed partial class AtmosChunkCheckpoint
{
    /// <summary>
    ///     Gets bytes occupied by copied chunk and solver values, excluding object headers and keys.
    /// </summary>
    public long PayloadBytes => FlatArrayPayloadBytes +
                                ActiveAirIndices.Count * 2L +
                                Gases.Sum(static gas => 4L + gas.Moles.Count * 4L) +
                                SolverArraysPayloadBytes();

    // This method uses an indexed loop, because an enumerator on a nonempty list allocates, and a save adds the payload
    // sizes of all chunks.
    private long SolverArraysPayloadBytes()
    {
        IReadOnlyList<AtmosSolverArraySnapshot> arrays = SolverArrays;
        long bytes = 0;
        for (int index = 0; index < arrays.Count; index++)
            bytes += arrays[index].PayloadBytes;

        return bytes;
    }

    /// <summary>
    ///     Creates a new live chunk holding this checkpoint's state, for a chunk the receiving grid doesn't have.
    /// </summary>
    /// <returns>A chunk with a fresh generation. The caller owns its pooled storage.</returns>
    internal AtmosChunk Materialize()
    {
        var chunk = new AtmosChunk(Dimensions.X, Dimensions.Y, Dimensions.Z);
        chunk.InitializeConstructed(Position);
        try
        {
            RestoreInto(chunk);
            return chunk;
        }
        catch
        {
            chunk.Release();
            throw;
        }
    }

    /// <exception cref="ArgumentException">
    ///     A blocked-face mask sets a reserved bit, a permeability does not pass
    ///     <see cref="VoxelPermeability.IsValid" />, an occupied volume is not finite, or a solid or void voxel has a
    ///     mask, a permeability of less than 1 or an occupied volume other than 0. The restore then fails before the
    ///     chunk gets to a grid.
    /// </exception>
    partial void OnRestored(AtmosChunk live)
    {
        if ((FindFaceDataError() ?? FindOccupiedVolumeError()) is { } error)
            throw new ArgumentException(error, nameof(live));

        // Vacuum flags are derived from the pressures rather than stored.
        ReadOnlySpan<float> pressures = live.TotalPressure.AsSpan();
        Span<bool> isVacuum = live.IsVacuum.AsSpan();
        for (int index = 0; index < pressures.Length; index++)
            isVacuum[index] = pressures[index] <= 0f;

        live.RebuildRestrictedVoxelCount();
        live.RebuildOccupiedVoxelCount();
        live.MarkChanged();
    }

    // Only air voxels have face data, so each stage can ignore the mask and permeability of a solid or void voxel. Most
    // chunks have no face data, so each scan goes past runs of default values and examines only the voxels between
    // them.
    private string? FindFaceDataError()
    {
        ReadOnlySpan<int> classifications = SpanOf(Classifications);
        ReadOnlySpan<byte> masks = MemoryMarshal.AsBytes(SpanOf(BlockedFaces));
        for (int index = NextExcept(masks, (byte)VoxelFaces.None, 0); index >= 0;
             index = NextExcept(masks, (byte)VoxelFaces.None, index + 1))
        {
            if (!VoxelFaceDirections.IsValid((VoxelFaces)masks[index]))
                return $"The blocked-face mask of voxel {index} sets a reserved bit.";

            if (!VoxelClassification.IsAirRoom(classifications[index]))
                return $"Voxel {index} is solid or void but has blocked faces.";
        }

        // Only the bit pattern of 1f is equal to 1f, so a bitwise scan ignores all open voxels and no other voxel.
        ReadOnlySpan<float> permeabilities = SpanOf(Permeability);
        ReadOnlySpan<int> permeabilityBits = MemoryMarshal.Cast<float, int>(permeabilities);
        int open = BitConverter.SingleToInt32Bits(VoxelPermeability.Open);
        for (int index = NextExcept(permeabilityBits, open, 0); index >= 0;
             index = NextExcept(permeabilityBits, open, index + 1))
        {
            if (!VoxelPermeability.IsValid(permeabilities[index]))
                return $"The permeability of voxel {index} is not a normal float in (0, 1].";

            if (!VoxelClassification.IsAirRoom(classifications[index]))
                return $"Voxel {index} is solid or void but has a permeability below 1.";
        }

        return null;
    }

    // A restore keeps the rule that the classification setters keep: only air voxels hold an occupied volume. Each scan
    // skips runs of +0 bits, so a chunk without occupied volume costs one vector scan per field.
    private string? FindOccupiedVolumeError()
    {
        ReadOnlySpan<int> classifications = SpanOf(Classifications);
        return FindOccupiedVolumeError(SpanOf(HostOccupiedVolume), classifications, "host") ??
               FindOccupiedVolumeError(SpanOf(StageOccupiedVolume), classifications, "stage");
    }

    private static string? FindOccupiedVolumeError(
        ReadOnlySpan<float> volumes, ReadOnlySpan<int> classifications, string owner)
    {
        ReadOnlySpan<int> bits = MemoryMarshal.Cast<float, int>(volumes);
        for (int index = NextExcept(bits, 0, 0); index >= 0; index = NextExcept(bits, 0, index + 1))
        {
            float volume = volumes[index];
            if (!float.IsFinite(volume))
                return $"The {owner} occupied volume of voxel {index} is not finite.";

            if (volume != 0f && !VoxelClassification.IsAirRoom(classifications[index]))
                return $"Voxel {index} is solid or void but has a {owner} occupied volume.";
        }

        return null;
    }

    private static int NextExcept<T>(ReadOnlySpan<T> values, T skipped, int start) where T : unmanaged, IEquatable<T>
    {
        int offset = values[start..].IndexOfAnyExcept(skipped);
        return offset < 0 ? -1 : start + offset;
    }

    // Generated members contain a StateArray, so the copy occurs only for a list from a different source.
    private static ReadOnlySpan<T> SpanOf<T>(IReadOnlyList<T> values)
    {
        return values is StateArray<T> owned ? owned.Span : values.ToArray();
    }

    /// <summary>
    ///     Examines a chunk that the reader decoded from bytes, because the reader accepts all data as it is.
    /// </summary>
    /// <exception cref="InvalidDataException">
    ///     A length does not agree with the dimensions, the dimensions are not valid, or the face data or occupied
    ///     volumes are not valid: a mask sets a reserved bit, a permeability fails
    ///     <see cref="VoxelPermeability.IsValid" />, an occupied volume is not finite, or a solid or void voxel has face
    ///     data or an occupied volume.
    /// </exception>
    partial void OnDecoded()
    {
        if (Dimensions.X <= 0 || Dimensions.Y <= 0 || Dimensions.Z <= 0)
            throw new InvalidDataException("Chunk dimensions must be positive.");

        long voxels = (long)Dimensions.X * Dimensions.Y * Dimensions.Z;
        if (voxels > AtmosChunkConstants.MaximumVoxelCount)
            throw new InvalidDataException("Chunk dimensions hold more voxels than a chunk can address.");

        CheckFlatArrayLengths(voxels);
        if ((FindFaceDataError() ?? FindOccupiedVolumeError()) is { } error)
            throw new InvalidDataException(error);

        // Only the active prefix is captured, so this member is bounded by the voxel count and not equal to it.
        if (ActiveAirIndices.Count > voxels)
            throw new InvalidDataException("The active air voxel count is invalid.");

        foreach (var gas in Gases)
        {
            if (gas.Moles.Count != voxels)
                throw new InvalidDataException("A gas channel does not match the chunk's dimensions.");
        }

        foreach (var array in SolverArrays)
        {
            int expected = array.Field.GetLength((int)voxels);
            if (array.Length != expected)
            {
                throw new InvalidDataException(
                    $"Chunk field '{array.Key}' has {array.Length} elements, but the registered field needs {expected}.");
            }
        }
    }
}

/// <summary>
///     One detached structure-of-arrays gas channel, limited to valid voxel entries rather than pooled capacity.
/// </summary>
public sealed partial class AtmosGasChannelCheckpoint
{
    internal AtmosGasChannelCheckpoint(GasChannel channel, int voxelCount)
    {
        GasId = channel.GasId;
        Moles = StateArray.Copy<float>(channel.Moles.AsSpan(0, voxelCount));
    }

    // For the generated reader.
    private AtmosGasChannelCheckpoint()
    {
    }

    /// <summary>
    ///     Gets the simulation gas ID; the channel’s list position determines reduction order.
    /// </summary>
    [NumosSerialize]
    public int GasId { get; private set; }

    /// <summary>
    ///     Gets gas amounts in moles, indexed by the chunk’s flat voxel index.
    /// </summary>
    [NumosSerialize]
    public IReadOnlyList<float> Moles { get; private set => field = StateArray.Wrap(value); } = StateArray<float>.Empty;
}
