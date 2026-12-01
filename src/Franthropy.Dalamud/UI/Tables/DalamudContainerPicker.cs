using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Franthropy.Dalamud.UI.Layout;
using Franthropy.Dalamud.UI.Windows;

namespace Franthropy.Dalamud.UI.Tables;

/// <summary>One kind of item a container holds, as the picker's contents pane lists it.</summary>
/// <param name="Name">The item's name.</param>
/// <param name="Quantity">Units of it in the container.</param>
public readonly record struct DalamudContainerContent(string Name, long Quantity);

/// <summary>A container a <see cref="DalamudContainerPicker"/> offers.</summary>
/// <param name="Key">Stable identity within its group (never a display index); scopes the row's ImGui ID.</param>
/// <param name="Label">The container's name.</param>
/// <param name="Value">The caller's own data, handed back when the container is picked.</param>
public sealed record DalamudContainerChoice<T>(string Key, string Label, T Value)
{
    /// <summary>Slots the container has in all; zero for a choice without slots, which reads as never observed.</summary>
    public int Capacity { get; init; }

    /// <summary>Free slots now; null while never observed, which draws a dash.</summary>
    public int? Free { get; init; }

    /// <summary>Units of the item being placed that the container already holds; null when unknown.</summary>
    public int? Has { get; init; }

    /// <summary>Everything the container holds, most first; empty when it holds nothing or was never observed.</summary>
    public IReadOnlyList<DalamudContainerContent> Contents { get; init; } = [];

    /// <summary>Slots in use; null while never observed or without slots.</summary>
    public int? Stacks => Free is { } free && Capacity > 0 ? Math.Max(0, Capacity - free) : null;
}

/// <summary>Containers that belong together, such as one owner's, under one entry of the picker's selector.</summary>
/// <param name="Key">Stable identity of the group.</param>
/// <param name="Label">The group's name in the selector.</param>
/// <param name="Containers">The group's containers in display order; a group without any is not offered.</param>
public sealed record DalamudContainerGroup<T>(string Key, string Label, IReadOnlyList<DalamudContainerChoice<T>> Containers);

/// <summary>
/// Called right after each picker control is drawn, while it is the last item, so the caller can register it with an
/// automation surface (an agent bridge) under its own IDs and wording. Each receives the action the control performs,
/// so whatever a user can press an automation can press too.
/// </summary>
public sealed record DalamudContainerPickerControls<T>
{
    /// <summary>
    /// A group in the selector: the group, whether it is the shown one, and the action that shows it. While the selector
    /// is closed it is called for every group with the selector itself as the last item. Not called when there is only
    /// one group, which draws no selector.
    /// </summary>
    public Action<DalamudContainerGroup<T>, bool, Action>? Group { get; init; }

    /// <summary>A container row: the container, whether it is highlighted, and the action that highlights it.</summary>
    public Action<DalamudContainerChoice<T>, bool, Action>? Container { get; init; }

    /// <summary>The add button: the highlighted container and the action that picks it and closes the picker.</summary>
    public Action<DalamudContainerChoice<T>, Action>? Add { get; init; }
}

/// <summary>
/// A popup that picks one container: a selector of groups (shown only when there are several), the shown group's
/// containers with their free slots and, optionally, how many units of the item each already has, beside everything
/// the highlighted container holds and the add button. Clicking a container highlights it, double-clicking or the add
/// button picks it. The popup closes once a container is picked or when nothing is left to pick.
/// </summary>
/// <remarks>
/// Keep one instance per surface; it owns the popup's open, group and highlight state. Open it with
/// <see cref="DrawChip"/>, <see cref="DrawCombo"/> or <see cref="Open"/>, and call <see cref="Draw{T}"/> every frame in
/// the same ID scope. What the containers are, which ones are offered and what picking one does belong to the caller.
/// </remarks>
public sealed class DalamudContainerPicker
{
    private const float ListWidth = 330f;
    private const float ContentsWidth = 250f;
    private const float Height = 260f;

    private string? groupKey;
    private string? containerKey;
    private Vector2? anchor;
    private bool closeRequested;

