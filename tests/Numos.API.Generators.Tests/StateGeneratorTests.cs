using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Tests;

[TestFixture]
public sealed class StateGeneratorTests
{
    private static string HasLocal(string name) => "has" + FieldIds.Compute(name);

    private static string FieldLocal(string name) => "field" + FieldIds.Compute(name);

    private const string EveryShapeSource = """
                                            using System.Collections.Frozen;
                                            using System.Collections.Generic;
                                            using System.Collections.Immutable;
                                            using Numos.CoreSim;
                                            using Numos.CoreSim.State;
                                            using Numos.Maths;

                                            namespace MyMod;

                                            public enum Mode : byte
                                            {
                                                Off,
                                                On,
                                            }

                                            public readonly partial record struct Point([property: NumosSerialize] float X, [property: NumosSerialize] float Y);

                                            public sealed partial class Leaf
                                            {
                                                [NumosSerialize] public string Name { get; init; } = "";
                                            }

                                            public sealed partial class EveryShape
                                            {
                                                [NumosSerialize] public bool Bool;
                                                [NumosSerialize] public byte Byte;
                                                [NumosSerialize] public sbyte SByte;
                                                [NumosSerialize] public short Short;
                                                [NumosSerialize] public ushort UShort;
                                                [NumosSerialize] public int Int;
                                                [NumosSerialize] public uint UInt;
                                                [NumosSerialize] public long Long;
                                                [NumosSerialize] public ulong ULong;
                                                [NumosSerialize] public float Float;
                                                [NumosSerialize] public double Double;
                                                [NumosSerialize] public Mode Mode;
                                                [NumosSerialize] public string Text = "";
                                                [NumosSerialize] public string? MaybeText;
                                                [NumosSerialize] public Int3 Position;
                                                [NumosSerialize] public GasProperties Gas;
                                                [NumosSerialize] public GasProperties? MaybeGas;
                                                [NumosSerialize] public int? MaybeInt;
                                                [NumosSerialize] public Point Point;
                                                [NumosSerialize] public Leaf? MaybeLeaf;
                                                [NumosSerialize] public float[] Floats = [];
                                                [NumosSerialize] public IReadOnlyList<string?> Names = [];
                                                [NumosSerialize] public ImmutableArray<Point> Points = [];
                                                [NumosSerialize] public IReadOnlyDictionary<GasProperties, float> Amounts = new Dictionary<GasProperties, float>();
                                                [NumosSerialize] public FrozenDictionary<string, Leaf> Leaves = FrozenDictionary<string, Leaf>.Empty;
                                                [NumosSerialize] public Dictionary<Mode, int[]> ByMode = new();
                                                [NumosSerialize] public FrozenSet<Point> PointSet = FrozenSet<Point>.Empty;
                                                [NumosSerialize] public IReadOnlySet<string> NameSet = new HashSet<string>();
                                                [NumosSerialize] public Mode? MaybeMode;
                                            }
                                            """;

