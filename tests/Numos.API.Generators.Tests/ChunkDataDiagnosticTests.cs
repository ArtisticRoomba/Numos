using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Numos.API.Generators.Tests;

[TestFixture]
public sealed class ChunkDataDiagnosticTests
{
    private const string KelvinCatalog = "temperature | Kelvin | global::System.Single | temperature=1";
    private const string PascalCatalog = "pressure | Pascal | global::System.Single | pressure=1";

    [TestCase("public static Numos.API.ChunkField<float> Value { get; } = null!;")]
    [TestCase("public static partial Numos.API.ChunkField<float> Value { get; set; }")]
    public void NotAPartialGetOnlyDefinition_Reports001(string declaration)
    {
        AssertReports("NUMOSCHUNK001", DiagnosticSeverity.Error, Wrap(declaration));
    }

    [Test]
    public void AlreadyImplemented_Reports001()
    {
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData(Transient = true)]
                                  public static partial Numos.API.ChunkField<float> Value { get; }

                                  public static partial Numos.API.ChunkField<float> Value =>
                                      Numos.API.ChunkField<float>.Register("value");
                              }
                              """;

        AssertReports("NUMOSCHUNK001", DiagnosticSeverity.Error, source);
    }

    [Test]
    public void InstanceProperty_Reports002()
    {
        const string source = """
                              public partial class Data
                              {
                                  [Numos.API.ChunkData(Transient = true)]
                                  public partial Numos.API.ChunkField<float> Value { get; }
                              }
                              """;

        AssertReports("NUMOSCHUNK002", DiagnosticSeverity.Error, source);
    }

    [Test]
    public void WrongPropertyType_Reports003()
    {
        AssertReports(
            "NUMOSCHUNK003",
            DiagnosticSeverity.Error,
            Wrap("public static partial int Value { get; }"));
    }

    [Test]
    public void ContainingTypeNotPartial_Reports004()
    {
        const string source = """
                              public static class Outer
                              {
                                  public static partial class Inner
                                  {
                                      [Numos.API.ChunkData(Transient = true)]
                                      public static partial Numos.API.ChunkField<float> Value { get; }
                                  }
                              }
                              """;

        Diagnostic diagnostic = AssertReports("NUMOSCHUNK004", DiagnosticSeverity.Error, source);
        Assert.That(diagnostic.GetMessage(), Does.Contain("'Outer'"));
    }

    [Test]
    public void GenericContainingType_Reports005()
    {
        const string source = """
                              public static partial class Data<T>
                              {
                                  [Numos.API.ChunkData(Transient = true)]
                                  public static partial Numos.API.ChunkField<float> Value { get; }
                              }
                              """;

        AssertReports("NUMOSCHUNK005", DiagnosticSeverity.Error, source);
    }

    [TestCase("\"\"")]
    [TestCase("\"   \"")]
    [TestCase("null!")]
    public void BlankKey_Reports006(string key)
    {
        AssertReports(
            "NUMOSCHUNK006",
            DiagnosticSeverity.Error,
            Wrap(
                $"[Numos.API.ChunkData({key})] public static partial Numos.API.ChunkField<float> Value {{ get; }}",
                attribute: false));
    }

    [Test]
    public void SavedFieldWithoutKey_Reports007()
    {
        AssertReports(
            "NUMOSCHUNK007",
            DiagnosticSeverity.Error,
            Wrap(
                "[Numos.API.ChunkData] public static partial Numos.API.ChunkField<float> Value { get; }",
                attribute: false));
    }

    [Test]
    public void SavedFieldWithManagedElement_Reports008()
    {
        AssertReports(
            "NUMOSCHUNK008",
            DiagnosticSeverity.Error,
            Wrap(
                "[Numos.API.ChunkData(\"tests/managed\")] " +
                "public static partial Numos.API.ChunkField<string> Value { get; }",
                attribute: false));
    }

    [Test]
    public void TransientManagedElement_IsAllowed()
    {
        GeneratorHarness.Run(
            out Compilation output,
            out var diagnostics,
            sources: Wrap("public static partial Numos.API.ChunkField<string?> Value { get; }"));

        Assert.That(diagnostics, Is.Empty);
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void SavedFieldWithStructElement_Reports016AndStillGenerates()
    {
        GeneratorRunResult result = GeneratorHarness.Run(
            out Compilation output,
            out var diagnostics,
            sources: Wrap(
                "[Numos.API.ChunkData(\"tests/struct\")] " +
                "public static partial Numos.API.ChunkField<System.Numerics.Vector2> Value { get; }",
                attribute: false));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK016" }));
        Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("Data.Value").And.Contain("System.Numerics.Vector2"));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
        Assert.That(GeneratorHarness.GeneratedSource(result, "Data.ChunkData.g.cs"), Does.Contain("Value =>"));
    }

    [TestCase("char")]
    [TestCase("decimal")]
    [TestCase("float?")]
    [TestCase("System.DateTime")]
    public void SavedFieldWithOtherUnmanagedElement_Reports016(string element)
    {
        AssertReports(
            "NUMOSCHUNK016",
            DiagnosticSeverity.Warning,
            Wrap(
                "[Numos.API.ChunkData(\"tests/unmanaged\")] " +
                $"public static partial Numos.API.ChunkField<{element}> Value {{ get; }}",
                attribute: false));
    }

    [TestCase("bool")]
    [TestCase("byte")]
    [TestCase("sbyte")]
    [TestCase("short")]
    [TestCase("ushort")]
    [TestCase("int")]
    [TestCase("uint")]
    [TestCase("long")]
    [TestCase("ulong")]
    [TestCase("System.Half")]
    [TestCase("float")]
    [TestCase("double")]
    [TestCase("Flags")]
    [TestCase("Wide")]
    public void SavedFieldWithPortableElement_ReportsNothing(string element)
    {
        const string types = """
                             public enum Flags : byte { None }
                             public enum Wide : ulong { None }
                             """;

        GeneratorHarness.Run(
            out Compilation output,
            out var diagnostics,
            sources:
            [
                types,
                .. Wrap(
                    "[Numos.API.ChunkData(\"tests/portable\")] " +
                    $"public static partial Numos.API.ChunkField<{element}> Value {{ get; }}",
                    attribute: false),
            ]);

        Assert.That(diagnostics, Is.Empty);
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [TestCase(null)]
    [TestCase(PascalCatalog)]
    public void SavedFieldWithAliasMissingFromCatalog_ReportsOnly008(string? catalog)
    {
        // In a project that owns a units catalog, an alias such as Kelvin is an error type when the generator runs.
        // An alias that the catalog does not have stays an unknown type, so it causes 008 and not 016.
        GeneratorHarness.RunChunkData(
            out _,
            out var diagnostics,
            catalog,
            sources: Wrap(
                "[Numos.API.ChunkData(\"tests/alias\")] " +
                "public static partial Numos.API.ChunkField<Kelvin> Value { get; }",
                attribute: false));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK008" }));
    }

    [Test]
    public void SavedFieldWithAliasInCatalog_ReportsNothingAndKeepsTheAlias()
    {
        GeneratorRunResult[] results = GeneratorHarness.RunChunkData(
            out _,
            out var diagnostics,
            KelvinCatalog,
            sources: Wrap(
                "[Numos.API.ChunkData(\"tests/alias\")] " +
                "public static partial Numos.API.ChunkField<Kelvin> Value { get; }",
                attribute: false));

        Assert.That(diagnostics, Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(results[0], "Data.ChunkData.g.cs");
        Assert.That(
            generated,
            Does.Contain("global::Numos.API.ChunkField<Kelvin>.Register(\"tests/alias\", rollback: true, length: null);"));
    }

    [Test]
    public void AliasAndPrimitiveUnderOneKey_AreIdenticalDeclarations()
    {
        // With the catalog, Kelvin is a float, so the second declaration agrees with the first and is not an error.
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData("tests/shared-alias", AccessorName = "A")]
                                  public static partial Numos.API.ChunkField<Kelvin> First { get; }
                              }

                              public static partial class Other
                              {
                                  [Numos.API.ChunkData("tests/shared-alias", AccessorName = "B")]
                                  public static partial Numos.API.ChunkField<float> Second { get; }
                              }
                              """;

        GeneratorHarness.RunChunkData(out _, out var diagnostics, KelvinCatalog, sources: [source]);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK012" }));
        Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
    }

    [Test]
    public void TransientStructElement_ReportsNothing()
    {
        GeneratorHarness.Run(
            out Compilation output,
            out var diagnostics,
            sources: Wrap("public static partial Numos.API.ChunkField<System.Numerics.Vector2> Value { get; }"));

        Assert.That(diagnostics, Is.Empty);
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void SavedManagedElement_ReportsOnly008()
    {
        GeneratorHarness.Run(
            out _,
            out var diagnostics,
            sources: Wrap(
                "[Numos.API.ChunkData(\"tests/managed-only\")] " +
                "public static partial Numos.API.ChunkField<string> Value { get; }",
                attribute: false));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK008" }));
    }

    [Test]
    public void NegativeLength_Reports009()
    {
        AssertReports(
            "NUMOSCHUNK009",
            DiagnosticSeverity.Error,
            Wrap(
                "[Numos.API.ChunkData(Transient = true, Length = -1)] public static partial Numos.API.ChunkField<float> Value { get; }",
                attribute: false));
    }

    [TestCase("private static partial Numos.API.ChunkField<float> Value { get; }", "public")]
    [TestCase("public static partial Numos.API.ChunkField<float> Value { get; }", "private")]
    public void InaccessibleProperty_Reports010(string declaration, string nestedAccessibility)
    {
        string source = $$"""
                          public static partial class Outer
                          {
                              {{nestedAccessibility}} static partial class Data
                              {
                                  [Numos.API.ChunkData(Transient = true)]
                                  {{declaration}}
                              }
                          }
                          """;

        AssertReports("NUMOSCHUNK010", DiagnosticSeverity.Error, source);
    }

    [Test]
    public void ConflictingKey_Reports011OnEveryDeclaration()
    {
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData("tests/shared")]
                                  public static partial Numos.API.ChunkField<float> First { get; }

                                  [Numos.API.ChunkData("tests/shared")]
                                  public static partial Numos.API.ChunkField<int> Second { get; }
                              }
                              """;

        GeneratorHarness.Run(out _, out var diagnostics, sources: [source]);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK011", "NUMOSCHUNK011" }));
        Assert.That(diagnostics.All(static d => d.Severity == DiagnosticSeverity.Error), Is.True);
    }

    [Test]
    public void DuplicateIdenticalKey_Reports012AndStillCompiles()
    {
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData("tests/shared-identical", AccessorName = "A")]
                                  public static partial Numos.API.ChunkField<float> First { get; }
                              }

                              public static partial class Other
                              {
                                  [Numos.API.ChunkData("tests/shared-identical", AccessorName = "B")]
                                  public static partial Numos.API.ChunkField<float> Second { get; }
                              }
                              """;

        GeneratorHarness.Run(out Compilation output, out var diagnostics, sources: [source]);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK012" }));
        Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("Other.Second").And.Contain("Data.First"));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void OldLanguageVersion_Reports013OnceAndGeneratesNoAccessors()
    {
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData(Transient = true)]
                                  public static partial Numos.API.ChunkField<float> First { get; }

                                  [Numos.API.ChunkData(Transient = true)]
                                  public static partial Numos.API.ChunkField<int> Second { get; }
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.Run(
            out Compilation output,
            out var diagnostics,
            version: LanguageVersion.CSharp13,
            sources: [source]);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK013" }));
        Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Error));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("C# 13"));

        // The property bodies are still generated, so the error above is the only one the project sees.
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
        Assert.That(GeneratorHarness.GeneratedSource(result, "Data.ChunkData.g.cs"), Does.Not.Contain("extension("));
    }

    [TestCase("Position")]
    [TestCase("Dangerous")]
    [TestCase("Get")]
    [TestCase("Temperature")]
    [TestCase("Edit")]
    public void AccessorNamedLikeViewMember_Reports014(string name)
    {
        GeneratorRunResult result = GeneratorHarness.Run(
            out Compilation output,
            out var diagnostics,
            sources: Wrap(
                $"[Numos.API.ChunkData(Transient = true, AccessorName = \"{name}\")] " +
                "public static partial Numos.API.ChunkField<float> Value { get; }",
                attribute: false));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK014" }));
        Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
        Assert.That(GeneratorHarness.GeneratedSource(result, "Data.ChunkData.g.cs"), Does.Not.Contain("extension("));
    }

    [Test]
    public void DangerousViewMemberName_DoesNotReport014()
    {
        GeneratorHarness.Run(
            out _,
            out var diagnostics,
            sources: Wrap("public static partial Numos.API.ChunkField<float> SleepTimer { get; }"));

        Assert.That(diagnostics, Is.Empty);
    }

    [Test]
    public void SameAccessorAcrossTypesInNamespace_Reports014()
    {
        const string source = """
                              namespace MyMod
                              {
                                  public static partial class Fire
                                  {
                                      [Numos.API.ChunkData(Transient = true)]
                                      public static partial Numos.API.ChunkField<float> Exposure { get; }
                                  }

                                  public static partial class Radiation
                                  {
                                      [Numos.API.ChunkData(Transient = true)]
                                      public static partial Numos.API.ChunkField<float> Exposure { get; }
                                  }
                              }
                              """;

        GeneratorHarness.Run(out Compilation output, out var diagnostics, sources: [source]);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK014" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("Radiation.Exposure").And.Contain("Fire.Exposure"));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void SameAccessorWithinType_Reports014AndSkipsDuplicate()
    {
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData(Transient = true)]
                                  public static partial Numos.API.ChunkField<float> Exposure { get; }

                                  [Numos.API.ChunkData(Transient = true, AccessorName = "Exposure")]
                                  public static partial Numos.API.ChunkField<int> Other { get; }
                              }
                              """;

        GeneratorHarness.Run(out Compilation output, out var diagnostics, sources: [source]);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCHUNK014" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void InvalidAccessorName_Reports015()
    {
        AssertReports(
            "NUMOSCHUNK015",
            DiagnosticSeverity.Error,
            Wrap(
                "[Numos.API.ChunkData(Transient = true, AccessorName = \"not valid\")] " +
                "public static partial Numos.API.ChunkField<float> Value { get; }",
                attribute: false));
    }

    [Test]
    public void ErrorOnOneProperty_StillGeneratesTheOthers()
    {
        const string source = """
                              public static partial class Data
                              {
                                  [Numos.API.ChunkData(Transient = true, Length = -1)]
                                  public static partial Numos.API.ChunkField<float> Broken { get; }

                                  [Numos.API.ChunkData(Transient = true)]
                                  public static partial Numos.API.ChunkField<float> Fine { get; }
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.Run(out Compilation output, out _, sources: [source]);

        string generated = GeneratorHarness.GeneratedSource(result, "Data.ChunkData.g.cs");
        Assert.That(generated, Does.Contain("Fine =>"));
        Assert.That(generated, Does.Not.Contain("Broken"));

        // Only the unimplemented partial is left; the generator itself adds nothing that fails to compile.
        Assert.That(
            RoslynTestSupport.Errors(output).Select(static d => d.Id).Distinct(),
            Is.EqualTo(new[] { "CS9248" }));
    }

    private static string[] Wrap(string declaration, bool attribute = true)
    {
        string prefix = attribute ? "[Numos.API.ChunkData(Transient = true)] " : "";
        return
        [
            $$"""
              public static partial class Data
              {
                  {{prefix}}{{declaration}}
              }
              """,
        ];
    }

    private static Diagnostic AssertReports(string id, DiagnosticSeverity severity, params string[] sources)
    {
        GeneratorHarness.Run(out _, out var diagnostics, sources: sources);

        Diagnostic[] matching = diagnostics.Where(diagnostic => diagnostic.Id == id).ToArray();
        Assert.That(matching, Has.Length.EqualTo(1), string.Join("\n", diagnostics));
        Assert.That(matching[0].Severity, Is.EqualTo(severity));
        Assert.That(matching[0].Location.SourceTree?.FilePath, Does.StartWith("Source"));
        return matching[0];
    }
}