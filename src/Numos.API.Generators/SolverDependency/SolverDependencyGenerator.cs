using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.SolverDependency;

/// <summary>
///     Implements <c>[SolverDependency]</c> partial properties and the <c>IAtmosSolverDependencies</c> injection that
///     assigns them.
/// </summary>
/// <remarks>
///     <para>
///         Output is one file per declaring class: a backing field and getter per property, plus an
///         <c>InjectSolverDependencies</c> hook. A class whose base classes have no hook implements the interface and
///         introduces the hook (<c>protected virtual</c>, or <c>private</c> when sealed). A class deriving from one that does
///         overrides it and calls the base first. The base can be in source, where its own generated hook isn't visible yet and
///         is inferred from its <c>[SolverDependency]</c> properties. It can also be in metadata.
///     </para>
///     <para>
///         Each check runs in the attribute transform, which sees one property at a time. The grouping step after
///         <c>Collect</c> keeps the diagnostics apart from one location-free model for each type. Thus the generator
///         writes a file again only when the output of that type changes.
///     </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class SolverDependencyGenerator : IIncrementalGenerator
{
    internal const string PropertiesStepName = "SolverDependencyProperties";
    internal const string TypesStepName = "SolverDependencyTypes";

    private const string AttributeMetadataName = "Numos.API.SolverDependencyAttribute";
    private const string DependenciesInterfaceMetadataName = "Numos.API.IAtmosSolverDependencies";
    private const string WorldSolverMetadataName = "Numos.API.IAtmosWorldSolver";
    private const string ResolverMetadataName = "Numos.API.AtmosSolverDependencyResolver";
    private const string HookName = "InjectSolverDependencies";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<SolverDependencyDeclaration> properties = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeMetadataName,
                static (node, _) => node is PropertyDeclarationSyntax,
                static (attributeContext, cancellationToken) => CreateModel(attributeContext, cancellationToken))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .WithTrackingName(PropertiesStepName);

        IncrementalValueProvider<GeneratorOutput<SolverDependencyTypeModel>> output = properties
            .Collect()
            .Select(static (declarations, _) => Analyze(declarations));

        GeneratorOutput.Register(
            context,
            output,
            TypesStepName,
            static type =>
                (type.Type.HintName + ".SolverDependencies.g.cs", SolverDependencyEmitter.Emit(type)));
    }

    private static SolverDependencyDeclaration? CreateModel(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not IPropertySymbol property || context.Attributes.IsDefaultOrEmpty)
            return null;

        var syntax = (PropertyDeclarationSyntax)context.TargetNode;
        AttributeData attribute = context.Attributes[0];
        INamedTypeSymbol type = property.ContainingType;
        var diagnostics = new List<DiagnosticInfo>();
        var typeDiagnostics = new List<DiagnosticInfo>();

        LocationInfo? location = LocationInfo.From(syntax.Identifier.GetLocation());
        LocationInfo? attributeLocation =
            LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken)) ?? location;

        LocationInfo? typeLocation = syntax.Parent is BaseTypeDeclarationSyntax declaration
            ? LocationInfo.From(declaration.Identifier.GetLocation())
            : location;

        string typeDisplayName = type.ToDisplayString();
        string displayName = typeDisplayName + "." + property.Name;

        foreach ((INamedTypeSymbol containing, bool isPartial) in PartialSyntax.GetContainingChain(type, syntax))
        {
            if (containing.IsFileLocal)
            {
                typeDiagnostics.Add(
                    DiagnosticInfo.Create(
                        SolverDependencyDiagnostics.FileLocal,
                        typeLocation,
                        displayName,
                        containing.ToDisplayString()));
            }

            if (!isPartial)
            {
                typeDiagnostics.Add(
                    DiagnosticInfo.Create(
                        SolverDependencyDiagnostics.TypeNotPartial,
                        typeLocation,
                        containing.ToDisplayString(),
                        displayName));
            }
        }

        bool isClass = type.TypeKind == TypeKind.Class;
        if (!isClass)
        {
            typeDiagnostics.Add(
                DiagnosticInfo.Create(
                    SolverDependencyDiagnostics.NotClass,
                    typeLocation,
                    displayName,
                    typeDisplayName));
        }

        if (!property.IsPartialDefinition ||
            property.PartialImplementationPart is not null ||
            property.SetMethod is not null ||
            property.IsIndexer ||
            property.ReturnsByRef ||
            property.ReturnsByRefReadonly)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    SolverDependencyDiagnostics.NotPartialDefinition,
                    location,
                    displayName));
        }

        if (property.IsStatic)
            diagnostics.Add(DiagnosticInfo.Create(SolverDependencyDiagnostics.Static, location, displayName));

        if (!property.Type.IsReferenceType)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    SolverDependencyDiagnostics.NotReferenceType,
                    location,
                    displayName,
                    property.Type.ToDisplayString()));
        }

        bool optional = false;
        foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
        {
            if (argument.Key == "Optional" && argument.Value.Value is bool value)
                optional = value;
        }

        // Oblivious (nullable disabled) types say nothing either way, so only an explicit annotation can disagree.
        NullableAnnotation annotation = property.NullableAnnotation;
        if (optional && annotation == NullableAnnotation.NotAnnotated)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    SolverDependencyDiagnostics.OptionalMismatch,
                    attributeLocation,
                    displayName,
                    "is Optional but its type is not nullable; declare the type with '?'"));
        }
        else if (!optional && annotation == NullableAnnotation.Annotated)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    SolverDependencyDiagnostics.OptionalMismatch,
                    location,
                    displayName,
                    "has a nullable type but is required; set Optional = true or remove the '?'"));
        }

        DependencyHookModel hook = AnalyzeType(
            type,
            context.SemanticModel.Compilation,
            attribute.AttributeClass,
            typeDisplayName,
            typeLocation,
            typeDiagnostics);

        var model = new SolverDependencyPropertyModel(
            property.Name,
            PartialSyntax.ModifiersWithoutPartial(syntax.Modifiers),
            property.Type.ToDisplayString(PartialSyntax.FullyQualifiedWithNullability),
            annotation == NullableAnnotation.Annotated,
            property.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(PartialSyntax.FullyQualifiedWithNullability),
            optional);

        return new SolverDependencyDeclaration(
            PartialTypeModel.From(type),
            model,
            location,
            diagnostics.ToEquatableArray(),
            typeDiagnostics.ToEquatableArray(),
            hook);
    }

    private static DependencyHookModel AnalyzeType(
        INamedTypeSymbol type, Compilation compilation,
        INamedTypeSymbol? attributeType, string typeDisplayName,
        LocationInfo? typeLocation, List<DiagnosticInfo> typeDiagnostics)
    {
        if (type.TypeKind != TypeKind.Class)
            return new DependencyHookModel(false, "private", false);

        INamedTypeSymbol? dependenciesInterface = compilation.GetTypeByMetadataName(DependenciesInterfaceMetadataName);
        INamedTypeSymbol? worldSolver = compilation.GetTypeByMetadataName(WorldSolverMetadataName);
        INamedTypeSymbol? resolver = compilation.GetTypeByMetadataName(ResolverMetadataName);

        if (!type.IsAbstract &&
            worldSolver is not null &&
            !type.AllInterfaces.Contains(worldSolver, SymbolEqualityComparer.Default))
        {
            typeDiagnostics.Add(
                DiagnosticInfo.Create(SolverDependencyDiagnostics.NotWorldSolver, typeLocation, typeDisplayName));
        }

        if (dependenciesInterface is not null && DeclaresOwnInjection(type, dependenciesInterface))
        {
            typeDiagnostics.Add(
                DiagnosticInfo.Create(SolverDependencyDiagnostics.AlreadyImplemented, typeLocation, typeDisplayName));
        }

        return FindHook(
            type,
            dependenciesInterface,
            resolver,
            attributeType,
            typeDisplayName,
            typeLocation,
            typeDiagnostics);
    }

    /// <summary>
    ///     Works out whether the type introduces the injection hook or overrides one from a base class.
    /// </summary>
    /// <remarks>
    ///     Walks the base chain and stops at the first class that has a say. That is one with an overridable hook (written by
    ///     hand, or generated into a referenced assembly), one in this compilation whose own
    ///     <c>[SolverDependency]</c> properties will get a generated hook, or one that implements the interface with
    ///     no hook to extend.
    /// </remarks>
    private static DependencyHookModel FindHook(
        INamedTypeSymbol type, INamedTypeSymbol? dependenciesInterface,
        INamedTypeSymbol? resolver, INamedTypeSymbol? attributeType, string typeDisplayName,
        LocationInfo? typeLocation, List<DiagnosticInfo> typeDiagnostics)
    {
        DependencyHookModel NotOverridable(INamedTypeSymbol current)
        {
            typeDiagnostics.Add(
                DiagnosticInfo.Create(
                    SolverDependencyDiagnostics.BaseNotOverridable,
                    typeLocation,
                    current.ToDisplayString(),
                    typeDisplayName));

            return new DependencyHookModel(true, "protected", false);
        }

        for (INamedTypeSymbol? current = type.BaseType;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            IMethodSymbol? method = FindOverridableHook(current, type, resolver);
            if (method is not null)
                return new DependencyHookModel(true, method.OverrideAccessibility(type), !method.IsAbstract);

            // A hook that exists but can't be overridden (sealed, private, non-virtual) on a class that injects
            // means the chain is closed here, even if a class further up still has a virtual one.
            bool implementsInterface = dependenciesInterface is not null &&
                                       current.AllInterfaces.Contains(
                                           dependenciesInterface,
                                           SymbolEqualityComparer.Default);

            if (implementsInterface && !current.GetMembers(HookName).IsEmpty)
                return NotOverridable(current);

            if (attributeType is not null && HasSourceDependencies(current, attributeType))
                return new DependencyHookModel(true, "protected", true);

            if (dependenciesInterface is not null &&
                current.Interfaces.Contains(dependenciesInterface, SymbolEqualityComparer.Default))
            {
                return NotOverridable(current);
            }
        }

        return new DependencyHookModel(false, type.IsSealed ? "private" : "protected", false);
    }

    private static IMethodSymbol? FindOverridableHook(
        INamedTypeSymbol baseType, INamedTypeSymbol derived,
        INamedTypeSymbol? resolver)
    {
        foreach (ISymbol member in baseType.GetMembers(HookName))
        {
            if (member is not IMethodSymbol { IsStatic: false, ReturnsVoid: true, Parameters.Length: 1 } method ||
                method.IsSealed ||
                !(method.IsVirtual || method.IsOverride || method.IsAbstract) ||
                method.TypeParameters.Length > 0)
            {
                continue;
            }

            if (resolver is not null &&
                !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, resolver))
            {
                continue;
            }

            if (method.IsVisibleFromDerived(derived))
                return method;
        }

        return null;
    }

    private static bool HasSourceDependencies(INamedTypeSymbol type, INamedTypeSymbol attributeType)
    {
        if (type.DeclaringSyntaxReferences.IsDefaultOrEmpty)
            return false;

        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IPropertySymbol { IsStatic: false } property && property.HasAttribute(attributeType))
                return true;
        }

        return false;
    }

    private static bool DeclaresOwnInjection(INamedTypeSymbol type, INamedTypeSymbol dependenciesInterface)
    {
        if (!type.GetMembers(HookName).IsEmpty)
            return true;

        if (!type.AllInterfaces.Contains(dependenciesInterface, SymbolEqualityComparer.Default))
            return false;

        foreach (ISymbol member in dependenciesInterface.GetMembers())
        {
            ISymbol? implementation = type.FindImplementationForInterfaceMember(member);
            if (implementation is not null &&
                SymbolEqualityComparer.Default.Equals(implementation.ContainingType, type))
            {
                return true;
            }
        }

        return false;
    }

    private static GeneratorOutput<SolverDependencyTypeModel> Analyze(
        ImmutableArray<SolverDependencyDeclaration> declarations)
    {
        if (declarations.IsDefaultOrEmpty)
            return GeneratorOutput<SolverDependencyTypeModel>.Empty;

        var diagnostics = new List<DiagnosticInfo>();
        var types = new List<SolverDependencyTypeModel>();
        foreach (IGrouping<string, SolverDependencyDeclaration> type in declarations
                     .GroupBy(static declaration => declaration.Type.MetadataName, StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            SolverDependencyDeclaration[] members = type
                .OrderBySource(static declaration => declaration.Location)
                .ThenBy(static declaration => declaration.Property.PropertyName, StringComparer.Ordinal)
                .ToArray();

            var reportedTypeDiagnostics = new HashSet<(DiagnosticDescriptor, EquatableArray<string>)>();
            bool typeHasErrors = false;
            var valid = new List<SolverDependencyPropertyModel>();
            foreach (SolverDependencyDeclaration declaration in members)
            {
                foreach (DiagnosticInfo diagnostic in declaration.TypeDiagnostics)
                {
                    if (!reportedTypeDiagnostics.Add((diagnostic.Descriptor, diagnostic.Arguments)))
                        continue;

                    diagnostics.Add(diagnostic);
                    typeHasErrors |= diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error;
                }

                bool propertyHasErrors = false;
                foreach (DiagnosticInfo diagnostic in declaration.Diagnostics)
                {
                    diagnostics.Add(diagnostic);
                    propertyHasErrors |= diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error;
                }

                if (!propertyHasErrors)
                    valid.Add(declaration.Property);
            }

            if (typeHasErrors || valid.Count == 0)
                continue;

            types.Add(new SolverDependencyTypeModel(members[0].Type, members[0].Hook, valid.ToEquatableArray()));
        }

        return new GeneratorOutput<SolverDependencyTypeModel>(diagnostics.ToEquatableArray(), types.ToEquatableArray());
    }
}