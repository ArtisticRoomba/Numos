using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     One fingerprint to fold into a parent fingerprint: a value that the generator knows, or C# that reads it at
///     run time.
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
    ///     Gets the C# that calculates the value at run time, or null when the generator knows it.
    /// </summary>
    public string? Code { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the generator knows the value.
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
///     The nested state types that a generator can read, and the fingerprint that each one folds into a parent.
/// </summary>
/// <remarks>
///     <para>
///         The graph calculates the contribution of each type in it at build time (the rule is on
///         <c>INumosStateSchema</c>). A type that is not in the graph is from a different assembly, or is a snapshot
///         that <see cref="StateGenerator" /> cannot read. Generated code reads its fingerprint at run time through
///         <c>NumosState.SchemaFingerprint&lt;T&gt;()</c>. That code does not call into a type that the graph
///         contains, so the run-time reads cannot make a cycle.
///     </para>
///     <para>
///         A cycle of nested types can cause recursion that does not stop. So the graph keeps the types that the
///         recursion is in at this time. A nested type that is one of them has a contribution of 0, and no
///         fingerprint is 0.
///     </para>
/// </remarks>
internal sealed class SchemaGraph
{
    private const string ReadMethod = "global::Numos.CoreSim.State.Advanced.NumosState.SchemaFingerprint";

    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);

    // If the recursion for a contribution finds no back edge, the contribution is the same for all the types above
    // it. So the graph calculates it only one time, and a type with many paths to the same nested type does only one
    // recursion into it.
    private readonly Dictionary<string, SchemaTerm> _settled = new(StringComparer.Ordinal);

    /// <summary>
    ///     Builds the graph of the nested types that a declaration collected.
    /// </summary>
    /// <param name="nested">The nested types, with shapes before alias resolution.</param>
    /// <param name="aliases">The units catalog.</param>
    public static SchemaGraph From(EquatableArray<NestedSchema> nested, EquatableArray<QuantityAlias> aliases)
    {
        var graph = new SchemaGraph();
        graph.AddNested(nested, aliases);
        return graph;
    }

    /// <summary>
    ///     Adds the nested types that a declaration collected, as <see cref="Add" /> does.
    /// </summary>
    /// <param name="nested">The nested types, with shapes before alias resolution.</param>
    /// <param name="aliases">The units catalog.</param>
    public void AddNested(EquatableArray<NestedSchema> nested, EquatableArray<QuantityAlias> aliases)
    {
        foreach (NestedSchema schema in nested)
            Add(schema.TypeName, schema.Fields.Select(field => (field.Id, field.WireName, field.Shape.Resolve(aliases))));
    }

    /// <summary>
    ///     Adds a type that the generator can read, unless the graph contains a type with that name.
    /// </summary>
    /// <param name="typeName">The fully qualified type.</param>
    /// <param name="fields">The type's state fields with resolved shapes. Their order is not important.</param>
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
    ///     Gets the contribution of each nested type in the fields of a type, in groups by field.
    /// </summary>
    /// <param name="fields">
    ///     The fields with resolved shapes that the generator knows. Their order is not important.
    /// </param>
    /// <param name="root">
    ///     The type that contains the fields, so that a field that contains this type again has a contribution of 0.
    ///     This is null for a type that no state field can contain.
    /// </param>
    /// <returns>
    ///     Each field that contains a nested type, in ascending id order, with one term for each position.
    /// </returns>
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
    ///     Calculates the fingerprint model of a type with all its fields in one class, or in a chain of classes with
    ///     no fold method.
    /// </summary>
    /// <param name="entries">All the schema entries that the fingerprint includes.</param>
    /// <param name="fields">The fields with resolved shapes that the generator knows.</param>
    /// <param name="root">The type, or null for a class restored in place.</param>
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
    ///     Calculates the fingerprint model of a class restored in place that has the fold method. That is a class
    ///     that is not sealed, or a class with a base class in a different assembly.
    /// </summary>
    /// <param name="entries">
    ///     All the schema entries of the chain, with the entries of a base class in a different assembly.
    /// </param>
    /// <param name="fields">The fields of the chain from this compilation, with resolved shapes.</param>
    /// <param name="foldBase">
    ///     The base class in a different assembly, or null. The fold method of that base class folds the nested types
    ///     of the fields of that base class and of its base classes.
    /// </param>
    public SchemaModel FoldModel(
        IEnumerable<SchemaEntry> entries, IEnumerable<(int Id, StateShape Shape)> fields, string? foldBase)
    {
        ulong local = SchemaFingerprints.Compute(entries);
        List<(int Id, List<SchemaTerm> Terms)> terms = Terms(fields, null);
        EquatableArray<SchemaFoldField> foldFields = terms
            .Select(static field => new SchemaFoldField(
                field.Id,
                field.Terms.Select(static term => term.Expression).ToEquatableArray()))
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
    /// <param name="path">The types that the recursion is in at this time.</param>
    /// <param name="backEdge">
    ///     Receives <see langword="true" /> if the recursion below this type found a type that the recursion was in.
    /// </param>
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
    ///     Folds terms into a fingerprint. The method folds the constant terms before the first run-time term at build
    ///     time.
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