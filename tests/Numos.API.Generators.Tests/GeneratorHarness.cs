using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.ChunkData;
using Numos.API.Generators.Common;
using Numos.API.Generators.SolverDependency;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Tests;

/// <summary>
///     Runs a generator over in-memory sources compiled against the real Numos.API assemblies.
/// </summary>
internal static class GeneratorHarness
{
    public static CSharpParseOptions ParseOptions(LanguageVersion version = LanguageVersion.CSharp14)
    {
        return new CSharpParseOptions(version);
    }

    public static CSharpCompilation CreateCompilation(CSharpParseOptions parseOptions, params string[] sources)
    {
        return CreateCompilation(parseOptions, [], sources);
    }

    public static CSharpCompilation CreateCompilation(
        CSharpParseOptions parseOptions,
        IEnumerable<MetadataReference> extraReferences, params string[] sources)
    {
        return CreateCompilation(parseOptions, extraReferences, [], sources);
    }

    /// <summary>
    ///     Creates a compilation that leaves out the Numos assemblies named in <paramref name="excludedAssemblies" />.
    /// </summary>
    public static CSharpCompilation CreateCompilation(
        CSharpParseOptions parseOptions,
        IEnumerable<MetadataReference> extraReferences, IReadOnlyCollection<string> excludedAssemblies,
        params string[] sources)
    {
        IEnumerable<MetadataReference> references = RoslynTestSupport.FrameworkReferences
            .Concat(NumosReferences()
                .Where(path => !excludedAssemblies.Contains(Path.GetFileNameWithoutExtension(path)))
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)))
            .Concat(extraReferences);

        return CSharpCompilation.Create(
            "GeneratorTest_" + Guid.NewGuid().ToString("N"),
            sources.Select((source, index) =>
                CSharpSyntaxTree.ParseText(source, parseOptions, path: $"Source{index}.cs")),
            references,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
    }

    public static GeneratorRunResult Run(
        out Compilation output, out ImmutableArray<Diagnostic> diagnostics,
        LanguageVersion version = LanguageVersion.CSharp14, params string[] sources)
    {
        CSharpParseOptions parseOptions = ParseOptions(version);
        CSharpCompilation compilation = CreateCompilation(parseOptions, sources);
        GeneratorDriver driver = CreateDriver(parseOptions);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics);
        return driver.GetRunResult().Results.Single();
    }

    public static GeneratorRunResult RunDependencies(
        out Compilation output,
        out ImmutableArray<Diagnostic> diagnostics, params string[] sources)
    {
        return RunDependencies(out output, out diagnostics, [], sources);
    }

    public static GeneratorRunResult RunDependencies(
        out Compilation output,
        out ImmutableArray<Diagnostic> diagnostics, IEnumerable<MetadataReference> extraReferences,
        params string[] sources)
    {
        CSharpParseOptions parseOptions = ParseOptions();
        CSharpCompilation compilation = CreateCompilation(parseOptions, extraReferences, sources);
        GeneratorDriver driver = CreateDriver(parseOptions, generator: new SolverDependencyGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics);
        return driver.GetRunResult().Results.Single();
    }

    /// <summary>
    ///     Runs the state generator, optionally with a units catalog as an additional file.
    /// </summary>
    public static GeneratorRunResult RunState(
        out Compilation output,
        out ImmutableArray<Diagnostic> diagnostics, string? unitsCatalog, params string[] sources)
    {
        CSharpParseOptions parseOptions = ParseOptions();
        CSharpCompilation compilation = CreateCompilation(parseOptions, sources);
        ImmutableArray<AdditionalText> additionalTexts = unitsCatalog is null
            ? []
            : [new InMemoryAdditionalText("Test.magnitudo", unitsCatalog)];

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new StateGenerator().AsSourceGenerator()],
            additionalTexts,
            parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics);
        return driver.GetRunResult().Results.Single();
    }

    /// <summary>
    ///     Runs the snapshot generator together with the state generator, which has to stay out of its way.
    /// </summary>
    public static GeneratorRunResult[] RunSnapshots(
        out Compilation output, out ImmutableArray<Diagnostic> diagnostics, params string[] sources)
    {
        CSharpParseOptions parseOptions = ParseOptions();
        CSharpCompilation compilation = CreateCompilation(parseOptions, sources);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new SnapshotGenerator().AsSourceGenerator(), new StateGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics);
        return driver.GetRunResult().Results.ToArray();
    }

    /// <summary>
    ///     Runs the chunk data generator together with the state generator, which has to stay out of its way on
    ///     <c>[ChunkComponent]</c> structs.
    /// </summary>
    public static GeneratorRunResult[] RunComponents(
        out Compilation output, out ImmutableArray<Diagnostic> diagnostics,
        LanguageVersion version = LanguageVersion.CSharp14, params string[] sources)
    {
        return RunChunkData(out output, out diagnostics, null, version, sources);
    }

    /// <summary>
    ///     Runs the generators that <see cref="RunComponents" /> runs, with an optional units catalog as an additional
    ///     file. Tests use it for <c>[ChunkData]</c> properties and <c>[ChunkComponent]</c> structs with a quantity
    ///     alias.
    /// </summary>
    /// <remarks>
    ///     Magnitudo's generator does not run here, so the alias stays an unknown type in <paramref name="output" />.
    ///     A test must examine the generator diagnostics and the generated source, not the errors of the output
    ///     compilation. <c>results[0]</c> is the result of the chunk data generator.
    /// </remarks>
    public static GeneratorRunResult[] RunChunkData(
        out Compilation output, out ImmutableArray<Diagnostic> diagnostics,
        string? unitsCatalog, LanguageVersion version = LanguageVersion.CSharp14, params string[] sources)
    {
        CSharpParseOptions parseOptions = ParseOptions(version);
        CSharpCompilation compilation = CreateCompilation(parseOptions, sources);
        ImmutableArray<AdditionalText> additionalTexts = unitsCatalog is null
            ? []
            : [new InMemoryAdditionalText("Test.magnitudo", unitsCatalog)];

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new ChunkDataGenerator().AsSourceGenerator(), new StateGenerator().AsSourceGenerator()],
            additionalTexts,
            parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics);
        return driver.GetRunResult().Results.ToArray();
    }

    public static GeneratorDriver CreateDriver(
        CSharpParseOptions parseOptions, bool trackSteps = false,
        IIncrementalGenerator? generator = null)
    {
        return CSharpGeneratorDriver.Create(
            [(generator ?? new ChunkDataGenerator()).AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackSteps));
    }

    public static string GeneratedSource(GeneratorRunResult result, string hintName)
    {
        GeneratedSourceResult source = result.GeneratedSources.Single(source => source.HintName == hintName);
        return source.SourceText.ToString();
    }

    /// <summary>
    ///     Gets the run reasons of all outputs of the tracked step <paramref name="stepName" />.
    /// </summary>
    public static IncrementalStepRunReason[] StepReasons(GeneratorRunResult result, string stepName)
    {
        return result.TrackedSteps[stepName]
            .SelectMany(static run => run.Outputs)
            .Select(static output => output.Reason)
            .ToArray();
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
    ///     Gets the run reasons of every source output except diagnostic reporting.
    /// </summary>
    /// <remarks>
    ///     A reporting node reads the compilation to find each diagnostic's syntax tree, so it reruns on every edit. Only
    ///     the outputs that add sources have to stay cached.
    /// </remarks>
    public static IncrementalStepRunReason[] SourceOutputReasons(GeneratorRunResult result)
    {
        return OutputReasons(result, reporting: false);
    }

    /// <summary>
    ///     Gets the run reasons of every diagnostic reporting output.
    /// </summary>
    public static IncrementalStepRunReason[] ReportingOutputReasons(GeneratorRunResult result)
    {
        return OutputReasons(result, reporting: true);
    }

    private static IncrementalStepRunReason[] OutputReasons(GeneratorRunResult result, bool reporting)
    {
        return result.TrackedOutputSteps
            .SelectMany(static step => step.Value)
            .Where(run => run.Inputs.Any(static input => input.Source.Name == DiagnosticReporter.StepName) == reporting)
            .SelectMany(static run => run.Outputs)
            .Select(static output => output.Reason)
            .ToArray();
    }

    public static Diagnostic[] Errors(Compilation compilation)
    {
        return RoslynTestSupport.Errors(compilation);
    }

    public static string[] Ids(IEnumerable<Diagnostic> diagnostics)
    {
        return diagnostics.Select(static diagnostic => diagnostic.Id).ToArray();
    }

    private static IEnumerable<string> NumosReferences()
    {
        // The test project references Numos.API and Numos.API.Dangerous, so their closures sit next to this assembly.
        return Directory.EnumerateFiles(AppContext.BaseDirectory, "Numos.*.dll")
            .Where(static path => !Path.GetFileNameWithoutExtension(path)
                .StartsWith("Numos.API.Generators", StringComparison.Ordinal))
            .OrderBy(static path => path, StringComparer.Ordinal);
    }
}
