using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Numos.API.Generators.Authoring;
using Numos.API.Generators.Solver;
using Numos.API.Generators.SolverDependency;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Tests;

/// <summary>
///     Runs an analyzer over in-memory sources compiled against the real Numos.API assemblies.
/// </summary>
internal static class AnalyzerHarness
{
    /// <summary>
    ///     Runs <see cref="SolverAuthoringAnalyzer" /> and returns its diagnostics in source order. The test fails if the
    ///     sources do not compile.
    /// </summary>
    public static ImmutableArray<Diagnostic> RunAuthoring(params string[] sources)
    {
        return Run(new SolverAuthoringAnalyzer(), [], sources);
    }

    /// <summary>
    ///     Runs <see cref="SolverAuthoringAnalyzer" /> in a compilation that leaves out the named Numos assemblies.
    /// </summary>
    public static ImmutableArray<Diagnostic> RunAuthoringWithout(
        IReadOnlyCollection<string> excludedAssemblies, params string[] sources)
    {
        return Run(new SolverAuthoringAnalyzer(), [], excludedAssemblies, sources);
    }

    public static ImmutableArray<Diagnostic> Run(
        DiagnosticAnalyzer analyzer,
        IEnumerable<MetadataReference> extraReferences, params string[] sources)
    {
        return Run(analyzer, extraReferences, [], sources);
    }

    /// <summary>
    ///     Runs the state, command, dependency, and solver generators, then runs <see cref="StateOrderAnalyzer" /> on
    ///     the result. So the compilation contains the generated code, as in a usual build. An assertion stops the test
    ///     if a generator gives a diagnostic or if the result does not compile.
    /// </summary>
    public static ImmutableArray<Diagnostic> RunStateOrder(
        IEnumerable<MetadataReference> extraReferences, params string[] sources)
    {
        var output = Generate(extraReferences, sources);
        return Analyze(output, new StateOrderAnalyzer());
    }

    /// <summary>
    ///     Runs the generators that <see cref="RunStateOrder" /> runs, and returns the compilation with their output.
    /// </summary>
    public static Compilation Generate(IEnumerable<MetadataReference> extraReferences, params string[] sources)
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = GeneratorHarness.CreateCompilation(parseOptions, extraReferences, sources);
        CSharpGeneratorDriver.Create(
                [
                    new SolverCommandGenerator().AsSourceGenerator(),
                    new StateGenerator().AsSourceGenerator(),
                    new SolverDependencyGenerator().AsSourceGenerator(),
                    new AtmosSolverGenerator().AsSourceGenerator()
                ],
                parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out ImmutableArray<Diagnostic> diagnostics);

        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        return output;
    }

    private static ImmutableArray<Diagnostic> Run(
        DiagnosticAnalyzer analyzer,
        IEnumerable<MetadataReference> extraReferences, IReadOnlyCollection<string> excludedAssemblies,
        params string[] sources)
    {
        var compilation = GeneratorHarness.CreateCompilation(
            GeneratorHarness.ParseOptions(),
            extraReferences,
            excludedAssemblies,
            sources);

        Assert.That(GeneratorHarness.Errors(compilation), Is.Empty);
        return Analyze(compilation, analyzer);
    }

    private static ImmutableArray<Diagnostic> Analyze(Compilation compilation, DiagnosticAnalyzer analyzer)
    {
        var withAnalyzers = compilation.WithAnalyzers([analyzer]);
        return
        [
            .. withAnalyzers.GetAnalyzerDiagnosticsAsync().GetAwaiter().GetResult()
                .OrderBy(static diagnostic => diagnostic.Location.SourceSpan.Start)
        ];
    }

    /// <summary>
    ///     Returns the source text each diagnostic points at.
    /// </summary>
    public static string[] Spans(IEnumerable<Diagnostic> diagnostics)
    {
        return diagnostics
            .Select(static diagnostic => diagnostic.Location.SourceTree!.GetText()
                .ToString(diagnostic.Location.SourceSpan))
            .ToArray();
    }
}