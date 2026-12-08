using Numos.API;
using Numos.CoreSim;

namespace Numos.Workbench;

public sealed partial class WorkbenchSession
{
    /// <summary>
    ///     Creates another simulation in the world.
    /// </summary>
    /// <param name="chunkWidth">Voxels per chunk along X.</param>
    /// <param name="chunkHeight">Voxels per chunk along Y.</param>
    /// <param name="chunkDepth">Voxels per chunk along Z.</param>
    /// <param name="name">A display name, or <see langword="null" /> for `Simulation N`.</param>
    /// <param name="activate">Whether the new simulation becomes the active one.</param>
    /// <returns>The new simulation.</returns>
    /// <exception cref="ArgumentException">The chunk dimensions are invalid.</exception>
    public AtmosSimulation AddSimulation(
        int chunkWidth,
        int chunkHeight,
        int chunkDepth,
        string? name = null,
        bool activate = true)
    {
        return Guard(
            "Could not create the simulation",
            () => AddSimulationCore(chunkWidth, chunkHeight, chunkDepth, name, activate));
    }

    private AtmosSimulation AddSimulationCore(
        int chunkWidth,
        int chunkHeight,
        int chunkDepth,
        string? name,
        bool activate)
    {
        var world = RequireWorld();
        ThrowIfInspecting();
        var simulation = world.CreateSimulation(chunkWidth, chunkHeight, chunkDepth);
        DefinitionRevision++;
        if (string.IsNullOrWhiteSpace(name))
            _simulationNames.Remove(simulation.Id);
        else
            _simulationNames[simulation.Id] = name.Trim();

        ReconcileSimulations();
        if (activate)
            SetActiveSimulation(simulation.Id);

        Info($"Created {GetSimulationName(simulation.Id)} with chunk size {chunkWidth} x {chunkHeight} x {chunkDepth}.");
        return simulation;
    }

    /// <summary>
    ///     Removes a simulation, its chunks, and every link connected to it.
    /// </summary>
    /// <param name="id">The simulation to remove.</param>
    /// <returns><see langword="true" /> when the simulation existed.</returns>
    public bool RemoveSimulation(AtmosSimulationId id)
    {
        return Guard("Could not remove the simulation", () => RemoveSimulationCore(id));
    }

    private bool RemoveSimulationCore(AtmosSimulationId id)
    {
        var world = RequireWorld();
        ThrowIfInspecting();
        if (!world.TryGetSimulation(id, out var simulation))
            return false;

        string name = GetSimulationName(id);
        bool removed = world.DestroySimulation(simulation!);
        DefinitionRevision++;
        ReconcileSimulations();
        if (removed)
            Info($"Removed {name}.");

        return removed;
    }

    /// <summary>
    ///     Makes a simulation the target of chunk and voxel operations that name no simulation.
    /// </summary>
    /// <param name="id">The simulation, or <see langword="null" /> to clear the selection.</param>
    /// <exception cref="ArgumentException">The simulation does not exist.</exception>
    public void SetActiveSimulation(AtmosSimulationId? id)
    {
        var world = RequireWorld();
        if (id is not { } value)
        {
            ActiveSimulationId = null;
            return;
        }

        if (!world.TryGetSimulation(value, out var simulation))
            throw new ArgumentException($"Simulation {value.Index} does not exist.", nameof(id));

        ActiveSimulationId = value;
        _chunkDimensions = simulation!.ChunkDimensions;
    }

    /// <summary>
    ///     Gets the display name of a simulation.
    /// </summary>
    /// <param name="id">The simulation id.</param>
    /// <returns>The stored name, or `Simulation N` when none was set.</returns>
    public string GetSimulationName(AtmosSimulationId id)
    {
        return _simulationNames.GetValueOrDefault(id, $"Simulation {id.Index + 1}");
    }

    /// <summary>
    ///     Sets the display name of a simulation.
    /// </summary>
    /// <param name="id">The simulation id.</param>
    /// <param name="name">The new name. A blank name resets it to `Simulation N`.</param>
    public void SetSimulationName(AtmosSimulationId id, string? name)
    {
        RequireWorld();
        string? normalized = NormalizeSimulationName(name);
        if (normalized == null)
            _simulationNames.Remove(id);
        else
            _simulationNames[id] = normalized;

        DefinitionRevision++;
    }

    /// <summary>
    ///     Trims a display name, or returns <see langword="null" /> for a blank one.
    /// </summary>
    private static string? NormalizeSimulationName(string? name)
    {
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim();
    }

    /// <summary>
    ///     Finds a simulation by id.
    /// </summary>
    public bool TryGetSimulation(AtmosSimulationId id, out AtmosSimulation? simulation)
    {
        simulation = null;
        return World != null && World.TryGetSimulation(id, out simulation);
    }

    /// <summary>
    ///     Finds a simulation by display name, ignoring case.
    /// </summary>
    /// <returns>The first match in id order, or <see langword="null" />.</returns>
    public AtmosSimulation? FindSimulation(string name)
    {
        return Simulations.FirstOrDefault(simulation =>
            string.Equals(GetSimulationName(simulation.Id), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    ///     Corrects the active selection after the set of simulations changes.
    /// </summary>
    /// <remarks>
    ///     The session calls this after each operation that can add or remove simulations. Call it also after other
    ///     code changes the world, for example a replay restore. If the active simulation is missing, the method
    ///     selects the first simulation. The method keeps all names, because a change of timeline position can put a
    ///     removed simulation into the world again.
    /// </remarks>
    public void ReconcileSimulations()
    {
        if (World == null)
            return;

        var simulations = World.Simulations;
        var live = new HashSet<AtmosSimulationId>(simulations.Select(static simulation => simulation.Id));
        if (ActiveSimulationId is not { } active || !live.Contains(active))
            SetActiveSimulation(simulations.Count > 0 ? simulations[0].Id : null);
        else if (World.TryGetSimulation(active, out var current))
            _chunkDimensions = current!.ChunkDimensions;
    }

    /// <summary>
    ///     Gives a new branch a copy of the names of the simulations that are in the world at its fork.
    /// </summary>
    /// <remarks>
    ///     Call it immediately after you make the branch, when <see cref="_simulationNames" /> contains the names of
    ///     the parent. Each branch keeps its own names, because a child can make a simulation with the id of a
    ///     parent simulation from after the fork.
    /// </remarks>
    private void ForkSimulationNames(int childBranchId)
    {
        var names = new Dictionary<AtmosSimulationId, string>();
        foreach (var simulation in World!.Simulations)
        {
            if (_simulationNames.TryGetValue(simulation.Id, out string? name))
                names[simulation.Id] = name;
        }

        _branchSimulationNames[childBranchId] = names;
    }

    /// <summary>
    ///     Sets <see cref="_simulationNames" /> to the names of the selected branch.
    /// </summary>
    private void UseSelectedBranchSimulationNames()
    {
        if (Branches is not { } branches)
            return;

        if (!_branchSimulationNames.TryGetValue(branches.SelectedBranchId, out var names))
        {
            names = [];
            _branchSimulationNames[branches.SelectedBranchId] = names;
        }

        _simulationNames = names;
    }
}
