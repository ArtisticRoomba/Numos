using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.API;

public sealed partial class AtmosWorld
{
    // Set while a solver command's Apply method runs between ticks, live or replayed. The calls that tick, update,
    // replay, restore, or dispose the world check it. So do solver layout changes and the calls that start, stop, or
    // resume recording. Replay could not reproduce any of them inside a command.
    [NumosIgnore]
    private bool _isRunningSolverCommand;

    /// <summary>
    ///     What <see cref="BeginSolverCommand" /> took, for <see cref="CompleteSolverCommand" /> and
    ///     <see cref="EndSolverCommand" />.
    /// </summary>
    /// <param name="Stage">The stage name the command records.</param>
    /// <param name="Records">Whether the command is recorded when it completes.</param>
    /// <param name="Nested">
    ///     Whether the call runs inside a tick, a replay, or another command. Such a call holds only <see cref="Gate" />
    ///     and changes no flag.
    /// </param>
    /// <param name="Gates">The gates the call holds after <see cref="Gate" />, or <see langword="null" /> when nested.</param>
    internal readonly record struct SolverCommandFrame(
        string Stage,
        bool Records,
        bool Nested,
        object[]? Gates);

    /// <summary>
    ///     Starts a command call on <paramref name="solver" />. The caller ends it with <see cref="EndSolverCommand" />
    ///     on the same thread.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Between ticks the call records pending solver-state edits first, so they land before the command. It
    ///         then takes every gate a tick takes, in the order <see cref="_mixtureGate" /> documents. No host call on
    ///         another thread can then land between two of the command's mutations, which replay applies in one place.
    ///     </para>
    ///     <para>
    ///         The call sets <see cref="_isApplyingWorldOperation" />. Grid, chunk-data, world, and mixture operations
    ///         check it before they record, and so does the Dangerous access count. The command's own host calls
    ///         therefore apply without being recorded.
    ///     </para>
    /// </remarks>
    internal SolverCommandFrame BeginSolverCommand(IAtmosWorldSolver solver)
    {
        // The tick thread holds the gate until its workers finish, so a worker that waited for it would never wake.
        if (_isTickExecuting && !Monitor.IsEntered(Gate))
        {
            throw new InvalidOperationException(
                "While a world tick runs, only the tick's own thread may call a solver command.");
        }

        Monitor.Enter(Gate);
        try
        {
            ThrowIfDisposed();
            string stage = Solvers.FindStageName(solver) ?? throw AtmosSolverCommandScope.NotRegistered(solver);

            // Replay reruns a solver's work, and the outer operation already records a nested command.
            if (_isTickExecuting || _isApplyingWorldOperation)
                return new SolverCommandFrame(stage, false, true, null);

            RecordSolverStateEdits();
            object[] gates = EnterCommandGates();
            bool records;
            lock (_recordingGate)
            {
                records = _isWorldRecording;
            }

            _isApplyingWorldOperation = true;
            _isRunningSolverCommand = true;
            return new SolverCommandFrame(stage, records, false, gates);
        }
        catch
        {
            Monitor.Exit(Gate);
            throw;
        }
    }

    /// <summary>
    ///     Records a command whose <c>Apply{Name}</c> returned or threw, then takes fresh solver-state and component
    ///     baselines.
    /// </summary>
    /// <param name="frame">What <see cref="BeginSolverCommand" /> took.</param>
    /// <param name="command">The command id.</param>
    /// <param name="payload">The encoded arguments, or <see langword="null" /> when the frame does not record.</param>
    /// <param name="threw">Whether <c>Apply{Name}</c> threw, which selects the operation to record.</param>
    /// <remarks>
    ///     The baselines absorb the command's writes to <c>[NumosSerialize]</c> members, also the writes made before a
    ///     throw. Replay makes the same writes when it runs the command, so recording them again as a state edit would
    ///     apply them twice.
    /// </remarks>
    internal void CompleteSolverCommand(in SolverCommandFrame frame, int command, byte[]? payload, bool threw)
    {
        if (frame.Nested)
            return;

        _isApplyingWorldOperation = false;
        _isRunningSolverCommand = false;
        if (frame.Records && payload is not null)
        {
            RecordWorldOperation(threw
                ? new InvokeAtmosSolverCommandThrownOperation(frame.Stage, command, payload)
                : new InvokeAtmosSolverCommandOperation(frame.Stage, command, payload));
        }

        if (_isWorldRecording)
            RefreshSolverStateHashes();
    }

