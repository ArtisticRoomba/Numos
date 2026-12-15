using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     Writes a snapshot's members, capture, restore, and state walker.
/// </summary>
/// <remarks>
///     The walker (write, read, equality, ordering) is <see cref="StateEmitter" />'s, over every schema field, so a
///     snapshot hashes and saves exactly like any other serializable type.
/// </remarks>
internal static class SnapshotEmitter
{
    private const string Advanced = "global::Numos.CoreSim.State.Advanced.";
    private const string StateArray = Advanced + "StateArray";

    public static (string HintName, string Source) Emit(SnapshotModel model)
    {
        string stateInterface = Advanced + "INumosState<" + model.TypeName + ">";
        string simpleName = model.Type.ContainingTypes[model.Type.ContainingTypes.Count - 1].Declaration;
        string live = model.LiveTypeName;

        var writer = new CodeWriter();
        writer.Header();
        writer.OpenNamespace(model.Type);
        writer.OpenTypeChain(model.Type, " : " + stateInterface + ", " + StateEmitter.SchemaInterface);

        foreach (SnapshotMemberModel member in model.Members)
        {
            EmitMember(writer, model, member);
            writer.Line();
        }

        if (model.EmitConstructor)
        {
            writer.Line(CodeWriter.GeneratedCodeAttribute);
            writer.Line("private " + simpleName + "()");
            writer.Open();
            writer.Close();
            writer.Line();
        }

        if (EmitFlatArrayMembers(writer, model))
            writer.Line();

        EmitCapture(writer, model, live);
        writer.Line();
        if (model.CaptureOnlyReason is { } reason)
            EmitCaptureOnlyRestore(writer, model, live, reason);
        else
            EmitRestore(writer, model, live);

        writer.Line();

        writer.Line("/// <summary>");
        writer.Line("///     Runs at the end of <see cref=\"Capture\" />, to fill members the snapshot declares itself.");
        writer.Line("/// </summary>");
        writer.Line("partial void OnCaptured(" + live + " live);");
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Runs after the snapshot is read from bytes, to validate what was decoded.");
        writer.Line("/// </summary>");
        writer.Line("partial void OnDecoded();");
        writer.Line();

        StateEmitter.EmitWalker(writer, model.State, stateInterface, walker => EmitReadState(walker, model, stateInterface), false);

        writer.CloseTypeChain(model.Type);
        writer.CloseNamespace(model.Type);
        StateEmitter.EmitFieldNames(writer, model.State);
        return (model.Type.HintName + ".NumosSnapshot.g.cs", writer.ToString());
    }

    private static void EmitMember(CodeWriter writer, SnapshotModel model, SnapshotMemberModel member)
    {
        string type = member.Shape.TypeExpression;
        string backing = SnapshotGenerator.BackingField(member.Name);

        // Capture and the reader always assign the member. This only keeps the constructor cheap and non-null.
        string initializer = member.IsList
            ? " = " + StateArray + "<" + member.ElementType + ">.Empty"
            : member.Shape.Kind == StateShapeKind.String
                ? " = \"\""
                : member.IsReference
                    ? " = null!"
                    : "";

        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("private " + type + " " + backing + initializer + ";");
        writer.Line();
        if (member.DeclaredModifiers is { } modifiers)
        {
            // The snapshot's own partial declaration carries the visibility and docs.
            writer.Line(CodeWriter.GeneratedCodeAttribute);
            writer.Line((modifiers.Length > 0 ? modifiers + " " : "") + "partial " + type + " " + member.Name);
        }
        else
        {
            EmitDocumentation(writer, model, member);
            writer.Line(CodeWriter.GeneratedCodeAttribute);
            writer.Line(member.Accessibility + " " + type + " " + member.Name);
        }

        writer.Open();
        writer.Line("get => " + backing + ";");
        writer.Close();
    }

    /// <summary>
    ///     Gets the statement that stores <paramref name="value" /> in a generated member, wrapping a list so the
    ///     snapshot owns it.
    /// </summary>
    private static string Store(string target, SnapshotMemberModel member, string value)
    {
        string backing = target + "." + SnapshotGenerator.BackingField(member.Name);
        return member.IsList
            ? backing + " = " + StateArray + ".Wrap<" + member.ElementType + ">(" + value + ");"
            : backing + " = " + value + ";";
    }

