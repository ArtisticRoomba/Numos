using Numos.CoreSim.Replay;

namespace Numos.API;

public sealed partial class AtmosSimulation
{
    /// <summary>
    ///     Gets whether the owning world is reconstructing recorded history.
    /// </summary>
    /// <remarks>
    ///     Custom solvers still run during replay. Use this flag to suppress host side effects such as audio, gameplay
    ///     events, and telemetry while preserving their deterministic simulation mutations.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    public bool IsReplaying
    {
        get
        {
            ThrowIfDisposed();
            return World.IsReplaying;
        }
    }

    /// <summary>
    ///     Captures this simulation's grid state at an idle boundary.
    /// </summary>
    /// <returns>
    ///     Immutable chunk continuation data, including rollback <see cref="ChunkField{T}" /> storage and the state of
    ///     every simulation component this simulation holds.
    /// </returns>
    /// <remarks>
    ///     Only the grid is captured. World time, configuration, solver enablement, and explicit topology belong to
    ///     <see cref="World" />. For a complete continuation state that replay can start from, use
    ///     <see cref="AtmosWorld.CaptureCheckpoint" />, which also holds the world's standalone gas mixtures. The host
    ///     owns custom-solver closure state. The call waits for a tick that runs on another thread.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">Called during a solver tick.</exception>
    public AtmosSimulationCheckpoint CaptureCheckpoint()
    {
        lock (World.Gate)
        {
            ThrowIfDisposed();
            return GridCheckpoint;
        }
    }

    /// <summary>
    ///     Restores grid state captured by <see cref="CaptureCheckpoint" /> into this compatible simulation.
    /// </summary>
    /// <param name="checkpoint">Detached grid state with matching chunk dimensions.</param>
    /// <remarks>
    ///     <para>
    ///         World time, configuration, and solver enablement stay as they are. Numos validates compatibility and
    ///         replacement storage before it changes live state. Existing integration objects and delegates stay
    ///         attached. Chunk handles still identify positions. Generation-bound voxel mixtures must be reacquired.
    ///     </para>
    ///     <para>
    ///         Numos restores each simulation component the checkpoint lists in place, so host references to it stay
    ///         valid. It creates a missing one from <see cref="SimulationComponentCatalog" /> and drops a component
    ///         the checkpoint lacks. Then it resets each component's <c>[NumosScratch]</c> members. A failure before
    ///         Numos installs the state, such as a component setter that throws, leaves the simulation as it was.
    ///         A saved schema fingerprint that differs from the registered class does not stop the restore.
    ///     </para>
    ///     <para>
    ///         The checkpoint holds no configuration. Numos rebuilds the pressure and heat capacity caches of the
    ///         restored chunks from the world's current configuration.
    ///     </para>
    ///     <para>
    ///         Custom <see cref="IAtmosWorldSolver" /> stages get <see cref="IAtmosWorldSolver.OnRestored" /> after the
    ///         state is in place. An exception from it propagates, and the restored state stays.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The checkpoint is null.</exception>
    /// <exception cref="ArgumentException">
    ///     The checkpoint is incompatible with this simulation, or it holds a component key that
    ///     <see cref="SimulationComponentCatalog" /> does not know.
    /// </exception>
    /// <exception cref="ObjectDisposedException">The simulation has been disposed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     This is called during a solver tick, or the world is recording or replaying, has other simulations, has
    ///     explicit topology, or has a live <see cref="GasMixture" />. Outside a solver tick, restore an
    ///     <see cref="AtmosWorldCheckpoint" /> through <see cref="World" /> instead. A mixture that
    ///     <see cref="IGasMixture.Remove" /> or <see cref="IGasMixture.Clone" /> returned counts until it is disposed.
    /// </exception>
    public void RestoreCheckpoint(AtmosSimulationCheckpoint checkpoint)
    {
        ThrowIfDisposed();
        World.RestoreSimulationCheckpoint(this, checkpoint);
    }
}