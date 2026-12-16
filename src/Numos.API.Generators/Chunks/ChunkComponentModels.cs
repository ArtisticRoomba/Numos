using Microsoft.CodeAnalysis;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.Chunks;

/// <summary>
///     An element type that was an error type when the generator read the declaration, with the checks that wait for
///     the units catalog.
/// </summary>
/// <remarks>
///     A quantity alias such as <c>Kelvin</c> is an error type here (see <see cref="QuantityAliasCatalog" />).
///     <see cref="ChunkComponentDeclaration.Resolve" /> discards these diagnostics when the catalog has the alias.
///     When the catalog does not have the alias, it adds them to the diagnostics of the component. This record contains
///     only strings and <see cref="Common.DiagnosticInfo" /> values, so it stays equatable.
/// </remarks>
/// <param name="Alias">The name of the error type.</param>
/// <param name="Diagnostics">
///     The diagnostics of the element-type checks, for when the catalog does not have the alias.
/// </param>
internal sealed record UnresolvedElementType(string Alias, EquatableArray<DiagnosticInfo> Diagnostics);

/// <summary>
///     One field of a <c>[ChunkComponent]</c> struct, as the chunk field it lowers to.
/// </summary>
/// <param name="Name">The field's name, unescaped.</param>
/// <param name="Key">The registry key, <c>{component key}/{wire name}</c>.</param>
/// <param name="ElementTypeDisplay">The element type, fully qualified, for generated code.</param>
/// <param name="Scratch">
///     <see langword="true" /> if the field is <c>[NumosScratch]</c> and registers as transient.
/// </param>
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
///     The record holds no symbols, syntax, or locations, so it is equal across generator runs (see
///     <see cref="EquatableArray{T}" />). The other generator models obey the same rule.
/// </remarks>
/// <param name="Type">The struct to reopen.</param>
/// <param name="TypeDisplay">The fully qualified struct name, with <c>global::</c>.</param>
/// <param name="DisplayName">The struct name with the names of its containing types, for messages.</param>
/// <param name="AccessorClassName">The name of the class that holds the extension members.</param>
/// <param name="AccessorName">The name in <c>Get{Name}</c> and the other accessors.</param>
/// <param name="IsPublic"><see langword="true" /> if the struct and all types around it are public.</param>
/// <param name="ClearOnSleep">The <c>ClearOnSleep</c> value of the attribute.</param>
/// <param name="ClearOnVacuum">The <c>ClearOnVacuum</c> value of the attribute.</param>
/// <param name="ClearOnWake">The <c>ClearOnWake</c> value of the attribute.</param>
/// <param name="Fields">The fields that have no errors, in declaration order.</param>
/// <param name="PresenceKey">
///     The key of the saved presence marker that records which chunks have a component with only scratch fields. It
///     is <see langword="null" /> when the component has a saved field, because the storage of that field records
///     which chunks have the component.
/// </param>
/// <param name="HasAccessors">
///     <see langword="true" /> if no language or name check removed the extension members.
/// </param>
internal sealed record ChunkComponentModel(
    PartialTypeModel Type,
    string TypeDisplay,
    string DisplayName,
    string AccessorClassName,
    string AccessorName,
    bool IsPublic,
    bool ClearOnSleep,
    bool ClearOnVacuum,
    bool ClearOnWake,
    EquatableArray<ChunkComponentFieldModel> Fields,
    string? PresenceKey,
    bool HasAccessors);

/// <summary>
///     A component field with its declaration location and the identity of its element type, for the key checks.
/// </summary>
/// <remarks>
///     <c>ElementTypeIdentity</c> is the element type without nullability. Registration compares this value. The
///     generator sets <c>Unresolved</c> when the type of the field is an error type, such as a quantity alias.
///     <c>Unresolved</c> then contains the checks that wait for the units catalog.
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
    ///     Resolves each error-type field against the units catalog.
    /// </summary>
    /// <remarks>
    ///     When the catalog has the alias of a field, that field gets the identity of its storage primitive. Thus a
    ///     <c>Kelvin</c> field and a <c>float</c> field with one key are the same declaration. The display type keeps
    ///     the alias. For an alias that the catalog does not have, the component gets the diagnostics that wait in the
    ///     field's <c>Unresolved</c> value.
    /// </remarks>
    public ChunkComponentDeclaration Resolve(EquatableArray<QuantityAlias> aliases)
    {
        if (!Fields.Any(static field => field.Unresolved is not null))
            return this;

        var fields = new List<ChunkComponentFieldDeclaration>(Fields.Count);
        var diagnostics = new List<DiagnosticInfo>(Diagnostics);
        foreach (var field in Fields)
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
                fields.Add(
                    field with
                    {
                        ElementTypeIdentity = QuantityAliasCatalog.PrimitiveKeywords[storage],
                        Unresolved = null
                    });
            }
        }

        return this with { Fields = fields.ToEquatableArray(), Diagnostics = diagnostics.ToEquatableArray() };
    }
}