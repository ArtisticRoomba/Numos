using Microsoft.CodeAnalysis;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     One state field of a nested state type, before alias resolution.
/// </summary>
/// <param name="Id">The field's wire id.</param>
/// <param name="WireName">The wire name. The id is a hash of this name.</param>
/// <param name="Shape">The member's shape, which can contain quantity aliases.</param>
internal sealed record NestedSchemaField(int Id, string WireName, StateShape Shape);

/// <summary>
///     A state type that a different state type holds, in the compilation that the generator runs on. The fields
///     are the ones that its own generated code writes.
/// </summary>
/// <param name="TypeName">The fully qualified type, in the same format as <see cref="StateShape.Name" />.</param>
/// <param name="Fields">The type's state fields in ascending id order.</param>
internal sealed record NestedSchema(string TypeName, EquatableArray<NestedSchemaField> Fields);

/// <summary>
///     Finds the nested state types that the generator folds into a type's fingerprint at build time.
/// </summary>
/// <remarks>
///     <para>
///         A generator reads only the source compilation, which does not contain generated code, so a parent type
///         cannot read the generated fingerprint of a nested type. This class reads the nested type's fields from its
///         symbols, with the member rules of <see cref="StateGenerator" /> for a type built from data. Such a type
///         cannot derive from a different class, so its own members are all of its state.
///     </para>
///     <para>
///         This class reads only a type that is in the same compilation, has <c>[NumosSerialize]</c> members, and is
///         not a snapshot. Its fields are the ones that its own generated code writes. Generated code folds a type
///         from a different assembly into the fingerprint at run time, because that assembly can change after this
///         build. A snapshot gets its members from its live type, and only <see cref="SnapshotGenerator" /> resolves
///         the live type.
///     </para>
/// </remarks>
internal static class NestedSchemas
{
    /// <summary>
    ///     Gets each nested state type that the <c>[NumosSerialize]</c> members of <paramref name="owners" />
    ///     contain, at all depths.
    /// </summary>
    /// <param name="compilation">The compilation that the generator runs on.</param>
    /// <param name="owners">The types with the members to examine, for example a class and its base classes.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <returns>The nested types, sorted by name.</returns>
    public static EquatableArray<NestedSchema> Collect(
        Compilation compilation, IEnumerable<INamedTypeSymbol> owners, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, NestedSchema?>(StringComparer.Ordinal);
        foreach (INamedTypeSymbol owner in owners)
        {
            foreach (ISymbol member in owner.GetMembers())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (member.IsStatic ||
                    StateSymbols.FindSerialize(member) is not { } serialize ||
                    StateSymbols.CodecOf(serialize) is not null)
                {
                    continue;
                }

                ITypeSymbol? type = member switch
                {
                    IFieldSymbol field => field.Type,
                    IPropertySymbol { IsIndexer: false } property => property.Type,
                    _ => null,
                };

                if (type is not null)
                    Visit(compilation, type, found, cancellationToken);
            }
        }

        return found.Values
            .Where(static schema => schema is not null)
            .Select(static schema => schema!)
            .OrderBy(static schema => schema.TypeName, StringComparer.Ordinal)
            .ToEquatableArray();
    }

    /// <summary>
    ///     Finds the nested state types in a member type: the member type, or an element, key, value, or nullable
    ///     underlying type at all depths.
    /// </summary>
    /// <remarks>
    ///     The method examines each type argument and array element. That includes all the wrappers that
    ///     <see cref="StateShape.From" /> accepts. A type that the shape rejects only adds an entry that no code reads.
    /// </remarks>
    private static void Visit(
        Compilation compilation, ITypeSymbol type, Dictionary<string, NestedSchema?> found,
        CancellationToken cancellationToken)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                Visit(compilation, array.ElementType, found, cancellationToken);
                return;

            case INamedTypeSymbol named when IsLocalState(compilation, named):
                var nested = (INamedTypeSymbol)named.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                Add(compilation, nested, found, cancellationToken);
                return;

            case INamedTypeSymbol named:
                foreach (ITypeSymbol argument in named.TypeArguments)
                    Visit(compilation, argument, found, cancellationToken);

                return;
        }
    }

    private static bool IsLocalState(Compilation compilation, INamedTypeSymbol type)
    {
        return type.TypeParameters.Length == 0 &&
               type.TypeKind != TypeKind.Error &&
               SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly) &&
               StateSymbols.HasSerializedMembers(type) &&
               !type.GetAttributes().Any(static attribute =>
                   attribute.AttributeClass is { } attributeClass &&
                   PartialTypeModel.GetMetadataName(attributeClass) == SnapshotGenerator.SnapshotOfMetadataName);
    }

    /// <summary>
    ///     Reads the fields of one nested type, then examines the types of those fields. The method reads each type
    ///     one time. A type that it reads higher in the recursion counts as found, so a cycle of types stops the
    ///     recursion.
    /// </summary>
    private static void Add(
        Compilation compilation, INamedTypeSymbol type, Dictionary<string, NestedSchema?> found,
        CancellationToken cancellationToken)
    {
        string name = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (found.ContainsKey(name))
            return;

        found.Add(name, null);
        var fields = new List<NestedSchemaField>();
        var ids = new Dictionary<int, string>();
        var ignored = new List<DiagnosticInfo>();
        foreach (ISymbol member in type.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!StateSymbols.TryGetMember(type, member, out ITypeSymbol? memberType, out bool hasStorage) ||
                StateSymbols.IsScratch(member))
            {
                continue;
            }

            SerializedMember? parsed = SerializedMember.TryParse(
                member, StateSymbols.FindSerialize(member), hasStorage, "", null, WireNameChecks.None, false, ids, ignored);

            if (parsed is null)
                continue;

            ITypeSymbol? codec = parsed.Codec;
            fields.Add(new NestedSchemaField(parsed.Id, parsed.WireName, StateShape.ForMember(memberType!, codec)));
            if (codec is null)
                Visit(compilation, memberType!, found, cancellationToken);
        }

        found[name] = new NestedSchema(name, fields.OrderBy(static field => field.Id).ToEquatableArray());
    }
}
