using System.Globalization;
using Microsoft.CodeAnalysis.CSharp;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.Chunks;

/// <summary>
///     Writes the generated file for one <c>[ChunkComponent]</c> struct.
/// </summary>
internal static class ChunkComponentEmitter
{
    internal const string ModuleInitializerHintName = "NumosChunkDataModuleInitializer.g.cs";

    /// <summary>
    ///     The nested class that registers the fields. The module initializer runs its static initializer.
    /// </summary>
    internal const string HolderName = "Fields";

    internal const string ViewName = "View";

    /// <summary>
    ///     The end of the accessor class name, after the names of the struct and the types around it.
    /// </summary>
    internal const string AccessorClassSuffix = "ComponentAccessors";

    private const string PresenceClassSuffix = "ComponentPresence";
    private const string PresenceMemberName = "Marker";
    private const string SolverChunkType = "global::Numos.API.AtmosSolverChunk";
    private const string SolverChunksType = "global::Numos.API.AtmosSolverChunks";
    private const string GasMixturePageType = "global::Numos.API.AtmosSolverGasMixturePage";

    public static string Emit(ChunkComponentModel component)
    {
        var writer = new CodeWriter();
        writer.Header();
        writer.OpenNamespace(component.Type);
        writer.OpenTypeChain(component.Type);

        WriteFields(writer, component);
        writer.Line();
        WriteView(writer, component);

        writer.CloseTypeChain(component.Type);

        if (component.HasAccessors)
        {
            writer.Line();
            WriteAccessorClass(writer, component);
        }

        if (component.PresenceKey is not null)
        {
            writer.Line();
            WritePresenceClass(writer, component, component.PresenceKey);
        }

        writer.CloseNamespace(component.Type);
        return writer.ToString();
    }

    /// <summary>
    ///     Writes the assembly's module initializer, which registers each <c>[ChunkComponent]</c> field when the
    ///     assembly loads.
    /// </summary>
    /// <param name="holders">
    ///     The fully qualified <see cref="HolderName" /> classes, in a stable order. Each one is nested directly in its
    ///     component struct.
    /// </param>
    /// <remarks>
    ///     A new process can load a <c>.numos</c> file before code reads the fields. For this reason, the initializer
    ///     runs the class constructor of each holder when the assembly loads. That constructor is the same one the lazy
    ///     path runs, so each field registers only one time. The static constructor of the component struct does not
    ///     run early.
    /// </remarks>
    public static string EmitModuleInitializer(EquatableArray<string> holders)
    {
        var writer = new CodeWriter();
        writer.Header();
        writer.OpenModuleInitializer(
            "Numos.API.Generated",
            "ChunkDataModuleInitializer",
            "RegisterChunkFields",
            "Saved chunk fields must be registered before a file that holds them can load.");

        foreach (string holder in holders)
        {
            string declaringType = holder.Substring(0, holder.LastIndexOf('.')).Replace("global::", "");
            writer.Line("Register(typeof(" + holder + "), " + SymbolDisplay.FormatLiteral(declaringType, true) + ");");
        }

        writer.Close();
        writer.Line();
        // The annotation tells the trim analyzer that the class constructor stays, so a trimmable consumer builds
        // without IL2059.
        writer.Line(
            "private static void Register(" +
            "[global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(" +
            "global::System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.NonPublicConstructors)] " +
            "global::System.Type holder, string declaringType)");

        writer.Open();
        writer.Line("try");
        writer.Open();
        writer.Line("global::System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(holder.TypeHandle);");
        writer.Close();
        writer.Line("catch (global::System.TypeInitializationException exception) when (exception.InnerException is not null)");
        writer.Open();
        writer.Line("throw new global::System.InvalidOperationException(");
        writer.Line("    \"Registering the chunk fields of '\" + declaringType + \"' failed: \" + exception.InnerException.Message,");
        writer.Line("    exception.InnerException);");
        writer.Close();
        writer.Close();
        writer.Close();
        writer.Close();
        return writer.ToString();
    }

