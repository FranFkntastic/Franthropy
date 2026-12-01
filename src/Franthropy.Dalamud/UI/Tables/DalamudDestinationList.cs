using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;

namespace Franthropy.Dalamud.UI.Tables;

/// <summary>What a row under an expanded entry of a <see cref="DalamudDestinationList"/> stands for.</summary>
public enum DalamudDestinationRowKind
{
    /// <summary>A ranked destination the entry's units go to.</summary>
    Destination,

    /// <summary>The units no destination has room for.</summary>
    Unplaced,

    /// <summary>A container the units come from.</summary>
    Source,
}

/// <summary>What a column of destination rows shows.</summary>
public enum DalamudDestinationCell
{
    /// <summary>The destination's rank badge, or the source mark on a source row.</summary>
    Rank,

    /// <summary>The optional qualifier and the row's label; "Unplaced" on the unplaced row.</summary>
    Label,

    /// <summary>The row's <see cref="DalamudRoom"/>: a fill bar and "before → after".</summary>
    Room,

    /// <summary>Drawn by the column's callback; the unplaced row's units when the column carries them.</summary>
    Custom,
}

/// <summary>
/// A container's room before and after a planned change, in slots.
/// </summary>
/// <param name="Capacity">Slots the container has in all.</param>
/// <param name="Free">Free slots now; null while never observed, which draws a dash.</param>
/// <param name="Taken">Slots the plan fills.</param>
/// <param name="Freed">Slots the plan empties.</param>
/// <param name="Needs">Set when the plan wants more room here than the container has: the slots it wanted.</param>
public readonly record struct DalamudRoom(int Capacity, int? Free, int Taken = 0, int Freed = 0, int? Needs = null)
{
    /// <summary>Free slots once the plan ran; null while never observed.</summary>
    public int? After => Free is { } free ? Math.Max(0, free - Taken + Freed) : null;

    /// <summary>Whether the plan wants more room here than the container has.</summary>
    public bool Over => Needs is not null;

    /// <summary>Whether the plan changes this container's free slots.</summary>
    public bool Changes => Taken != Freed;
}

/// <summary>One row under an expanded entry: a ranked destination, the unplaced remainder or a source.</summary>
/// <param name="Kind">What the row stands for.</param>
/// <param name="Key">Stable identity within the entry (never a display index); scopes the row's ImGui IDs.</param>
/// <param name="Label">The destination or source name.</param>
/// <param name="Value">The caller's own row data, handed back to custom cells.</param>
public sealed record DalamudDestinationRow<T>(DalamudDestinationRowKind Kind, string Key, string Label, T Value)
{
    /// <summary>1-based rank of a destination; the first rank is emphasised.</summary>
    public int Rank { get; init; }

    /// <summary>A muted qualifier drawn before the label, such as an owner.</summary>
    public string? Qualifier { get; init; }

    /// <summary>The qualifier's colour; muted when null.</summary>
    public Vector4? QualifierColor { get; init; }

    /// <summary>The row's container room for a <see cref="DalamudDestinationCell.Room"/> column.</summary>
    public DalamudRoom? Room { get; init; }

    /// <summary>The destination cannot take its share: the row is tinted with the warning colour.</summary>
    public bool Exceeded { get; init; }

    /// <summary>Offered rather than chosen: the label is muted.</summary>
    public bool Muted { get; init; }

    /// <summary>The unplaced row's units.</summary>
    public int Units { get; init; }

    /// <summary>An explicit row background, such as a paused entry's.</summary>
    public Vector4? Background { get; init; }
}

/// <summary>A column of destination rows.</summary>
/// <param name="Header">Header label in a nested table; unused inline.</param>
/// <param name="Cell">What the column shows.</param>
/// <param name="Width">Fixed width in unscaled pixels; zero or less stretches (nested tables only).</param>
/// <param name="Draw">Draws a custom cell, and a built-in cell's content on rows it does not otherwise fill.</param>
public sealed record DalamudDestinationColumn<T>(
    string Header,
    DalamudDestinationCell Cell,
    float Width = 0f,
    Action<DalamudDestinationRow<T>>? Draw = null)
{
    /// <summary>The unplaced row draws its units in this column, right-aligned in the warning colour.</summary>
    public bool CarriesUnplaced { get; init; }
}

