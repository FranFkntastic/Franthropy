using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;
using ECommons;

namespace Franthropy.Dalamud.Travel;

public sealed record LifestreamLoginRequest(string CharacterName, string HomeWorld)
{
    /// <summary>
    /// Optional world to arrive on instead of the world the character last logged out on. Lifestream travels there
    /// from character selection before logging in, so no separate login-then-travel hop is needed. Pass the world
    /// name exactly as the game renders it: Lifestream matches it case-sensitively and, for a name it cannot
    /// resolve, silently logs in without travelling. Null keeps the plain login behavior.
    /// </summary>
    public string? DestinationWorld { get; init; }

    /// <summary>True when <see cref="DestinationWorld"/> names a world other than <see cref="HomeWorld"/>.</summary>
    internal bool HasDistinctDestination =>
        !string.IsNullOrWhiteSpace(DestinationWorld) &&
        !string.Equals(DestinationWorld, HomeWorld, StringComparison.OrdinalIgnoreCase);

    public static bool TryCreate(string? characterName, string? homeWorld, out LifestreamLoginRequest? request, out string error) =>
        TryCreate(characterName, homeWorld, null, out request, out error);

    /// <summary>
    /// Like the two-argument overload, and also validates an optional destination world. A null or whitespace
    /// <paramref name="destinationWorld"/> leaves <see cref="DestinationWorld"/> null.
    /// </summary>
    public static bool TryCreate(string? characterName, string? homeWorld, string? destinationWorld,
        out LifestreamLoginRequest? request, out string error)
    {
        var normalizedName = characterName?.Trim() ?? string.Empty;
        var normalizedWorld = homeWorld?.Trim() ?? string.Empty;
        var normalizedDestination = string.IsNullOrWhiteSpace(destinationWorld) ? null : destinationWorld.Trim();
        if (normalizedName.Length is < 3 or > 64 || normalizedName.Any(char.IsControl))
        {
            request = null;
            error = "A rendered character name between 3 and 64 characters is required.";
            return false;
        }
        if (!IsValidWorld(normalizedWorld))
        {
            request = null;
            error = "A rendered home-world name between 3 and 32 characters is required.";
            return false;
        }
        if (normalizedDestination is not null && !IsValidWorld(normalizedDestination))
        {
            request = null;
            error = "A rendered destination-world name between 3 and 32 characters is required.";
            return false;
        }

        request = new(normalizedName, normalizedWorld) { DestinationWorld = normalizedDestination };
        error = string.Empty;
        return true;
    }

    private static bool IsValidWorld(string world) => world.Length is >= 3 and <= 32 && !world.Any(char.IsControl);
}

public sealed record LifestreamLoginSubmissionResult(
    bool Success,
    string Code,
    string Message,
    string? SubmissionMode = null);

/// <summary>
/// Submits title-screen or already-open character-selection login work through Lifestream IPC.
/// Lifestream owns the low-level lobby mechanics; callers retain character allowlisting and must
/// prove the rendered selection and eventual logged-in identity independently.
/// </summary>
/// <remarks>
/// A request with a distinct <see cref="LifestreamLoginRequest.DestinationWorld"/> uses Lifestream's travel-aware
/// channels, reported with a <c>...Travel</c> submission mode (<see cref="CharacterSelectionTravelMode"/>,
/// <see cref="TitleScreenTravelMode"/>, <see cref="CharacterSwitchTravelMode"/>). When the installed Lifestream
/// does not offer that channel, the plain channel is used instead and the plain mode is reported, so the caller
/// knows it still has to travel after login. Fallback happens only on errors Dalamud raises before Lifestream
/// runs, so no work is ever sent twice.
/// </remarks>
public sealed class DalamudLifestreamLogin
{
    public const string CanAutoLoginChannel = "Lifestream.CanAutoLogin";
    public const string CanInitiateFromCharacterListChannel = "Lifestream.CanInitiateTravelFromCharaSelectList";
    public const string ConnectAndLoginChannel = "Lifestream.ConnectAndLogin";
    public const string InitiateFromCharacterListChannel = "Lifestream.InitiateLoginFromCharaSelectScreen";
    public const string ChangeCharacterChannel = "Lifestream.ChangeCharacter";
    public const string ConnectAndTravelChannel = "Lifestream.ConnectAndTravel";
    public const string InitiateTravelFromCharacterListChannel = "Lifestream.InitiateTravelFromCharaSelectScreen";
    public const string ChangeCharacterAndTravelChannel = "Lifestream.ChangeCharacterAndTravel";

