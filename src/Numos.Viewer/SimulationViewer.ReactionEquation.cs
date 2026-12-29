using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Numos.Viewer.Ui;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    private bool DrawReactionEquation(ReactionDefinition reaction, string? rowTitle = null)
    {
        float width = Math.Max(1f, ImGui.GetContentRegionAvail().X);
        float font = ImGui.GetFontSize();
        bool stacked = width < 18f * font;
        float gap = (stacked ? 1.5f : 3f) * font;
        float column = stacked ? width : (width - gap) * 0.5f;
        var start = ImGui.GetCursorScreenPos();
        float inputs = ReactionSideHeight(reaction.Inputs, column);
        float outputs = ReactionSideHeight(reaction.Outputs, column);
        float height = stacked ? inputs + gap + outputs : Math.Max(inputs, outputs);
        bool clicked = false;
        if (rowTitle != null)
        {
            var size = new Vector2(width, height + ImGui.GetTextLineHeightWithSpacing());
            clicked = ImGui.Selectable("##select", false, ImGuiSelectableFlags.None, size);
            ImGui.SetCursorScreenPos(start);
            ImGui.TextUnformatted(ImGuiExtensions.Ellipsize(rowTitle, width));
            start = ImGui.GetCursorScreenPos();
        }

        var inputOffset = stacked ? Vector2.Zero : new Vector2(0f, (height - inputs) / 2f);
        var outputOffset = stacked ? new Vector2(0f, inputs + gap) : new Vector2(column + gap, (height - outputs) / 2f);
        DrawReactionSide(reaction.Inputs, start + inputOffset, column);
        DrawReactionSide(reaction.Outputs, start + outputOffset, column);

        var draw = ImGui.GetWindowDrawList();
        var center = start + new Vector2(width * 0.5f, stacked ? inputs + gap * 0.5f : height * 0.5f);
        var direction = stacked ? Vector2.UnitY : Vector2.UnitX;
        var normal = stacked ? Vector2.UnitX : Vector2.UnitY;
        var tip = center + direction * (gap * 0.35f);
        float head = font * 0.45f;
        uint grey = ImGui.GetColorU32(ViewerTheme.SecondaryText);
        draw.AddLine(center - direction * (gap * 0.35f), tip - direction * (head * 0.75f), grey, font * 0.18f);
        var headBase = tip - direction * head;
        draw.AddTriangleFilled(tip, headBase + normal * (head * 0.8f), headBase - normal * (head * 0.8f), grey);

        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(width, height));
        return clicked;
    }

    private string ReactionTerm(ReactionGasAmount amount)
    {
        string name = (uint)amount.GasId < (uint)Gases.Count ? Gases[amount.GasId].Name : FormatGas(amount.GasId);
        return amount.Value == 1f ? name : amount.Value.ToString("G", CultureInfo.InvariantCulture) + " " + name;
    }

    private float ReactionSideHeight(IReadOnlyList<ReactionGasAmount> amounts, float width)
    {
        float height = 0;
        for (int i = 0; i < Math.Max(1, amounts.Count); i++)
        {
            string term = amounts.Count == 0 ? Locale.GetString("none") : ReactionTerm(amounts[i]);
            height += ReactionTermHeight(term, width);
            if (i > 0)
                height += ImGui.GetStyle().ItemInnerSpacing.Y;
        }

        return height;
    }

    private static float ReactionTermHeight(string term, float width) =>
        ImGui.CalcTextSize(term, false, Math.Max(1f, width - 12f)).Y + 2 * ImGui.GetStyle().FramePadding.Y;

    private void DrawReactionSide(IReadOnlyList<ReactionGasAmount> amounts, Vector2 pos, float width)
    {
        var draw = ImGui.GetWindowDrawList();
        for (int i = 0; i < Math.Max(1, amounts.Count); i++)
        {
            string term = amounts.Count == 0 ? Locale.GetString("none") : ReactionTerm(amounts[i]);
            float height = ReactionTermHeight(term, width);
            var color = amounts.Count == 0 ? ViewerTheme.SecondaryText : GetGasColor(amounts[i].GasId);
            var surface = Vector4.Lerp(ViewerTheme.RecessedSurface, color, 0.13f);
            draw.AddRectFilled(pos, pos + new Vector2(width, height), ImGui.GetColorU32(surface));
            draw.AddRectFilled(pos, pos + new Vector2(3f, height), ImGui.GetColorU32(color));
            ImGui.SetCursorScreenPos(pos + new Vector2(8f, ImGui.GetStyle().FramePadding.Y));
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + Math.Max(1f, width - 12f));
            ImGui.TextUnformatted(term);
            ImGui.PopTextWrapPos();
            pos.Y += height + ImGui.GetStyle().ItemInnerSpacing.Y;
        }
    }
}