    [Test]
    public void EverySupportedShape_GeneratesCompilingCodeWithoutWarnings()
    {
        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, EveryShapeSource);

        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Warning), Is.Empty);
        Assert.That(
            result.GeneratedSources.Select(static source => source.HintName),
            Is.EquivalentTo(new[] { "MyMod.Point.NumosState.g.cs", "MyMod.Leaf.NumosState.g.cs", "MyMod.EveryShape.NumosState.g.cs" }));

        string source = GeneratorHarness.GeneratedSource(result, "MyMod.EveryShape.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                source,
                Does.Contain("StateCodecs.Enum<global::MyMod.Mode, byte, global::Numos.CoreSim.State.Advanced.StateCodecs.Byte>"));

            Assert.That(
                source,
                Does.Contain(
                    "StateCodecs.Nullable<string, global::Numos.CoreSim.State.Advanced.StateCodecs.String>.Write(ref sink, value.MaybeText);"));

            Assert.That(
                source,
                Does.Contain(
                    "StateCodecs.Dictionary<global::System.Collections.Generic.IReadOnlyDictionary<global::Numos.CoreSim.GasProperties, float>, " +
                    "global::Numos.CoreSim.GasProperties, global::Numos.CoreSim.State.Advanced.StateCodecs.Gas, float, " +
                    "global::Numos.CoreSim.State.Advanced.StateCodecs.Single>"));

            Assert.That(source, Does.Contain("StateCodecs.Set<global::System.Collections.Frozen.FrozenSet<global::MyMod.Point>"));
            Assert.That(source, Does.Not.Contain("SemanticallyEquals"));
        });
    }

    [Test]
    public void Fields_AreWrittenInIdOrderNotDeclarationOrder()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public partial struct Settings
                              {
                                  [NumosSerialize] public float Last;
                                  [NumosSerialize] public float First;
                                  [NumosSerialize] public float Middle;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs");
        int[] positions = new[] { "Last", "First", "Middle" }
            .OrderBy(FieldIds.Compute)
            .Select(name => generated.IndexOf("sink.BeginField(" + FieldIds.Compute(name) + ");", StringComparison.Ordinal))
            .ToArray();

        Assert.That(positions, Has.All.GreaterThan(0));
        Assert.That(positions, Is.Ordered.Ascending);
    }

    [Test]
    public void FieldIds_AreFnv1aOfTheName()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FieldIds.Compute("a"), Is.EqualTo(0x640c292c));
            Assert.That(FieldIds.Compute("Rate"), Is.EqualTo(783280263));
            Assert.That(FieldIds.Compute("GlobalTemperature"), Is.EqualTo(1407824132));
        });
    }

    [Test]
    public void WireName_KeepsTheOldIdAfterARename()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public partial struct Settings
                              {
                                  [NumosSerialize("Rate")] public float SpreadRate;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(
            GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs"),
            Does.Contain("sink.BeginField(783280263);").And.Contain("value.SpreadRate"));
    }

    [Test]
    public void PartialTypeAcrossFiles_GeneratesOnce()
    {
        const string first = """
                             using Numos.CoreSim.State;

                             namespace MyMod;

                             public partial class Settings
                             {
                                 [NumosSerialize] public float Rate;
                             }
                             """;

        const string second = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public partial class Settings
                              {
                                  [NumosSerialize] public float Spread;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, first, second);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(result.GeneratedSources, Has.Length.EqualTo(1));
        Assert.That(
            result.GeneratedSources[0].SourceText.ToString(),
            Does.Contain("value.Rate").And.Contain("value.Spread"));
    }

    [Test]
    public void SolverConfiguration_GetsSemanticallyEqualsAndComputeStateHash()
    {
        const string source = """
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              /// <summary>
                              ///     Documented settings.
                              /// </summary>
                              public sealed partial class FireSettings : IAtmosSolverConfiguration
                              {
                                  /// <inheritdoc />
                                  public string Key => "my-mod/fire";

                                  /// <summary>
                                  ///     Ignition temperature.
                                  /// </summary>
                                  [NumosSerialize] public float IgnitionTemperature { get; init; }
                              }
                              """;

        // Documentation mode surfaces CS1591 on generated public members that lack docs.
        CSharpParseOptions parseOptions = GeneratorHarness.ParseOptions().WithDocumentationMode(DocumentationMode.Diagnose);
        CSharpCompilation compilation = GeneratorHarness.CreateCompilation(parseOptions, source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new StateGenerator().AsSourceGenerator()],
            parseOptions: parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out Compilation output, out var diagnostics);

        Assert.That(diagnostics, Is.Empty);
        Assert.That(output.GetDiagnostics().Where(static d => d.Severity >= DiagnosticSeverity.Warning), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(
            driver.GetRunResult().Results.Single(),
            "MyMod.FireSettings.NumosState.g.cs");

        Assert.Multiple(() =>
        {
            Assert.That(
                generated,
                Does.Contain("public bool SemanticallyEquals(global::Numos.CoreSim.IAtmosSolverConfiguration other)"));

            Assert.That(generated, Does.Contain("public ulong ComputeStateHash()"));
            Assert.That(generated, Does.Contain("sink.WriteString(((global::Numos.CoreSim.IAtmosSolverConfiguration)this).Key);"));
            Assert.That(generated, Does.Contain("public global::Numos.CoreSim.IAtmosSolverConfiguration CreateSnapshot("));
        });
    }

    [Test]
    public void QuantityAlias_ResolvesThroughTheUnitsCatalog()
    {
        // Without the Magnitudo generator the alias stays an error type, as it does inside Numos.CoreSim.
        const string source = """
                              using System.Collections.Generic;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class Settings
                              {
                                  [NumosSerialize] public Kelvin Ignition { get; init; }
                                  [NumosSerialize] public IReadOnlyDictionary<GasProperties, Mole64> Amounts { get; init; } = null!;
                              }
                              """;

        const string catalog = """
                               # stable id | alias | storage | dimensions
                               temperature | Kelvin | global::System.Single | temperature=1
                               amount64 | Mole64 | global::System.Double | amount=1
                               """;

        GeneratorRunResult result = GeneratorHarness.RunState(out _, out var diagnostics, catalog, source);
        Assert.That(diagnostics, Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                generated,
                Does.Contain("global::Numos.CoreSim.State.Advanced.StateCodecs.Single.Write(ref sink, value.Ignition);"));

            Assert.That(
                generated,
                Does.Contain(
                    "IReadOnlyDictionary<global::Numos.CoreSim.GasProperties, double>, global::Numos.CoreSim.GasProperties, " +
                    "global::Numos.CoreSim.State.Advanced.StateCodecs.Gas, double, global::Numos.CoreSim.State.Advanced.StateCodecs.Double>"));
        });
    }

    [Test]
    public void ReadonlyRecordStruct_ReopensWithoutReadonly()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public readonly partial record struct Outer
                              {
                                  public readonly partial record struct Inner([property: NumosSerialize] int Value);
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(
            GeneratorHarness.GeneratedSource(result, "MyMod.Outer+Inner.NumosState.g.cs"),
            Does.Contain("partial record struct Outer\n").And.Contain(
                "partial record struct Inner : global::Numos.CoreSim.State.Advanced.INumosState<global::MyMod.Outer.Inner>"));
    }

    [Test]
    public void EnumLists_TakeTheBlockCodec()
    {
        // An enum list on the per-element codec hashed each voxel's blocked-face mask through its own call, which
        // tripled the chunk checkpoint hash cost.
        const string source = """
                              using System.Collections.Generic;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public enum Faces : byte { None, North }

                              public enum Wide : short { Low = -1, High = 300 }

                              public partial struct Settings
                              {
                                  [NumosSerialize] public Faces[] Masks;
                                  [NumosSerialize] public IReadOnlyList<Wide> Levels;
                                  [NumosSerialize] public bool[] Flags;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        const string codecs = "global::Numos.CoreSim.State.Advanced.StateCodecs.";
        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                generated,
                Does.Contain(
                    codecs +
                    "UnmanagedList<global::MyMod.Faces[], global::MyMod.Faces, " +
                    codecs +
                    "Enum<global::MyMod.Faces, byte, " +
                    codecs +
                    "Byte>>.Write(ref sink, value.Masks);"));

            Assert.That(
                generated,
                Does.Contain(
                    codecs +
                    "UnmanagedList<global::System.Collections.Generic.IReadOnlyList<global::MyMod.Wide>, global::MyMod.Wide, " +
                    codecs +
                    "Enum<global::MyMod.Wide, short, " +
                    codecs +
                    "Int16>>.Write(ref sink, value.Levels);"));

            Assert.That(generated, Does.Contain(codecs + "List<bool[], bool, " + codecs + "Boolean>.Write(ref sink, value.Flags);"));
        });
    }

    [Test]
    public void Reader_SkipsUnknownIdsAndDefaultsMissingFields()
    {
        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, EveryShapeSource);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string source = GeneratorHarness.GeneratedSource(result, "MyMod.Point.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                source,
                Does.Contain(
                    "static global::MyMod.Point global::Numos.CoreSim.State.Advanced.INumosState<global::MyMod.Point>.ReadState(" +
                    "ref global::Numos.CoreSim.State.Advanced.StateReader reader, global::Numos.CoreSim.IGasRegistry? gases)"));

            Assert.That(
                source,
                Does.Contain(FieldLocal("X") + " = global::Numos.CoreSim.State.Advanced.StateCodecs.Single.Read(ref reader, gases);"));

            Assert.That(source, Does.Match(@"default:\s+reader\.SkipField\(\);\s+continue;"));
            Assert.That(
                source,
                Does.Contain(
                    "return new global::MyMod.Point(" +
                    HasLocal("X") +
                    " ? " +
                    FieldLocal("X") +
                    " : " +
                    "global::Numos.CoreSim.State.Advanced.StateCodecs.DefaultValue<float, global::Numos.CoreSim.State.Advanced.StateCodecs.Single>(), "));

            Assert.That(
                source,
                Does.Contain("static string? global::Numos.CoreSim.State.Advanced.INumosState<global::MyMod.Point>.StateKey => null;"));

            Assert.That(
                source,
                Does.Contain("void global::Numos.CoreSim.State.Advanced.INumosState.WriteState<TSink>(ref TSink sink)"));
        });

        // Mutable fields with no constructor are assigned after construction, and only when the data has them, so a
        // missing one keeps its initializer's value.
        Assert.That(
            GeneratorHarness.GeneratedSource(result, "MyMod.EveryShape.NumosState.g.cs"),
            Does.Match(@"var result = new global::MyMod\.EveryShape\(\);\s+if \(has\d+\)").And.Match(
                @"if \(" + HasLocal("Bool") + @"\)\s+result\.Bool = " + FieldLocal("Bool") + ";"));
    }

    [Test]
    public void ConstructorParameters_GetCopiesOfCollectionsTheyCantTakeDirectly()
    {
        const string source = """
                              using System.Collections.Frozen;
                              using System.Collections.Generic;
                              using System.Collections.Immutable;
                              using System.Linq;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class Settings(
                                  IEnumerable<float>? rates,
                                  ISet<string> names,
                                  IDictionary<GasProperties, float> amounts,
                                  List<int> order,
                                  ImmutableArray<int> more,
                                  float spread = -0.5f)
                              {
                                  [NumosSerialize] public IReadOnlyList<float> Rates { get; } = rates?.ToArray() ?? [];
                                  [NumosSerialize] public IReadOnlySet<string> Names { get; } = names.ToFrozenSet();
                                  [NumosSerialize] public FrozenDictionary<GasProperties, float> Amounts { get; } = amounts.ToFrozenDictionary();
                                  [NumosSerialize] public int[] Order { get; } = order.ToArray();
                                  [NumosSerialize] public IReadOnlyList<int> More { get; } = more;
                                  [NumosSerialize] public float Spread { get; } = spread;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty, string.Join("\n", GeneratorHarness.Errors(output)));
        Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Warning), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                generated,
                Does.Contain(HasLocal("Rates") + " ? " + FieldLocal("Rates") + " : "),
                "IReadOnlyList already is an IEnumerable");

            Assert.That(
                generated,
                Does.Contain(
                    HasLocal("Names") + " ? new global::System.Collections.Generic.HashSet<string>(" + FieldLocal("Names") + ") : "));

            Assert.That(
                generated,
                Does.Contain(HasLocal("Amounts") + " ? " + FieldLocal("Amounts") + " : "),
                "FrozenDictionary already is an IDictionary");

            Assert.That(
                generated,
                Does.Contain(
                    HasLocal("Order") + " ? new global::System.Collections.Generic.List<int>(" + FieldLocal("Order") + ") : "));

            Assert.That(
                generated,
                Does.Contain(
                    HasLocal("More") +
                    " ? global::System.Collections.Immutable.ImmutableArray.CreateRange(" +
                    FieldLocal("More") +
                    ") : "));

            Assert.That(generated, Does.Contain(HasLocal("Spread") + " ? " + FieldLocal("Spread") + " : (float)(-0.5)"));
        });
    }

    [Test]
    public void QuantityAliasParameters_BindToTheirStoragePrimitive()
    {
        // The reaction types' shape: an alias-valued frozen field filled from a float dictionary parameter.
        const string source = """
                              using System.Collections.Frozen;
                              using System.Collections.Generic;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public readonly partial record struct Reaction
                              {
                                  public Reaction(IDictionary<GasProperties, float> input, Kelvin ignition)
                                  {
                                      Input = input.ToFrozenDictionary();
                                      Ignition = ignition;
                                  }

                                  [NumosSerialize] private FrozenDictionary<GasProperties, Mole> Input { get; }
                                  [NumosSerialize] private float Ignition { get; }
                              }
                              """;

        const string catalog = """
                               temperature | Kelvin | global::System.Single | temperature=1
                               amount | Mole | global::System.Single | amount=1
                               """;

        GeneratorRunResult result = GeneratorHarness.RunState(out _, out var diagnostics, catalog, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(
            GeneratorHarness.GeneratedSource(result, "MyMod.Reaction.NumosState.g.cs"),
            Does.Contain("return new global::MyMod.Reaction(" + HasLocal("Input") + " ? " + FieldLocal("Input") + " : "));
    }

    [Test]
    public void SolverConfigurations_AreRegisteredByOneModuleInitializer()
    {
        const string source = """
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class Smoke : IAtmosSolverConfiguration
                              {
                                  public string Key => "my-mod/smoke";
                                  [NumosSerialize] public float Density { get; init; }
                              }

                              internal sealed partial record Fire([property: NumosSerialize] float Ignition) : IAtmosSolverConfiguration
                              {
                                  public string Key => "my-mod/fire";
                              }

                              public partial struct NotAConfiguration
                              {
                                  [NumosSerialize] public float Value;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string initializer = GeneratorHarness.GeneratedSource(result, StateGenerator.ModuleInitializerHintName);
        Assert.Multiple(() =>
        {
            Assert.That(initializer, Does.Contain("[global::System.Runtime.CompilerServices.ModuleInitializer]"));
            Assert.That(initializer, Does.Contain("\"CA2255\""));
            Assert.That(initializer, Does.Not.Contain("NotAConfiguration"));
            Assert.That(
                initializer.IndexOf("RegisterDefault<global::MyMod.Fire>();", StringComparison.Ordinal),
                Is.LessThan(
                        initializer.IndexOf(
                            "RegisterDefault<global::MyMod.Smoke>(static () => new global::MyMod.Smoke());",
                            StringComparison.Ordinal))
                    .And.GreaterThan(0));
        });
    }

    /// <summary>
    ///     The registry's default for a configuration is what <c>new T()</c> builds. Thus the initializer gives a
    ///     factory only where <c>new T()</c> compiles from outside the type and sets every required member.
    /// </summary>
    [Test]
    public void SolverConfigurationFactory_OnlyWhereNewTCompiles()
    {
        const string source = """
                              using System.Diagnostics.CodeAnalysis;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class Optional : IAtmosSolverConfiguration
                              {
                                  public Optional(float rate = 1f) => Rate = rate;
                                  public string Key => "my-mod/optional";
                                  [NumosSerialize] public float Rate { get; init; }
                              }

                              public sealed partial class Ambiguous : IAtmosSolverConfiguration
                              {
                                  public Ambiguous(float rate = 1f) => Rate = rate;
                                  public Ambiguous(int count = 1) => Rate = count;
                                  public string Key => "my-mod/ambiguous";
                                  [NumosSerialize] public float Rate { get; init; }
                              }

                              public sealed partial class Hidden : IAtmosSolverConfiguration
                              {
                                  private Hidden() { }
                                  public string Key => "my-mod/hidden";
                                  [NumosSerialize] public float Rate { get; init; }
                              }

                              public sealed partial class Required : IAtmosSolverConfiguration
                              {
                                  public string Key => "my-mod/required";
                                  [NumosSerialize] public required float Rate { get; init; }
                              }

                              public sealed partial class SetsRequired : IAtmosSolverConfiguration
                              {
                                  [SetsRequiredMembers]
                                  public SetsRequired() => Rate = 1f;
                                  public string Key => "my-mod/sets-required";
                                  [NumosSerialize] public required float Rate { get; init; }
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string initializer = GeneratorHarness.GeneratedSource(result, StateGenerator.ModuleInitializerHintName);
        Assert.Multiple(() =>
        {
            Assert.That(
                initializer,
                Does.Contain("RegisterDefault<global::MyMod.Optional>(static () => new global::MyMod.Optional());"));

            Assert.That(initializer, Does.Contain("RegisterDefault<global::MyMod.Ambiguous>();"));
            Assert.That(initializer, Does.Contain("RegisterDefault<global::MyMod.Hidden>();"));
            Assert.That(initializer, Does.Contain("RegisterDefault<global::MyMod.Required>();"));
            Assert.That(
                initializer,
                Does.Contain("RegisterDefault<global::MyMod.SetsRequired>(static () => new global::MyMod.SetsRequired());"));
        });
    }

    [Test]
    public void NoSolverConfigurations_NoModuleInitializer()
    {
        GeneratorRunResult result = GeneratorHarness.RunState(out _, out _, null, EveryShapeSource);
        Assert.That(
            result.GeneratedSources.Select(static source => source.HintName),
            Has.None.EqualTo(StateGenerator.ModuleInitializerHintName));
    }

    [TestCase("[NumosSerialize] public float Rate { get; init; }", true)]
    [TestCase("[NumosSerialize] public readonly Numos.Maths.Int3 Size;\npublic Settings(Numos.Maths.Int3 size) => Size = size;", true)]
    [TestCase(
        "[NumosSerialize] public System.Collections.Frozen.FrozenDictionary<GasProperties, float> Amounts { get; init; } = null!;",
        true)]
    [TestCase("[NumosSerialize] public System.Collections.Immutable.ImmutableArray<Inner> Inners { get; init; }", true)]
    [TestCase("[NumosSerialize] public float Rate { get; set; }", false)]
    [TestCase("[NumosSerialize] public float Rate;", false)]
    [TestCase("[NumosSerialize] public System.Collections.Generic.IReadOnlyList<float> Rates { get; init; } = [];", false)]
    [TestCase("[NumosSerialize] public float[] Rates { get; init; } = [];", false)]
    [TestCase("[NumosSerialize] public System.Collections.Immutable.ImmutableArray<Loose> Loose { get; init; }", false)]
    public void GeneratedSnapshot_IsTheInstanceOnlyWhenProvablyImmutable(string member, bool immutable)
    {
        string source = $$"""
                          using Numos.CoreSim;
                          using Numos.CoreSim.State;

                          namespace MyMod;

                          public readonly partial record struct Inner([property: NumosSerialize] float Value);

                          public partial struct Loose
                          {
                              [NumosSerialize] public float Value;
                          }

                          public sealed partial class Settings : IAtmosSolverConfiguration
                          {
                              public string Key => "my-mod/settings";

                              {{member}}
                          }
                          """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs");
        Assert.That(generated, Does.Contain("partial void OnSnapshot(global::Numos.CoreSim.IGasRegistry gases);"));
        if (immutable)
            Assert.That(generated, Does.Match(@"OnSnapshot\(gases\);\s+return this;").And.Not.Contain("StateBinarySink"));
        else
            Assert.That(generated, Does.Contain("var snapshot = ").And.Contain("snapshot.OnSnapshot(gases);"));
    }

    [Test]
    public void HandWrittenCreateSnapshot_Wins()
    {
        const string source = """
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class Settings : IAtmosSolverConfiguration
                              {
                                  public string Key => "my-mod/settings";
                                  [NumosSerialize] public float Rate { get; set; }
                                  public IAtmosSolverConfiguration CreateSnapshot(IGasRegistry gases) => new Settings { Rate = Rate };
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(
            GeneratorHarness.GeneratedSource(result, "MyMod.Settings.NumosState.g.cs"),
            Does.Not.Contain("CreateSnapshot").And.Not.Contain("OnSnapshot"));
    }

    [Test]
    public void WorldSolver_GetsAnInPlaceReaderAndNoConstructedOne()
    {
        const string source = """
                              using Numos.API;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class FireSolver : IAtmosWorldSolver
                              {
                                  [NumosScratch] private readonly System.Collections.Generic.List<int> _scratch = [];

                                  public FireSolver(int seed) => _ticks = seed;

                                  [NumosSerialize] public float IgnitionTemperature = 600f;
                                  [NumosSerialize] private int _ticks;
                                  [NumosSerialize] public GasProperties? Fuel { get; set; }

                                  public void Solve(AtmosWorldSolverContext context) => _ticks++;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Contain("partial class FireSolver : global::Numos.CoreSim.State.Advanced.INumosStateTarget"));
            Assert.That(
                generated,
                Does.Contain("void global::Numos.CoreSim.State.Advanced.INumosState.WriteState<TSink>(ref TSink sink)"));

            Assert.That(
                generated,
                Does.Contain(
                    "void global::Numos.CoreSim.State.Advanced.INumosStateTarget.ReadStateInto(" +
                    "ref global::Numos.CoreSim.State.Advanced.StateReader reader, global::Numos.CoreSim.IGasRegistry? gases)"));

            Assert.That(generated, Does.Contain("this._ticks);"));
            Assert.That(generated, Does.Match(@"if \(" + HasLocal("_ticks") + @"\)\s+this\._ticks = " + FieldLocal("_ticks") + ";"));
            Assert.That(generated, Does.Not.Contain("INumosState<").And.Not.Contain("new global::MyMod.FireSolver"));
        });

        // Every assignment comes after the read loop, so a payload that fails halfway changes nothing.
        int lastRead = generated.LastIndexOf("reader.EndObject();", StringComparison.Ordinal);
        int firstAssignment = generated.IndexOf("this._ticks = ", StringComparison.Ordinal);
        Assert.That(firstAssignment, Is.GreaterThan(lastRead));
    }

    [Test]
    public void WorldSolver_MutableCollections_AreRefilledInPlace()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Numos.API;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public readonly partial record struct Spark([property: NumosSerialize] int Cell, [property: NumosSerialize] float Heat);

                              public sealed partial class FireSolver : IAtmosWorldSolver
                              {
                                  [NumosSerialize] private readonly List<int> _log = [];
                                  [NumosSerialize] public HashSet<string> Seen { get; } = [];
                                  [NumosSerialize] public Dictionary<string, List<float>> History { get; init; } = new();
                                  [NumosSerialize] public List<Spark> Sparks = [];
                                  [NumosSerialize] public HashSet<int>? Maybe;
                                  [NumosSerialize] public float[] Weights = new float[4];

                                  public void Solve(AtmosWorldSolverContext context) => _log.Add(Sparks.Count);
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Warning), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                generated,
                Does.Contain(
                    "StateCodecs.UnmanagedList<global::System.Collections.Generic.List<int>, int, " +
                    "global::Numos.CoreSim.State.Advanced.StateCodecs.Int32>.Write(ref sink, this._log);"));

            Assert.That(generated, Does.Contain("StateCodecs.Set<global::System.Collections.Generic.HashSet<string>"));

            // Readonly, get-only, and init-only members have nothing to assign, so a null one fails before any write.
            Assert.That(generated, Does.Contain("if (" + HasLocal("_log") + " && this._log is null)"));
            Assert.That(generated, Does.Contain("if (" + HasLocal("History") + " && this.History is null)"));
            Assert.That(generated, Does.Not.Contain("this._log = ").And.Not.Contain("this.Seen = ").And.Not.Contain("this.History = "));

            Assert.That(generated, Does.Contain("this._log.Clear();"));
            Assert.That(generated, Does.Contain("this._log.AddRange(" + FieldLocal("_log") + ");"));
            Assert.That(generated, Does.Contain("this.Seen.UnionWith(" + FieldLocal("Seen") + ");"));
            Assert.That(generated, Does.Contain("this.History[entry.Key] = entry.Value;"));

            // An assignable member takes the decoded instance only when it holds none, or the data holds null.
            Assert.That(generated, Does.Contain("if (this.Sparks is null)"));
            Assert.That(generated, Does.Contain("if (" + FieldLocal("Maybe") + " is null || this.Maybe is null)"));
            Assert.That(
                generated,
                Does.Contain("if (this.Weights is not null && this.Weights.Length == " + FieldLocal("Weights") + ".Length)"));

            Assert.That(
                generated,
                Does.Contain(
                    "global::System.Array.Copy(" + FieldLocal("Weights") + ", this.Weights, " + FieldLocal("Weights") + ".Length);"));
        });

        int lastRead = generated.LastIndexOf("reader.EndObject();", StringComparison.Ordinal);
        int lastCheck = generated.LastIndexOf("throw new global::System.InvalidOperationException", StringComparison.Ordinal);
        int firstWrite = generated.IndexOf(".Clear();", StringComparison.Ordinal);
        Assert.That(lastRead, Is.LessThan(lastCheck));
        Assert.That(lastCheck, Is.LessThan(firstWrite));
    }

    [Test]
    public void WorldSolver_SortedCollections_AreWrittenLikeSetsAndRefilledInPlace()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using Numos.API;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class FireSolver : IAtmosWorldSolver
                              {
                                  [NumosSerialize] public SortedSet<string> Fuels { get; } = new(StringComparer.Ordinal);
                                  [NumosSerialize] private readonly SortedDictionary<int, List<float>> _history = new();

                                  public void Solve(AtmosWorldSolverContext context) => _history[Fuels.Count] = [];
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(output.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Warning), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosState.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(
                generated,
                Does.Contain(
                    "StateCodecs.Set<global::System.Collections.Generic.SortedSet<string>, string, " +
                    "global::Numos.CoreSim.State.Advanced.StateCodecs.String>.Write(ref sink, this.Fuels);"));

            Assert.That(
                generated,
                Does.Contain(
                    "StateCodecs.Dictionary<global::System.Collections.Generic.SortedDictionary<int, global::System.Collections.Generic.List<float>>"));

            // The restore keeps each instance, and with it the comparer that sets its order.
            Assert.That(generated, Does.Not.Contain("this.Fuels = ").And.Not.Contain("this._history = "));
            Assert.That(generated, Does.Contain("this.Fuels.Clear();"));
            Assert.That(generated, Does.Contain("this.Fuels.UnionWith(" + FieldLocal("Fuels") + ");"));
            Assert.That(generated, Does.Contain("this._history.Clear();"));
            Assert.That(generated, Does.Contain("this._history[entry.Key] = entry.Value;"));
        });
    }

    [Test]
    public void MutableCollection_ThatIsNotRestoredInPlace_IsUnsupported()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class Settings : IAtmosSolverConfiguration
                              {
                                  public string Key => "my-mod/settings";
                                  [NumosSerialize] public List<int> Cells { get; set; } = [];
                                  [NumosSerialize] public HashSet<int> Seen { get; set; } = [];
                                  [NumosSerialize] public SortedSet<int> Sorted { get; set; } = [];
                                  [NumosSerialize] public SortedDictionary<int, float> Rates { get; set; } = new();
                              }

                              public sealed partial class Entry
                              {
                                  [NumosSerialize] public Dictionary<int, List<int>> Nested { get; set; } = new();
                              }
                              """;

        GeneratorHarness.RunState(out _, out var diagnostics, null, source);
        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(Enumerable.Repeat("NUMOSSTATE007", 5)));
    }

    // A solver's constructors stay out of its cached declaration, so an edit to one does not run the generator again.
    // The constructor is last, so the edit moves no location the declaration holds.
    [Test]
    public void SolverConstructorEdit_LeavesTheStatePipelineCached()
    {
        const string template = """
                                using Numos.API;
                                using Numos.CoreSim.State;

                                namespace MyMod;

                                public sealed partial class FireSolver : IAtmosWorldSolver
                                {
                                    [NumosSerialize] public int Ticks;

                                    public void Solve(AtmosWorldSolverContext context) => Ticks++;

                                    public FireSolver(PARAMETERS) { }
                                }
                                """;

        CSharpParseOptions parseOptions = GeneratorHarness.ParseOptions();
        CSharpCompilation compilation = GeneratorHarness.CreateCompilation(parseOptions, template.Replace("PARAMETERS", ""));
        GeneratorDriver driver = GeneratorHarness.CreateDriver(parseOptions, trackSteps: true, generator: new StateGenerator());
        driver = driver.RunGenerators(compilation);

        SyntaxTree tree = compilation.SyntaxTrees.Single();
        CSharpCompilation edited = compilation.ReplaceSyntaxTree(
            tree,
            CSharpSyntaxTree.ParseText(template.Replace("PARAMETERS", "int seed = 0"), parseOptions, path: tree.FilePath));

        driver = driver.RunGenerators(edited);

        GeneratorRunResult result = driver.GetRunResult().Results.Single();
        Assert.That(result.Diagnostics, Is.Empty);
        Assert.That(
            RoslynTestSupport.InputReasons(result, StateGenerator.TypesStepName),
            Is.Not.Empty.And.All.Matches<IncrementalStepRunReason>(static reason =>
                reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged));

        Assert.That(
            RoslynTestSupport.SourceOutputReasons(result),
            Is.Not.Empty.And.All.EqualTo(IncrementalStepRunReason.Cached));
    }

    [Test]
    public void ScratchOnlySolver_GetsAResetAndNoStateInterface()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Numos.API;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class FireSolver : IAtmosWorldSolver
                              {
                                  [NumosScratch] private readonly List<int> _hot = new();
                                  [NumosScratch] private List<int> _queue;
                                  [NumosScratch] private int _cursor;
                                  [NumosScratch] public float Heat { get; set; }
                                  [NumosScratch] public HashSet<int> Seen { get; } = [];
                                  [NumosScratch] private int @event;
                                  [NumosScratch] private readonly ICollection<int> _bag = new List<int>();

                                  public void Solve(AtmosWorldSolverContext context)
                                  {
                                      _hot.Add(_queue.Count + _cursor + @event + _bag.Count + (int)Heat);
                                  }
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(
            result.GeneratedSources.Select(static generated => generated.HintName),
            Is.EqualTo(new[] { "MyMod.FireSolver.NumosScratch.g.cs" }));

        string generated = GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosScratch.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Contain("partial class FireSolver : global::Numos.CoreSim.State.Advanced.INumosScratchTarget"));
            Assert.That(generated, Does.Contain("void global::Numos.CoreSim.State.Advanced.INumosScratchTarget.ResetScratch()"));
            Assert.That(generated, Does.Contain("this._hot.Clear();"));
            Assert.That(generated, Does.Contain("this._queue = default!;"));
            Assert.That(generated, Does.Contain("this._cursor = default!;"));
            Assert.That(generated, Does.Contain("this.Heat = default!;"));
            Assert.That(generated, Does.Contain("this.Seen.Clear();"));
            Assert.That(generated, Does.Contain("this.@event = default!;"));
            Assert.That(generated, Does.Contain("this._bag.Clear();"));
            Assert.That(generated, Does.Not.Contain("INumosStateTarget"));
        });
    }

    [Test]
    public void SolverWithStateAndScratch_GetsBothFiles()
    {
        const string source = """
                              using Numos.API;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed partial class FireSolver : IAtmosWorldSolver
                              {
                                  [NumosSerialize] private int _ticks;
                                  [NumosScratch] private int _cursor;

                                  public void Solve(AtmosWorldSolverContext context) => _ticks += _cursor++;
                              }
                              """;

        GeneratorRunResult result = GeneratorHarness.RunState(out Compilation output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(
            result.GeneratedSources.Select(static generated => generated.HintName),
            Is.EquivalentTo(new[] { "MyMod.FireSolver.NumosState.g.cs", "MyMod.FireSolver.NumosScratch.g.cs" }));

        Assert.Multiple(() =>
        {
            Assert.That(
                GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosState.g.cs"),
                Does.Not.Contain("_cursor"));

            Assert.That(
                GeneratorHarness.GeneratedSource(result, "MyMod.FireSolver.NumosScratch.g.cs"),
                Does.Contain("this._cursor = default!;"));
        });
    }
}
