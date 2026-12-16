using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Numos.API.Generators.Common;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Authoring;

/// <summary>
///     Reports custom solver code that compiles but breaks replay or a tick without an error.
/// </summary>
/// <remarks>
///     <para>
///         A solver lambda is a lambda or anonymous method passed directly as the <c>solver</c> argument of the
///         delegate <c>AtmosWorldSolverPipeline.Register</c> overload. A delegate held in a variable or a method group
///         is not a solver lambda. Solver code is a solver lambda, including the lambdas nested in it, or any member
///         of a type that implements <c>IAtmosWorldSolver</c>. The checks do not follow calls into other types.
///     </para>
///     <para>
///         The analyzer also reports a call to <c>AtmosDangerousApi.GetChunkField</c> from host code. An
///         <c>Apply{Name}</c> method of a <c>[SolverCommand]</c> in the same class is solver code for that check,
///         because replay runs it again.
///     </para>
///     <para>
///         The analyzer registers nothing in a compilation that cannot see <c>Numos.API.AtmosWorldSolverPipeline</c>,
///         and skips the Dangerous check when <c>Numos.API.Dangerous</c> is not referenced.
///     </para>
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class SolverAuthoringAnalyzer : DiagnosticAnalyzer
{
    private const string PipelineMetadataName = "Numos.API.AtmosWorldSolverPipeline";
    private const string SolverDelegateMetadataName = "Numos.API.AtmosWorldSolver";
    private const string WorldSolverMetadataName = "Numos.API.IAtmosWorldSolver";
    private const string ContextMetadataName = "Numos.API.AtmosWorldSolverContext";
    private const string SolverAttributeMetadataName = "Numos.API.AtmosSolverAttribute";
    private const string SelectorAttributeMetadataName = "Numos.API.SolverNeighborSelectorAttribute";
    private const string DangerousApiMetadataName = "Numos.API.Dangerous.AtmosDangerousApi";

    private static readonly string[] ViewMetadataNames =
    [
        ContextMetadataName,
        "Numos.API.AtmosSolverChunk",
        "Numos.API.AtmosSolverChunks",
        "Numos.API.AtmosSolverGasMixtures",
        "Numos.API.AtmosSolverGasMixturePage",
    ];

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [
        SolverAuthoringDiagnostics.CapturedVariableWritten,
        SolverAuthoringDiagnostics.TopologyWithoutNeighbors,
        SolverAuthoringDiagnostics.NondeterministicApi,
        SolverAuthoringDiagnostics.ViewStoredInMember,
        SolverAuthoringDiagnostics.DangerousAccessOutsideSolver,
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

            start.RegisterOperationAction(symbols.AnalyzeRegister, OperationKind.Invocation);
            start.RegisterOperationAction(symbols.AnalyzeClassTopology, OperationKind.PropertyReference);
            start.RegisterOperationAction(
                symbols.AnalyzeNondeterminism,
                OperationKind.Invocation,
                OperationKind.ObjectCreation,
                OperationKind.PropertyReference,
                OperationKind.MethodReference);

            start.RegisterSymbolAction(symbols.AnalyzeMember, SymbolKind.Field, SymbolKind.Property);
            if (symbols.HasDangerousApi)
                start.RegisterOperationAction(symbols.AnalyzeDangerousAccess, OperationKind.Invocation);
        });
    }

    private sealed class Symbols
    {
        private readonly INamedTypeSymbol? _commandAttribute;
        private readonly INamedTypeSymbol? _dangerousApi;
        private readonly INamedTypeSymbol? _dateTime;
        private readonly INamedTypeSymbol? _dateTimeOffset;
        private readonly INamedTypeSymbol? _environment;
        private readonly INamedTypeSymbol? _guid;
        private readonly INamedTypeSymbol? _hashCode;
        private readonly IParameterSymbol? _neighborsParameter;
        private readonly INamedTypeSymbol? _random;
        private readonly IMethodSymbol _register;
        private readonly INamedTypeSymbol? _selectorAttribute;
        private readonly INamedTypeSymbol? _solverAttribute;
        private readonly IParameterSymbol _solverParameter;
        private readonly INamedTypeSymbol _string;
        private readonly IPropertySymbol? _topology;
        private readonly ImmutableArray<INamedTypeSymbol> _views;
        private readonly INamedTypeSymbol? _worldSolver;

        private Symbols(Compilation compilation, IMethodSymbol register, IParameterSymbol solverParameter)
        {
            _register = register;
            _solverParameter = solverParameter;
            _neighborsParameter = register.Parameters.FirstOrDefault(static parameter => parameter.Name == "neighbors");
            INamedTypeSymbol? context = compilation.GetTypeByMetadataName(ContextMetadataName);
            _topology = context?.GetMembers("Topology").OfType<IPropertySymbol>().FirstOrDefault();
            _worldSolver = compilation.GetTypeByMetadataName(WorldSolverMetadataName);
            _solverAttribute = compilation.GetTypeByMetadataName(SolverAttributeMetadataName);
            _selectorAttribute = compilation.GetTypeByMetadataName(SelectorAttributeMetadataName);
            _commandAttribute = compilation.GetTypeByMetadataName(SolverCommandGenerator.AttributeMetadataName);
            _dangerousApi = compilation.GetTypeByMetadataName(DangerousApiMetadataName);
            _views = [.. ViewMetadataNames.Select(compilation.GetTypeByMetadataName).OfType<INamedTypeSymbol>()];
            _random = compilation.GetTypeByMetadataName("System.Random");
            _guid = compilation.GetTypeByMetadataName("System.Guid");
            _dateTime = compilation.GetTypeByMetadataName("System.DateTime");
            _dateTimeOffset = compilation.GetTypeByMetadataName("System.DateTimeOffset");
            _environment = compilation.GetTypeByMetadataName("System.Environment");
            _hashCode = compilation.GetTypeByMetadataName("System.HashCode");
            _string = compilation.GetSpecialType(SpecialType.System_String);
        }

        public bool HasDangerousApi => _dangerousApi is not null;

        public static Symbols? Create(Compilation compilation)
        {
            INamedTypeSymbol? pipeline = compilation.GetTypeByMetadataName(PipelineMetadataName);
            INamedTypeSymbol? solverDelegate = compilation.GetTypeByMetadataName(SolverDelegateMetadataName);
            if (pipeline is null || solverDelegate is null)
                return null;

            foreach (IMethodSymbol method in pipeline.GetMembers("Register").OfType<IMethodSymbol>())
            {
                IParameterSymbol? solver = method.Parameters.FirstOrDefault(static parameter => parameter.Name == "solver");
                if (solver is not null && SymbolEqualityComparer.Default.Equals(solver.Type, solverDelegate))
                    return new Symbols(compilation, method, solver);
            }

            return null;
        }

        public void AnalyzeRegister(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            if (!SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.OriginalDefinition, _register))
                return;

            IAnonymousFunctionOperation? lambda = null;
            IArgumentOperation? neighbors = null;
            foreach (IArgumentOperation argument in invocation.Arguments)
            {
                if (argument.Parameter is not { } parameter)
                    continue;

                if (parameter.Ordinal == _solverParameter.Ordinal)
                    lambda = AsLambda(argument.Value);
                else if (_neighborsParameter is not null && parameter.Ordinal == _neighborsParameter.Ordinal)
                    neighbors = argument;
            }

            if (lambda is null)
                return;

            ReportCapturedWrites(context, lambda);

            if (_topology is not null && PassesNoNeighbors(neighbors))
            {
                foreach (IOperation operation in lambda.Body.Descendants())
                {
                    if (operation is IPropertyReferenceOperation reference &&
                        SymbolEqualityComparer.Default.Equals(reference.Property.OriginalDefinition, _topology))
                    {
                        context.ReportDiagnostic(
                            Diagnostic.Create(
                                SolverAuthoringDiagnostics.TopologyWithoutNeighbors,
                                reference.Syntax.GetLocation(),
                                "lambda",
                                "its Register call passes no neighbors",
                                "pass an AtmosNeighborSelection as the neighbors argument"));
                    }
                }
            }
        }

        /// <summary>
        ///     Reports a <c>Topology</c> read in a member of an <c>[AtmosSolver]</c> class that declares no neighbors.
        /// </summary>
        /// <remarks>
        ///     Only the class's own members count. A nested type has its own declaration, or none.
        /// </remarks>
        public void AnalyzeClassTopology(OperationAnalysisContext context)
        {
            var reference = (IPropertyReferenceOperation)context.Operation;
            if (_topology is null ||
                _solverAttribute is null ||
                !SymbolEqualityComparer.Default.Equals(reference.Property.OriginalDefinition, _topology) ||
                context.ContainingSymbol.ContainingType is not { } type ||
                type.FindAttribute(_solverAttribute) is not { } attribute)
            {
                return;
            }

            if (attribute.TryGetNamed("Neighbors", out TypedConstant neighbors) && neighbors.Value is byte mode && mode != 0)
                return;

            // A solver lambda registered from inside the class has its own neighbors, checked in AnalyzeRegister.
            for (IOperation? current = reference.Parent; current is not null; current = current.Parent)
            {
                if (current is IAnonymousFunctionOperation lambda && IsSolverLambda(lambda))
                    return;
            }

            if (_selectorAttribute is not null)
            {
                foreach (ISymbol member in type.GetMembers())
                {
                    if (member is IMethodSymbol && member.HasAttribute(_selectorAttribute))
                        return;
                }
            }

            context.ReportDiagnostic(
                Diagnostic.Create(
                    SolverAuthoringDiagnostics.TopologyWithoutNeighbors,
                    reference.Syntax.GetLocation(),
                    "class '" + type.Name + "'",
                    "its [AtmosSolver] attribute sets no Neighbors and it has no [SolverNeighborSelector] method",
                    "set Neighbors or add a selector method"));
        }

        public void AnalyzeNondeterminism(OperationAnalysisContext context)
        {
            string? display = context.Operation switch
            {
                IInvocationOperation invocation => DescribeMethod(invocation.TargetMethod),
                IMethodReferenceOperation reference => DescribeMethod(reference.Method),
                IObjectCreationOperation creation => DescribeCreation(creation.Type),
                IPropertyReferenceOperation reference => DescribeProperty(reference.Property),
                _ => null,
            };

            if (display is null || !IsInSolverCode(context.Operation, context.ContainingSymbol))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    SolverAuthoringDiagnostics.NondeterministicApi,
                    context.Operation.Syntax.GetLocation(),
                    display));
        }

        public void AnalyzeMember(SymbolAnalysisContext context)
        {
            ITypeSymbol type;
            switch (context.Symbol)
            {
                case IFieldSymbol { IsImplicitlyDeclared: false } field:
                    type = field.Type;
                    break;
                case IPropertySymbol property:
                    type = property.Type;
                    break;
                default:
                    return;
            }

            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                type = nullable.TypeArguments[0];

            if (!_views.Contains(type, SymbolEqualityComparer.Default) || context.Symbol.Locations.IsDefaultOrEmpty)
                return;

            // A ref struct cannot stay after the callback that made it is completed. A struct instance field stays
            // only while its owner stays, and a per-call action keeps a view that way.
            // A class field or a static field can stay after the tick.
            if (context.Symbol.ContainingType is { IsRefLikeType: true } ||
                context.Symbol is { IsStatic: false, ContainingType.TypeKind: TypeKind.Struct })
                return;

            if (context.Symbol is IPropertySymbol stored && !stored.ContainingType.HasBackingField(stored))
                return;

            context.ReportDiagnostic(
                Diagnostic.Create(
                    SolverAuthoringDiagnostics.ViewStoredInMember,
                    context.Symbol.Locations[0],
                    context.Symbol.Name,
                    type.Name));
        }

        /// <summary>
        ///     Reports a call to <c>AtmosDangerousApi.GetChunkField</c> from code that is not solver code.
        /// </summary>
        /// <remarks>
        ///     Replay re-runs solver code, so a deterministic write there lands again. A host write does not.
        /// </remarks>
        public void AnalyzeDangerousAccess(OperationAnalysisContext context)
        {
            var invocation = (IInvocationOperation)context.Operation;
            IMethodSymbol method = invocation.TargetMethod;
            if (method.Name != "GetChunkField" ||
                !SymbolEqualityComparer.Default.Equals(method.ContainingType, _dangerousApi) ||
                IsInSolverCode(invocation, context.ContainingSymbol) ||
                IsCommandApply(context.ContainingSymbol))
            {
                return;
            }

            Location location = invocation.Syntax is InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax access,
            }
                ? access.Name.GetLocation()
                : invocation.Syntax.GetLocation();

            context.ReportDiagnostic(
                Diagnostic.Create(
                    SolverAuthoringDiagnostics.DangerousAccessOutsideSolver,
                    location,
                    method.Name));
        }

        /// <summary>
        ///     Is <paramref name="symbol" /> an <c>Apply{Name}</c> method for a <c>[SolverCommand]</c> method
        ///     <c>Name</c> of the same class?
        /// </summary>
        private bool IsCommandApply(ISymbol symbol)
        {
            if (_commandAttribute is null ||
                symbol is not IMethodSymbol { ContainingType: { } type } method ||
                !SolverCommandGenerator.TryGetCommandName(method, out string command))
            {
                return false;
            }

            foreach (ISymbol member in type.GetMembers(command))
            {
                if (member is IMethodSymbol && member.HasAttribute(_commandAttribute))
                    return true;
            }

            return false;
        }

        private static void ReportCapturedWrites(OperationAnalysisContext context, IAnonymousFunctionOperation lambda)
        {
            if (lambda.Syntax is not AnonymousFunctionExpressionSyntax syntax || lambda.SemanticModel is not { } model)
                return;

            DataFlowAnalysis? flow = model.AnalyzeDataFlow(syntax);
            if (flow is null || !flow.Succeeded)
                return;

            var written = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (ISymbol symbol in flow.WrittenInside)
            {
                // The lambda's own parameters and locals, including ones a nested lambda captures, are per-call.
                if (flow.Captured.Contains(symbol, SymbolEqualityComparer.Default) &&
                    !IsDeclaredInside(symbol, syntax))
                {
                    written.Add(symbol);
                }
            }

            if (written.Count == 0)
                return;

            foreach (IOperation operation in lambda.Body.Descendants())
            {
                ISymbol? target = operation switch
                {
                    ILocalReferenceOperation local => local.Local,
                    IParameterReferenceOperation parameter => parameter.Parameter,
                    _ => null,
                };

                if (target is not null && written.Contains(target) && IsWrite(operation))
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            SolverAuthoringDiagnostics.CapturedVariableWritten,
                            operation.Syntax.GetLocation(),
                            target.Name));
                }
            }
        }

        private static bool IsDeclaredInside(ISymbol symbol, SyntaxNode lambda)
        {
            foreach (SyntaxReference reference in symbol.DeclaringSyntaxReferences)
            {
                if (reference.SyntaxTree == lambda.SyntaxTree && lambda.Span.Contains(reference.Span))
                    return true;
            }

            return false;
        }

        private static bool IsWrite(IOperation reference)
        {
            IOperation? parent = reference.Parent;
            switch (parent)
            {
                case IAssignmentOperation assignment when assignment.Target == reference:
                case IIncrementOrDecrementOperation:
                    return true;
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out }:
                    return true;
            }

            // A deconstruction writes every variable in its target tuple, however deeply nested.
            IOperation current = reference;
            while (parent is ITupleOperation)
            {
                current = parent;
                parent = parent.Parent;
            }

            return current != reference &&
                   parent is IDeconstructionAssignmentOperation deconstruction &&
                   deconstruction.Target == current;
        }

        private static bool PassesNoNeighbors(IArgumentOperation? neighbors)
        {
            if (neighbors is null || neighbors.ArgumentKind == ArgumentKind.DefaultValue)
                return true;

            return neighbors.Value.SkipConversions() is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } };
        }

        private static IAnonymousFunctionOperation? AsLambda(IOperation value)
        {
            return value.SkipConversions() is IDelegateCreationOperation { Target: IAnonymousFunctionOperation lambda }
                ? lambda
                : null;
        }

        private bool IsInSolverCode(IOperation operation, ISymbol containingSymbol)
        {
            if (_worldSolver is not null &&
                containingSymbol.ContainingType is { } type &&
                type.AllInterfaces.Contains(_worldSolver, SymbolEqualityComparer.Default))
            {
                return true;
            }

            for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
            {
                if (current is IAnonymousFunctionOperation lambda && IsSolverLambda(lambda))
                    return true;
            }

            return false;
        }

        private bool IsSolverLambda(IAnonymousFunctionOperation lambda)
        {
            if (lambda.Parent is not IDelegateCreationOperation creation)
                return false;

            return creation.WithParentConversions().Parent is IArgumentOperation { Parameter: { } parameter } argument &&
                   parameter.Ordinal == _solverParameter.Ordinal &&
                   argument.Parent is IInvocationOperation invocation &&
                   SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.OriginalDefinition, _register);
        }

        private string? DescribeMethod(IMethodSymbol method)
        {
            INamedTypeSymbol type = method.ContainingType;
            bool banned = (type.Is(_guid) && method.Name == "NewGuid") ||
                          type.Is(_hashCode) ||
                          (type.Is(_string) && method.Name == "GetHashCode");

            return banned ? type.Display() + "." + method.Name : null;
        }

        private string? DescribeCreation(ITypeSymbol? type)
        {
            return type is not null && (type.Is(_random) || type.Is(_hashCode))
                ? "new " + type.Display() + "(...)"
                : null;
        }

        private string? DescribeProperty(IPropertySymbol property)
        {
            INamedTypeSymbol type = property.ContainingType;
            bool banned = property.Name switch
            {
                "Shared" => type.Is(_random),
                "Now" or "UtcNow" => type.Is(_dateTime) || type.Is(_dateTimeOffset),
                "Today" => type.Is(_dateTime),
                "TickCount" or "TickCount64" => type.Is(_environment),
                _ => type.Is(_hashCode),
            };

            return banned ? type.Display() + "." + property.Name : null;
        }
    }
}