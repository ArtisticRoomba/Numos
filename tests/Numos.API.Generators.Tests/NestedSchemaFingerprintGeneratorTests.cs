using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.API.Generators.Tests;

/// <summary>
///     The schema fingerprint of a type that holds other state types.
/// </summary>
[TestFixture]
public sealed class NestedSchemaFingerprintGeneratorTests
{
    private const string Prelude = """
                                   using System.Collections.Generic;
                                   using Numos.API;
                                   using Numos.CoreSim.State;

                                   namespace MyMod;

                                   """;

    private const string LibraryName = "NestedSchemaLibrary";

    private static readonly Regex FingerprintPattern = new(@"__numosSchemaFingerprint = 0x([0-9A-F]{16})UL;");

    private const string InnerV1 = "public readonly partial record struct Inner([property: NumosSerialize] int Heat);";
    private const string InnerV2 = "public readonly partial record struct Inner([property: NumosSerialize] long Heat);";
    private const string BoxV1 = "public sealed partial record Box([property: NumosSerialize] string Label);";
    private const string BoxV2 = "public sealed partial record Box([property: NumosSerialize] string Name);";

    private static string Solver(string members, string name = "FireSolver", string bases = "IAtmosWorldSolver")
    {
        return $$"""
                 public sealed partial class {{name}} : {{bases}}
                 {
                     {{members}}

                     public void Solve(AtmosWorldSolverContext context) { }
                 }
                 """;
    }

    /// <summary>
    ///     Runs the state generator and returns the fingerprint constant of each generated type, with the simple type
    ///     name as the key.
    /// </summary>
    private static Dictionary<string, ulong> Constants(params string[] sources)
    {
        GeneratorRunResult result = GeneratorHarness.RunState(
            out Compilation output,
            out var diagnostics,
            null,
            Prelude + string.Join("\n\n", sources));

        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        return Constants(result);
    }

