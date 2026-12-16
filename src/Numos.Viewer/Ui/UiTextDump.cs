using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using ImGuiNET;

namespace Numos.Viewer.Ui;

/// <summary>
///     Writes the text that the viewer drew in the last ImGui frame to the file in <see cref="EnvironmentVariable" />.
///     A test script can then find labels and their positions without screenshots.
/// </summary>
/// <remarks>
///     Each line is <c>window x y w h owner-name</c> or <c>text x y w h string</c>, in window-client pixels from the
///     top-left corner. The dump writes a <c>.tmp</c> file and renames it over the file, and only when the content
///     changes. The dump reads glyph quads, so a glyph that ImGui clipped through a change to its UVs is missing.
/// </remarks>
internal sealed unsafe class UiTextDump
{
    /// <summary>
    ///     The environment variable that contains the absolute path of the dump file.
    /// </summary>
    public const string EnvironmentVariable = "NUMOS_VIEWER_UI_DUMP";

    private readonly UiTextDumpBuilder _builder = new();
    private readonly Dictionary<GlyphKey, UiDumpGlyph> _glyphs = [];
    private readonly string _path;
    private readonly string _tempPath;
    private readonly StringBuilder _written = new();
    private nint _glyphTexture;
    private bool _hasWritten;
    private char[] _nameBuffer = new char[64];
    private bool _reportedError;

    private UiTextDump(string path)
    {
        _path = path;
        _tempPath = path + ".tmp";
    }

    /// <summary>
    ///     Returns a dump for the path in <see cref="EnvironmentVariable" />, or <see langword="null" /> when the
    ///     variable is not set or is empty.
    /// </summary>
    public static UiTextDump? FromEnvironment()
    {
        string? path = Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.IsNullOrEmpty(path) ? null : new UiTextDump(path);
    }

    /// <summary>
    ///     Reads the draw data of the frame that ImGui rendered last and writes the dump if it changed. Call it after
    ///     <c>rlImGui.End</c> and before the next <c>ImGui.NewFrame</c>. Only between these two calls is the draw data
    ///     correct.
    /// </summary>
    public void Capture()
    {
        var drawData = ImGui.GetDrawData();
        if (drawData.NativePtr == null || drawData.NativePtr->Valid == 0)
            return;

        nint fontTexture = ImGui.GetIO().Fonts.TexID;
        if (fontTexture != _glyphTexture)
            BuildGlyphTable(fontTexture);

        _builder.Clear();
        var origin = drawData.DisplayPos;
        var lists = (ImDrawList**)drawData.NativePtr->CmdLists.Data;
        for (int i = 0; i < drawData.NativePtr->CmdLists.Size; i++)
            AddList(lists[i], origin, fontTexture);

        var text = _builder.Text;
        if (_hasWritten && text.Equals(_written))
            return;

        try
        {
            File.WriteAllText(_tempPath, text.ToString());
            File.Move(_tempPath, _path, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!_reportedError)
                Console.Error.WriteLine($"{EnvironmentVariable}: {exception.Message}");

            _reportedError = true;
            return;
        }

        _written.Clear().Append(text);
        _hasWritten = true;
    }

    private void AddList(ImDrawList* list, Vector2 origin, nint fontTexture)
    {
        var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(list->_OwnerName);
        int nameLength = Encoding.UTF8.GetMaxCharCount(name.Length);
        if (_nameBuffer.Length < nameLength)
            _nameBuffer = new char[nameLength];

        nameLength = Encoding.UTF8.GetChars(name, _nameBuffer);
        _builder.BeginList(_nameBuffer.AsSpan(0, nameLength));

        var commands = (ImDrawCmd*)list->CmdBuffer.Data;
        var vertices = (ImDrawVert*)list->VtxBuffer.Data;
        var indices = (ushort*)list->IdxBuffer.Data;
        var shift = new Vector4(origin.X, origin.Y, origin.X, origin.Y);
        for (int c = 0; c < list->CmdBuffer.Size; c++)
        {
            ImDrawCmd* command = commands + c;
            if (command->UserCallback != 0)
                continue;

            _builder.BeginCommand(command->ClipRect - shift);
            if (command->TextureId != fontTexture)
                continue;

            AddGlyphQuads(command, vertices, indices, origin);
        }

        _builder.EndList();
    }

