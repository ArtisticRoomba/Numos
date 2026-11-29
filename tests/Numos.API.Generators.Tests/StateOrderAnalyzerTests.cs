using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.State;

namespace Numos.API.Generators.Tests;

/// <summary>
///     <c>NUMOSSTATE042</c>, <c>NUMOSSTATE043</c>, and <c>NUMOSSTATE044</c> from <see cref="StateOrderAnalyzer"/>.
/// </summary>
[TestFixture]
public sealed class StateOrderAnalyzerTests
{
    /// <summary>
    ///     The location of the set <c>{S}</c> and the dictionary <c>{D}</c> that an operation reads.
    /// </summary>
    public enum Host
    {
        SolverMember,
        NestedTypeMember,
        ConfigurationMember,
        CommandParameter,
    }

    /// <summary>
    ///     The access that an operation must have to the collection that it reads. Each level includes the levels
    ///     before it.
    /// </summary>
    public enum Needs
    {
        ReadOnly,
        Mutable,
        Assignable,
    }

    private sealed record Use(string Code, bool Reports, Needs Needs = Needs.ReadOnly)
    {
        public bool ReadsSet => Code.Contains("{S}", StringComparison.Ordinal);
    }

    private static readonly Use[] Uses =
    [
        // Set operations that cannot read the order.
        new("_ = {S}.Count;", false),
        new("_ = {S}.Contains(1);", false),
        new("_ = {S}.IsSubsetOf(other);", false),
        new("_ = {S}.IsSupersetOf(other);", false),
        new("_ = {S}.IsProperSubsetOf(other);", false),
        new("_ = {S}.IsProperSupersetOf(other);", false),
        new("_ = {S}.Overlaps(other);", false),
        new("_ = {S}.SetEquals(other);", false),
        new("_ = other.IsSubsetOf({S});", false),
        new("_ = other.Overlaps({S});", false),
        new("_ = other.SetEquals({S});", false),
        new("_ = new SortedSet<int>({S});", false),
        new("_ = {S}.Order().ToArray();", false),
        new("_ = {S}.OrderDescending().ToArray();", false),
        new("_ = {S}.OrderBy(static value => value).ToArray();", false),
        new("_ = {S}.OrderByDescending(static value => value).ThenBy(static value => -value).ToArray();", false),
        new("_ = {S}.Order().OrderBy(static value => value % 3).ToArray();", false),
        new("_ = {S}.Order(Comparer<int>.Default).ToArray();", false),
        new("_ = {S}.OrderDescending(Comparer<int>.Default).ToArray();", false),
        new("_ = {S}.OrderBy(static value => value, Comparer<int>.Default).ToArray();", false),
        new("_ = {S}.Count();", false),
        new("_ = {S}.LongCount();", false),
        new("_ = {S}.Any();", false),
        new("_ = {S}.All(static value => value > 0);", false),
        new("_ = Enumerable.Contains({S}, 1);", false),
        new("_ = {S}.Min();", false),
        new("_ = {S}.Max();", false),
        new("_ = {S} is null;", false),
        new("_ = {S} != null;", false),
        new("_ = {S}?.Count;", false),
        new("_ = nameof({S});", false),
        new("{S}.Add(1);", false, Needs.Mutable),
        new("{S}.Remove(1);", false, Needs.Mutable),
        new("{S}.Clear();", false, Needs.Mutable),
        new("{S}.EnsureCapacity(4);", false, Needs.Mutable),
        new("{S}.TrimExcess();", false, Needs.Mutable),
        new("{S}.UnionWith(other);", false, Needs.Mutable),
        new("{S}.IntersectWith(other);", false, Needs.Mutable),
        new("{S}.ExceptWith(other);", false, Needs.Mutable),
        new("{S}.SymmetricExceptWith(other);", false, Needs.Mutable),
        new("{S}.RemoveWhere(static value => value > 3);", false, Needs.Mutable),
        new("_ = {S}.TryGetValue(1, out _);", false, Needs.Mutable),
        new("_ = {S}.Comparer;", false, Needs.Mutable),
        new("{S} = new HashSet<int>();", false, Needs.Assignable),

        // Set operations that can read the order.
        new("foreach (int value in {S}) { }", true),
        new("_ = {S}.GetEnumerator();", true),
        new("_ = {S}.ToList();", true),
        new("_ = {S}.First();", true),
        new("_ = {S}.Sum();", true),
        new("_ = {S}.Select(static value => value).ToArray();", true),
        new("_ = {S}.Where(static value => value > 0).ToArray();", true),
        new("_ = {S}.Aggregate(0, static (total, value) => total * 31 + value);", true),
        new("_ = {S}.OrderBy(static value => value % 3).ThenBy(static value => value).ToArray();", true),
        new("_ = {S}.OrderByDescending(static value => -value).ToArray();", true),
        new("_ = {S}.Order(Comparer<int>.Create(static (left, right) => right.CompareTo(left))).ToArray();", true),
        new("_ = {S}.Order((IComparer<int>?)null).ToArray();", true),
        new(
            "_ = {S}.OrderBy(static value => value, Comparer<int>.Create(static (left, right) => right.CompareTo(left)))" +
            ".ToArray();",
            true),
        new("_ = {S}.SequenceEqual(other);", true),
        new("_ = string.Join(\",\", {S});", true),
        new("var copy = {S};", true),
        new("_sink = {S};", true),
        new("sink = {S};", true),
        new("return {S};", true),
        new("Consume({S});", true),
        new("_ = new List<int>({S});", true),
        new("other.UnionWith({S});", true),
        new("{S}.CopyTo(new int[8]);", true, Needs.Mutable),

        // Dictionary operations that cannot read the order.
        new("_ = {D}.Count;", false),
        new("_ = {D}.ContainsKey(1);", false),
        new("_ = {D}.TryGetValue(1, out _);", false),
        new("_ = {D}[1];", false),
        new("_ = {D}.GetValueOrDefault(1);", false),
        new("_ = {D}.OrderBy(static entry => entry.Key).ThenBy(static entry => entry.Value).ToArray();", false),
        new("_ = {D}.OrderByDescending(static entry => entry.Key).ToArray();", false),
        new("_ = {D}.OrderBy(static entry => entry.Key, Comparer<int>.Default).ToArray();", false),
        new("_ = {D}.Count();", false),
        new("_ = {D}.Any(static entry => entry.Value > 0);", false),
        new("_ = {D}.Min(static entry => entry.Key);", false),
        new("_ = {D}.Max(static entry => entry.Key);", false),
        new("_ = {D}?.Count;", false),
        new("{D}.Add(1, 2f);", false, Needs.Mutable),
        new("_ = {D}.TryAdd(1, 2f);", false, Needs.Mutable),
        new("_ = {D}.Remove(1);", false, Needs.Mutable),
        new("_ = {D}.Remove(1, out _);", false, Needs.Mutable),
        new("{D}.Clear();", false, Needs.Mutable),
        new("_ = {D}.EnsureCapacity(4);", false, Needs.Mutable),
        new("{D}.TrimExcess();", false, Needs.Mutable),
        new("_ = {D}.ContainsValue(2f);", false, Needs.Mutable),
        new("_ = {D}.Comparer;", false, Needs.Mutable),
        new("{D}[1] = 2f;", false, Needs.Mutable),
        new("_ = CollectionsMarshal.GetValueRefOrNullRef({D}, 1);", false, Needs.Mutable),
        new("CollectionsMarshal.GetValueRefOrAddDefault({D}, 1, out _) = 3f;", false, Needs.Mutable),
        new("_ = CollectionExtensions.Remove({D}, 1, out _);", false, Needs.Mutable),
        new("_ = new SortedDictionary<int, float>({D});", false, Needs.Mutable),
        new("{D} = new Dictionary<int, float>();", false, Needs.Assignable),

        // Dictionary operations that can read the order.
        new("foreach (var entry in {D}) { }", true),
        new("_ = {D}.Keys;", true),
        new("_ = {D}.Values;", true),
        new("_ = {D}.GetEnumerator();", true),
        new("_ = {D}.First();", true),
        new("_ = {D}.Sum(static entry => entry.Value);", true),
        new("_ = {D}.ToDictionary();", true),
        new("_ = {D}.OrderBy(static entry => entry.Value).ToArray();", true),
        new("_ = {D}.OrderBy(static entry => entry).ToArray();", true),
        new(
            "_ = {D}.OrderByDescending(static entry => entry.Key, Comparer<int>.Create(static (left, right) => " +
            "right.CompareTo(left))).ToArray();",
            true),
        new("var copy = {D};", true),
        new("_sink = {D};", true),
        new("sink = {D};", true),
        new("return {D};", true),
        new("Consume({D});", true),
        new(
            "((ICollection<KeyValuePair<int, float>>){D}).CopyTo(new KeyValuePair<int, float>[4], 0);",
            true,
            Needs.Mutable),
    ];