    public const string CharacterSelectionMode = "CharacterSelection";
    public const string TitleScreenMode = "TitleScreen";
    public const string CharacterSwitchMode = "CharacterSwitch";
    public const string CharacterSelectionTravelMode = "CharacterSelectionTravel";
    public const string TitleScreenTravelMode = "TitleScreenTravel";
    public const string CharacterSwitchTravelMode = "CharacterSwitchTravel";

    private readonly Func<bool> canInitiateFromCharacterList;
    private readonly Func<string, string, bool> initiateFromCharacterList;
    private readonly Func<bool> canAutoLogin;
    private readonly Func<string, string, bool> connectAndLogin;
    private readonly Func<string, string, ErrorCode> changeCharacter;
    private readonly Func<string, string, string, bool, bool>? initiateTravelFromCharacterList;
    private readonly Func<string, string, string, bool, bool>? connectAndTravel;
    private readonly Func<string, string, string, ErrorCode>? changeCharacterAndTravel;

    public DalamudLifestreamLogin(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        canInitiateFromCharacterList = () => pluginInterface.GetIpcSubscriber<bool>(CanInitiateFromCharacterListChannel).InvokeFunc();
        initiateFromCharacterList = (name, world) => pluginInterface.GetIpcSubscriber<string, string, bool>(InitiateFromCharacterListChannel).InvokeFunc(name, world);
        canAutoLogin = () => pluginInterface.GetIpcSubscriber<bool>(CanAutoLoginChannel).InvokeFunc();
        connectAndLogin = (name, world) => pluginInterface.GetIpcSubscriber<string, string, bool>(ConnectAndLoginChannel).InvokeFunc(name, world);
        changeCharacter = (name, world) => pluginInterface.GetIpcSubscriber<string, string, ErrorCode>(ChangeCharacterChannel).InvokeFunc(name, world);
        initiateTravelFromCharacterList = (name, world, destination, noLogin) => pluginInterface
            .GetIpcSubscriber<string, string, string, bool, bool>(InitiateTravelFromCharacterListChannel).InvokeFunc(name, world, destination, noLogin);
        connectAndTravel = (name, world, destination, noLogin) => pluginInterface
            .GetIpcSubscriber<string, string, string, bool, bool>(ConnectAndTravelChannel).InvokeFunc(name, world, destination, noLogin);
        changeCharacterAndTravel = (name, world, destination) => pluginInterface
            .GetIpcSubscriber<string, string, string, ErrorCode>(ChangeCharacterAndTravelChannel).InvokeFunc(name, world, destination);
    }

    internal DalamudLifestreamLogin(
        Func<bool> canInitiateFromCharacterList,
        Func<string, string, bool> initiateFromCharacterList,
        Func<bool> canAutoLogin,
        Func<string, string, bool> connectAndLogin,
        Func<string, string, ErrorCode> changeCharacter)
        : this(canInitiateFromCharacterList, initiateFromCharacterList, canAutoLogin, connectAndLogin, changeCharacter, null, null, null) { }

    /// <summary>A null travel delegate behaves like a Lifestream build that does not offer that channel.</summary>
    internal DalamudLifestreamLogin(
        Func<bool> canInitiateFromCharacterList,
        Func<string, string, bool> initiateFromCharacterList,
        Func<bool> canAutoLogin,
        Func<string, string, bool> connectAndLogin,
        Func<string, string, ErrorCode> changeCharacter,
        Func<string, string, string, bool, bool>? initiateTravelFromCharacterList,
        Func<string, string, string, bool, bool>? connectAndTravel,
        Func<string, string, string, ErrorCode>? changeCharacterAndTravel)
    {
        this.canInitiateFromCharacterList = canInitiateFromCharacterList;
        this.initiateFromCharacterList = initiateFromCharacterList;
        this.canAutoLogin = canAutoLogin;
        this.connectAndLogin = connectAndLogin;
        this.changeCharacter = changeCharacter;
        this.initiateTravelFromCharacterList = initiateTravelFromCharacterList;
        this.connectAndTravel = connectAndTravel;
        this.changeCharacterAndTravel = changeCharacterAndTravel;
    }

