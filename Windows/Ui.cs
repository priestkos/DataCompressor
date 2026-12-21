using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using KosLib;

namespace DataCompressor.Windows;

/// <summary>Widths for the family look, measured the way the widgets draw themselves, so rows fit without guessing.</summary>
internal static class Ui
{
    /// <summary>A combo exactly as wide as its widest option plus its frame padding and arrow button. A fixed width:
    /// a combo sized from its column (or the window) while the column is sized from the combo creeps frame by frame.</summary>
    public static float ComboWidth(IEnumerable<string> options)
    {
        var widest = 0f;
        foreach (var o in options)
            widest = MathF.Max(widest, ImGui.CalcTextSize(o).X);
        return MathF.Ceiling(widest + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight());
    }

    /// <summary>The width <see cref="MaterialKos.Button"/> takes (KosLib: 0.6 x frame height each side, icon + 0.25 x
    /// frame height gap).</summary>
    public static float ButtonWidth(string label, FontAwesomeIcon icon = FontAwesomeIcon.None)
    {
        var h = ImGui.GetFrameHeight();
        var text = ImGui.CalcTextSize(label.Split("##")[0]).X;
        var lead = 0f;
        if (icon != FontAwesomeIcon.None)
        {
            using (ImRaii.PushFont(UiBuilder.IconFont))
                lead = ImGui.CalcTextSize(icon.ToIconString()).X;
            lead += MathF.Round(h * 0.25f);
        }

        return lead + text + 2 * MathF.Round(h * 0.6f);
    }

    /// <summary>SameLine when an item <paramref name="width"/> wide still fits on the current row; otherwise the next
    /// item starts a new row (so a button chain wraps instead of clipping in a narrow window).</summary>
    public static void SameLineIfFits(float width)
    {
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < width)
            ImGui.NewLine(); // undoes the SameLine
    }
}
