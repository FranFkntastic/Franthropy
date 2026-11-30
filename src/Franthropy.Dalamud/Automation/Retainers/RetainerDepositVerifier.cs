using System.Diagnostics;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Franthropy.Dalamud.Automation.Inventory;

namespace Franthropy.Dalamud.Automation.Retainers;

internal sealed record RetainerDepositStart(bool Success, int Requested, int PlayerBefore, int RetainerBefore, bool NeedsQuantityInput, string Code, string Message)
{
    public static RetainerDepositStart Fail(string code, string message) => new(false, 0, 0, 0, false, code, message);

    /// <summary>Retainer page/sorter/agent-latch snapshot taken on the dispatch tick for first-ever items, else null.</summary>
    public string? FirstStackDiagnostic { get; init; }
}

/// <summary>One dispatch, then read-only reconciliation shared by ordinary and crystal deposits.</summary>
internal static class RetainerDepositVerifier
{
    // Allow server round trips and delayed quantity-dialog construction independently.
    private const int VerificationBudgetMs = 3_000;
    // Re-read split inventory updates before classifying any mismatch.
    private const int SettleBudgetMs = 1_000;
    // A bounded diagnostic tail detects thresholds that are too short, never resends.
    // Server latency spikes can land an exact transfer seconds after the window.
    private const int LateObservationBudgetMs = 5_000;
    // Accepted whole-stack entrusts verify in ~300-700 ms. A whole-stack entrust that has shown
    // no count change, no inventory event and no popup by this point was never accepted by the
    // game; the full window only delays the caller's untouched-slot retry.
    private const int NotAcceptedThresholdMs = 1_500;
    // Short tail for DepositNotAccepted only. It is kept rather than skipped so a dispatch that
    // lands just past the threshold reports TransferVerifiedLate (late-arrival evidence for
    // retuning the threshold) instead of an indeterminate failure. A longer wait buys nothing:
    // the command moves one whole slot, so a later landing empties the slot and the caller's
    // untouched-slot check refuses to redispatch.
    private const int NotAcceptedLateObservationBudgetMs = 500;
    private const int MinimumPollsPerPhase = 10;
    // Agent/container visibility can flicker while the dialog opens.
    private const int PreconditionLossToleranceMs = 500;
    private static readonly InventoryType[] PlayerBags = [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    internal static unsafe bool QuantityPopupVisible(IGameGui gui)
    {
        var numeric = gui.GetAddonByName<AtkUnitBase>("InputNumeric", 1);
        return numeric != null && numeric->IsVisible;
    }

    internal static unsafe bool PreconditionsAvailable(DalamudInventoryStack stack)
    {
        var manager = InventoryManager.Instance();
        var module = AgentModule.Instance();
        var agent = module == null ? null : module->GetAgentByInternalId(AgentId.Retainer);
        if (manager == null || agent == null || !agent->IsAgentActive())
            return false;
        foreach (var type in Containers(stack))
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return false;
        }
        return true;
    }

    private static IEnumerable<InventoryType> Containers(DalamudInventoryStack stack) =>
        stack.Container == InventoryType.Crystals
            ? [InventoryType.Crystals, InventoryType.RetainerCrystals]
            : PlayerBags.Concat(DalamudRetainerInventory.OrdinaryItemContainers);

    private static (int Player, int Retainer)? Observe(DalamudInventoryStack stack)
    {
        if (!PreconditionsAvailable(stack))
            return null;
        var crystals = stack.Container == InventoryType.Crystals;
        int Count(InventoryType type) => DalamudInventoryStackScanner.CountLoadedItem(type, stack.ItemId, crystals ? null : stack.IsHighQuality);
        return crystals ? (Count(InventoryType.Crystals), Count(InventoryType.RetainerCrystals))
            : (PlayerBags.Sum(Count), DalamudRetainerInventory.OrdinaryItemContainers.Sum(Count));
    }

