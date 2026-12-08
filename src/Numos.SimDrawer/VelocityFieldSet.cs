using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.SimDrawer;

/// <summary>
///     Contains the velocity arrays of each chunk for one frame build.
/// </summary>
/// <remarks>
///     Numos does not store velocity. A <see cref="ChunkVelocityReader" /> calculates the arrays of each chunk from a
///     snapshot that has <see cref="RequiredFields" />. A snapshot without those fields, or a snapshot that the reader
///     rejects, has no arrays, so its voxels have NaN velocity.
/// </remarks>
internal sealed class VelocityFieldSet
{
    /// <summary>
    ///     The snapshot fields that the reader calculates velocity from.
    /// </summary>
    internal const AtmosChunkSnapshotFields RequiredFields =
        AtmosChunkSnapshotFields.Gases | AtmosChunkSnapshotFields.SolverArrays;

    private readonly Dictionary<Int3, VelocityField> _fields = [];

    private VelocityFieldSet()
    {
    }

    /// <summary>
    ///     Gets the velocity arrays of each snapshot in scope that has the fields and that the reader accepted.
    /// </summary>
    internal IEnumerable<VelocityField> Fields => _fields.Values;

    /// <summary>
    ///     Calculates the velocity arrays of the snapshots that have <see cref="RequiredFields" />.
    /// </summary>
    /// <param name="snapshots">All snapshots of the frame.</param>
    /// <param name="scope">
    ///     The chunks to calculate, or <see langword="null" /> for all of them. A velocity range uses all chunks.
    /// </param>
    /// <param name="config">The configuration that supplies the molar masses.</param>
    /// <param name="reader">Calculates the arrays, or <see langword="null" /> when the host supplied no reader.</param>
    /// <returns>
    ///     The set, or <see langword="null" /> when there is no reader or no snapshot in scope has the fields.
    /// </returns>
    public static VelocityFieldSet? Build(
        IReadOnlyCollection<AtmosChunkSnapshot> snapshots,
        IReadOnlySet<Int3>? scope,
        AtmosConfig config,
        ChunkVelocityReader? reader)
    {
        if (reader == null)
            return null;

        VelocityFieldSet? set = null;
        foreach (var snapshot in snapshots)
        {
            if (!snapshot.HasFields(RequiredFields) || (scope != null && !scope.Contains(snapshot.GridPosition)))
                continue;

            set ??= new VelocityFieldSet();

            int voxelCount = snapshot.Dimensions.X * snapshot.Dimensions.Y * snapshot.Dimensions.Z;
            var field = new VelocityField(new float[voxelCount], new float[voxelCount], new float[voxelCount]);
            if (reader(in snapshot, config, field.X, field.Y, field.Z))
                set._fields[snapshot.GridPosition] = field;
        }

        return set;
    }

    /// <summary>
    ///     Gets the velocity arrays of one chunk.
    /// </summary>
    public bool TryGet(Int3 position, out VelocityField field)
    {
        return _fields.TryGetValue(position, out field);
    }
}

/// <summary>
///     The velocity of each voxel of one chunk, in meters per second, with one array for each axis.
/// </summary>
internal readonly record struct VelocityField(float[] X, float[] Y, float[] Z);
