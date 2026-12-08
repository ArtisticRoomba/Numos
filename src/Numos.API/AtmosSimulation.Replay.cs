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
    ///     Immutable chunk continuation data. It includes the rollback <see cref="ChunkField{T}" /> storage and the
    ///     state of each simulation component that this simulation holds.
    /// </returns>
    /// <remarks>
    ///     Only the grid is captured. World time, configuration, solver enablement, and explicit topology belong to
    ///     <see cref="World" />. For a complete continuation state that replay can start from, use
    ///     <see cref="AtmosWorld.CaptureCheckpoint" />, which also holds the world's standalone gas mixtures. The host
    ///     owns custom-solver closure state. The call waits for a tick that runs on a different thread.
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
    ///         replacement storage before it changes the current state. Existing integration objects and delegates stay
    ///         attached. Chunk handles identify the same positions. You must get the generation-bound voxel mixtures
    ///         again.
    ///     </para>
    ///     <para>
    ///         Numos restores in place each simulation component that the checkpoint lists, so host references to it
    ///         stay correct. It makes a missing one from <see cref="SimulationComponentCatalog" /> and removes a
    ///         component that the checkpoint does not have. Then it resets each component's <c>[NumosScratch]</c>
    ///         members. If a failure occurs before Numos installs the state, such as a component setter that throws,
    ///         the simulation stays as it was. A saved schema fingerprint that is different from that of the registered
    ///         class does not stop the restore.
    ///     </para>
    ///     <para>
    ///         The checkpoint holds no configuration. Numos builds the pressure and heat capacity caches of the
    ///         restored chunks again from the current configuration of the world.
    ///     </para>
    ///     <para>
    ///         Numos calls <see cref="IAtmosWorldSolver.OnRestored" /> on each custom <see cref="IAtmosWorldSolver" />
    ///         stage after the state is in place. An exception from it goes to the caller, and the restored state
    ///         stays.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException">The checkpoint is null.</exception>
    /// <exception cref="ArgumentException">
    ///     The checkpoint is not compatible with this simulation, or it holds a component key that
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