    private static readonly ConcurrentDictionary<Host, Lazy<ImmutableArray<Diagnostic>>> Results = new();

    private static IEnumerable<TestCaseData> Cases()
    {
        foreach (Host host in Enum.GetValues<Host>())
        {
            for (int index = 0; index < Uses.Length; index++)
            {
                if (Applies(host, Uses[index]))
                    yield return new TestCaseData(host, index).SetArgDisplayNames(host.ToString(), Uses[index].Code);
            }
        }
    }

    [TestCaseSource(nameof(Cases))]
    public void Use_ReportsNumosState042OnlyWhenItCanSeeOrder(Host host, int index)
    {
        Use use = Uses[index];
        Diagnostic[] diagnostics = Diagnostics(host).Where(diagnostic => UseIndex(diagnostic) == index).ToArray();
        if (!use.Reports)
        {
            Assert.That(diagnostics, Is.Empty);
            return;
        }

        (string set, string dictionary) = Placeholders(host);
        string expected = use.ReadsSet ? set : dictionary;
        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE042" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { expected }));

        string member = expected.Substring(expected.LastIndexOf('.') + 1);
        string message = diagnostics[0].GetMessage();
        Assert.That(message, Does.Contain("'" + member + "'"));
        Assert.That(
            message,
            host == Host.CommandParameter
                ? Does.Contain("replay decodes it in canonical order").And.Contain("IReadOnlyList<T>")
                : Does.Contain("a restore refills it in canonical order").And.Contain("SortedSet<T>"));

        Assert.That(message, Does.Contain("sort by the element or key first (then by your own key)"));
    }