    /// <param name="id">ImGui ID of the popup; unique within the ID scope it is drawn in.</param>
    /// <param name="freeSlots">Colours and thresholds of the free-slot bars; <see cref="DalamudFreeSlotsStyle.Default"/> when null.</param>
    public DalamudContainerPicker(string id, DalamudFreeSlotsStyle? freeSlots = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id;
        FreeSlots = freeSlots ?? DalamudFreeSlotsStyle.Default;
    }

    /// <summary>ImGui ID of the popup.</summary>
    public string Id { get; }

    /// <summary>Colours and thresholds of the free-slot bars.</summary>
    public DalamudFreeSlotsStyle FreeSlots { get; }

    /// <summary>
    /// Opens the picker on the given group and container (the first group and its first container when null or no
    /// longer offered). Call while drawing, in the ID scope <see cref="Draw{T}"/> runs in; an automation request made
    /// outside the frame should be kept and passed on here on the next draw.
    /// </summary>
    /// <param name="group">Key of the group to show first.</param>
    /// <param name="container">Key of the container to highlight first; without a group, the group offering it is shown.</param>
    /// <param name="at">Screen position of the popup's top-left corner; the mouse position when null.</param>
    public void Open(string? group = null, string? container = null, Vector2? at = null)
    {
        groupKey = group;
        containerKey = container;
        anchor = at;
        closeRequested = false;
        ImGui.OpenPopup(Id);
    }

    /// <summary>Closes the picker on its next draw; safe to call from outside the frame.</summary>
    public void Close() => closeRequested = true;

    /// <summary>A quiet chip that opens the picker under itself (see <see cref="DalamudDestinationList.DrawChip"/>).</summary>
    /// <param name="label">The chip's text, such as "+ Other container…".</param>
    /// <param name="hover">The chip's outline while hovered.</param>
    /// <returns>True on the frame it is clicked. The chip is the last item, for tooltips and registrations.</returns>
    public bool DrawChip(string label, Vector4? hover = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        var clicked = DalamudDestinationList.DrawChip($"##{Id}.chip", label, string.Empty, hover);
        if (clicked)
            Open(at: new Vector2(ImGui.GetItemRectMin().X, ImGui.GetItemRectMax().Y));
        return clicked;
    }

    /// <summary>
    /// A frame that reads like a combo box showing <paramref name="preview"/> (the current pick, or a prompt), opening
    /// the picker under itself on the current pick.
    /// </summary>
    /// <param name="preview">The current pick's name, or a prompt such as "Container…".</param>
    /// <param name="width">Width in screen pixels.</param>
    /// <param name="group">Key of the current pick's group, shown first.</param>
    /// <param name="container">Key of the current pick, highlighted first.</param>
    /// <returns>True on the frame it is clicked. The frame is the last item, for tooltips and registrations.</returns>
    public bool DrawCombo(string preview, float width, string? group = null, string? container = null)
    {
        ArgumentNullException.ThrowIfNull(preview);
        var style = ImGui.GetStyle();
        var height = ImGui.GetFrameHeight();
        var size = new Vector2(Math.Max(width, height * 2f), height);
        var min = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton($"##{Id}.combo", size);
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var max = min + size;
        var draw = ImGui.GetWindowDrawList();
        var arrowLeft = max.X - height;
        draw.AddRectFilled(min, new Vector2(arrowLeft, max.Y),
            ImGui.GetColorU32(held ? ImGuiCol.FrameBgActive : hovered ? ImGuiCol.FrameBgHovered : ImGuiCol.FrameBg),
            style.FrameRounding, ImDrawFlags.RoundCornersLeft);
        draw.AddRectFilled(new Vector2(arrowLeft, min.Y), max,
            ImGui.GetColorU32(held ? ImGuiCol.ButtonActive : hovered ? ImGuiCol.ButtonHovered : ImGuiCol.Button),
            style.FrameRounding, ImDrawFlags.RoundCornersRight);
        var center = new Vector2(arrowLeft + (height / 2f), min.Y + (height / 2f));
        var half = height * .2f;
        draw.AddTriangleFilled(new Vector2(center.X - half, center.Y - (half * .5f)), new Vector2(center.X + half, center.Y - (half * .5f)),
            new Vector2(center.X, center.Y + (half * .6f)), ImGui.GetColorU32(ImGuiCol.Text));
        var room = arrowLeft - min.X - (style.FramePadding.X * 2f);
        var shown = DalamudUiLayout.ElideText(preview, Math.Max(0f, room));
        draw.AddText(new Vector2(min.X + style.FramePadding.X, min.Y + style.FramePadding.Y), ImGui.GetColorU32(ImGuiCol.Text), shown);
        if (hovered && shown.Length < preview.Length)
            ImGui.SetTooltip(preview);
        if (clicked)
            Open(group, container, new Vector2(min.X, max.Y));
        return clicked;
    }

