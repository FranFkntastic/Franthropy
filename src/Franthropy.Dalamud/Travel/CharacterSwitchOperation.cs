using Franthropy.Dalamud.Automation;

namespace Franthropy.Dalamud.Travel;

/// <summary>Framework-thread operation. Resume a journaled attempt in observation-only mode.</summary>
/// <remarks>
/// With a distinct <see cref="LifestreamLoginRequest.DestinationWorld"/>, the switch asks Lifestream to travel there
/// before logging in and succeeds with <c>IdentityObserved</c> once the exact character is seen on that world. The
/// exact character seen on any other world succeeds with <see cref="IdentityObservedOffDestinationCode"/>: the caller
/// still owes a world visit, which must wait for Lifestream to be idle (Lifestream may itself still be correcting the
/// world after a data-center arrival). Requests without a destination behave exactly as before.
/// </remarks>
public sealed class CharacterSwitchOperation
{
    /// <summary>Success code when the exact character logged in, but not on the requested destination world.</summary>
    public const string IdentityObservedOffDestinationCode = "IdentityObservedOffDestination";

    private readonly Func<LifestreamLoginRequest, LifestreamLoginSubmissionResult> dispatch;
    private readonly LifestreamLoginRequest target;
    private readonly DateTimeOffset deadline;
    private readonly Action<string> warning;
    private readonly Action persistSubmitting;
    private readonly Action? clearSubmitting;
    private bool submitted;
    private DateTimeOffset? lastBlockedAt;
    private DateTimeOffset nextDispatchAt = DateTimeOffset.MinValue;
    private string? lastRefusal;

    /// <summary>How long switch eligibility must hold after this operation last saw it refused before the switch is requested.</summary>
    public static readonly TimeSpan SettleWindow = TimeSpan.FromSeconds(2);

    /// <summary>Minimum spacing between switch requests that Lifestream answered with "not ready".</summary>
    public static readonly TimeSpan NotReadyRetryInterval = TimeSpan.FromSeconds(2);

    public CharacterSwitchOperation(DalamudLifestreamLogin login, LifestreamLoginRequest target, DateTimeOffset deadline,
        Action<string> warning, Action persistSubmitting, bool alreadySubmitted = false)
        : this(login.TryChangeCharacter, target, deadline, warning, persistSubmitting, null, alreadySubmitted) { }

    /// <summary>
    /// Also clears the durable submission marker through <paramref name="clearSubmitting"/> after Lifestream
    /// cleanly refused the request with "not ready", so a restart does not mistake an unsent request for a sent one.
    /// </summary>
    public CharacterSwitchOperation(DalamudLifestreamLogin login, LifestreamLoginRequest target, DateTimeOffset deadline,
        Action<string> warning, Action persistSubmitting, Action clearSubmitting, bool alreadySubmitted = false)
        : this(login.TryChangeCharacter, target, deadline, warning, persistSubmitting, clearSubmitting, alreadySubmitted) { }

    internal CharacterSwitchOperation(Func<LifestreamLoginRequest, LifestreamLoginSubmissionResult> dispatch,
        LifestreamLoginRequest target, DateTimeOffset deadline, Action<string> warning, Action persistSubmitting, bool alreadySubmitted)
        : this(dispatch, target, deadline, warning, persistSubmitting, null, alreadySubmitted) { }

    internal CharacterSwitchOperation(Func<LifestreamLoginRequest, LifestreamLoginSubmissionResult> dispatch,
        LifestreamLoginRequest target, DateTimeOffset deadline, Action<string> warning, Action persistSubmitting,
        Action? clearSubmitting, bool alreadySubmitted)
    {
        this.dispatch = dispatch;
        this.target = target;
        this.deadline = deadline;
        this.warning = warning;
        this.persistSubmitting = persistSubmitting;
        this.clearSubmitting = clearSubmitting;
        submitted = alreadySubmitted;
    }

    private OperationResult result = new(OperationStatus.Pending, "AwaitingEligibility", "Checking switch eligibility.");
    public OperationResult Tick(CharacterSwitchGameState observed, DateTimeOffset now)
    {
        if (result.IsTerminal)
        {
            if (!LateIdentityObserved && result.Status == OperationStatus.Indeterminate &&
                observed.LoggedIn && observed.Name.Equals(target.CharacterName, StringComparison.OrdinalIgnoreCase) &&
                observed.HomeWorld.Equals(target.HomeWorld, StringComparison.OrdinalIgnoreCase))
            {
                LateIdentityObserved = true;
                warning($"Late identity {observed.Name}@{observed.HomeWorld} observed at {now:O} after {result.Code}; no replay or credit.");
            }
            return result;
        }
        var next = Advance(observed, now);
        if (next.Status is OperationStatus.Failed or OperationStatus.Indeterminate)
            warning($"{target.CharacterName}@{target.HomeWorld}: {next.Code}: {next.Message}");
        return next;
    }