    private static void WriteFields(CodeWriter writer, ChunkComponentModel component)
    {
        // Every initializer sits in this one generated class, so they run in declaration order on first access, and
        // nothing in the user's own declarations can observe a field before it is registered.
        writer.Line("/// <summary>");
        writer.Line("///     The registered chunk fields of <see cref=\"" + component.TypeDisplay + "\" />, one per component field.");
        writer.Line("/// </summary>");
        writer.Line("/// <remarks>");
        writer.Line(
            "///     Host code passes these to <see cref=\"global::Numos.API.AtmosSimulation.TryGetChunkField{T}\" /> and to the");

        writer.Line("///     recorded chunk data calls such as <see cref=\"global::Numos.API.AtmosSimulation.SetChunkData{T}\" />.");
        writer.Line("/// </remarks>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("public static class " + HolderName);
        writer.Open();
        for (int i = 0; i < component.Fields.Count; i++)
        {
            var field = component.Fields[i];
            string fieldType = "global::Numos.API.ChunkField<" + field.ElementTypeDisplay + ">";
            string length = field.Length?.ToString(CultureInfo.InvariantCulture) ?? "null";
            if (i > 0)
                writer.Line();

            writer.Line("/// <summary>");
            writer.Line("///     Gets the chunk field that stores <see cref=\"" + FieldCref(component, field) + "\" />.");
            writer.Line("/// </summary>");
            writer.Line("public static " + fieldType + " " + CodeWriter.Escape(field.Name) + " { get; } =");
            writer.Line("    " + RegisterExpression(fieldType, field.Key, !field.Scratch, length, component) + ";");
        }

        if (component.PresenceKey is not null)
        {
            // The module initializer runs this class constructor. This constructor runs the constructor of the presence
            // class, so the presence class registers the presence marker before Numos can load a file that contains
            // it. The presence class is file-local, so the initializer cannot use its name.
            writer.Line();
            writer.Line("static " + HolderName + "()");
            writer.Open();
            writer.Line(
                "global::System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(" +
                PresenceClassReference(component) +
                ").TypeHandle);");

            writer.Close();
        }

        writer.Close();
    }

    private static void WritePresenceClass(CodeWriter writer, ChunkComponentModel component, string key)
    {
        // A file-local class keeps the marker out of Fields and out of user code, so a recorded host call cannot use
        // the marker. Also, a member name in user code cannot cause a name collision with the presence class.
        writer.Line("/// <summary>");
        writer.Line("///     Holds the hidden saved field that records which chunks and mixture pages have the");
        writer.Line("///     <see cref=\"" + component.TypeDisplay + "\" /> component.");
        writer.Line("/// </summary>");
        writer.Line("/// <remarks>");
        writer.Line("///     Every field of the component is scratch, and a restore drops scratch storage. The marker's storage");
        writer.Line("///     survives a restore, so the component stays present. The marker's value is never read.");
        writer.Line("/// </remarks>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("file static class " + PresenceClassName(component));
        writer.Open();
        writer.Line("/// <summary>");
        writer.Line("///     Gets the marker field. Its storage exists exactly where the component is present.");
        writer.Line("/// </summary>");
        writer.Line("internal static global::Numos.API.ChunkField<byte> " + PresenceMemberName + " { get; } =");
        writer.Line("    " + RegisterExpression("global::Numos.API.ChunkField<byte>", key, true, "1", component) + ";");

        writer.Close();
    }

    private static string RegisterExpression(
        string fieldType, string key, bool rollback, string length, ChunkComponentModel component)
    {
        return fieldType +
               ".Register(" +
               SymbolDisplay.FormatLiteral(key, true) +
               ", rollback: " +
               (rollback ? "true" : "false") +
               ", length: " +
               length +
               (component.ClearOnSleep ? ", clearOnSleep: true" : "") +
               (component.ClearOnVacuum ? ", clearOnVacuum: true" : "") +
               (component.ClearOnWake ? ", clearOnWake: true" : "") +
               ")";
    }

    private static void WriteView(CodeWriter writer, ChunkComponentModel component)
    {
        writer.Line("/// <summary>");
        writer.Line(
            "///     The storage of every field of <see cref=\"" + component.TypeDisplay + "\" /> in one chunk or mixture page.");

        writer.Line("/// </summary>");
        writer.Line("/// <remarks>");
        writer.Line(
            "///     The spans are live, so writes land in the chunk's storage. They stay valid only until the tick that produced");

        writer.Line("///     the view ends. A per-voxel field has one value per voxel, or one per cell on a mixture page.");
        writer.Line("/// </remarks>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("public readonly ref struct " + ViewName);
        writer.Open();
        WriteViewConstructor(writer, component, SolverChunkType, "chunk");
        writer.Line();
        WriteViewConstructor(writer, component, GasMixturePageType, "page");

        foreach (var field in component.Fields)
        {
            writer.Line();
            writer.Line("/// <summary>");
            writer.Line(
                "///     Gets the values of <see cref=\"" +
                FieldCref(component, field) +
                "\" />, " +
                (field.Length is { } length
                    ? (length == 1 ? "one" : length.ToString(CultureInfo.InvariantCulture)) + " per chunk."
                    : "one per voxel."));

            writer.Line("/// </summary>");
            writer.Line("public global::System.Span<" + field.ElementTypeDisplay + "> " + CodeWriter.Escape(field.Name) + " { get; }");
        }

        writer.Close();
    }

    private static void WriteViewConstructor(
        CodeWriter writer, ChunkComponentModel component,
        string sourceType, string sourceName)
    {
        writer.Line("internal " + ViewName + "(" + sourceType + " " + sourceName + ")");
        writer.Open();

        // This constructor makes each view, so a view always makes sure that the presence marker has storage.
        if (component.PresenceKey is not null)
            writer.Line(sourceName + ".Get(" + PresenceReference(component) + ");");

        foreach (var field in component.Fields)
        {
            string name = CodeWriter.Escape(field.Name);
            writer.Line("this." + name + " = " + sourceName + ".Get(" + FieldReference(component, field) + ").AsSpan();");
        }

        writer.Close();
    }

    private static void WriteAccessorClass(CodeWriter writer, ChunkComponentModel component)
    {
        string name = component.AccessorName;
        string view = component.TypeDisplay + "." + ViewName;

        // A restore keeps saved storage and discards scratch storage, so only saved storage gives Has a stable result.
        // A component without a saved field reads the presence marker.
        var anchor = component.PresenceKey is null
            ? component.Fields.First(static field => !field.Scratch)
            : null;

        string first = anchor is null ? PresenceReference(component) : FieldReference(component, anchor);
        string? firstCref = anchor is null ? null : FieldCref(component, anchor);
        string enumerable = CodeWriter.Escape(name + "Chunks");
        string item = CodeWriter.Escape(name + "Chunk");
        string access = component.IsPublic ? "public" : "internal";

        writer.Line("/// <summary>");
        writer.Line("///     Chunk view accessors for the <see cref=\"" + component.TypeDisplay + "\" /> component.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line(access + " static partial class " + component.AccessorClassName);
        writer.Open();

        WriteSourceAccessors(writer, component, SolverChunkType, "chunk", "chunk", name, view, first, firstCref);
        writer.Line();
        WriteSourceAccessors(writer, component, GasMixturePageType, "page", "mixture page", name, view, first, firstCref);
        writer.Line();

        writer.Line("extension(" + SolverChunksType + " chunks)");
        writer.Open();
        writer.Line("/// <summary>");
        if (firstCref is not null)
        {
            writer.Line(
                "///     Enumerates the chunks that have storage for <see cref=\"" +
                firstCref +
                "\" />, in grid order, with their views.");

            writer.Line("/// </summary>");
            writer.Line("/// <remarks>");
            writer.Line(
                "///     A chunk without that storage is skipped and gains nothing. Each yielded view creates the storage of any other");

            writer.Line("///     field that the chunk lacks, as <c>Get" + name + "()</c> does.");
        }
        else
        {
            writer.Line(
                "///     Enumerates the chunks that have the <see cref=\"" +
                component.TypeDisplay +
                "\" /> component, in grid order, with");

            writer.Line("///     their views.");
            writer.Line("/// </summary>");
            writer.Line("/// <remarks>");
            writer.Line(
                "///     A chunk without the component is skipped and gains nothing. Each yielded view creates the storage of any");

            writer.Line(
                "///     field that the chunk lacks, as <c>Get" + name + "()</c> does. Every field is scratch, so the fields start at");

            writer.Line("///     zero again after a restore.");
        }

        writer.Line("/// </remarks>");
        writer.Line("public " + enumerable + " With" + name + "() => new(chunks);");
        writer.Close();

        writer.Line();
        WriteEnumerable(writer, enumerable, item, view, first);
        writer.Line();
        WriteItem(writer, item, name, view);

        writer.Close();
    }

    private static void WriteSourceAccessors(
        CodeWriter writer, ChunkComponentModel component, string sourceType,
        string sourceName, string noun, string name,
        string view, string first, string? firstCref)
    {
        writer.Line("extension(" + sourceType + " " + sourceName + ")");
        writer.Open();

        writer.Line("/// <summary>");
        writer.Line(
            "///     Gets the " +
            noun +
            "'s storage for every field of the component, creating the storage of each field the " +
            noun +
            " lacks.");

        writer.Line("/// </summary>");
        if (firstCref is null)
        {
            writer.Line("/// <remarks>");
            writer.Line(
                "///     It also marks the " +
                noun +
                " as having the component. The mark is saved, so the " +
                noun +
                " keeps the component");

            writer.Line("///     through a restore.");
            writer.Line("/// </remarks>");
        }

        writer.Line("public " + view + " Get" + name + "() => new(" + sourceName + ");");
        writer.Line();

        writer.Line("/// <summary>");
        if (firstCref is not null)
        {
            writer.Line("///     Gets the " + noun + "'s storage for every field of the component if the " + noun + " has storage for");
            writer.Line("///     <see cref=\"" + firstCref + "\" />.");
            writer.Line("/// </summary>");
            writer.Line(
                "/// <param name=\"view\">The view, or <see langword=\"default\" /> when this returns <see langword=\"false\" />.</param>");

            writer.Line(
                "/// <returns><see langword=\"false\" /> when the " +
                noun +
                " has no storage for that field. Nothing is created then.</returns>");

            writer.Line("/// <remarks>");
            writer.Line(
                "///     When it returns <see langword=\"true\" />, it creates the storage of any other field that the " +
                noun +
                " lacks.");
        }
        else
        {
            writer.Line("///     Gets the " + noun + "'s storage for every field of the component if the " + noun + " has the");
            writer.Line("///     <see cref=\"" + component.TypeDisplay + "\" /> component.");
            writer.Line("/// </summary>");
            writer.Line(
                "/// <param name=\"view\">The view, or <see langword=\"default\" /> when this returns <see langword=\"false\" />.</param>");

            writer.Line(
                "/// <returns><see langword=\"false\" /> when the " +
                noun +
                " does not have the component. Nothing is created then.</returns>");

            writer.Line("/// <remarks>");
            writer.Line(
                "///     When it returns <see langword=\"true\" />, it creates the storage of any field that the " +
                noun +
                " lacks, so it");

            writer.Line("///     can allocate. Every field is scratch, so after a restore the fields start at zero.");
        }

        writer.Line("/// </remarks>");
        writer.Line("public bool TryGet" + name + "(out " + view + " view)");
        writer.Open();
        writer.Line("if (!" + sourceName + ".Has(" + first + "))");
        writer.Open();
        writer.Line("view = default;");
        writer.Line("return false;");
        writer.Close();
        writer.Line();
        writer.Line("view = new " + view + "(" + sourceName + ");");
        writer.Line("return true;");
        writer.Close();
        writer.Line();

        writer.Line("/// <summary>");
        writer.Line(
            firstCref is not null
                ? "///     Gets whether the " + noun + " has storage for <see cref=\"" + firstCref + "\" />. Never creates storage."
                : "///     Gets whether the " +
                  noun +
                  " has the <see cref=\"" +
                  component.TypeDisplay +
                  "\" /> component. Never creates storage.");

        writer.Line("/// </summary>");
        writer.Line("public bool Has" + name + " => " + sourceName + ".Has(" + first + ");");

        writer.Close();
    }

    private static void WriteEnumerable(CodeWriter writer, string enumerable, string item, string view, string first)
    {
        writer.Line("/// <summary>");
        writer.Line("///     The chunks of one simulation that have the component. Use it in a <see langword=\"foreach\" /> loop.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("public readonly struct " + enumerable);
        writer.Open();
        writer.Line("private readonly " + SolverChunksType + " _chunks;");
        writer.Line();
        writer.Line("internal " + enumerable + "(" + SolverChunksType + " chunks)");
        writer.Open();
        writer.Line("_chunks = chunks;");
        writer.Close();
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Returns an allocation-free enumerator over the chunks.");
        writer.Line("/// </summary>");
        writer.Line("public Enumerator GetEnumerator() => new(_chunks);");
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Steps through the chunks that have the component.");
        writer.Line("/// </summary>");
        writer.Line("public struct Enumerator");
        writer.Open();
        writer.Line("private readonly " + SolverChunksType + " _chunks;");
        writer.Line("private readonly int _count;");
        writer.Line("private int _index;");
        writer.Line("private " + SolverChunkType + " _current;");
        writer.Line();
        writer.Line("internal Enumerator(" + SolverChunksType + " chunks)");
        writer.Open();
        writer.Line("_chunks = chunks;");
        writer.Line("_count = chunks.Count;");
        writer.Line("_index = -1;");
        writer.Line("_current = default;");
        writer.Close();
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Gets the chunk at the enumerator's position, with its view.");
        writer.Line("/// </summary>");
        writer.Line("public readonly " + item + " Current => new(_current, new " + view + "(_current));");
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Advances to the next chunk that has the component.");
        writer.Line("/// </summary>");
        writer.Line("/// <returns><see langword=\"false\" /> after the last such chunk.</returns>");
        writer.Line("public bool MoveNext()");
        writer.Open();
        writer.Line("while (++_index < _count)");
        writer.Open();
        writer.Line(SolverChunkType + " chunk = _chunks[_index];");
        writer.Line("if (chunk.Has(" + first + "))");
        writer.Open();
        writer.Line("_current = chunk;");
        writer.Line("return true;");
        writer.Close();
        writer.Close();
        writer.Line();
        writer.Line("_current = default;");
        writer.Line("return false;");
        writer.Close();
        writer.Close();
        writer.Close();
    }

    private static void WriteItem(CodeWriter writer, string item, string name, string view)
    {
        string property = CodeWriter.Escape(name);
        writer.Line("/// <summary>");
        writer.Line("///     One chunk that has the component, with its view.");
        writer.Line("/// </summary>");
        writer.Line(CodeWriter.GeneratedCodeAttribute);
        writer.Line("public readonly ref struct " + item);
        writer.Open();
        writer.Line("internal " + item + "(" + SolverChunkType + " chunk, " + view + " view)");
        writer.Open();
        writer.Line("Chunk = chunk;");
        writer.Line("this." + property + " = view;");
        writer.Close();
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Gets the chunk.");
        writer.Line("/// </summary>");
        writer.Line("public " + SolverChunkType + " Chunk { get; }");
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Gets the chunk's storage for every field of the component.");
        writer.Line("/// </summary>");
        writer.Line("public " + view + " " + property + " { get; }");
        writer.Line();
        writer.Line("/// <summary>");
        writer.Line("///     Splits the item into the chunk and the view.");
        writer.Line("/// </summary>");
        writer.Line("/// <param name=\"chunk\">The chunk.</param>");
        writer.Line("/// <param name=\"view\">The chunk's storage for every field of the component.</param>");
        writer.Line("public void Deconstruct(out " + SolverChunkType + " chunk, out " + view + " view)");
        writer.Open();
        writer.Line("chunk = Chunk;");
        writer.Line("view = this." + property + ";");
        writer.Close();
        writer.Close();
    }

    private static string FieldReference(ChunkComponentModel component, ChunkComponentFieldModel field)
    {
        return component.TypeDisplay + "." + HolderName + "." + CodeWriter.Escape(field.Name);
    }

    private static string FieldCref(ChunkComponentModel component, ChunkComponentFieldModel field)
    {
        return component.TypeDisplay + "." + CodeWriter.Escape(field.Name);
    }

    /// <summary>
    ///     Gets the name of the file-local presence class.
    /// </summary>
    /// <remarks>
    ///     The name is longer than the name of the outermost type in the struct's chain. It is also different from the
    ///     accessor class name, so no other type in the file has the same name. A file-local class cannot cause a name
    ///     collision with a type in a different file.
    /// </remarks>
    private static string PresenceClassName(ChunkComponentModel component)
    {
        string accessors = component.AccessorClassName;
        return accessors.Substring(0, accessors.Length - AccessorClassSuffix.Length) + PresenceClassSuffix;
    }

    /// <summary>
    ///     Gets the fully qualified name of the presence class, so the struct code uses the class and not a member
    ///     with the same name.
    /// </summary>
    private static string PresenceClassReference(ChunkComponentModel component)
    {
        string @namespace = component.Type.Namespace;
        return "global::" + (@namespace.Length > 0 ? @namespace + "." : "") + PresenceClassName(component);
    }

    private static string PresenceReference(ChunkComponentModel component)
    {
        return PresenceClassReference(component) + "." + PresenceMemberName;
    }
}