    private static void EmitDocumentation(CodeWriter writer, SnapshotModel model, SnapshotMemberModel member)
    {
        if (member.Documentation.Count > 0)
        {
            foreach (string line in member.Documentation)
            {
                bool tag = line.StartsWith("<summary", StringComparison.Ordinal) ||
                           line.StartsWith("</summary", StringComparison.Ordinal) ||
                           line.StartsWith("<remarks", StringComparison.Ordinal) ||
                           line.StartsWith("</remarks", StringComparison.Ordinal);

                writer.Line((tag ? "/// " : "///     ") + line);
            }

            return;
        }

        string liveType = model.LiveTypeName.Substring(model.LiveTypeName.LastIndexOf('.') + 1).Replace("global::", "");
        writer.Line("/// <summary>");
        writer.Line("///     Gets the captured <c>" + liveType + "." + member.LiveName.TrimStart('@') + "</c>.");
        writer.Line("/// </summary>");
    }

    private static void EmitCapture(CodeWriter writer, SnapshotModel model, string live)
    {
        writer.Line("/// <summary>");
        writer.Line("///     Copies the <c>[NumosSerialize]</c> members of <paramref name=\"live\" /> into a new, detached snapshot.");
        writer.Line("/// </summary>");
        writer.Line("/// <param name=\"live\">The object to capture.</param>");
        writer.Line("/// <returns>A snapshot that shares no mutable storage with <paramref name=\"live\" />.</returns>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal static " + model.TypeName + " Capture(" + live + " live)");
        writer.Open();
        writer.Line("global::System.ArgumentNullException.ThrowIfNull(live);");
        writer.Line("var snapshot = new " + model.TypeName + "();");
        foreach (SnapshotMemberModel member in model.Members)
        {
            string source = "live." + member.LiveName;
            switch (member.Kind)
            {
                case SnapshotMemberKind.Value:
                    writer.Line(Store("snapshot", member, source));
                    break;
                case SnapshotMemberKind.Nested:
                    writer.Line(Store("snapshot", member, member.Nested + ".Capture(" + source + ")"));
                    break;
                case SnapshotMemberKind.Array:
                    if (member.IsAdapter && !member.IsFlatArray && member.Count is null)
                    {
                        // An adapter's getter hands over a fresh array, so the snapshot can own it without a copy.
                        writer.Line(Store("snapshot", member, source));
                    }
                    else
                    {
                        string copy = StateArray + ".Copy<" + member.ElementType + ">(" + ReadSpan(member, source) + ")";
                        writer.Line(Store("snapshot", member, copy));
                    }

                    break;
                case SnapshotMemberKind.NestedList:
                    writer.Open();
                    writer.Line("var source = " + source + ";");
                    string count = member.Count is not null
                        ? "live." + member.Count
                        : member.Collection == LiveCollection.Array
                            ? "source.Length"
                            : "source.Count";

                    writer.Line("int count = " + count + ";");
                    writer.Line("var items = new " + member.Nested + "[count];");
                    writer.Line("for (int index = 0; index < count; index++)");
                    writer.Line("    items[index] = " + member.Nested + ".Capture(source[index]);");
                    writer.Line();
                    writer.Line(Store("snapshot", member, "items"));
                    writer.Close();
                    break;
            }
        }

        writer.Line("snapshot.OnCaptured(live);");
        writer.Line("return snapshot;");
        writer.Close();
    }

    /// <summary>
    ///     Writes the length check and byte total for the snapshot's whole-array <c>FlatArray&lt;T&gt;</c> members,
    ///     so a hand-written decode check does not have to list them again.
    /// </summary>
    /// <returns>Whether anything was written. A snapshot with no such member gets neither.</returns>
    /// <remarks>
    ///     A member with a count member holds only a prefix of its live array, so one expected length cannot check it.
    ///     It stays out of both generated members.
    /// </remarks>
    private static bool EmitFlatArrayMembers(CodeWriter writer, SnapshotModel model)
    {
        SnapshotMemberModel[] arrays = model.Members
            .Where(static member => member is { Kind: SnapshotMemberKind.Array, IsFlatArray: true, Count: null })
            .ToArray();

        if (arrays.Length == 0)
            return false;

        writer.Line("/// <summary>");
        writer.Line(
            "///     Checks that every member copied from a <c>FlatArray&lt;T&gt;</c> holds exactly the expected element count.");

        writer.Line("/// </summary>");
        writer.Line("/// <param name=\"expected\">The element count each of those members must have.</param>");
        writer.Line("/// <exception cref=\"global::System.IO.InvalidDataException\">");
        writer.Line("///     A member holds a different element count. The message names the first one.");
        writer.Line("/// </exception>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal void CheckFlatArrayLengths(long expected)");
        writer.Open();
        for (int index = 0; index < arrays.Length; index++)
        {
            SnapshotMemberModel member = arrays[index];
            string label = member.Name.TrimStart('@');
            writer.Line("if (" + member.Name + ".Count != expected)");
            writer.Line("    throw new global::System.IO.InvalidDataException(");
            writer.Line(
                "        $\"The snapshot's " + label + " holds {" + member.Name + ".Count} elements, but {expected} are expected.\");");

            if (index < arrays.Length - 1)
                writer.Line();
        }

        writer.Close();
        writer.Line();

        writer.Line("/// <summary>");
        writer.Line("///     Gets the bytes held by the members that <see cref=\"CheckFlatArrayLengths\" /> covers.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal long FlatArrayPayloadBytes =>");
        for (int index = 0; index < arrays.Length; index++)
        {
            SnapshotMemberModel member = arrays[index];
            string term = "(long)" +
                          member.Name +
                          ".Count * global::System.Runtime.CompilerServices.Unsafe.SizeOf<" +
                          member.ElementType +
                          ">()";

            writer.Line("    " + term + (index < arrays.Length - 1 ? " +" : ";"));
        }

        return true;
    }

