using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.Chunks;
using Numos.API.Generators.Module;
using Numos.API.Generators.Solver;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Tests;

[TestFixture]
public sealed class NumosModuleGeneratorTests
{
    private const string ChunkSource = """
                                       using Numos.API;
                                       using Numos.CoreSim.State;

                                       namespace MyMod;

                                       [ChunkComponent("module-tests/component")]
                                       public partial struct Fire
                                       {
                                           [NumosSerialize] public float Exposure;
                                       }
                                       """;

    private const string ConfigurationSource = """
                                               using Numos.CoreSim;
                                               using Numos.CoreSim.State;

                                               namespace MyMod;

                                               public sealed partial class Smoke : IAtmosSolverConfiguration
                                               {
                                                   public string Key => "module-tests/smoke";
                                                   [NumosSerialize] public float Density { get; init; }
                                               }
                                               """;

    private const string SolverSource = """
                                        using Numos.API;

                                        namespace MyMod;

                                        [AtmosSolver("module-tests/fire", RunsPerSecond = 20)]
                                        public sealed partial class FireSolver : IAtmosWorldSolver
                                        {
                                            public void Solve(AtmosWorldSolverContext context)
                                            {
                                            }
                                        }
                                        """;

    private const string PlainSource = """
                                       namespace MyMod;

                                       public sealed class Plain
                                       {
                                           public int Value;
                                       }
                                       """;

    [Test]
    public void ChunkComponent_GetsNumosModuleInAssemblyNamespace()
    {
        var output = Run("My.Fire-Mod", ChunkSource);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "My.Fire_Mod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void SolverConfigurationOnly_GetsNumosModule()
    {
        var output = Run("MyMod", ConfigurationSource);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "MyMod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void ChunkComponentAndSolverConfiguration_GetOneNumosModule()
    {
        var output = Run("MyMod", ChunkSource, ConfigurationSource);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "MyMod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void AtmosSolverOnly_GetsNumosModule()
    {
        var output = Run("MyMod", SolverSource);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "MyMod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void SimulationComponentOnly_GetsNumosModule()
    {
        const string source = """
                              using Numos.API;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              [SimulationComponent("module-tests/pipes")]
                              public sealed partial class Pipes
                              {
                                  [NumosSerialize] public int NextId;
                              }
                              """;

        var output = Run("MyMod", source);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "MyMod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void GasComponentOnly_GetsNumosModule()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              [GasComponent("module-tests/radiation")]
                              public partial record struct Radiation
                              {
                                  [NumosSerialize] public float Absorption;
                              }
                              """;

        var output = Run("MyMod", source);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "MyMod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [Test]
    public void NoRegistrations_GetsNoNumosModule()
    {
        var output = Run("MyMod", PlainSource);

        Assert.That(ModuleTypes(output), Is.Empty);
    }

    [Test]
    public void ClassWithoutSolverConfiguration_GetsNoNumosModule()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class NotAConfiguration
                              {
                                  [NumosSerialize] public float Value { get; set; }
                              }
                              """;

        var output = Run("MyMod", source);

        Assert.That(ModuleTypes(output), Is.Empty);
    }

    [Test]
    public void AssemblyDeclaringTheConfigurationContract_GetsNoNumosModule()
    {
        const string source = """
                              namespace Numos.CoreSim
                              {
                                  public interface IAtmosSolverConfiguration
                                  {
                                      string Key { get; }
                                  }
                              }

                              namespace Numos.CoreSim.State
                              {
                                  [System.AttributeUsage(System.AttributeTargets.Property | System.AttributeTargets.Field)]
                                  public sealed class NumosSerializeAttribute : System.Attribute { }
                              }

                              namespace MyMod
                              {
                                  public sealed class Smoke : Numos.CoreSim.IAtmosSolverConfiguration
                                  {
                                      public string Key => "module-tests/contract";
                                      [Numos.CoreSim.State.NumosSerialize] public float Density { get; set; }
                                  }
                              }
                              """;

        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = CSharpCompilation.Create(
            "ContractAssembly",
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            RoslynTestSupport.FrameworkReferences,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new NumosModuleGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);

        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out ImmutableArray<Diagnostic> _);

        Assert.That(ModuleTypes(output), Is.Empty);
    }

    [Test]
    public void UserDeclaredNumosModule_SuppressesTheGeneratedType()
    {
        const string source = """
                              namespace MyMod;

                              public static class NumosModule
                              {
                                  public static void EnsureRegistered() { }
                              }
                              """;

        var output = Run("MyMod", ChunkSource, source);

        Assert.That(ModuleTypes(output), Is.EqualTo(new[] { "MyMod.NumosModule" }));
        Assert.That(RoslynTestSupport.Errors(output), Is.Empty);
    }

    [TestCase("", "NumosGenerated")]
    [TestCase(null, "NumosGenerated")]
    [TestCase("MyMod", "MyMod")]
    [TestCase("My.Mod.Core", "My.Mod.Core")]
    [TestCase("My-Mod", "My_Mod")]
    [TestCase("1Mod.2", "_1Mod._2")]
    [TestCase("My.namespace", "My.@namespace")]
    [TestCase("My..Mod.", "My.Mod")]
    public void SanitizeNamespace_ProducesAValidNamespace(string? assemblyName, string expected)
    {
        Assert.That(NumosModuleGenerator.SanitizeNamespace(assemblyName), Is.EqualTo(expected));
    }

    [Test]
    public void ReRunWithUnrelatedEdit_ReusesTheModuleSource()
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = Compilation("MyMod", parseOptions, ChunkSource, PlainSource);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new NumosModuleGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));

        driver = driver.RunGenerators(compilation);
        var edited = compilation.ReplaceSyntaxTree(
            compilation.SyntaxTrees.Last(),
            CSharpSyntaxTree.ParseText(PlainSource + "\n// edit", parseOptions, "Source1.cs"));

        driver = driver.RunGenerators(edited);
        var result = driver.GetRunResult().Results.Single();

        Assert.That(
            result.TrackedSteps[NumosModuleGenerator.NamespaceStepName].SelectMany(static step => step.Outputs)
                .Select(static output => output.Reason),
            Is.All.Matches<IncrementalStepRunReason>(static reason =>
                reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged));
    }

    private static CSharpCompilation Compilation(string assemblyName, CSharpParseOptions parseOptions, params string[] sources)
    {
        var compilation = GeneratorHarness.CreateCompilation(parseOptions, sources);
        return compilation.WithAssemblyName(assemblyName);
    }

    private static Compilation Run(string assemblyName, params string[] sources)
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = Compilation(assemblyName, parseOptions, sources);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new ChunkComponentGenerator().AsSourceGenerator(),
                new StateGenerator().AsSourceGenerator(),
                new AtmosSolverGenerator().AsSourceGenerator(),
                new NumosModuleGenerator().AsSourceGenerator()
            ],
            parseOptions: parseOptions);

        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out ImmutableArray<Diagnostic> _);
        return output;
    }

    private static string[] ModuleTypes(Compilation compilation)
    {
        return compilation.GetSymbolsWithName(NumosModuleGenerator.TypeName, SymbolFilter.Type)
            .Select(static symbol => symbol.ToDisplayString())
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();
    }
}