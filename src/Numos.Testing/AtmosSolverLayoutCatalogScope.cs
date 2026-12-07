using Numos.API;

namespace Numos.Testing;

/// <summary>
///     Saves the <see cref="AtmosSolverLayoutCatalog" /> and sets it back when you dispose the scope, so that no
///     layout or default that a test registers stays in the process.
/// </summary>
/// <remarks>
///     <para>
///         The catalog is process-wide. A test that creates a scope must not run at the same time as another test that
///         reads the catalog or creates a world, or else the other test sees the layouts of this one. With NUnit, mark
///         the fixture <c>[NonParallelizable]</c>.
///     </para>
///     <para>
///         <see cref="Dispose" /> sets back every entry and the default as they were when the scope was created. A
///         layout that a package registers inside the scope is also removed, so do not let a module initializer run
///         for the first time inside one.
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
    ///     Whether to remove the default layout for the life of the scope. The registered layouts stay. A test then sees
    ///     the catalog as if no package registered a default, so <see cref="AtmosWorld(Numos.CoreSim.AtmosConfig)" />
    ///     throws until the test registers one.
    /// </param>
    public AtmosSolverLayoutCatalogScope(bool clearDefault = false)
    {
        _saved = AtmosSolverLayoutCatalog.Save();
        if (clearDefault)
            AtmosSolverLayoutCatalog.Restore(_saved with { Default = null });
    }

    /// <summary>
    ///     Sets the catalog back to the entries and the default that it held when the scope was created. A second call
    ///     does nothing.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        AtmosSolverLayoutCatalog.Restore(_saved);
    }
}
