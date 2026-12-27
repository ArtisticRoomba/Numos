using System.Collections.Immutable;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.Solver;
using Numos.API.Generators.SolverDependency;
using Numos.API.Generators.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.API.Generators.Tests;

[TestFixture]
public sealed class SolverCommandGeneratorTests
{
    private const string HintName = "MyMod.Solver.NumosCommands.g.cs";

    private static string Solver(string members, string declaration = "public sealed partial class Solver : IAtmosWorldSolver")
    {
        return $$"""
                 using System.Collections.Generic;
                 using Numos.API;
                 using Numos.CoreSim;
                 using Numos.Maths;

                 namespace MyMod;

                 {{declaration}}
                 {
                     {{members}}

                     public void Solve(AtmosWorldSolverContext context)
                     {
                     }
                 }
                 """;
    }

    private static GeneratorRunResult[] Run(
        out Compilation output, out ImmutableArray<Diagnostic> diagnostics, string? unitsCatalog, params string[] sources)
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = GeneratorHarness.CreateCompilation(parseOptions, sources);
        ImmutableArray<AdditionalText> additionalTexts = unitsCatalog is null
            ? []
            : [new InMemoryAdditionalText("Test.magnitudo", unitsCatalog)];

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [
                new SolverCommandGenerator().AsSourceGenerator(),
                new StateGenerator().AsSourceGenerator(),
                new SolverDependencyGenerator().AsSourceGenerator(),
                new AtmosSolverGenerator().AsSourceGenerator()
            ],
            additionalTexts,
            parseOptions);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics);
        return driver.GetRunResult().Results.ToArray();
    }

    private static string[] CommandIds(params string[] sources)
    {
        Run(out _, out ImmutableArray<Diagnostic> diagnostics, null, sources);
        return GeneratorHarness.Ids(
            diagnostics.Where(static diagnostic => diagnostic.Id.StartsWith("NUMOSCOMMAND", StringComparison.Ordinal)));
    }

    private static string CommandSource(GeneratorRunResult[] results)
    {
        return GeneratorHarness.GeneratedSource(results[0], HintName);
    }

    [Test]
    public void EverySupportedParameterKind_CompilesAndRoundTrips()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Numos.API;
                              using Numos.CoreSim;
                              using Numos.CoreSim.State;
                              using Numos.Maths;

                              namespace MyMod;

                              public enum Mode : short { Off, On }

                              public sealed partial class Settings
                              {
                                  [NumosSerialize] public float Rate { get; set; }
                              }

                              public sealed partial class Solver : IAtmosWorldSolver
                              {
                                  [SolverCommand]
                                  public partial void Everything(
                                      bool flag, byte b, short s, int i, long l, uint u, float f, double d, string text,
                                      string? maybe, int? count, Int3 position, Mode mode, GasProperties gas,
                                      AtmosCellRef cell, AtmosChunkHandle chunk, AtmosSimulationId simulation, Settings settings,
                                      int[] numbers, IReadOnlyList<string> names, IReadOnlyDictionary<string, float> weights,
                                      IReadOnlySet<int> set);

                                  [SolverCommand("Old")]
                                  internal partial void Renamed();

                                  public void Solve(AtmosWorldSolverContext context)
                                  {
                                  }

                                  private void ApplyEverything(
                                      bool flag, byte b, short s, int i, long l, uint u, float f, double d, string text,
                                      string? maybe, int? count, Int3 position, Mode mode, GasProperties gas,
                                      AtmosCellRef cell, AtmosChunkHandle chunk, AtmosSimulationId simulation, Settings settings,
                                      int[] numbers, IReadOnlyList<string> names, IReadOnlyDictionary<string, float> weights,
                                      IReadOnlySet<int> set)
                                  {
                                  }

                                  private void ApplyRenamed()
                                  {
                                  }
                              }
                              """;

        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        string generated = CommandSource(results);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(generated, Does.Contain("internal partial void Renamed()"));
            Assert.That(generated, Does.Contain("__numosScope.Complete(" + FieldIds.Compute("Old") + ", __numosPayload);"));
            Assert.That(generated, Does.Contain("case " + FieldIds.Compute("Everything") + ":"));
            Assert.That(generated, Does.Contain("NumosState.RegisterFieldNames("));
        });
    }

    [Test]
    public void QuantityAliasParameter_ResolvesThroughTheUnitsCatalog()
    {
        // Without the Magnitudo generator the alias stays an error type, as it does inside Numos.CoreSim.
        string source = Solver(
            """
            [SolverCommand]
            public partial void Heat(Kelvin temperature);

            private void ApplyHeat(Kelvin temperature)
            {
            }
            """);

        const string catalog = """
                               temperature | Kelvin | global::System.Single | temperature=1
                               """;

        GeneratorRunResult[] results = Run(out _, out ImmutableArray<Diagnostic> diagnostics, catalog, source);
        string generated = CommandSource(results);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics.Where(static diagnostic => diagnostic.Id.StartsWith("NUMOS", StringComparison.Ordinal)), Is.Empty);
            Assert.That(generated, Does.Contain("public partial void Heat(Kelvin temperature)"));
            Assert.That(
                generated,
                Does.Contain("global::Numos.CoreSim.State.Advanced.StateCodecs.Single.Write(ref __numosSink, temperature);"));

            Assert.That(generated, Does.Contain("float field" + FieldIds.Compute("temperature") + " = default!;"));
        });
    }

    [Test]
    public void SolverWithEveryOtherGenerator_Compiles()
    {
        const string source = """
                              using Numos.API;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public interface IEvents
                              {
                              }

                              [AtmosSolver("my-mod/solver", Interval = 2)]
                              public sealed partial class Solver : IAtmosWorldSolver
                              {
                                  [NumosSerialize] public int Count;

                                  [SolverDependency(Optional = true)]
                                  private partial IEvents? Events { get; }

                                  [SolverCommand]
                                  public partial void Bump(int amount);

                                  public void Solve(AtmosWorldSolverContext context)
                                  {
                                  }

                                  private void ApplyBump(int amount)
                                  {
                                      Count += amount;
                                  }
                              }
                              """;

        Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        });
    }

    [Test]
    public void NonPartialClass_ReportsNumosCommand001AndGeneratesNothing()
    {
        GeneratorRunResult[] results = Run(
            out _,
            out ImmutableArray<Diagnostic> diagnostics,
            null,
            Solver(
                "[SolverCommand] public partial void Go(); private void ApplyGo() { }",
                "public sealed class Solver : IAtmosWorldSolver"));

        Assert.Multiple(() =>
        {
            Assert.That(
                GeneratorHarness.Ids(diagnostics.Where(static d => d.Id.StartsWith("NUMOSCOMMAND", StringComparison.Ordinal))),
                Is.EqualTo(new[] { "NUMOSCOMMAND001" }));

            Assert.That(results[0].GeneratedSources, Is.Empty);
        });
    }

    [Test]
    public void NonPartialContainingType_ReportsNumosCommand001()
    {
        const string source = """
                              using Numos.API;

                              namespace MyMod;

                              public class Outer
                              {
                                  public sealed partial class Solver : IAtmosWorldSolver
                                  {
                                      [SolverCommand] public partial void Go();
                                      private void ApplyGo() { }
                                      public void Solve(AtmosWorldSolverContext context) { }
                                  }
                              }
                              """;

        Run(out _, out ImmutableArray<Diagnostic> diagnostics, null, source);
        var diagnostic = diagnostics.Single(static d => d.Id == "NUMOSCOMMAND001");
        Assert.That(diagnostic.GetMessage(), Does.Contain("'MyMod.Outer'").And.Contain("not partial"));
    }

    [Test]
    public void ClassThatIsNotASolver_ReportsNumosCommand001()
    {
        string[] ids = CommandIds(
            Solver("[SolverCommand] public partial void Go(); private void ApplyGo() { }", "public sealed partial class Solver"));

        Assert.That(ids, Is.EqualTo(new[] { "NUMOSCOMMAND001" }));
    }

    [Test]
    public void Struct_ReportsNumosCommand001()
    {
        const string source = """
                              using Numos.API;

                              namespace MyMod;

                              public partial struct Solver
                              {
                                  [SolverCommand] public partial void Go();
                                  private void ApplyGo() { }
                              }
                              """;

        Assert.That(CommandIds(source), Is.EqualTo(new[] { "NUMOSCOMMAND001" }));
    }

    [TestCase("[SolverCommand] public static partial void Go(); private static void ApplyGo() { }")]
    [TestCase("[SolverCommand] public partial int Go(); private void ApplyGo() { }")]
    [TestCase("[SolverCommand] public partial void Go<T>(); private void ApplyGo() { }")]
    [TestCase("[SolverCommand] public void Go() { } private void ApplyGo() { }")]
    [TestCase("[SolverCommand] public partial void Go(); public partial void Go() { } private void ApplyGo() { }")]
    public void MethodThatIsNotAPartialVoidDeclaration_ReportsNumosCommand002(string members)
    {
        Assert.That(CommandIds(Solver(members)), Does.Contain("NUMOSCOMMAND002"));
    }

    [TestCase("ref int value", "by ref")]
    [TestCase("out int value", "by ref")]
    [TestCase("in int value", "by ref")]
    [TestCase("params int[] value", "params")]
    [TestCase("System.IO.Stream value", "state schema")]
    [TestCase("System.Action value", "state schema")]
    public void UnsupportedParameter_ReportsNumosCommand003WithTheParameterName(string parameter, string reason)
    {
        string source = Solver(
            $"[SolverCommand] public partial void Go({parameter}); private void ApplyGo({parameter}) {{ value = default!; }}");

        Run(out _, out ImmutableArray<Diagnostic> diagnostics, null, source);
        var diagnostic = diagnostics.First(static d => d.Id == "NUMOSCOMMAND003");
        Assert.That(diagnostic.GetMessage(), Does.Contain("'value'").And.Contain(reason));
    }

    [TestCase("")]
    [TestCase("private void ApplyGo(float amount) { }")]
    [TestCase("private void ApplyGo(int amount, int extra) { }")]
    [TestCase("private static void ApplyGo(int amount) { }")]
    [TestCase("private void ApplyGo(ref int amount) { }")]
    public void MissingOrMismatchedApply_ReportsNumosCommand004(string apply)
    {
        string[] ids = CommandIds(Solver("[SolverCommand] public partial void Go(int amount); " + apply));
        Assert.That(ids, Is.EqualTo(new[] { "NUMOSCOMMAND004" }));
    }

    [TestCase("private void ApplyGo(AtmosWorld world, float amount) { }")]
    [TestCase("private void ApplyGo(int amount, AtmosWorld world) { }")]
    [TestCase("private void ApplyGo(in AtmosWorld world, int amount) { }")]
    [TestCase("private void ApplyGo(AtmosConfig world, int amount) { }")]
    public void ApplyWithAMisplacedOrWrongWorld_ReportsNumosCommand004(string apply)
    {
        string[] ids = CommandIds(Solver("[SolverCommand] public partial void Go(int amount); " + apply));
        Assert.That(ids, Is.EqualTo(new[] { "NUMOSCOMMAND004" }));
    }

    [Test]
    public void MissingApply_NamesBothAcceptedShapes()
    {
        Run(
            out _,
            out ImmutableArray<Diagnostic> diagnostics,
            null,
            Solver("[SolverCommand] public partial void Go(int amount, float rate);"));

        var diagnostic = diagnostics.Single(static d => d.Id == "NUMOSCOMMAND004");
        Assert.That(
            diagnostic.GetMessage(),
            Does.Contain("'ApplyGo(int, float)'").And.Contain("'ApplyGo(AtmosWorld, int, float)'"));
    }

    [Test]
    public void ApplyWithoutTheWorld_GetsOnlyTheArguments()
    {
        string source = Solver("[SolverCommand] public partial void Go(int amount); private void ApplyGo(int amount) { }");
        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        string generated = CommandSource(results);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(generated, Does.Contain("this.ApplyGo(amount);"));
            Assert.That(generated, Does.Contain("this.ApplyGo(field" + FieldIds.Compute("amount") + ");"));
            Assert.That(generated, Does.Not.Contain("__numosScope.World"));
        });
    }

    [Test]
    public void Dispatch_SkipsUnknownFieldsDefaultsMissingArgumentsAndRejectsIncompleteObjects()
    {
        string source = Solver(
            """
            [SolverCommand] public partial void Zero();
            [SolverCommand] public partial void One(int value);
            [SolverCommand] public partial void Two(int value, int missing);
            [Numos.CoreSim.State.NumosIgnore] public int Total;
            private void ApplyZero() => Total++;
            private void ApplyOne(int value) => Total += value;
            private void ApplyTwo(int value, int missing) => Total += value + missing;
            """);
        Run(out var output, out var diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);

        var sink = new StateBinarySink();
        sink.BeginObject();
        sink.BeginField(1);
        sink.WriteInt32(999);
        sink.EndField();
        sink.BeginField(NumosState.FieldId("value"));
        sink.WriteInt32(7);
        sink.EndField();
        sink.EndObject();
        byte[] payload = sink.WrittenSpan.ToArray();

        WithGeneratedSolver(output, solver =>
        {
            foreach (string name in new[] { "Zero", "One", "Two" })
            {
                int id = NumosState.FieldId(name);
                Assert.That(solver.InvokeCommand(id, payload, null!, out var thrown), Is.True);
                Assert.That(thrown, Is.Null);
                Assert.That(() => solver.InvokeCommand(id, payload.AsSpan(0, payload.Length - 1), null!, out _),
                    Throws.TypeOf<InvalidDataException>());
                Assert.That(() => solver.InvokeCommand(id, [.. payload, 0], null!, out _),
                    Throws.TypeOf<InvalidDataException>());
            }

            Assert.That(solver.GetType().GetField("Total")!.GetValue(solver), Is.EqualTo(15));
        });
    }

    [Test]
    public void ThrowFromApply_IsRecordedAsThrownLiveAndHandedBackOnReplay()
    {
        string source = Solver("[SolverCommand] public partial void Go(int amount); private void ApplyGo(int amount) { }");
        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        string generated = Regex.Replace(CommandSource(results), @"\s+", " ");
        int id = FieldIds.Compute("Go");
        string field = "field" + FieldIds.Compute("amount");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);

            // Only Apply is in the try block. If Enter or the encoding throws, the scope records nothing.
            Assert.That(
                generated,
                Does.Contain(
                    "__numosPayload = __numosSink.WrittenSpan.ToArray(); } try { this.ApplyGo(amount); } " +
                    "catch (global::System.Exception __numosException) { " +
                    "__numosScope.CompleteThrown(" +
                    id +
                    ", __numosPayload, __numosException); throw; } " +
                    "__numosScope.Complete(" +
                    id +
                    ", __numosPayload); }"));

            // The dispatch throws on a decode failure. Through the thrown parameter, it returns only the exception
            // that Apply threw.
            Assert.That(
                generated,
                Does.Contain(
                    "has trailing data.\"); thrown = null; try { this.ApplyGo(" +
                    field +
                    "); } " +
                    "catch (global::System.Exception exception) { thrown = exception; } return true; }"));

            Assert.That(generated, Does.Contain("default: thrown = null; return false;"));
        });
    }

    [Test]
    public void ApplyWithALeadingWorld_GetsTheScopeWorldLiveAndOnReplay()
    {
        string source = Solver(
            """
            [SolverCommand] public partial void Go(int amount);
            [SolverCommand] public partial void Stop();
            private void ApplyGo(AtmosWorld world, int amount) { }
            private void ApplyStop(AtmosWorld world) { }
            """);

        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        string generated = CommandSource(results);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(generated, Does.Contain("this.ApplyGo(__numosScope.World, amount);"));
            Assert.That(generated, Does.Contain("this.ApplyGo(__numosScope.World, field" + FieldIds.Compute("amount") + ");"));
            Assert.That(generated, Does.Contain("this.ApplyStop(__numosScope.World);"));

            // The world is not an argument on the wire.
            Assert.That(generated, Does.Not.Contain("Write(ref __numosSink, __numosScope"));
        });
    }

    [Test]
    public void ApplyInBothShapes_PrefersTheOneWithTheWorld()
    {
        string source = Solver(
            """
            [SolverCommand] public partial void Go(int amount);
            private void ApplyGo(int amount) { }
            private void ApplyGo(AtmosWorld world, int amount) { }
            """);

        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(CommandSource(results), Does.Contain("this.ApplyGo(__numosScope.World, amount);"));
        });
    }

    [Test]
    public void TwoCommandsWithOneWireName_ReportNumosCommand005AndGenerateNeither()
    {
        string source = Solver(
            """
            [SolverCommand] public partial void Go();
            [SolverCommand("Go")] public partial void Run();
            [SolverCommand] public partial void Stay();
            private void ApplyGo() { }
            private void ApplyRun() { }
            private void ApplyStay() { }
            """);

        GeneratorRunResult[] results = Run(out _, out ImmutableArray<Diagnostic> diagnostics, null, source);
        string generated = CommandSource(results);
        Assert.Multiple(() =>
        {
            Assert.That(
                GeneratorHarness.Ids(diagnostics.Where(static d => d.Id.StartsWith("NUMOSCOMMAND", StringComparison.Ordinal))),
                Is.EqualTo(new[] { "NUMOSCOMMAND005" }));

            Assert.That(generated, Does.Contain("partial void Stay()"));
            Assert.That(generated, Does.Not.Contain("partial void Go()"));
        });
    }

    [TestCase("\"\"")]
    [TestCase("\"  \"")]
    [TestCase("null!")]
    public void BlankWireName_ReportsNumosCommand006(string wireName)
    {
        string[] ids = CommandIds(Solver($"[SolverCommand({wireName})] public partial void Go(); private void ApplyGo() {{ }}"));
        Assert.That(ids, Is.EqualTo(new[] { "NUMOSCOMMAND006" }));
    }

    private const string BaseSolver = """
                                      using Numos.API;

                                      namespace MyMod;

                                      public partial class BurnerBase : IAtmosWorldSolver
                                      {
                                          [SolverCommand] public partial void Heat(int amount);

                                          public void Solve(AtmosWorldSolverContext context)
                                          {
                                          }

                                          private void ApplyHeat(int amount) { }
                                      }
                                      """;

    private const string DerivedSolver = """
                                         using Numos.API;

                                         namespace MyMod;

                                         public sealed partial class Burner : BurnerBase
                                         {
                                             [SolverCommand] public partial void Cool(int amount);

                                             private void ApplyCool(int amount) { }
                                         }
                                         """;

    [Test]
    public void ClassWithoutCommandsInItsBases_ImplementsTheInterfaceAndIntroducesTheHook()
    {
        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, BaseSolver);
        string generated = GeneratorHarness.GeneratedSource(results[0], "MyMod.BurnerBase.NumosCommands.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(generated, Does.Contain(": global::Numos.API.IAtmosSolverCommands"));
            Assert.That(generated, Does.Contain("protected virtual bool InvokeSolverCommand("));
            Assert.That(generated, Does.Contain("return false;"));
        });

        GeneratorRunResult[] sealedResults = Run(
            out _,
            out _,
            null,
            Solver("[SolverCommand] public partial void Go(); private void ApplyGo() { }"));

        Assert.That(CommandSource(sealedResults), Does.Contain("private bool InvokeSolverCommand("));
    }

    [TestCase("string id, int index, object source, out string message")]
    [TestCase("int id, ReadOnlySpan<int> payload, IGasRegistry gases, out Exception? thrown")]
    [TestCase("int id, ReadOnlySpan<byte> payload, object gases, out Exception? thrown")]
    [TestCase("int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out object thrown")]
    [TestCase("ref int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown")]
    [TestCase("int id, ReadOnlySpan<byte> payload, IGasRegistry gases, ref Exception? thrown")]
    public void UnrelatedBaseOverload_IntroducesDispatch(string parameters)
    {
        string parent = $$"""
                          using System;
                          using Numos.CoreSim;
                          namespace MyMod;
                          public class Parent
                          {
                              protected virtual bool InvokeSolverCommand({{parameters}}) => throw new Exception();
                          }
                          """;
        string child = Solver(
            "[SolverCommand] public partial void Reset(); private void ApplyReset() { }",
            "public sealed partial class Solver : Parent, IAtmosWorldSolver");

        var results = Run(out var output, out var diagnostics, null, parent, child);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(CommandSource(results), Does.Contain("private bool InvokeSolverCommand("));
    }

    [TestCase("protected sealed override bool", true)]
    [TestCase("protected new bool", true)]
    [TestCase("protected new static bool", false)]
    [TestCase("protected new virtual ref bool", false)]
    [TestCase("protected new virtual ref readonly bool", false)]
    [TestCase("protected new virtual int", false)]
    public void CloserMatchingMethod_PreventsOverrideOfAncestor(string modifiers, bool callsBase)
    {
        const string parameters = "(int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown)";
        string body = callsBase ? "{ thrown = null; return id == 42; }" : "=> throw new Exception();";
        string parent = $$"""
                          using System;
                          using Numos.CoreSim;
                          namespace MyMod;
                          public class Ancestor
                          {
                              protected virtual bool InvokeSolverCommand{{parameters}} => throw new Exception();
                          }
                          public class Parent : Ancestor
                          {
                              {{modifiers}} InvokeSolverCommand{{parameters}} {{body}}
                          }
                          """;
        string child = Solver(
            "[SolverCommand] public partial void Reset(); private void ApplyReset() { }",
            "public sealed partial class Solver : Parent, IAtmosWorldSolver");

        var results = Run(out var output, out var diagnostics, null, parent, child);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        Assert.That(CommandSource(results), Does.Contain(": global::Numos.API.IAtmosSolverCommands"));
        Assert.That(output.GetDiagnostics().Select(static d => d.Id), Has.None.EqualTo("CS0108").And.None.EqualTo("CS0114"));

        WithGeneratedSolver(output, solver =>
        {
            Assert.That(solver.InvokeCommand(42, [], null!, out var thrown), Is.EqualTo(callsBase));
            Assert.That(thrown, Is.Null);
        });
    }

    [TestCase("protected new static bool", "=> throw new Exception();")]
    [TestCase("protected new virtual ref bool", "=> throw new Exception();")]
    [TestCase("protected new virtual ref readonly bool", "=> throw new Exception();")]
    [TestCase("protected new virtual int", "=> throw new Exception();")]
    [TestCase("protected abstract override bool", ";")]
    public void HiddenInheritedCommand_ReportsNumosCommand007OncePerSolver(string modifiers, string body)
    {
        string middle = $$"""
                          using System;
                          using Numos.CoreSim;
                          namespace MyMod;
                          public abstract class Parent : BurnerBase
                          {
                              {{modifiers}} InvokeSolverCommand(
                                  int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown) {{body}}
                          }
                          """;
        const string child = """
                             using Numos.API;
                             namespace MyMod;
                             public sealed partial class Solver : Parent
                             {
                                 [SolverCommand] public partial void Reset();
                                 private void ApplyReset() { }
                                 [SolverCommand] public partial void Cool();
                                 private void ApplyCool() { }
                             }
                             """;

        Run(out _, out var diagnostics, null, BaseSolver, middle, child);
        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCOMMAND007" }));
        Assert.That(diagnostics[0].GetMessage(),
            Does.Contain("MyMod.Solver").And.Contain("MyMod.BurnerBase.Heat").And.Contain("InvokeSolverCommand"));
    }

    [TestCase("long", true)]
    [TestCase("string", false)]
    [TestCase("byte", false)]
    public void IntermediateOverload_ReportsOnlyCallsThatBypassTheBaseHook(string idType, bool blocksReplay)
    {
        static string Overload(string declaration, string parameterType) =>
            $$"""
              using System;
              using Numos.CoreSim;
              namespace MyMod;
              public class {{declaration}}
              {
                  protected bool InvokeSolverCommand(
                      {{parameterType}} id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown) =>
                      throw new Exception();
              }
              """;

        // The generated hook on BurnerBase takes precedence over the applicable overload on Root.
        string root = Overload("Root", "double");
        string middle = Overload("Parent : BurnerBase", idType);
        string parent = BaseSolver.Replace(": IAtmosWorldSolver", ": Root, IAtmosWorldSolver");
        string child = DerivedSolver.Replace("Burner : BurnerBase", "Solver : Parent");
        Run(out var output, out var diagnostics, null, root, parent, middle, child);
        if (blocksReplay)
        {
            Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCOMMAND007" }));
            return;
        }

        Assert.That(diagnostics, Is.Empty);
        WithGeneratedSolver(output, solver =>
        {
            var sink = new StateBinarySink();
            sink.BeginObject();
            sink.EndObject();
            Assert.That(solver.InvokeCommand(NumosState.FieldId("Heat"), sink.WrittenSpan, null!, out _), Is.True);
        });
    }

    private static void WithGeneratedSolver(Compilation output, Action<IAtmosSolverCommands> test, MemoryStream? library = null)
    {
        using var image = new MemoryStream();
        var emit = output.Emit(image);
        Assert.That(emit.Success, Is.True, string.Join("\n", emit.Diagnostics));
        var context = new AssemblyLoadContext("CommandDispatch", isCollectible: true);
        try
        {
            if (library is not null)
            {
                library.Position = 0;
                context.LoadFromStream(library);
            }

            image.Position = 0;
            var assembly = context.LoadFromStream(image);
            var solver = (IAtmosSolverCommands)Activator.CreateInstance(assembly.GetType("MyMod.Solver", true)!)!;
            test(solver);
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase("protected internal", "Unrelated", "protected override")]
    [TestCase("internal", "Unrelated", "private")]
    [TestCase("private protected", "Unrelated", "private")]
    [TestCase("protected internal", "Friend", "protected internal override")]
    [TestCase("internal", "Friend", "internal override")]
    [TestCase("private protected", "Friend", "private protected override")]
    public void ReferencedBase_OverridesOnlyVisibleHooks(string accessibility, string assembly, string expected)
    {
        string parent = $$"""
                          using System;
                          using Numos.CoreSim;
                          [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Friend")]
                          namespace MyMod;
                          public class Parent
                          {
                              {{accessibility}} virtual bool InvokeSolverCommand(
                                  int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown) =>
                                  throw new Exception();
                          }
                          """;
        string child = Solver(
            "[SolverCommand] public partial void Reset(); private void ApplyReset() { }",
            "public sealed partial class Solver : Parent, IAtmosWorldSolver");
        var options = GeneratorHarness.ParseOptions();
        var reference = RoslynTestSupport.EmitToReference(GeneratorHarness.CreateCompilation(options, parent));
        var compilation = GeneratorHarness.CreateCompilation(options, [reference], child).WithAssemblyName(assembly);
        var result = GeneratorHarness.CreateDriver(options, generator: new SolverCommandGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics)
            .GetRunResult().Results.Single();

        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        string generated = GeneratorHarness.GeneratedSource(result, HintName);
        Assert.That(generated, Does.Contain(expected + " bool InvokeSolverCommand("));
        Assert.That(generated, Does.Contain(": global::Numos.API.IAtmosSolverCommands"));
    }

    [Test]
    public void DerivedClassWithCommands_OverridesTheBaseDispatchAndFallsBackToIt()
    {
        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, BaseSolver, DerivedSolver);
        string generated = GeneratorHarness.GeneratedSource(results[0], "MyMod.Burner.NumosCommands.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(generated, Does.Not.Contain("IAtmosSolverCommands"));
            Assert.That(generated, Does.Contain("protected override bool InvokeSolverCommand("));
            Assert.That(generated, Does.Contain("case " + FieldIds.Compute("Cool") + ":"));
            Assert.That(generated, Does.Contain("return base.InvokeSolverCommand(command, payload, gases, out thrown);"));
        });
    }

    [TestCase("public virtual", "public")]
    [TestCase("internal virtual", "internal")]
    [TestCase("protected internal virtual", "protected internal")]
    [TestCase("private protected virtual", "private protected")]
    [TestCase("public", "protected")]
    public void GeneratedBaseHook_InheritsAccessibilityOnlyWhenOverriding(string modifiers, string expected)
    {
        string root = $$"""
                        using System;
                        using Numos.CoreSim;
                        namespace MyMod;
                        public class Root
                        {
                            {{modifiers}} bool InvokeSolverCommand(
                                int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown) =>
                                throw new Exception();
                        }
                        """;
        string middle = BaseSolver.Replace(": IAtmosWorldSolver", ": Root, IAtmosWorldSolver");
        var results = Run(out var output, out var diagnostics, null, root, middle, DerivedSolver);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);
        string generated = GeneratorHarness.GeneratedSource(results[0], "MyMod.Burner.NumosCommands.g.cs");
        Assert.That(generated, Does.Contain(expected + " override bool InvokeSolverCommand("));
    }

    [Test]
    public void AbstractBaseHook_OverridesWithoutABaseCall()
    {
        // An abstract hook has no body, so a fallback to base.InvokeSolverCommand would not compile (CS0205).
        const string source = """
                              using System;
                              using Numos.API;
                              using Numos.CoreSim;

                              namespace MyMod;

                              public abstract class HandWrittenBase : IAtmosWorldSolver, IAtmosSolverCommands
                              {
                                  bool IAtmosSolverCommands.InvokeCommand(
                                      int command, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown)
                                  {
                                      return InvokeSolverCommand(command, payload, gases, out thrown);
                                  }

                                  protected abstract bool InvokeSolverCommand(
                                      int command, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown);

                                  public void Solve(AtmosWorldSolverContext context)
                                  {
                                  }
                              }

                              public sealed partial class Burner : HandWrittenBase
                              {
                                  [SolverCommand] public partial void Cool(int amount);

                                  private void ApplyCool(int amount) { }
                              }
                              """;

        GeneratorRunResult[] results = Run(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        string generated = GeneratorHarness.GeneratedSource(results[0], "MyMod.Burner.NumosCommands.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(generated, Does.Contain("protected override bool InvokeSolverCommand("));
            Assert.That(generated, Does.Not.Contain("base.InvokeSolverCommand"));
        });
    }

    [TestCase("protected new static", "int")]
    [TestCase("protected", "long")]
    public void ReferencedBaseWithPrivateCommands_ReportsBlockedDispatch(string modifiers, string idType)
    {
        string parent = BaseSolver.Replace("public partial void Heat", "private partial void Heat");
        Run(out var library, out var libraryDiagnostics, null, parent);
        Assert.That(libraryDiagnostics, Is.Empty);
        var reference = RoslynTestSupport.EmitToReference(library);
        string middle = $$"""
                          using System;
                          using Numos.CoreSim;
                          namespace MyMod;
                          public class Parent : BurnerBase
                          {
                              {{modifiers}} bool InvokeSolverCommand(
                                  {{idType}} id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown) =>
                                  throw new Exception();
                          }
                          """;
        string child = DerivedSolver.Replace("Burner : BurnerBase", "Solver : Parent");
        var options = GeneratorHarness.ParseOptions();
        var compilation = GeneratorHarness.CreateCompilation(options, [reference], middle, child);
        Assert.That(compilation.GetTypeByMetadataName("MyMod.BurnerBase")!.GetMembers("Heat"), Is.Empty);
        GeneratorHarness.CreateDriver(options, generator: new SolverCommandGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);
        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCOMMAND007" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("MyMod.BurnerBase"));
    }

    [Test]
    public void ReferencedBaseWithNewVirtualHook_DispatchesToTheDerivedOverride()
    {
        const string middle = """
                              using System;
                              using Numos.CoreSim;
                              namespace MyMod;

                              public class Parent : BurnerBase
                              {
                                  protected new virtual bool InvokeSolverCommand(
                                      int id, ReadOnlySpan<byte> payload, IGasRegistry gases, out Exception? thrown)
                                  {
                                      thrown = null;
                                      return id == 42 || base.InvokeSolverCommand(id, payload, gases, out thrown);
                                  }
                              }
                              """;
        Run(out var library, out var libraryDiagnostics, null, BaseSolver, middle);
        Assert.That(libraryDiagnostics, Is.Empty);
        using var image = new MemoryStream();
        var emit = library.Emit(image);
        Assert.That(emit.Success, Is.True, string.Join("\n", emit.Diagnostics));

        var options = GeneratorHarness.ParseOptions();
        var reference = MetadataReference.CreateFromImage(image.ToArray());
        string child = DerivedSolver.Replace("Burner : BurnerBase", "Solver : Parent");
        var compilation = GeneratorHarness.CreateCompilation(options, [reference], child);
        GeneratorHarness.CreateDriver(options, generator: new SolverCommandGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.That(diagnostics, Is.Empty);

        WithGeneratedSolver(output, solver =>
        {
            var sink = new StateBinarySink();
            sink.BeginObject();
            sink.EndObject();
            foreach (int id in new[] { NumosState.FieldId("Cool"), 42, NumosState.FieldId("Heat") })
            {
                Assert.That(solver.InvokeCommand(id, sink.WrittenSpan, null!, out var thrown), Is.True, $"Command {id}");
                Assert.That(thrown, Is.Null);
            }
        }, image);
    }

    [Test]
    public void DerivedFromAReferencedAssembly_OverridesItsGeneratedHook()
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        Compilation library = GeneratorHarness.CreateCompilation(parseOptions, BaseSolver);
        CSharpGeneratorDriver.Create([new SolverCommandGenerator().AsSourceGenerator()], parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(library, out library, out ImmutableArray<Diagnostic> libraryDiagnostics);

        Assert.That(libraryDiagnostics, Is.Empty);
        var reference = RoslynTestSupport.EmitToReference(library);

        GeneratorRunResult RunDerived(string source, out Compilation output, out ImmutableArray<Diagnostic> diagnostics)
        {
            var compilation = GeneratorHarness.CreateCompilation(parseOptions, [reference], source);
            return CSharpGeneratorDriver.Create([new SolverCommandGenerator().AsSourceGenerator()], parseOptions: parseOptions)
                .RunGeneratorsAndUpdateCompilation(compilation, out output, out diagnostics)
                .GetRunResult().Results[0];
        }

        var result = RunDerived(DerivedSolver, out var output, out ImmutableArray<Diagnostic> diagnostics);
        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Is.Empty);
            Assert.That(GeneratorHarness.Errors(output), Is.Empty);
            Assert.That(
                GeneratorHarness.GeneratedSource(result, "MyMod.Burner.NumosCommands.g.cs"),
                Does.Contain("protected override bool InvokeSolverCommand("));
        });

        string clashing = DerivedSolver.Replace(
            "[SolverCommand] public partial void Cool(int amount);",
            "[SolverCommand] public partial void Cool(int amount); [SolverCommand(\"Heat\")] public partial void Warm(); private void ApplyWarm() { }");

        RunDerived(clashing, out _, out diagnostics);
        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSCOMMAND005" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("'MyMod.BurnerBase.Heat'").And.Contain("'MyMod.Burner.Warm'"));
    }

    [Test]
    public void DerivedCommandWithABaseCommandId_ReportsNumosCommand005AndKeepsTheBaseCommand()
    {
        string derived = DerivedSolver.Replace(
            "[SolverCommand] public partial void Cool(int amount);",
            "[SolverCommand] public partial void Cool(int amount); [SolverCommand(\"Heat\")] public partial void Warm(); private void ApplyWarm() { }");

        GeneratorRunResult[] results = Run(out _, out ImmutableArray<Diagnostic> diagnostics, null, BaseSolver, derived);
        Diagnostic[] commands = diagnostics.Where(static d => d.Id.StartsWith("NUMOSCOMMAND", StringComparison.Ordinal)).ToArray();
        string generated = GeneratorHarness.GeneratedSource(results[0], "MyMod.Burner.NumosCommands.g.cs");
        string baseGenerated = GeneratorHarness.GeneratedSource(results[0], "MyMod.BurnerBase.NumosCommands.g.cs");
        Assert.Multiple(() =>
        {
            Assert.That(GeneratorHarness.Ids(commands), Is.EqualTo(new[] { "NUMOSCOMMAND005" }));
            Assert.That(commands[0].GetMessage(), Does.Contain("'MyMod.BurnerBase.Heat'").And.Contain("'MyMod.Burner.Warm'"));
            Assert.That(commands[0].Location.SourceTree!.GetText().ToString(commands[0].Location.SourceSpan), Is.EqualTo("Warm"));
            Assert.That(generated, Does.Contain("partial void Cool(int amount)"));
            Assert.That(generated, Does.Not.Contain("partial void Warm()"));
            Assert.That(baseGenerated, Does.Contain("partial void Heat(int amount)"));
        });
    }

    private static GeneratorDriver RunCached(CSharpParseOptions parseOptions, CSharpCompilation compilation)
    {
        var driver = GeneratorHarness.CreateDriver(
            parseOptions,
            true,
            new SolverCommandGenerator());

        driver = driver.RunGenerators(compilation);

        var first = driver.GetRunResult().Results.Single();
        Assert.That(first.Diagnostics, Is.Empty);
        Assert.That(
            first.GeneratedSources.Select(static source => source.HintName),
            Is.EquivalentTo(new[] { "MyMod.BurnerBase.NumosCommands.g.cs", "MyMod.Burner.NumosCommands.g.cs" }));

        return driver;
    }

    [Test]
    public void UnrelatedEdit_LeavesCommandStepsCached()
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = GeneratorHarness.CreateCompilation(parseOptions, BaseSolver, DerivedSolver);
        var driver = RunCached(parseOptions, compilation);

        var edited = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(
                "namespace Other; internal static class Unrelated { }",
                parseOptions,
                "Unrelated.cs"));

        driver = driver.RunGenerators(edited);

        var result = driver.GetRunResult().Results.Single();
        foreach (string step in new[] { SolverCommandGenerator.MethodsStepName, SolverCommandGenerator.TypesStepName })
        {
            Assert.That(
                RoslynTestSupport.StepReasons(result, step),
                Is.Not.Empty.And.All.Matches<IncrementalStepRunReason>(static reason =>
                    reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged),
                step);
        }

        Assert.That(
            RoslynTestSupport.SourceOutputReasons(result),
            Is.Not.Empty.And.All.EqualTo(IncrementalStepRunReason.Cached));
    }

    [Test]
    public void ShiftedDeclaration_LeavesCommandFilesCached()
    {
        var parseOptions = GeneratorHarness.ParseOptions();
        var compilation = GeneratorHarness.CreateCompilation(parseOptions, BaseSolver, DerivedSolver);
        var driver = RunCached(parseOptions, compilation);

        var edited = compilation;
        foreach (var tree in compilation.SyntaxTrees)
        {
            edited = edited.ReplaceSyntaxTree(
                tree,
                CSharpSyntaxTree.ParseText("// moved\n\n" + tree.GetText(), parseOptions, tree.FilePath));
        }

        driver = driver.RunGenerators(edited);

        var result = driver.GetRunResult().Results.Single();
        Assert.That(
            RoslynTestSupport.StepReasons(result, SolverCommandGenerator.MethodsStepName),
            Has.Some.EqualTo(IncrementalStepRunReason.Modified));

        Assert.That(
            RoslynTestSupport.StepReasons(result, SolverCommandGenerator.TypesStepName),
            Is.Not.Empty.And.All.Matches<IncrementalStepRunReason>(static reason =>
                reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged));

        Assert.That(
            RoslynTestSupport.SourceOutputReasons(result),
            Is.Not.Empty.And.All.EqualTo(IncrementalStepRunReason.Cached));
    }
}