    private static Dictionary<string, ulong> Constants(GeneratorRunResult result)
    {
        var constants = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (GeneratedSourceResult source in result.GeneratedSources)
        {
            Match match = FingerprintPattern.Match(source.SourceText.ToString());
            if (!match.Success)
                continue;

            string name = source.HintName.Split('.')[1];
            constants[name] = ulong.Parse(match.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return constants;
    }

    private static ulong Local(params (string WireName, string Description)[] fields)
    {
        ulong hash = 14695981039346656037;
        foreach (var field in fields.OrderBy(static field => FieldId(field.WireName)))
        {
            foreach (string text in new[] { field.WireName, field.Description })
            {
                foreach (byte value in Encoding.UTF8.GetBytes(text + "\0"))
                {
                    hash ^= value;
                    hash *= 1099511628211;
                }
            }
        }

        return hash;
    }

    private static int FieldId(string name)
    {
        uint hash = 2166136261;
        foreach (byte value in Encoding.UTF8.GetBytes(name))
        {
            hash ^= value;
            hash *= 16777619;
        }

        int id = (int)(hash & 0x7FFFFFFF);
        return id == 0 ? 1 : id;
    }

    [TestCase("public Inner Value;")]
    [TestCase("public Inner? Value;")]
    [TestCase("public Box Value = new(\"\");")]
    [TestCase("public Box? Value;")]
    [TestCase("public Inner[] Value = [];")]
    [TestCase("public List<Inner> Value = [];")]
    [TestCase("public IReadOnlyList<Box> Value = [];")]
    [TestCase("public HashSet<Inner> Value = [];")]
    [TestCase("public IReadOnlySet<Inner> Value = new HashSet<Inner>();")]
    [TestCase("public Dictionary<int, Inner> Value = [];")]
    [TestCase("public IReadOnlyDictionary<string, Inner?[]> Value = new Dictionary<string, Inner?[]>();")]
    public void NestedFieldChange_ChangesTheParentFingerprint(string member)
    {
        string solver = Solver("[NumosSerialize] " + member);
        ulong before = Constants(solver, InnerV1, BoxV1)["FireSolver"];
        ulong after = Constants(solver, InnerV2, BoxV2)["FireSolver"];

        Assert.That(after, Is.Not.EqualTo(before));
    }

    [Test]
    public void NestedFieldChange_LeavesAParentWithoutTheTypeAlone()
    {
        string solver = Solver("[NumosSerialize] public int Value;");

        Assert.That(Constants(solver, InnerV2, BoxV2)["FireSolver"], Is.EqualTo(Constants(solver, InnerV1, BoxV1)["FireSolver"]));
    }

    [Test]
    public void Fingerprint_FoldsEachNestedFingerprintAfterTheEntriesInFieldIdOrder()
    {
        string solver = Solver("[NumosSerialize] public Inner First; [NumosSerialize] public List<Box?> Second = [];");
        Dictionary<string, ulong> constants = Constants(solver, InnerV1, BoxV1);

        ulong inner = Local(("Heat", "Int32"));
        ulong box = Local(("Label", "String"));
        ulong[] nested = FieldId("First") < FieldId("Second") ? [inner, box] : [box, inner];
        ulong expected = Local(("First", "State"), ("Second", "List(Nullable(State))"));
        foreach (ulong value in nested)
            expected = NumosState.CombineSchemaFingerprint(expected, value);

        Assert.Multiple(() =>
        {
            Assert.That(constants["Inner"], Is.EqualTo(inner), "a type without nested types keeps the plain rule");
            Assert.That(constants["Box"], Is.EqualTo(box));
            Assert.That(constants["FireSolver"], Is.EqualTo(expected), "the build-time fold matches the run-time one");
        });
    }

    [Test]
    public void TwoLevelsOfNesting_ReachEveryParent()
    {
        const string types = """
                             public sealed partial record Outer([property: NumosSerialize] Middle Middle);

                             public readonly partial record struct Middle([property: NumosSerialize] IReadOnlyList<Inner> Items);
                             """;

        string solver = Solver("[NumosSerialize] public Outer? Value;");
        Dictionary<string, ulong> before = Constants(solver, types, InnerV1, BoxV1);
        Dictionary<string, ulong> after = Constants(solver, types, InnerV2, BoxV1);

        Assert.Multiple(() =>
        {
            foreach (string name in new[] { "Middle", "Outer", "FireSolver" })
                Assert.That(after[name], Is.Not.EqualTo(before[name]), name);

            Assert.That(
                before["Middle"],
                Is.EqualTo(NumosState.CombineSchemaFingerprint(Local(("Items", "List(State)")), before["Inner"])));

            Assert.That(
                before["Outer"],
                Is.EqualTo(NumosState.CombineSchemaFingerprint(Local(("Middle", "State")), before["Middle"])),
                "a nested type contributes its own fingerprint");
        });
    }

    [Test]
    public void RecursiveTypes_FoldZeroAtTheBackEdgeAndFinish()
    {
        const string types = """
                             public sealed partial record Node(
                                 [property: NumosSerialize] int Heat,
                                 [property: NumosSerialize] IReadOnlyList<Node> Children);

                             public sealed partial record Tree([property: NumosSerialize] IReadOnlyList<Leaf> Leaves);

                             public sealed partial record Leaf(
                                 [property: NumosSerialize] Tree? Parent,
                                 [property: NumosSerialize] int Warmth);
                             """;

        string solver = Solver("[NumosSerialize] public Tree? Forest; [NumosSerialize] public Node? Root;");
        string changed = types.Replace("int Warmth", "long Warmth");

        // A generator with recursion that does not stop cannot return.
        var run = Task.Run(() => (Constants(solver, types), Constants(solver, changed)));
        Assert.That(run.Wait(TimeSpan.FromSeconds(60)), Is.True, "the generator did not finish");
        var (before, after) = run.Result;

        ulong leafLocal = Local(("Parent", "Nullable(State)"), ("Warmth", "Int32"));
        ulong treeLocal = Local(("Leaves", "List(State)"));
        Assert.Multiple(() =>
        {
            Assert.That(
                before["Node"],
                Is.EqualTo(NumosState.CombineSchemaFingerprint(Local(("Heat", "Int32"), ("Children", "List(State)")), 0)));

            Assert.That(
                before["Tree"],
                Is.EqualTo(NumosState.CombineSchemaFingerprint(treeLocal, NumosState.CombineSchemaFingerprint(leafLocal, 0))),
                "Leaf's way back to Tree folds 0");

            Assert.That(after["Tree"], Is.Not.EqualTo(before["Tree"]));
            Assert.That(after["FireSolver"], Is.Not.EqualTo(before["FireSolver"]));
        });
    }

    [Test]
    public void BaseClassMembers_FoldTheirNestedTypesIntoTheDerivedClass()
    {
        const string plainBase = """
                                 public abstract partial class FireBase
                                 {
                                     [NumosSerialize] private Inner _inner;
                                 }
                                 """;

        string solver = Solver("[NumosSerialize] public Box? Label;", bases: "FireBase, IAtmosWorldSolver");
        ulong before = Constants(plainBase, solver, InnerV1, BoxV1)["FireSolver"];
        ulong after = Constants(plainBase, solver, InnerV2, BoxV1)["FireSolver"];

        // One class with the same fields writes the same wire object, so it has the same fingerprint.
        string flat = Solver("[NumosSerialize] private Inner _inner; [NumosSerialize] public Box? Label;", "FlatSolver");

        Assert.Multiple(() =>
        {
            Assert.That(after, Is.Not.EqualTo(before));
            Assert.That(before, Is.EqualTo(Constants(flat, InnerV1, BoxV1)["FlatSolver"]));
        });
    }

    [Test]
    public void EditToTheNestedTypeInAnotherFile_RegeneratesTheParent()
    {
        CSharpParseOptions parseOptions = GeneratorHarness.ParseOptions();
        CSharpCompilation compilation = GeneratorHarness.CreateCompilation(
            parseOptions,
            Prelude + Solver("[NumosSerialize] public List<Inner> Value = [];"),
            Prelude + InnerV1);

        GeneratorDriver driver = GeneratorHarness.CreateDriver(parseOptions, generator: new StateGenerator());
        driver = driver.RunGenerators(compilation);
        ulong before = Constants(driver.GetRunResult().Results.Single())["FireSolver"];

        SyntaxTree inner = compilation.SyntaxTrees.Last();
        driver = driver.RunGenerators(
            compilation.ReplaceSyntaxTree(inner, CSharpSyntaxTree.ParseText(Prelude + InnerV2, parseOptions, path: inner.FilePath)));

        Assert.That(Constants(driver.GetRunResult().Results.Single())["FireSolver"], Is.Not.EqualTo(before));
    }

    [Test]
    public void SnapshotMember_FoldsInTheNestedType()
    {
        const string live = """
                            internal sealed class Tank
                            {
                                [NumosSerialize] public Inner Gauge;
                                [NumosSerialize] public float Pressure;
                            }

                            [NumosSnapshotOf(typeof(Tank))] internal sealed partial class TankSnapshot;
                            """;

        ulong Snapshot(string inner)
        {
            GeneratorRunResult[] results = GeneratorHarness.RunSnapshots(
                out Compilation output,
                out var diagnostics,
                Prelude + live + "\n" + inner);

            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            return Constants(results[0])["TankSnapshot"];
        }

        Assert.That(Snapshot(InnerV2), Is.Not.EqualTo(Snapshot(InnerV1)));
    }

    /// <summary>
    ///     Builds the library assembly with the state generator. The assembly name does not change, so the same app can
    ///     load each version of the library.
    /// </summary>
    private static byte[] Library(string source)
    {
        CSharpParseOptions parseOptions = GeneratorHarness.ParseOptions();
        Compilation library = GeneratorHarness.CreateCompilation(parseOptions, source).WithAssemblyName(LibraryName);
        CSharpGeneratorDriver.Create([new StateGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(library, out library, out var diagnostics);

        Assert.That(diagnostics, Is.Empty);
        return Emit(library);
    }

    private static byte[] Emit(Compilation compilation)
    {
        using var image = new MemoryStream();
        var result = compilation.Emit(image);
        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
        return image.ToArray();
    }

    /// <summary>
    ///     Builds the app with a reference to <paramref name="library" />, and returns its generated sources and image.
    /// </summary>
    private static (GeneratorRunResult Result, byte[] Image) App(byte[] library, string source)
    {
        CSharpParseOptions parseOptions = GeneratorHarness.ParseOptions();
        CSharpCompilation compilation = GeneratorHarness.CreateCompilation(
            parseOptions,
            [MetadataReference.CreateFromImage(library)],
            Prelude + source);

        GeneratorRunResult result = CSharpGeneratorDriver.Create([new StateGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out var diagnostics)
            .GetRunResult().Results[0];

        Assert.That(diagnostics, Is.Empty);
        return (result, Emit(output));
    }

    /// <summary>
    ///     Loads the app with one build of the library, and reads the run-time fingerprint of each app type in
    ///     <paramref name="types" />.
    /// </summary>
    private static ulong[] RunTimeFingerprints(byte[] app, byte[] library, params string[] types)
    {
        var context = new AssemblyLoadContext("NestedSchema", isCollectible: true);
        try
        {
            context.LoadFromStream(new MemoryStream(library));
            Assembly assembly = context.LoadFromStream(new MemoryStream(app));
            return types
                .Select(name => Activator.CreateInstance(assembly.GetType(name, throwOnError: true)!)!)
                .Select(static instance => ((INumosStateSchema)instance).SchemaFingerprint)
                .ToArray();
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public void NestedTypeFromAnotherAssembly_FoldsInAtRunTime()
    {
        const string library = """
                               using Numos.CoreSim.State;

                               namespace Library;

                               public readonly partial record struct Inner([property: NumosSerialize] int Heat);
                               """;

        byte[] version1 = Library(library);
        byte[] version2 = Library(library.Replace("int Heat", "long Heat"));

        // The generator folds the same schema in this assembly into the fingerprint at build time, and the two values
        // agree.
        string flat = Solver("[NumosSerialize] public LocalInner Value;", "FlatSolver") +
                      "\n\npublic readonly partial record struct LocalInner([property: NumosSerialize] int Heat);";

        var (result, app) = App(version1, Solver("[NumosSerialize] public Library.Inner Value;") + "\n\n" + flat);
        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosState.g.cs");
        Dictionary<string, ulong> constants = Constants(result);

        ulong[] withVersion1 = RunTimeFingerprints(app, version1, "MyMod.FireSolver", "MyMod.FlatSolver");
        ulong[] withVersion2 = RunTimeFingerprints(app, version2, "MyMod.FireSolver");

        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Contain("NumosState.SchemaFingerprint<global::Library.Inner>()"));
            Assert.That(constants["FireSolver"], Is.EqualTo(Local(("Value", "State"))), "the constant covers the entries alone");
            Assert.That(withVersion1[0], Is.EqualTo(withVersion1[1]).And.EqualTo(constants["FlatSolver"]));
            Assert.That(withVersion2[0], Is.Not.EqualTo(withVersion1[0]), "the loaded library decides the value");
        });
    }

    [Test]
    public void BaseClassFromAnotherAssembly_FoldsItsNestedTypesInIdOrder()
    {
        const string library = """
                               using Numos.API;
                               using Numos.CoreSim.State;

                               namespace Library;

                               internal readonly partial record struct Secret([property: NumosSerialize] int Heat);

                               public abstract partial class LibrarySolver : IAtmosWorldSolver
                               {
                                   [NumosSerialize] private Secret _secret;

                                   public void Solve(AtmosWorldSolverContext context) { }
                               }
                               """;

        byte[] version1 = Library(library);
        byte[] version2 = Library(library.Replace("int Heat", "long Heat"));

        // The derived class has fields with ids before and after the id of the base field.
        // The fold keeps the term of the base class between their terms.
        const string derived = """
                               public sealed partial class FireSolver : Library.LibrarySolver
                               {
                                   [NumosSerialize] public Inner Alpha;
                                   [NumosSerialize] public Box? Omega;
                                   [NumosSerialize] public Inner Zulu;
                               }
                               """;

        string flat = Solver(
                          "[NumosSerialize(\"_secret\")] public LocalSecret Secret; [NumosSerialize] public Inner Alpha; " +
                          "[NumosSerialize] public Box? Omega; [NumosSerialize] public Inner Zulu;",
                          "FlatSolver") +
                      "\n\npublic readonly partial record struct LocalSecret([property: NumosSerialize] int Heat);";

        var (result, app) = App(version1, string.Join("\n\n", derived, flat, InnerV1, BoxV1));
        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosState.g.cs");

        ulong[] withVersion1 = RunTimeFingerprints(app, version1, "MyMod.FireSolver", "MyMod.FlatSolver");
        ulong[] withVersion2 = RunTimeFingerprints(app, version2, "MyMod.FireSolver");

        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Contain("global::Library.LibrarySolver.FoldNumosSchema(fingerprint, "));
            Assert.That(generated, Does.Contain("private static new ulong FoldNumosSchema("));
            Assert.That(withVersion1[0], Is.EqualTo(withVersion1[1]), "the chain folds like one class with every field");
            Assert.That(withVersion2[0], Is.Not.EqualTo(withVersion1[0]));
        });
    }
}