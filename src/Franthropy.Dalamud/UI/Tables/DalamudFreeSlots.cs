using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace Franthropy.Dalamud.UI.Tables;

/// <summary>Colours and thresholds of <see cref="DalamudFreeSlots"/>.</summary>
/// <param name="Plenty">Bar colour while the container has room.</param>
/// <param name="Tight">Bar and text colour under <paramref name="TightBelow"/> free slots.</param>
/// <param name="Low">Bar and text colour under <paramref name="LowBelow"/> free slots.</param>
/// <param name="FullChip">Background behind the text of a full container.</param>
/// <param name="TightBelow">Under this many free slots a container reads as filling up.</param>
/// <param name="LowBelow">Under this many free slots a container reads as nearly full.</param>
public sealed record DalamudFreeSlotsStyle(
    Vector4 Plenty,
    Vector4 Tight,
    Vector4 Low,
    Vector4 FullChip,
    int TightBelow = 75,
    int LowBelow = 20)
{
    /// <summary>Green with room, amber filling up, red nearly full.</summary>
    public static DalamudFreeSlotsStyle Default { get; } = new(
        new(.45f, .78f, .58f, 1f),
        new(1f, .7f, .3f, 1f),
        new(1f, .45f, .4f, 1f),
        new(.16f, .03f, .03f, 1f));

    /// <summary>The colour for <paramref name="free"/> slots: low, tight or plenty.</summary>
    /// <param name="free">Free slots.</param>
    public Vector4 Color(int free) => free < LowBelow ? Low : free < TightBelow ? Tight : Plenty;
}

/// <summary>
/// A container's free space at a glance: a small fill bar of the used share, then "N free"; a dash while the container
/// was never observed. The bar and the text turn amber when the container fills up and red when it is nearly full, so
/// the figure, not the colour alone, carries the state.
/// </summary>
public static class DalamudFreeSlots
{
    /// <summary>The figure as written: "N free".</summary>
    /// <param name="free">Free slots.</param>
    public static string Text(int free) => $"{free:N0} free";

    /// <summary>Width a <see cref="Draw"/> with text takes for the widest figures.</summary>
    public static float Width() =>
        BarSize().X + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize(Text(999)).X;

    /// <summary>Draws the bar and, unless <paramref name="withText"/> is false, the figure on one text line.</summary>
    /// <param name="capacity">Slots the container has in all; zero or less reads as full.</param>
    /// <param name="free">Free slots; null while never observed, which draws a dash.</param>
    /// <param name="withText">Draws "N free" after the bar.</param>
    /// <param name="style">Colours and thresholds; <see cref="DalamudFreeSlotsStyle.Default"/> when null.</param>
    public static void Draw(int capacity, int? free, bool withText = true, DalamudFreeSlotsStyle? style = null)
    {
        style ??= DalamudFreeSlotsStyle.Default;
        if (free is not { } left)
        {
            ImGui.TextDisabled("—");
            return;
        }
        var size = BarSize();
        var line = ImGui.GetTextLineHeight();
        var origin = ImGui.GetCursorScreenPos();
        PaintBar(new Vector2(origin.X, origin.Y + ((line - size.Y) / 2f)), size, capacity, left, style);
        ImGui.Dummy(new Vector2(size.X, line));
        if (!withText)
            return;
        ImGui.SameLine();
        PaintText(ImGui.GetCursorScreenPos(), left, style: style);
        ImGui.Dummy(ImGui.CalcTextSize(Text(left)));
    }

    /// <summary>Paints the bar at <paramref name="min"/> without taking layout space: the used share filled.</summary>
    /// <param name="min">Screen position of the bar's top-left corner.</param>
    /// <param name="size">The bar's size in screen pixels.</param>
    /// <param name="capacity">Slots the container has in all; zero or less reads as full.</param>
    /// <param name="free">Free slots.</param>
    /// <param name="style">Colours and thresholds; <see cref="DalamudFreeSlotsStyle.Default"/> when null.</param>
    public static void PaintBar(Vector2 min, Vector2 size, int capacity, int free, DalamudFreeSlotsStyle? style = null)
    {
        style ??= DalamudFreeSlotsStyle.Default;
        var used = capacity <= 0 ? 1f : Math.Clamp((capacity - free) / (float)capacity, 0f, 1f);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(min, min + size, ImGui.GetColorU32(ImGuiCol.FrameBg));
        draw.AddRectFilled(min, new Vector2(min.X + (size.X * used), min.Y + size.Y), ImGui.GetColorU32(style.Color(free)));
    }

    /// <summary>
    /// Paints "N free" with its top-left at <paramref name="min"/> without taking layout space: amber when filling up,
    /// red when nearly full, red on a dark chip when full, else <paramref name="plenty"/>.
    /// </summary>
    /// <param name="min">Screen position of the text's top-left corner.</param>
    /// <param name="free">Free slots.</param>
    /// <param name="plenty">Text colour while the container has room; the style's text colour when null.</param>
    /// <param name="style">Colours and thresholds; <see cref="DalamudFreeSlotsStyle.Default"/> when null.</param>
    public static void PaintText(Vector2 min, int free, Vector4? plenty = null, DalamudFreeSlotsStyle? style = null)
    {
        style ??= DalamudFreeSlotsStyle.Default;
        var text = Text(free);
        var draw = ImGui.GetWindowDrawList();
        if (free <= 0)
        {
            var pad = new Vector2(3f, 0f) * ImGuiHelpers.GlobalScale;
            draw.AddRectFilled(min - pad, min + ImGui.CalcTextSize(text) + pad, ImGui.GetColorU32(style.FullChip),
                2f * ImGuiHelpers.GlobalScale);
        }
        var color = free < style.TightBelow ? style.Color(free) : plenty ?? ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
        draw.AddText(min, ImGui.GetColorU32(color), text);
    }

    private static Vector2 BarSize() => new Vector2(40f, 6f) * ImGuiHelpers.GlobalScale;
}
