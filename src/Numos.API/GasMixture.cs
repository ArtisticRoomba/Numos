using JetBrains.Annotations;
using Numos.CoreSim.Replay;

namespace Numos.API;

/// <summary>
///     A standalone gas mixture that is part of one world, for canisters and other portable or arbitrary-volume
///     containers.
/// </summary>
/// <remarks>
///     <para>
///         Make one with <see cref="AtmosWorld.CreateGasMixture" />. The <c>Remove</c> members and
///         <see cref="IGasMixture.Clone" /> also return one.
///     </para>
///     <para>
///         Dispose the mixture when you finish with it. It has no finalizer, so a mixture that you do not dispose stays
///         in the world until you dispose the world or a restore removes it. While it exists,
///         <see cref="AtmosSimulation.RestoreCheckpoint" /> throws.
///     </para>
///     <para>
///         A handle does not operate after a restore removes its mixture, and its members then throw
///         <see cref="InvalidOperationException" />. It operates again if a later restore makes that mixture again. A
///         handle does not operate in a different world, such as a world that loads a saved replay. Save
///         <see cref="Id" /> and call <see cref="AtmosWorld.TryGetGasMixture" /> to get a new handle. Two or more
///         handles can identify one mixture. When you dispose one of them, Numos releases the mixture, and the other
///         handles do not operate.
///     </para>
/// </remarks>
[PublicAPI]
public sealed class GasMixture : IInternalGasMixture, IDisposable
{
    internal GasMixture(AtmosWorld world, int slot, uint generation)
    {
        World = world;
        Slot = slot;
        Generation = generation;
    }

    internal int Slot { get; }

    internal uint Generation { get; }

    /// <summary>
    ///     Gets whether <see cref="Dispose" /> ran. The world reads and writes it while holding its mixture gate.
    /// </summary>
    internal bool IsDisposed { get; set; }

    /// <summary>
    ///     Gets the value-only identifier of the allocation that this handle names.
    /// </summary>
    /// <remarks>
    ///     The identifier never changes and never throws, also after <see cref="Dispose" />. It then names nothing.
    /// </remarks>
    /// <example>
    ///     <code>
    ///     GasMixtureId saved = canister.Id;
    ///     // Later, possibly in a world that loaded a replay of this one:
    ///     if (world.TryGetGasMixture(saved, out GasMixture? restored))
    ///         restored.AddGas("Oxygen", 1f, 293.15f);
    ///     </code>
    /// </example>
    public GasMixtureId Id => new(Slot, Generation);

    /// <summary>
    ///     The address that explicit links use to connect this mixture to a voxel or to another mixture.
    /// </summary>
    /// <remarks>
    ///     Pass it to <see cref="AtmosWorld.CreatePortal" /> or <see cref="AtmosWorld.CreateLinks" />. Disposing the
    ///     mixture destroys every link set that uses it.
    /// </remarks>
    /// <example>
    ///     <code>
    ///     using GasMixture canister = world.CreateGasMixture(0.1f);
    ///     AtmosPortalHandle valve = world.CreatePortal(canister.CellRef, simulation.GetCellRef(chunk, 0));
    ///     </code>
    /// </example>
    /// <exception cref="ObjectDisposedException">The mixture or its world has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The handle is stale.</exception>
    public AtmosCellRef CellRef => World.GetMixtureCellRef(this);

    /// <summary>
    ///     Releases the mixture, destroys the explicit links that use it, and disposes this handle.
    /// </summary>
    /// <remarks>
    ///     A second call, a call after you dispose the world, and a call on a handle that does not operate only mark
    ///     this handle disposed.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Called from a solver callback while a tick is executing.</exception>
    public void Dispose()
    {
        World.ReleaseMixture(this);
    }

    /// <inheritdoc />
    public AtmosWorld World { get; }

    /// <summary>
    ///     The container volume, in cubic metres (m³).
    /// </summary>
    /// <remarks>
    ///     Changing the volume keeps the stored gas and temperature, so pressure scales inversely with it.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The assigned volume is not positive and finite.</exception>
    /// <exception cref="InvalidOperationException">
    ///     The resulting pressure is not finite, or the handle is stale. The previous volume is kept.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The mixture or its world has been disposed.</exception>
    public float Volume
    {
        get => World.GetMixtureVolume(this);
        set => World.SetMixtureVolume(this, value);
    }

