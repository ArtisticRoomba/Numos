using System.Numerics;
using Numos.Viewer.Ui;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class UiTextDumpBuilderTests
{
    private const float Advance = 7f;
    private const float LineHeight = 13f;

    private static readonly Vector4 WideClip = new(0f, 0f, 1000f, 1000f);

    [Test]
    public void Glyphs_OnOneLine_FormOneRunWithWindowLine()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("Toolbar###toolbar");
        builder.BeginCommand(new Vector4(10f, 20f, 210f, 60f));
        AddText(builder, "Run", 12f, 30f);
        builder.EndList();

        Assert.That(
            builder.Text.ToString(),
            Is.EqualTo(
                "window 10 20 200 40 Toolbar###toolbar\n" +
                "text 12 30 21 13 Run\n"));
    }

    [Test]
    public void Gap_UpToOneAndAHalfSpaces_InsertsOneSpace_AndWiderGap_StartsNewRun()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        AddText(builder, "New", 0f, 0f);
        // One space advance after "New", which ends at 21.
        AddText(builder, "Sim", 28f, 0f);
        // Exactly 1.5 space advances after "Sim", which ends at 49, still joins.
        AddText(builder, "A", 49f + 1.5f * Advance, 0f);
        // More than 1.5 space advances after "A", which ends at 66.5, as between two ImGui buttons.
        AddText(builder, "B", 66.5f + 1.5f * Advance + 1f, 0f);
        builder.EndList();

        Assert.That(
            builder.Text.ToString(),
            Is.EqualTo(
                "window 0 0 1000 1000 w\n" +
                "text 0 0 66 13 New Sim A\n" +
                "text 78 0 7 13 B\n"));
    }

    [Test]
    public void SmallGap_AddsNoSpace()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        AddText(builder, "ab", 0f, 0f);
        AddText(builder, "c", 14f + 3f, 0f);
        builder.EndList();

        Assert.That(builder.Text.ToString(), Does.EndWith("text 0 0 24 13 abc\n"));
    }

    [Test]
    public void DifferentLineTop_StartsNewRun_ButOnePixelJitterDoesNot()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        AddText(builder, "ab", 0f, 0f);
        AddText(builder, "c", 14f, 1f);
        AddText(builder, "d", 21f, 15f);
        builder.EndList();

        Assert.That(
            builder.Text.ToString(),
            Is.EqualTo(
                "window 0 0 1000 1000 w\n" +
                "text 0 0 21 13 abc\n" +
                "text 21 15 7 13 d\n"));
    }

    [Test]
    public void GlyphOffsets_AreRemoved_SoTheRunStartsAtThePen()
    {
        // A lower-case glyph's quad starts below and right of the pen. The run rectangle uses the line top.
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        builder.AddGlyph(new Vector4(101f, 54f, 106f, 61f), Glyph('a', 1f, 4f));
        builder.AddGlyph(new Vector4(107f, 51f, 112f, 61f), Glyph('b', 0f, 1f));
        builder.EndList();

        Assert.That(builder.Text.ToString(), Does.EndWith("text 100 50 14 13 ab\n"));
    }

    [Test]
    public void IconGlyph_PrintsItsCodepoint()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        builder.AddGlyph(new Vector4(1f, 1f, 12f, 12f), Glyph(Icons.First + 4, 1f, 1f, 13f));
        AddText(builder, "Run", 20f, 0f);
        builder.EndList();

        Assert.That(builder.Text.ToString(), Does.EndWith("text 0 0 41 13 [icon:E004] Run\n"));
    }

    [Test]
    public void GlyphOutsideClip_IsSkipped_AndCommandBreaksRuns()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(new Vector4(0f, 0f, 20f, 20f));
        AddText(builder, "ab", 0f, 0f);
        AddText(builder, "x", 30f, 0f);
        builder.BeginCommand(new Vector4(0f, 0f, 100f, 40f));
        AddText(builder, "c", 14f, 0f);
        builder.EndList();

        Assert.That(
            builder.Text.ToString(),
            Is.EqualTo(
                "window 0 0 100 40 w\n" +
                "text 0 0 14 13 ab\n" +
                "text 14 0 7 13 c\n"));
    }

    [Test]
    public void ListWithoutText_IsLeftOut()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("empty");
        builder.BeginCommand(WideClip);
        builder.EndList();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        AddText(builder, "a", 0f, 0f);
        builder.EndList();

        Assert.That(builder.Text.ToString(), Does.StartWith("window 0 0 1000 1000 w\n"));
    }

    [Test]
    public void Clear_StartsAnEmptyDump()
    {
        var builder = new UiTextDumpBuilder();
        builder.BeginList("w");
        builder.BeginCommand(WideClip);
        AddText(builder, "a", 0f, 0f);
        builder.EndList();
        builder.Clear();

        Assert.That(builder.Text.Length, Is.Zero);
    }

    private static void AddText(UiTextDumpBuilder builder, string text, float x, float top)
    {
        foreach (char c in text)
        {
            builder.AddGlyph(new Vector4(x, top, x + 6f, top + LineHeight), Glyph(c, 0f, 0f));
            x += Advance;
        }
    }

    private static UiDumpGlyph Glyph(int codepoint, float offsetX, float offsetY, float advance = Advance)
    {
        return new UiDumpGlyph(codepoint, offsetX, offsetY, advance, LineHeight, Advance);
    }
}