    [TestCase(Host.SolverMember)]
    [TestCase(Host.NestedTypeMember)]
    [TestCase(Host.ConfigurationMember)]
    [TestCase(Host.CommandParameter)]
    public void DeclarationsAndGeneratedCode_ReportNothing(Host host)
    {
        Assert.That(Diagnostics(host).Where(static diagnostic => UseIndex(diagnostic) < 0), Is.Empty);
    }

    [Test]
    public void MemberFromAReferencedAssembly_IsChecked()
    {
        const string library = """
                               using System.Collections.Generic;
                               using Numos.API;
                               using Numos.CoreSim.State;

                               namespace Library;

                               public sealed partial class LibrarySolver : IAtmosWorldSolver
                               {
                                   [NumosSerialize] public HashSet<int> Seen { get; } = [];

                                   public void Solve(AtmosWorldSolverContext context)
                                   {
                                   }
                               }
                               """;

        const string app = """
                           using Library;

                           namespace MyMod;

                           public static class Reader
                           {
                               public static int Total(LibrarySolver solver)
                               {
                                   int total = 0;
                                   foreach (int value in solver.Seen)
                                       total = total * 31 + value;

                                   return solver.Seen.Contains(3) ? total : 0;
                               }
                           }
                           """;

        Compilation compiled = AnalyzerHarness.Generate([], library).WithAssemblyName("Library");
        using var image = new MemoryStream();
        Assert.That(compiled.Emit(image).Success, Is.True);

        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.RunStateOrder(
            [MetadataReference.CreateFromImage(image.ToArray())], app);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE042" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { "solver.Seen" }));
        Assert.That(
            diagnostics[0].Location.SourceSpan.Start,
            Is.LessThan(app.IndexOf("Contains", StringComparison.Ordinal)));
    }

    [Test]
    public void OrderedUnmarkedOrCodecCollections_AreNotChecked()
    {
        const string source = """
                              using System;
                              using System.Collections.Generic;
                              using Numos.CoreSim.State;

                              namespace MyMod;

                              public sealed class Holder
                              {
                                  [NumosSerialize] public SortedSet<int> Sorted { get; } = [];
                                  [NumosSerialize] public SortedDictionary<int, float> SortedMap { get; } = new();
                                  [NumosSerialize] public List<int> Ordered { get; } = [];
                                  [NumosSerialize(Codec = typeof(object))] public HashSet<int> Custom { get; } = [];
                                  public HashSet<int> Unmarked { get; } = [];

                                  public int Total(HashSet<int> parameter)
                                  {
                                      int total = 0;
                                      foreach (int value in Sorted) total += value;
                                      foreach (var entry in SortedMap) total += entry.Key;
                                      foreach (int value in Ordered) total += value;
                                      foreach (int value in Custom) total += value;
                                      foreach (int value in Unmarked) total += value;
                                      foreach (int value in parameter) total += value;
                                      return total;
                                  }
                              }
                              """;

        Assert.That(AnalyzerHarness.Run(new StateOrderAnalyzer(), [], source), Is.Empty);
    }

