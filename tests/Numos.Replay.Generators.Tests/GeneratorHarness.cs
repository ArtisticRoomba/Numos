using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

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

    public static string Generated(Compilation compilation, string hintName)
    {
        return compilation.SyntaxTrees.Single(tree => tree.FilePath.EndsWith(hintName, StringComparison.Ordinal)).ToString();
    }

    public static AdditionalText Catalog(string text)
    {
        return new InMemoryAdditionalText("Test.magnitudo", text);
    }
}
