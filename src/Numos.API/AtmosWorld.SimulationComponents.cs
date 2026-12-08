using Numos.CoreSim;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.API;

public sealed partial class AtmosWorld
{
    /// <summary>
    ///     Examines the component entries of each grid in the checkpoint before the restore changes anything.
    /// </summary>
    private static void ValidateSimulationComponents(AtmosWorldCheckpoint checkpoint)
    {
        foreach (var saved in checkpoint.Simulations)
            ValidateComponentEntries(saved.Checkpoint.SimulationComponents, "world checkpoint", nameof(checkpoint));
    }

    /// <summary>
    ///     Makes sure that each key is registered and each payload is a well-formed record.
    /// </summary>
    /// <param name="entries">The component entries of one grid checkpoint.</param>
    /// <param name="checkpointKind">The name of the checkpoint in the messages.</param>
    /// <param name="parameterName">The parameter name for the exception.</param>
    /// <remarks>
    ///     The grid checkpoint rejects a blank, duplicate, or out-of-order key when Numos decodes it, and a capture
    ///     does not write one.
    /// </remarks>
    /// <exception cref="ArgumentException">An entry does not pass a check.</exception>
    private static void ValidateComponentEntries(
        IReadOnlyList<AtmosComponentCheckpoint> entries, string checkpointKind, string parameterName)
    {
        foreach (var saved in entries)
        {
            if (!SimulationComponentCatalog.Contains(saved.Key))
            {
                throw new ArgumentException(
                    $"The {checkpointKind} can't be restored. " + SimulationComponentCatalog.DescribeUnknown(saved.Key),
                    parameterName);
            }

            try
            {
                SkimStatePayload(saved.State.Span);
            }
            catch (InvalidDataException exception)
            {
                throw new ArgumentException(
                    $"The {checkpointKind}'s state for simulation component '{saved.Key}' is malformed.",
                    parameterName,
                    exception);
            }
        }
    }

    /// <summary>
    ///     Builds the component set of each prepared grid from the entries of its checkpoint. This is part of the
    ///     restore phase that can fail.
    /// </summary>
    /// <param name="grids">The grids of the restore, each with its prepared checkpoint.</param>
    /// <param name="gases">The gas registry of the configuration that the world has when the restore finishes.</param>
    /// <param name="schemas">The schema report of the restore.</param>
    /// <remarks>
    ///     <para>
    ///         An instance the simulation already holds is restored in place, so host references to it stay valid. A
    ///         missing one is created from <see cref="SimulationComponentCatalog" />. Nothing is installed here. The
    ///         second phase swaps each set in, which drops the components the checkpoint lacks.
    ///     </para>
    ///     <para>
    ///         A failure writes the earlier state back into every instance it restored in place, then rethrows.
    ///     </para>
    /// </remarks>
    private PreparedComponents PrepareComponents(List<PreparedGrid> grids, IGasRegistry gases, SchemaReport schemas)
    {
        var prepared = new PreparedComponents();
        var sink = new StateBinarySink();
        try
        {
            foreach (var grid in grids)
            {
                var slots = new SortedList<string, SimulationComponentSlot>(StringComparer.Ordinal);
                prepared.Sets.Add((grid.Simulation, slots));
                foreach (var saved in grid.Checkpoint!.Source.SimulationComponents)
                {
                    INumosStateTarget? instance =
                        grid.IsNew ? null : grid.Simulation.FindPublishedComponent(saved.Key)?.Instance;
                    if (instance is not null)
                    {
                        schemas.Check(instance, saved.SchemaFingerprint, saved.Key, true);

                        // Listed first, so a setter that throws partway is still rolled back.
                        prepared.Restored.Add((instance, StateEditBaseline.Capture(instance, ref sink), saved.Key));
                    }
                    else if (SimulationComponentCatalog.TryCreate(saved.Key, out instance))
                    {
                        schemas.Check(instance!, saved.SchemaFingerprint, saved.Key, true);
                    }
                    else
                    {
                        throw new ArgumentException(SimulationComponentCatalog.DescribeUnknown(saved.Key), "checkpoint");
                    }

                    StateEditBaseline.Restore(instance!, saved.State.Span, gases, "simulation component", saved.Key);
                    slots.Add(saved.Key, new SimulationComponentSlot(saved.Key, instance!));
                }
            }
        }
        catch
        {
            RollBackComponents(prepared);
            throw;
        }

        return prepared;
    }

