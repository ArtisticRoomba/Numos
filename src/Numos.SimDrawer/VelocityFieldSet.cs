using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.Maths;

namespace Numos.SimDrawer;

/// <summary>
///     Holds the per-chunk velocity arrays for one frame build.
/// </summary>
/// <remarks>
///     Velocity is not stored. A <see cref="ChunkVelocityReader" /> computes each chunk's arrays from a snapshot taken
///     with <see cref="RequiredFields" />. A snapshot without those fields, or one the reader rejects, gets no arrays,
///     so its voxels read NaN velocity.
/// </remarks>
internal sealed class VelocityFieldSet
{
    /// <summary>
    ///     The snapshot fields that velocity derives from.
    /// </summary>
    internal const AtmosChunkSnapshotFields RequiredFields =
        AtmosChunkSnapshotFields.Gases | AtmosChunkSnapshotFields.SolverArrays;

    private readonly Dictionary<Int3, VelocityField> _fields = [];

    private VelocityFieldSet()
    {
    }

    /// <summary>
    ///     Gets the velocity arrays of every snapshot that holds the fields they derive from.
    /// </summary>
    internal IEnumerable<VelocityField> Fields => _fields.Values;

    /// <summary>
    ///     Derives the velocity arrays of the snapshots that hold <see cref="RequiredFields" />.
    /// </summary>
    /// <param name="snapshots">Every snapshot of the frame.</param>
    /// <param name="scope">
    ///     The chunks to derive, or <see langword="null" /> for all of them. A velocity range needs every chunk.
    /// </param>
    /// <param name="config">The configuration that supplies the molar masses.</param>
    /// <param name="reader">Computes the arrays, or <see langword="null" /> when the host supplied none.</param>
    /// <returns>
    ///     The set, or <see langword="null" /> when there is no reader or no snapshot in scope holds the fields.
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
///     The velocity of every voxel of one chunk, in metres per second, one array per axis.
/// </summary>
internal readonly record struct VelocityField(float[] X, float[] Y, float[] Z);
