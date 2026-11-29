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
///     An element type that was an error type when the generator read the declaration, with the checks that wait for
///     the units catalog.
/// </summary>
/// <remarks>
///     A quantity alias such as <c>Kelvin</c> is an error type here (see <see cref="QuantityAliasCatalog" />).
///     <see cref="ChunkDataDeclaration.Resolve" /> discards these diagnostics when the catalog has the alias. When the
///     catalog does not have the alias, it adds them to the diagnostics of the declaration. This record holds only
///     strings and <see cref="DiagnosticInfo" /> values, so it stays equatable.
/// </remarks>
/// <param name="Alias">The name of the error type.</param>
/// <param name="Diagnostics">
///     The diagnostics of the element-type checks, for when the catalog does not have the alias.
/// </param>
internal sealed record UnresolvedElementType(string Alias, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>
///     A <c>[ChunkData]</c> property with its declaration location and the results of the property checks.
/// </summary>
/// <param name="Property">The property as equatable data.</param>
/// <param name="Location">The location of the property declaration.</param>
/// <param name="Diagnostics">The diagnostics of the property checks.</param>
/// <param name="Unresolved">The element type when it was an error type, or null.</param>
internal sealed record ChunkDataDeclaration(
    ChunkDataPropertyModel Property,
    LocationInfo? Location,
    EquatableArray<DiagnosticInfo> Diagnostics,
    UnresolvedElementType? Unresolved)
{
    /// <summary>
    ///     Gets <see langword="true" /> if a property check found an error. After a warning, the generator can use the
    ///     property.
    /// </summary>
    /// <remarks>
    ///     You must read this property only after <see cref="Resolve" />. Before that call, the value does not include
    ///     the checks that wait in <see cref="Unresolved" />.
    /// </remarks>
    public bool HasErrors => Diagnostics.Any(static diagnostic => diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);

    /// <summary>
    ///     Resolves an error-type element against the units catalog.
    /// </summary>
    /// <remarks>
    ///     An alias that the catalog has gets the identity of its storage primitive, so a
    ///     <c>ChunkField&lt;Kelvin&gt;</c> and a <c>ChunkField&lt;float&gt;</c> with one key are the same declaration.
    ///     The display type keeps the alias. For an alias that the catalog does not have, the declaration gets the
    ///     diagnostics that wait in <see cref="Unresolved" />.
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