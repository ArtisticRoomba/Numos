using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Numos.API.Generators.State;

/// <summary>
///     Reports code that can read the order of a set or dictionary when a restore or replay does not keep that order.
/// </summary>
/// <remarks>
///     <para>
///         A restore fills a set or dictionary again in canonical order, and replay decodes a command argument in the
///         same order. A live instance enumerates in an order that is a result of its history of insertions and
///         removals. The BCL types do not show that history. So code that enumerates one can run a different branch
///         after a restore.
///     </para>
///     <para>
///         The rule is applicable to a <c>[NumosSerialize]</c> field or property of type <c>HashSet&lt;T&gt;</c> or
///         <c>Dictionary&lt;TKey, TValue&gt;</c>, or of their <c>IReadOnly*</c> interfaces or <c>Frozen*</c> types.
///         It is not applicable when the attribute gives a codec. The type that declares the member, and its
///         assembly, are not important. The rule is also applicable to a parameter of one of those types on a
///         <c>[SolverCommand]</c> method or its <c>Apply{Name}</c>.
///     </para>
///     <para>
///         The analyzer examines each reference on its own. It does not examine where the value of a reference goes
///         in other code. A sort by the element, or by the key of a dictionary, stops the check when its comparer
///         cannot rank two different elements equal. LINQ sorts are stable, but such a sort has no ties, so the
///         restored order cannot change its result. <c>Min</c> and <c>Max</c> follow the same rule, because a tie
///         makes them return the first of the tied values.
///     </para>
///     <para>
///         The check cannot examine a set or dictionary in a different collection, or a sorted set or dictionary that
///         a restore must build. So a declaration rule rejects a set or dictionary that is a list or array element, a
///         set element, or a dictionary value. It also rejects a nullable <c>SortedSet&lt;T&gt;</c> or
///         <c>SortedDictionary&lt;TKey, TValue&gt;</c>. A last rule gives a warning when a <c>[NumosSerialize]</c>
///         member gets a <c>SortedSet&lt;string&gt;</c> or a <c>SortedDictionary&lt;string, TValue&gt;</c> without a
///         comparer. It also gives a warning when a permitted sort sorts strings with the default comparer. In the
///         two cases, the comparer uses the current culture.
///     </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StateOrderAnalyzer : DiagnosticAnalyzer
{
    private const string SerializeMetadataName = "Numos.CoreSim.State.NumosSerializeAttribute";
    private const string CommandAttributeMetadataName = "Numos.API.SolverCommandAttribute";
    private const string CommandApplyPrefix = "Apply";

    private static readonly string[] UnorderedSetMetadataNames =
    [
        "System.Collections.Generic.HashSet`1",
        "System.Collections.Generic.IReadOnlySet`1",
        "System.Collections.Frozen.FrozenSet`1",
    ];

    private static readonly string[] UnorderedDictionaryMetadataNames =
    [
        "System.Collections.Generic.Dictionary`2",
        "System.Collections.Generic.IReadOnlyDictionary`2",
        "System.Collections.Frozen.FrozenDictionary`2",
    ];

    private static readonly string[] ListMetadataNames =
    [
        "System.Collections.Generic.List`1",
        "System.Collections.Generic.IReadOnlyList`1",
        "System.Collections.Immutable.ImmutableArray`1",
    ];

    private static readonly HashSet<string> OrderFreeMethods = new(StringComparer.Ordinal)
    {
        "Contains", "ContainsKey", "ContainsValue", "TryGetValue", "GetValueOrDefault", "Add", "TryAdd", "Remove",
        "Clear", "EnsureCapacity", "TrimExcess", "UnionWith", "IntersectWith", "ExceptWith", "SymmetricExceptWith",
        "RemoveWhere", "IsSubsetOf", "IsSupersetOf", "IsProperSubsetOf", "IsProperSupersetOf", "Overlaps", "SetEquals",
    };

    private static readonly HashSet<string> SetPredicates = new(StringComparer.Ordinal)
    {
        "IsSubsetOf", "IsSupersetOf", "IsProperSubsetOf", "IsProperSupersetOf", "Overlaps", "SetEquals",
    };

    private static readonly HashSet<string> OrderFreeLinq = new(StringComparer.Ordinal)
    {
        "Count", "LongCount", "Any", "All", "Contains",
    };

    /// <summary>
    ///     Names the Numos value types whose <c>CompareTo</c> returns zero exactly when <c>Equals</c> is true.
    /// </summary>
    private static readonly string[] TieFreeMetadataNames =
    [
        "Numos.API.AtmosSimulationId",
        "Numos.API.AtmosCellRef",
        "Numos.API.GasMixtureId",
    ];

    private static readonly HashSet<string> OrderFreeCollectionExtensions = new(StringComparer.Ordinal)
    {
        "GetValueOrDefault", "TryAdd", "Remove",
    };

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [
        StateDiagnostics.RestoredOrderObserved,
        StateDiagnostics.CultureStringOrder,
        StateDiagnostics.OrderLostInCollection,
    ];

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (Symbols.Create(start.Compilation) is not { } symbols)
                return;

            start.RegisterOperationAction(
                symbols.AnalyzeReference,
                OperationKind.FieldReference,
                OperationKind.PropertyReference,
                OperationKind.ParameterReference);

            start.RegisterOperationAction(
                symbols.AnalyzeSortedCreation,
                OperationKind.ObjectCreation,
                OperationKind.CollectionExpression);

            start.RegisterSymbolAction(
                symbols.AnalyzeDeclaration,
                SymbolKind.Field,
                SymbolKind.Property,
                SymbolKind.Method);
        });
    }

    /// <summary>
    ///     Gives the reason that <c>IsOrderFree</c> found for its result.
    /// </summary>
    private enum Caveat
    {
        None,

        /// <summary>
        ///     The use is an order-free sort of strings with the default comparer, which follows the current culture.
        /// </summary>
        CultureSort,

        /// <summary>
        ///     The use is a sort, <c>Min</c>, or <c>Max</c> that can see the order only because two elements can
        ///     compare equal.
        /// </summary>
        Ties,
    }

    private sealed class Symbols
    {
        private readonly INamedTypeSymbol _serialize;
        private readonly INamedTypeSymbol? _command;
        private readonly ImmutableArray<INamedTypeSymbol> _unorderedSets;
        private readonly ImmutableArray<INamedTypeSymbol> _unorderedDictionaries;
        private readonly ImmutableArray<INamedTypeSymbol> _lists;
        private readonly ImmutableArray<INamedTypeSymbol> _tieFreeTypes;
        private readonly INamedTypeSymbol? _keyValuePair;
        private readonly INamedTypeSymbol? _stringComparer;
        private readonly INamedTypeSymbol? _defaultComparer;
        private readonly INamedTypeSymbol? _sortedSet;
        private readonly INamedTypeSymbol? _sortedDictionary;
        private readonly INamedTypeSymbol? _comparer;
        private readonly INamedTypeSymbol? _enumerable;
        private readonly INamedTypeSymbol? _collectionExtensions;
        private readonly INamedTypeSymbol? _collectionsMarshal;

        private Symbols(Compilation compilation, INamedTypeSymbol serialize)
        {
            _serialize = serialize;
            _command = compilation.GetTypeByMetadataName(CommandAttributeMetadataName);
            _unorderedSets = Resolve(compilation, UnorderedSetMetadataNames);
            _unorderedDictionaries = Resolve(compilation, UnorderedDictionaryMetadataNames);
            _lists = Resolve(compilation, ListMetadataNames);
            _tieFreeTypes = Resolve(compilation, TieFreeMetadataNames);
            _keyValuePair = compilation.GetTypeByMetadataName("System.Collections.Generic.KeyValuePair`2");
            _stringComparer = compilation.GetTypeByMetadataName("System.StringComparer");
            _defaultComparer = compilation.GetTypeByMetadataName("System.Collections.Generic.Comparer`1");
            _sortedSet = compilation.GetTypeByMetadataName("System.Collections.Generic.SortedSet`1");
            _sortedDictionary = compilation.GetTypeByMetadataName("System.Collections.Generic.SortedDictionary`2");
            _comparer = compilation.GetTypeByMetadataName("System.Collections.Generic.IComparer`1");
            _enumerable = compilation.GetTypeByMetadataName("System.Linq.Enumerable");
            _collectionExtensions =
                compilation.GetTypeByMetadataName("System.Collections.Generic.CollectionExtensions");
            _collectionsMarshal =
                compilation.GetTypeByMetadataName("System.Runtime.InteropServices.CollectionsMarshal");
        }

        public static Symbols? Create(Compilation compilation)
        {
            return compilation.GetTypeByMetadataName(SerializeMetadataName) is { } serialize
                ? new Symbols(compilation, serialize)
                : null;
        }

        public void AnalyzeReference(OperationAnalysisContext context)
        {
            (ISymbol symbol, ITypeSymbol type) = context.Operation switch
            {
                IFieldReferenceOperation field => ((ISymbol)field.Field, field.Field.Type),
                IPropertyReferenceOperation property => (property.Property, property.Property.Type),
                IParameterReferenceOperation parameter => (parameter.Parameter, parameter.Parameter.Type),
                _ => (null!, null!),
            };

            if (symbol is null || !IsUnordered(type, out bool dictionary))
                return;

            string? source = symbol switch
            {
                IParameterSymbol parameter when IsCommandParameter(parameter) => "replay decodes it",
                IFieldSymbol or IPropertySymbol when IsSerialized(symbol) => "a restore refills it",
                _ => null,
            };

            if (source is null)
                return;

            var caveat = Caveat.None;
            if (IsOrderFree(context.Operation, dictionary, ref caveat))
            {
                if (caveat == Caveat.CultureSort)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        StateDiagnostics.CultureStringOrder,
                        context.Operation.Syntax.GetLocation(),
                        symbol.Name,
                        "is sorted with the default string comparer"));
                }

                return;
            }

            string advice = (caveat, symbol) switch
            {
                (Caveat.Ties, IParameterSymbol) =>
                    "two elements can compare equal, so compare by a key that is unique, or take an IReadOnlyList<T>",
                (Caveat.Ties, _) =>
                    "two elements can compare equal, so compare by a key that is unique, or declare a SortedSet<T> " +
                    "with a comparer that never ties, or a List<T>",
                (_, IParameterSymbol) =>
                    "look entries up, sort by the element or key first (then by your own key), or take an " +
                    "IReadOnlyList<T>",
                _ =>
                    "look entries up, sort by the element or key first (then by your own key), or declare a " +
                    "SortedSet<T>, SortedDictionary<TKey, TValue>, or List<T>",
            };

            context.ReportDiagnostic(Diagnostic.Create(
                StateDiagnostics.RestoredOrderObserved,
                context.Operation.Syntax.GetLocation(),
                symbol.Name,
                source,
                advice));
        }

        /// <summary>
        ///     Reports a <c>SortedSet&lt;string&gt;</c> or <c>SortedDictionary&lt;string, TValue&gt;</c> that the code
        ///     builds without a comparer. The analyzer reports it only when it is the initializer or the assigned value
        ///     of a <c>[NumosSerialize]</c> member.
        /// </summary>
        public void AnalyzeSortedCreation(OperationAnalysisContext context)
        {
            IOperation creation = context.Operation;
            if (creation.Type is not INamedTypeSymbol type ||
                !(Is(type, _sortedSet) || Is(type, _sortedDictionary)) ||
                type.TypeArguments[0].SpecialType != SpecialType.System_String ||
                PassesComparer(creation) ||
                FindSerializedTarget(creation) is not { } member)
            {
                return;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                StateDiagnostics.CultureStringOrder,
                creation.Syntax.GetLocation(),
                member.Name,
                "gets a " + Display(type) + " without a comparer"));
        }

        /// <summary>
        ///     Reports a <c>[NumosSerialize]</c> member or a <c>[SolverCommand]</c> parameter with a type that holds a
        ///     set or dictionary that the order check cannot examine. It also reports a nullable sorted member.
        /// </summary>
        public void AnalyzeDeclaration(SymbolAnalysisContext context)
        {
            switch (context.Symbol)
            {
                case IFieldSymbol { IsImplicitlyDeclared: false } field when IsSerialized(field):
                    ReportDeclaration(context, field, field.Type, false);
                    break;
                case IPropertySymbol property when IsSerialized(property):
                    ReportDeclaration(context, property, property.Type, false);
                    break;
                case IMethodSymbol { PartialDefinitionPart: null } method when _command is not null &&
                                                                              IsCommand(method):
                    foreach (IParameterSymbol parameter in method.Parameters)
                        ReportDeclaration(context, parameter, parameter.Type, true);

                    break;
            }
        }

        private void ReportDeclaration(SymbolAnalysisContext context, ISymbol symbol, ITypeSymbol type, bool parameter)
        {
            if (symbol.Locations.IsDefaultOrEmpty || !symbol.Locations[0].IsInSource)
                return;

            string? reason = null;
            string advice;
            if (FindNested(type) is { } inner)
            {
                reason = "holds a " + Display(inner) + " inside another collection, which a restore rebuilds " +
                         "without the live order or comparer, and which the order check (NUMOSSTATE042) can't follow";
                advice = parameter
                    ? "take an IReadOnlyList<T>, or a [NumosSerialize] type that holds the inner collection"
                    : "use a List<T>, or move the inner collection into a [NumosSerialize] member of a nested " +
                      "state type, where the order check reaches it";
            }
            else
            {
                advice = "make it non-nullable, so the restore refills the instance and keeps its comparer";
                if (!parameter &&
                    type.NullableAnnotation == NullableAnnotation.Annotated &&
                    IsSorted(type))
                {
                    reason = "is a nullable " + Display(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)) +
                             ", so a restore that finds it null builds one with the canonical comparer instead of " +
                             "the live one";
                }
            }

            if (reason is null)
                return;

            context.ReportDiagnostic(Diagnostic.Create(
                StateDiagnostics.OrderLostInCollection,
                symbol.Locations[0],
                symbol.Name,
                reason,
                advice));
        }

        /// <summary>
        ///     Finds the first set or dictionary, unordered or sorted, in <paramref name="type" /> at all depths. It
        ///     must be a list or array element, a set element, or a dictionary value.
        /// </summary>
        /// <remarks>
        ///     A nested state type stops the search. The analyzer examines its own members where the code declares
        ///     them.
        /// </remarks>
        private ITypeSymbol? FindNested(ITypeSymbol type)
        {
            foreach (ITypeSymbol held in HeldTypes(StripNullable(type)))
            {
                ITypeSymbol inner = StripNullable(held);
                if (IsUnordered(inner, out _) || IsSorted(inner))
                    return inner;

                if (FindNested(inner) is { } deeper)
                    return deeper;
            }

            return null;
        }

        /// <summary>
        ///     Gets the element type of a list, array, or set, or the value type of a dictionary. For other types, it
        ///     gets no types.
        /// </summary>
        private IEnumerable<ITypeSymbol> HeldTypes(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol array)
                return [array.ElementType];

            if (type is not INamedTypeSymbol { IsGenericType: true } named)
                return [];

            INamedTypeSymbol definition = named.OriginalDefinition;
            if (_lists.Contains(definition, SymbolEqualityComparer.Default) ||
                _unorderedSets.Contains(definition, SymbolEqualityComparer.Default) ||
                Is(definition, _sortedSet))
            {
                return [named.TypeArguments[0]];
            }

            return _unorderedDictionaries.Contains(definition, SymbolEqualityComparer.Default) ||
                   Is(definition, _sortedDictionary)
                ? [named.TypeArguments[1]]
                : [];
        }

        private static ITypeSymbol StripNullable(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                return nullable.TypeArguments[0];

            return type.NullableAnnotation == NullableAnnotation.Annotated
                ? type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                : type;
        }

        private bool IsSorted(ITypeSymbol type)
        {
            return Is(type, _sortedSet) || Is(type, _sortedDictionary);
        }

        private static string Display(ITypeSymbol type)
        {
            return type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        }

        /// <summary>
        ///     Returns <see langword="true" /> if this operation on a reference cannot read the order of the
        ///     collection.
        /// </summary>
        /// <param name="reference">The reference, or a conditional access placeholder for it.</param>
        /// <param name="dictionary">
        ///     <see langword="true" /> if the collection is a dictionary, and <see langword="false" /> if it is a set.
        /// </param>
        /// <param name="caveat">
        ///     Receives <see cref="Caveat.CultureSort" /> or <see cref="Caveat.Ties" /> when one of them applies.
        /// </param>
        private bool IsOrderFree(IOperation reference, bool dictionary, ref Caveat caveat)
        {
            IOperation use = reference;
            IOperation? parent = use.Parent;
            while (parent is IConversionOperation)
            {
                use = parent;
                parent = parent.Parent;
            }

            switch (parent)
            {
                case IPropertyReferenceOperation property when property.Instance == use:
                    return property.Property.IsIndexer || property.Property.Name is "Count" or "Comparer";
                case IInvocationOperation invocation when invocation.Instance == use:
                    return OrderFreeMethods.Contains(invocation.TargetMethod.Name);
                case IArgumentOperation argument:
                    return IsOrderFreeArgument(argument, use == reference, dictionary, ref caveat);
                case IConditionalAccessOperation access when access.Operation == use:
                    return FindConditionalInstance(access) is { } instance &&
                           IsOrderFree(instance, dictionary, ref caveat);
                case ISimpleAssignmentOperation assignment when assignment.Target == use:
                case ICoalesceAssignmentOperation coalesce when coalesce.Target == use:
                case INameOfOperation:
                    return true;
                case IBinaryOperation binary:
                    // This is reference equality, which includes a null check.
                    return binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
                           binary.OperatorMethod is null;
                case IIsPatternOperation pattern:
                    return IsNullPattern(pattern.Pattern);
                default:
                    return false;
            }
        }

        private bool IsOrderFreeArgument(
            IArgumentOperation argument, bool unconverted, bool dictionary, ref Caveat caveat)
        {
            if (argument.Parameter is not { } parameter)
                return false;

            // If the code gives the member as an out argument, the call writes it.
            if (unconverted && parameter.RefKind == RefKind.Out)
                return true;

            switch (argument.Parent)
            {
                case IObjectCreationOperation creation:
                    return creation.Type is { } created &&
                           (Is(created, _sortedSet) || Is(created, _sortedDictionary));
                case IInvocationOperation invocation:
                {
                    IMethodSymbol method = invocation.TargetMethod;
                    if (invocation.Instance is not null)
                    {
                        // A set predicate on a different set reads this one as a set.
                        string? space = method.ContainingNamespace?.ToDisplayString();
                        return parameter.Ordinal == 0 &&
                               SetPredicates.Contains(method.Name) &&
                               space?.StartsWith("System.Collections", StringComparison.Ordinal) == true;
                    }

                    if (parameter.Ordinal != 0)
                        return false;

                    INamedTypeSymbol owner = method.ContainingType;
                    if (Is(owner, _enumerable))
                    {
                        return OrderFreeLinq.Contains(method.Name) ||
                               (method.Name is "Min" or "Max"
                                   ? IsTieFreeExtreme(invocation, ref caveat)
                                   : IsTieFreeSort(invocation, dictionary, ref caveat));
                    }

                    return (Is(owner, _collectionExtensions) && OrderFreeCollectionExtensions.Contains(method.Name)) ||
                           (Is(owner, _collectionsMarshal) &&
                            method.Name is "GetValueRefOrNullRef" or "GetValueRefOrAddDefault");
                }
                default:
                    return false;
            }
        }

        /// <summary>
        ///     Returns <see langword="true" /> if <paramref name="invocation" /> sorts with no ties. That is
        ///     <c>Order</c> or <c>OrderDescending</c>. It is also <c>OrderBy</c> or <c>OrderByDescending</c> with a key
        ///     selector that returns the element of a set or the <c>Key</c> of a dictionary entry. The comparer must be
        ///     <c>StringComparer.Ordinal</c>, or the default comparer of a type that <see cref="IsTieFreeType" />
        ///     accepts or of <see cref="string" />.
        /// </summary>
        /// <param name="invocation">The sort, with the collection as its first argument.</param>
        /// <param name="dictionary">
        ///     <see langword="true" /> if the collection is a dictionary, and <see langword="false" /> if it is a set.
        /// </param>
        /// <param name="caveat">
        ///     Receives <see cref="Caveat.CultureSort" /> for strings with the default comparer, or
        ///     <see cref="Caveat.Ties" /> when only the compared type stops the sort.
        /// </param>
        /// <remarks>
        ///     A set holds no two elements, and a dictionary no two keys, that are equal under default equality. A
        ///     comparer that returns zero only for equal values therefore never ties here. Other comparers can rank
        ///     two different entries equal. A stable sort then keeps them in the order that the collection enumerates
        ///     them, and a restore changes that order. The default string comparer can tie different strings too, but
        ///     <see cref="StateDiagnostics.CultureStringOrder" /> already tells the author to pass
        ///     <c>StringComparer.Ordinal</c>.
        /// </remarks>
        private bool IsTieFreeSort(IInvocationOperation invocation, bool dictionary, ref Caveat caveat)
        {
            IMethodSymbol method = invocation.TargetMethod;
            int selectors = method.Name switch
            {
                "Order" or "OrderDescending" => 0,
                "OrderBy" or "OrderByDescending" => 1,
                _ => -1,
            };

            int length = method.Parameters.Length;
            if (selectors < 0 || (length != 1 + selectors && length != 2 + selectors))
                return false;

            IOperation? selector = null;
            IOperation? comparer = null;
            foreach (IArgumentOperation argument in invocation.Arguments)
            {
                if (argument.Parameter?.Ordinal == 1 && selectors == 1)
                    selector = argument.Value;
                else if (argument.Parameter?.Ordinal == 1 + selectors)
                    comparer = argument.Value;
            }

            bool defaultComparer = true;
            if (comparer is not null)
            {
                if (IsTotalComparer(comparer) is not { } isDefault)
                    return false;

                defaultComparer = isDefault;
            }

            if (selectors == 1 && !SelectsElementOrKey(selector, dictionary))
                return false;

            // Order<T> compares T, and OrderBy<TSource, TKey> compares TKey.
            return IsTieFreeComparison(method.TypeArguments[selectors], defaultComparer, ref caveat);
        }

        /// <summary>
        ///     Returns <see langword="true" /> if <paramref name="selector" /> is a lambda that returns the element of
        ///     a set, or the <c>Key</c> of a dictionary entry.
        /// </summary>
        private bool SelectsElementOrKey(IOperation? selector, bool dictionary)
        {
            while (selector is IConversionOperation conversion)
                selector = conversion.Operand;

            if (selector is not IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda } ||
                lambda.Symbol.Parameters.Length != 1 ||
                lambda.Body.Operations.Length != 1 ||
                lambda.Body.Operations[0] is not IReturnOperation { ReturnedValue: { } returned })
            {
                return false;
            }

            while (returned is IConversionOperation { Conversion.IsIdentity: true } identity)
                returned = identity.Operand;

            IParameterSymbol element = lambda.Symbol.Parameters[0];
            if (!dictionary)
            {
                return returned is IParameterReferenceOperation reference &&
                       SymbolEqualityComparer.Default.Equals(reference.Parameter, element);
            }

            return returned is IPropertyReferenceOperation
                   {
                       Property.Name: "Key",
                       Instance: IParameterReferenceOperation { Parameter: { } entry },
                   } key &&
                   Is(key.Property.ContainingType, _keyValuePair) &&
                   SymbolEqualityComparer.Default.Equals(entry, element);
        }

        /// <summary>
        ///     Returns <see langword="true" /> if <paramref name="invocation" /> is a LINQ <c>Min</c> or <c>Max</c>
        ///     that cannot see the order. With no selector, the comparison must pass
        ///     <see cref="IsTieFreeComparison" />. With a selector, the selector must return a type that
        ///     <see cref="IsTieFreeKey" /> accepts.
        /// </summary>
        /// <remarks>
        ///     When two values compare equal, <c>Min</c> and <c>Max</c> return the first of them. So a tie can return
        ///     a different element, or for a selected <c>-0.0</c> and <c>0.0</c>, a different bit pattern.
        /// </remarks>
        private bool IsTieFreeExtreme(IInvocationOperation invocation, ref Caveat caveat)
        {
            IMethodSymbol method = invocation.TargetMethod;
            bool tieFree;
            if (method.Parameters.Length == 1)
            {
                tieFree = IsTieFreeComparison(method.ReturnType, true, ref caveat) && caveat != Caveat.CultureSort;
            }
            else if (method.Parameters.Length == 2 && Is(method.Parameters[1].Type, _comparer))
            {
                IOperation? comparer = invocation.Arguments
                    .FirstOrDefault(static argument => argument.Parameter?.Ordinal == 1)?.Value;

                tieFree = comparer is not null &&
                          IsTotalComparer(comparer) is { } isDefault &&
                          IsTieFreeComparison(method.ReturnType, isDefault, ref caveat) &&
                          caveat != Caveat.CultureSort;
            }
            else
            {
                tieFree = method.Parameters.Length == 2 && IsTieFreeKey(method.ReturnType);
            }

            caveat = tieFree ? Caveat.None : Caveat.Ties;
            return tieFree;
        }

        /// <summary>
        ///     Returns <see langword="true" /> if a comparison of <paramref name="compared" /> values never ties on
        ///     distinct elements of a set or keys of a dictionary.
        /// </summary>
        /// <param name="compared">The type that the comparer compares.</param>
        /// <param name="defaultComparer">
        ///     <see langword="true" /> for the default comparer, and <see langword="false" /> for
        ///     <c>StringComparer.Ordinal</c>.
        /// </param>
        /// <param name="caveat">
        ///     Receives <see cref="Caveat.CultureSort" /> for <see cref="string" /> with the default comparer, or
        ///     <see cref="Caveat.Ties" /> when the result is <see langword="false" />.
        /// </param>
        private bool IsTieFreeComparison(ITypeSymbol compared, bool defaultComparer, ref Caveat caveat)
        {
            if (!defaultComparer)
                return true;

            if (StripNullable(compared).SpecialType == SpecialType.System_String)
            {
                caveat = Caveat.CultureSort;
                return true;
            }

            if (IsTieFreeType(compared))
                return true;

            caveat = Caveat.Ties;
            return false;
        }

        /// <summary>
        ///     Returns <see langword="true" /> if two values of <paramref name="type" /> that the default comparer
        ///     ranks equal are also equal under default equality. A set cannot hold two such values.
        /// </summary>
        /// <remarks>
        ///     The comparer of a <c>ValueTuple</c> ties only when each element ties, so a tuple of such types also
        ///     qualifies. <c>float</c> and <c>double</c> qualify because default equality treats <c>-0.0</c> and
        ///     <c>0.0</c> as equal, and every NaN as equal.
        /// </remarks>
        private bool IsTieFreeType(ITypeSymbol type)
        {
            type = StripNullable(type);
            switch (type.SpecialType)
            {
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                    return true;
            }

            if (IsTieFreeKey(type))
                return true;

            if (type is INamedTypeSymbol { IsTupleType: true } tuple)
                return tuple.TupleElements.All(element => IsTieFreeType(element.Type));

            return _tieFreeTypes.Contains(type.OriginalDefinition, SymbolEqualityComparer.Default);
        }

        /// <summary>
        ///     Returns <see langword="true" /> for an integral primitive, <c>char</c>, <c>bool</c>, or an enum. Two of
        ///     these values that compare equal have the same bits.
        /// </summary>
        private static bool IsTieFreeKey(ITypeSymbol type)
        {
            type = StripNullable(type);
            if (type.TypeKind == TypeKind.Enum)
                return true;

            switch (type.SpecialType)
            {
                case SpecialType.System_Boolean:
                case SpecialType.System_Char:
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                case SpecialType.System_IntPtr:
                case SpecialType.System_UIntPtr:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        ///     Identifies a comparer argument that reads <c>StringComparer.Ordinal</c> or
        ///     <c>Comparer&lt;T&gt;.Default</c> directly.
        /// </summary>
        /// <returns>
        ///     <see langword="true" /> for <c>Comparer&lt;T&gt;.Default</c>, <see langword="false" /> for
        ///     <c>StringComparer.Ordinal</c>, and <see langword="null" /> for all other comparers.
        /// </returns>
        private bool? IsTotalComparer(IOperation value)
        {
            while (value is IConversionOperation conversion)
                value = conversion.Operand;

            if (value is not IPropertyReferenceOperation { Instance: null, Property: { IsStatic: true } property })
                return null;

            if (property.Name == "Ordinal" && Is(property.ContainingType, _stringComparer))
                return false;

            if (property.Name == "Default" && Is(property.ContainingType, _defaultComparer))
                return true;

            return null;
        }

        /// <summary>
        ///     Finds the placeholder for the value of <c>access.Operation</c> in <c>access.WhenNotNull</c>.
        /// </summary>
        /// <remarks>
        ///     A placeholder is part of the nearest conditional access that holds it in its <c>WhenNotNull</c>. A
        ///     placeholder in the <c>Operation</c> of a nested access, as in <c>a?.b?.c</c>, is part of the outer
        ///     access.
        /// </remarks>
        private static IConditionalAccessInstanceOperation? FindConditionalInstance(IConditionalAccessOperation access)
        {
            foreach (IOperation candidate in access.WhenNotNull.DescendantsAndSelf())
            {
                if (candidate is not IConditionalAccessInstanceOperation instance)
                    continue;

                IOperation child = instance;
                for (IOperation? current = instance.Parent; current is not null; current = current.Parent)
                {
                    if (current is IConditionalAccessOperation owner && owner.WhenNotNull == child)
                    {
                        if (owner == access)
                            return instance;

                        break;
                    }

                    child = current;
                }
            }

            return null;
        }

        private static bool IsNullPattern(IPatternOperation pattern)
        {
            while (pattern is INegatedPatternOperation negated)
                pattern = negated.Pattern;

            return pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } };
        }

        private bool IsUnordered(ITypeSymbol type, out bool dictionary)
        {
            dictionary = false;
            if (type is not INamedTypeSymbol { IsGenericType: true } named)
                return false;

            if (_unorderedSets.Contains(named.OriginalDefinition, SymbolEqualityComparer.Default))
                return true;

            dictionary = _unorderedDictionaries.Contains(named.OriginalDefinition, SymbolEqualityComparer.Default);
            return dictionary;
        }

        private static ImmutableArray<INamedTypeSymbol> Resolve(Compilation compilation, string[] metadataNames)
        {
            return [..metadataNames.Select(compilation.GetTypeByMetadataName).OfType<INamedTypeSymbol>()];
        }

        /// <summary>
        ///     Returns <see langword="true" /> if <paramref name="symbol" /> has a <c>[NumosSerialize]</c> with no
        ///     codec. A codec sets the order of the data that it writes.
        /// </summary>
        private bool IsSerialized(ISymbol symbol)
        {
            if (symbol is IPropertySymbol { IsIndexer: true })
                return false;

            foreach (AttributeData attribute in symbol.GetAttributes())
            {
                if (!SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _serialize))
                    continue;

                foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
                {
                    if (argument.Key == "Codec" && argument.Value.Value is not null)
                        return false;
                }

                return true;
            }

            return false;
        }

        /// <summary>
        ///     Returns <see langword="true" /> if <paramref name="parameter" /> is a parameter of a
        ///     <c>[SolverCommand]</c> method. It also returns <see langword="true" /> for a parameter of the
        ///     <c>Apply{Name}</c> method of a <c>[SolverCommand]</c> method <c>Name</c> in the same type.
        /// </summary>
        private bool IsCommandParameter(IParameterSymbol parameter)
        {
            if (_command is null || parameter.ContainingSymbol is not IMethodSymbol { ContainingType: { } type } method)
                return false;

            if (IsCommand(method))
                return true;

            if (method.Name.Length <= CommandApplyPrefix.Length ||
                !method.Name.StartsWith(CommandApplyPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            foreach (ISymbol member in type.GetMembers(method.Name.Substring(CommandApplyPrefix.Length)))
            {
                if (member is IMethodSymbol command && IsCommand(command))
                    return true;
            }

            return false;
        }

        private bool IsCommand(IMethodSymbol method)
        {
            return HasAttribute(method, _command) ||
                   (method.PartialDefinitionPart is { } definition && HasAttribute(definition, _command)) ||
                   (method.PartialImplementationPart is { } implementation && HasAttribute(implementation, _command));
        }

        private bool PassesComparer(IOperation creation)
        {
            if (creation is not IObjectCreationOperation { Constructor: not null } objectCreation)
            {
                return creation is ICollectionExpressionOperation { ConstructMethod: IMethodSymbol construct } &&
                       construct.Parameters.Any(parameter => Is(parameter.Type, _comparer));
            }

            foreach (IArgumentOperation argument in objectCreation.Arguments)
            {
                if (argument.Parameter is { } parameter &&
                    Is(parameter.Type, _comparer) &&
                    argument.ArgumentKind != ArgumentKind.DefaultValue &&
                    !IsNullConstant(argument.Value))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsNullConstant(IOperation value)
        {
            while (value is IConversionOperation conversion)
                value = conversion.Operand;

            return value.ConstantValue is { HasValue: true, Value: null } || value is IDefaultValueOperation;
        }

        /// <summary>
        ///     Gets the <c>[NumosSerialize]</c> member that gets its value from <paramref name="creation" /> through an
        ///     initializer or an assignment. The result is null when there is no such member.
        /// </summary>
        private ISymbol? FindSerializedTarget(IOperation creation)
        {
            IOperation? parent = creation.Parent;
            while (parent is IConversionOperation)
                parent = parent.Parent;

            ISymbol? target = parent switch
            {
                IFieldInitializerOperation initializer => initializer.InitializedFields.FirstOrDefault(),
                IPropertyInitializerOperation initializer => initializer.InitializedProperties.FirstOrDefault(),
                IAssignmentOperation { Target: IFieldReferenceOperation field } => field.Field,
                IAssignmentOperation { Target: IPropertyReferenceOperation property } => property.Property,
                _ => null,
            };

            return target is not null && IsSerialized(target) ? target : null;
        }

        private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol? attributeType)
        {
            foreach (AttributeData attribute in symbol.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType))
                    return true;
            }

            return false;
        }

        private static bool Is(ITypeSymbol type, INamedTypeSymbol? expected)
        {
            return expected is not null && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, expected);
        }
    }
}
