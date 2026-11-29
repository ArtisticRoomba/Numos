using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.Common;

namespace Numos.Replay.Generators.Tests;

/// <summary>
///     Runs a replay generator over in-memory sources that stand in for Numos.CoreSim or Numos.API.
/// </summary>
internal static class GeneratorHarness
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    public static CSharpCompilation CreateCompilation(
        string assemblyName, IEnumerable<MetadataReference> references,
        params string[] sources)
    {
        return CSharpCompilation.Create(
            assemblyName,
            sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, ParseOptions, path: $"Source{index}.cs")),
            RoslynTestSupport.FrameworkReferences.Concat(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    public static Compilation Run(
        IIncrementalGenerator generator, CSharpCompilation compilation,
        out ImmutableArray<Diagnostic> diagnostics, params AdditionalText[] additionalTexts)
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()],
            additionalTexts,
            ParseOptions);

        driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out diagnostics);
        return output;
    }

    public static Compilation Run(
        IIncrementalGenerator generator, out ImmutableArray<Diagnostic> diagnostics,
        params string[] sources)
    {
        return Run(generator, CreateCompilation("ReplayGeneratorTest", [], sources), out diagnostics);
    }

    /// <summary>
    ///     Makes a driver that records each step, for tests that run the driver two times and compare the step reasons.
    /// </summary>
    public static GeneratorDriver CreateTrackingDriver(IIncrementalGenerator generator)
    {
        return CSharpGeneratorDriver.Create(
            [generator.AsSourceGenerator()],
            parseOptions: ParseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));
    }

    /// <summary>
    ///     Parses <paramref name="source" /> with the parse options that <see cref="CreateCompilation" /> uses.
    /// </summary>
    public static SyntaxTree ParseText(string source, string path)
    {
        return CSharpSyntaxTree.ParseText(source, ParseOptions, path: path);
    }

    /// <summary>
    ///     Gets the run reasons of the outputs that are inputs to the tracked step <paramref name="stepName" />.
    /// </summary>
    /// <remarks>
    ///     If a <c>Select</c> step runs again and gives an equal value, the step after it stays cached. Only the run
    ///     reason of the <c>Select</c> step shows that its inputs changed.
    /// </remarks>
    public static IncrementalStepRunReason[] InputReasons(GeneratorRunResult result, string stepName)
    {
        return result.TrackedSteps[stepName]
            .SelectMany(static run => run.Inputs)
            .Select(static input => input.Source.Outputs[input.OutputIndex].Reason)
            .ToArray();
    }

    /// <summary>
    ///     Gets the run reasons of all source outputs, but not of the diagnostic reporter.
    /// </summary>
    /// <remarks>
    ///     The reporter node reads the compilation to find the syntax tree of each diagnostic, so it runs again after
    ///     each edit.
    /// </remarks>
    public static IncrementalStepRunReason[] SourceOutputReasons(GeneratorRunResult result)
    {
        return result.TrackedOutputSteps
            .SelectMany(static step => step.Value)
            .Where(static run => run.Inputs.All(static input => input.Source.Name != DiagnosticReporter.StepName))
            .SelectMany(static run => run.Outputs)
            .Select(static output => output.Reason)
            .ToArray();
    }

    public static string Generated(Compilation compilation, string hintName)
    {
        return compilation.SyntaxTrees.Single(tree => tree.FilePath.EndsWith(hintName, StringComparison.Ordinal)).ToString();
    }

    public static AdditionalText Catalog(string text)
    {
        return new InMemoryAdditionalText("Test.magnitudo", text);
    }
}