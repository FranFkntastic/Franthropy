using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Game.Chat;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;

namespace Franthropy.Dalamud.Automation.Retainers;

/// <summary>
/// Passive evidence for whole-stack entrusts of items the retainer has never held, which the
/// game sometimes ignores silently. Read-only: nothing here changes dispatch, budgets or verdicts.
/// </summary>
internal static class RetainerFirstStackDiagnostics
{
    public const string Prefix = "DepositFirstStackDiagnostic";

    private static readonly InventoryType[] RetainerPages =
    [
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    // Unnamed AgentRetainer fields, derived from disassembly of the entrust worker that the
    // retainer item command (RetainerNativeCommandCapability) calls for Entrust (1), game build
    // of 2026-11-10 (worker rva 0xCBF170). After issuing the move, the worker writes
    // agent+0x68A9 = 1, agent+0x60 = source container and agent+0x64 = source slot, but only
    // when an inner native step returned 0. It skips them otherwise. Every offset lies inside
    // the ClientStructs AgentRetainer size (0x68D0), so a read can't leave the live agent
    // allocation. The values may change meaning after a game patch.
    private const int AgentLatchFlagOffset = 0x68A9;
    private const int AgentLatchContainerOffset = 0x60;
    private const int AgentLatchSlotOffset = 0x64;

    /// <summary>Call from the Dalamud framework thread.</summary>
    public static unsafe string Latch()
    {
        try
        {
            if (Marshal.SizeOf<AgentRetainer>() <= AgentLatchFlagOffset)
                return "agentLatch=skipped(layout)";
            var module = AgentModule.Instance();
            var agent = module == null ? null : (byte*)module->GetAgentByInternalId(AgentId.Retainer);
            if (agent == null)
                return "agentLatch=unavailable";
            return $"agentLatch={agent[AgentLatchFlagOffset]}@{*(int*)(agent + AgentLatchContainerOffset)}/{*(int*)(agent + AgentLatchSlotOffset)}";
        }
        catch (Exception exception)
        {
            return $"agentLatch=error({exception.GetType().Name})";
        }
    }

    /// <summary>One compact line of retainer page and sorter state. Call from the Dalamud framework thread.</summary>
    public static unsafe string Snapshot()
    {
        var text = new StringBuilder();
        try
        {
            var manager = InventoryManager.Instance();
            var loaded = 0;
            var capacity = 0;
            var occupied = 0;
            text.Append("free=[");
            for (var page = 0; page < RetainerPages.Length; page++)
            {
                if (page > 0) text.Append(',');
                var container = manager == null ? null : manager->GetInventoryContainer(RetainerPages[page]);
                if (container == null || !container->IsLoaded)
                {
                    text.Append('?');
                    continue;
                }
                loaded++;
                var free = 0;
                for (var slot = 0; slot < container->Size; slot++)
                {
                    var item = container->GetInventorySlot(slot);
                    if (item == null || item->ItemId == 0) free++;
                }
                capacity += container->Size;
                occupied += container->Size - free;
                text.Append(free);
            }
            text.Append($"] loaded={loaded}/{RetainerPages.Length} occupied={occupied}/{capacity}; ");
            text.Append(Sorter());
            text.Append("; ").Append(Latch());
        }
        catch (Exception exception)
        {
            text.Append($" snapshotError={exception.GetType().Name}");
        }
        return text.ToString();
    }

    // Reads ClientStructs-declared fields only. The sorter is looked up in the RetainerSorter
    // std::map with a read-only tree walk instead of calling GetActiveRetainerSorter natively.
    private static unsafe string Sorter()
    {
        var retainers = RetainerManager.Instance();
        var activeRetainer = retainers == null ? 0 : retainers->LastSelectedRetainerId;
        var module = ItemOrderModule.Instance();
        if (module == null)
            return $"sorter=unavailable retainer={activeRetainer:X}";
        var prefix = $"sorterRetainer={module->ActiveRetainerId:X} activeRetainer={activeRetainer:X} sorters={module->RetainerSorter.Count}";
        if (activeRetainer == 0 || !module->RetainerSorter.TryGetValuePointer(activeRetainer, out var entry) || entry == null)
            return $"{prefix} sorter=missing";
        var sorter = entry->Value;
        if (sorter == null)
            return $"{prefix} sorter=null";
        return $"{prefix} sorter=present type={sorter->InventoryType} items={sorter->Items.LongCount} perPage={sorter->ItemsPerPage} sortFn={sorter->SortFunctionIndex} sortPct={sorter->PercentComplete}";
    }
}

/// <summary>
/// Records game log and chat messages for the lifetime of one deposit verification. A small
/// bounded buffer of truncated text. Unsubscribes on dispose.
/// </summary>
internal sealed class RetainerDepositGameMessages : IDisposable
{
    private const int Capacity = 10;
    private const int MaxTextLength = 100;
    private readonly IChatGui? chat;
    private readonly Stopwatch clock;
    private readonly object gate = new();
    private readonly List<string> entries = [];
    private int overflow;

    public RetainerDepositGameMessages(IChatGui? chat, Stopwatch clock)
    {
        this.chat = chat;
        this.clock = clock;
        if (chat is null)
            return;
        chat.LogMessage += OnLogMessage;
        chat.ChatMessage += OnChatMessage;
    }

    public string Summary()
    {
        if (chat is null)
            return "gameMessages=unavailable";
        lock (gate)
        {
            if (entries.Count == 0)
                return "gameMessages=none";
            return $"gameMessages=[{string.Join(" | ", entries)}]{(overflow > 0 ? $" +{overflow} more" : string.Empty)}";
        }
    }

    public void Dispose()
    {
        if (chat is null)
            return;
        chat.LogMessage -= OnLogMessage;
        chat.ChatMessage -= OnChatMessage;
    }

    // FormatLogMessageForDebugging is avoided: Dalamud documents side effects (sound effects).
    private void OnLogMessage(ILogMessage message)
    {
        try
        {
            var parameters = new StringBuilder();
            for (var i = 0; i < Math.Min(message.ParameterCount, 4); i++)
            {
                if (i > 0) parameters.Append(',');
                parameters.Append(message.TryGetIntParameter(i, out var value) ? value.ToString() : "s");
            }
            Add($"+{clock.ElapsedMilliseconds}ms log id={message.LogMessageId} params=[{parameters}]");
        }
        catch (Exception exception)
        {
            Add($"+{clock.ElapsedMilliseconds}ms log error={exception.GetType().Name}");
        }
    }

    private void OnChatMessage(IHandleableChatMessage message)
    {
        try
        {
            Add($"+{clock.ElapsedMilliseconds}ms chat type={message.LogKind} text=\"{Truncate(message.Message.TextValue)}\"");
        }
        catch (Exception exception)
        {
            Add($"+{clock.ElapsedMilliseconds}ms chat error={exception.GetType().Name}");
        }
    }

    private void Add(string entry)
    {
        lock (gate)
        {
            if (entries.Count < Capacity) entries.Add(entry);
            else overflow++;
        }
    }

    private static string Truncate(string text)
    {
        var flat = text.Replace('\n', ' ').Replace('\r', ' ').Replace('"', '\'');
        return flat.Length <= MaxTextLength ? flat : flat[..MaxTextLength] + "…";
    }
}
