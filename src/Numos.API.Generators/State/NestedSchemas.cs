using Microsoft.CodeAnalysis;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     One state field of a nested state type, before alias resolution.
/// </summary>
/// <param name="Id">The field's wire id.</param>
/// <param name="WireName">The name the id hashes.</param>
/// <param name="Shape">The member's shape, which may still hold quantity aliases.</param>
internal sealed record NestedSchemaField(int Id, string WireName, StateShape Shape);

/// <summary>
///     A state type in the compilation being generated that another state type holds, with the fields its own
///     generated code writes.
/// </summary>
/// <param name="TypeName">The fully qualified type, the way <see cref="StateShape.Name" /> holds it.</param>
/// <param name="Fields">The type's state fields in ascending id order.</param>
internal sealed record NestedSchema(string TypeName, EquatableArray<NestedSchemaField> Fields);

/// <summary>
///     Finds the nested state types that a type's fingerprint folds in at build time.
/// </summary>
/// <remarks>
///     <para>
///         Each generator sees only its own output, so a parent can't read a nested type's generated fingerprint. This
///         reads the nested type's fields from its symbols instead, with the member rules
///         <see cref="StateGenerator" /> applies to a type built from data. Such a type can't derive from another
///         class, so its own members are all of its state.
///     </para>
///     <para>
///         Only a type in the same compilation that marks members and isn't a snapshot is read. Its fields are what
///         its own generated code writes. A type from another assembly is folded in at run time instead, because that
///         assembly can change after this build. A snapshot's members come from its live type, which only
///         <see cref="SnapshotGenerator" /> resolves.
///     </para>
/// </remarks>
internal static class NestedSchemas
{
    /// <summary>
    ///     Gets every nested state type the marked members of <paramref name="owners" /> reach, at any depth.
    /// </summary>
    /// <param name="compilation">The compilation being generated.</param>
    /// <param name="owners">The types whose marked members to follow, such as a class and its base classes.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <returns>The nested types, ordered by name.</returns>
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
    ///     Finds the nested state types inside a member type: the type itself, or an element, key, value, or nullable
    ///     underlying type at any depth.
    /// </summary>
    /// <remarks>
    ///     It looks through every type argument and array element, which covers every wrapper
    ///     <see cref="StateShape.From" /> accepts. A type the shape rejects only adds an entry nothing looks up.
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
    ///     Reads one nested type's fields and follows them. A type already seen, or still being read higher up, is
    ///     skipped, so a type that reaches itself ends the walk.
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
