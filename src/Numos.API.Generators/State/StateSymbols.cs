using System.Globalization;
using Microsoft.CodeAnalysis;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     Symbol helpers for the attributes and members that <see cref="StateGenerator" /> and
///     <see cref="SnapshotGenerator" /> both read.
/// </summary>
internal static class StateSymbols
{
    private const string SerializeMetadataName = "Numos.CoreSim.State.NumosSerializeAttribute";
    private const string IgnoreMetadataName = "Numos.CoreSim.State.NumosIgnoreAttribute";
    private const string ScratchMetadataName = "Numos.CoreSim.State.NumosScratchAttribute";
    private const string DescriptionMetadataName = "System.ComponentModel.DescriptionAttribute";
    private const string RangeMetadataName = "System.ComponentModel.DataAnnotations.RangeAttribute";

    private static readonly string[] MutableCollections =
    [
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.Queue`1",
        "System.Collections.Generic.Stack`1",
        "System.Collections.Generic.SortedDictionary`2",
        "System.Collections.Generic.SortedSet`1",
        "System.Collections.Generic.LinkedList`1",
    ];

    /// <summary>
    ///     Gets the <c>[NumosSerialize]</c> on <paramref name="symbol" />, or null.
    /// </summary>
    public static AttributeData? FindSerialize(ISymbol symbol) => symbol.FindAttribute(SerializeMetadataName);

    /// <summary>
    ///     Whether <paramref name="symbol" /> has <c>[NumosIgnore]</c>.
    /// </summary>
    public static bool IsIgnored(ISymbol symbol) => symbol.FindAttribute(IgnoreMetadataName) is not null;

    /// <summary>
    ///     Whether <paramref name="symbol" /> has <c>[NumosScratch]</c>.
    /// </summary>
    public static bool IsScratch(ISymbol symbol) => symbol.FindAttribute(ScratchMetadataName) is not null;

    /// <summary>
    ///     Gets the text of the <c>[Description]</c> on <paramref name="symbol" />, or null.
    /// </summary>
    public static string? FindDescription(ISymbol symbol) =>
        symbol.FindAttribute(DescriptionMetadataName) is { ConstructorArguments: { Length: 1 } arguments } &&
        arguments[0].Value is string text
            ? text
            : null;

    /// <summary>
    ///     Gets the <c>[Range]</c> on <paramref name="symbol" />, or null.
    /// </summary>
    public static AttributeData? FindRange(ISymbol symbol) => symbol.FindAttribute(RangeMetadataName);

    /// <summary>
    ///     Reads the limits of a <c>[Range]</c>. The result is null when the limits are not numbers.
    /// </summary>
    /// <remarks>
    ///     This method parses the strings of the <c>Range(Type, string, string)</c> constructor with the
    ///     invariant culture.
    /// </remarks>
    public static StateRangeModel? ReadRange(AttributeData range)
    {
        System.Collections.Immutable.ImmutableArray<TypedConstant> arguments = range.ConstructorArguments;
        double minimum;
        double maximum;
        if (arguments.Length == 2 && arguments[0].Value is int intLow && arguments[1].Value is int intHigh)
        {
            minimum = intLow;
            maximum = intHigh;
        }
        else if (arguments.Length == 2 && arguments[0].Value is double low && arguments[1].Value is double high)
        {
            minimum = low;
            maximum = high;
        }
        else if (arguments.Length != 3 ||
                 arguments[1].Value is not string lowText ||
                 arguments[2].Value is not string highText ||
                 !double.TryParse(lowText, NumberStyles.Float, CultureInfo.InvariantCulture, out minimum) ||
                 !double.TryParse(highText, NumberStyles.Float, CultureInfo.InvariantCulture, out maximum))
        {
            return null;
        }

        return new StateRangeModel(
            minimum,
            maximum,
            range.TryGetNamed("MinimumIsExclusive", out TypedConstant lowExclusive) && lowExclusive.Value is true,
            range.TryGetNamed("MaximumIsExclusive", out TypedConstant highExclusive) && highExclusive.Value is true);
    }

