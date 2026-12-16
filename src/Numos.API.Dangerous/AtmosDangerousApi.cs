using Numos.Collections;

namespace Numos.API.Dangerous;

/// <summary>
///     Gives unrecorded host access to the storage of custom chunk fields.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="GetChunkField{T}" /> gives the live array of a field outside a tick, also for transient fields.
///         The recorded host writes (<see cref="AtmosSimulation.SetChunkData{T}" /> and the related methods) accept
///         only rollback fields.
///     </para>
/// </remarks>
public readonly struct AtmosDangerousApi
{
    private readonly AtmosSimulation _simulation;

    internal AtmosDangerousApi(AtmosSimulation simulation)
    {
        _simulation = simulation;
    }

    /// <summary>
    ///     Gets the live storage of a chunk for a custom field, and makes the storage if the chunk has none.
    /// </summary>
    /// <typeparam name="T">The field's element type.</typeparam>
    /// <param name="chunk">The chunk that owns the storage.</param>
    /// <param name="field">The field to access.</param>
    /// <returns>
    ///     A writable view of the same array that solvers get through <see cref="AtmosSolverChunk.Get{T}" />. Per-voxel
    ///     fields use <see cref="AtmosSimulation.ChunkDimensions" />. Fixed-length fields are one-dimensional.
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         The recording does not include writes through the view, so a recording replays to a different state.
    ///         Write rollback fields before the host captures the starting checkpoint. After that, write only from
    ///         deterministic solver callbacks.
    ///     </para>
    ///     <para>
    ///         When this method makes the storage of a rollback field, the state hash changes, so a read through this
    ///         method can change recorded state. Use <see cref="AtmosSimulation.TryGetChunkField{T}" /> to read and not
    ///         make storage.
    ///     </para>
    ///     <para>
    ///         The array stays live until the host unregisters the chunk or restores a checkpoint. After each of these,
    ///         call this method again.
    ///     </para>
    ///     <para>
    ///         Call this method again for each batch of writes. Each call for a rollback field increases the revision
    ///         of the chunk. A write through an array that you kept from an earlier call does not change the revision,
    ///         so snapshot consumers do not see that write.
    ///     </para>
    ///     <para>
    ///         While a world tick runs, only the thread of the tick can call this method. A different thread gets an
    ///         <see cref="InvalidOperationException" /> and does not wait for the lock that the tick holds.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="field" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     A tick is running and the caller is not the tick's thread.
    /// </exception>
    /// <exception cref="KeyNotFoundException">The chunk is not registered.</exception>
    /// <exception cref="ObjectDisposedException">The simulation is disposed.</exception>
    /// <example>
    ///     <code>
    ///     simulation.Dangerous().GetChunkField(chunk, FireData.Exposure)[new Int3(0, 0, 0)] = 1f;
    ///     var checkpoint = simulation.CaptureCheckpoint(); // includes the seeded value for rollback fields
    ///     </code>
    /// </example>
    public FlatArray<T> GetChunkField<T>(AtmosChunkHandle chunk, ChunkField<T> field)
    {
        FlatArray<T> values = _simulation.GetOrCreateChunkField(chunk, field);
        _simulation.World.NoteDangerousAccess();
        return values;
    }
}