    /// <summary>
    ///     Writes the state captured before the restore back into each instance <see cref="PrepareComponents" />
    ///     restored in place.
    /// </summary>
    /// <remarks>
    ///     The world's configuration is still the previous one here, so the payloads resolve against its gas registry.
    ///     An instance that rejects its own earlier state is left as it is, and the original failure propagates.
    /// </remarks>
    private void RollBackComponents(PreparedComponents prepared)
    {
        foreach ((INumosStateTarget instance, byte[] previous, string key) in prepared.Restored)
        {
            try
            {
                StateEditBaseline.Restore(instance, previous, _config.GasRegistry, "simulation component", key);
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>
    ///     Resets the <c>[NumosScratch]</c> members of every component after a world restore.
    /// </summary>
    private void ResetComponentScratch()
    {
        foreach (var simulation in _orderedSimulations)
            ResetComponentScratch(simulation);
    }

    private static void ResetComponentScratch(AtmosSimulation simulation)
    {
        foreach (var slot in simulation.PublishedComponentSlots)
        {
            if (slot.Instance is INumosScratchTarget scratch)
                scratch.ResetScratch();
        }
    }

    /// <summary>
    ///     Records the state of every component the host created or edited since Numos last hashed it. Part of
    ///     <see cref="RecordSolverStateEdits" />, with the same caller rules.
    /// </summary>
    private void RecordComponentEdits(ref StateBinarySink sink, ref bool hasSink)
    {
        foreach (var simulation in _orderedSimulations)
        {
            foreach (var slot in simulation.PublishedComponentSlots)
            {
                ulong hash = StateEditBaseline.HashHostEditable(slot.Instance);
                if (slot.HasBaseline)
                {
                    StateEditBaseline.CheckBulk(slot.Instance, slot.BulkHashes, $"simulation component '{slot.Key}'");
                    if (hash == slot.StateHash)
                        continue;
                }

                if (!hasSink)
                {
                    sink = new StateBinarySink();
                    hasSink = true;
                }

                slot.StateHash = hash;
                slot.HasBaseline = true;
                StateEditBaseline.RefreshBulk(slot.Instance, ref slot.BulkHashes);
                RecordWorldOperation(
                    new SetAtmosSimulationComponentStateOperation(
                        simulation.Id,
                        slot.Key,
                        StateEditBaseline.Capture(slot.Instance, ref sink)));
            }
        }
    }

    /// <summary>
    ///     Takes the current state of every component as the baseline the next boundary compares against.
    /// </summary>
    private void RefreshComponentHashes()
    {
        foreach (var simulation in _orderedSimulations)
        {
            foreach (var slot in simulation.PublishedComponentSlots)
            {
                slot.StateHash = StateEditBaseline.HashHostEditable(slot.Instance);
                slot.HasBaseline = true;
                StateEditBaseline.RefreshBulk(slot.Instance, ref slot.BulkHashes);
            }
        }
    }

    /// <summary>
    ///     Records a removal the host made between ticks. The caller holds <see cref="Gate" />.
    /// </summary>
    /// <remarks>
    ///     A component without a baseline was created since the last boundary, which has not recorded it yet. Replay
    ///     then never creates it, so the removal records nothing either.
    /// </remarks>
    internal void RecordComponentRemoved(AtmosSimulation simulation, SimulationComponentSlot slot)
    {
        if (!_isTickExecuting && slot.HasBaseline)
            RecordWorldOperation(new RemoveAtmosSimulationComponentOperation(simulation.Id, slot.Key));
    }

    internal void Apply(SetAtmosSimulationComponentStateOperation state)
    {
        var simulation = TryGetSimulationCore(state.Simulation) ??
                         throw new ArgumentException(
                             "A recorded simulation component edit targets a simulation that is not registered.",
                             nameof(state));

        simulation.SetComponentState(state.Key, state.State.Span, _config.GasRegistry);
    }

    internal void Apply(RemoveAtmosSimulationComponentOperation remove)
    {
        var simulation = TryGetSimulationCore(remove.Simulation);
        if (simulation is null || !simulation.RemoveComponentSlot(remove.Key))
        {
            throw new ArgumentException(
                $"A recorded removal of simulation component '{remove.Key}' targets a simulation that doesn't hold it.",
                nameof(remove));
        }
    }

    /// <summary>
    ///     What <see cref="PrepareComponents" /> built: the new component set of each simulation, and the earlier
    ///     state of each instance it restored in place.
    /// </summary>
    private sealed class PreparedComponents
    {
        public List<(INumosStateTarget Instance, byte[] Previous, string Key)> Restored { get; } = [];

        public List<(AtmosSimulation Simulation, SortedList<string, SimulationComponentSlot> Slots)> Sets { get; } = [];
    }
}