    /// <summary>
    ///     Whether <paramref name="property" /> is an auto-property whose backing field carries <c>[NumosSerialize]</c>
    ///     or <c>[NumosScratch]</c>, which is what <c>[field: ...]</c> produces. Both draw their own error.
    /// </summary>
    public static bool HasMarkedBackingField(IPropertySymbol property) =>
        property.ContainingType is { } type && type.FindBackingField(property) is { } backing &&
        (FindSerialize(backing) is not null || IsScratch(backing));

    /// <summary>
    ///     Reports a <c>[NumosSerialize]</c> or <c>[NumosScratch]</c> that the generators can't honor, found on
    ///     <paramref name="member" />.
    /// </summary>
    /// <param name="member">Any member of the type being read.</param>
    /// <param name="ownerDisplayName">The type that declares the member, for diagnostics.</param>
    /// <param name="fallback">Where the diagnostic points when the member has no source location.</param>
    /// <param name="diagnostics">Receives the diagnostic.</param>
    /// <returns>True when a diagnostic was added, so the caller can stop generating for the type.</returns>
    /// <remarks>
    ///     <para>
    ///         Two marks are never read. One is on an indexer, which holds no single value. The other is
    ///         <c>[field: NumosSerialize]</c> on a property, which the compiler puts on the backing field. The backing
    ///         field gives the diagnostic, at the location of its property, so each mark gets only one diagnostic.
    ///         <c>[NumosScratch]</c> on an indexer, and <c>[field: NumosScratch]</c>, get diagnostics in the same way.
    ///     </para>
    ///     <para>
    ///         Call this for every member before the caller's own filters, because those filters drop backing fields
    ///         and implicitly declared members.
    ///     </para>
    /// </remarks>
    public static bool ReportUnsupportedMark(
        ISymbol member, string ownerDisplayName, LocationInfo? fallback, List<DiagnosticInfo> diagnostics)
    {
        switch (member)
        {
            case IPropertySymbol { IsIndexer: true } indexer when FindSerialize(indexer) is not null:
                string parameters = string.Join(", ", indexer.Parameters.Select(static parameter => parameter.Type.ToDisplayString()));
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        StateDiagnostics.Indexer,
                        LocationInfo.From(indexer.Locations.FirstOrDefault()) ?? fallback,
                        ownerDisplayName + ".this[" + parameters + "]"));

                return true;

