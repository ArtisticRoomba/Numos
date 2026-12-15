using Numos.CoreSim.State.Advanced;

namespace Numos.API;

/// <summary>
///     Selects what a world restore does when a class solver or simulation component was saved with another state
///     schema than its registered type has now.
/// </summary>
/// <remarks>
///     A restore compares the saved schema of each entry with the schema of its registered type. A restore accepts each
///     entry that has no saved schema.
/// </remarks>
public enum AtmosSchemaCheck
{
    /// <summary>
    ///     Restores the entry and reports its name. The generated reader discards fields that the type does not know,
    ///     and missing members keep their current value.
    /// </summary>
    Tolerant,

    /// <summary>
    ///     Fail the restore with an <see cref="InvalidOperationException" /> that names the type. The world stays as it
    ///     was.
    /// </summary>
    Strict,
}