    /// <inheritdoc />
    public float Temperature
    {
        get => World.GetMixtureTemperature(this);
        set => World.SetMixtureTemperature(this, value);
    }

    /// <inheritdoc />
    public float Pressure => World.GetMixturePressure(this);

    /// <inheritdoc />
    public float TotalMoles => World.GetMixtureTotalMoles(this);

    /// <inheritdoc />
    public int ActiveGasCount => World.GetMixtureActiveGasCount(this);

    /// <inheritdoc />
    public float GetMoles(int gasId)
    {
        return World.GetMixtureMoles(this, gasId);
    }

    /// <inheritdoc />
    public void SetMoles(int gasId, float moles)
    {
        World.SetMixtureMoles(this, gasId, moles);
    }

    /// <summary>
    ///     Sets gas quantities in one operation.
    /// </summary>
    /// <param name="amounts">
    ///     The gas IDs from the registry and their finite, nonnegative quantities in moles.
    ///     The mixture uses the last quantity for each ID. A quantity of zero removes the gas.
    ///     An empty list makes no change.
    /// </param>
    /// <remarks>
    ///     The mixture keeps its temperature and the quantities of other gases.
    ///     The mixture also keeps all its gas quantities if the new totals overflow or an entry is incorrect.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     The registry has no entry for a gas ID, or a quantity is negative or nonfinite.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     The handle no longer identifies a mixture, or the mixture totals overflow.
    /// </exception>
    public void SetMoles(ReadOnlySpan<AtmosGasAmount> amounts)
    {
        World.SetMixtureMoles(this, amounts);
    }

    /// <inheritdoc />
    public void AdjustMoles(int gasId, float deltaMoles)
    {
        World.AdjustMixtureMoles(this, gasId, deltaMoles);
    }

    /// <inheritdoc />
    public void AddGas(int gasId, float moles, float temperature)
    {
        World.AddGasToMixture(this, gasId, moles, temperature);
    }

    /// <inheritdoc />
    public float GetMoles(string gasName)
    {
        return World.GetMixtureMoles(this, gasName);
    }

    /// <inheritdoc />
    public void SetMoles(string gasName, float moles)
    {
        World.SetMixtureMoles(this, gasName, moles);
    }

    /// <inheritdoc />
    public void AdjustMoles(string gasName, float deltaMoles)
    {
        World.AdjustMixtureMoles(this, gasName, deltaMoles);
    }

    /// <inheritdoc />
    public void AddGas(string gasName, float moles, float temperature)
    {
        World.AddGasToMixture(this, gasName, moles, temperature);
    }

    /// <inheritdoc />
    public void Clear()
    {
        World.ClearMixture(this);
    }

    /// <inheritdoc />
    public GasMixture Remove(float moles)
    {
        return World.RemoveFromMixture(this, moles);
    }

    /// <inheritdoc />
    public GasMixture RemoveRatio(float ratio)
    {
        return World.RemoveRatioFromMixture(this, ratio);
    }

    /// <inheritdoc />
    public GasMixture RemoveVolume(float volume)
    {
        return World.RemoveVolumeFromMixture(this, volume);
    }

    /// <inheritdoc />
    public float TransferTo(IGasMixture destination, float moles)
    {
        return World.TransferMixture(this, destination, moles);
    }

    /// <inheritdoc />
    public float TransferRatioTo(IGasMixture destination, float ratio)
    {
        return World.TransferMixtureRatio(this, destination, ratio);
    }

    /// <inheritdoc />
    public GasMixture Clone()
    {
        return World.CloneMixture(this);
    }

    /// <inheritdoc />
    public GasMixtureSnapshot GetSnapshot()
    {
        return World.GetMixtureSnapshot(this);
    }

    /// <summary>
    ///     Sets each field to its minimum if the mixture stores NaN or a value below that minimum.
    /// </summary>
    /// <param name="minimums">Per-voxel rollback fields and their minimum values. A minimum cannot be NaN.</param>
    /// <remarks>
    ///     The pool keeps its lock for all the updates. During recording, the world records external writes in the
    ///     order of <paramref name="minimums" />.
    /// </remarks>
    public void RaiseFieldValues(ReadOnlySpan<(ChunkField<float> Field, float Minimum)> minimums)
    {
        World.RaiseMixtureFieldValues(this, minimums);
    }
}
