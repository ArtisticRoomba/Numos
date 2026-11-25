using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     One fingerprint that a fold takes in: a value the generator knows, or C# that reads it at run time.
/// </summary>
internal readonly struct SchemaTerm
{
    private SchemaTerm(ulong value, string? code)
    {
        Value = value;
        Code = code;
    }

    /// <summary>
    ///     Gets the value, when <see cref="Code" /> is null.
    /// </summary>
    public ulong Value { get; }

    /// <summary>
    ///     Gets the C# that computes the value at run time, or null when the generator knows it.
    /// </summary>
    public string? Code { get; }

    /// <summary>
    ///     Gets whether the generator knows the value.
    /// </summary>
    public bool IsConstant => Code is null;

    /// <summary>
    ///     Gets the value as C#: a literal, or <see cref="Code" />.
    /// </summary>
    public string Expression => Code ?? SchemaFingerprints.Literal(Value);

    public static SchemaTerm Constant(ulong value) => new(value, null);

    public static SchemaTerm Runtime(string code) => new(0, code);
}

/// <summary>
///     The nested state types a generator can read, and the fingerprint each one folds into a parent.
/// </summary>
/// <remarks>
///     <para>
///         A nested type's contribution is its own fingerprint: its field entries, then the contribution of each
///         nested type it holds. A type in the graph is worked out here, at build time. A type outside it comes from
///         another assembly, or is a snapshot that <see cref="StateGenerator" /> can't read. Generated code reads it
///         at run time through <c>NumosState.SchemaFingerprint&lt;T&gt;()</c>. That code never calls back into a type
///         the graph covers, so the run-time reads can't loop.
///     </para>
///     <para>
///         A type that reaches itself would recurse forever. The walk keeps the types it is inside. A nested type that
///         is already one of them contributes 0, which no fingerprint equals.
///     </para>
/// </remarks>
internal sealed class SchemaGraph
{
    private const string ReadMethod = "global::Numos.CoreSim.State.Advanced.NumosState.SchemaFingerprint";

    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

    // A contribution whose walk met no back edge doesn't depend on the types above it, so it is worked out once. A
    // type with many paths to the same nested type then costs one walk per type.
    private readonly Dictionary<string, SchemaTerm> _settled = new(StringComparer.Ordinal);

    /// <summary>
    ///     Builds the graph of the nested types a declaration collected.
    /// </summary>
    /// <param name="nested">The nested types, with shapes before alias resolution.</param>
    /// <param name="aliases">The units catalog.</param>
    public static SchemaGraph From(EquatableArray<NestedSchema> nested, EquatableArray<QuantityAlias> aliases)
    {
        var graph = new SchemaGraph();
        foreach (NestedSchema schema in nested)
        {
            graph.Add(
                schema.TypeName,
                schema.Fields.Select(field => (field.Id, field.WireName, field.Shape.Resolve(aliases))));
        }

        return graph;
    }

    /// <summary>
    ///     Adds a type the generator can read, unless one with that name is already in the graph.
    /// </summary>
    /// <param name="typeName">The fully qualified type.</param>
    /// <param name="fields">The type's state fields with resolved shapes, in any order.</param>
    public void Add(string typeName, IEnumerable<(int Id, string WireName, StateShape Shape)> fields)
    {
        if (_nodes.ContainsKey(typeName))
            return;

        var ordered = fields.OrderBy(static field => field.Id).ToList();
        ulong local = SchemaFingerprints.Compute(
            ordered.Select(static field => new SchemaEntry(field.Id, field.WireName, SchemaFingerprints.Describe(field.Shape))));

        var nested = new List<string>();
        foreach (var field in ordered)
            SchemaFingerprints.AddNestedTypes(field.Shape, nested);

        _nodes.Add(typeName, new Node(local, nested));
    }

    /// <summary>
    ///     Gets the contribution of every nested type in a type's fields, grouped by field.
    /// </summary>
    /// <param name="fields">The fields whose shapes the generator knows, with resolved shapes, in any order.</param>
    /// <param name="root">
    ///     The type that holds the fields, so a field that leads back to it contributes 0, or null for a type no state
    ///     field can hold.
    /// </param>
    /// <returns>Each field that holds a nested type, in ascending id order, with one term per place.</returns>
    public List<(int Id, List<SchemaTerm> Terms)> Terms(IEnumerable<(int Id, StateShape Shape)> fields, string? root)
    {
        var path = new HashSet<string>(StringComparer.Ordinal);
        if (root is not null)
            path.Add(root);

        var result = new List<(int Id, List<SchemaTerm> Terms)>();
        foreach (var field in fields.OrderBy(static field => field.Id))
        {
            var nested = new List<string>();
            SchemaFingerprints.AddNestedTypes(field.Shape, nested);
            if (nested.Count > 0)
                result.Add((field.Id, nested.Select(name => Term(name, path, out _)).ToList()));
        }

        return result;
    }

