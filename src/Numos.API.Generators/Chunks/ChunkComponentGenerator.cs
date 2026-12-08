using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.Chunks;

/// <summary>
///     Changes each <c>[ChunkComponent]</c> struct into one chunk field for each struct field. It also adds a view
///     type to the struct, and writes extension members for that view in a separate accessor class.
/// </summary>
/// <remarks>
///     <para>
///         The output is one file for each component, and one module initializer for each assembly. The initializer
///         registers all fields when the assembly loads.
///     </para>
///     <para>
///         The checks of each struct run in the attribute transform. The checks of the keys and the accessor names
///         must compare all components in the compilation, so they run after <c>Collect</c>. That step runs again when
///         one of its inputs changes, for example a <c>[ChunkComponent]</c> struct. It does not run again after other
///         changes. It gives one model with no locations for each component, so the generator writes a file again
///         only when the output of that component changes.
///     </para>
///     <para>
///         Quantity aliases are error types in a project that owns a units catalog (see
///         <see cref="QuantityAliasCatalog" />). Thus the element-type checks for an error type wait until Numos
///         resolves the declaration against the catalog.
///     </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed partial class ChunkComponentGenerator : IIncrementalGenerator
{
    internal const string ComponentDeclarationsStepName = "ChunkComponentDeclarations";
    internal const string ComponentsStepName = "ChunkComponents";
    internal const string LanguageVersionStepName = "ChunkComponentLanguageVersion";
    internal const string ViewInfoStepName = "ChunkComponentViewInfo";
    internal const string ModuleInitializerStepName = "ChunkComponentModuleInitializer";

    private const string SolverChunkMetadataName = "Numos.API.AtmosSolverChunk";
    private const string SolverGasMixturePageMetadataName = "Numos.API.AtmosSolverGasMixturePage";
    private const string SolverChunksMetadataName = "Numos.API.AtmosSolverChunks";

    // A generated accessor cannot use one of these member names. An instance member always has priority over an
    // extension member, so an accessor with one of these names compiles, but code cannot call it. GetReservedNames
    // adds the public members of each view type from the compilation. This list adds the object members that
    // each view type inherits.
    private static readonly string[] ObjectMemberNames = ["ToString", "Equals", "GetHashCode", "GetType"];

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<EquatableArray<QuantityAlias>> aliases = QuantityAliasCatalog.Provider(context);

        IncrementalValuesProvider<ChunkComponentDeclaration> components = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                ComponentAttributeMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (attributeContext, cancellationToken) => CreateComponentModel(attributeContext, cancellationToken))
            .Where(static model => model is not null)
            .Select(static (model, _) => model!)
            .WithTrackingName(ComponentDeclarationsStepName)
            .Combine(aliases)
            .Select(static (pair, _) => pair.Left.Resolve(pair.Right));

        IncrementalValueProvider<LanguageVersion> languageVersion = context.ParseOptionsProvider
            .Select(static (options, _) => ((CSharpParseOptions)options).LanguageVersion)
            .WithTrackingName(LanguageVersionStepName);

        // This step runs on each compilation change. Only the small equatable result goes to the next steps, so they
        // run again only when the members of a view type change.
        IncrementalValueProvider<ReservedNames> viewInfo = context.CompilationProvider
            .Select(static (compilation, _) => GetReservedNames(compilation))
            .WithTrackingName(ViewInfoStepName);

        IncrementalValueProvider<GeneratorOutput<ChunkComponentModel>> analysis = components
            .Collect()
            .Combine(languageVersion)
            .Combine(viewInfo)
            .Select(static (input, _) => Analyze(input.Left.Left, input.Left.Right, input.Right));

        GeneratorOutput.Register(
            context,
            analysis,
            ComponentsStepName,
            static component =>
                (component.Type.HintName + ".ChunkComponent.g.cs", ChunkComponentEmitter.Emit(component)));

        // Each entry is a holder class. The static initializer of that class registers the fields.
        IncrementalValueProvider<EquatableArray<string>> holders = analysis
            .Select(static (result, _) => result.Types
                .Select(static component => component.TypeDisplay + "." + ChunkComponentEmitter.HolderName)
                .OrderBy(static holder => holder, StringComparer.Ordinal)
                .ToEquatableArray())
            .WithTrackingName(ModuleInitializerStepName);

        GeneratorOutput.RegisterModuleInitializer(
            context,
            holders,
            ChunkComponentEmitter.ModuleInitializerHintName,
            ChunkComponentEmitter.EmitModuleInitializer);
    }

    private static ReservedNames GetReservedNames(Compilation compilation)
    {
        return new ReservedNames(
            PublicMembers(compilation, SolverChunkMetadataName),
            PublicMembers(compilation, SolverGasMixturePageMetadataName),
            PublicMembers(compilation, SolverChunksMetadataName));
    }

    private static EquatableArray<string> PublicMembers(Compilation compilation, string metadataName)
    {
        var names = new SortedSet<string>(ObjectMemberNames, StringComparer.Ordinal);
        INamedTypeSymbol? type = compilation.GetTypeByMetadataName(metadataName);
        if (type is not null)
        {
            foreach (ISymbol member in type.GetMembers())
            {
                if (member.DeclaredAccessibility == Accessibility.Public && member.CanBeReferencedByName)
                    names.Add(member.Name);
            }
        }

        return names.ToEquatableArray();
    }

    // This method does the same check as ChunkFieldDescriptor.IsPortableElementType in Numos.CoreSim. That method
    // sets which element types a .numos file can contain.
    private static bool IsPortableElementType(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum, EnumUnderlyingType: { } underlying })
            type = underlying;

        if (QuantityAliasCatalog.PrimitiveNames.ContainsKey(type.SpecialType))
            return true;

        // Half has no SpecialType.
        return type is
        {
            Name: "Half",
            TypeKind: TypeKind.Struct,
            ContainingType: null,
            ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true },
        };
    }

    private static GeneratorOutput<ChunkComponentModel> Analyze(
        ImmutableArray<ChunkComponentDeclaration> componentDeclarations,
        LanguageVersion languageVersion, ReservedNames reservedNames)
    {
        if (componentDeclarations.IsDefaultOrEmpty)
            return GeneratorOutput<ChunkComponentModel>.Empty;

        ChunkComponentDeclaration[] components = componentDeclarations
            .OrderBySource(static declaration => declaration.Location)
            .ThenBy(static declaration => declaration.Component.Type.MetadataName, StringComparer.Ordinal)
            .ToArray();

        var diagnostics = new List<DiagnosticInfo>();
        var invalid = new HashSet<ChunkComponentDeclaration>(ReferenceEqualityComparer.Instance);
        foreach (ChunkComponentDeclaration component in components)
        {
            diagnostics.AddRange(component.Diagnostics);
            if (component.HasErrors)
                invalid.Add(component);
        }

        CheckKeys(diagnostics, KeyEntries(components, invalid), invalid);

        var accessors = new HashSet<ChunkComponentDeclaration>(ReferenceEqualityComparer.Instance);
        if (languageVersion >= LanguageVersion.CSharp14)
        {
            CheckAccessorNames(diagnostics, components, invalid, reservedNames, accessors);
        }
        else if (components.FirstOrDefault(component => !invalid.Contains(component)) is { } firstComponent)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    ChunkComponentDiagnostics.RequiresCSharp14,
                    firstComponent.Location,
                    languageVersion.ToDisplayString()));
        }

        ChunkComponentModel[] valid = components
            .Where(component => !invalid.Contains(component))
            .Select(component => component.Component with { HasAccessors = accessors.Contains(component) })
            .OrderBy(static component => component.Type.MetadataName, StringComparer.Ordinal)
            .ToArray();

        return new GeneratorOutput<ChunkComponentModel>(diagnostics.ToEquatableArray(), valid.ToEquatableArray());
    }

    private static void CheckAccessorNames(
        List<DiagnosticInfo> diagnostics, ChunkComponentDeclaration[] components,
        HashSet<ChunkComponentDeclaration> invalid, ReservedNames reservedNames,
        HashSet<ChunkComponentDeclaration> accessors)
    {
        // Extension members on one receiver type in one namespace are ambiguous when their names are the same.
        var ownerByName = new Dictionary<(string Namespace, string Receiver, string Member), string>();

        var receivers = new (string MetadataName, HashSet<string> Reserved)[]
        {
            (SolverChunkMetadataName, new HashSet<string>(reservedNames.Chunk, StringComparer.Ordinal)),
            (SolverGasMixturePageMetadataName, new HashSet<string>(reservedNames.Page, StringComparer.Ordinal)),
        };

        var chunksReserved = new HashSet<string>(reservedNames.Chunks, StringComparer.Ordinal);
        var entryReserved = new HashSet<string>(ObjectMemberNames, StringComparer.Ordinal) { "Chunk", "Deconstruct" };

        foreach (ChunkComponentDeclaration declaration in components)
        {
            if (invalid.Contains(declaration))
                continue;

            ChunkComponentModel model = declaration.Component;
            string @namespace = model.Type.Namespace;
            string name = model.AccessorName;
            var names = new List<(string Receiver, string Member)>();
            string? collision = null;
            string? collidingName = null;

            if (entryReserved.Contains(name))
            {
                collidingName = name;
                collision = $"the member '{name}' of the item that With{name}() yields";
            }

            foreach ((string receiver, HashSet<string> receiverReserved) in receivers)
            {
                foreach (string member in new[] { "Get" + name, "TryGet" + name, "Has" + name })
                {
                    if (collision is null && receiverReserved.Contains(member))
                    {
                        collidingName = member;
                        collision = $"the {receiver} member '{member}'";
                    }

                    names.Add((receiver, member));
                }
            }

            if (collision is null && chunksReserved.Contains("With" + name))
            {
                collidingName = "With" + name;
                collision = $"the {SolverChunksMetadataName} member 'With{name}'";
            }

            names.Add((SolverChunksMetadataName, "With" + name));

            if (collision is null)
            {
                foreach ((string receiver, string member) in names)
                {
                    if (ownerByName.TryGetValue((@namespace, receiver, member), out string? owner))
                    {
                        collidingName = member;
                        collision = $"the accessor generated for '{owner}' in the same namespace";
                        break;
                    }
                }
            }

            if (collision is not null)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        ChunkComponentDiagnostics.AccessorNameCollision,
                        declaration.Location,
                        collidingName!,
                        model.DisplayName,
                        collision));

                continue;
            }

            foreach ((string receiver, string member) in names)
                ownerByName.Add((@namespace, receiver, member), model.DisplayName);

            accessors.Add(declaration);
        }
    }

    /// <summary>
    ///     Gets each key that a component registers, in source order, for <see cref="CheckKeys" />.
    /// </summary>
    /// <remarks>
    ///     This method uses a component only when its own checks found no errors, because its keys are correct only
    ///     after those checks.
    /// </remarks>
    private static IEnumerable<KeyEntry> KeyEntries(
        ChunkComponentDeclaration[] components, HashSet<ChunkComponentDeclaration> invalid)
    {
        IEnumerable<KeyEntry> fields = components
            .Where(component => !invalid.Contains(component))
            .SelectMany(static component => component.Fields.Select(field => new KeyEntry(
                field.Field.Key,
                field.ElementTypeIdentity,
                field.Field.Scratch,
                field.Field.Length,
                component.Component.ClearOnSleep,
                component.Component.ClearOnVacuum,
                component.Component.ClearOnWake,
                component.Component.DisplayName + "." + field.Field.Name,
                field.Location,
                component)));

        IEnumerable<KeyEntry> presence = components
            .Where(component => !invalid.Contains(component) && component.Component.PresenceKey is not null)
            .Select(static component => new KeyEntry(
                component.Component.PresenceKey!,
                "byte",
                false,
                1,
                component.Component.ClearOnSleep,
                component.Component.ClearOnVacuum,
                component.Component.ClearOnWake,
                component.Component.DisplayName,
                component.Location,
                component,
                Presence: true));

        // The sort is stable, so entries at one location keep this order.
        return fields.Concat(presence).OrderBySource(static entry => entry.Location);
    }

    private static void CheckKeys(
        List<DiagnosticInfo> diagnostics, IEnumerable<KeyEntry> entries,
        HashSet<ChunkComponentDeclaration> invalid)
    {
        foreach (IGrouping<string, KeyEntry> group in entries.GroupBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            KeyEntry[] declarations = group.ToArray();
            if (declarations.Length < 2)
                continue;

            // When a different declaration uses the key of a presence marker, the marker is an error. This is also
            // correct when the other declaration has the same storage as the marker. With the same storage, each chunk
            // where the other declaration has storage also has the component.
            if (declarations.Any(static declaration => declaration.Presence))
            {
                foreach (KeyEntry marker in declarations.Where(static declaration => declaration.Presence))
                {
                    diagnostics.Add(
                        DiagnosticInfo.Create(
                            ChunkComponentDiagnostics.PresenceKeyTaken,
                            marker.Location,
                            marker.DisplayName,
                            group.Key,
                            Others(declarations, marker)));

                    invalid.Add(marker.Owner);
                }

                declarations = declarations.Where(static declaration => !declaration.Presence).ToArray();
                if (declarations.Length < 2)
                    continue;
            }

            KeyEntry first = declarations[0];
            bool identical = declarations.All(declaration =>
                declaration.ElementTypeIdentity == first.ElementTypeIdentity &&
                declaration.Scratch == first.Scratch &&
                declaration.Length == first.Length &&
                declaration.ClearOnSleep == first.ClearOnSleep &&
                declaration.ClearOnVacuum == first.ClearOnVacuum &&
                declaration.ClearOnWake == first.ClearOnWake);

            if (identical)
            {
                for (int i = 1; i < declarations.Length; i++)
                {
                    diagnostics.Add(
                        DiagnosticInfo.Create(
                            ChunkComponentDiagnostics.DuplicateKey,
                            declarations[i].Location,
                            group.Key,
                            declarations[i].DisplayName,
                            first.DisplayName));
                }

                continue;
            }

            foreach (KeyEntry declaration in declarations)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        ChunkComponentDiagnostics.ConflictingKey,
                        declaration.Location,
                        group.Key,
                        declaration.DisplayName,
                        Others(declarations, declaration)));

                invalid.Add(declaration.Owner);
            }
        }
    }

    private static string Others(KeyEntry[] declarations, KeyEntry declaration)
    {
        return string.Join(
            ", ",
            declarations
                .Where(other => !ReferenceEquals(other, declaration))
                .Select(static other => "'" + other.DisplayName + "'"));
    }

    /// <summary>
    ///     The public member names of the three view types that generated extension members must not use.
    /// </summary>
    private sealed record ReservedNames(
        EquatableArray<string> Chunk,
        EquatableArray<string> Page,
        EquatableArray<string> Chunks);

    /// <summary>
    ///     One key that a component field or a component's presence marker registers.
    ///     <c>Owner</c> is the component that the key checks remove when they find an error for the key.
    ///     <c>Presence</c> is <see langword="true" /> for the presence marker of a component with only scratch fields.
    ///     No other entry can use the key of that marker.
    /// </summary>
    private sealed record KeyEntry(
        string Key,
        string ElementTypeIdentity,
        bool Scratch,
        int? Length,
        bool ClearOnSleep,
        bool ClearOnVacuum,
        bool ClearOnWake,
        string DisplayName,
        LocationInfo? Location,
        ChunkComponentDeclaration Owner,
        bool Presence = false);
}
