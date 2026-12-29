using System.Numerics;
using System.Text;
using ImGuiNET;

namespace Numos.Viewer.Ui;

internal static class ImGuiExtensions
{
    private const ImGuiWindowFlags DefaultModalFlags =
        ImGuiWindowFlags.AlwaysAutoResize |
        ImGuiWindowFlags.NoSavedSettings;

    private const string ShortcutGap = "        ";

    private const float StateIconGap = 4f;
    private const string HelpGlyph = "(?)";
    private const float HelpPadding = 4f;

    /// <summary>
    ///     Flags for compact readout tables: columns fit their content and rows are separated by light rules.
    /// </summary>
    public const ImGuiTableFlags ReadoutTableFlags =
        ImGuiTableFlags.SizingFixedFit |
        ImGuiTableFlags.BordersInnerH |
        ImGuiTableFlags.NoSavedSettings;

    /// <summary>
    ///     Draws a menu item with a shortcut hint and a clear gap between the label and the hint.
    /// </summary>
    /// <param name="label">The item label.</param>
    /// <param name="shortcut">The shortcut text, such as <c>Ctrl+S</c>.</param>
    /// <returns>True when the item was clicked.</returns>
    public static bool MenuItemWithShortcut(string label, string shortcut)
    {
        // ImGui sizes the menu columns from ItemSpacing when the popup begins, so the gap cannot be changed
        // per item without also changing the menu bar headers. Leading spaces widen the shortcut column instead.
        return ImGui.MenuItem(label, ShortcutGap + shortcut);
    }

    /// <summary>
    ///     Begins a window whose ImGui ID comes from <paramref name="id" /> alone.
    /// </summary>
    /// <param name="id">The stable window ID. Saved layouts refer to it, so it must not change.</param>
    /// <param name="title">The visible, possibly localized title.</param>
    /// <param name="isOpen">The open state shown by the close button.</param>
    /// <param name="firstUsePosition">The position used when no saved layout exists.</param>
    /// <param name="firstUseSize">The size used when no saved layout exists.</param>
    /// <param name="flags">The window flags.</param>
    public static WindowScope BeginWindow(
        string id,
        string title,
        ref bool isOpen,
        Vector2 firstUsePosition,
        Vector2 firstUseSize,
        ImGuiWindowFlags flags = ImGuiWindowFlags.None)
    {
        return BeginWindow($"{title}###{id}", ref isOpen, firstUsePosition, firstUseSize, flags);
    }

