using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Numos.Solvers;

namespace Numos.Tests;

/// <summary>
///     Puts the <c>Numos.Solvers</c> stages in the solver catalog and turns on checked commits when the test assembly
///     loads.
/// </summary>
/// <remarks>
///     <para>
///         A world needs the stages to build its default layout. A module initializer runs before NUnit reads a test
///         case source or a static field that creates a world, which a <c>[SetUpFixture]</c> does not.
///     </para>
///     <para>
///         With checked commits on, a chunk writer throws on a repair beyond float rounding, so a solver bug fails the
///         test that hits it. A test that feeds bad values on purpose sets
///         <see cref="Numos.API.AtmosWorldSolverPipeline.CheckedCommits" /> to <see langword="false" /> on its world.
///     </para>
/// </remarks>
internal static class NumosSolversRegistration
{
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Every world that a test creates needs the built-in stages.")]
    internal static void Register()
    {
        AppContext.SetSwitch("Numos.CheckedCommits", true);
        NumosModule.EnsureRegistered();
    }
}