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
        float gap = Math.Min(width * 0.2f, 3f * font);
        float column = (width - gap) * 0.5f;
        var start = ImGui.GetCursorScreenPos();
        float inputs = ReactionSideHeight(reaction.Inputs, column);
        float outputs = ReactionSideHeight(reaction.Outputs, column);
        float height = Math.Max(inputs, outputs);
        bool clicked = false;
        if (rowTitle != null)
        {
            var size = new Vector2(width, height + ImGui.GetTextLineHeightWithSpacing());
            clicked = ImGui.Selectable("##select", false, ImGuiSelectableFlags.None, size);
            ImGui.SetCursorScreenPos(start);
            ImGui.TextUnformatted(rowTitle);
            start = ImGui.GetCursorScreenPos();
        }

        DrawReactionSide(reaction.Inputs, start + new Vector2(0, (height - inputs) / 2), column);
        DrawReactionSide(reaction.Outputs, start + new Vector2(column + gap, (height - outputs) / 2), column);

        var draw = ImGui.GetWindowDrawList();
        var center = start + new Vector2(width, height) * 0.5f;
        var tip = center + new Vector2(gap * 0.35f, 0);
        float head = Math.Min(font * 0.55f, gap * 0.3f);
        uint grey = ImGui.GetColorU32(ViewerTheme.SecondaryText);
        draw.AddLine(center - new Vector2(gap * 0.35f, 0), tip - new Vector2(head * 0.75f, 0), grey, font * 0.18f);
        draw.AddTriangleFilled(tip, tip - new Vector2(head, head * 0.8f), tip - new Vector2(head, -head * 0.8f), grey);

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