    public bool LateIdentityObserved { get; private set; }

    private OperationResult Advance(CharacterSwitchGameState observed, DateTimeOffset now)
    {
        if (result.IsTerminal) return result;
        if (now >= deadline) return result = new(submitted ? OperationStatus.Indeterminate : OperationStatus.Failed,
            "CharacterSwitchDeadline", $"Character switch deadline {deadline:O} expired. {result.Message}" +
            (lastRefusal is null || lastRefusal == result.Message ? "" : $" Last refusal: {lastRefusal}") +
            $" Observed {observed.Name}@{observed.HomeWorld}.");
        if (!LifestreamLoginRequest.TryCreate(target.CharacterName, target.HomeWorld, target.DestinationWorld, out var request, out var error))
            return result = new(OperationStatus.Failed, "InvalidIdentity", error);
        if (observed.LoggedIn && string.Equals(observed.Name, request!.CharacterName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(observed.HomeWorld, request.HomeWorld, StringComparison.OrdinalIgnoreCase))
        {
            if (!request.HasDistinctDestination || string.Equals(observed.CurrentWorld, request.DestinationWorld, StringComparison.OrdinalIgnoreCase))
                return result = new(OperationStatus.Succeeded, "IdentityObserved", $"Observed {observed.Name}@{observed.HomeWorld}" +
                    (request.HasDistinctDestination ? $" on {observed.CurrentWorld}." : "."));
            // The identity is the switch's proof; the world is not. An older Lifestream without travel on login, a
            // Lifestream travel block, or a character that was already logged in all land here. Waiting would never
            // end, so succeed with a distinct code and leave the remaining travel to the caller's world visit.
            return result = new(OperationStatus.Succeeded, IdentityObservedOffDestinationCode,
                $"Observed {observed.Name}@{observed.HomeWorld} on {(observed.CurrentWorld.Length == 0 ? "an unknown world" : observed.CurrentWorld)}, " +
                $"not destination {request.DestinationWorld}; travel there separately.");
        }
        if (submitted) return result = new(OperationStatus.Pending, "AwaitingIdentity", "Waiting for the exact logged-in identity.");
        if (CharacterSwitchPolicy.GetRefusal(observed) is { } reason)
        {
            lastBlockedAt = now;
            lastRefusal = reason;
            return result = new(OperationStatus.Pending, "SwitchBlocked", reason);
        }
        // Login, a data-center return, and zone changes leave Lifestream and the client finishing work for a
        // moment after the blocking conditions clear; a switch requested inside that window is refused.
        if (lastBlockedAt is { } blockedAt && now - blockedAt < SettleWindow)
            return result = new(OperationStatus.Pending, "SwitchSettling", "Waiting for switch eligibility to hold.");
        if (now < nextDispatchAt) return result;
        try { persistSubmitting(); }
        catch (Exception ex) { return result = new(OperationStatus.Failed, "SubmissionNotPersisted", ex.Message); }
        submitted = true;
        LifestreamLoginSubmissionResult response;
        try { response = dispatch(request!); }
        catch (Exception ex) { return result = new(OperationStatus.Indeterminate, "SwitchDispatchUncertain", ex.Message); }
        if (!response.Success && response.Code == "NotReady")
        {
            // Lifestream refused before starting any logout work. Nothing was sent, so stay pending and
            // ask again after a short interval until the deadline.
            submitted = false;
            lastRefusal = response.Message;
            nextDispatchAt = now + NotReadyRetryInterval;
            try { clearSubmitting?.Invoke(); }
            catch (Exception ex) { warning($"{target.CharacterName}@{target.HomeWorld}: SubmissionMarkerNotCleared: {ex.Message}"); }
            return result = new(OperationStatus.Pending, "SwitchNotReady", response.Message);
        }
        return result = new(response.Success ? OperationStatus.Pending :
            response.Code == "IpcFailure" ? OperationStatus.Indeterminate : OperationStatus.Failed, response.Code, response.Message);
    }

    public OperationResult Cancel() => result.IsTerminal ? result : result = new(
        submitted ? OperationStatus.Indeterminate : OperationStatus.Cancelled, "SwitchStopped", "Stopped observing the character switch.");
}
