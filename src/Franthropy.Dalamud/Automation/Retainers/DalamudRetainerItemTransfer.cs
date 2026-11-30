using System.Runtime.InteropServices;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Franthropy.Dalamud.Automation.Inventory;
using Franthropy.Dalamud.Diagnostics;

using Franthropy.Dalamud.Automation.Ui;

namespace Franthropy.Dalamud.Automation.Retainers;

/// <summary>
/// Deposits an exact ordinary player-inventory stack into the currently open retainer.
/// The caller owns retainer selection and higher-level routing policy.
/// </summary>
public sealed class DalamudRetainerItemTransfer
{
    private const string InputNumericAddon = "InputNumeric";
    private static readonly IReadOnlySet<InventoryType> PlayerItemContainers = new HashSet<InventoryType>
    {
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
    };

    private readonly ISigScanner sigScanner;
    private readonly IGameGui gameGui;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly IGameInventory? gameInventory;
    private readonly IChatGui? chatGui;
    private RetainerItemCommandDelegate? retainerItemCommand;

    public DalamudRetainerItemTransfer(
        ISigScanner sigScanner,
        IGameGui gameGui,
        IFramework framework,
        IPluginLog log,
        IGameInventory? gameInventory = null,
        IChatGui? chatGui = null)
    {
        this.sigScanner = sigScanner;
        this.gameGui = gameGui;
        this.framework = framework;
        this.log = log;
        this.gameInventory = gameInventory;
        this.chatGui = chatGui;
    }

    public async Task<RetainerDepositResult> DepositAsync(
        DalamudInventoryStack stack,
        int requestedQuantity,
        CancellationToken cancellationToken = default)
    {
        var result = await RetainerDepositVerifier.DepositAsync(
            stack, framework, gameGui, log, gameInventory,
            () => BeginDeposit(stack, requestedQuantity),
            requested => SubmitQuantity(stack.ItemId, requested) is { } submitted
                ? new RetainerDepositResult(submitted.Success, submitted.Transferred, submitted.Code, submitted.Message)
                : throw new InvalidOperationException(),
            cancellationToken,
            chatGui).ConfigureAwait(false);
        return new(result.Success, result.Transferred, result.Code, result.Message);
    }

    private unsafe RetainerDepositStart BeginDeposit(
        DalamudInventoryStack stack,
        int requestedQuantity)
    {
        try
        {
            retainerItemCommand ??= Marshal.GetDelegateForFunctionPointer<RetainerItemCommandDelegate>(
                RetainerNativeCommandCapability.Resolve(sigScanner));
        }
        catch (Exception exception)
        {
            return RetainerDepositStart.Fail(NativeCapabilityGuard.FailureCode, exception.Message);
        }

        if (!PlayerItemContainers.Contains(stack.Container) || requestedQuantity <= 0)
        {
            return RetainerDepositStart.Fail(
                "InvalidRequest",
                $"Invalid item deposit request for item {stack.ItemId}: {requestedQuantity} from {stack.Container}.");
        }

        if (DalamudRetainerInventory.CommandBlocker(gameGui, crystals: false, out var retainerAgent) is { } blocker)
            return RetainerDepositStart.Fail(blocker.Code, blocker.Message);

        var inventoryManager = InventoryManager.Instance();
        if (inventoryManager == null)
            return RetainerDepositStart.Fail("InventoryUnavailable", "Inventory manager is unavailable.");

        var playerContainer = inventoryManager->GetInventoryContainer(stack.Container);
        if (playerContainer == null || !playerContainer->IsLoaded)
            return RetainerDepositStart.Fail("PlayerInventoryUnavailable", "Player inventory is unavailable.");

        var slot = playerContainer->GetInventorySlot(stack.SlotIndex);
        var slotIsHighQuality = slot != null && slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality);
        if (slot == null ||
            slot->ItemId != stack.ItemId ||
            slot->Quantity != stack.Quantity ||
            slotIsHighQuality != stack.IsHighQuality)
        {
            return RetainerDepositStart.Fail(
                "SourceSlotChanged",
                $"Expected {stack.Quantity}x item {stack.ItemId} was not found in {stack.Container} slot {stack.SlotIndex}.");
        }