    // NUMOSSTATE044

    [TestCase("List<HashSet<int>>", "HashSet<int>")]
    [TestCase("HashSet<int>[]", "HashSet<int>")]
    [TestCase("List<HashSet<int>?>", "HashSet<int>")]
    [TestCase("Dictionary<int, HashSet<int>>", "HashSet<int>")]
    [TestCase("Dictionary<int, List<Dictionary<int, float>>>", "Dictionary<int, float>")]
    [TestCase("IReadOnlyList<IReadOnlySet<int>>", "IReadOnlySet<int>")]
    [TestCase("IReadOnlyDictionary<string, FrozenSet<int>>", "FrozenSet<int>")]
    [TestCase("FrozenSet<FrozenDictionary<int, float>>", "FrozenDictionary<int, float>")]
    [TestCase("List<SortedSet<int>>", "SortedSet<int>")]
    [TestCase("Dictionary<int, SortedDictionary<int, float>>", "SortedDictionary<int, float>")]
    public void SetOrDictionaryInsideACollection_ReportsNumosState044(string type, string inner)
    {
        string source = Holder($"[NumosSerialize] public {type} Value {{ get; set; }} = default!;");

        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE044" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { "Value" }));
        Assert.That(
            diagnostics[0].GetMessage(),
            Does.Contain("'Value' holds a " + inner + " inside another collection").And.Contain("List<T>"));
    }

    [TestCase("SortedSet<int>?")]
    [TestCase("SortedDictionary<int, float>?")]
    public void NullableSortedMember_ReportsNumosState044(string type)
    {
        string source = Holder($"[NumosSerialize] public {type} Value {{ get; set; }}");

        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE044" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { "Value" }));
        Assert.That(diagnostics[0].GetMessage(), Does.Contain("canonical comparer").And.Contain("non-nullable"));
    }

    [TestCase("[NumosSerialize] public List<List<int>> Value { get; } = [];")]
    [TestCase("[NumosSerialize] public Dictionary<int, List<int>> Value { get; } = new();")]
    [TestCase("[NumosSerialize] public HashSet<List<int>> Value { get; } = [];")]
    [TestCase("[NumosSerialize] public HashSet<int>? Value { get; set; }")]
    [TestCase("[NumosSerialize] public SortedSet<int> Value { get; } = [];")]
    [TestCase("[NumosSerialize] public SortedDictionary<int, float> Value { get; } = new();")]
    [TestCase("[NumosSerialize] public List<Entry> Value { get; } = [];")]
    [TestCase("[NumosSerialize(Codec = typeof(object))] public List<HashSet<int>> Value { get; } = [];")]
    [TestCase("public List<HashSet<int>> Value { get; } = [];")]
    public void MemberThatKeepsItsOrderOrIsNotChecked_ReportsNoNumosState044(string member)
    {
        string source = Holder(member + """

                                        public sealed class Entry
                                        {
                                            [NumosSerialize] public HashSet<int> Cells { get; init; } = [];
                                        }
                                        """);

        Assert.That(AnalyzerHarness.Run(new StateOrderAnalyzer(), [], source), Is.Empty);
    }