/// <summary>Layout options for destination rows drawn into the current table.</summary>
/// <param name="Indent">Where the label column's content starts, past the parent row's expander.</param>
/// <param name="QualifierWidth">Above zero, qualifiers take this fixed width so labels line up across rows; otherwise a
/// qualifier reads inline as "Qualifier · Label".</param>
public readonly record struct DalamudDestinationRowsLayout(float Indent = 0f, float QualifierWidth = 0f);

/// <summary>Colours of a <see cref="DalamudDestinationList"/>.</summary>
/// <param name="Incoming">Slots the plan fills, on the room bar.</param>
/// <param name="Warning">Exception accent, unplaced units and an over-capacity room.</param>
/// <param name="Used">Slots already used, on the room bar.</param>
/// <param name="Track">The room bar's empty track.</param>
/// <param name="FirstRank">Background of the first rank's badge.</param>
/// <param name="Rank">Background of later ranks' badges.</param>
/// <param name="RankText">Text of later ranks' badges.</param>
/// <param name="Suggest">The suggested-fix action's text and border.</param>
/// <param name="Source">The source mark.</param>
public sealed record DalamudDestinationListStyle(
    Vector4 Incoming,
    Vector4 Warning,
    Vector4 Used,
    Vector4 Track,
    Vector4 FirstRank,
    Vector4 Rank,
    Vector4 RankText,
    Vector4 Suggest,
    Vector4 Source)
{
    /// <summary>Teal incoming, amber warning, blue suggestion on neutral greys.</summary>
    public static DalamudDestinationListStyle Default { get; } = new(
        new(.35f, .77f, .78f, 1f),
        new(.88f, .64f, .24f, 1f),
        new(.23f, .25f, .28f, 1f),
        new(.11f, .13f, .15f, 1f),
        new(.18f, .36f, .47f, 1f),
        new(.15f, .16f, .19f, 1f),
        new(.56f, .70f, .85f, 1f),
        new(.29f, .62f, .85f, 1f),
        new(.35f, .77f, .78f, 1f));
}

/// <summary>
/// A compact list of entries, each expanding into the ranked destinations its units go to: one row per destination
/// with its rank and room before → after, an Unplaced row for what no destination has room for, the sources the units
/// come from, then the caller's quick-add chips and suggested fix. Entries that need the user (exceptions) sort first
/// and open on their own; the user's own expand/collapse choices are kept by stable key.
/// </summary>
/// <remarks>
/// Keep one instance per list. It owns expansion and exception tracking only; what counts as a destination, an
/// exception or a fix, and every value shown, belong to the caller. Destination rows draw either into the caller's
/// own table (<see cref="DrawRows{T}"/>, aligned to its columns) or as a nested table with its own header under the
/// entry (<see cref="DrawNested{T}"/>).
/// </remarks>
public sealed class DalamudDestinationList
{
    private readonly HashSet<string> seen = new(StringComparer.Ordinal);
    private readonly HashSet<string> exceptions = new(StringComparer.Ordinal);

    /// <param name="id">ImGui ID of the list; unique within the window.</param>
    /// <param name="style">Colours; <see cref="DalamudDestinationListStyle.Default"/> when null.</param>
    public DalamudDestinationList(string id, DalamudDestinationListStyle? style = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id;
        Style = style ?? DalamudDestinationListStyle.Default;
    }

    /// <summary>ImGui ID of the list.</summary>
    public string Id { get; }

    /// <summary>The list's colours.</summary>
    public DalamudDestinationListStyle Style { get; }

