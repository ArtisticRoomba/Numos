using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     Implements <c>INumosState&lt;T&gt;</c> for every type with <c>[NumosSerialize]</c> members, plus
///     <c>IAtmosSolverConfiguration</c>'s equality, hash, and snapshot when the type is a solver configuration. A class
///     solver gets <c>INumosStateTarget</c> instead, which reads state back into the registered instance. A class solver
///     with <c>[NumosScratch]</c> members also gets <c>INumosScratchTarget</c>, in a file of its own.
/// </summary>
/// <remarks>
///     <para>
///         A type takes part as soon as one of its fields or properties is marked, and there is no type-level
///         attribute. Membership is opt-in, with a warning for each mutable member that is neither marked nor
///         <c>[NumosIgnore]</c>. A class solver draws the same warning when it marks nothing, because a restore
///         keeps its fields either way.
///     </para>
///     <para>
///         Quantity aliases are error types in a project that owns a units catalog (see
///         <see cref="QuantityAliasCatalog" />). Shapes therefore keep them unbound until Numos combines them with the
///         catalog.
///     </para>
///     <para>
///         Every solver configuration with a constant key also lands in one module initializer per assembly, which
///         registers it for loading.
///     </para>
///     <para>
///         A <c>[SimulationComponent]</c> class takes part even without marked members. It is restored in place like a
///         class solver and also gets <c>ISimulationComponentDefinition&lt;T&gt;</c>. A second module initializer adds
///         every component class to <c>SimulationComponentCatalog</c>.
///     </para>
///     <para>
///         The generator also reads a <c>[GasComponent]</c> record struct without marked members, so it can report
///         that it has none. It gets <c>IGasComponent&lt;T&gt;</c>, with the attribute's key as its state key. A third
///         module initializer registers each gas component with <c>GasComponentTypes</c>.
///     </para>
///     <para>
///         A class solver or component may derive from a class that holds part of its state. The chain shares one wire
///         object through virtual hooks (see <see cref="AnalyzeChain" /> and <c>StateEmitter.EmitHooked</c>). A class
///         solver that marks nothing still takes part when a plain base class it emits marks something.
///     </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed partial class StateGenerator : IIncrementalGenerator
{
    internal const string TypesStepName = "NumosStateTypes";
    internal const string UnmarkedSolversStepName = "NumosStateUnmarkedSolvers";
    internal const string ModuleInitializerHintName = "NumosSolverConfigurationModuleInitializer.g.cs";
    internal const string ComponentModuleInitializerHintName = "NumosSimulationComponentModuleInitializer.g.cs";
    internal const string GasComponentModuleInitializerHintName = "NumosGasComponentModuleInitializer.g.cs";

    private const string SolverConfigurationMetadataName = "Numos.CoreSim.IAtmosSolverConfiguration";
    private const string SetsRequiredMembersMetadataName = "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute";
    private const string WorldSolverMetadataName = "Numos.API.IAtmosWorldSolver";
    private const string ChunkComponentMetadataName = "Numos.API.ChunkComponentAttribute";
    private const string SimulationComponentMetadataName = "Numos.API.SimulationComponentAttribute";
    private const string GasComponentMetadataName = "Numos.CoreSim.State.GasComponentAttribute";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Snapshots and their live types belong to SnapshotGenerator, which reads the same attributes differently.
        IncrementalValueProvider<EquatableArray<string>> snapshotParticipants = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                SnapshotGenerator.SnapshotOfMetadataName,
                static (node, _) => node is TypeDeclarationSyntax,
                static (syntaxContext, _) => SnapshotGenerator.ParticipantNames(syntaxContext))
            .SelectMany(static (names, _) => names)
            .Collect()
            .Select(static (names, _) => names.SortedDistinct());

        // A class with a base list may be a class solver that marks nothing but inherits state from a base class.
        IncrementalValuesProvider<StateTypeDeclaration> declarations = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is TypeDeclarationSyntax declaration &&
                                    (Participates(declaration) || declaration is ClassDeclarationSyntax { BaseList: not null }),
                static (syntaxContext, cancellationToken) => CreateDeclaration(syntaxContext, cancellationToken))
            .Where(static declaration => declaration is not null)
            .Combine(snapshotParticipants)
            .Where(static pair => !pair.Right.Contains(pair.Left!.Prototype.TypeName))
            .Select(static (pair, _) => pair.Left!);

        // A plain base class of a class restored in place gets its code from that class, so its own output would clash.
        IncrementalValueProvider<EquatableArray<string>> plainBases = declarations
            .Select(static (declaration, _) => declaration.Chain?.PlainBaseNames ?? EquatableArray<string>.Empty)
            .Collect()
            .Select(static (names, _) => names.SelectMany(static batch => batch).SortedDistinct());

        IncrementalValuesProvider<StateTypeResult> types = declarations
            .Combine(plainBases)
            .Where(static pair => !pair.Right.Contains(pair.Left.Prototype.TypeName))
            .Select(static (pair, _) => pair.Left)
            .Combine(QuantityAliasCatalog.Provider(context))
            .Select(static (pair, _) => Resolve(pair.Left, pair.Right))
            .WithTrackingName(TypesStepName);

        DiagnosticReporter.Register(context, types.Select(static (result, _) => result.Diagnostics));

        context.RegisterSourceOutput(
            types.Select(static (result, _) => result.Model).Where(static model => model is not null),
            static (production, model) =>
                production.AddSource(model!.Type.HintName + ".NumosState.g.cs", StateEmitter.Emit(model)));

        context.RegisterSourceOutput(
            types.Select(static (result, _) => result.Scratch).Where(static scratch => scratch is not null),
            static (production, scratch) =>
                production.AddSource(scratch!.Type.HintName + ".NumosScratch.g.cs", StateEmitter.EmitScratch(scratch)));

        // Two derived classes analyze a shared base class the same way, so its code and diagnostics go out once.
        IncrementalValuesProvider<StateLevelOutput> levels = types
            .Select(static (result, _) => result.Levels)
            .Collect()
            .SelectMany(static (batches, _) => batches
                .SelectMany(static batch => batch)
                .GroupBy(static level => (level.Model?.Type ?? level.Scratch!.Type).MetadataName, StringComparer.Ordinal)
                .OrderBy(static group => group.Key, StringComparer.Ordinal)
                .Select(static group => group.First()));

        context.RegisterSourceOutput(
            levels,
            static (production, level) =>
            {
                if (level.Model is { } model)
                    production.AddSource(model.Type.HintName + ".NumosState.g.cs", StateEmitter.Emit(model));

                if (level.Scratch is { } scratch)
                    production.AddSource(scratch.Type.HintName + ".NumosScratch.g.cs", StateEmitter.EmitScratch(scratch));
            });

        DiagnosticReporter.Register(
            context,
            types
                .Select(static (result, _) => result.LevelDiagnostics)
                .Collect()
                .Select(static (batches, _) => batches.SelectMany(static batch => batch).Distinct().ToEquatableArray()));

        IncrementalValueProvider<EquatableArray<SolverConfigurationRegistration>> registrations = types
            .Where(static result => result.Registration is not null)
            .Select(static (result, _) => result.Registration!.Value)
            .Collect()
            .Select(static (entries, _) => entries
                .Distinct()
                .OrderBy(static entry => entry.Type, StringComparer.Ordinal)
                .ToEquatableArray());

        GeneratorOutput.RegisterModuleInitializer(
            context,
            registrations,
            ModuleInitializerHintName,
            StateEmitter.EmitModuleInitializer);

        IncrementalValueProvider<EquatableArray<string>> componentRegistrations = types
            .Select(static (result, _) => result.Model is { ComponentKey: not null } model ? model.TypeName : null)
            .Where(static registration => registration is not null)
            .Collect()
            .Select(static (names, _) => names.Select(static name => name!).SortedDistinct());

        GeneratorOutput.RegisterModuleInitializer(
            context,
            componentRegistrations,
            ComponentModuleInitializerHintName,
            StateEmitter.EmitComponentModuleInitializer);

        IncrementalValueProvider<EquatableArray<string>> gasComponentRegistrations = types
            .Select(static (result, _) => result.Model is { IsGasComponent: true } model ? model.TypeName : null)
            .Where(static registration => registration is not null)
            .Collect()
            .Select(static (names, _) => names.Select(static name => name!).SortedDistinct());

        GeneratorOutput.RegisterModuleInitializer(
            context,
            gasComponentRegistrations,
            GasComponentModuleInitializerHintName,
            StateEmitter.EmitGasComponentModuleInitializer);

        DiagnosticReporter.Register(
            context,
            declarations
                .Select(static (declaration, _) => declaration.GasComponentKey)
                .Where(static key => key is not null)
                .Collect()
                .Select(static (keys, _) => ReportDuplicateGasComponentKeys(keys!)));

        // A class solver with no marked member that derives from object never reaches the path above, but its fields
        // still survive a restore. A scratch member counts as marked. The path above reports a derived one, because
        // its base classes may hold state.
        IncrementalValuesProvider<EquatableArray<DiagnosticInfo>> unmarkedSolvers = context.SyntaxProvider
            .CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null } declaration &&
                                    !HasMarkedMemberSyntax(declaration),
                static (syntaxContext, cancellationToken) => ReportUnmarkedSolver(syntaxContext, cancellationToken))
            .Where(static diagnostics => diagnostics.Count > 0)
            .WithTrackingName(UnmarkedSolversStepName);

        DiagnosticReporter.Register(context, unmarkedSolvers);
    }

    /// <summary>
    ///     A cheap syntactic filter: does this declaration itself mark a field, property, indexer, or positional
    ///     parameter with <c>[NumosSerialize]</c> or <c>[NumosScratch]</c>? Indexers can't hold state, but the
    ///     transform reports a marked one.
    /// </summary>
    /// <remarks>
    ///     Matches on the attribute's simple name, so an alias of the attribute isn't seen. The transform confirms the
    ///     match against the real attribute type.
    /// </remarks>
    private static bool HasMarkedMemberSyntax(TypeDeclarationSyntax declaration)
    {
        if (declaration.ParameterList is { } parameters)
        {
            foreach (var parameter in parameters.Parameters)
            {
                if (HasMarkName(parameter.AttributeLists))
                    return true;
            }
        }

        foreach (var member in declaration.Members)
        {
            if (member is FieldDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax &&
                HasMarkName(member.AttributeLists))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     The syntactic filter for the main pipeline: a declaration that marks a member, or one that carries
    ///     <c>[SimulationComponent]</c> or <c>[GasComponent]</c>, which the pipeline reads also with no marked member.
    /// </summary>
    private static bool Participates(TypeDeclarationSyntax declaration)
    {
        return HasMarkedMemberSyntax(declaration) ||
               HasAttributeName(
                   declaration.AttributeLists,
                   static name => name is "SimulationComponent"
                       or "SimulationComponentAttribute"
                       or "GasComponent"
                       or "GasComponentAttribute");
    }

    private static bool HasMarkName(SyntaxList<AttributeListSyntax> lists)
    {
        return HasAttributeName(
            lists,
            static name => name is "NumosSerialize" or "NumosSerializeAttribute" or "NumosScratch" or "NumosScratchAttribute");
    }

    private static bool HasAttributeName(SyntaxList<AttributeListSyntax> lists, Func<string, bool> match)
    {
        foreach (var list in lists)
        {
            foreach (var attribute in list.Attributes)
            {
                string name = attribute.Name switch
                {
                    QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                    AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
                    SimpleNameSyntax simple => simple.Identifier.ValueText,
                    _ => ""
                };

                if (match(name))
                    return true;
            }
        }

        return false;
    }

    private static StateTypeDeclaration? CreateDeclaration(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var syntax = (TypeDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(syntax, cancellationToken) is not INamedTypeSymbol type)
            return null;

        // A declaration that only passed the filter through its base list matters for a derived class solver alone.
        bool isWorldSolver = type.Implements(WorldSolverMetadataName);
        bool isClassSolver = isWorldSolver && type.TypeKind == TypeKind.Class;
        bool derives = type.TypeKind == TypeKind.Class && type.BaseType is { SpecialType: not SpecialType.System_Object };
        if (!Participates(syntax) && !(derives && isClassSolver))
            return null;

        // A [ChunkComponent] struct marks its fields as chunk fields, not as state. The chunk data generator owns it.
        if (type.HasAttribute(ChunkComponentMetadataName))
            return null;

        // A partial type can mark members in several declarations. Only the first of those speaks for the type.
        if (FindSpeaker(type, cancellationToken) != syntax)
            return null;

        bool hasState = StateSymbols.HasSerializedMembers(type);
        bool hasScratch = StateSymbols.HasScratchMembers(type);
        var componentAttribute = type.FindAttribute(SimulationComponentMetadataName);
        var gasAttribute = type.FindAttribute(GasComponentMetadataName);
        if (!hasState && !hasScratch && componentAttribute is null && gasAttribute is null && !(derives && isClassSolver))
            return null;

        var typeLocation = LocationInfo.From(syntax.Identifier.GetLocation());
        string typeDisplayName = type.ToDisplayString();
        var diagnostics = new List<DiagnosticInfo>();
        var ids = new Dictionary<int, string>();
        bool canGenerate = true;
        bool ownState = hasState;

        // A component takes part with no marked member, and gets the definition interface either way.
        string? componentKey = null;
        if (componentAttribute is not null)
        {
            componentKey = ReadAttributeKey(
                componentAttribute,
                StateDiagnostics.BlankComponentKey,
                typeDisplayName,
                typeLocation,
                diagnostics);

            if (componentKey is null)
                canGenerate = false;

            hasState = true;
        }

        bool isComponent = componentAttribute is not null;
        bool isGasComponent = gasAttribute is not null;
        string? gasKey = null;
        if (isGasComponent)
        {
            gasKey = ReadAttributeKey(gasAttribute!, StateDiagnostics.BlankGasComponentKey, typeDisplayName, typeLocation, diagnostics);
            if (gasKey is null)
                canGenerate = false;

            if (!hasState)
            {
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.GasComponentNoState, typeLocation, typeDisplayName));
                return Skipped(type, diagnostics);
            }
        }

        if (!hasState && !isClassSolver)
        {
            // Nothing else would be generated, so the type-level rules below have nothing to say.
            foreach (var member in type.GetMembers())
            {
                var location = LocationInfo.From(member.Locations.FirstOrDefault()) ?? typeLocation;
                if (!StateSymbols.ReportUnsupportedMark(member, typeDisplayName, location, diagnostics) &&
                    member is IFieldSymbol or IPropertySymbol &&
                    StateSymbols.IsScratch(member))
                {
                    ScratchMember.ReportMisplaced(
                        member,
                        StateSymbols.FindSerialize(member),
                        typeDisplayName + "." + member.Name,
                        location,
                        diagnostics);
                }
            }

            return Skipped(type, diagnostics);
        }

        // A class solver or a component may derive from a class, whose fields then share its wire object. Any other
        // type is built from data through its own constructor, which can't reach a base class's members.
        bool isSolverConfiguration = type.Implements(SolverConfigurationMetadataName);
        bool inPlace = isClassSolver || isComponent;
        bool derivedDataType = derives && (!inPlace || isSolverConfiguration);
        ChainAnalysis? chain = null;
        if (derives && !derivedDataType)
        {
            chain = AnalyzeChain(type, context.SemanticModel, ids, cancellationToken);

            // A solver that marks nothing and whose own plain base classes mark nothing inherits every generated member.
            if (!ownState && !hasScratch && !isComponent && !chain.LevelsHaveContent)
            {
                ScanMembers(
                    type,
                    typeDisplayName,
                    typeLocation,
                    true,
                    true,
                    context.SemanticModel,
                    ids,
                    diagnostics,
                    cancellationToken);

                return Skipped(type, diagnostics, chain.ToDeclaration());
            }
        }

        var chainDeclaration = chain?.ToDeclaration();

        // When a solver has no marked members, it gets code because of the marks of a base class, so the message names
        // that class.
        string markedBy = ownState || hasScratch || isComponent ? typeDisplayName : chain?.ContentLevel ?? typeDisplayName;
        if (!CheckContainingTypes(type, syntax, typeDisplayName, markedBy, typeLocation, diagnostics, out bool stop))
        {
            if (stop)
                return Skipped(type, diagnostics, chainDeclaration);

            canGenerate = false;
        }

        if (isWorldSolver && type.TypeKind != TypeKind.Class)
        {
            // Its fields would only produce noise about attributes that can't fix anything.
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.WorldSolver, typeLocation, typeDisplayName));
            return Skipped(type, diagnostics);
        }

        if (derivedDataType)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    StateDiagnostics.DerivedClass,
                    typeLocation,
                    typeDisplayName,
                    type.BaseType!.ToDisplayString(),
                    StateDiagnostics.DerivedDataTypeReason));

            canGenerate = false;
        }
        else if (chain is not null)
        {
            if (chain.ForeignProblem is { } problem)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(StateDiagnostics.DerivedClass, typeLocation, typeDisplayName, problem.Base, problem.Reason));
            }

            // A base class that can't generate reports why itself, or through the diagnostic above.
            if (chain.Failed)
                canGenerate = false;
        }

        if (isComponent && !CheckComponentShape(type, isWorldSolver, isSolverConfiguration, typeDisplayName, typeLocation, diagnostics))
            canGenerate = false;

        if (isGasComponent && !CheckGasComponentShape(type, isSolverConfiguration, typeDisplayName, typeLocation, diagnostics))
            canGenerate = false;

        // Numos never builds a type restored in place from data, so its collections can be mutable. A restore refills
        // them. A configuration keeps the read-only rule, because its snapshot must be immutable.
        bool restoresInPlace = inPlace && !isSolverConfiguration;
        var above = chain?.Above ?? new ChainAbove();

        // A sealed type whose base classes have no hooks keeps everything inline. Any other type restored in place
        // shares the work with its base and derived classes through the hooks.
        var stateHook = restoresInPlace
            ? HookKind(above.StateHooks, ownState, !type.IsSealed && (ownState || isComponent))
            : StateHookKind.None;

        var scratchHook = restoresInPlace
            ? HookKind(above.ScratchHooks, hasScratch, !type.IsSealed && hasScratch)
            : StateHookKind.None;

        bool chainState = hasState || above.StateHooks;
        bool chainScratch = hasScratch || above.ScratchHooks;
        IEnumerable<string> owned = OwnedMemberNames(
                isSolverConfiguration,
                chainState && (isWorldSolver || isComponent),
                chainScratch && inPlace)
            .Concat(HookNames(stateHook, scratchHook));

        if (!ReportHandWritten(type, owned, typeDisplayName, typeLocation, diagnostics))
            canGenerate = false;

        // The key of a gas component is from its attribute, and ReadAttributeKey reports a blank key.
        string? stateKey = gasKey;
        if (!isGasComponent)
        {
            stateKey = ReadConstantKey(type, context.SemanticModel, cancellationToken, out var keyProperty);
            var keyLocation = LocationInfo.From(keyProperty?.Locations.FirstOrDefault()) ?? typeLocation;
            if (stateKey is not null && string.IsNullOrWhiteSpace(stateKey))
            {
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.BlankKey, keyLocation, typeDisplayName));
                canGenerate = false;
                stateKey = null;
            }
            else if (stateKey is null && isSolverConfiguration)
            {
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.NonConstantKey, keyLocation, typeDisplayName));
                canGenerate = false;
            }
        }

        var scan = ScanMembers(
            type,
            typeDisplayName,
            typeLocation,
            inPlace,
            restoresInPlace,
            context.SemanticModel,
            ids,
            diagnostics,
            cancellationToken);

        if (scan.Failed)
            canGenerate = false;

        var snapshot = SnapshotKind.None;
        if (isSolverConfiguration && FindMethod(type, "CreateSnapshot") is null)
            snapshot = scan.Immutable ? SnapshotKind.Self : SnapshotKind.Copy;

        SolverConfigurationRegistration? registration = null;
        if (isSolverConfiguration && stateKey is not null)
        {
            if (IsReachableFromAssembly(type))
            {
                registration = new SolverConfigurationRegistration(
                    type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                    CanCreateFromAssembly(type));
            }
            else
            {
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.NotRegistrable, typeLocation, typeDisplayName));
            }
        }

        var hooks = stateHook == StateHookKind.None
            ? null
            : new StateHooksModel(
                stateHook,
                !above.Target,
                scan.Fields.Count > 0 || above.Fields,
                scan.Fields.Any(static field => !field.Field.HostEditable) || above.Bulk,
                !type.IsSealed,
                above.Target);

        var prototype = new StateTypeModel(
            PartialTypeModel.From(type),
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            type.IsReferenceType,
            isSolverConfiguration,
            isWorldSolver,
            stateKey,
            snapshot,
            EquatableArray<StateFieldModel>.Empty,
            StateReadPlan.Empty,
            componentKey,
            hooks,
            IsGasComponent: isGasComponent);

        // A type that inherits the scratch hook still implements the interface when no base class does.
        bool implementsScratch = chainScratch && !above.ScratchTarget;
        var scratch = scan.Resets.Count > 0 || scratchHook == StateHookKind.Inherit && implementsScratch
            ? new ScratchTypeModel(PartialTypeModel.From(type), scan.Resets.ToEquatableArray(), scratchHook, implementsScratch)
            : null;

        // A restore in place does not use a constructor to build the type. The declaration does not include the
        // constructors, so a change to a constructor does not invalidate the cached declaration.
        return new StateTypeDeclaration(
            prototype,
            typeDisplayName,
            typeLocation,
            registration,
            canGenerate,
            chainState,
            scan.Fields.OrderBy(static field => field.Field.Id).ToEquatableArray(),
            prototype.RestoresInPlace ? EquatableArray<StateConstructorModel>.Empty : Constructors(type),
            scratch,
            diagnostics.ToEquatableArray(),
            chainDeclaration,
            NestedSchemas.Collect(context.SemanticModel.Compilation, WithLocalBases(type, chain is not null), cancellationToken),
            gasKey is null ? null : new GasComponentKeyDeclaration(gasKey, typeDisplayName, typeLocation));
    }

    /// <summary>
    ///     Gets <paramref name="type" />, then its base classes in this compilation when <paramref name="chain" /> is
    ///     <see langword="true" />, because they use the same wire object.
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> WithLocalBases(INamedTypeSymbol type, bool chain)
    {
        yield return type;

        if (!chain)
            yield break;

        for (var current = type.BaseType;
             current is { SpecialType: not SpecialType.System_Object } && !current.DeclaringSyntaxReferences.IsDefaultOrEmpty;
             current = current.BaseType)
        {
            yield return current;
        }
    }

    /// <summary>
    ///     Picks the declaration that speaks for a type: the first that marks a member or carries
    ///     <c>[SimulationComponent]</c>, or else the first class declaration with a base list.
    /// </summary>
    private static TypeDeclarationSyntax? FindSpeaker(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        TypeDeclarationSyntax? derived = null;
        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax candidate)
                continue;

            if (Participates(candidate))
                return candidate;

            if (derived is null && candidate is ClassDeclarationSyntax { BaseList: not null })
                derived = candidate;
        }

        return derived;
    }

    /// <summary>
    ///     Reads the state fields and scratch resets one class declares, with the member rules every state type shares.
    /// </summary>
    /// <param name="type">The class or struct.</param>
    /// <param name="typeDisplayName">The type for diagnostics.</param>
    /// <param name="typeLocation">Where a diagnostic about a member without a location points.</param>
    /// <param name="inPlace">
    ///     <see langword="true" /> if the type is restored in place. Then <c>[NumosScratch]</c> is permitted, an
    ///     unmarked readonly collection causes <c>NUMOSSTATE016</c>, and each field must be assignable or refillable.
    /// </param>
    /// <param name="restoresInPlace">Whether mutable collections are allowed, because a restore refills them.</param>
    /// <param name="semanticModel">A model of any tree in the compilation.</param>
    /// <param name="ids">The wire ids that earlier fields use. Each field adds its own id.</param>
    /// <param name="diagnostics">Receives the member diagnostics.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    private static MemberScan ScanMembers(
        INamedTypeSymbol type, string typeDisplayName, LocationInfo? typeLocation, bool inPlace, bool restoresInPlace,
        SemanticModel semanticModel, Dictionary<int, string> ids, List<DiagnosticInfo> diagnostics,
        CancellationToken cancellationToken)
    {
        var scan = new MemberScan();
        foreach (var member in type.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var location = LocationInfo.From(member.Locations.FirstOrDefault()) ?? typeLocation;
            if (StateSymbols.ReportUnsupportedMark(member, typeDisplayName, location, diagnostics))
                scan.Failed = true;

            if (!StateSymbols.TryGetMember(type, member, out var memberType, out bool hasStorage))
                continue;

            if (StateSymbols.IsScratch(member))
            {
                var reset = ScratchMember.TryParse(
                    type,
                    member,
                    inPlace,
                    location,
                    semanticModel.Compilation,
                    diagnostics,
                    cancellationToken);

                if (reset is null)
                    scan.Failed = true;
                else
                    scan.Resets.Add(reset);

                continue;
            }

            var parsed = SerializedMember.TryParse(
                member,
                StateSymbols.FindSerialize(member),
                hasStorage,
                typeDisplayName,
                location,
                WireNameChecks.None,
                inPlace,
                ids,
                diagnostics);

            if (parsed is null)
                continue;

            var codec = parsed.Codec;
            var shape = StateShape.ForMember(memberType!, codec, restoresInPlace);
            bool refillable = restoresInPlace && RefillsWithoutAssigning(shape);
            if (inPlace && (!parsed.Settable || parsed.InitOnly) && !refillable)
            {
                // A restore writes into the existing instance, so there's no constructor or initializer to use.
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.NotAssignable, location, parsed.DisplayName));
                scan.Failed = true;
                continue;
            }

            if (StateSymbols.HasNamedArgument(parsed.Attribute, "Count"))
            {
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.CountOutsideSnapshot, location, parsed.DisplayName));
                scan.Failed = true;
                continue;
            }

            if (codec is not null || parsed.Settable && !parsed.InitOnly || !Immutability.IsImmutable(memberType!))
                scan.Immutable = false;

            bool hostEditable = !parsed.Attribute.TryGetNamed("HostEditable", out var editable) ||
                                editable.Value is not false;

            if (!hostEditable && !restoresInPlace)
            {
                // Only the recording boundary reads the flag, and only state restored in place has one.
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.HostEditableIgnored, location, parsed.DisplayName));
                hostEditable = true;
            }

            StateRangeModel? range = null;
            if (StateSymbols.FindRange(member) is { } rangeAttribute)
            {
                if (IsNumber(shape))
                    range = StateSymbols.ReadRange(rangeAttribute);
                else
                    diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.RangeNotNumber, location, parsed.DisplayName));
            }

            var field = new StateFieldModel(
                parsed.Id,
                CodeWriter.Escape(member.Name),
                shape,
                member.Name,
                parsed.Settable,
                parsed.InitOnly,
                parsed.WireName,
                hostEditable,
                shape.AliasName,
                scan.Fields.Count,
                StateSymbols.FindDescription(member),
                range);

            scan.Fields.Add(new StateFieldDeclaration(field, parsed.DisplayName, location));
        }

        return scan;
    }

    /// <summary>
    ///     Returns <see langword="true" /> if a member of this shape is a number, a quantity alias, or a nullable one
    ///     of those, so a <c>[Range]</c> applies to it. Here, the shape can contain an unresolved alias.
    /// </summary>
    private static bool IsNumber(StateShape shape)
    {
        var value = shape.Kind == StateShapeKind.NullableValue ? shape.Arguments[0] : shape;
        return value.Kind == StateShapeKind.Alias || value is { Kind: StateShapeKind.Primitive, Name: not "Boolean" };
    }

    /// <summary>
    ///     Reports <c>NUMOSSTATE016</c> for each unmarked mutable member of a class solver that derives from object
    ///     and has no member with <c>[NumosSerialize]</c> or <c>[NumosScratch]</c>. This method ignores a
    ///     <c>[SimulationComponent]</c>, because the main pipeline examines it and reports its members.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         The member checks are the ones <see cref="CreateDeclaration" /> runs for an unmarked member, so
    ///         <c>[NumosIgnore]</c>, statics, and readonly fields and get-only properties that hold no array or mutable
    ///         collection stay quiet here too. The type needs
    ///         no <c>partial</c>, because nothing is generated for it.
    ///     </para>
    ///     <para>
    ///         Every declaration of a partial solver passes the syntax filter. Only the first one with a base list
    ///         reports, so each member is reported once.
    ///     </para>
    /// </remarks>
    private static EquatableArray<DiagnosticInfo> ReportUnmarkedSolver(
        GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var syntax = (ClassDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(syntax, cancellationToken) is not INamedTypeSymbol type ||
            type.TypeKind != TypeKind.Class ||
            type.BaseType is { SpecialType: not SpecialType.System_Object } ||
            !type.Implements(WorldSolverMetadataName) ||
            type.HasAttribute(SimulationComponentMetadataName) ||
            StateSymbols.HasSerializedMembers(type) ||
            StateSymbols.HasScratchMembers(type))
        {
            return EquatableArray<DiagnosticInfo>.Empty;
        }

        foreach (var reference in type.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is ClassDeclarationSyntax { BaseList: not null } candidate)
            {
                if (candidate != syntax)
                    return EquatableArray<DiagnosticInfo>.Empty;

                break;
            }
        }

        var typeLocation = LocationInfo.From(syntax.Identifier.GetLocation());
        string typeDisplayName = type.ToDisplayString();
        var diagnostics = new List<DiagnosticInfo>();
        var ids = new Dictionary<int, string>();
        foreach (var member in type.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!StateSymbols.TryGetMember(type, member, out _, out bool hasStorage))
                continue;

            var location = LocationInfo.From(member.Locations.FirstOrDefault()) ?? typeLocation;
            SerializedMember.TryParse(member, null, hasStorage, typeDisplayName, location, WireNameChecks.None, true, ids, diagnostics);
        }

        return diagnostics.ToEquatableArray();
    }

    /// <summary>
    ///     Returns <see langword="true" /> if a restore in place can fill a member that it cannot assign: a
    ///     non-nullable <c>List&lt;T&gt;</c>, set, or dictionary that <see cref="StateShape.Refill" /> accepts. The
    ///     restore clears the member and fills it again.
    /// </summary>
    /// <remarks>
    ///     A nullable one is left out, because the data can hold null and only an assignment can write that. An array
    ///     is left out, because data of another length needs a new array.
    /// </remarks>
    private static bool RefillsWithoutAssigning(StateShape shape)
    {
        return shape.Kind != StateShapeKind.NullableReference &&
               shape.Refill is StateRefill.List or StateRefill.Set or StateRefill.Dictionary;
    }

    private static StateTypeDeclaration Skipped(
        INamedTypeSymbol type, List<DiagnosticInfo> diagnostics, StateChainDeclaration? chain = null)
    {
        var prototype = new StateTypeModel(
            PartialTypeModel.From(type),
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            type.IsReferenceType,
            false,
            false,
            null,
            SnapshotKind.None,
            EquatableArray<StateFieldModel>.Empty,
            StateReadPlan.Empty);

        return new StateTypeDeclaration(
            prototype,
            type.ToDisplayString(),
            null,
            null,
            false,
            false,
            EquatableArray<StateFieldDeclaration>.Empty,
            EquatableArray<StateConstructorModel>.Empty,
            null,
            diagnostics.ToEquatableArray(),
            chain);
    }

    /// <summary>
    ///     Reads the constant a get-only <c>Key</c> property returns, such as <c>public string Key =&gt; "my-mod/fire";</c>.
    /// </summary>
    /// <param name="type">The type to read the key of.</param>
    /// <param name="semanticModel">
    ///     The model of the tree that declares <paramref name="type" />. A <c>Key</c> declared in another partial
    ///     file is read through a model of that file's tree.
    /// </param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <param name="keyProperty">The <c>Key</c> property, even when its value is not a constant.</param>
    /// <returns>The key, or null when there's no such property or it doesn't return a compile-time constant.</returns>
    private static string? ReadConstantKey(
        INamedTypeSymbol type, SemanticModel semanticModel, CancellationToken cancellationToken,
        out IPropertySymbol? keyProperty)
    {
        keyProperty = null;
        foreach (var member in type.GetMembers())
        {
            if (member is not IPropertySymbol
                {
                    IsStatic: false, IsIndexer: false, Type.SpecialType: SpecialType.System_String
                } property ||
                property.IsImplicitlyDeclared ||
                property.Name != "Key" && !property.Name.EndsWith(".Key", StringComparison.Ordinal))
            {
                continue;
            }

            keyProperty = property;
            if (property.SetMethod is not null || type.HasBackingField(property))
                return null;

            foreach (var reference in property.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(cancellationToken) is not PropertyDeclarationSyntax declaration)
                    continue;

                var expression = declaration.ExpressionBody?.Expression;
                if (expression is null && declaration.AccessorList is { } accessors)
                {
                    foreach (var accessor in accessors.Accessors)
                    {
                        if (!accessor.IsKind(SyntaxKind.GetAccessorDeclaration))
                            continue;

                        expression = accessor.ExpressionBody?.Expression;
                        if (expression is null &&
                            accessor.Body is { Statements.Count: 1 } body &&
                            body.Statements[0] is ReturnStatementSyntax { Expression: { } returned })
                        {
                            expression = returned;
                        }
                    }
                }

                if (expression is null)
                    return null;

                var model = declaration.SyntaxTree == semanticModel.SyntaxTree
                    ? semanticModel
                    : semanticModel.Compilation.GetSemanticModel(declaration.SyntaxTree);

                Optional<object?> constant = model.GetConstantValue(expression, cancellationToken);
                return constant is { HasValue: true, Value: string key } ? key : null;
            }

            return null;
        }

        return null;
    }

    /// <summary>
    ///     Whether the generated module initializer, which sits outside the type, can name it.
    /// </summary>
    private static bool IsReachableFromAssembly(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (!PartialSyntax.IsAccessibleFromNamespace(current.DeclaredAccessibility))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Returns <see langword="true" /> if the generated module initializer can write <c>new T()</c> for
    ///     <paramref name="type" />. The type must not be abstract, and it must have one constructor that the
    ///     initializer can get access to and call with no arguments (a parameterless one, or else one with only
    ///     optional parameters). That constructor must set each required member.
    /// </summary>
    private static bool CanCreateFromAssembly(INamedTypeSymbol type)
    {
        if (type.IsAbstract)
            return false;

        IMethodSymbol[] reachable = type.InstanceConstructors
            .Where(static candidate => PartialSyntax.IsAccessibleFromNamespace(candidate.DeclaredAccessibility))
            .ToArray();

        IMethodSymbol[] parameterless = reachable.Where(static candidate => candidate.Parameters.Length == 0).ToArray();
        IMethodSymbol[] candidates = parameterless.Length > 0
            ? parameterless
            : reachable
                .Where(static candidate => candidate.Parameters.All(static parameter => parameter.IsOptional))
                .ToArray();

        // When two constructors accept a call with no arguments, new T() is ambiguous.
        if (candidates.Length != 1)
            return false;

        var constructor = candidates[0];

        if (constructor.HasAttribute(SetsRequiredMembersMetadataName))
            return true;

        for (var current = type; current is not null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Gets every constructor the generated reader could call. Accessibility does not matter, because the reader is
    ///     generated into the type. Only the copy constructor of a record is left out.
    /// </summary>
    private static EquatableArray<StateConstructorModel> Constructors(INamedTypeSymbol type)
    {
        var constructors = new List<StateConstructorModel>();
        foreach (var constructor in type.InstanceConstructors)
        {
            if (type.IsRecord &&
                constructor.Parameters.Length == 1 &&
                SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type))
            {
                continue;
            }

            constructors.Add(
                new StateConstructorModel(
                    constructor.Parameters
                        .Select(static parameter => new StateParameterModel(
                            parameter.Name,
                            StateShape.FromParameter(parameter.Type),
                            parameter.Type.ToDisplayString(),
                            parameter.HasExplicitDefaultValue ? DefaultLiteral(parameter.ExplicitDefaultValue) : null))
                        .ToEquatableArray()));
        }

        return constructors.ToEquatableArray();
    }

    private static string DefaultLiteral(object? value)
    {
        return value switch
        {
            null => "default",
            float.NaN => "float.NaN",
            float.PositiveInfinity => "float.PositiveInfinity",
            float.NegativeInfinity => "float.NegativeInfinity",
            double.NaN => "double.NaN",
            double.PositiveInfinity => "double.PositiveInfinity",
            double.NegativeInfinity => "double.NegativeInfinity",
            _ => SymbolDisplay.FormatPrimitive(value, true, false) ?? "default"
        };
    }

    private static IEnumerable<string> OwnedMemberNames(bool isSolverConfiguration, bool isStateTarget, bool isScratchTarget)
    {
        if (isStateTarget)
        {
            yield return "WriteState";
            yield return "ReadStateInto";
        }

        if (isScratchTarget)
            yield return "ResetScratch";

        if (!isSolverConfiguration)
            yield break;

        yield return "SemanticallyEquals";
        yield return "ComputeStateHash";
    }

    /// <summary>
    ///     Examines the partial, generic, and file-local rules for <paramref name="type" /> and the types that contain
    ///     it, innermost first. <c>NUMOSSTATE001</c> names <paramref name="markedBy" />, the class with the marks that
    ///     make code necessary for the type.
    /// </summary>
    /// <returns>
    ///     <see langword="true" /> if the type obeys all the rules. The method sets <paramref name="stop" /> when a
    ///     file-local or generic type stops the check. Then the generator cannot write code, and the member rules only
    ///     add diagnostics that are not useful.
    /// </returns>
    private static bool CheckContainingTypes(
        INamedTypeSymbol type, TypeDeclarationSyntax syntax, string typeDisplayName, string markedBy, LocationInfo? location,
        List<DiagnosticInfo> diagnostics, out bool stop)
    {
        stop = false;
        bool passed = true;
        List<(INamedTypeSymbol Type, bool IsPartial)> containing = PartialSyntax.GetContainingChain(type, syntax);
        for (int i = containing.Count - 1; i >= 0; i--)
        {
            (var current, bool isPartial) = containing[i];
            if (current.IsFileLocal)
            {
                // A hint name for this type contains the mangled metadata name, and a generated partial declaration
                // cannot reopen the type.
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.FileLocal, location, typeDisplayName));
                stop = true;
                return false;
            }

            if (!isPartial)
            {
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.TypeNotPartial, location, current.ToDisplayString(), markedBy));

                passed = false;
            }

            if (current.TypeParameters.Length > 0)
            {
                // The field types can contain type parameters that no codec accepts, so the check stops before it
                // reports diagnostics for them.
                diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.Generic, location, typeDisplayName));
                stop = true;
                return false;
            }
        }

        return passed;
    }

    /// <summary>
    ///     Reports <c>NUMOSSTATE008</c> for each member in <paramref name="generated" /> that the type declares.
    /// </summary>
    /// <returns><see langword="true" /> if the type declares none of them.</returns>
    private static bool ReportHandWritten(
        INamedTypeSymbol type, IEnumerable<string> generated, string typeDisplayName, LocationInfo? typeLocation,
        List<DiagnosticInfo> diagnostics)
    {
        bool passed = true;
        foreach (string name in generated)
        {
            if (FindMethod(type, name) is not { } member)
                continue;

            diagnostics.Add(
                DiagnosticInfo.Create(
                    StateDiagnostics.HandWritten,
                    LocationInfo.From(member.Locations.FirstOrDefault()) ?? typeLocation,
                    typeDisplayName,
                    name));

            passed = false;
        }

        return passed;
    }

    /// <summary>
    ///     Selects how a class is part of one group of hooks.
    /// </summary>
    /// <param name="above"><see langword="true" /> if a base class has the hooks.</param>
    /// <param name="own"><see langword="true" /> if the class has members of its own for them.</param>
    /// <param name="introduce">
    ///     <see langword="true" /> if the class declares the hooks when no base class has them.
    /// </param>
    private static StateHookKind HookKind(bool above, bool own, bool introduce)
    {
        if (above)
            return own ? StateHookKind.Override : StateHookKind.Inherit;

        return introduce ? StateHookKind.Introduce : StateHookKind.None;
    }

    private static ISymbol? FindMethod(INamedTypeSymbol type, string name)
    {
        foreach (var member in type.GetMembers())
        {
            if (member.IsImplicitlyDeclared ||
                member is not IMethodSymbol { MethodKind: MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation })
            {
                continue;
            }

            if (member.Name == name || member.Name.EndsWith("." + name, StringComparison.Ordinal))
                return member;
        }

        return null;
    }

    /// <summary>
    ///     Reads the key that a <c>[SimulationComponent]</c> or <c>[GasComponent]</c> attribute gives, and reports a
    ///     blank one with <paramref name="blankKey" />.
    /// </summary>
    /// <returns>The key, or null when it is blank or the argument is already a compiler error.</returns>
    private static string? ReadAttributeKey(
        AttributeData attribute, DiagnosticDescriptor blankKey, string typeDisplayName, LocationInfo? typeLocation,
        List<DiagnosticInfo> diagnostics)
    {
        if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Kind == TypedConstantKind.Error)
            return null;

        if (attribute.ConstructorArguments[0].Value is string key && key.Trim().Length > 0)
            return key;

        var location = LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax()) ?? typeLocation;
        diagnostics.Add(DiagnosticInfo.Create(blankKey, location, typeDisplayName));
        return null;
    }

    /// <summary>
    ///     Examines the rules for a gas component that <c>NUMOSSTATE001</c>, <c>002</c>, and the attribute target do
    ///     not include. The registry stores the component by value, so it must be a record struct. A module
    ///     initializer registers it.
    /// </summary>
    /// <returns><see langword="true" /> if the shape is correct.</returns>
    private static bool CheckGasComponentShape(
        INamedTypeSymbol type, bool isSolverConfiguration, string typeDisplayName, LocationInfo? typeLocation,
        List<DiagnosticInfo> diagnostics)
    {
        int before = diagnostics.Count;

        void Report(string reason)
        {
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.GasComponentShape, typeLocation, typeDisplayName, reason));
        }

        // C# has no ref record struct, so this check also rejects a ref struct, which a registry cannot store.
        if (type.TypeKind != TypeKind.Struct || !type.IsRecord)
            Report("must be a record struct");

        if (!IsReachableFromAssembly(type))
            Report("is private or protected, or nested in such a type, so the module initializer can't register it");

        if (isSolverConfiguration)
            Report("also implements IAtmosSolverConfiguration");

        return diagnostics.Count == before;
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a gas component member can contain <paramref name="shape" />: a value with
    ///     no mutable parts and no gas reference, which each copy of a configuration can share.
    /// </summary>
    private static bool IsGasComponentMember(StateShape shape)
    {
        return shape.Kind switch
        {
            StateShapeKind.Primitive or StateShapeKind.String or StateShapeKind.Enum or StateShapeKind.Int3 => true,
            StateShapeKind.NullableValue or StateShapeKind.NullableReference => IsGasComponentMember(shape.Arguments[0]),
            _ => false
        };
    }

    /// <summary>
    ///     Reports <c>NUMOSSTATE049</c> on each gas component that uses the same key as a gas component before it in
    ///     display name order.
    /// </summary>
    private static EquatableArray<DiagnosticInfo> ReportDuplicateGasComponentKeys(
        IEnumerable<GasComponentKeyDeclaration> keys)
    {
        var diagnostics = new List<DiagnosticInfo>();
        foreach (IGrouping<string, GasComponentKeyDeclaration> group in keys
                     .GroupBy(static key => key.Key, StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            GasComponentKeyDeclaration[] declarations = group
                .OrderBy(static key => key.DisplayName, StringComparer.Ordinal)
                .ToArray();

            for (int index = 1; index < declarations.Length; index++)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        StateDiagnostics.DuplicateGasComponentKey,
                        declarations[index].Location,
                        declarations[index].DisplayName,
                        group.Key,
                        declarations[0].DisplayName));
            }
        }

        return diagnostics.ToEquatableArray();
    }

    /// <summary>
    ///     Checks what <c>NUMOSSTATE001</c>, <c>002</c>, and <c>013</c> leave to a simulation component: Numos creates it
    ///     with a parameterless constructor from a module initializer, and treats it as nothing but a component.
    /// </summary>
    /// <returns>True when the shape is fine.</returns>
    private static bool CheckComponentShape(
        INamedTypeSymbol type, bool isWorldSolver, bool isSolverConfiguration, string typeDisplayName,
        LocationInfo? typeLocation, List<DiagnosticInfo> diagnostics)
    {
        int before = diagnostics.Count;

        void Report(string reason)
        {
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.ComponentShape, typeLocation, typeDisplayName, reason));
        }

        if (type.TypeKind != TypeKind.Class || type.IsRecord)
            Report("must be a class and not a record");
        else if (type.IsStatic)
            Report("is static");
        else if (type.IsAbstract)
            Report("is abstract");

        if (!type.IsStatic && !type.IsAbstract && !type.HasAccessibleParameterlessConstructor())
            Report("has no public or internal parameterless constructor");

        if (!IsReachableFromAssembly(type))
            Report("is private or protected, or nested in such a type, so the module initializer can't register it");

        if (isWorldSolver)
            Report("also implements IAtmosWorldSolver; keep the solver and its per-simulation state in separate classes");

        if (isSolverConfiguration)
            Report("also implements IAtmosSolverConfiguration");

        return diagnostics.Count == before;
    }

    private static StateTypeResult Resolve(StateTypeDeclaration declaration, EquatableArray<QuantityAlias> aliases)
    {
        var diagnostics = new List<DiagnosticInfo>(declaration.Diagnostics);
        var fields = new List<StateFieldModel>();
        foreach (var field in declaration.Fields)
        {
            if (field.Resolve(aliases, diagnostics, true) is not { } resolved)
                continue;

            if (declaration.Prototype.IsGasComponent && !IsGasComponentMember(resolved.Shape))
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        StateDiagnostics.GasComponentMemberType,
                        field.Location,
                        field.DisplayName,
                        resolved.Shape.DescribeDeclared()));
            }

            fields.Add(resolved);
        }

        // The base classes' own diagnostics go out once through the levels, so a base field that fails here only
        // stops this type from generating.
        var chainEntries = new List<SchemaEntry>();
        var chainFields = new List<StateFieldModel>();
        var levels = EquatableArray<StateLevelOutput>.Empty;
        var levelDiagnostics = EquatableArray<DiagnosticInfo>.Empty;
        bool chainResolved = true;
        if (declaration.Chain is { } chain)
        {
            chainResolved = ResolveLevels(chain, aliases, out levels, out levelDiagnostics);
            chainEntries.AddRange(chain.MetadataSchema);
            var ignored = new List<DiagnosticInfo>();
            foreach (var field in chain.ChainFields)
            {
                if (field.Resolve(aliases, ignored, true) is { } resolved)
                    chainFields.Add(resolved);
                else
                    chainResolved = false;
            }
        }

        bool hasErrors = diagnostics.Any(static diagnostic => diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);
        if (!declaration.CanGenerate || hasErrors || !chainResolved)
            return new StateTypeResult(null, null, null, diagnostics.ToEquatableArray(), levels, levelDiagnostics);

        // A solver with only scratch members has no state, so it gets no state interface and no checkpoint entry.
        if (!declaration.HasState)
        {
            return new StateTypeResult(null, declaration.Scratch, null, diagnostics.ToEquatableArray(), levels, levelDiagnostics);
        }

        // Only checked once the fields themselves are fine, so a bad field type isn't reported twice. A solver is
        // restored in place, so it needs no constructor the reader can call.
        string reason = "";
        var plan = declaration.Prototype.RestoresInPlace
            ? StateReadPlan.Empty
            : StateBinding.Bind(declaration.Constructors, fields, aliases, out reason);

        if (plan is null)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(StateDiagnostics.NoConstructor, declaration.Location, declaration.DisplayName, reason));

            return new StateTypeResult(null, null, null, diagnostics.ToEquatableArray(), levels, levelDiagnostics);
        }

        var model = declaration.Prototype with { Fields = fields.ToEquatableArray(), Read = plan };
        var graph = SchemaGraph.From(declaration.Nested, aliases);
        if (model.Hooks is { } hooks)
        {
            // The base classes' fields share the wire object, so the fingerprint covers them too.
            chainFields.AddRange(fields);
            chainEntries.AddRange(chainFields.Select(SchemaFingerprints.Entry));
            IEnumerable<(int Id, StateShape Shape)> shapes = chainFields.Select(static field => (field.Id, field.Shape));
            string? foldBase = declaration.Chain?.FoldBase;
            model = model with
            {
                Hooks = hooks with { SchemaFields = hooks.EmitsSchemaFields ? SchemaFingerprints.Format(chainEntries) : "" },
                Schema = hooks.EmitsSchemaFields || foldBase is not null
                    ? graph.FoldModel(chainEntries, shapes, foldBase)
                    : graph.Model(chainEntries, shapes, null)
            };
        }
        else
        {
            // A type built from data can contain a value of its own type, through a list or a nullable member.
            model = model with
            {
                Schema = graph.Model(
                    fields.Select(SchemaFingerprints.Entry),
                    fields.Select(static field => (field.Id, field.Shape)),
                    model.RestoresInPlace ? null : model.TypeName)
            };
        }

        return new StateTypeResult(
            model,
            declaration.Scratch,
            declaration.Registration,
            diagnostics.ToEquatableArray(),
            levels,
            levelDiagnostics);
    }

    /// <summary>
    ///     Resolves the fields of the plain base classes a type emits.
    /// </summary>
    /// <param name="chain">The type's chain.</param>
    /// <param name="aliases">The units catalog.</param>
    /// <param name="levels">Receives the base classes that have no errors.</param>
    /// <param name="diagnostics">Receives every diagnostic about the base classes.</param>
    /// <returns>True when every base class can generate.</returns>
    private static bool ResolveLevels(
        StateChainDeclaration chain, EquatableArray<QuantityAlias> aliases, out EquatableArray<StateLevelOutput> levels,
        out EquatableArray<DiagnosticInfo> diagnostics)
    {
        var reported = new List<DiagnosticInfo>(chain.LevelDiagnostics);
        var outputs = new List<StateLevelOutput>();
        bool resolved = true;
        foreach (var level in chain.Levels)
        {
            int before = reported.Count;
            var fields = new List<StateFieldModel>();
            foreach (var field in level.Fields)
            {
                if (field.Resolve(aliases, reported, true) is { } model)
                    fields.Add(model);
            }

            bool failed = !level.CanGenerate ||
                          reported.Skip(before).Any(static diagnostic =>
                              diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error);

            if (failed)
            {
                resolved = false;
                continue;
            }

            var state = level.Prototype.Hooks is null ? null : level.Prototype with { Fields = fields.ToEquatableArray() };
            outputs.Add(new StateLevelOutput(state, level.Scratch));
        }

        levels = outputs.ToEquatableArray();
        diagnostics = reported.ToEquatableArray();
        return resolved;
    }
}