using Microsoft.CodeAnalysis;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.ChunkData;

/// <summary>
///     One field of a <c>[ChunkComponent]</c> struct, as the chunk field it lowers to.
/// </summary>
/// <param name="Name">The field's name, unescaped.</param>
/// <param name="Key">The registry key, <c>{component key}/{wire name}</c>.</param>
/// <param name="ElementTypeDisplay">The element type, fully qualified, for generated code.</param>
/// <param name="Scratch">Whether the field is <c>[NumosScratch]</c> and registers as transient.</param>
/// <param name="Length">The <c>[PerChunk]</c> length, or null for one value per voxel.</param>
internal sealed record ChunkComponentFieldModel(
    string Name,
    string Key,
    string ElementTypeDisplay,
    bool Scratch,
    int? Length);

/// <summary>
///     Everything the generator needs about one <c>[ChunkComponent]</c> struct, as plain equatable data.
/// </summary>
/// <remarks>
///     Like <see cref="ChunkDataPropertyModel" />, this holds no symbols, syntax, or locations. <c>DisplayName</c> is
///     the struct's name qualified by its containing types, for messages. <c>AccessorName</c> is the name in
///     <c>Get{Name}</c> and the other accessors. <c>IsPublic</c> says whether the struct and every type around it are
///     public. <c>HasAccessors</c> says whether the extension members survived the language and name checks.
///     <c>Fields</c> are the valid fields in declaration order. <c>PresenceKey</c> is the key of the hidden saved
///     marker that records which chunks have a component with only scratch fields. It is null when the component has a
///     saved field, because that field's storage already records presence.
/// </remarks>
internal sealed record ChunkComponentModel(
    PartialTypeModel Type,
    string TypeDisplay,
    string DisplayName,
    string AccessorClassName,
    string AccessorName,
    bool IsPublic,
    bool ClearOnSleep,
    bool ClearOnVacuum,
    EquatableArray<ChunkComponentFieldModel> Fields,
    string? PresenceKey,
    bool HasAccessors);

/// <summary>
///     A component field with where it was declared and the identity of its element type, for the key checks.
/// </summary>
/// <remarks>
///     <c>ElementTypeIdentity</c> is the element type without nullability, which registration compares.
///     <c>Unresolved</c> is set when the field's type was an error type, such as a quantity alias, and holds the checks
///     that wait for the units catalog.
/// </remarks>
internal sealed record ChunkComponentFieldDeclaration(
    ChunkComponentFieldModel Field,
    string ElementTypeIdentity,
    LocationInfo? Location,
    UnresolvedElementType? Unresolved);

/// <summary>
///     A <c>[ChunkComponent]</c> struct with where it was declared and what the per-struct checks found.
/// </summary>
internal sealed record ChunkComponentDeclaration(
    ChunkComponentModel Component,
    EquatableArray<ChunkComponentFieldDeclaration> Fields,
    LocationInfo? Location,
    EquatableArray<DiagnosticInfo> Diagnostics)
{
    /// <summary>
    ///     Gets whether a per-struct check reported an error. A warning leaves the component usable.
    /// </summary>
    /// <remarks>
    ///     Read it only after <see cref="Resolve" />. The checks parked on the fields do not count.
    /// </remarks>
    public bool HasErrors => Diagnostics.Any(static diagnostic => diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);

    /// <summary>
    ///     Settles every error-type field against the units catalog, the way
    ///     <see cref="ChunkDataDeclaration.Resolve" /> does for a property.
    /// </summary>
    public ChunkComponentDeclaration Resolve(EquatableArray<QuantityAlias> aliases)
    {
        if (!Fields.Any(static field => field.Unresolved is not null))
            return this;

        var fields = new List<ChunkComponentFieldDeclaration>(Fields.Count);
        var diagnostics = new List<DiagnosticInfo>(Diagnostics);
        foreach (ChunkComponentFieldDeclaration field in Fields)
        {
            if (field.Unresolved is null)
            {
                fields.Add(field);
                continue;
            }

            string? storage = QuantityAliasCatalog.Find(aliases, field.Unresolved.Alias);
            if (storage is null)
            {
                diagnostics.AddRange(field.Unresolved.Diagnostics);
                fields.Add(field with { Unresolved = null });
            }
            else
            {
                fields.Add(field with
                {
                    ElementTypeIdentity = QuantityAliasCatalog.PrimitiveKeywords[storage],
                    Unresolved = null,
                });
            }
        }

        return this with { Fields = fields.ToEquatableArray(), Diagnostics = diagnostics.ToEquatableArray() };
    }
}
