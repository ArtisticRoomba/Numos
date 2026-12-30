using System.Collections.Concurrent;
using System.Diagnostics;
using Numos.API;

namespace Numos.Workbench;

public sealed partial class WorkbenchHost
{
    private readonly ConcurrentQueue<SolverStepRequest> _solverSteps = new();
    private WorkbenchSolverPipelinePosition? _solverPipeline;

    /// <summary>
    ///     Advances the paused live head to a stage or tick boundary and publishes a frame there.
    /// </summary>
    /// <param name="mode">Where to stop. Only stages due on the world's schedule run.</param>
    /// <param name="onComplete">
    ///     Receives the position on the next <see cref="DrainCompletions" /> after the step stops. The position is
    ///     <see langword="null" /> if the step cannot start, a command interrupts it, or the target stage goes away.
    ///     A failed tick or disposal returns a failed result.
    /// </param>
    /// <remarks>
    ///     While paused at a stage, the host serves <see cref="RequestFrame" /> and further solver steps.
    ///     Other commands cancel pending solver steps and let the tick finish before they run.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode" /> is undefined.</exception>
    /// <exception cref="ObjectDisposedException">The host has been disposed.</exception>
    public void StepSolverPipeline(
        WorkbenchSolverStepMode mode,
        Action<HostResult<WorkbenchSolverPipelinePosition?>>? onComplete = null)
    {
        if (!Enum.IsDefined(mode))
            throw new ArgumentOutOfRangeException(nameof(mode));

        lock (_submitGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _solverSteps.Enqueue(new SolverStepRequest(mode, ProjectEpoch, onComplete));
            _wake.Set();
        }
    }

    private SolverStepRequest? TryTakeSolverStep()
    {
        if (_solverSteps.IsEmpty)
            return null;

        lock (_submitGate)
        {
            while (!HasPendingCommands() && _solverSteps.TryDequeue(out var request))
            {
                if (request.Epoch == ProjectEpoch)
                    return request;

                CompleteSolverStep(request, null);
            }
        }

        return null;
    }

    private void CancelPendingSolverSteps(Exception? error = null)
    {
        while (_solverSteps.TryDequeue(out var request))
            CompleteSolverStep(request, null, error);
    }

    private void CompleteSolverStep(
        SolverStepRequest request,
        WorkbenchSolverPipelinePosition? position,
        Exception? error = null)
    {
        if (request.OnComplete is { } callback)
            Complete(() => callback(new HostResult<WorkbenchSolverPipelinePosition?>(position, error)));
    }

    private void RunSolverStep(AtmosWorld world, SolverStepRequest first)
    {
        SolverStepRequest? request = first;
        string? stageAtPause = null;
        AtmosWorldStageBoundary? last = null;
        Exception? failure = null;
        bool finished = false;
        long failures = _session.FailureCount;
        long start = Stopwatch.GetTimestamp();
        Action<AtmosWorldStageBoundary> observer = ObserveStage;
        _solverPipeline = null;
        try
        {
            while (!HasPendingCommands() && world.HasScheduledSolverStage(
                       request?.Mode == WorkbenchSolverStepMode.FullRound ? stageAtPause : null))
            {
                last = null;
                _session.TickLive(true, observer);
                if (failure != null || request == null || HasPendingCommands())
                    break;

                if (request.Mode == WorkbenchSolverStepMode.FinishPipeline && last != null)
                {
                    finished = true;
                    break;
                }

                if (Stopwatch.GetElapsedTime(start).TotalSeconds < BatchBudgetSeconds)
                    continue;

                _busyLabel = AdvanceJobLabel;
                PublishIfRequested();
                EndBusy();
                start = Stopwatch.GetTimestamp();
            }

            if (failure == null && !_stopping)
                PublishSolverPosition(last, false);
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            EndBusy();
            if (failure != null)
            {
                _solverPipeline = null;
                LogFailure(failure, failures, "Could not complete the solver step");
            }

            if (request != null)
            {
                if (_stopping)
                    failure ??= new ObjectDisposedException(nameof(WorkbenchHost));

                CompleteSolverStep(request, finished ? _solverPipeline : null, failure);
            }
        }

        void ObserveStage(AtmosWorldStageBoundary boundary)
        {
            last = boundary;
            if (request == null || failure != null || HasPendingCommands() ||
                request.Mode == WorkbenchSolverStepMode.FinishPipeline)
                return;

            string name = boundary.StageNames[boundary.CompletedStageIndex];
            bool sameStage = name == stageAtPause;
            if (request.Mode == WorkbenchSolverStepMode.FullRound && !sameStage ||
                request.Mode == WorkbenchSolverStepMode.NextStage && sameStage && boundary.StageNames.Count > 1)
                return;

            // The tick owns every world and simulation gate here. Only detached reads can run before it returns.
            try
            {
                PublishSolverPosition(boundary, true);
                CompleteSolverStep(request, _solverPipeline);
                request = null;
                while (!HasPendingCommands())
                {
                    request = TryTakeSolverStep();
                    if (request != null)
                    {
                        stageAtPause = name;
                        start = Stopwatch.GetTimestamp();
                        return;
                    }

                    PublishIfRequested();
                    _wake.WaitOne();
                }
            }
            catch (Exception exception)
            {
                // A frame failure must leave the rest of the tick, including event delivery, free to finish.
                failure = exception;
            }
            finally
            {
                _solverPipeline = null;
            }
        }
    }

    private sealed record SolverStepRequest(
        WorkbenchSolverStepMode Mode,
        long Epoch,
        Action<HostResult<WorkbenchSolverPipelinePosition?>>? OnComplete);
}
