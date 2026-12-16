using Numos.Workbench;

namespace Numos.Viewer;

internal class Program
{
    private static int Main(string[] args)
    {
        NumosToolDefaults.EnsureRegistered();
        if (ViewerArguments.Prepare(
                args,
                new SolverAssemblyLoader(),
                Console.Out,
                Console.Error,
                out IReadOnlyList<SolverAssemblyLoadReport> reports) is
            { } exitCode)
            return exitCode;

        using var viewer = new SimulationViewer();
        viewer.LogSolverAssemblies(reports);
        viewer.Run();
        return 0;
    }
}