using Numos.Workbench;

namespace Numos.Tests.Workbench;

internal static class CombustionFixture
{
    internal static string CatalogPath => Path.Combine(AppContext.BaseDirectory, "combustion.yaml");

    internal static GasCatalog Read()
    {
        using var reader = File.OpenText(CatalogPath);
        return GasCatalogYaml.Read(reader);
    }

    internal static WorkbenchSession CreateSession()
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Test", 4, 4, 1, false, TickRate: 20), Read().ApplyTo);
        return session;
    }
}