    /// <summary>Entry expansion by stable key. Changing it directly bypasses exception tracking; prefer the methods below.</summary>
    public DalamudExpandableRows Expansion { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether the entry is expanded.</summary>
    /// <param name="key">The entry's stable key.</param>
    public bool IsExpanded(string key) => Expansion.IsExpanded(key);

    /// <summary>
    /// Sets the entry's expansion as the user's own choice: it counts as having seen the entry and any exception it has
    /// now, so the entry opens on its own again only once it becomes an exception anew.
    /// </summary>
    public void SetExpanded(string key, bool expanded)
    {
        Acknowledge(key);
        Expansion.SetExpanded(key, expanded);
    }

    /// <summary>Toggles the entry as the user's own choice (see <see cref="SetExpanded"/>) and returns its new state.</summary>
    public bool Toggle(string key)
    {
        Acknowledge(key);
        return Expansion.Toggle(key);
    }

    private void Acknowledge(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        // An entry acknowledged before it was ever observed is held as a current exception until the next Observe says
        // otherwise, so it does not re-open; an observed entry keeps its observed state, so a healthy one acknowledged
        // now still opens when it later becomes an exception.
        if (seen.Add(key))
            exceptions.Add(key);
    }

    /// <summary>Expands or collapses every given entry, as an Expand all / Collapse all control does.</summary>
    public void SetAll(IEnumerable<string> keys, bool expanded)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (var key in keys)
            SetExpanded(key, expanded);
    }