    /// <summary>
    ///     Works out the fingerprint model of a type whose fields all live in one class, or in a chain of classes
    ///     with no fold method.
    /// </summary>
    /// <param name="entries">Every schema entry the fingerprint covers.</param>
    /// <param name="fields">The fields whose shapes the generator knows, with resolved shapes.</param>
    /// <param name="root">The type itself, or null for a class restored in place.</param>
    public SchemaModel Model(IEnumerable<SchemaEntry> entries, IEnumerable<(int Id, StateShape Shape)> fields, string? root)
    {
        ulong local = SchemaFingerprints.Compute(entries);
        List<SchemaTerm> terms = Terms(fields, root).SelectMany(static field => field.Terms).ToList();
        if (terms.All(static term => term.IsConstant))
            return new SchemaModel(Fold(local, terms).Value, null);

        string expression = SchemaFingerprints.ConstantName;
        foreach (SchemaTerm term in terms)
            expression = SchemaFingerprints.CombineMethod + "(" + expression + ", " + term.Expression + ")";

        return new SchemaModel(local, expression);
    }

    /// <summary>
    ///     Works out the fingerprint model of a class restored in place that has the fold method: one that isn't
    ///     sealed, or one with a base class in another assembly.
    /// </summary>
    /// <param name="entries">Every schema entry of the chain, a base class in another assembly included.</param>
    /// <param name="fields">The chain's fields from this compilation, with resolved shapes.</param>
    /// <param name="foldBase">The base class in another assembly whose fold method covers its fields, or null.</param>
    public SchemaModel FoldModel(
        IEnumerable<SchemaEntry> entries, IEnumerable<(int Id, StateShape Shape)> fields, string? foldBase)
    {
        ulong local = SchemaFingerprints.Compute(entries);
        List<(int Id, List<SchemaTerm> Terms)> terms = Terms(fields, null);
        EquatableArray<SchemaFoldField> foldFields = terms
            .Select(static field => new SchemaFoldField(
                field.Id, field.Terms.Select(static term => term.Expression).ToEquatableArray()))
            .ToEquatableArray();

        List<SchemaTerm> flat = terms.SelectMany(static field => field.Terms).ToList();
        if (foldBase is null && flat.All(static term => term.IsConstant))
            return new SchemaModel(Fold(local, flat).Value, null, foldFields);

        string expression = SchemaFingerprints.FoldMethodName + "(" + SchemaFingerprints.ConstantName + ", 0, int.MaxValue)";
        return new SchemaModel(local, expression, foldFields, foldBase);
    }

    /// <summary>
    ///     Gets the contribution of one nested type.
    /// </summary>
    /// <param name="typeName">The nested type.</param>
    /// <param name="path">The types the walk is inside.</param>
    /// <param name="backEdge">Receives whether the walk below met a type it was already inside.</param>
    private SchemaTerm Term(string typeName, HashSet<string> path, out bool backEdge)
    {
        backEdge = false;
        if (!_nodes.TryGetValue(typeName, out Node? node))
            return SchemaTerm.Runtime(ReadMethod + "<" + typeName + ">()");

        if (path.Contains(typeName))
        {
            backEdge = true;
            return SchemaTerm.Constant(0);
        }

        if (_settled.TryGetValue(typeName, out SchemaTerm settled))
            return settled;

        path.Add(typeName);
        var terms = new List<SchemaTerm>(node.Nested.Count);
        foreach (string nested in node.Nested)
        {
            terms.Add(Term(nested, path, out bool below));
            backEdge |= below;
        }

        path.Remove(typeName);
        SchemaTerm term = Fold(node.Local, terms);
        if (!backEdge)
            _settled.Add(typeName, term);

        return term;
    }

    /// <summary>
    ///     Folds terms into a fingerprint. The constant terms before the first run-time one fold at build time.
    /// </summary>
    private static SchemaTerm Fold(ulong local, IReadOnlyList<SchemaTerm> terms)
    {
        ulong value = local;
        int index = 0;
        for (; index < terms.Count && terms[index].IsConstant; index++)
            value = SchemaFingerprints.Combine(value, terms[index].Value);

        if (index == terms.Count)
            return SchemaTerm.Constant(value);

        string code = SchemaFingerprints.Literal(value);
        for (; index < terms.Count; index++)
            code = SchemaFingerprints.CombineMethod + "(" + code + ", " + terms[index].Expression + ")";

        return SchemaTerm.Runtime(code);
    }

    private sealed record Node(ulong Local, List<string> Nested);
}