            case IFieldSymbol { AssociatedSymbol: IPropertySymbol property } backing when FindSerialize(backing) is not null:
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        StateDiagnostics.BackingFieldTarget,
                        LocationInfo.From(property.Locations.FirstOrDefault()) ?? fallback,
                        ownerDisplayName + "." + property.Name));

                return true;

            case IPropertySymbol { IsIndexer: true } indexer when IsScratch(indexer):
                string types = string.Join(", ", indexer.Parameters.Select(static parameter => parameter.Type.ToDisplayString()));
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        StateDiagnostics.ScratchOutsideSolver,
                        LocationInfo.From(indexer.Locations.FirstOrDefault()) ?? fallback,
                        ownerDisplayName + ".this[" + types + "]"));

                return true;

            case IFieldSymbol { AssociatedSymbol: IPropertySymbol property } backing when IsScratch(backing):
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        StateDiagnostics.ScratchOutsideSolver,
                        LocationInfo.From(property.Locations.FirstOrDefault()) ?? fallback,
                        ownerDisplayName + "." + property.Name));

                return true;

            default:
                return false;
        }
    }

    /// <summary>
    ///     Whether a member could hold state: a writable field, or a property with a setter.
    /// </summary>
    /// <remarks>
    ///     Readonly fields and get-only auto-properties do not count. They're set once in a constructor, which on a
    ///     participating type usually means a cache derived from the marked members.
    /// </remarks>
    public static bool IsMutable(ISymbol member)
    {
        return member switch
        {
            IFieldSymbol field => !field.IsReadOnly,
            IPropertySymbol property => property.SetMethod is not null,
            _ => false,
        };
    }

    /// <summary>
    ///     Decides whether <paramref name="member" /> is a field or property the state generators look at.
    /// </summary>
    /// <param name="type">The member's type.</param>
    /// <param name="member">A member of <paramref name="type" />.</param>
    /// <param name="memberType">The value type of the field or property.</param>
    /// <param name="hasStorage">
    ///     Whether the member stores a value: any declared field, or a property with a backing field (auto-properties,
    ///     positional record properties, and <c>field</c>-keyword properties).
    /// </param>
    /// <returns>False for members that are never state, such as methods, indexers, and backing fields.</returns>
    public static bool TryGetMember(
        INamedTypeSymbol type, ISymbol member,
        out ITypeSymbol? memberType, out bool hasStorage)
    {
        memberType = null;
        hasStorage = false;
        switch (member)
        {
            case IFieldSymbol field:
                // Backing fields are covered through their property. Other synthesized fields are not the user's.
                if (field.AssociatedSymbol is not null || field.IsImplicitlyDeclared)
                    return false;

                memberType = field.Type;
                hasStorage = true;
                return true;

            case IPropertySymbol { IsIndexer: false } property:
                memberType = property.Type;
                hasStorage = type.HasBackingField(property);

                // Compiler-synthesized record members such as EqualityContract have no storage and can't be marked.
                return hasStorage || !property.IsImplicitlyDeclared;

            default:
                return false;
        }
    }

    /// <summary>
    ///     Whether the attribute passes the named argument <paramref name="name" />, whatever its value.
    /// </summary>
    public static bool HasNamedArgument(AttributeData attribute, string name) => attribute.TryGetNamed(name, out _);

    /// <summary>
    ///     Gets the string value of the named argument <paramref name="name" />, or null.
    /// </summary>
    public static string? NamedString(AttributeData attribute, string name) =>
        attribute.TryGetNamed(name, out TypedConstant value) ? value.Value as string : null;

    /// <summary>
    ///     Gets the <c>typeof</c> value of the named argument <paramref name="name" />, or null.
    /// </summary>
    public static ITypeSymbol? NamedType(AttributeData attribute, string name) =>
        attribute.TryGetNamed(name, out TypedConstant value) ? value.Value as ITypeSymbol : null;

    /// <summary>
    ///     Gets the <c>Codec</c> a <c>[NumosSerialize]</c> names, or null.
    /// </summary>
    public static ITypeSymbol? CodecOf(AttributeData serialize) => NamedType(serialize, "Codec");

    /// <summary>
    ///     Whether <paramref name="type" /> has a field or property marked <c>[NumosSerialize]</c>.
    /// </summary>
    public static bool HasSerializedMembers(INamedTypeSymbol type)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IFieldSymbol or IPropertySymbol && FindSerialize(member) is not null)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="type" /> has a field or property marked <c>[NumosScratch]</c>, backing fields included.
    /// </summary>
    public static bool HasScratchMembers(INamedTypeSymbol type)
    {
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IFieldSymbol or IPropertySymbol && IsScratch(member))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="member" /> is a readonly field or get-only property that holds an array or a mutable
    ///     <c>System.Collections.Generic</c> collection.
    /// </summary>
    /// <remarks>
    ///     <see cref="IsMutable" /> passes these, but a solver fills them as it runs, and a restore keeps what they hold.
    /// </remarks>
    public static bool HoldsMutableCollection(ISymbol member)
    {
        ITypeSymbol? type = member switch
        {
            IFieldSymbol { IsReadOnly: true } field => field.Type,
            IPropertySymbol { SetMethod: null } property => property.Type,
            _ => null,
        };

        return type is IArrayTypeSymbol ||
               (type is INamedTypeSymbol named &&
                Array.IndexOf(MutableCollections, PartialTypeModel.GetMetadataName(named.OriginalDefinition)) >= 0);
    }

    /// <summary>
    ///     Gets whether <paramref name="member" /> has <c>[NumosSerialize]</c>, and whether that names a codec.
    /// </summary>
    public static bool IsSerialized(ISymbol member, out bool hasCodec)
    {
        AttributeData? attribute = FindSerialize(member);
        hasCodec = attribute is not null && CodecOf(attribute) is not null;
        return attribute is not null;
    }
}
