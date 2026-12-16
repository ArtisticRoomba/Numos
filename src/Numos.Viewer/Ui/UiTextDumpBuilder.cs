using System.Globalization;
using System.Numerics;
using System.Text;

namespace Numos.Viewer.Ui;

/// <summary>
///     The metrics of one font glyph that <see cref="UiTextDumpBuilder" /> uses to put the glyph on a text line.
/// </summary>
/// <param name="Codepoint">Character the glyph draws.</param>
/// <param name="OffsetX">Left edge of the glyph quad relative to the pen position, in pixels.</param>
/// <param name="OffsetY">Top edge of the glyph quad relative to the line top, in pixels.</param>
/// <param name="AdvanceX">Distance the pen moves after the glyph, in pixels.</param>
/// <param name="LineHeight">Font size of the glyph's font, in pixels.</param>
/// <param name="SpaceAdvance">Advance of the space character in the glyph's font, in pixels.</param>
internal readonly record struct UiDumpGlyph(
    int Codepoint,
    float OffsetX,
    float OffsetY,
    float AdvanceX,
    float LineHeight,
    float SpaceAdvance);

/// <summary>
///     Makes the UI text dump from the glyph quads of the draw lists of a frame. Each draw list with text gives one
///     <c>window</c> line, then one <c>text</c> line for each run of glyphs. The builder rounds the coordinates to full
///     pixels.
/// </summary>
/// <remarks>
///     A run is the glyphs of one draw command, one after the other, on the same line top (1 px of difference or less).
///     A distance of half a space advance or more between two glyphs becomes one space. A distance of more than 1.5
///     space advances, or a glyph to the left of the previous glyph, starts a new run. The builder uses its buffers
///     again, so a frame with no more text than a previous frame does not allocate.
/// </remarks>
internal sealed class UiTextDumpBuilder
{
    private readonly StringBuilder _run = new();
    private readonly StringBuilder _windowText = new();
    private Vector4 _clip;
    private bool _hasCommand;
    private bool _hasRun;
    private float _runHeight;
    private float _runLeft;
    private float _runPen;
    private float _runSpace;
    private float _runTop;
    private char[] _windowName = new char[64];
    private int _windowNameLength;
    private Vector4 _windowRect;

    /// <summary>
    ///     The dump text built since the last <see cref="Clear" />.
    /// </summary>
    public StringBuilder Text { get; } = new();

    public void Clear()
    {
        Text.Clear();
    }

    /// <summary>
    ///     Starts a draw list. Call <see cref="EndList" /> before the next one.
    /// </summary>
    public void BeginList(ReadOnlySpan<char> ownerName)
    {
        if (_windowName.Length < ownerName.Length)
            _windowName = new char[ownerName.Length];

        ownerName.CopyTo(_windowName);
        _windowNameLength = ownerName.Length;
        _windowText.Clear();
        _hasCommand = false;
        _hasRun = false;
    }

    /// <summary>
    ///     Starts a draw command of the current list. Each command makes the window rectangle larger to include its
    ///     clip rectangle, which is (x0, y0, x1, y1) in window-client pixels.
    /// </summary>
    public void BeginCommand(Vector4 clipRect)
    {
        FlushRun();
        _clip = clipRect;
        _windowRect = _hasCommand
            ? new Vector4(
                MathF.Min(_windowRect.X, clipRect.X),
                MathF.Min(_windowRect.Y, clipRect.Y),
                MathF.Max(_windowRect.Z, clipRect.Z),
                MathF.Max(_windowRect.W, clipRect.W))
            : clipRect;

        _hasCommand = true;
    }

    /// <summary>
    ///     Adds one glyph quad of the current command. <paramref name="quad" /> is (x0, y0, x1, y1) in window-client
    ///     pixels. The builder ignores a quad that is fully out of the clip rectangle of the command.
    /// </summary>
    public void AddGlyph(Vector4 quad, in UiDumpGlyph glyph)
    {
        if (quad.Z <= _clip.X || quad.X >= _clip.Z || quad.W <= _clip.Y || quad.Y >= _clip.W)
            return;

        float left = quad.X - glyph.OffsetX;
        float top = quad.Y - glyph.OffsetY;
        if (_hasRun)
        {
            float gap = left - _runPen;
            bool sameRun = MathF.Abs(top - _runTop) <= 1f && gap > -1f && gap <= 1.5f * _runSpace;
            if (!sameRun)
                FlushRun();
            else if (gap >= 0.5f * _runSpace)
                _run.Append(' ');
        }

        if (!_hasRun)
        {
            _hasRun = true;
            _runLeft = left;
            _runTop = top;
            _runHeight = glyph.LineHeight;
            _runSpace = glyph.SpaceAdvance;
        }

        if (glyph.Codepoint is >= Icons.First and <= Icons.Last)
        {
            _run.Append(CultureInfo.InvariantCulture, $"[icon:{glyph.Codepoint:X4}]");
        }
        else
        {
            _run.Append((char)glyph.Codepoint);
        }

        _runPen = left + glyph.AdvanceX;
    }

    /// <summary>
    ///     Ends the current draw list. A list with no text run adds nothing to <see cref="Text" />.
    /// </summary>
    public void EndList()
    {
        FlushRun();
        if (_windowText.Length == 0)
            return;

        Text.Append("window ");
        AppendRect(Text, _windowRect.X, _windowRect.Y, _windowRect.Z, _windowRect.W);
        Text.Append(_windowName.AsSpan(0, _windowNameLength));
        Text.Append('\n');
        Text.Append(_windowText);
    }

    private void FlushRun()
    {
        if (!_hasRun)
            return;

        _hasRun = false;
        _windowText.Append("text ");
        AppendRect(_windowText, _runLeft, _runTop, _runPen, _runTop + _runHeight);
        _windowText.Append(_run);
        _windowText.Append('\n');
        _run.Clear();
    }

    private static void AppendRect(StringBuilder builder, float x0, float y0, float x1, float y1)
    {
        int left = (int)MathF.Round(x0);
        int top = (int)MathF.Round(y0);
        int width = (int)MathF.Round(x1) - left;
        int height = (int)MathF.Round(y1) - top;
        builder.Append(CultureInfo.InvariantCulture, $"{left} {top} {width} {height} ");
    }
}