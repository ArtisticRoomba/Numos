using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     Implements <c>[SolverCommand]</c> partial methods and the <c>IAtmosSolverCommands</c> dispatch that replays
///     them.
/// </summary>
/// <remarks>
///     <para>
///         The output is one file for each class. <see cref="SolverCommandEmitter" /> gives the generated methods.
///     </para>
///     <para>
///         <c>Apply{Name}</c> may take a leading <c>AtmosWorld</c>. Both calls then pass the world from the scope, so a
///         catalog solver that a restore recreated can still reach its simulations. The world is not in the payload.
///     </para>
///     <para>
///         The <c>InvokeSolverCommand</c> hook passes unknown ids to the base hook so base commands replay.
///     </para>
///     <para>
///         Parameter types are classified with <see cref="StateShape" />, the same as <c>[NumosSerialize]</c> members,
///         so a command accepts exactly what a state field accepts. Quantity aliases stay unbound until the step after
///         <c>Collect</c> combines them with the units catalog (see <see cref="QuantityAliasCatalog" />).
///     </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class SolverCommandGenerator : IIncrementalGenerator
{
    internal const string MethodsStepName = "SolverCommandMethods";
    internal const string TypesStepName = "SolverCommandTypes";

    internal const string AttributeMetadataName = "Numos.API.SolverCommandAttribute";
    internal const string CommandsInterfaceMetadataName = "Numos.API.IAtmosSolverCommands";
    internal const string ApplyPrefix = "Apply";
    private const string WorldSolverMetadataName = "Numos.API.IAtmosWorldSolver";
    private const string WorldMetadataName = "Numos.API.AtmosWorld";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<SolverCommandDeclaration> methods = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                AttributeMetadataName,
                static (node, _) => node is MethodDeclarationSyntax,
                static (attributeContext, cancellationToken) => CreateDeclaration(attributeContext, cancellationToken))
            .Where(static declaration => declaration is not null)
            .Select(static (declaration, _) => declaration!)
            .WithTrackingName(MethodsStepName);

        IncrementalValueProvider<GeneratorOutput<SolverCommandTypeModel>> output = methods
            .Collect()
            .Combine(QuantityAliasCatalog.Provider(context))
            .Select(static (pair, _) => Analyze(pair.Left, pair.Right));

        GeneratorOutput.Register(
            context,
            output,
            TypesStepName,
            static type => (type.Type.HintName + ".NumosCommands.g.cs", SolverCommandEmitter.Emit(type)));
    }

    /// <summary>
    ///     Gets the name of the command that <paramref name="apply" /> contains the logic of, from its
    ///     <c>Apply{Name}</c> method name.
    /// </summary>
    internal static bool TryGetCommandName(IMethodSymbol apply, out string command)
    {
        if (apply.Name.Length <= ApplyPrefix.Length || !apply.Name.StartsWith(ApplyPrefix, StringComparison.Ordinal))
        {
            command = "";
            return false;
        }

        command = apply.Name.Substring(ApplyPrefix.Length);
        return true;
    }

    private static SolverCommandDeclaration? CreateDeclaration(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken)
    {
        if (context.TargetSymbol is not IMethodSymbol method || context.Attributes.IsDefaultOrEmpty)
            return null;

        var syntax = (MethodDeclarationSyntax)context.TargetNode;
        var type = method.ContainingType;
        var attribute = context.Attributes[0];
        string typeDisplayName = type.ToDisplayString();
        string displayName = typeDisplayName + "." + method.Name;
        var location = LocationInfo.From(syntax.Identifier.GetLocation());
        var typeLocation = syntax.Parent is BaseTypeDeclarationSyntax declaration
            ? LocationInfo.From(declaration.Identifier.GetLocation())
            : location;

        var diagnostics = new List<DiagnosticInfo>();
        var typeDiagnostics = new List<DiagnosticInfo>();

        void TypeProblem(string containing, string reason)
        {
            typeDiagnostics.Add(
                DiagnosticInfo.Create(SolverCommandDiagnostics.NotSolverClass, typeLocation, displayName, containing, reason));
        }

        foreach ((var containing, bool isPartial) in PartialSyntax.GetContainingChain(type, syntax))
        {
            if (containing.IsFileLocal)
                TypeProblem(containing.ToDisplayString(), "is file-local, so generated code cannot reopen it");

            if (!isPartial)
                TypeProblem(containing.ToDisplayString(), "is not partial");
        }

        if (type.TypeKind != TypeKind.Class)
            TypeProblem(typeDisplayName, "is not a class");
        else if (!type.Implements(WorldSolverMetadataName))
            TypeProblem(typeDisplayName, "does not implement IAtmosWorldSolver");

        if (method.IsStatic ||
            !method.ReturnsVoid ||
            method.IsGenericMethod ||
            !method.IsPartialDefinition ||
            method.PartialImplementationPart is not null)
        {
            diagnostics.Add(DiagnosticInfo.Create(SolverCommandDiagnostics.NotPartialDefinition, location, displayName, method.Name));
        }

        string wireName = GetWireName(method, attribute);
        if (string.IsNullOrWhiteSpace(wireName))
        {
            var attributeLocation =
                LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken)) ?? location;

            diagnostics.Add(DiagnosticInfo.Create(SolverCommandDiagnostics.BlankWireName, attributeLocation, displayName));
        }

        var parameters = new List<SolverCommandParameterDeclaration>();
        var ids = new Dictionary<int, string>();
        foreach (var parameter in method.Parameters)
        {
            var parameterLocation = LocationInfo.From(parameter.Locations.FirstOrDefault()) ?? location;
            string? reason = null;
            int id = FieldIds.Compute(parameter.Name);
            if (parameter.RefKind != RefKind.None)
                reason = "is passed by ref, out, or in; command arguments are recorded by value";
            else if (parameter.IsParams)
                reason = "is a params parameter; declare it as an array or a list instead";
            else if (ids.TryGetValue(id, out string? other))
                reason = "has the same field id as parameter '" + other + "'; rename one of them";

            ids[id] = parameter.Name;
            if (reason is not null)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        SolverCommandDiagnostics.UnsupportedParameter,
                        parameterLocation,
                        parameter.Name,
                        displayName,
                        reason));

                continue;
            }

            parameters.Add(
                new SolverCommandParameterDeclaration(
                    new SolverCommandParameterModel(
                        CodeWriter.Escape(parameter.Name),
                        id,
                        parameter.Type.ToDisplayString(PartialSyntax.FullyQualifiedWithNullability),
                        StateShape.From(parameter.Type)),
                    parameterLocation));
        }

        string applyName = ApplyPrefix + method.Name;
        bool? passesWorld = FindApply(type, applyName, method.Parameters);
        if (passesWorld is null)
        {
            string types = string.Join(", ", method.Parameters.Select(static parameter => parameter.Type.ToDisplayString()));
            diagnostics.Add(
                DiagnosticInfo.Create(
                    SolverCommandDiagnostics.MissingApply,
                    location,
                    displayName,
                    applyName,
                    types,
                    types.Length == 0 ? "AtmosWorld" : "AtmosWorld, " + types));
        }

        bool failed = diagnostics.Count > 0;
        var command = failed
            ? null
            : new SolverCommandModel(
                CodeWriter.Escape(method.Name),
                PartialSyntax.ModifiersWithoutPartial(syntax.Modifiers),
                wireName,
                FieldIds.Compute(wireName),
                CodeWriter.Escape(applyName),
                passesWorld == true,
                EquatableArray<SolverCommandParameterModel>.Empty);

        var (hook, baseCommands, inherited) =
            AnalyzeBases(type, attribute.AttributeClass, context.SemanticModel, syntax.SpanStart);

        if (!hook.CallsBase && inherited is not null)
        {
            typeDiagnostics.Add(
                DiagnosticInfo.Create(
                    SolverCommandDiagnostics.HiddenBaseCommand,
                    typeLocation,
                    typeDisplayName,
                    inherited,
                    SolverCommandEmitter.HookName));
        }

        return new SolverCommandDeclaration(
            PartialTypeModel.From(type),
            type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            typeDisplayName,
            displayName,
            command,
            parameters.ToEquatableArray(),
            location,
            diagnostics.ToEquatableArray(),
            typeDiagnostics.ToEquatableArray(),
            hook,
            baseCommands);
    }

    /// <summary>
    ///     Works out whether the class introduces the dispatch hook or overrides a base class's, and collects the base
    ///     commands that the class's own commands must not share an id with.
    /// </summary>
    /// <remarks>
    ///     The generator cannot see the generated hook of a base in this compilation, so it uses the
    ///     <c>[SolverCommand]</c> methods of that base to find the hook.
    /// </remarks>
    private static (SolverCommandHookModel Hook, EquatableArray<SolverCommandBaseCommand> BaseCommands, string? Inherited) AnalyzeBases(
        INamedTypeSymbol type, INamedTypeSymbol? attributeType, SemanticModel semanticModel, int position)
    {
        var commandsInterface = attributeType?.ContainingAssembly.GetTypeByMetadataName(CommandsInterfaceMetadataName);
        var dispatch = commandsInterface?.GetMembers("InvokeCommand").OfType<IMethodSymbol>().FirstOrDefault();
        string modifiers = type.IsSealed ? "private" : "protected virtual";
        bool generatedBase = false;
        string? overrideModifiers = null;
        SolverCommandHookModel? hook = null;
        List<INamedTypeSymbol>? interveningTypes = null;
        string? inherited = null;
        var commands = new List<SolverCommandBaseCommand>();
        for (var current = type.TypeKind == TypeKind.Class ? type.BaseType : null;
             current is not null && current.SpecialType != SpecialType.System_Object;
             current = current.BaseType)
        {
            bool hasCommands = false;
            foreach (var member in current.GetMembers())
            {
                if (member is not IMethodSymbol method || method.FindAttribute(attributeType) is not { } command)
                    continue;

                hasCommands = true;
                string wireName = GetWireName(method, command);

                // A blank name is the base's own NUMOSCOMMAND006.
                if (!string.IsNullOrWhiteSpace(wireName))
                    commands.Add(
                        new SolverCommandBaseCommand(FieldIds.Compute(wireName), current.ToDisplayString() + "." + method.Name));
            }

            var existing = dispatch is null ? null : FindHook(current, type, dispatch);
            // Metadata can omit private commands. The generated hook still identifies their declaring class.
            if (inherited is null && commands.Count == 0 && current.DeclaringSyntaxReferences.IsDefaultOrEmpty &&
                existing?.FindAttribute("System.CodeDom.Compiler.GeneratedCodeAttribute")?.ConstructorArguments
                    is { Length: 2 } arguments && arguments[0].Value is CodeWriter.GeneratorName)
                inherited = "commands from '" + current.ToDisplayString() + "'";

            if (hook is not null)
                continue;

            // A matching declaration hides more distant hooks even when it cannot be overridden.
            if (dispatch is not null && existing is not null)
            {
                bool compatible = !existing.IsStatic && existing.RefKind == dispatch.RefKind &&
                                  SymbolEqualityComparer.Default.Equals(existing.ReturnType, dispatch.ReturnType);
                if (compatible && existing.IsOverridableHook())
                    overrideModifiers = existing.OverrideAccessibility(type) + " override";

                // When a base declares a new virtual hook, the inherited InvokeCommand can call the hidden hook.
                hook = new SolverCommandHookModel(
                    InheritsInterface: false,
                    overrideModifiers ?? "new " + modifiers,
                    compatible && !existing.IsAbstract);
            }
            else if (hasCommands && !current.DeclaringSyntaxReferences.IsDefaultOrEmpty)
                generatedBase = true;
            else if (!generatedBase && current.GetMembers(SolverCommandEmitter.HookName)
                         .Any(member => member is IMethodSymbol && member.IsVisibleFromDerived(type)))
                (interveningTypes ??= []).Add(current);
        }

        // A generated base inherits the accessibility of the hook it overrides, or introduces a protected hook.
        if (generatedBase)
            hook = new SolverCommandHookModel(true, overrideModifiers ?? "protected override", true);

        if (commands.Count > 0)
            inherited = "inherited command '" + commands[0].DisplayName + "'";

        if (hook is { CallsBase: true } && inherited is not null && interveningTypes is not null)
        {
            // A nearer overload can take the base call by implicit conversion. Bind a nonconstant int because
            // default(int) also converts to byte, unlike the command id at the call site.
            var call = SyntaxFactory.ParseExpression(
                "base." + SolverCommandEmitter.HookName + "(default(int?).Value, default(global::System.ReadOnlySpan<byte>), " +
                "default(global::Numos.CoreSim.IGasRegistry), out global::System.Exception _)");
            var target = semanticModel.GetSpeculativeSymbolInfo(position, call, SpeculativeBindingOption.BindAsExpression).Symbol;
            if (target is IMethodSymbol method && interveningTypes.Contains(method.ContainingType, SymbolEqualityComparer.Default))
                hook = hook with { CallsBase = false };
        }

        return (
            hook ?? new SolverCommandHookModel(false, modifiers, false),
            commands.ToEquatableArray(),
            inherited);
    }

    private static string GetWireName(IMethodSymbol method, AttributeData command)
    {
        return command.ConstructorArguments.Length == 1
            ? command.ConstructorArguments[0].Value as string ?? ""
            : method.Name;
    }

    private static IMethodSymbol? FindHook(INamedTypeSymbol baseType, INamedTypeSymbol derived, IMethodSymbol dispatch)
    {
        foreach (var member in baseType.GetMembers(SolverCommandEmitter.HookName))
        {
            if (member is IMethodSymbol method && method.HasSameParameters(dispatch) && method.IsVisibleFromDerived(derived))
                return method;
        }

        return null;
    }

    /// <summary>
    ///     Finds the non-generic instance method <paramref name="name" /> of <paramref name="type" /> whose parameters
    ///     are by-value and of the same types as <paramref name="parameters" />, optionally after a leading
    ///     <c>AtmosWorld</c>.
    /// </summary>
    /// <returns>
    ///     <see langword="null" /> when there is no such method. Otherwise whether the method takes the world. When both
    ///     forms exist, the one with the world wins.
    /// </returns>
    /// <remarks>
    ///     An unbound quantity alias is an error type, which never equals another symbol, so error types compare by
    ///     name.
    /// </remarks>
    private static bool? FindApply(INamedTypeSymbol type, string name, ImmutableArray<IParameterSymbol> parameters)
    {
        bool? found = null;
        foreach (var member in type.GetMembers(name))
        {
            if (member is not IMethodSymbol { IsStatic: false, MethodKind: MethodKind.Ordinary, IsGenericMethod: false } apply)
                continue;

            int offset = apply.Parameters.Length - parameters.Length;
            if (offset == 1)
            {
                var world = apply.Parameters[0];
                if (world.RefKind != RefKind.None ||
                    world.Type is not INamedTypeSymbol worldType ||
                    PartialTypeModel.GetMetadataName(worldType) != WorldMetadataName)
                {
                    continue;
                }
            }
            else if (offset != 0)
            {
                continue;
            }

            bool matches = true;
            for (int index = 0; index < parameters.Length && matches; index++)
            {
                var candidate = apply.Parameters[offset + index];
                matches = candidate.RefKind == RefKind.None && SameType(candidate.Type, parameters[index].Type);
            }

            if (!matches)
                continue;

            if (offset == 1)
                return true;

            found = false;
        }

        return found;
    }

    private static bool SameType(ITypeSymbol left, ITypeSymbol right)
    {
        if (left.TypeKind == TypeKind.Error || right.TypeKind == TypeKind.Error)
            return left.ToDisplayString() == right.ToDisplayString();

        return SymbolEqualityComparer.Default.Equals(left, right);
    }

    /// <summary>
    ///     Groups the commands by class, resolves their parameter shapes, and checks the rules that span a class.
    /// </summary>
    private static GeneratorOutput<SolverCommandTypeModel> Analyze(
        ImmutableArray<SolverCommandDeclaration> declarations,
        EquatableArray<QuantityAlias> aliases)
    {
        if (declarations.IsDefaultOrEmpty)
            return GeneratorOutput<SolverCommandTypeModel>.Empty;

        var diagnostics = new List<DiagnosticInfo>();
        var types = new List<SolverCommandTypeModel>();
        foreach (IGrouping<string, SolverCommandDeclaration> type in declarations
                     .GroupBy(static declaration => declaration.Type.MetadataName, StringComparer.Ordinal)
                     .OrderBy(static group => group.Key, StringComparer.Ordinal))
        {
            SolverCommandDeclaration[] members = type
                .OrderBySource(static declaration => declaration.Location)
                .ThenBy(static declaration => declaration.DisplayName, StringComparer.Ordinal)
                .ToArray();

            var reportedTypeDiagnostics = new HashSet<(DiagnosticDescriptor, string, string)>();
            bool typeHasErrors = false;
            var valid = new List<(SolverCommandModel Command, SolverCommandDeclaration Declaration)>();
            foreach (var declaration in members)
            {
                foreach (var diagnostic in declaration.TypeDiagnostics)
                {
                    typeHasErrors = true;

                    // One report per containing type and reason, whichever command found it first.
                    if (reportedTypeDiagnostics.Add((diagnostic.Descriptor, diagnostic.Arguments[1], diagnostic.Arguments[2])))
                        diagnostics.Add(diagnostic);
                }

                diagnostics.AddRange(declaration.Diagnostics);
                if (declaration.Command is not { } command)
                    continue;

                var parameters = new List<SolverCommandParameterModel>();
                bool resolved = true;
                foreach (var parameter in declaration.Parameters)
                {
                    var shape = parameter.Parameter.Shape.Resolve(aliases);
                    if (shape.FindUnsupported() is { } unsupported)
                    {
                        diagnostics.Add(
                            DiagnosticInfo.Create(
                                SolverCommandDiagnostics.UnsupportedParameter,
                                parameter.Location,
                                parameter.Parameter.Name.TrimStart('@'),
                                declaration.DisplayName,
                                "has type '" + unsupported + "', which the state schema does not handle"));

                        resolved = false;
                        continue;
                    }

                    parameters.Add(parameter.Parameter with { Shape = shape });
                }

                if (resolved)
                    valid.Add((command with { Parameters = parameters.ToEquatableArray() }, declaration));
            }

            var duplicates = new HashSet<int>();
            for (int index = 0; index < valid.Count; index++)
            {
                int id = valid[index].Command.Id;

                // The base's dispatch already has the id, so only the derived command is dropped.
                string? clash = members[0].BaseCommands.FirstOrDefault(entry => entry.Id == id)?.DisplayName;
                for (int other = 0; other < index && clash is null; other++)
                {
                    if (valid[other].Command.Id == id)
                        clash = valid[other].Declaration.DisplayName;
                }

                if (clash is null)
                    continue;

                var declaration = valid[index].Declaration;
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        SolverCommandDiagnostics.DuplicateId,
                        declaration.Location,
                        clash,
                        declaration.DisplayName,
                        declaration.TypeDisplayName));

                duplicates.Add(id);
            }

            SolverCommandModel[] commands = valid
                .Select(static entry => entry.Command)
                .Where(command => !duplicates.Contains(command.Id))
                .ToArray();

            if (typeHasErrors || commands.Length == 0)
                continue;

            var first = members[0];
            types.Add(
                new SolverCommandTypeModel(
                    first.Type,
                    first.TypeName,
                    commands.ToEquatableArray(),
                    first.Hook));
        }

        return new GeneratorOutput<SolverCommandTypeModel>(diagnostics.ToEquatableArray(), types.ToEquatableArray());
    }
}