        var playerBefore = CountPlayer(stack.ItemId, stack.IsHighQuality);
        var retainerBefore = CountRetainer(stack.ItemId, stack.IsHighQuality);
        var transfer = Math.Min(requestedQuantity, stack.Quantity);

        var selection = RetainerInventoryCommandPolicy.Select(
            RetainerTransferDirection.Entrust, isCrystalContainer: false, stack.Quantity, transfer);
        // First-ever items are the ones the game sometimes ignores silently. The snapshot is
        // taken on this tick, both before and after the synchronous native call.
        var firstStack = retainerBefore == 0 ? RetainerFirstStackDiagnostics.Snapshot() : null;
        try
        {
            retainerItemCommand(
                RetainerNativeCommandCapability.Context(retainerAgent),
                (uint)stack.SlotIndex,
                stack.Container,
                0,
                selection.Command);
            if (firstStack is not null)
                firstStack = $"{firstStack}; postDispatch {RetainerFirstStackDiagnostics.Latch()}";
        }
        catch (Exception ex)
        {
            log.Error(ex, "Unable to invoke the retainer item deposit command.");
            return RetainerDepositStart.Fail(
                "DepositDispatchIndeterminate",
                $"Dispatch began; do not retry. Retainer item deposit command is unavailable. {ex.Message}");
        }

        return new(
            true,
            transfer,
            playerBefore,
            retainerBefore,
            selection.NeedsQuantityInput,
            "CommandSubmitted",
            $"Dispatched {selection.Command} for item {stack.ItemId}.")
        {
            FirstStackDiagnostic = firstStack,
        };
    }

    private unsafe RetainerDepositResult SubmitQuantity(uint itemId, int requested)
    {
        var numeric = gameGui.GetAddonByName<AtkUnitBase>(InputNumericAddon, 1);
        if (!DalamudNumericDialog.TryGetBounds(numeric, out var minimum, out var maximum))
            return new(false, 0, "QuantityInputPending", $"Numeric quantity popup did not open for item {itemId}.");

        if (maximum <= 0)
            return new(false, 0, "NoCapacity", $"Retainer reported no deposit capacity for item {itemId}.");

        var submitted = Math.Clamp(requested, Math.Max(1, minimum), maximum);
        if (DalamudNumericDialog.TrySubmit(numeric, submitted) != NumericDialogSubmission.Submitted)
            return new(false, 0, "QuantityInputPending", $"Numeric quantity popup is not ready for item {itemId}.");
        return new(true, submitted, "QuantitySubmitted", $"Submitted {submitted}x item {itemId} for deposit.");
    }

    private static int CountPlayer(uint itemId, bool isHighQuality) => PlayerItemContainers.Sum(
        type => DalamudInventoryStackScanner.CountLoadedItem(type, itemId, isHighQuality));

    private static int CountRetainer(uint itemId, bool isHighQuality) => DalamudRetainerInventory.OrdinaryItemContainers.Sum(
        type => DalamudInventoryStackScanner.CountLoadedItem(type, itemId, isHighQuality));

    // Native return type is void. Disassembly of the resolved function (game build of
    // 2026-11-10, rva 0xCB8490) shows every path jumping to one epilogue that never sets RAX.
    // For Entrust (1) it calls the entrust worker and then UIGlobals.PlaySoundEffect(10), so RAX
    // would hold only the sound helper's leftover. Capturing it would add noise, not evidence, so
    // the delegate stays void. The worker's own result is discarded natively. Its visible side
    // effect, the AgentRetainer move latch, is read by RetainerFirstStackDiagnostics.Latch.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void RetainerItemCommandDelegate(
        nint AgentRetainerItemCommandModule,
        uint Slot,
        InventoryType InventoryType,
        uint A4,
        RetainerInventoryCommand Command);
}
