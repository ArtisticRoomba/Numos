using System.Globalization;
using System.Text;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     Computes the schema fingerprint the generator writes into every state type, which a restore compares with the
///     fingerprint a checkpoint entry saved.
/// </summary>
/// <remarks>
///     <para>
///         The fingerprint is FNV-1a (64-bit) over each field in ascending id order. A field adds its wire name, a zero
///         byte, its shape description (see <see cref="Describe" />), and another zero byte, all as UTF-8. A result of 0
///         maps to 1, so 0 can mean "not recorded".
///     </para>
///     <para>
///         Only what reaches the wire goes in. A rename that keeps its wire name with <c>[NumosSerialize("Old")]</c>
///         keeps the fingerprint, and so does moving a member in source, because ids order the fields. A change of
///         wire name or of shape changes it.
///     </para>
///     <para>
///         A class restored in place shares its wire object with its base classes, so its fingerprint covers their
///         fields too. Moving a member between a base and a derived class keeps it.
///     </para>
///     <para>
///         Then the generator folds the fingerprint of each nested state type into this fingerprint (see
///         <see cref="Combine" />), in ascending field id order. In one field, the types are in the order that
///         <see cref="AddNestedTypes" /> adds them. <see cref="SchemaGraph" /> calculates each nested fingerprint.
///         The contribution of a nested type is its own fingerprint, so if you move that type to a different
///         assembly, the parent keeps its value.
///     </para>
/// </remarks>
internal static class SchemaFingerprints
{
    /// <summary>
    ///     The generated constant that holds the part of the fingerprint that the generator calculates.
    /// </summary>
    public const string ConstantName = "__numosSchemaFingerprint";

    /// <summary>
    ///     The generated static method that folds the nested types of a chain of classes restored in place into a
    ///     fingerprint. If the generator cannot calculate the fingerprint of the class at build time, the class calls
    ///     it for that fingerprint. A derived class in a different assembly can also call it.
    /// </summary>
    public const string FoldMethodName = "FoldNumosSchema";

    /// <summary>
    ///     The run-time method that calculates the same value as <see cref="Combine" />.
    /// </summary>
    public const string CombineMethod = "global::Numos.CoreSim.State.Advanced.NumosState.CombineSchemaFingerprint";

    private const ulong OffsetBasis = 14695981039346656037;
    private const ulong Prime = 1099511628211;

    /// <summary>
    ///     Gets the fingerprint of a type with these fields.
    /// </summary>
    /// <param name="fields">The type's state fields with resolved shapes, in any order.</param>
    public static ulong Compute(IEnumerable<StateFieldModel> fields)
    {
        return Compute(fields.Select(Entry));
    }

    /// <summary>
    ///     Gets the fingerprint of a type with these schema entries.
    /// </summary>
    /// <param name="entries">
    ///     The entries in any order. A class restored in place passes its own fields and every field of its base
    ///     classes, which share one object on the wire.
    /// </param>
    public static ulong Compute(IEnumerable<SchemaEntry> entries)
    {
        ulong hash = OffsetBasis;
        foreach (SchemaEntry entry in entries.OrderBy(static entry => entry.Id))
        {
            hash = Add(hash, entry.WireName);
            hash = Add(hash, entry.Description);
        }

        return hash == 0 ? 1 : hash;
    }

    /// <summary>
    ///     Gets the schema entry of a field with a resolved shape.
    /// </summary>
    public static SchemaEntry Entry(StateFieldModel field)
    {
        return new SchemaEntry(field.Id, field.WireName, Describe(field.Shape));
    }

    /// <summary>
    ///     Writes entries as the text of the generated <c>__numosSchemaFields</c> constant: each wire name and
    ///     description, ended by a zero character, in ascending id order.
    /// </summary>
    public static string Format(IEnumerable<SchemaEntry> entries)
    {
        var text = new StringBuilder();
        foreach (SchemaEntry entry in entries.OrderBy(static entry => entry.Id))
            text.Append(entry.WireName).Append('\0').Append(entry.Description).Append('\0');

        return text.ToString();
    }

