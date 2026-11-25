using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Numos.API.Generators.State;

/// <summary>
///     Reports code that can see the order of a set or dictionary whose order a restore or replay does not keep.
/// </summary>
/// <remarks>
///     <para>
///         A restore refills a set or dictionary in canonical order, and replay decodes a command argument the same
///         way. The live instance enumerates in an order that depends on its insertion and removal history, which the
///         BCL types do not expose. So code that enumerates one can take a different path after a restore.
///     </para>
///     <para>
///         The rule covers a <c>[NumosSerialize]</c> field or property, on any type and from any assembly, whose type
///         is <c>HashSet&lt;T&gt;</c>, <c>Dictionary&lt;TKey, TValue&gt;</c>, their <c>IReadOnly*</c> interfaces, or
///         their <c>Frozen*</c> forms, unless the attribute names a codec. It also covers a parameter of one of those
///         types on a <c>[SolverCommand]</c> method or its <c>Apply{Name}</c>. Each reference is checked on its own.
///         The analyzer does not follow a value it hands out. A sort by the element itself, or by a dictionary's key,
///         ends the check, because LINQ sorts are stable and there are no ties to keep the restored order.
///     </para>
///     <para>
///         The check can't follow a set or dictionary that sits inside another collection, or a sorted one that a
///         restore has to build. So a declaration rule rejects a set or dictionary held as a list or array element,
///         a set element, or a dictionary value, and a nullable <c>SortedSet&lt;T&gt;</c> or
///         <c>SortedDictionary&lt;TKey, TValue&gt;</c>. A last rule warns when a <c>[NumosSerialize]</c> member gets
///         a <c>SortedSet&lt;string&gt;</c> or a <c>SortedDictionary&lt;string, TValue&gt;</c> without a comparer, and
///         when an allowed sort orders strings with the default comparer, because both follow the current culture.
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
        "Count", "LongCount", "Any", "All", "Contains", "Min", "Max",
    };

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

    private sealed class Symbols
    {
        private readonly INamedTypeSymbol _serialize;
        private readonly INamedTypeSymbol? _command;
        private readonly ImmutableArray<INamedTypeSymbol> _unorderedSets;
        private readonly ImmutableArray<INamedTypeSymbol> _unorderedDictionaries;
        private readonly ImmutableArray<INamedTypeSymbol> _lists;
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

            bool defaultSort = false;
            if (IsOrderFree(context.Operation, dictionary, ref defaultSort))
            {
                // Element of a set, key of a dictionary.
                if (defaultSort && ((INamedTypeSymbol)type).TypeArguments[0].SpecialType == SpecialType.System_String)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        StateDiagnostics.CultureStringOrder,
                        context.Operation.Syntax.GetLocation(),
                        symbol.Name,
                        "is sorted with the default string comparer"));
                }

                return;
            }

            string advice = symbol is IParameterSymbol
                ? "look entries up, sort by the element or key first (then by your own key), or take an " +
                  "IReadOnlyList<T>"
                : "look entries up, sort by the element or key first (then by your own key), or declare a " +
                  "SortedSet<T>, SortedDictionary<TKey, TValue>, or List<T>";

            context.ReportDiagnostic(Diagnostic.Create(
                StateDiagnostics.RestoredOrderObserved,
                context.Operation.Syntax.GetLocation(),
                symbol.Name,
                source,
                advice));
        }

        /// <summary>
        ///     Reports a <c>SortedSet&lt;string&gt;</c> or <c>SortedDictionary&lt;string, TValue&gt;</c> built without
        ///     a comparer that initializes or is assigned to a <c>[NumosSerialize]</c> member.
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
        ///     Reports a <c>[NumosSerialize]</c> member, or a <c>[SolverCommand]</c> parameter, whose type holds a set
        ///     or dictionary that the order check can't follow, and a nullable sorted member.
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
        ///     Finds the first set or dictionary, unordered or sorted, held as a list or array element, a set element,
        ///     or a dictionary value anywhere inside <paramref name="type" />.
        /// </summary>
        /// <remarks>
        ///     A nested state type ends the search. Its own members are checked where they are declared.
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
        ///     Gets the element of a list, array, or set, or the value of a dictionary, or nothing for any other type.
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
        ///     Whether this use of a reference cannot see the order of the collection it reads.
        /// </summary>
        /// <param name="reference">The reference, or a conditional access placeholder that stands for it.</param>
        /// <param name="dictionary">Whether the collection is a dictionary rather than a set.</param>
        /// <param name="defaultSort">
        ///     Set when the use is a sort with the default comparer, which for strings follows the current culture.
        /// </param>
        private bool IsOrderFree(IOperation reference, bool dictionary, ref bool defaultSort)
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
                    return IsOrderFreeArgument(argument, use == reference, dictionary, ref defaultSort);
                case IConditionalAccessOperation access when access.Operation == use:
                    return FindConditionalInstance(access) is { } instance &&
                           IsOrderFree(instance, dictionary, ref defaultSort);
                case ISimpleAssignmentOperation assignment when assignment.Target == use:
                case ICoalesceAssignmentOperation coalesce when coalesce.Target == use:
                case INameOfOperation:
                    return true;
                case IBinaryOperation binary:
                    // Reference equality, which includes a null check.
                    return binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
                           binary.OperatorMethod is null;
                case IIsPatternOperation pattern:
                    return IsNullPattern(pattern.Pattern);
                default:
                    return false;
            }
        }

        private bool IsOrderFreeArgument(
            IArgumentOperation argument, bool unconverted, bool dictionary, ref bool defaultSort)
        {
            if (argument.Parameter is not { } parameter)
                return false;

            // Passing the member as an out argument writes it.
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
                        // A set predicate on another set reads this one as a set.
                        string? space = method.ContainingNamespace?.ToDisplayString();
                        return parameter.Ordinal == 0 &&
                               SetPredicates.Contains(method.Name) &&
                               space?.StartsWith("System.Collections", StringComparison.Ordinal) == true;
                    }

                    if (parameter.Ordinal != 0)
                        return false;

                    INamedTypeSymbol owner = method.ContainingType;
                    if (Is(owner, _enumerable))
                        return OrderFreeLinq.Contains(method.Name) ||
                               IsTieFreeSort(invocation, dictionary, out defaultSort);

                    return (Is(owner, _collectionExtensions) && OrderFreeCollectionExtensions.Contains(method.Name)) ||
                           (Is(owner, _collectionsMarshal) &&
                            method.Name is "GetValueRefOrNullRef" or "GetValueRefOrAddDefault");
                }
                default:
                    return false;
            }
        }

        /// <summary>
        ///     Whether <paramref name="invocation" /> sorts with no ties: <c>Order</c> or <c>OrderDescending</c>, or
        ///     <c>OrderBy</c> or <c>OrderByDescending</c> with a key selector that returns the element of a set or the
        ///     <c>Key</c> of a dictionary entry. The comparer, if passed, must be <c>StringComparer.Ordinal</c> or
        ///     <c>Comparer&lt;T&gt;.Default</c>.
        /// </summary>
        /// <param name="invocation">The sort, with the collection as its first argument.</param>
        /// <param name="dictionary">Whether the collection is a dictionary rather than a set.</param>
        /// <param name="defaultComparer">Set when the sort uses the default comparer.</param>
        /// <remarks>
        ///     Both comparers are total on the distinct elements of a set or the distinct keys of a dictionary under
        ///     default equality. Another comparer or another key can rank two distinct entries equal. A stable sort
        ///     then keeps them in the order the collection enumerates them, which a restore changes.
        /// </remarks>
        private bool IsTieFreeSort(IInvocationOperation invocation, bool dictionary, out bool defaultComparer)
        {
            defaultComparer = false;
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

            if (comparer is null)
                defaultComparer = true;
            else if (IsTotalComparer(comparer) is { } isDefault)
                defaultComparer = isDefault;
            else
                return false;

            if (selectors == 0)
                return true;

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
        ///     Classifies a comparer argument that reads <c>StringComparer.Ordinal</c> or
        ///     <c>Comparer&lt;T&gt;.Default</c> directly.
        /// </summary>
        /// <returns>
        ///     <see langword="true" /> for <c>Comparer&lt;T&gt;.Default</c>, <see langword="false" /> for
        ///     <c>StringComparer.Ordinal</c>, and <see langword="null" /> for any other comparer.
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
        ///     Finds the placeholder in <c>access.WhenNotNull</c> that stands for the value of <c>access.Operation</c>.
        /// </summary>
        /// <remarks>
        ///     A placeholder belongs to the nearest conditional access that holds it in its <c>WhenNotNull</c>. One in
        ///     the <c>Operation</c> of a nested access, as in <c>a?.b?.c</c>, belongs to the outer one.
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
        ///     Whether <paramref name="symbol" /> has a <c>[NumosSerialize]</c> that names no codec. A codec decides
        ///     the order itself.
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
        ///     Whether <paramref name="parameter" /> belongs to a <c>[SolverCommand]</c> method, or to the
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
        ///     Gets the <c>[NumosSerialize]</c> member that <paramref name="creation" /> initializes or is assigned
        ///     to, or null.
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
