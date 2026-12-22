using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Numos.API.Generators.Common;

namespace Numos.Tests.Roslyn;

/// <summary>
///     Compilation plumbing shared by the generator and analyzer tests.
/// </summary>
internal static class RoslynTestSupport
{
    /// <summary>
    ///     The test host's trusted platform assemblies minus every <c>Numos.*</c> assembly, so each test decides which
    ///     Numos code, real or stand-in, its compilation sees.
    /// </summary>
    internal static readonly MetadataReference[] FrameworkReferences =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(static path => !Path.GetFileName(path).StartsWith("Numos.", StringComparison.Ordinal))
        .Distinct(StringComparer.Ordinal)
        .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path))
        .ToArray();

    internal static IncrementalStepRunReason[] StepReasons(GeneratorRunResult result, string stepName)
    {
        return result.TrackedSteps[stepName]
            .SelectMany(static run => run.Outputs)
            .Select(static output => output.Reason)
            .ToArray();
    }

    // If a Select step runs again and gives an equal value, the step after it stays cached. Only the run
    // reason of the Select step shows that its inputs changed.
    internal static IncrementalStepRunReason[] InputReasons(GeneratorRunResult result, string stepName)
    {
        return result.TrackedSteps[stepName]
            .SelectMany(static run => run.Inputs)
            .Select(static input => input.Source.Outputs[input.OutputIndex].Reason)
            .ToArray();
    }

    // A reporting node reads the compilation to find each diagnostic's syntax tree, so it reruns on every edit. Only
    // the outputs that add sources have to stay cached.
    internal static IncrementalStepRunReason[] SourceOutputReasons(GeneratorRunResult result)
    {
        return OutputReasons(result, false);
    }

    internal static IncrementalStepRunReason[] ReportingOutputReasons(GeneratorRunResult result)
    {
        return OutputReasons(result, true);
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

    internal static Diagnostic[] Errors(Compilation compilation)
    {
        return compilation.GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
    }

    /// <summary>
    ///     Emits <paramref name="compilation"/> in memory and fails the test if that does not succeed.
    /// </summary>
    internal static MetadataReference EmitToReference(Compilation compilation)
    {
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
        return MetadataReference.CreateFromImage(image.ToArray());
    }
}

internal sealed class InMemoryAdditionalText : AdditionalText
{
    private readonly SourceText _text;

    internal InMemoryAdditionalText(string path, string text)
    {
        Path = path;
        _text = SourceText.From(text);
    }

    public override string Path { get; }

    public override SourceText GetText(CancellationToken cancellationToken = default)
    {
        return _text;
    }
}