    public static WindowScope BeginWindow(
        string title,
        ref bool isOpen,
        Vector2 firstUsePosition,
        Vector2 firstUseSize,
        ImGuiWindowFlags flags = ImGuiWindowFlags.None)
    {
        ImGui.SetNextWindowPos(firstUsePosition, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(firstUseSize, ImGuiCond.FirstUseEver);
        return BeginWindow(title, ref isOpen, flags);
    }

    public static WindowScope BeginWindow(string title, ref bool isOpen, ImGuiWindowFlags flags = ImGuiWindowFlags.None)
    {
        bool isVisible = ImGui.Begin(title, ref isOpen, flags);
        if (isVisible)
            ImGui.PushTextWrapPos(0f);

        return new WindowScope(isVisible);
    }

    public static PopupScope BeginPopupModal(
        string popupId,
        ref bool isOpen,
        ImGuiWindowFlags flags = DefaultModalFlags)
    {
        return new PopupScope(ImGui.BeginPopupModal(popupId, ref isOpen, flags));
    }

    /// <summary>
    ///     Returns a scope for an open modal popup with no close button in its title bar.
    /// </summary>
    public static PopupScope BeginPopupModal(string popupId)
    {
        return new PopupScope(ImGui.BeginPopupModal(popupId, DefaultModalFlags));
    }

    public static void OpenPopupWhenRequested(string popupId, ref bool isRequested)
    {
        if (!isRequested)
            return;

        ImGui.OpenPopup(popupId);
        isRequested = false;
    }

    public static void TextCentered(
        string text,
        Action<string>? renderText = null)
    {
        float textWidth = ImGui.CalcTextSize(text).X;
        float centeredX = ImGui.GetCursorPosX() + Math.Max(0f, (ImGui.GetContentRegionAvail().X - textWidth) * 0.5f);

        ImGui.SetCursorPosX(centeredX);
        (renderText ?? ImGui.TextUnformatted)(text);
    }

    /// <summary>
    ///     Draws text in the disabled style, and does not use it as a printf format.
    /// </summary>
    /// <param name="text">The text to draw.</param>
    public static void TextDisabledUnformatted(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    /// <summary>
    ///     Draws text in a color, and does not use it as a printf format.
    /// </summary>
    /// <param name="color">The text color.</param>
    /// <param name="text">The text to draw.</param>
    public static void TextColoredUnformatted(Vector4 color, string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        ImGui.TextUnformatted(text);
        ImGui.PopStyleColor();
    }

    /// <summary>
    ///     Draws text that wraps at the window edge, and does not use it as a printf format.
    /// </summary>
    /// <param name="text">The text to draw.</param>
    public static void TextWrappedUnformatted(string text)
    {
        ImGui.PushTextWrapPos(0f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
    }

    public static string Ellipsize(string text, float width)
    {
        if (ImGui.CalcTextSize(text).X <= width)
            return text;

        const string ellipsis = "...";
        float prefixWidth = width - ImGui.CalcTextSize(ellipsis).X;
        if (prefixWidth < 0f)
            return string.Empty;

        return text[..GetFittingPrefixLength(text, prefixWidth)].TrimEnd() + ellipsis;
    }

    public static bool WrappedCheckbox(string label, string id, ref bool value)
    {
        float width = ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemInnerSpacing.X;
        StringBuilder? wrapped = null;
        string remaining = label;
        while (remaining.Length > 0 && ImGui.CalcTextSize(remaining).X > width)
        {
            int fit = GetFittingPrefixLength(remaining, width);
            int space = remaining.LastIndexOf(' ', Math.Min(fit, remaining.Length - 1));
            int lineEnd = space > 0 ? space : fit;
            if (lineEnd == 0)
                lineEnd = remaining.Length >= 2 && char.IsSurrogatePair(remaining, 0) ? 2 : 1;

            wrapped ??= new StringBuilder(label.Length + 4);
            wrapped.Append(remaining.AsSpan(0, lineEnd)).Append('\n');
            remaining = remaining[lineEnd..].TrimStart();
        }

        string visible = wrapped?.Append(remaining).ToString() ?? remaining;
        return ImGui.Checkbox($"{visible}###{id}", ref value);
    }

    private static int GetFittingPrefixLength(string text, float width)
    {
        int first = 0;
        int last = text.Length;
        while (first < last)
        {
            int middle = first + (last - first + 1) / 2;
            if (ImGui.CalcTextSize(text[..middle]).X <= width)
                first = middle;
            else
                last = middle - 1;
        }

        if (first > 0 && first < text.Length && char.IsHighSurrogate(text[first - 1]))
            first--;

        return first;
    }

    public static bool SelectableText(string text, bool selected = false, bool muted = false)
    {
        var start = ImGui.GetCursorPos();
        float width = MathF.Max(1f, ImGui.GetContentRegionAvail().X);
        float height = ImGui.CalcTextSize(text, false, width).Y;
        bool pressed = ImGui.Selectable("##text", selected, ImGuiSelectableFlags.None, new Vector2(width, height));
        ImGui.SetCursorPos(start);
        ImGui.PushTextWrapPos(start.X + width);
        if (muted)
            TextDisabledUnformatted(text);
        else
            ImGui.TextUnformatted(text);

        ImGui.PopTextWrapPos();
        return pressed;
    }

    /// <summary>
    ///     Shows a tooltip, and does not use the text as a printf format. A later call in the same frame replaces
    ///     the tooltip.
    /// </summary>
    /// <param name="text">The tooltip text.</param>
    public static void TooltipUnformatted(string text)
    {
        ImGui.SetTooltip(text.Replace("%", "%%"));
    }

    public static void StatusField(string label, string value)
    {
        TextDisabledUnformatted(label);
        ImGui.TextUnformatted(value);
    }

    public static string PlaceFieldLabel(string label, float preferredWidth, bool withHelp = false)
    {
        float available = ImGui.GetContentRegionAvail().X - (withHelp ? QuestionTooltipWidth() : 0f);
        float labelWidth = ImGui.CalcTextSize(label, true).X + ImGui.GetStyle().ItemInnerSpacing.X;

        // Keep the field ID when the label moves to its own line during a resize.
        int idStart = label.IndexOf("###", StringComparison.Ordinal);
        string id = idStart < 0 ? label : label[(idStart + 3)..];
        if (preferredWidth + labelWidth <= available)
        {
            ImGui.SetNextItemWidth(preferredWidth);
            return idStart < 0 ? $"{label}###{id}" : label;
        }

        int labelEnd = label.IndexOf("##", StringComparison.Ordinal);
        TextWrappedUnformatted(labelEnd < 0 ? label : label[..labelEnd]);
        ImGui.SetNextItemWidth(Math.Clamp(available, 1f, preferredWidth));
        return $"###{id}";
    }

    public static float QuestionTooltipWidth()
    {
        return ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(HelpGlyph).X + HelpPadding * 2f;
    }

    /// <summary>
    ///     Shows <paramref name="tooltip" /> on hover or keyboard focus. The marker moves down when the line is full.
    /// </summary>
    /// <remarks>
    ///     The affordance is a real item so it gets a usable hit target and a place in the navigation order. Its ID is
    ///     scoped by the tooltip text, so repeated helpers in one window only collide if their text is identical.
    /// </remarks>
    public static void QuestionTooltip(string tooltip)
    {
        float previousItemHeight = ImGui.GetItemRectSize().Y;
        float previousItemMinY = ImGui.GetItemRectMin().Y;
        float right = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;

        if (ImGui.GetItemRectMax().X + QuestionTooltipWidth() <= right)
            ImGui.SameLine();

        ImGui.PushID(tooltip);

        var glyphSize = ImGui.CalcTextSize(HelpGlyph);
        float frameHeight = ImGui.GetFrameHeight();

        float buttonHeight;
        if (previousItemHeight < frameHeight)
        {
            // Match the glyph height so the button does not grow the line.
            buttonHeight = glyphSize.Y;
        }
        else
        {
            // Use frame height so the glyph centers on the widget's label.
            buttonHeight = MathF.Max(glyphSize.Y, frameHeight);
        }

        var buttonSize = new Vector2(glyphSize.X + HelpPadding * 2f, buttonHeight);

        var cursor = ImGui.GetCursorScreenPos();
        float centeredY = previousItemMinY + (previousItemHeight - buttonSize.Y) * 0.5f;
        var origin = cursor with { Y = MathF.Max(cursor.Y, centeredY) };
        ImGui.SetCursorScreenPos(origin);
        ImGui.InvisibleButton("##question-tooltip", buttonSize, ImGuiButtonFlags.EnableNav);

        ImGui.GetWindowDrawList().AddText(
            origin + (buttonSize - glyphSize) * 0.5f,
            ImGui.ColorConvertFloat4ToU32(ViewerTheme.SecondaryText),
            HelpGlyph);

        // IsItemFocused stays true after a mouse click, so only treat focus as a request while the nav cursor is
        // actually showing.
        bool keyboardFocused = ImGui.IsItemFocused() && ImGui.GetIO().NavVisible;
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.ForTooltip) || keyboardFocused)
            WrappedTooltip(tooltip);

        ImGui.PopID();
    }

    /// <summary>
    ///     Shows a wrapped tooltip while the mouse is over the previous item, including a disabled one.
    /// </summary>
    /// <param name="text">The tooltip body.</param>
    public static void ItemTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled | ImGuiHoveredFlags.ForTooltip))
            WrappedTooltip(text);
    }

    /// <summary>
    ///     Draws a tooltip whose body wraps at 24 font sizes. The caller decides when to show it.
    /// </summary>
    /// <param name="text">The tooltip body.</param>
    /// <param name="title">An optional line above the body that does not wrap.</param>
    public static void WrappedTooltip(string text, string? title = null)
    {
        if (!ImGui.BeginTooltip())
            return;

        if (title != null)
            ImGui.TextUnformatted(title);

        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 24f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    /// <summary>
    ///     Begins a table with text wrapping turned off until the scope is disposed.
    /// </summary>
    /// <remarks>
    ///     The window wraps text at the content edge, which inside a table is the cell edge. Auto-fit columns measure
    ///     their wrapped content, so with wrapping on they become as narrow as their widest word. A cell that must wrap
    ///     can push its own wrap position.
    /// </remarks>
    /// <param name="id">Table ID, unique within the current window.</param>
    /// <param name="columns">Number of columns.</param>
    /// <param name="flags">Table flags, passed through to <c>ImGui.BeginTable</c>.</param>
    /// <param name="outerSize">Outer size, passed through to <c>ImGui.BeginTable</c>.</param>
    public static TableScope BeginTable(
        string id,
        int columns,
        ImGuiTableFlags flags,
        Vector2 outerSize = default)
    {
        ImGui.PushTextWrapPos(-1f);
        return new TableScope(ImGui.BeginTable(id, columns, flags, outerSize));
    }

    /// <summary>
    ///     Begins a two-column label/value table for independent readouts. Fill it with
    ///     <see cref="DefinitionRow(string, string)" />.
    /// </summary>
    /// <param name="id">Table ID, unique within the current window.</param>
    public static TableScope BeginDefinitionTable(string id)
    {
        var table = BeginTable(id, 2, ReadoutTableFlags);
        if (table.IsVisible)
        {
            ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed);
            ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        }

        return table;
    }

    /// <summary>
    ///     Begins a two-column label/value table for a docked pane that can be narrow. The label column takes at most
    ///     45% of the width and 12 font sizes, and the value column takes the rest. Text in both columns wraps at the
    ///     cell edge, so a long label or value adds lines instead of being clipped. Fill it with
    ///     <see cref="DefinitionRow(string, string)" />.
    /// </summary>
    /// <remarks>
    ///     The widths come from the space left in the window, so do not use it in a tooltip or another window that
    ///     sizes itself to its content. <see cref="BeginDefinitionTable" /> is the one for those.
    /// </remarks>
    /// <param name="id">Table ID, unique within the current window.</param>
    public static TableScope BeginWrappedDefinitionTable(string id)
    {
        float labelWidth = Math.Min(ImGui.GetContentRegionAvail().X * 0.45f, ImGui.GetFontSize() * 12f);

        // Wrap position 0 wraps at the right edge of the current table cell.
        ImGui.PushTextWrapPos(0f);
        var table = new TableScope(ImGui.BeginTable(id, 2, ReadoutTableFlags));
        if (table.IsVisible)
        {
            ImGui.TableSetupColumn("Label", ImGuiTableColumnFlags.WidthFixed, Math.Max(labelWidth, 1f));
            ImGui.TableSetupColumn("Value", ImGuiTableColumnFlags.WidthStretch);
        }

        return table;
    }

    public static void DefinitionRow(string label, string value)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        TextDisabledUnformatted(label);
        ImGui.TableSetColumnIndex(1);
        ImGui.TextUnformatted(value);
    }

    public static void DefinitionRow(string label, string value, Vector4 valueColor)
    {
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        TextDisabledUnformatted(label);
        ImGui.TableSetColumnIndex(1);
        ImGui.PushStyleColor(ImGuiCol.Text, valueColor);
        ImGui.TextUnformatted(value);
        ImGui.PopStyleColor();
    }

    /// <summary>
    ///     Draws <paramref name="text" /> against the right edge of the current table cell, for numeric columns.
    /// </summary>
    public static void TextRightAligned(string text)
    {
        float offset = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X;
        if (offset > 0f)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);

        ImGui.TextUnformatted(text);
    }

    /// <summary>
    ///     Draws <paramref name="text" /> against the right edge of the current table cell, with the icon of a warning
    ///     or error before it. The text keeps its normal colour.
    /// </summary>
    /// <param name="text">The text to draw.</param>
    /// <param name="state">State of the value.</param>
    public static void TextRightAligned(string text, ValueState state)
    {
        if (state == ValueState.None)
        {
            TextRightAligned(text);
            return;
        }

        float width = ImGui.CalcTextSize(StateIconGlyph(state)).X + StateIconGap + ImGui.CalcTextSize(text).X;
        float offset = ImGui.GetContentRegionAvail().X - width;
        if (offset > 0f)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);

        StateIcon(state);
        ImGui.SameLine(0f, StateIconGap);
        ImGui.TextUnformatted(text);
    }

    /// <summary>
    ///     Draws the icon of a warning or error in its colour. Do not call it with <see cref="ValueState.None" />.
    /// </summary>
    /// <param name="state">State of the value.</param>
    public static void StateIcon(ValueState state)
    {
        TextColoredUnformatted(state == ValueState.Error ? ViewerTheme.Error : ViewerTheme.Caution, StateIconGlyph(state));
    }

    private static string StateIconGlyph(ValueState state)
    {
        return state == ValueState.Error ? Icons.CircleX : Icons.TriangleAlert;
    }

    /// <summary>
    ///     Draws a square colour swatch with a control outline, so dark colours stay visible against the panel face.
    /// </summary>
    /// <remarks>
    ///     The swatch is drawn rather than a <c>ColorButton</c>: it is not a control, so it takes no navigation stop.
    /// </remarks>
    public static void ColorSwatch(Vector4 color, float size)
    {
        var minimum = ImGui.GetCursorScreenPos();
        var maximum = minimum + new Vector2(size, size);
        ImGui.Dummy(new Vector2(size, size));

        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(minimum, maximum, ImGui.ColorConvertFloat4ToU32(color));
        draw.AddRect(minimum, maximum, ImGui.ColorConvertFloat4ToU32(ViewerTheme.ControlOutline));
    }

    /// <summary>
    ///     Shows the result of the last local action beside the control that caused it. Nothing is drawn for an empty
    ///     message.
    /// </summary>
    /// <remarks>
    ///     Colour is supplementary here, so the message text itself has to say whether the action failed.
    /// </remarks>
    public static void Feedback(string? message, bool isError)
    {
        if (string.IsNullOrWhiteSpace(message))
            return;

        ImGui.PushStyleColor(ImGuiCol.Text, isError ? ViewerTheme.Error : ViewerTheme.Running);
        TextWrappedUnformatted(message);
        ImGui.PopStyleColor();
    }

    /// <summary>
    ///     Draws <paramref name="message" /> and a separator at the top of a panel that shows state it cannot edit,
    ///     such as a replay inspection.
    /// </summary>
    public static void ReadOnlyNotice(string message)
    {
        TextWrappedUnformatted(message);
        ImGui.Separator();
    }

    public readonly struct WindowScope : IDisposable
    {
        internal WindowScope(bool isVisible)
        {
            IsVisible = isVisible;
        }

        public bool IsVisible { get; }

        public void Dispose()
        {
            if (IsVisible)
                ImGui.PopTextWrapPos();

            ImGui.End();
        }
    }

    /// <summary>
    ///     Ends the table if it began, then restores the wrap position pushed by <see cref="BeginTable" /> either way.
    /// </summary>
    public readonly struct TableScope : IDisposable
    {
        internal TableScope(bool isVisible)
        {
            IsVisible = isVisible;
        }

        public bool IsVisible { get; }

        public void Dispose()
        {
            if (IsVisible)
                ImGui.EndTable();

            ImGui.PopTextWrapPos();
        }
    }

    public readonly struct PopupScope : IDisposable
    {
        internal PopupScope(bool isVisible)
        {
            IsVisible = isVisible;
        }

        public bool IsVisible { get; }

        public void Dispose()
        {
            if (IsVisible)
                ImGui.EndPopup();
        }
    }
}

/// <summary>
///     State of a readout value. The value text stays in its normal colour, and a warning or error adds an icon.
/// </summary>
internal enum ValueState
{
    /// <summary>
    ///     A normal value, with no icon.
    /// </summary>
    None,

    /// <summary>
    ///     A value to check, with <see cref="Icons.TriangleAlert" /> in <see cref="ViewerTheme.Caution" />.
    /// </summary>
    Warning,

    /// <summary>
    ///     A value that is not valid, with <see cref="Icons.CircleX" /> in <see cref="ViewerTheme.Error" />.
    /// </summary>
    Error
}
