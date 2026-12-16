// NUnit runs one worker per CPU thread. A fixture that changes process-wide state (worker count, layout catalog,
// vector toggles, the EulerFlowSolver test hooks) is [NonParallelizable].

[assembly: Parallelizable(ParallelScope.Fixtures)]