    [Test]
    public void CommandParameterWithASetInsideAList_ReportsNumosState044Once()
    {
        const string source = """
                              using System.Collections.Generic;
                              using Numos.API;

                              namespace MyMod;

                              public sealed partial class Host : IAtmosWorldSolver
                              {
                                  [SolverCommand]
                                  partial void Ignite(IReadOnlyList<IReadOnlySet<int>> batches, int strength);

                                  public void Solve(AtmosWorldSolverContext context)
                                  {
                                  }

                                  private void ApplyIgnite(IReadOnlyList<IReadOnlySet<int>> batches, int strength)
                                  {
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE044" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { "batches" }));
        Assert.That(
            diagnostics[0].Location.SourceSpan.Start,
            Is.LessThan(source.IndexOf("ApplyIgnite", StringComparison.Ordinal)));

        Assert.That(diagnostics[0].GetMessage(), Does.Contain("IReadOnlyList<T>"));
    }

    // NUMOSSTATE043

    [TestCase("_ = Names.Order(StringComparer.Ordinal).ToArray();")]
    [TestCase("_ = Names.OrderDescending(StringComparer.Ordinal).ToArray();")]
    [TestCase("_ = Names.OrderBy(static name => name, StringComparer.Ordinal).ToArray();")]
    [TestCase("_ = Rates.OrderByDescending(static entry => entry.Key, StringComparer.Ordinal).ToArray();")]
    [TestCase("_ = Cells.Order().ToArray();")]
    [TestCase("_ = Cells.OrderBy(static cell => cell, Comparer<int>.Default).ToArray();")]
    public void OrdinalOrNonStringSort_ReportsNothing(string use)
    {
        Assert.That(AnalyzerHarness.Run(new StateOrderAnalyzer(), [], StringHolder(use)), Is.Empty);
    }

    [TestCase("_ = Names.Order().ToArray();", "Names")]
    [TestCase("_ = Names.OrderDescending(Comparer<string>.Default).ToArray();", "Names")]
    [TestCase("_ = Names.OrderBy(static name => name).ToArray();", "Names")]
    [TestCase("_ = Rates.OrderBy(static entry => entry.Key).ThenBy(static entry => entry.Value).ToArray();", "Rates")]
    [TestCase("_ = Rates.OrderByDescending(static entry => entry.Key, Comparer<string>.Default).ToArray();", "Rates")]
    public void StringSortWithTheDefaultComparer_ReportsNumosState043(string use, string member)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], StringHolder(use));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE043" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { member }));
        Assert.That(
            diagnostics[0].GetMessage(),
            Does.Contain("is sorted with the default string comparer").And.Contain("StringComparer.Ordinal"));
    }

    [TestCase("_ = Names.Order(StringComparer.OrdinalIgnoreCase).ToArray();")]
    [TestCase("_ = Names.Order(StringComparer.InvariantCulture).ToArray();")]
    [TestCase("_ = Rates.OrderBy(static entry => entry.Key, StringComparer.CurrentCulture).ToArray();")]
    public void StringSortWithAnotherComparer_ReportsNumosState042(string use)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], StringHolder(use));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE042" }));
    }

    // Sorts and Min/Max whose comparer can rank two distinct elements equal. A stable sort keeps tied elements in the
    // order that the set enumerates them, and Min/Max keep the first of them, so a restore can change the result.

    [TestCase("_ = Gases.Min();")]
    [TestCase("_ = Gases.Order().First();")]
    [TestCase("_ = Gases.OrderBy(static gas => gas).ToArray();")]
    [TestCase("_ = Labels.Min(static label => label.Name);")]
    [TestCase("_ = Ranked.Order().ToArray();")]
    [TestCase("_ = Ranked.Max();")]
    [TestCase("_ = Ranked.Min(Comparer<Ranked>.Default);")]
    [TestCase("_ = RankedRates.OrderBy(static entry => entry.Key).ToArray();")]
    [TestCase("_ = Floats.Min(static value => value);")]
    [TestCase("_ = Amounts.Max(static amount => amount);")]
    [TestCase("_ = Rates.Min(static entry => entry.Value);")]
    [TestCase("_ = Rates.Max(static entry => entry.Value);")]
    [TestCase("_ = Names.Min();")]
    [TestCase("_ = Tagged.Order().ToArray();")]
    [TestCase("_ = Chunks.Order().ToArray();")]
    [TestCase("_ = Cells.Min(Comparer<int>.Create(static (left, right) => right.CompareTo(left)));")]
    public void SortOrMinWhereElementsCanTie_ReportsNumosState042(string use)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], TieHolder(use));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE042" }));
        Assert.That(
            diagnostics[0].GetMessage(),
            Does.Contain("can compare equal").And.Contain("unique").And.Contain("SortedSet<T>"));
    }

    [TestCase("_ = Cells.Order().ToArray();")]
    [TestCase("_ = Cells.Min(Comparer<int>.Default);")]
    [TestCase("_ = Floats.Max();")]
    [TestCase("_ = Amounts.Min();")]
    [TestCase("_ = Letters.Max();")]
    [TestCase("_ = Kinds.Min();")]
    [TestCase("_ = Pairs.Order().ToArray();")]
    [TestCase("_ = Optional.Min();")]
    [TestCase("_ = Simulations.Order().ToArray();")]
    [TestCase("_ = Mixtures.Min();")]
    [TestCase("_ = CellRates.OrderBy(static entry => entry.Key).ToArray();")]
    [TestCase("_ = Labels.Min(static label => label.Rank);")]
    [TestCase("_ = Labels.Max(static label => label.Kind);")]
    [TestCase("_ = Labels.Min(static label => (long?)label.Rank);")]
    [TestCase("_ = Names.Max(StringComparer.Ordinal);")]
    public void SortOrMinWhereElementsCannotTie_ReportsNothing(string use)
    {
        Assert.That(AnalyzerHarness.Run(new StateOrderAnalyzer(), [], TieHolder(use)), Is.Empty);
    }

    [Test]
    public void CommandParameterMinOverStrings_ReportsNumosState042WithListAdvice()
    {
        const string source = """
                              using System.Collections.Generic;
                              using System.Linq;
                              using Numos.API;

                              namespace MyMod;

                              public sealed partial class Host : IAtmosWorldSolver
                              {
                                  [SolverCommand]
                                  public partial void Ignite(IReadOnlySet<string> names);

                                  public void Solve(AtmosWorldSolverContext context)
                                  {
                                  }

                                  private void ApplyIgnite(IReadOnlySet<string> names)
                                  {
                                      _ = names.Min();
                                  }
                              }
                              """;

        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.RunStateOrder([], source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE042" }));
        Assert.That(
            diagnostics[0].GetMessage(),
            Does.Contain("can compare equal").And.Contain("IReadOnlyList<T>").And.Not.Contain("SortedSet<T>"));
    }

    private static string TieHolder(string use)
    {
        return $$"""
                 using System;
                 using System.Collections.Generic;
                 using System.Linq;
                 using Numos.API;
                 using Numos.CoreSim;
                 using Numos.CoreSim.State;

                 namespace MyMod;

                 public enum Kind
                 {
                     Fuel,
                     Oxidizer,
                 }

                 public sealed class Label
                 {
                     public string Name = "";
                     public int Rank;
                     public Kind Kind;
                 }

                 // Compares by name, with reference equality, so one set can hold two elements that tie.
                 public sealed class Ranked : IComparable<Ranked>
                 {
                     public string Name = "";

                     public int CompareTo(Ranked? other) => string.CompareOrdinal(Name, other?.Name);
                 }

                 public sealed class Holder
                 {
                     [NumosSerialize] public HashSet<GasProperties> Gases { get; } = [];
                     [NumosSerialize] public HashSet<Label> Labels { get; } = [];
                     [NumosSerialize] public HashSet<Ranked> Ranked { get; } = [];
                     [NumosSerialize] public Dictionary<Ranked, float> RankedRates { get; } = new();
                     [NumosSerialize] public HashSet<int> Cells { get; } = [];
                     [NumosSerialize] public HashSet<float> Floats { get; } = [];
                     [NumosSerialize] public HashSet<decimal> Amounts { get; } = [];
                     [NumosSerialize] public HashSet<char> Letters { get; } = [];
                     [NumosSerialize] public HashSet<Kind> Kinds { get; } = [];
                     [NumosSerialize] public HashSet<(int, long)> Pairs { get; } = [];
                     [NumosSerialize] public HashSet<(int, string)> Tagged { get; } = [];
                     [NumosSerialize] public HashSet<int?> Optional { get; } = [];
                     [NumosSerialize] public HashSet<string> Names { get; } = [];
                     [NumosSerialize] public Dictionary<int, float> Rates { get; } = new();
                     [NumosSerialize] public HashSet<AtmosSimulationId> Simulations { get; } = [];
                     [NumosSerialize] public HashSet<GasMixtureId> Mixtures { get; } = [];
                     [NumosSerialize] public Dictionary<AtmosCellRef, float> CellRates { get; } = new();
                     [NumosSerialize] public HashSet<AtmosChunkHandle> Chunks { get; } = [];

                     public void Use()
                     {
                         {{use}}
                     }
                 }
                 """;
    }

    private static string StringHolder(string use)
    {
        return Holder($$"""
                        [NumosSerialize] public HashSet<string> Names { get; } = [];
                        [NumosSerialize] public Dictionary<string, float> Rates { get; } = new();
                        [NumosSerialize] public HashSet<int> Cells { get; } = [];

                        public void Use()
                        {
                            {{use}}
                        }
                        """);
    }


    [TestCase("[NumosSerialize] public SortedSet<string> Names { get; } = new();", "new()")]
    [TestCase("[NumosSerialize] public SortedSet<string> Names { get; } = [];", "[]")]
    [TestCase("[NumosSerialize] private readonly SortedSet<string> _names = new SortedSet<string>(new[] { \"a\" });", "new SortedSet<string>(new[] { \"a\" })")]
    [TestCase("[NumosSerialize] public SortedSet<string> Names { get; } = new((IComparer<string>?)null);", "new((IComparer<string>?)null)")]
    [TestCase("[NumosSerialize] public SortedDictionary<string, float> Rates { get; } = new();", "new()")]
    public void SortedStringMember_WithoutAComparer_ReportsNumosState043(string member, string creation)
    {
        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], Holder(member));

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE043" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { creation }));
        Assert.That(diagnostics[0].Severity, Is.EqualTo(DiagnosticSeverity.Warning));
    }

    [Test]
    public void SortedStringMember_AssignedWithoutAComparer_ReportsNumosState043()
    {
        string source = Holder("""
                               [NumosSerialize] public SortedSet<string> Names { get; set; } = new(StringComparer.Ordinal);

                               public void Reset() => Names = new SortedSet<string>();
                               """);

        ImmutableArray<Diagnostic> diagnostics = AnalyzerHarness.Run(new StateOrderAnalyzer(), [], source);

        Assert.That(GeneratorHarness.Ids(diagnostics), Is.EqualTo(new[] { "NUMOSSTATE043" }));
        Assert.That(AnalyzerHarness.Spans(diagnostics), Is.EqualTo(new[] { "new SortedSet<string>()" }));
    }

    [TestCase("[NumosSerialize] public SortedSet<string> Names { get; } = new(StringComparer.Ordinal);")]
    [TestCase("[NumosSerialize] public SortedSet<string> Names { get; } = new(new[] { \"a\" }, StringComparer.Ordinal);")]
    [TestCase("[NumosSerialize] public SortedDictionary<string, float> Rates { get; } = new(StringComparer.Ordinal);")]
    [TestCase("[NumosSerialize] public SortedSet<int> Cells { get; } = new();")]
    [TestCase("[NumosSerialize] public SortedDictionary<int, string> Labels { get; } = new();")]
    [TestCase("[NumosIgnore] public SortedSet<string> Names { get; } = new();")]
    [TestCase("public int Count() { var names = new SortedSet<string>(); return names.Count; }")]
    public void OrdinalNonStringOrUnmarkedSortedCollection_ReportsNothing(string member)
    {
        Assert.That(AnalyzerHarness.Run(new StateOrderAnalyzer(), [], Holder(member)), Is.Empty);
    }

    private static string Holder(string members)
    {
        return $$"""
                 using System;
                 using System.Collections.Frozen;
                 using System.Collections.Generic;
                 using System.Linq;
                 using Numos.CoreSim.State;

                 namespace MyMod;

                 public sealed class Holder
                 {
                     {{members}}
                 }
                 """;
    }

    private static bool Applies(Host host, Use use)
    {
        (Needs set, Needs dictionary) = host switch
        {
            Host.SolverMember => (Needs.Assignable, Needs.Assignable),
            Host.NestedTypeMember => (Needs.ReadOnly, Needs.Mutable),
            _ => (Needs.ReadOnly, Needs.ReadOnly),
        };

        return use.Needs <= (use.ReadsSet ? set : dictionary);
    }

    private static (string Set, string Dictionary) Placeholders(Host host)
    {
        return host switch
        {
            Host.SolverMember => ("S", "D"),
            Host.NestedTypeMember => ("Entry.S", "Entry.D"),
            Host.ConfigurationMember => ("Settings.S", "Settings.D"),
            _ => ("s", "d"),
        };
    }

    private static ImmutableArray<Diagnostic> Diagnostics(Host host)
    {
        return Results.GetOrAdd(host, static key => new Lazy<ImmutableArray<Diagnostic>>(() => Analyze(key))).Value;
    }

    /// <summary>
    ///     Compiles each operation that is applicable to <paramref name="host" />, each in a local function with its
    ///     index in the name.
    /// </summary>
    private static ImmutableArray<Diagnostic> Analyze(Host host)
    {
        (string set, string dictionary) = Placeholders(host);
        var body = new System.Text.StringBuilder();
        body.AppendLine("var other = new HashSet<int>();");
        for (int index = 0; index < Uses.Length; index++)
        {
            if (!Applies(host, Uses[index]))
                continue;

            string code = Uses[index].Code.Replace("{S}", set, StringComparison.Ordinal)
                .Replace("{D}", dictionary, StringComparison.Ordinal);

            body.AppendLine($$"""
                              object? Use{{index}}(out object? sink)
                              {
                                  sink = null;
                                  {{code}}
                                  return null;
                              }
                              """);
        }

        return AnalyzerHarness.RunStateOrder([], Source(host, body.ToString()));
    }

    private static string Source(Host host, string body)
    {
        string types = host switch
        {
            Host.SolverMember => $$"""
                                   public sealed partial class Host : IAtmosWorldSolver
                                   {
                                       [NumosSerialize] public HashSet<int> S { get; set; } = [];
                                       [NumosSerialize] public Dictionary<int, float> D { get; set; } = new();
                                       [NumosIgnore] private object? _sink;

                                       public void Solve(AtmosWorldSolverContext context)
                                       {
                                           {{body}}
                                       }

                                       private static void Consume(object value)
                                       {
                                       }
                                   }
                                   """,
            Host.NestedTypeMember => $$"""
                                       public sealed partial class Entry
                                       {
                                           [NumosSerialize] public IReadOnlySet<int> S { get; init; } = new HashSet<int>();
                                           [NumosSerialize] public Dictionary<int, float> D { get; init; } = new();
                                       }

                                       public sealed partial class Host : IAtmosWorldSolver
                                       {
                                           [NumosSerialize] public Entry Entry { get; set; } = new();
                                           [NumosIgnore] private object? _sink;

                                           public void Solve(AtmosWorldSolverContext context)
                                           {
                                               {{body}}
                                           }

                                           private static void Consume(object value)
                                           {
                                           }
                                       }
                                       """,
            Host.ConfigurationMember => $$"""
                                          public sealed partial class Settings : IAtmosSolverConfiguration
                                          {
                                              public string Key => "my-mod/settings";
                                              [NumosSerialize] public FrozenSet<int> S { get; init; } = FrozenSet<int>.Empty;
                                              [NumosSerialize] public IReadOnlyDictionary<int, float> D { get; init; } = new Dictionary<int, float>();
                                          }

                                          public sealed partial class Host : IAtmosWorldSolver
                                          {
                                              [NumosIgnore] public Settings Settings { get; set; } = new();
                                              [NumosIgnore] private object? _sink;

                                              public void Solve(AtmosWorldSolverContext context)
                                              {
                                                  {{body}}
                                              }

                                              private static void Consume(object value)
                                              {
                                              }
                                          }
                                          """,
            _ => $$"""
                   public sealed partial class Host : IAtmosWorldSolver
                   {
                       [NumosIgnore] private object? _sink;

                       [SolverCommand]
                       public partial void Ignite(IReadOnlySet<int> s, FrozenDictionary<int, float> d);

                       public void Solve(AtmosWorldSolverContext context)
                       {
                       }

                       private void ApplyIgnite(IReadOnlySet<int> s, FrozenDictionary<int, float> d)
                       {
                           {{body}}
                       }

                       private static void Consume(object value)
                       {
                       }
                   }
                   """,
        };

        return $$"""
                 using System;
                 using System.Collections.Frozen;
                 using System.Collections.Generic;
                 using System.Linq;
                 using System.Runtime.InteropServices;
                 using Numos.API;
                 using Numos.CoreSim;
                 using Numos.CoreSim.State;

                 namespace MyMod;

                 {{types}}
                 """;
    }

    /// <summary>
    ///     Gets the index of the operation with the local function that holds <paramref name="diagnostic" />, or -1.
    /// </summary>
    private static int UseIndex(Diagnostic diagnostic)
    {
        SyntaxNode? node = diagnostic.Location.SourceTree?.GetRoot().FindNode(diagnostic.Location.SourceSpan);
        string? name = node?.AncestorsAndSelf().OfType<LocalFunctionStatementSyntax>().FirstOrDefault()?.Identifier.Text;
        return name is not null && name.StartsWith("Use", StringComparison.Ordinal)
            ? int.Parse(name.Substring("Use".Length), CultureInfo.InvariantCulture)
            : -1;
    }
}
