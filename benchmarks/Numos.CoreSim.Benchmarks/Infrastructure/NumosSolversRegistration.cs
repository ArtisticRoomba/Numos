using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Numos.Solvers;

namespace Numos.CoreSim.Benchmarks.Infrastructure;

/// <summary>
///     Puts the <c>Numos.Solvers</c> stages in the solver catalog when the benchmark assembly loads.
/// </summary>
/// <remarks>
///     BenchmarkDotNet runs each benchmark in a child process that does not run <c>Program</c>, so the call cannot go
///     in the entry point.
/// </remarks>
internal static class NumosSolversRegistration
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Every world that a benchmark creates needs the built-in stages.")]
    internal static void Register()
    {
        NumosModule.EnsureRegistered();
    }
}