    public static async Task<RetainerDepositResult> DepositAsync(
        DalamudInventoryStack stack, IFramework framework, IGameGui gui, IPluginLog log, IGameInventory? inventory,
        Func<RetainerDepositStart> begin, Func<int, RetainerDepositResult> submit, CancellationToken token,
        IChatGui? chat = null)
    {
        using var mutation = inventory is null ? null : new RetainerRetrievalMutationTracker(inventory, stack.ItemId, stack.IsHighQuality);
        var elapsed = Stopwatch.StartNew();
        // Owned for this verification only, including the late tail: disposed when this method returns.
        using var messages = new RetainerDepositGameMessages(chat, elapsed);
        var buffered = new List<string>();
        var pending = await framework.RunOnTick(begin, cancellationToken: token).ConfigureAwait(false);
        if (!pending.Success || pending.Requested == 0)
        {
            if (!pending.Success) log.Warning("Deposit {Code}: {Message}", pending.Code, pending.Message);
            return new(pending.Success, 0, pending.Code, pending.Message);
        }
        var expected = pending.Requested;
        var quantityExpected = pending.NeedsQuantityInput;
        var seen = false;
        var submitted = false;
        var polls = 0;
        var player = pending.PlayerBefore;
        var retainer = pending.RetainerBefore;
        var changed = false;
        long? lostSince = null;
        var available = true;
        var phase = Stopwatch.StartNew();
        var phasePolls = 0;
        var settling = false;
        string? refusal = null;
        void Trace(string message)
        {
            buffered.Add(message);
            log.Information("{DepositDiagnostic}", message);
        }
        string MovementEvidence()
        {
            var playerLoss = pending.PlayerBefore - player;
            var retainerGain = retainer - pending.RetainerBefore;
            if (playerLoss != retainerGain)
                return $"moved=unconfirmed expected={expected} playerLoss={playerLoss} retainerGain={retainerGain}";
            var wholeStack = pending.Requested < stack.Quantity && playerLoss == stack.Quantity;
            return $"moved={playerLoss} expected={expected}{(wholeStack ? " wholeStackMoved=true" : string.Empty)}";
        }
        string Evidence() => $"item={stack.ItemId} source={stack.Container}/{stack.SlotIndex} {MovementEvidence()}; budget={VerificationBudgetMs}ms settle={SettleBudgetMs}ms elapsed={elapsed.ElapsedMilliseconds}ms polls={polls}; player={pending.PlayerBefore}->{player} retainer={pending.RetainerBefore}->{retainer}; quantity expected={quantityExpected} seen={seen} submitted={submitted}; inventoryEvents={mutation?.Snapshot().ToString() ?? "unavailable"}; preconditions={available}; not retried";
        Trace($"DepositDispatch {Evidence()}");
        var firstStack = pending.FirstStackDiagnostic is not null;
        // Crystal deposits pass no chat service; keep their messages unchanged.
        string GameMessages() => chat is null ? string.Empty : $"; {messages.Summary()}";
        string FirstStackHeader(string phase) =>
            $"{RetainerFirstStackDiagnostics.Prefix} phase={phase} item={stack.ItemId} hq={stack.IsHighQuality} source={stack.Container}/{stack.SlotIndex} quantity={stack.Quantity} retainerBefore={pending.RetainerBefore} elapsed={elapsed.ElapsedMilliseconds}ms";
        if (firstStack)
            Trace($"{FirstStackHeader("dispatch")}; {pending.FirstStackDiagnostic}");
        try
        {
            while (true)
            {
                var observation = await framework.RunOnTick(() => Observe(stack), cancellationToken: token).ConfigureAwait(false);
                polls++;
                phasePolls++;
                available = observation.HasValue;
                if (observation is { } counts)
                {
                    lostSince = null;
                    if (player != counts.Player || retainer != counts.Retainer)
                    {
                        player = counts.Player;
                        retainer = counts.Retainer;
                        changed = true;
                        Trace($"DepositObservation {Evidence()}");
                    }
                    if (RetainerDepositObservation.Matches(expected, pending.PlayerBefore, player, pending.RetainerBefore, retainer))
                    {
                        if (firstStack)
                            log.Information("{DepositDiagnostic}", $"{FirstStackHeader("verified")}; {messages.Summary()}");
                        return new(true, expected, "TransferVerified", $"Deposit verified: {Evidence()}");
                    }
                }
                else
                    lostSince ??= elapsed.ElapsedMilliseconds;

                if (lostSince is { } lost && elapsed.ElapsedMilliseconds - lost >= PreconditionLossToleranceMs)
                    return await Failure("VerificationPreconditionsLost").ConfigureAwait(false);

                // Popup visibility is recorded in every phase, so a popup that first opens
                // while settling is reported as pending UI rather than as never opened.
                if (!seen && !submitted && available)
                {
                    seen = await framework.RunOnTick(() => QuantityPopupVisible(gui), cancellationToken: token).ConfigureAwait(false);
                    if (seen) Trace($"DepositQuantitySeen{(settling ? "WhileSettling" : string.Empty)} {Evidence()}");
                }

                // Submission is allowed only during the quantity phase, and at most once.
                if (quantityExpected && !settling && !submitted && available)
                {
                    var result = await framework.RunOnTick(() => submit(expected), cancellationToken: token).ConfigureAwait(false);
                    if (result.Success)
                    {
                        submitted = true;
                        expected = result.Transferred;
                        Trace($"DepositQuantitySubmitted {Evidence()}");
                        phase.Restart();
                        phasePolls = 0;
                    }
                    else if (result.Code == "NoCapacity")
                    {
                        refusal = result.Message;
                        return await Failure(changed ? "DepositDeltaMismatch" : "NoCapacity").ConfigureAwait(false);
                    }
                }

                // Never-accepted fast exit: whole-stack, popup-free item entrusts only. Quantity
                // flows, crystals, partial movement, untracked inventory events and precondition
                // loss keep the full window, settle and late tail below.
                if (!settling && !changed && available && !seen && !submitted && !quantityExpected &&
                    stack.Container != InventoryType.Crystals && pending.Requested >= stack.Quantity &&
                    elapsed.ElapsedMilliseconds >= NotAcceptedThresholdMs && phasePolls >= MinimumPollsPerPhase &&
                    mutation?.Snapshot() is { PlayerDelta: 0, RetainerDelta: 0, EventCount: 0 })
                {
                    return await Failure("DepositNotAccepted",
                        $"No count change, inventory event or quantity popup {NotAcceptedThresholdMs}ms (NotAcceptedThresholdMs) after a whole-stack entrust; the game did not accept the dispatch.").ConfigureAwait(false);
                }

                if (phase.ElapsedMilliseconds >= (settling ? SettleBudgetMs : VerificationBudgetMs) && phasePolls >= MinimumPollsPerPhase)
                {
                    if (!settling)
                    {
                        settling = true;
                        phase.Restart();
                        phasePolls = 0;
                        Trace($"DepositSettle {Evidence()}");
                    }
                    else
                    {
                        var events = mutation?.Snapshot();
                        var movement = changed || events is { } e && (e.PlayerDelta != 0 || e.RetainerDelta != 0);
                        return await Failure(!available ? "VerificationPreconditionsLost" : movement ? "DepositDeltaMismatch"
                            : quantityExpected && !seen && !submitted ? "DepositQuantityPopupNotOpened"
                            : "VerificationWindowExpired").ConfigureAwait(false);
                    }
                }
                await framework.DelayTicks(1, token).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            foreach (var entry in buffered) log.Warning("{DepositDiagnostic}", entry);
            log.Warning(exception, "Deposit interrupted after dispatch; {Evidence}", Evidence());
            throw;
        }

        async Task<RetainerDepositResult> Failure(string code, string? detail = null)
        {
            var message = detail is null ? $"{code}: {Evidence()}{GameMessages()}. {refusal}" : $"{code}: {detail} {Evidence()}{GameMessages()}. {refusal}";
            foreach (var entry in buffered) log.Warning("{DepositDiagnostic}", entry);
            log.Warning("{DepositFailure}", message);
            if (firstStack)
            {
                var snapshot = await framework.RunOnTick(RetainerFirstStackDiagnostics.Snapshot, cancellationToken: token).ConfigureAwait(false);
                log.Warning("{DepositDiagnostic}", $"{FirstStackHeader("verdict")} code={code}; {snapshot}");
            }
            // A full retainer refuses before any quantity is entered: nothing can arrive late,
            // and callers try the next retainer, so do not stall them on the late tail.
            if (code == "NoCapacity")
                return new(false, 0, code, message);
            var verdictAt = elapsed.ElapsedMilliseconds;
            var lateBudget = code == "DepositNotAccepted" ? NotAcceptedLateObservationBudgetMs : LateObservationBudgetMs;
            // This bounded tail is awaited so no unowned task outlives the operation or event subscription.
            var late = Stopwatch.StartNew();
            while (late.ElapsedMilliseconds < lateBudget)
            {
                var observation = await framework.RunOnTick(() => Observe(stack), cancellationToken: token).ConfigureAwait(false);
                if (observation is { } counts && RetainerDepositObservation.Matches(expected, pending.PlayerBefore, counts.Player, pending.RetainerBefore, counts.Retainer))
                {
                    // Exact equal-and-opposite movement after the window is a real, single
                    // transfer delayed by the server: report success, never redispatch.
                    var lateBy = elapsed.ElapsedMilliseconds - verdictAt;
                    if (chat is not null)
                        log.Warning("{DepositDiagnostic}", $"{RetainerFirstStackDiagnostics.Prefix} phase=lateTail item={stack.ItemId} code={code} outcome=TransferVerifiedLate retainerBefore={pending.RetainerBefore}; {messages.Summary()}");
                    log.Warning("DepositLateConfirmation item={Item} lateBy={Late}ms lateBudget={LateBudget}ms promoting {Code} to TransferVerifiedLate player={BeforePlayer}->{Player} retainer={BeforeRetainer}->{Retainer}",
                        stack.ItemId, lateBy, lateBudget, code, pending.PlayerBefore, counts.Player, pending.RetainerBefore, counts.Retainer);
                    return new(true, expected, "TransferVerifiedLate",
                        $"Deposited {expected}x item {stack.ItemId}; arrived {lateBy:N0} ms after the verification window closed (late budget {lateBudget:N0} ms); original classification {message}");
                }
                await framework.DelayTicks(1, token).ConfigureAwait(false);
            }
            if (chat is not null)
                log.Warning("{DepositDiagnostic}", $"{RetainerFirstStackDiagnostics.Prefix} phase=lateTail item={stack.ItemId} code={code} outcome=expired retainerBefore={pending.RetainerBefore}; {messages.Summary()}");
            log.Warning("Deposit late watch expired: item {Item} showed no exact movement within the {LateBudget} ms late budget; preserving {Code}.",
                stack.ItemId, lateBudget, code);
            return new(false, 0, code, message);
        }
    }
}