    /// <summary>
    /// Records an entry's exception state. The first time an entry is seen it opens when it is an exception (an entry
    /// opened before it was first seen stays open); afterwards it opens again only when it becomes an exception, so a
    /// user who closes an exception keeps it closed while it stays one.
    /// </summary>
    public void Observe(string key, bool exception)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var first = seen.Add(key);
        var was = exceptions.Contains(key);
        if (exception)
        {
            exceptions.Add(key);
            if (first || !was)
                Expansion.SetExpanded(key, true);
        }
        else
            exceptions.Remove(key);
    }

    /// <summary>
    /// The entries with exceptions first, each group in its given order, observing each (<see cref="Observe"/>).
    /// </summary>
    public List<TEntry> Order<TEntry>(IEnumerable<TEntry> entries, Func<TEntry, string> key, Func<TEntry, bool> exception)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(exception);
        var first = new List<TEntry>();
        var rest = new List<TEntry>();
        foreach (var entry in entries)
        {
            var isException = exception(entry);
            Observe(key(entry), isException);
            (isException ? first : rest).Add(entry);
        }
        first.AddRange(rest);
        return first;
    }

    /// <summary>Forgets entries no longer in the caller's complete data set (not merely hidden by a filter).</summary>
    public void Retain(IEnumerable<string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var live = keys as IReadOnlySet<string> ?? keys.ToHashSet(StringComparer.Ordinal);
        seen.IntersectWith(live);
        exceptions.IntersectWith(live);
        Expansion.Retain(live);
    }

    /// <summary>
    /// The lead of an entry row, in its first cell: the warning accent along the row's left edge for an exception,
    /// then the expander. Returns whether the entry is expanded; draw the label after it on the same line.
    /// </summary>
    public bool DrawLead(string key, bool exception)
    {
        if (exception)
            PaintAccent();
        var was = Expansion.IsExpanded(key);
        var open = Expansion.DrawToggle(key);
        if (open != was)
            Acknowledge(key);
        return open;
    }

    /// <summary>
    /// Toggles the entry on a double-click inside its row, left of <paramref name="right"/>: anywhere not on another
    /// control, or on a control the caller allows (such as a row selection target).
    /// </summary>
    /// <param name="key">The entry.</param>
    /// <param name="rowTop">Screen Y of the row's top edge.</param>
    /// <param name="rowHeight">The row's height.</param>
    /// <param name="right">Screen X past which a double-click belongs to trailing controls.</param>
    /// <param name="onAllowedItem">True when the hovered control is one a double-click may pass through.</param>
    /// <returns>True when the entry was toggled.</returns>
    public bool ToggleOnDoubleClick(string key, float rowTop, float rowHeight, float right, bool onAllowedItem)
    {
        if (!ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left) || !ImGui.IsWindowHovered() ||
            !onAllowedItem && ImGui.IsAnyItemHovered())
            return false;
        var mouse = ImGui.GetMousePos();
        if (mouse.X >= right || mouse.Y < rowTop || mouse.Y >= rowTop + rowHeight)
            return false;
        Toggle(key);
        return true;
    }

    /// <summary>
    /// An entry row's first cell up to its label: the lead (<see cref="DrawLead"/>), then the caller's selection target
    /// drawn over the cell from its start (the expander keeps its clicks), then double-click toggling anywhere on the row
    /// left of <paramref name="right"/> (<see cref="ToggleOnDoubleClick"/>). Leaves the cursor where the label starts,
    /// frame-aligned.
    /// </summary>
    /// <param name="key">The entry's stable key.</param>
    /// <param name="exception">Whether the entry needs the user: it carries the warning accent.</param>
    /// <param name="right">Screen X past which a double-click belongs to the row's trailing controls.</param>
    /// <param name="expander">Called right after the expander, while it is the last item, with whether the entry is
    /// expanded; for tooltips and registrations.</param>
    /// <param name="target">Draws the row's selection target and returns whether a double-click may pass through it
    /// (usually: whether it is hovered).</param>
    /// <returns>Whether the entry is expanded.</returns>
    public bool DrawEntryCell(string key, bool exception, float right, Action<bool>? expander = null, Func<bool>? target = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        var cell = ImGui.GetCursorPos();
        var style = ImGui.GetStyle();
        var rowTop = ImGui.GetCursorScreenPos().Y - style.CellPadding.Y;
        var open = DrawLead(key, exception);
        var leadHovered = ImGui.IsItemHovered();
        expander?.Invoke(open);
        ImGui.SetCursorPos(cell);
        var passThrough = target?.Invoke() ?? false;
        if (!leadHovered)
            ToggleOnDoubleClick(key, rowTop, ImGui.GetFrameHeight() + (style.CellPadding.Y * 2f), right, passThrough);
        ImGui.SetCursorPos(new Vector2(cell.X + LeadWidth(), cell.Y));
        ImGui.AlignTextToFramePadding();
        return open;
    }

    /// <summary>Where an entry's label starts, past its expander; destination labels line up under it.</summary>
    public static float LeadWidth()
    {
        var style = ImGui.GetStyle();
        return ImGui.CalcTextSize(">").X + (style.FramePadding.X * 2f) + style.ItemInnerSpacing.X;
    }

    /// <summary>
    /// Draws destination rows into the current table, one table row each, the columns mapped onto consecutive table
    /// columns from <paramref name="firstColumn"/>.
    /// </summary>
    /// <param name="rows">The rows, in display order.</param>
    /// <param name="columns">What each table column shows, in order.</param>
    /// <param name="firstColumn">The table column the first of <paramref name="columns"/> draws into.</param>
    /// <param name="layout">Indent and qualifier width of the first column.</param>
    /// <param name="entryKey">
    /// The owning entry's stable key, scoping row IDs so rows whose keys are only unique within their entry do not
    /// collide across expanded entries. Omit only when the caller already pushes an entry-unique ID scope.
    /// </param>
    public void DrawRows<T>(
        IReadOnlyList<DalamudDestinationRow<T>> rows,
        IReadOnlyList<DalamudDestinationColumn<T>> columns,
        int firstColumn = 0,
        DalamudDestinationRowsLayout layout = default,
        string? entryKey = null)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);
        if (entryKey is not null)
        {
            ImGui.PushID(entryKey);
            try { DrawRows(rows, columns, firstColumn, layout); }
            finally { ImGui.PopID(); }
            return;
        }
        var sourceBand = false;
        foreach (var row in rows)
        {
            ImGui.TableNextRow();
            if (row.Background is { } background)
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(background));
            else if (row.Exceeded)
                ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, ImGui.GetColorU32(WithAlpha(Style.Warning, .08f)));
            var bandStarts = row.Kind == DalamudDestinationRowKind.Source && !sourceBand;
            sourceBand |= row.Kind == DalamudDestinationRowKind.Source;
            ImGui.PushID(row.Key);
            try
            {
                for (var index = 0; index < columns.Count; index++)
                {
                    if (!ImGui.TableSetColumnIndex(firstColumn + index))
                        continue;
                    if (bandStarts && index == 0)
                        PaintBand();
                    DrawCell(row, columns[index], index == 0 ? layout : default);
                }
            }
            finally
            {
                ImGui.PopID();
            }
        }
    }

    /// <summary>
    /// Draws destination rows as a nested table with its own header under the current table's row, then
    /// <paramref name="footer"/> (chips, a suggested fix, an add control) under it. Call only while the entry is
    /// expanded, inside the parent table; the parent should use <see cref="DalamudNestedTableFlags.Parent"/>.
    /// </summary>
    /// <param name="key">The owning entry's stable key.</param>
    /// <param name="rows">The rows, in display order; none draws only the footer.</param>
    /// <param name="columns">The nested table's columns, in order.</param>
    /// <param name="footer">Drawn under the table, at the rows' indent.</param>
    public void DrawNested<T>(
        string key,
        IReadOnlyList<DalamudDestinationRow<T>> rows,
        IReadOnlyList<DalamudDestinationColumn<T>> columns,
        Action? footer = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(columns);
        DalamudTableDetailRow.Draw($"{Id}:{key}", () =>
        {
            var indent = LeadWidth();
            ImGui.Indent(indent);
            try
            {
                if (rows.Count > 0 && ImGui.BeginTable("##destinations", columns.Count,
                        ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingFixedFit |
                        ImGuiTableFlags.NoSavedSettings,
                        new Vector2(ImGui.GetContentRegionAvail().X, 0f)))
                {
                    try
                    {
                        var scale = ImGuiHelpers.GlobalScale;
                        foreach (var column in columns)
                            ImGui.TableSetupColumn(column.Header,
                                column.Width > 0f ? ImGuiTableColumnFlags.WidthFixed : ImGuiTableColumnFlags.WidthStretch,
                                column.Width > 0f ? column.Width * scale : 1f);
                        ImGui.TableHeadersRow();
                        DrawRows(rows, columns);
                    }
                    finally
                    {
                        ImGui.EndTable();
                    }
                }
                footer?.Invoke();
            }
            finally
            {
                ImGui.Unindent(indent);
            }
        });
    }

    private void DrawCell<T>(DalamudDestinationRow<T> row, DalamudDestinationColumn<T> column, DalamudDestinationRowsLayout layout)
    {
        if (layout.Indent > 0f)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + layout.Indent);
        if (row.Kind == DalamudDestinationRowKind.Unplaced)
        {
            switch (column.Cell)
            {
                case DalamudDestinationCell.Label:
                    ImGui.AlignTextToFramePadding();
                    ImGui.TextColored(Style.Warning, row.Label);
                    break;
                case DalamudDestinationCell.Custom when column.CarriesUnplaced:
                    RightAligned(row.Units.ToString("N0"), Style.Warning);
                    break;
                default:
                    column.Draw?.Invoke(row);
                    break;
            }
            return;
        }

        switch (column.Cell)
        {
            case DalamudDestinationCell.Rank:
                if (row.Kind == DalamudDestinationRowKind.Source)
                    DrawSourceMark(Style);
                else if (row.Rank > 0)
                    DrawRank(row.Rank, Style);
                break;
            case DalamudDestinationCell.Label:
                DrawLabel(row.Qualifier, row.Label, row.Muted || row.Kind == DalamudDestinationRowKind.Source,
                    row.QualifierColor, layout.QualifierWidth);
                break;
            case DalamudDestinationCell.Room:
                if (row.Room is { } room)
                    DrawRoom(room, Style);
                else
                    column.Draw?.Invoke(row);
                break;
            default:
                column.Draw?.Invoke(row);
                break;
        }
    }

    /// <summary>The qualifier (muted unless coloured) and the label, frame-aligned.</summary>
    public static void DrawLabel(string? qualifier, string label, bool muted, Vector4? qualifierColor = null, float qualifierWidth = 0f)
    {
        ImGui.AlignTextToFramePadding();
        if (!string.IsNullOrEmpty(qualifier))
        {
            var start = ImGui.GetCursorPosX();
            var text = qualifierWidth > 0f ? qualifier : $"{qualifier} ·";
            if (qualifierColor is { } color)
                ImGui.TextColored(color, text);
            else
                ImGui.TextDisabled(text);
            if (qualifierWidth > 0f)
                ImGui.SameLine(start + qualifierWidth + (ImGui.GetStyle().ItemSpacing.X * 2f));
            else
                ImGui.SameLine(0f, ImGui.CalcTextSize(" ").X);
        }
        if (muted)
            ImGui.TextDisabled(label);
        else
            ImGui.TextUnformatted(label);
    }

    /// <summary>A rank badge: a rounded pill with the number, the first rank emphasised. Frame-aligned.</summary>
    public static void DrawRank(int rank, DalamudDestinationListStyle? style = null)
    {
        style ??= DalamudDestinationListStyle.Default;
        var text = rank.ToString("N0");
        var scale = ImGuiHelpers.GlobalScale;
        var size = ImGui.CalcTextSize(text);
        var height = MathF.Round(15f * scale);
        var width = Math.Max(height, size.X + (8f * scale));
        var origin = ImGui.GetCursorScreenPos();
        var top = origin.Y + MathF.Floor((ImGui.GetFrameHeight() - height) / 2f);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(new Vector2(origin.X, top), new Vector2(origin.X + width, top + height),
            ImGui.GetColorU32(rank == 1 ? style.FirstRank : style.Rank), height / 2f);
        draw.AddText(new Vector2(origin.X + ((width - size.X) / 2f), top + ((height - size.Y) / 2f)),
            ImGui.GetColorU32(rank == 1 ? new Vector4(1f, 1f, 1f, 1f) : style.RankText), text);
        ImGui.Dummy(new Vector2(width, ImGui.GetFrameHeight()));
    }

    /// <summary>The source mark: two opposed arrows, drawn so no icon font is needed. Frame-aligned.</summary>
    public static void DrawSourceMark(DalamudDestinationListStyle? style = null)
    {
        style ??= DalamudDestinationListStyle.Default;
        var scale = ImGuiHelpers.GlobalScale;
        var width = 13f * scale;
        var origin = ImGui.GetCursorScreenPos();
        var middle = origin.Y + (ImGui.GetFrameHeight() / 2f);
        var color = ImGui.GetColorU32(style.Source);
        var draw = ImGui.GetWindowDrawList();
        var head = 3f * scale;
        var upper = middle - (2.5f * scale);
        var lower = middle + (2.5f * scale);
        draw.AddLine(new Vector2(origin.X, upper), new Vector2(origin.X + width, upper), color, scale);
        draw.AddTriangleFilled(new Vector2(origin.X + width + scale, upper), new Vector2(origin.X + width - head, upper - head),
            new Vector2(origin.X + width - head, upper + head), color);
        draw.AddLine(new Vector2(origin.X, lower), new Vector2(origin.X + width, lower), color, scale);
        draw.AddTriangleFilled(new Vector2(origin.X - scale, lower), new Vector2(origin.X + head, lower - head),
            new Vector2(origin.X + head, lower + head), color);
        ImGui.Dummy(new Vector2(width + scale, ImGui.GetFrameHeight()));
    }

    /// <summary>Width a <see cref="DrawRoom"/> cell takes for the widest figures.</summary>
    public static float RoomWidth() =>
        (54f * ImGuiHelpers.GlobalScale) + ImGui.GetStyle().ItemSpacing.X + ImGui.CalcTextSize("000 → 000").X;

    /// <summary>
    /// A container's room: a fill bar (used, then what the plan fills), then "before → after", the before figure alone
    /// when nothing changes, or "N free · needs M" in the warning colour when the plan wants more room than there is.
    /// A dash when never observed. Frame-aligned.
    /// </summary>
    public static void DrawRoom(DalamudRoom room, DalamudDestinationListStyle? style = null)
    {
        style ??= DalamudDestinationListStyle.Default;
        ImGui.AlignTextToFramePadding();
        if (room.Free is not { } free)
        {
            ImGui.TextDisabled("—");
            return;
        }
        var scale = ImGuiHelpers.GlobalScale;
        var capacity = Math.Max(1, room.Capacity);
        var size = new Vector2(54f * scale, MathF.Round(10f * scale));
        var origin = ImGui.GetCursorScreenPos();
        var top = origin.Y + MathF.Floor((ImGui.GetFrameHeight() - size.Y) / 2f);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(new Vector2(origin.X, top), new Vector2(origin.X + size.X, top + size.Y), ImGui.GetColorU32(style.Track));
        // Over: the whole bar reads as used. Emptying: what stays used afterwards. Filling: used now, then what arrives.
        var used = room.Over ? capacity
            : room.Freed > room.Taken ? capacity - Math.Clamp(room.After ?? free, 0, capacity)
            : capacity - Math.Clamp(free, 0, capacity);
        var usedWidth = size.X * Math.Clamp(used / (float)capacity, 0f, 1f);
        draw.AddRectFilled(new Vector2(origin.X, top), new Vector2(origin.X + usedWidth, top + size.Y), ImGui.GetColorU32(style.Used));
        if (!room.Over && room.Taken > room.Freed)
        {
            var incoming = size.X * Math.Clamp((room.Taken - room.Freed) / (float)capacity, 0f, 1f);
            draw.AddRectFilled(new Vector2(origin.X + usedWidth, top),
                new Vector2(Math.Min(origin.X + size.X, origin.X + usedWidth + Math.Max(incoming, scale)), top + size.Y),
                ImGui.GetColorU32(style.Incoming));
        }
        ImGui.Dummy(new Vector2(size.X, ImGui.GetFrameHeight()));
        ImGui.SameLine();
        if (room.Over)
            ImGui.TextColored(style.Warning, $"{free:N0} free · needs {room.Needs!.Value:N0}");
        else if (!room.Changes)
            ImGui.TextDisabled(free.ToString("N0"));
        else
            ImGui.TextUnformatted($"{free:N0} → {room.After!.Value:N0}");
    }

    /// <summary>Width of a <see cref="DrawChip"/> with this name and count.</summary>
    public static float ChipWidth(string name, string count) =>
        ImGui.CalcTextSize(name).X + (count.Length == 0 ? 0f : ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(count).X) +
        (ChipPadding * 2f);

    private static float ChipPadding => 6f * ImGuiHelpers.GlobalScale;

    /// <summary>
    /// A quiet quick-add chip: a dashed outline with a muted name and a full-strength count; hovering fills it and
    /// solidifies the outline in <paramref name="hover"/>. Frame-tall so it lines up with frame-aligned text.
    /// </summary>
    /// <returns>True on the frame it is clicked. The chip is the last item, for tooltips and registrations.</returns>
    public static bool DrawChip(string id, string name, string count, Vector4? hover = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var style = ImGui.GetStyle();
        var nameSize = ImGui.CalcTextSize(name);
        var size = new Vector2(ChipWidth(name, count), ImGui.GetFrameHeight());
        var min = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var max = min + size;
        var draw = ImGui.GetWindowDrawList();
        var rounding = 2f * ImGuiHelpers.GlobalScale;
        if (hovered)
        {
            draw.AddRectFilled(min, max, ImGui.GetColorU32(ImGuiCol.FrameBgHovered), rounding);
            draw.AddRect(min, max, ImGui.GetColorU32(hover ?? DalamudDestinationListStyle.Default.Suggest), rounding);
        }
        else
            DashedRect(draw, min, max, ImGui.GetColorU32(style.Colors[(int)ImGuiCol.Border]));
        var text = new Vector2(min.X + ChipPadding, min.Y + style.FramePadding.Y);
        draw.AddText(text, ImGui.GetColorU32(hovered ? style.Colors[(int)ImGuiCol.Text] : style.Colors[(int)ImGuiCol.TextDisabled]), name);
        if (count.Length > 0)
            draw.AddText(new Vector2(text.X + nameSize.X + style.ItemInnerSpacing.X, text.Y), ImGui.GetColorU32(ImGuiCol.Text), count);
        return clicked;
    }

    /// <summary>
    /// The one suggested fix for an exception, as a labelled action in the suggestion colour. No explanatory text: the
    /// rows above carry the reason.
    /// </summary>
    /// <returns>True on the frame it is clicked. The button is the last item.</returns>
    public bool DrawSuggestedFix(string id, string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var accent = Style.Suggest;
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(accent.X * .24f, accent.Y * .24f, accent.Z * .24f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(accent.X * .36f, accent.Y * .36f, accent.Z * .36f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(accent.X * .5f, accent.Y * .5f, accent.Z * .5f, 1f));
        ImGui.PushStyleColor(ImGuiCol.Text, accent);
        ImGui.PushStyleColor(ImGuiCol.Border, new Vector4(accent.X * .6f, accent.Y * .6f, accent.Z * .6f, 1f));
        ImGui.PushStyleVar(ImGuiStyleVar.FrameBorderSize, 1f);
        try
        {
            return ImGui.Button($"{label}##{id}");
        }
        finally
        {
            ImGui.PopStyleVar();
            ImGui.PopStyleColor(5);
        }
    }

    private void PaintAccent()
    {
        var scale = ImGuiHelpers.GlobalScale;
        var cell = ImGui.GetCursorScreenPos();
        var padding = ImGui.GetStyle().CellPadding;
        var left = cell.X - padding.X;
        var top = cell.Y - padding.Y;
        ImGui.GetWindowDrawList().AddRectFilled(new Vector2(left, top),
            new Vector2(left + (2f * scale), top + ImGui.GetFrameHeight() + (padding.Y * 2f)), ImGui.GetColorU32(Style.Warning));
    }

    private static void PaintBand()
    {
        var cell = ImGui.GetCursorScreenPos();
        var padding = ImGui.GetStyle().CellPadding;
        var table = ImGui.GetContentRegionAvail().X;
        var y = cell.Y - padding.Y;
        var window = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        ImGui.GetWindowDrawList().AddLine(new Vector2(cell.X - padding.X, y), new Vector2(Math.Max(cell.X + table, window), y),
            ImGui.GetColorU32(ImGuiCol.Border));
    }

    private static void RightAligned(string text, Vector4 color)
    {
        ImGui.AlignTextToFramePadding();
        var offset = ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X;
        if (offset > 0f)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + offset);
        ImGui.TextColored(color, text);
    }

    private static void DashedRect(ImDrawListPtr draw, Vector2 min, Vector2 max, uint color)
    {
        var dash = 3f * ImGuiHelpers.GlobalScale;
        var gap = 2f * ImGuiHelpers.GlobalScale;
        void Line(Vector2 from, Vector2 to)
        {
            var length = Vector2.Distance(from, to);
            if (length <= 0f)
                return;
            var step = (to - from) / length;
            for (var at = 0f; at < length; at += dash + gap)
                draw.AddLine(from + (step * at), from + (step * Math.Min(length, at + dash)), color);
        }
        Line(min, new Vector2(max.X, min.Y));
        Line(new Vector2(max.X - 1f, min.Y), new Vector2(max.X - 1f, max.Y));
        Line(new Vector2(min.X, max.Y - 1f), new Vector2(max.X, max.Y - 1f));
        Line(min, new Vector2(min.X, max.Y));
    }

    private static Vector4 WithAlpha(Vector4 color, float alpha) => new(color.X, color.Y, color.Z, alpha);
}

/// <summary>
/// Lays chips and small controls out left to right from a start column, wrapping back to that column (not the cell's
/// edge) when the next one would not fit, so a strip stays under the rows above it.
/// </summary>
public struct DalamudChipFlow
{
    private readonly float start;
    private bool started;

    /// <param name="start">Window-relative X the strip starts at and wraps back to.</param>
    public DalamudChipFlow(float start)
    {
        this.start = start;
        started = false;
    }

    /// <summary>Call before each item with its width.</summary>
    public void Next(float width)
    {
        if (!started)
        {
            started = true;
            ImGui.SetCursorPosX(start);
            return;
        }
        ImGui.SameLine();
        if (ImGui.GetContentRegionAvail().X < width)
        {
            ImGui.NewLine();
            ImGui.SetCursorPosX(start);
        }
    }
}
