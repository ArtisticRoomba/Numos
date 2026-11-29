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
///     The data about one <c>[ChunkComponent]</c> struct that the generator uses, as equatable values.
/// </summary>
/// <remarks>
///     <para>
///         As <see cref="ChunkDataPropertyModel" /> does, this record holds no symbols, syntax, or locations.
///         <c>DisplayName</c> is the struct name with the names of its containing types, for messages.
///         <c>AccessorName</c> is the name in <c>Get{Name}</c> and the other accessors. <c>IsPublic</c> is
///         <see langword="true" /> if the struct and all types around it are public. <c>HasAccessors</c> is
///         <see langword="true" /> if no language or name check removed the extension members.
///     </para>
///     <para>
///         <c>Fields</c> holds the fields that have no errors, in declaration order.
///         <c>PresenceKey</c> is the key of the saved presence marker that records which chunks have a component with
///         only scratch fields. It is null when the component has a saved field, because the storage of that field
///         records which chunks have the component.
///     </para>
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
///     A component field with its declaration location and the identity of its element type, for the key checks.
/// </summary>
/// <remarks>
///     <c>ElementTypeIdentity</c> is the element type without nullability. Registration compares this value. The
///     generator sets <c>Unresolved</c> when the type of the field is an error type, such as a quantity alias.
///     <c>Unresolved</c> then holds the checks that wait for the units catalog.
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
    ///     Gets <see langword="true" /> if a check on the struct found an error. After a warning, the generator can use
    ///     the component.
    /// </summary>
    /// <remarks>
    ///     You must read this property only after <see cref="Resolve" />. Before that call, the value does not include
    ///     the checks that wait in the <c>Unresolved</c> values of the fields.
    /// </remarks>
    public bool HasErrors => Diagnostics.Any(static diagnostic => diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);

    /// <summary>
    ///     Resolves each error-type field against the units catalog, as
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
