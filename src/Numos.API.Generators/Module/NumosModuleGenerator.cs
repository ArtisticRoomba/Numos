using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.Module;

/// <summary>
///     Emits <c>NumosModule.EnsureRegistered()</c>, the call that makes the module initializer of an assembly run.
///     The generator emits it one time for each assembly that has chunk fields, solver configurations,
///     <c>[AtmosSolver]</c> classes, <c>[SimulationComponent]</c> classes, or <c>[GasComponent]</c> structs to
///     register.
/// </summary>
/// <remarks>
///     <para>
///         The chunk component, state, and solver generators each emit their own module initializer, and none of them
///         can see the others' output. This generator examines the assembly for registrations on its own, so it
///         emits the type only one time.
///     </para>
///     <para>
///         This test is less strict than the tests of the generators. A <c>[ChunkComponent]</c> struct is a
///         registration also when the chunk component generator rejects it. A <c>[NumosSerialize]</c> member is a
///         registration when the type that contains it implements <c>IAtmosSolverConfiguration</c>, also without a
///         constant key. An <c>[AtmosSolver]</c> or <c>[SimulationComponent]</c> class, or a
///         <c>[GasComponent]</c> struct, is a registration also when its generator rejects it. In those conditions,
///         the type is there and does nothing, and a diagnostic shows the cause.
///     </para>
///     <para>
///         The assembly that declares <c>IAtmosSolverConfiguration</c> gets no type, because any load path already runs
///         code in it.
///     </para>
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class NumosModuleGenerator : IIncrementalGenerator
{
    internal const string HintName = "NumosModule.g.cs";
    internal const string TypeName = "NumosModule";
    internal const string FallbackNamespace = "NumosGenerated";
    internal const string NamespaceStepName = "NumosModuleNamespace";

    private const string ChunkComponentMetadataName = "Numos.API.ChunkComponentAttribute";
    private const string SolverMetadataName = "Numos.API.AtmosSolverAttribute";
    private const string SimulationComponentMetadataName = "Numos.API.SimulationComponentAttribute";
    private const string GasComponentMetadataName = "Numos.CoreSim.State.GasComponentAttribute";
    private const string SerializeMetadataName = "Numos.CoreSim.State.NumosSerializeAttribute";
    private const string SolverConfigurationMetadataName = "Numos.CoreSim.IAtmosSolverConfiguration";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValueProvider<bool> hasRegistrations = Or(
            AnyMarked(context, ChunkComponentMetadataName, static node => node is TypeDeclarationSyntax),
            AnyMarked(
                context,
                SerializeMetadataName,
                static node => node is FieldDeclarationSyntax or PropertyDeclarationSyntax or ParameterSyntax,
                IsInSolverConfiguration),
            AnyMarked(context, SolverMetadataName, static node => node is ClassDeclarationSyntax or RecordDeclarationSyntax),
            AnyMarked(
                context,
                SimulationComponentMetadataName,
                static node => node is ClassDeclarationSyntax or RecordDeclarationSyntax),
            AnyMarked(
                context,
                GasComponentMetadataName,
                static node => node is StructDeclarationSyntax or RecordDeclarationSyntax));

        // Runs on every compilation change, but only the namespace flows on, so the output is cached through that.
        IncrementalValueProvider<string?> moduleNamespace = context.CompilationProvider
            .Select(static (compilation, _) => GetNamespace(compilation))
            .WithTrackingName(NamespaceStepName);

        IncrementalValueProvider<string?> target = hasRegistrations
            .Combine(moduleNamespace)
            .Select(static (input, _) => input.Left ? input.Right : null);

        context.RegisterSourceOutput(
            target,
            static (production, @namespace) =>
            {
                if (@namespace is not null)
                    production.AddSource(HintName, Emit(@namespace));
            });
    }

    /// <summary>
    ///     Gets <see langword="true" /> if a declaration that <paramref name="predicate" /> accepts has the attribute.
    ///     When the caller gives <paramref name="counts" />, it must also accept the declared symbol.
    /// </summary>
    private static IncrementalValueProvider<bool> AnyMarked(
        IncrementalGeneratorInitializationContext context,
        string metadataName,
        Func<SyntaxNode, bool> predicate,
        Func<ISymbol, bool>? counts = null)
    {
        return context.SyntaxProvider
            .ForAttributeWithMetadataName(
                metadataName,
                (node, _) => predicate(node),
                (attributeContext, _) => counts?.Invoke(attributeContext.TargetSymbol) ?? true)
            .Collect()
            .Select(static (matches, _) => matches.Contains(true));
    }

    private static IncrementalValueProvider<bool> Or(params IncrementalValueProvider<bool>[] providers)
    {
        IncrementalValueProvider<bool> result = providers[0];
        for (int index = 1; index < providers.Length; index++)
            result = result.Combine(providers[index]).Select(static (pair, _) => pair.Left || pair.Right);

        return result;
    }

    private static bool IsInSolverConfiguration(ISymbol target)
    {
        INamedTypeSymbol? type = target switch
        {
            IParameterSymbol parameter => parameter.ContainingSymbol?.ContainingType,
            _ => target.ContainingType,
        };

        return type is not null && type.Implements(SolverConfigurationMetadataName);
    }

    /// <summary>
    ///     Gets the namespace to emit into, or null when the assembly defines the contract or already declares its own
    ///     <c>NumosModule</c> there.
    /// </summary>
    private static string? GetNamespace(Compilation compilation)
    {
        if (compilation.Assembly.GetTypeByMetadataName(SolverConfigurationMetadataName) is not null)
            return null;

        string name = SanitizeNamespace(compilation.AssemblyName);
        string metadataName = name.Replace("@", "") + "." + TypeName;
        return compilation.Assembly.GetTypeByMetadataName(metadataName) is null ? name : null;
    }

    /// <summary>
    ///     Turns an assembly name into a namespace. Each dot-separated part becomes an identifier, and an empty name
    ///     becomes <see cref="FallbackNamespace" />.
    /// </summary>
    /// <param name="assemblyName">The assembly name, or null.</param>
    internal static string SanitizeNamespace(string? assemblyName)
    {
        var parts = new List<string>();
        foreach (string part in (assemblyName ?? "").Split('.'))
        {
            if (part.Length == 0)
                continue;

            var builder = new StringBuilder(part.Length + 1);
            if (!SyntaxFacts.IsIdentifierStartCharacter(part[0]))
                builder.Append('_');

            foreach (char character in part)
                builder.Append(SyntaxFacts.IsIdentifierPartCharacter(character) ? character : '_');

            string identifier = builder.ToString();
            parts.Add(SyntaxFacts.GetKeywordKind(identifier) != SyntaxKind.None ? "@" + identifier : identifier);
        }

        return parts.Count == 0 ? FallbackNamespace : string.Join(".", parts);
    }

    private static string Emit(string @namespace)
    {
        var writer = new CodeWriter();
        writer.Header();
        writer.Line("namespace " + @namespace);
        writer.Open();
        writer.Line("/// <summary>");
        writer.Line(
            "/// Forces this assembly's Numos registrations (chunk fields, solver configurations, solvers, simulation " +
            "components, and gas components) to run.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("public static class " + TypeName);
        writer.Open();
        writer.Line("/// <summary>");
        writer.Line("/// Does nothing by itself. Calling it runs the assembly's module initializer if it has not run yet.");
        writer.Line("/// </summary>");
        writer.Line("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
        writer.Line("public static void EnsureRegistered()");
        writer.Open();
        writer.Close();
        writer.Close();
        writer.Close();
        return writer.ToString();
    }
}