    private static string ReadSpan(SnapshotMemberModel member, string source)
    {
        string span = member.IsFlatArray
            ? source + ".AsSpan()"
            : "new global::System.ReadOnlySpan<" + member.ElementType + ">(" + source + ")";

        return member.Count is null ? span : span + ".Slice(0, live." + member.Count + ")";
    }

    private static string WriteSpan(SnapshotMemberModel member, string source)
    {
        return member.IsFlatArray ? source + ".AsSpan()" : "global::System.MemoryExtensions.AsSpan(" + source + ")";
    }

    private static void EmitRestore(CodeWriter writer, SnapshotModel model, string live)
    {
        writer.Line("/// <summary>");
        writer.Line("///     Writes this snapshot into an existing live object, in the live type's declaration order.");
        writer.Line("/// </summary>");
        writer.Line("/// <param name=\"live\">The object to restore.</param>");
        writer.Line("/// <remarks>");
        writer.Line("///     The restore compares read-only values and checks array lengths before it writes to");
        writer.Line("///     <paramref name=\"live\" />. A mismatch in these checks prevents all writes.");
        writer.Line("///     The restore replaces an assignable adapter array if it has no count member and");
        writer.Line("///     is not a flat array.");
        writer.Line("///     For an in-place copy, an array without a count member must have the captured length.");
        writer.Line("///     If the array has a count member, its length must be at least the captured element count.");
        writer.Line("/// </remarks>");
        writer.Line("/// <exception cref=\"global::System.ArgumentException\">");
        writer.Line("///     A read-only value does not match, or an in-place array copy fails its length check.");
        writer.Line("/// </exception>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal void RestoreInto(" + live + " live)");
        writer.Open();
        writer.Line("global::System.ArgumentNullException.ThrowIfNull(live);");
        writer.Line("CheckRestoreInto(live);");
        writer.Line("ApplyRestoreInto(live);");
        writer.Close();
        writer.Line();

        writer.Line("/// <summary>");
        writer.Line("///     The checks <see cref=\"RestoreInto\" /> runs before writing anything.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.EditorBrowsableNeverAttribute);
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal void CheckRestoreInto(" + live + " live)");
        writer.Open();
        foreach (SnapshotMemberModel member in model.Members)
        {
            string source = "live." + member.LiveName;
            string label = member.Name.TrimStart('@');
            switch (member.Restore)
            {
                case RestoreMode.Check:
                    writer.Line("if (!" + member.Shape.CodecExpression + ".StateEquals(" + source + ", " + member.Name + "))");
                    writer.Line("    throw new global::System.ArgumentException(");
                    writer.Line(
                        "        \"The snapshot's " +
                        label +
                        " doesn't match the live object, which can't change it.\", nameof(live));");

                    writer.Line();
                    break;
                case RestoreMode.CopyInPlace:
                    string comparison = member.Count is null ? " != " : " > ";
                    writer.Line("if (" + member.Name + ".Count" + comparison + source + ".Length)");
                    writer.Line("    throw new global::System.ArgumentException(");
                    writer.Line(
                        "        $\"The snapshot's " +
                        label +
                        " holds {" +
                        member.Name +
                        ".Count} elements, but the live array holds {" +
                        source +
                        ".Length}.\", nameof(live));");

                    writer.Line();
                    break;
                case RestoreMode.Nested:
                    writer.Line(member.Name + ".CheckRestoreInto(" + source + ");");
                    break;
            }
        }

        writer.Close();
        writer.Line();

        writer.Line("/// <summary>");
        writer.Line("///     The writes <see cref=\"RestoreInto\" /> makes once its checks pass, ending with <c>OnRestored</c>.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.EditorBrowsableNeverAttribute);
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal void ApplyRestoreInto(" + live + " live)");
        writer.Open();
        foreach (SnapshotMemberModel member in model.Members)
        {
            string target = "live." + member.LiveName;
            switch (member.Restore)
            {
                case RestoreMode.Assign:
                    writer.Line(target + " = " + member.Name + ";");
                    break;
                case RestoreMode.AssignArray:
                    writer.Line(target + " = " + StateArray + ".ToArray<" + member.ElementType + ">(" + member.Name + ");");
                    break;
                case RestoreMode.CopyInPlace:
                    writer.Line(
                        StateArray + ".CopyTo<" + member.ElementType + ">(" + member.Name + ", " + WriteSpan(member, target) + ");");

                    if (member.Count is not null)
                        writer.Line("live." + member.Count + " = " + member.Name + ".Count;");

                    break;
                case RestoreMode.Nested:
                    writer.Line(member.Name + ".ApplyRestoreInto(" + target + ");");
                    break;
            }
        }

        writer.Line("OnRestored(live);");
        writer.Close();
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Runs at the end of <see cref=\"RestoreInto\" />, to restore members the snapshot declares itself");
        writer.Line("///     or rebuild derived live state.");
        writer.Line("/// </summary>");
        writer.Line("partial void OnRestored(" + live + " live);");
    }

    /// <summary>
    ///     Writes a <c>RestoreInto</c> that fails the build where it's called and says why, so a caller gets the reason
    ///     instead of a missing-member error.
    /// </summary>
    private static void EmitCaptureOnlyRestore(CodeWriter writer, SnapshotModel model, string live, string reason)
    {
        string snapshot = model.TypeName.Replace("global::", "");
        string message = snapshot + " is capture-only: " + reason + ". Restore the live object from its owner.";

        writer.Line("/// <summary>");
        writer.Line("///     Not available. This snapshot is capture-only, so its owner restores the live object.");
        writer.Line("/// </summary>");
        writer.Line("[global::System.Obsolete(" + SymbolDisplay.FormatLiteral(message, true) + ", true)]");
        writer.Line(CodeWriter.EditorBrowsableNeverAttribute);
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("internal void RestoreInto(" + live + " live) => throw new global::System.NotSupportedException();");
    }

    private static void EmitReadState(CodeWriter writer, SnapshotModel model, string stateInterface)
    {
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("static " + model.TypeName + " " + stateInterface + ".ReadState" + StateEmitter.ReaderParameters);
        writer.Open();
        StateEmitter.EmitReadFields(writer, model.State);
        StateFieldModel[] initOnly = model.State.Fields.Where(static field => field.InitOnly).ToArray();
        if (initOnly.Length == 0)
        {
            writer.Line("var result = new " + model.TypeName + "();");
        }
        else
        {
            writer.Line("var result = new " + model.TypeName + "()");
            writer.Open();
            foreach (StateFieldModel field in initOnly)
            {
                writer.Line(
                    field.MemberName +
                    " = has" +
                    field.Id +
                    " ? field" +
                    field.Id +
                    " : " +
                    Advanced +
                    "StateCodecs.DefaultValue<" +
                    field.Shape.TypeExpression +
                    ", " +
                    field.Shape.CodecExpression +
                    ">(),");
            }

            writer.Close(";");
        }

        foreach (StateFieldModel field in model.State.Fields)
        {
            if (field.InitOnly)
                continue;

            writer.Line("if (has" + field.Id + ")");
            SnapshotMemberModel? generated = model.Members.FirstOrDefault(member => member.Name == field.MemberName);
            if (generated is null)
            {
                writer.Line("    result." + field.MemberName + " = field" + field.Id + ";");
                continue;
            }

            writer.Line("    " + Store("result", generated, "field" + field.Id));
            if (generated is { IsReference: true, IsList: false } && generated.Shape.Kind != StateShapeKind.String)
            {
                // Data from before the member existed: give it the codec's default rather than leave it null.
                writer.Line("else");
                string fallback = Advanced +
                                  "StateCodecs.DefaultValue<" +
                                  generated.Shape.TypeExpression +
                                  ", " +
                                  generated.Shape.CodecExpression +
                                  ">()!";

                writer.Line("    " + Store("result", generated, fallback));
            }
        }

        writer.Line("result.OnDecoded();");
        writer.Line("return result;");
        writer.Close();
    }
}