    /// <summary>
    ///     Ends a command call and releases the gates in reverse order. It also runs when a step after
    ///     <see cref="BeginSolverCommand" /> threw, before or inside <c>Apply{Name}</c>.
    /// </summary>
    internal void EndSolverCommand(in SolverCommandFrame frame)
    {
        try
        {
            if (frame.Nested)
                return;

            _isApplyingWorldOperation = false;
            _isRunningSolverCommand = false;
            ExitCommandGates(frame.Gates!);
        }
        finally
        {
            Monitor.Exit(Gate);
        }
    }

    internal void Apply(InvokeAtmosSolverCommandOperation invoke)
    {
        ApplySolverCommand(invoke.Solver, invoke.Command, invoke.Payload.Span, false);
    }

    internal void Apply(InvokeAtmosSolverCommandThrownOperation invoke)
    {
        ApplySolverCommand(invoke.Solver, invoke.Command, invoke.Payload.Span, true);
    }

    /// <summary>
    ///     Runs a recorded command on the stage it names and checks that it has the recorded outcome.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Replay holds <see cref="Gate" /> and <see cref="_mixtureGate" /> and has set
    ///         <see cref="_isApplyingWorldOperation" />, so the command's host calls record nothing.
    ///     </para>
    ///     <para>
    ///         Only an exception the generated dispatch hands back came from inside <c>Apply{Name}</c>. A missing stage,
    ///         an unknown id, or a payload that does not decode throws from here or from the dispatch itself, so it
    ///         always fails the replay.
    ///     </para>
    /// </remarks>
    private void ApplySolverCommand(string stage, int id, ReadOnlySpan<byte> payload, bool recordedThrow)
    {
        var registration = Solvers.Find(stage);
        string command = NumosState.GetFieldName(id);
        if (registration?.CustomSolver is not IAtmosSolverCommands commands)
        {
            string reason = registration is null ? "no stage has that name" : "the stage has no solver commands";
            throw new InvalidOperationException(
                $"The recorded solver command '{command}' targets stage '{stage}', but {reason}.");
        }

        bool running = _isRunningSolverCommand;
        _isRunningSolverCommand = true;
        Exception? thrown;
        try
        {
            if (!commands.InvokeCommand(id, payload, _config.GasRegistry, out thrown))
            {
                throw new InvalidOperationException(
                    $"The recorded solver command '{command}' targets stage '{stage}', but " +
                    $"{registration.CustomSolver.GetType().FullName} has no command with id {id}.");
            }
        }
        finally
        {
            _isRunningSolverCommand = running;
        }

        if (recordedThrow == (thrown is not null))
            return;

        // Replay validated the history as an unbroken sequence, so this operation holds the sequence after the last one.
        var position = new AtmosTimelinePosition(checked((ulong)TickCount), checked(_lastWorldOperationSequence + 1));
        throw new AtmosReplayCommandDivergedException(stage, command, recordedThrow, position, thrown);
    }

    /// <summary>
    ///     Rejects a call that replay could not reproduce from inside a command.
    /// </summary>
    private void ThrowIfRunningSolverCommand(string operation)
    {
        if (_isRunningSolverCommand)
            throw new InvalidOperationException($"A solver command cannot {operation}.");
    }

    /// <summary>
    ///     Takes every gate after <see cref="Gate" /> that a tick takes, and returns them in the order taken.
    /// </summary>
    /// <remarks>
    ///     The gate objects are kept rather than looked up again on exit. A command can destroy a simulation, and a
    ///     disposed simulation no longer hands out its kernel.
    /// </remarks>
    private object[] EnterCommandGates()
    {
        AtmosSimulation[] simulations = _orderedSimulations;
        var gates = new object[2 + 2 * simulations.Length];
        gates[0] = _mixtureGate;
        for (int index = 0; index < simulations.Length; index++)
        {
            gates[1 + index] = simulations[index].MixtureGate;
            gates[1 + simulations.Length + index] = simulations[index].Kernel.StateGate;
        }

        gates[^1] = GasMixtures.StateGate;
        int entered = 0;
        try
        {
            for (; entered < gates.Length; entered++)
                Monitor.Enter(gates[entered]);

            return gates;
        }
        catch
        {
            for (int index = entered - 1; index >= 0; index--)
                Monitor.Exit(gates[index]);

            throw;
        }
    }

    private static void ExitCommandGates(object[] gates)
    {
        for (int index = gates.Length - 1; index >= 0; index--)
            Monitor.Exit(gates[index]);
    }
}
