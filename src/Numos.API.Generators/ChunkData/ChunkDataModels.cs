using Microsoft.CodeAnalysis;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.ChunkData;

/// <summary>
///     Everything the generator needs about one <c>[ChunkData]</c> property, as plain equatable data.
/// </summary>
/// <remarks>
///     This must never hold symbols, syntax, or the attribute context. The generator runs in downstream IDEs on
///     every keystroke, and a model that doesn't compare equal across runs defeats caching for everything after it.
///     Locations live on <see cref="ChunkDataDeclaration" /> instead, so moving a declaration doesn't change this.
///     <c>DisplayName</c> is the property's name qualified by its containing types, for diagnostic messages.
/// </remarks>
internal sealed record ChunkDataPropertyModel(
    PartialTypeModel Type,
    string TypeDisplay,
    string AccessorClassName,
    string DisplayName,
    string PropertyName,
    string PropertyModifiers,
    string PropertyTypeDisplay,
    bool PropertyTypeIsAnnotated,
    string? ElementTypeDisplay,
    string? ElementTypeIdentity,
    bool AccessorIsPublic,
    string? Key,
    bool Transient,
    int? Length,
    bool ClearOnSleep,
    bool ClearOnVacuum,
    string AccessorName);

/// <summary>
///     An element type that was an error type when the declaration was read, with the checks that wait for the units
///     catalog.
/// </summary>
/// <remarks>
///     A quantity alias such as <c>Kelvin</c> is an error type here (see <see cref="QuantityAliasCatalog" />).
///     <see cref="ChunkDataDeclaration.Resolve" /> drops these diagnostics when the catalog defines the alias.
///     Otherwise it reports them. This record holds strings and <see cref="DiagnosticInfo" /> only, so it stays
///     equatable.
/// </remarks>
/// <param name="Alias">The name of the error type.</param>
/// <param name="Diagnostics">What the element-type checks report when the catalog does not define the alias.</param>
internal sealed record UnresolvedElementType(string Alias, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>
///     A <c>[ChunkData]</c> property with where it was declared and what the per-property checks found.
/// </summary>
/// <param name="Property">The property as plain equatable data.</param>
/// <param name="Location">Where the property was declared.</param>
/// <param name="Diagnostics">What the per-property checks reported.</param>
/// <param name="Unresolved">The element type when it was an error type, or null.</param>
internal sealed record ChunkDataDeclaration(
    ChunkDataPropertyModel Property,
    LocationInfo? Location,
    EquatableArray<DiagnosticInfo> Diagnostics,
    UnresolvedElementType? Unresolved)
{
    /// <summary>
    ///     Gets whether a per-property check reported an error. A warning leaves the property usable.
    /// </summary>
    /// <remarks>
    ///     Read it only after <see cref="Resolve" />. The checks parked in <see cref="Unresolved" /> do not count.
    /// </remarks>
    public bool HasErrors => Diagnostics.Any(static diagnostic => diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);

    /// <summary>
    ///     Settles an error-type element against the units catalog.
    /// </summary>
    /// <remarks>
    ///     A found alias takes the identity of its storage primitive, so a <c>ChunkField&lt;Kelvin&gt;</c> and a
    ///     <c>ChunkField&lt;float&gt;</c> with one key compare as identical. The display type keeps the alias. A missing
    ///     alias reports the parked diagnostics.
    /// </remarks>
    public ChunkDataDeclaration Resolve(EquatableArray<QuantityAlias> aliases)
    {
        if (Unresolved is null)
            return this;

        string? storage = QuantityAliasCatalog.Find(aliases, Unresolved.Alias);
        if (storage is null)
        {
            return this with
            {
                Diagnostics = Diagnostics.Concat(Unresolved.Diagnostics).ToEquatableArray(),
                Unresolved = null,
            };
        }

        return this with
        {
            Property = Property with { ElementTypeIdentity = QuantityAliasCatalog.PrimitiveKeywords[storage] },
            Unresolved = null,
        };
    }
}

/// <summary>
///     One property in a generated file, and whether its chunk accessor survived the name checks.
/// </summary>
internal sealed record ChunkDataMemberModel(ChunkDataPropertyModel Property, bool HasAccessor);

/// <summary>
///     The generated file for one declaring type.
/// </summary>
/// <param name="Members">The type's properties that passed every check, in source order.</param>
internal sealed record ChunkDataTypeModel(EquatableArray<ChunkDataMemberModel> Members);