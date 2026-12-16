using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Tests;

/// <summary>
///     What the state generator writes for a <c>[GasComponent]</c> struct, and what it rejects.
/// </summary>
[TestFixture]
public sealed class GasComponentGeneratorTests
{
    private const string Hint = "MyMod.Radiation.NumosState.g.cs";

    private static string Component(
        string members, string declaration = "public partial record struct Radiation", string key = "\"my-mod/radiation\"")
    {
        return $$"""
                 using System.Collections.Generic;
                 using Numos.CoreSim;
                 using Numos.CoreSim.State;
                 using Numos.Maths;

                 namespace MyMod;

                 public enum Band { Infrared, Ultraviolet }

                 [GasComponent({{key}})]
                 {{declaration}}
                 {
                     {{members}}
                 }
                 """;
    }

    [Test]
    public void Component_GetsItsInterfaceItsKeyAndARegistration()
    {
        string source = Component(
            """
            [NumosSerialize] public float Absorption;
            [NumosSerialize] public Band Band;
            [NumosSerialize] public string? Label;
            [NumosSerialize] public int? Order;
            [NumosSerialize] public Int3 Offset;
            """);

        var result = GeneratorHarness.RunState(out var output, out ImmutableArray<Diagnostic> diagnostics, null, source);
        Assert.That(diagnostics, Is.Empty);
        Assert.That(GeneratorHarness.Errors(output), Is.Empty);

        string generated = GeneratorHarness.GeneratedSource(result, Hint);
        string registration = GeneratorHarness.GeneratedSource(result, StateGenerator.GasComponentModuleInitializerHintName);
        Assert.Multiple(() =>
        {
            Assert.That(generated, Does.Contain(", global::Numos.CoreSim.State.IGasComponent<global::MyMod.Radiation>"));
            Assert.That(
                generated,
                Does.Contain(
                    "static string? global::Numos.CoreSim.State.Advanced.INumosState<global::MyMod.Radiation>.StateKey => " +
                    "\"my-mod/radiation\";"));

            Assert.That(
                registration,
                Does.Contain("global::Numos.CoreSim.State.GasComponentTypes.RegisterDefault<global::MyMod.Radiation>();"));
        });
    }

    [Test]
    public void QuantityAliasMember_IsAllowed()
    {
        string source = Component("[NumosSerialize] public Kelvin BoilingPoint;");
        const string catalog = """
                               # stable id | alias | storage | dimensions
                               temperature | Kelvin | global::System.Single | temperature=1
                               """;

        GeneratorHarness.RunState(out _, out ImmutableArray<Diagnostic> diagnostics, catalog, source);

        Assert.That(diagnostics, Is.Empty);
    }

    [TestCase("public partial struct Radiation", "must be a record struct")]
    [TestCase("public ref partial struct Radiation", "must be a record struct")]
    public void WrongShape_ReportsNumosState045(string declaration, string reason)
    {
        var result = GeneratorHarness.RunState(
            out _,
            out ImmutableArray<Diagnostic> diagnostics,
            null,
            Component("[NumosSerialize] public float Absorption;", declaration));

        Assert.That(GeneratorHarness.Ids(diagnostics), Does.Contain("NUMOSSTATE045"));
        Assert.That(diagnostics.First(static d => d.Id == "NUMOSSTATE045").GetMessage(), Does.Contain(reason));
        Assert.That(result.GeneratedSources, Is.Empty);
    }

    [Test]
    public void PrivateNestedComponent_ReportsNumosState045()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public static partial class Outer
                              {
                                  [GasComponent("my-mod/radiation")]
                                  private partial record struct Radiation
                                  {
                                      [NumosSerialize] public float Absorption;
                                  }
                              }
                              """;

        GeneratorHarness.RunState(out _, out ImmutableArray<Diagnostic> diagnostics, null, source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE045" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("module initializer can't register it"));
    }

    [Test]
    public void ComponentThatIsNotPartial_ReportsNumosState001()
    {
        GeneratorHarness.RunState(
            out _,
            out ImmutableArray<Diagnostic> diagnostics,
            null,
            Component("[NumosSerialize] public float Absorption;", "public record struct Radiation"));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE001" }));
    }

    [TestCase("\"\"")]
    [TestCase("\"  \"")]
    public void BlankKey_ReportsNumosState046(string key)
    {
        var result = GeneratorHarness.RunState(
            out _,
            out ImmutableArray<Diagnostic> diagnostics,
            null,
            Component("[NumosSerialize] public float Absorption;", key: key));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE046" }));
        Assert.That(result.GeneratedSources, Is.Empty);
    }

    [TestCase("public float[] Bands;", "float[]")]
    [TestCase("public IReadOnlyList<float> Bands;", "IReadOnlyList")]
    [TestCase("public GasProperties Partner;", "GasProperties")]
    public void MemberTypeOutsideTheRule_ReportsNumosState047(string member, string type)
    {
        var result = GeneratorHarness.RunState(
            out _,
            out ImmutableArray<Diagnostic> diagnostics,
            null,
            Component("[NumosSerialize] " + member));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE047" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain(type));
        Assert.That(result.GeneratedSources, Is.Empty);
    }

    [Test]
    public void NestedStateMember_ReportsNumosState047()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public partial record struct Inner
                              {
                                  [NumosSerialize] public float Value;
                              }

                              [GasComponent("my-mod/radiation")]
                              public partial record struct Radiation
                              {
                                  [NumosSerialize] public Inner Inner;
                              }
                              """;

        GeneratorHarness.RunState(out _, out ImmutableArray<Diagnostic> diagnostics, null, source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE047" }));
    }

    [Test]
    public void ComponentWithoutMarkedMembers_ReportsNumosState048()
    {
        var result = GeneratorHarness.RunState(out _, out ImmutableArray<Diagnostic> diagnostics, null, Component(""));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE048" }));
        Assert.That(result.GeneratedSources, Is.Empty);
    }

    [Test]
    public void TwoComponentsWithOneKey_ReportNumosState049OnTheSecond()
    {
        const string source = """
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              [GasComponent("my-mod/radiation")]
                              public partial record struct Alpha
                              {
                                  [NumosSerialize] public float Value;
                              }

                              [GasComponent("my-mod/radiation")]
                              public partial record struct Beta
                              {
                                  [NumosSerialize] public float Value;
                              }
                              """;

        GeneratorHarness.RunState(out _, out ImmutableArray<Diagnostic> diagnostics, null, source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE049" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("MyMod.Beta").And.Contain("MyMod.Alpha"));
    }
}