    /// <summary>
    ///     Reads the text <see cref="Format" /> writes, as a referenced assembly's constant holds it.
    /// </summary>
    /// <returns>The entries, or null when the text is malformed.</returns>
    public static List<SchemaEntry>? Parse(string text)
    {
        var entries = new List<SchemaEntry>();
        string[] parts = text.Split('\0');

        // The text ends with a zero, so the last part is empty and the rest pair up.
        if (parts.Length % 2 != 1 || parts[parts.Length - 1].Length != 0)
            return null;

        for (int index = 0; index + 1 < parts.Length; index += 2)
            entries.Add(new SchemaEntry(FieldIds.Compute(parts[index]), parts[index], parts[index + 1]));

        return entries;
    }

    /// <summary>
    ///     Describes a shape by what its codec writes, without C# type names.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An array and a list write the same bytes, and so do the two nullable types, so each pair has the same
    ///         description. Each set type writes its elements in canonical order, and each dictionary type writes its
    ///         keys in that order. So a <c>HashSet&lt;T&gt;</c> and a <c>SortedSet&lt;T&gt;</c> also have the same
    ///         description. An enum gives its underlying primitive. A quantity alias resolves to its storage primitive
    ///         before this method runs.
    ///     </para>
    ///     <para>
    ///         A nested state type gives only the word <c>State</c>, so its name is not in the description. After the
    ///         field entries, the generator folds the fingerprint of the nested type into the fingerprint of the parent
    ///         type (see <see cref="SchemaGraph" />).
    ///         A custom codec gives its codec type, because only the codec writes the bytes.
    ///     </para>
    /// </remarks>
    public static string Describe(StateShape shape)
    {
        return shape.Kind switch
        {
            StateShapeKind.Primitive => shape.Name,
            StateShapeKind.Enum => "Enum(" + Describe(shape.Arguments[0]) + ")",
            StateShapeKind.List or StateShapeKind.Array => "List(" + Describe(shape.Arguments[0]) + ")",
            StateShapeKind.Set => "Set(" + Describe(shape.Arguments[0]) + ")",
            StateShapeKind.Dictionary =>
                "Dictionary(" + Describe(shape.Arguments[0]) + "," + Describe(shape.Arguments[1]) + ")",
            StateShapeKind.NullableReference or StateShapeKind.NullableValue =>
                "Nullable(" + Describe(shape.Arguments[0]) + ")",
            StateShapeKind.Custom => "Custom(" + shape.Codec + ")",
            _ => shape.Kind.ToString(),
        };
    }

    /// <summary>
    ///     Folds the fingerprint of one nested state type into a fingerprint. The result is the same as the value that
    ///     <c>NumosState.CombineSchemaFingerprint</c> calculates at run time.
    /// </summary>
    /// <param name="fingerprint">The fingerprint so far.</param>
    /// <param name="nested">The nested type's fingerprint, or 0 at a back edge.</param>
    /// <returns>
    ///     FNV-1a (64-bit), continued on the 8 little-endian bytes of <paramref name="nested" />. A result of 0
    ///     becomes 1.
    /// </returns>
    public static ulong Combine(ulong fingerprint, ulong nested)
    {
        for (int shift = 0; shift < 64; shift += 8)
        {
            fingerprint ^= (byte)(nested >> shift);
            fingerprint *= Prime;
        }

        return fingerprint == 0 ? 1 : fingerprint;
    }

    /// <summary>
    ///     Adds the nested state types that a shape holds to <paramref name="types" />, with one entry for each
    ///     position. Each entry is the shape, or one of its arguments in order (element, key then value, nullable
    ///     underlying type) at all depths.
    /// </summary>
    public static void AddNestedTypes(StateShape shape, List<string> types)
    {
        if (shape.Kind == StateShapeKind.State)
        {
            types.Add(shape.Name);
            return;
        }

        if (shape.Kind == StateShapeKind.Custom)
            return;

        foreach (StateShape argument in shape.Arguments)
            AddNestedTypes(argument, types);
    }

    /// <summary>
    ///     Writes a fingerprint as a C# literal.
    /// </summary>
    public static string Literal(ulong fingerprint)
    {
        return "0x" + fingerprint.ToString("X16", CultureInfo.InvariantCulture) + "UL";
    }

    private static ulong Add(ulong hash, string text)
    {
        foreach (byte value in Encoding.UTF8.GetBytes(text))
        {
            hash ^= value;
            hash *= Prime;
        }

        // The zero byte that ends each text keeps "ab" + "c" apart from "a" + "bc". XOR with zero changes nothing.
        hash *= Prime;
        return hash;
    }
}