    /// <summary>
    ///     ImGui draws a glyph as vertices a..a+3 with the indices a, a+1, a+2, a, a+2, a+3. Its first vertex has the
    ///     glyph's (U0, V0) and its third vertex has the glyph's (U1, V1), so the pair identifies the glyph.
    /// </summary>
    private void AddGlyphQuads(ImDrawCmd* command, ImDrawVert* vertices, ushort* indices, Vector2 origin)
    {
        ushort* index = indices + command->IdxOffset;
        ImDrawVert* baseVertex = vertices + command->VtxOffset;
        int count = (int)command->ElemCount;
        int i = 0;
        while (i + 6 <= count)
        {
            int a = index[i];
            bool isQuad = index[i + 1] == a + 1 &&
                          index[i + 2] == a + 2 &&
                          index[i + 3] == a &&
                          index[i + 4] == a + 2 &&
                          index[i + 5] == a + 3;

            if (!isQuad)
            {
                i += 3;
                continue;
            }

            ImDrawVert* first = baseVertex + a;
            ImDrawVert* third = first + 2;
            var key = new GlyphKey(first->uv.X, first->uv.Y, third->uv.X, third->uv.Y);
            if (!_glyphs.TryGetValue(key, out var glyph))
            {
                i += 3;
                continue;
            }

            var quad = new Vector4(
                first->pos.X - origin.X,
                first->pos.Y - origin.Y,
                third->pos.X - origin.X,
                third->pos.Y - origin.Y);

            _builder.AddGlyph(quad, glyph);
            i += 6;
        }
    }

    private void BuildGlyphTable(nint fontTexture)
    {
        _glyphs.Clear();
        _glyphTexture = fontTexture;
        var fonts = ImGui.GetIO().Fonts.NativePtr->Fonts;
        var fontPointers = (ImFont**)fonts.Data;
        for (int f = 0; f < fonts.Size; f++)
        {
            ImFont* font = fontPointers[f];
            var space = (NativeGlyph*)ImGuiNative.ImFont_FindGlyphNoFallback(font, ' ');
            float spaceAdvance = space != null ? space->AdvanceX : font->FallbackAdvanceX;
            var glyphs = (NativeGlyph*)font->Glyphs.Data;
            for (int g = 0; g < font->Glyphs.Size; g++)
            {
                NativeGlyph* glyph = glyphs + g;
                if (!glyph->Visible)
                    continue;

                var key = new GlyphKey(glyph->U0, glyph->V0, glyph->U1, glyph->V1);
                _glyphs.TryAdd(
                    key,
                    new UiDumpGlyph(
                        glyph->Codepoint,
                        glyph->X0,
                        glyph->Y0,
                        glyph->AdvanceX,
                        font->FontSize,
                        spaceAdvance));
            }
        }
    }

    private readonly record struct GlyphKey(float U0, float V0, float U1, float V1);

    /// <summary>
    ///     The native <c>ImFontGlyph</c>. ImGui.NET's <see cref="ImFontGlyph" /> gives each bit field of the first
    ///     word its own <see langword="uint" />, so its length in bytes and its offsets are different from the native
    ///     array.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGlyph
    {
        private uint _bits;
        public float AdvanceX;
        public float X0;
        public float Y0;
        public float X1;
        public float Y1;
        public float U0;
        public float V0;
        public float U1;
        public float V1;

        // The bit fields are Colored:1, Visible:1 and Codepoint:30, from the low bit up.
        public bool Visible => (_bits & 2u) != 0;

        public int Codepoint => (int)(_bits >> 2);
    }
}