    /// <summary>Draws the picker while it is open. Call every frame, in the ID scope it is opened in.</summary>
    /// <param name="groups">The groups on offer; called only while the picker is open.</param>
    /// <param name="add">Picks a container; the picker closes after it.</param>
    /// <param name="addLabel">The add button's label, such as "Add" or "Choose".</param>
    /// <param name="showHas">Adds a Has column of each container's <see cref="DalamudContainerChoice{T}.Has"/>.</param>
    /// <param name="controls">Registration hooks for each control, such as for an agent bridge.</param>
    /// <returns>True while the picker is open.</returns>
    public bool Draw<T>(
        Func<IReadOnlyList<DalamudContainerGroup<T>>> groups,
        Action<DalamudContainerChoice<T>> add,
        string addLabel = "Add",
        bool showHas = false,
        DalamudContainerPickerControls<T>? controls = null)
    {
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(add);
        ArgumentException.ThrowIfNullOrWhiteSpace(addLabel);
        if (anchor is not null && !ImGui.IsPopupOpen(Id))
            anchor = null;
        if (anchor is { } position)
            ImGui.SetNextWindowPos(position, ImGuiCond.Appearing);
        if (!DalamudOwnedPopup.BeginOpaquePopup(Id))
            return false;
        try
        {
            var offered = groups().Where(group => group.Containers.Count > 0).ToArray();
            if (closeRequested || offered.Length == 0)
            {
                closeRequested = false;
                ImGui.CloseCurrentPopup();
                return false;
            }
            var current = offered.FirstOrDefault(group => group.Key == groupKey);
            if (current is null)
            {
                // Opened on a container without its group (or its group is gone): show the group that offers it.
                current = containerKey is null
                    ? null
                    : offered.FirstOrDefault(group => group.Containers.Any(container => container.Key == containerKey));
                if (current is null)
                {
                    current = offered[0];
                    containerKey = null;
                }
                groupKey = current.Key;
            }
            var highlighted = current.Containers.FirstOrDefault(container => container.Key == containerKey) ?? current.Containers[0];

            // An automation may highlight and add before the next frame redraws: add what is highlighted when it runs.
            DalamudContainerChoice<T> Live() =>
                offered.FirstOrDefault(group => group.Key == groupKey)?.Containers.FirstOrDefault(container => container.Key == containerKey)
                ?? highlighted;

            void Pick(DalamudContainerChoice<T> container)
            {
                add(container);
                closeRequested = true;
            }

            var scale = ImGuiHelpers.GlobalScale;
            var height = Height * scale;
            if (ImGui.BeginChild("##containers", new Vector2(ListWidth * scale, height)))
            {
                if (offered.Length > 1)
                    DrawSelector(offered, current, controls);
                DrawContainers(current, highlighted, showHas, controls, Pick);
            }
            ImGui.EndChild();
            ImGui.SameLine();
            if (ImGui.BeginChild("##contents", new Vector2(ContentsWidth * scale, height)))
                DrawContents(highlighted, addLabel, controls, Pick, Live);
            ImGui.EndChild();
            return true;
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawSelector<T>(
        IReadOnlyList<DalamudContainerGroup<T>> offered,
        DalamudContainerGroup<T> current,
        DalamudContainerPickerControls<T>? controls)
    {
        void Show(DalamudContainerGroup<T> group)
        {
            groupKey = group.Key;
            containerKey = null;
        }

        ImGui.SetNextItemWidth(-1);
        ImGui.SetNextWindowBgAlpha(1f);
        if (ImGui.BeginCombo("##group", current.Label))
        {
            foreach (var group in offered)
            {
                var shown = ReferenceEquals(group, current);
                if (ImGui.Selectable($"{group.Label}##group:{group.Key}", shown))
                    Show(group);
                controls?.Group?.Invoke(group, shown, () => Show(group));
            }
            ImGui.EndCombo();
        }
        else if (controls?.Group is { } register)
        {
            // A closed selector still offers its groups to automation, on the selector's own row.
            foreach (var group in offered)
                register(group, ReferenceEquals(group, current), () => Show(group));
        }
    }

    private void DrawContainers<T>(
        DalamudContainerGroup<T> current,
        DalamudContainerChoice<T> highlighted,
        bool showHas,
        DalamudContainerPickerControls<T>? controls,
        Action<DalamudContainerChoice<T>> pick)
    {
        if (!ImGui.BeginTable("##container-table", showHas ? 3 : 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.ScrollY))
            return;
        try
        {
            var scale = ImGuiHelpers.GlobalScale;
            ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Free slots", ImGuiTableColumnFlags.WidthFixed,
                Math.Max(DalamudFreeSlots.Width(), ImGui.CalcTextSize("Free slots").X));
            if (showHas)
                ImGui.TableSetupColumn("Has", ImGuiTableColumnFlags.WidthFixed, 64f * scale);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (var container in current.Containers)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                var isHighlighted = ReferenceEquals(container, highlighted);
                var choice = container;
                void Highlight() => containerKey = choice.Key;
                if (ImGui.Selectable($"{container.Label}##container:{container.Key}", isHighlighted,
                        ImGuiSelectableFlags.SpanAllColumns | ImGuiSelectableFlags.AllowDoubleClick | ImGuiSelectableFlags.DontClosePopups))
                {
                    Highlight();
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left))
                        pick(container);
                }
                controls?.Container?.Invoke(container, isHighlighted, Highlight);
                ImGui.TableNextColumn();
                DalamudFreeSlots.Draw(container.Capacity, container.Capacity > 0 ? container.Free : null, style: FreeSlots);
                if (showHas)
                {
                    ImGui.TableNextColumn();
                    var dim = ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled];
                    if (container.Has is > 0 and var has)
                        DalamudUiLayout.DrawRightAligned(has.ToString("N0"));
                    else
                        DalamudUiLayout.DrawRightAligned(container.Has is null ? "—" : "0", dim);
                }
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private static void DrawContents<T>(
        DalamudContainerChoice<T> highlighted,
        string addLabel,
        DalamudContainerPickerControls<T>? controls,
        Action<DalamudContainerChoice<T>> pick,
        Func<DalamudContainerChoice<T>> live)
    {
        var title = highlighted.Stacks is { } stacks
            ? $"{highlighted.Label} · {stacks:N0} stack{(stacks == 1 ? string.Empty : "s")}"
            : highlighted.Label;
        var button = DalamudUiLayout.ButtonWidth(addLabel);
        ImGui.AlignTextToFramePadding();
        var shown = DalamudUiLayout.ElideText(title, Math.Max(0f, ImGui.GetContentRegionAvail().X - button - ImGui.GetStyle().ItemSpacing.X));
        ImGui.TextUnformatted(shown);
        if (shown.Length < title.Length && ImGui.IsItemHovered())
            ImGui.SetTooltip(title);
        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), ImGui.GetContentRegionMax().X - button));
        if (ImGui.Button($"{addLabel}##add"))
            pick(highlighted);
        controls?.Add?.Invoke(highlighted, () => pick(live()));
        ImGui.Separator();
        if (!ImGui.BeginTable("##content-table", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY))
            return;
        try
        {
            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Quantity", ImGuiTableColumnFlags.WidthFixed, 64f * ImGuiHelpers.GlobalScale);
            foreach (var (name, quantity) in highlighted.Contents)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(name);
                ImGui.TableNextColumn();
                DalamudUiLayout.DrawRightAligned(quantity.ToString("N0"));
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }
}
