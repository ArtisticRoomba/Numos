using Numos.API;

namespace Numos.Testing;

/// <summary>
///     Saves the <see cref="AtmosSolverLayoutCatalog" />. When you dispose the scope, it sets the catalog to the saved
///     state, so no layout or default from a test stays in the process.
/// </summary>
/// <remarks>
///     <para>
///         The catalog is process-wide. A test that makes a scope must not run at the same time as a different test
///         that reads the catalog or makes a world. If it does, the other test sees the layouts of this test. With
///         NUnit, mark the fixture <c>[NonParallelizable]</c>.
///     </para>
///     <para>
///         <see cref="Dispose" /> sets each entry and the default to their state when the constructor ran. It also
///         removes the layouts that packages register in the scope, so a module initializer must not run for the first
///         time in a scope.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     using var catalog = new AtmosSolverLayoutCatalogScope(clearDefault: true);
///     AtmosSolverLayoutCatalog.Register(hostLayout, isDefault: true);
///     </code>
/// </example>
public sealed class AtmosSolverLayoutCatalogScope : IDisposable
{
    private readonly AtmosSolverLayoutCatalog.Snapshot _saved;
    private bool _disposed;

    /// <summary>
    ///     Saves the catalog.
    /// </summary>
    /// <param name="clearDefault">
    ///     <see langword="true" /> to remove the default layout for the life of the scope. The registered layouts stay.
    ///     A test then sees the catalog as if no package registered a default, so
    ///     <see cref="AtmosWorld(Numos.CoreSim.AtmosConfig)" /> throws until the test registers one.
    /// </param>
    public AtmosSolverLayoutCatalogScope(bool clearDefault = false)
    {
        _saved = AtmosSolverLayoutCatalog.Save();
        if (clearDefault)
            AtmosSolverLayoutCatalog.Restore(_saved with { Default = null });
    }

    /// <summary>
    ///     Sets the catalog to the entries and the default that it held when the constructor ran. A second call does
    ///     nothing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        AtmosSolverLayoutCatalog.Restore(_saved);
    }
}