    public LifestreamLoginSubmissionResult TryBegin(LifestreamLoginRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var destination = request.HasDistinctDestination ? request.DestinationWorld : null;
        try
        {
            var canInitiateFromList = canInitiateFromCharacterList();
            if (canInitiateFromList)
            {
                if (destination is not null && TryTravel(initiateTravelFromCharacterList, request, destination, out var travelAccepted))
                {
                    return travelAccepted
                        ? new(true, "Submitted", $"Lifestream accepted travel to {destination} and login from the rendered character-selection workflow.", CharacterSelectionTravelMode)
                        : new(false, "Rejected", $"Lifestream rejected travel to {destination} from the current character-selection state.", CharacterSelectionTravelMode);
                }

                var accepted = initiateFromCharacterList(request.CharacterName, request.HomeWorld);
                return accepted
                    ? new(true, "Submitted", "Lifestream accepted login from the rendered character-selection workflow." + FallbackNote(destination), CharacterSelectionMode)
                    : new(false, "Rejected", "Lifestream rejected login from the current character-selection state.", CharacterSelectionMode);
            }

            if (!canAutoLogin())
                return new(false, "NotReady", "Lifestream reports that neither the title screen nor character-selection workflow is ready for login.");

            if (destination is not null && TryTravel(connectAndTravel, request, destination, out var connectedWithTravel))
            {
                return connectedWithTravel
                    ? new(true, "Submitted", $"Lifestream accepted title-screen connection, travel to {destination}, and login work.", TitleScreenTravelMode)
                    : new(false, "Rejected", $"Lifestream rejected title-screen connection and travel to {destination}.", TitleScreenTravelMode);
            }

            var connected = connectAndLogin(request.CharacterName, request.HomeWorld);
            return connected
                ? new(true, "Submitted", "Lifestream accepted title-screen connection and login work." + FallbackNote(destination), TitleScreenMode)
                : new(false, "Rejected", "Lifestream rejected title-screen connection and login work.", TitleScreenMode);
        }
        catch (Exception ex)
        {
            return new(false, "IpcFailure", ex.Message);
        }
    }

    /// <summary>
    /// Requests Lifestream's complete logout-and-character-change workflow. With a distinct
    /// <see cref="LifestreamLoginRequest.DestinationWorld"/>, Lifestream travels there from character selection
    /// before logging in. The caller must own the target process and independently confirm the eventual logged-in
    /// identity and world.
    /// </summary>
    public LifestreamLoginSubmissionResult TryChangeCharacter(LifestreamLoginRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var destination = request.HasDistinctDestination ? request.DestinationWorld : null;
        if (destination is not null && changeCharacterAndTravel is not null)
        {
            try
            {
                return MapChangeCharacter(changeCharacterAndTravel(request.CharacterName, request.HomeWorld, destination),
                    CharacterSwitchTravelMode, $" with travel to {destination}");
            }
            catch (Exception ex) when (IsChannelUnavailable(ex))
            {
                // Older Lifestream without the travel channel: nothing reached it, so the plain switch is safe.
            }
            catch (Exception ex)
            {
                return new(false, "IpcFailure", ex.Message, CharacterSwitchTravelMode);
            }
        }

        try
        {
            return MapChangeCharacter(changeCharacter(request.CharacterName, request.HomeWorld), CharacterSwitchMode, "", FallbackNote(destination));
        }
        catch (Exception ex)
        {
            return new(false, "IpcFailure", ex.Message, CharacterSwitchMode);
        }
    }

    private static LifestreamLoginSubmissionResult MapChangeCharacter(ErrorCode code, string mode, string travel, string note = "") => code switch
    {
        ErrorCode.Success => new(true, "Submitted", $"Lifestream accepted the logout and character-change workflow{travel}.{note}", mode),
        ErrorCode.Plugin_is_busy => new(false, "NotReady", "Lifestream is already handling another operation.", mode),
        ErrorCode.Player_is_not_logged_in => new(false, "NotReady", "The logged-in character changed before Lifestream accepted the switch.", mode),
        ErrorCode.Invalid_world_specified => new(false, "Rejected", "Lifestream rejected the requested home world.", mode),
        var other => new(false, "Rejected", $"Lifestream rejected character switching{travel} with {other}.", mode),
    };

    /// <summary>Returns false, sending nothing, when the travel channel is absent so the caller can use the plain one.</summary>
    private static bool TryTravel(Func<string, string, string, bool, bool>? travel, LifestreamLoginRequest request, string destination, out bool accepted)
    {
        accepted = false;
        if (travel is null) return false;
        try
        {
            accepted = travel(request.CharacterName, request.HomeWorld, destination, false);
            return true;
        }
        catch (Exception ex) when (IsChannelUnavailable(ex))
        {
            return false;
        }
    }

    /// <summary>
    /// Errors Dalamud raises before the provider runs: no registered provider, or a different parameter count.
    /// A type mismatch is excluded because Dalamud can also raise it while converting the return value, after
    /// Lifestream already accepted the work.
    /// </summary>
    private static bool IsChannelUnavailable(Exception ex) => ex is IpcNotReadyError or IpcLengthMismatchError;

    private static string FallbackNote(string? destination) => destination is null ? "" :
        $" The installed Lifestream does not offer travel on login; travel to {destination} after login.";
}
