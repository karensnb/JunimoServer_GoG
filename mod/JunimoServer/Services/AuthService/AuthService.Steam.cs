using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Galaxy.Api;
using HarmonyLib;
using JunimoServer.Services.SteamGameServer;
using JunimoServer.Util;
using StardewModdingAPI;
using StardewValley;
using StardewValley.SDKs;
using StardewValley.SDKs.GogGalaxy;
using StardewValley.SDKs.Steam;
using Steamworks;

namespace JunimoServer.Services.Auth;

// Steam sign-in. Not used in the GOG version.
public partial class GalaxyAuthService
{
    /// <summary>
    /// Stored SteamHelper instance for deferred initialization.
    /// Set in SteamHelperInitialize_Prefix, used when OnServerSteamIdReceived fires.
    /// </summary>
    private static SteamHelper _pendingSteamHelper;

    // Diagnostic-only: count GameServer-mode Galaxy auth-lost / state-change callbacks so a
    // total-connectivity-loss repro can tell whether the closed-source Galaxy SDK re-fires them after
    // reconnect. That single observation decides the Galaxy-reinit fix (callback-driven if it
    // re-fires, poll-based if it doesn't). Game thread only; remove once the design is chosen.
    private static int _galaxyAuthLostCount;
    private static int _galaxyStateChangeCount;

    private static long FallbackSteamId => SteamConstants.FallbackSteamId;
    private static string GalaxyClientId => SteamConstants.GalaxyClientId;
    private static string GalaxyClientSecret => SteamConstants.GalaxyClientSecret;

    private static IOperationalStateChangeListener stateChangeListener;
    private static IAuthListener authListener;

    /// <summary>
    /// Backing field for memoization
    /// </summary>
    private CSteamID ServerCSteamId;

    /// <summary>
    /// Whether lobby creation has been attempted
    /// </summary>
    private static bool _lobbyCreationAttempted;

    /// <summary>
    /// When true, UpdateGalaxyLobbyWithSteamLobbyId will be called from the main thread
    /// on the next game tick. Galaxy SDK calls are not thread-safe, so the background
    /// Task.Run that creates the Steam lobby sets this flag instead of calling the
    /// Galaxy API directly.
    /// </summary>
    private static volatile bool _pendingGalaxyLobbyUpdate;

    private static DateTime _lastAuthPollUtc = DateTime.MinValue;
    private static volatile bool _authPollInFlight;
    private static readonly TimeSpan AuthPollInterval = TimeSpan.FromMinutes(5);
    private const int AuthExpiringThresholdDays = 14;

    /// <summary>
    /// Cached Steam Auth API client (singleton pattern to avoid socket exhaustion)
    /// </summary>
    private static SteamAuthApiClient _cachedApiClient;
    private static readonly object _apiClientLock = new();

    /// <summary>
    /// Validated STEAM_AUTH_URL (cached after first validation)
    /// </summary>
    private static string _validatedSteamAuthUrl;

    /// <summary>
    /// Gets a validated STEAM_AUTH_URL or null if not set/invalid.
    /// Caches the result after first successful validation.
    /// </summary>
    private static string GetValidatedSteamAuthUrl()
    {
        // Return cached value if already validated
        if (_validatedSteamAuthUrl != null)
        {
            return _validatedSteamAuthUrl;
        }

        var steamAuthUrl = Environment.GetEnvironmentVariable("STEAM_AUTH_URL");
        if (string.IsNullOrEmpty(steamAuthUrl))
        {
            return null;
        }

        // Validate URL format
        if (
            !Uri.TryCreate(steamAuthUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        )
        {
            _monitor.Log(
                $"STEAM_AUTH_URL is not a valid HTTP/HTTPS URL: {steamAuthUrl}",
                LogLevel.Error
            );
            return null;
        }

        _validatedSteamAuthUrl = steamAuthUrl;
        return _validatedSteamAuthUrl;
    }

    /// <summary>
    /// Gets or creates a cached SteamAuthApiClient instance.
    /// Uses singleton pattern to avoid socket exhaustion from creating new HttpClients.
    /// </summary>
    private static SteamAuthApiClient GetOrCreateApiClient()
    {
        var steamAuthUrl = GetValidatedSteamAuthUrl();
        if (steamAuthUrl == null)
        {
            return null;
        }

        // Reached from two background tasks (ticket fetch, auth-readiness poll); create once.
        lock (_apiClientLock)
        {
            _cachedApiClient ??= new SteamAuthApiClient(steamAuthUrl);
            return _cachedApiClient;
        }
    }

    /// <summary>
    /// Called when SteamGameServerService receives a valid Steam ID from Valve.
    /// This completes any deferred Galaxy initialization and creates the Steam lobby.
    /// </summary>
    private static void OnServerSteamIdReceived(ulong steamId)
    {
        _monitor.Log($"Received GameServer Steam ID: {steamId}", LogLevel.Info);
        Diagnostics.ModEventLog.Emit(
            "auth_server_steamid_received",
            new { steamId = steamId.ToString() }
        );

        // Complete deferred Galaxy initialization if we were waiting for GameServer
        if (_pendingSteamHelper != null && !_galaxyInitComplete)
        {
            _monitor.Log(
                "GameServer now ready, completing deferred Galaxy initialization...",
                LogLevel.Info
            );
            PerformDeferredInitialization(_pendingSteamHelper);
            _pendingSteamHelper = null;
        }
        else
        {
            // RECONNECT (Steam dropped and came back): the Steam reconnect is the recovery trigger
            // because the Galaxy SDK fires no auth callback on an outage. Always recreate the Steam
            // lobby; gate the Galaxy re-login on whether its lobby actually died (see
            // TryBeginGalaxyReSignInGated).
            CreateSteamLobbyViaHttpAsync();
            if (_galaxyInitComplete)
            {
                TryBeginGalaxyReSignInGated("reconnect");
            }
        }
    }

    /// <summary>
    /// Clears cached Steam-lobby state on session loss so reconnect re-creates the lobby
    /// instead of early-returning on the stale _lobbyCreationAttempted latch. Bump must come
    /// first so an in-flight Task.Run sees the new generation. _galaxyInitComplete is left set:
    /// the Galaxy dispatch loop is gated on it and nothing re-inits Galaxy to flip it back.
    /// </summary>
    private static void OnSteamServersLost()
    {
        _monitor.Log("Steam session lost — invalidating cached Steam lobby state", LogLevel.Warn);
        _steamSessionGeneration++;
        _steamLobbyId = 0;
        _lobbyCreationAttempted = false;
        _lastSteamLobbyPrivacy = null;
        _pendingGalaxyLobbyUpdate = false;
        _steamLobbyPublished = false;
        // A Steam-CM flap must NOT touch the invite code: the Galaxy lobby usually survives it, so the
        // code stays valid. WithdrawInviteCode fires only when the Galaxy lobby itself is gone (see
        // TryRemoveGalaxyServer / shutdown).

        // Abandon a prior session's in-flight re-login — else it consumes a stale (gen-bumped) ticket
        // or re-stamps against the just-cleared lobby. The next reconnect re-arms it.
        // (_galaxyReSignInInFlight needs no reset — its Task.Run already drops on the generation bump.)
        _pendingGalaxyReSignIn = false;
        _pendingReSignInTicket = null;
        _galaxyAwaitingReLogon = false;
    }

    static partial void RegisterSteamPatches(Harmony harmony)
    {
        var galaxyAuthServiceType = typeof(GalaxyAuthService);

        // Subscribe to Steam ID assignment event to create lobby at the right time
        SteamGameServerService.OnServerSteamIdReceived += OnServerSteamIdReceived;

        // Invalidate cached Steam lobby state on session loss so reconnect rebuilds it
        SteamGameServerService.OnSteamServersLost += OnSteamServersLost;

        // Handle race condition: If Steam ID was already received before we subscribed,
        // manually trigger the handler. This ensures Galaxy init happens even if the
        // SteamGameServerService initialized faster than expected.
        if (SteamGameServerService.IsInitialized && SteamGameServerService.ServerSteamId.IsValid())
        {
            _monitor.Log(
                "Steam ID already available at subscription time, triggering handler",
                LogLevel.Debug
            );
            OnServerSteamIdReceived(SteamGameServerService.ServerSteamId.m_SteamID);
        }

        // Steam GameServer mode: Patch SteamHelper to use GameServer APIs instead of Client APIs
        _monitor.Log("Registering Steam GameServer API patches for SteamHelper", LogLevel.Debug);

        // Patch SteamHelper.Initialize to use GameServer.Init() instead of SteamAPI.Init()
        harmony.Patch(
            original: AccessTools.Method(typeof(SteamHelper), nameof(SteamHelper.Initialize)),
            prefix: new HarmonyMethod(galaxyAuthServiceType, nameof(SteamHelperInitialize_Prefix))
        );

        // Patch SteamHelper.Update to use GameServer.RunCallbacks() instead of SteamAPI.RunCallbacks()
        harmony.Patch(
            original: AccessTools.Method(typeof(SteamHelper), nameof(SteamHelper.Update)),
            prefix: new HarmonyMethod(galaxyAuthServiceType, nameof(SteamHelperUpdate_Prefix))
        );

        // Patch SteamHelper.Shutdown to use GameServer.Shutdown() instead of SteamAPI.Shutdown()
        harmony.Patch(
            original: AccessTools.Method(typeof(SteamHelper), nameof(SteamHelper.Shutdown)),
            prefix: new HarmonyMethod(galaxyAuthServiceType, nameof(SteamHelperShutdown_Prefix))
        );

        // Patch SteamNetServer.initialize to skip - it uses Steam Client API (SteamMatchmaking.CreateLobby)
        // which isn't available in GameServer mode. We use SteamKit2 for lobby creation instead.
        // See decompiled: StardewValley.SDKs.Steam.SteamNetServer.initialize()
        var steamNetServerType = AccessTools.TypeByName("StardewValley.SDKs.Steam.SteamNetServer");
        if (steamNetServerType != null)
        {
            harmony.Patch(
                original: AccessTools.Method(steamNetServerType, "initialize"),
                prefix: new HarmonyMethod(
                    galaxyAuthServiceType,
                    nameof(SteamNetServer_Initialize_Prefix)
                )
            );
            _monitor.Log(
                "Patched SteamNetServer.initialize to skip (using SteamKit2 for lobbies)",
                LogLevel.Debug
            );
        }

        // Provide fake Steam IDs while the Client API is unavailable
        harmony.Patch(
            original: AccessTools.Method(
                typeof(Steamworks.SteamUser),
                nameof(Steamworks.SteamUser.GetSteamID)
            ),
            prefix: new HarmonyMethod(galaxyAuthServiceType, nameof(SteamUser_GetSteamID_Prefix))
        );

        harmony.Patch(
            original: AccessTools.Method(
                typeof(Steamworks.SteamFriends),
                nameof(Steamworks.SteamFriends.GetPersonaName)
            ),
            prefix: new HarmonyMethod(
                galaxyAuthServiceType,
                nameof(SteamFriends_GetPersonaName_Prefix)
            )
        );
    }

    // SteamHelper reflection helpers
    private static void IncrementSteamConnectionProgress(SteamHelper instance) =>
        _helper
            .Reflection.GetProperty<int>(instance, "ConnectionProgress")
            .SetValue(instance.ConnectionProgress + 1);

    private static void SetSteamActive(SteamHelper instance, bool value) =>
        _helper.Reflection.GetField<bool>(instance, "active").SetValue(value);

    private static void SetSteamConnectionFinished(SteamHelper instance, bool value) =>
        _helper.Reflection.GetProperty<bool>(instance, "ConnectionFinished").SetValue(value);

    private static void SetSteamGalaxyConnected(SteamHelper instance, bool value) =>
        _helper.Reflection.GetProperty<bool>(instance, "GalaxyConnected").SetValue(value);

    static partial void MarkSteamHelperGalaxyConnected(SDKHelper steamHelper) =>
        SetSteamGalaxyConnected((SteamHelper)steamHelper, true);

    private static void SetSteamNetworking(SteamHelper instance, SDKNetHelper networking) =>
        _helper.Reflection.GetField<SDKNetHelper>(instance, "networking").SetValue(networking);

    /// <summary>
    /// Low-frequency (~5 min) off-thread poll of the steam-auth sidecar's <c>/health</c> to classify
    /// token health into <see cref="_authReadiness"/> for <c>/status</c> and <c>/health</c>.
    /// Launched from the game-thread pump; the HTTP call runs on a background task with a clean
    /// ExecutionContext. No-op without Steam auth or when a poll is already in flight.
    /// </summary>
    private static void PumpAuthReadinessPoll()
    {
        var now = DateTime.UtcNow;
        if (_authPollInFlight || now - _lastAuthPollUtc < AuthPollInterval)
        {
            return;
        }
        _lastAuthPollUtc = now;
        _authPollInFlight = true;

        // SuppressFlow: this outlives the request/tick that launched it; a clean EC keeps its
        // structured emits attributed correctly (asynclocal-pitfalls.md).
        using (System.Threading.ExecutionContext.SuppressFlow())
        {
            Task.Run(() =>
            {
                try
                {
                    var apiClient = GetOrCreateApiClient();
                    if (apiClient == null)
                    {
                        return; // STEAM_AUTH_URL unset — readiness stays "unknown"
                    }
                    var health = apiClient.GetHealth();
                    _authReadiness = ClassifyAuthReadiness(health);
                }
                catch (Exception ex)
                {
                    // An UNREACHABLE sidecar is ambiguous (network blip vs. a restarting sidecar) — it is
                    // NOT a confirmed dead token, so we must not claim "unavailable". That value is
                    // reserved for a REACHABLE sidecar reporting a spent token (ClassifyAuthReadiness),
                    // which is what the supervisor's harder backoff keys on. Leave the last known
                    // value ("unknown" if no poll ever succeeded); a persistent auth outage still
                    // surfaces via galaxyLobbyState="recovering".
                    _monitor.Log(
                        $"Auth-readiness poll failed (keeping last value '{_authReadiness}'): {ex.Message}",
                        LogLevel.Trace
                    );
                }
                finally
                {
                    _authPollInFlight = false;
                }
            });
        }
    }

    /// <summary>
    /// Classifies a SUCCESSFUL sidecar <c>/health</c> response into ok/expiring/unavailable (the
    /// unreachable case is handled by the caller's catch, which keeps the last value). A logged-out
    /// account whose token is spent is <c>unavailable</c> (the confirmed-dead-token signal 3d escalates
    /// on); a token inside the sidecar's 14-day warning window is <c>expiring</c>.
    /// </summary>
    private static AuthReadiness ClassifyAuthReadiness(HealthResponse health)
    {
        var account = health?.accounts?.FirstOrDefault();
        if (health == null || health.status != "ok" || account == null)
        {
            return AuthReadiness.Unavailable;
        }
        var days = account.token_days_remaining;
        if (!account.logged_in && (days == null || days <= 0))
        {
            return AuthReadiness.Unavailable;
        }
        if (days is int d && d <= AuthExpiringThresholdDays)
        {
            return AuthReadiness.Expiring;
        }
        return AuthReadiness.Ok;
    }

    /// <summary>
    /// Replaces SteamHelper.Initialize to use GameServer APIs instead of Steam Client APIs.
    /// This allows the server to run without a Steam client while still using Steam networking.
    /// </summary>
    private static bool SteamHelperInitialize_Prefix(SteamHelper __instance)
    {
        _monitor.Log("Initializing SteamHelper with GameServer API...", LogLevel.Info);

        // Always set active so Update() is called (needed for Galaxy callbacks)
        SetSteamActive(__instance, true);

        // Check if GameServer is already ready with a valid Steam ID
        if (SteamGameServerService.IsInitialized && SteamGameServerService.ServerSteamId.IsValid())
        {
            // GameServer ready with Steam ID - do full init now
            _monitor.Log(
                "GameServer already ready, initializing Galaxy immediately",
                LogLevel.Debug
            );
            PerformDeferredInitialization(__instance);
        }
        else
        {
            // GameServer not ready yet - store instance for OnServerSteamIdReceived callback
            _monitor.Log(
                "GameServer not yet ready, deferring Galaxy init to OnServerSteamIdReceived",
                LogLevel.Debug
            );
            _pendingSteamHelper = __instance;
        }

        return false; // Skip original
    }

    /// <summary>
    /// Creates a Steam lobby via the steam-auth HTTP service.
    /// This delegates lobby creation to the steam-auth container which has the credentials.
    /// </summary>
    private static void CreateSteamLobbyViaHttpAsync()
    {
        if (_lobbyCreationAttempted)
        {
            _monitor.Log("Lobby creation already attempted", LogLevel.Debug);
            return;
        }

        if (!SteamGameServerService.IsInitialized)
        {
            _monitor.Log("Cannot create Steam lobby: GameServer not initialized", LogLevel.Warn);
            return;
        }

        var gameServerSteamId = SteamGameServerService.ServerSteamId.m_SteamID;
        if (gameServerSteamId == 0)
        {
            _monitor.Log(
                "Cannot create Steam lobby: GameServer Steam ID not yet assigned (waiting for OnSteamServersConnected)",
                LogLevel.Debug
            );
            return;
        }

        _lobbyCreationAttempted = true;
        var generation = _steamSessionGeneration;
        _monitor.Log(
            $"Creating Steam lobby via steam-auth service, GameServer ID: {gameServerSteamId}",
            LogLevel.Info
        );

        // Run async to avoid blocking
        Task.Run(() =>
        {
            try
            {
                var apiClient = GetOrCreateApiClient();
                if (apiClient == null)
                {
                    _monitor.Log(
                        "STEAM_AUTH_URL not set or invalid - Steam lobby creation disabled. Only Galaxy invites will work.",
                        LogLevel.Warn
                    );
                    return;
                }

                // CurrentPlayerLimit can be -1 (not initialized) or 0 (invalid)
                // Use default lobby size in those cases
                var currentLimit = Game1.netWorldState.Value?.CurrentPlayerLimit ?? -1;
                var maxLobbyMembers =
                    currentLimit > 0 ? currentLimit : SteamConstants.DefaultMaxLobbyMembers;
                _monitor.Log(
                    $"Creating Steam lobby with maxMembers={maxLobbyMembers} (CurrentPlayerLimit={currentLimit})",
                    LogLevel.Info
                );
                var result = apiClient.CreateLobby(
                    gameServerSteamId: gameServerSteamId,
                    protocolVersion: Multiplayer.protocolVersion,
                    maxMembers: maxLobbyMembers
                );

                if (result != null && !string.IsNullOrEmpty(result.lobby_id))
                {
                    if (ulong.TryParse(result.lobby_id, out var lobbyId))
                    {
                        if (generation != _steamSessionGeneration)
                        {
                            _monitor.Log(
                                $"Discarding Steam lobby {lobbyId} from invalidated session (gen {generation}, current {_steamSessionGeneration})",
                                LogLevel.Warn
                            );
                            return;
                        }
                        _steamLobbyId = lobbyId;
                        _monitor.Log(
                            $"Steam lobby created via HTTP: {_steamLobbyId}",
                            LogLevel.Info
                        );
                        Diagnostics.ModEventLog.Emit(
                            "auth_steam_lobby_created",
                            new { lobbyId = _steamLobbyId.ToString(), maxMembers = maxLobbyMembers }
                        );

                        // Schedule Galaxy lobby update for next game tick (Galaxy SDK is not
                        // thread-safe). Until that tick stamps it, the S-code isn't joinable.
                        _steamLobbyPublished = false;
                        _pendingGalaxyLobbyUpdate = true;
                    }
                    else
                    {
                        _monitor.Log(
                            $"Failed to parse Steam lobby ID: {result.lobby_id}",
                            LogLevel.Error
                        );
                        Diagnostics.ModEventLog.Emit(
                            "auth_steam_lobby_create_failed",
                            new { reason = "parse_failed", rawLobbyId = result.lobby_id }
                        );
                    }
                }
                else
                {
                    _monitor.Log("Failed to create Steam lobby: empty response", LogLevel.Error);
                    Diagnostics.ModEventLog.Emit(
                        "auth_steam_lobby_create_failed",
                        new { reason = "empty_response" }
                    );
                }
            }
            catch (Exception ex)
            {
                _monitor.Log(
                    $"Failed to create Steam lobby via HTTP: {ex.Message}",
                    LogLevel.Error
                );
                _monitor.Log(ex.ToString(), LogLevel.Debug);
                Diagnostics.ModEventLog.Emit(
                    "auth_steam_lobby_create_failed",
                    new
                    {
                        reason = "http_error",
                        exceptionType = ex.GetType().Name,
                        message = ex.Message,
                    }
                );
            }
        });
    }

    private static ServerPrivacy? _lastSteamLobbyPrivacy = null;

    /// <summary>
    /// Recreates the Steam lobby after it was lost (e.g., NoMatch from Steam).
    /// Uses the same parameters as the original CreateSteamLobbyViaHttpAsync.
    /// Returns true if the lobby was successfully recreated.
    /// <paramref name="capturedGeneration"/> is captured by the caller — both already run
    /// inside a Task.Run, so capturing here would itself race OnSteamServersLost.
    /// </summary>
    private static bool RecreateSteamLobby(int capturedGeneration)
    {
        try
        {
            var apiClient = GetOrCreateApiClient();
            if (apiClient == null)
            {
                return false;
            }

            if (!SteamGameServerService.IsInitialized)
            {
                _monitor.Log(
                    "Cannot recreate Steam lobby: GameServer not initialized",
                    LogLevel.Warn
                );
                return false;
            }

            var gameServerSteamId = SteamGameServerService.ServerSteamId.m_SteamID;
            if (gameServerSteamId == 0)
            {
                _monitor.Log(
                    "Cannot recreate Steam lobby: GameServer Steam ID not assigned",
                    LogLevel.Warn
                );
                return false;
            }

            var currentLimit = Game1.netWorldState.Value?.CurrentPlayerLimit ?? -1;
            var maxLobbyMembers =
                currentLimit > 0 ? currentLimit : SteamConstants.DefaultMaxLobbyMembers;

            _monitor.Log(
                $"Recreating Steam lobby (previous lobby lost), GameServer ID: {gameServerSteamId}, maxMembers: {maxLobbyMembers}",
                LogLevel.Warn
            );

            var result = apiClient.CreateLobby(
                gameServerSteamId: gameServerSteamId,
                protocolVersion: Multiplayer.protocolVersion,
                maxMembers: maxLobbyMembers
            );

            if (
                result != null
                && !string.IsNullOrEmpty(result.lobby_id)
                && ulong.TryParse(result.lobby_id, out var newLobbyId)
            )
            {
                if (capturedGeneration != _steamSessionGeneration)
                {
                    _monitor.Log(
                        $"Discarding recreated Steam lobby {newLobbyId} from invalidated session",
                        LogLevel.Warn
                    );
                    return false;
                }
                _steamLobbyId = newLobbyId;
                _lastSteamLobbyPrivacy = null; // Reset cached privacy; new lobby needs fresh setup
                _monitor.Log($"Steam lobby recreated: {_steamLobbyId}", LogLevel.Info);
                // Defer the Galaxy SDK stamp to the game-thread pump — this runs inside a Task.Run and
                // Galaxy calls are not thread-safe (mirror of the create path in
                // CreateSteamLobbyViaHttpAsync). The S-code stays shown throughout; only steamRelayReady
                // blips false until the next tick re-stamps.
                _steamLobbyPublished = false;
                _pendingGalaxyLobbyUpdate = true;
                return true;
            }

            _monitor.Log(
                "Failed to recreate Steam lobby: empty or invalid response",
                LogLevel.Error
            );
            return false;
        }
        catch (Exception ex)
        {
            _monitor.Log($"Failed to recreate Steam lobby: {ex.Message}", LogLevel.Error);
            _monitor.Log(ex.ToString(), LogLevel.Debug);
            return false;
        }
    }

    /// <summary>
    /// Checks if an exception indicates the lobby no longer exists on Steam.
    /// This happens when another instance invalidates our lobby, or when it expires.
    /// </summary>
    private static bool IsLobbyLostError(Exception ex)
    {
        // SteamAuthService throws "Failed to set lobby privacy: NoMatch" or
        // "Failed to set lobby data: NoMatch" when the lobby is gone. The sidecar returns it as a
        // 500, which SteamAuthApiClient retries and then rethrows wrapped — the text survives only
        // on an inner exception, so walk the chain.
        // TODO: fragile — matches on a sidecar message substring. Give the sidecar a structured
        // error code (e.g. {"error_code":"lobby_not_found"}) and key on that instead of "NoMatch".
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e.Message.Contains("NoMatch", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Sets the privacy level on the Steam lobby via the steam-auth HTTP service.
    /// Called by SteamGameServerNetServer.setPrivacy().
    /// </summary>
    public static void SetSteamLobbyPrivacy(ServerPrivacy privacy)
    {
        // Only update if privacy actually changed
        if (_lastSteamLobbyPrivacy == privacy)
        {
            return;
        }

        if (_steamLobbyId == 0)
        {
            return;
        }

        // Optimistically cache so repeated calls from the game loop don't queue redundant work
        _lastSteamLobbyPrivacy = privacy;

        var generation = _steamSessionGeneration; // captured on the game thread; see field doc

        // Run off the game thread. HTTP calls with retries would block for 7+ seconds.
        Task.Run(() =>
        {
            try
            {
                var apiClient = GetOrCreateApiClient();
                if (apiClient == null)
                {
                    return;
                }

                // Force Public: game default FriendsOnly gates joins to the host account's
                // friends, but players aren't friended by the server account and invite codes
                // need a joinable lobby. Mirror of ServerOptimizerOverrides.CreateLobby_Prefix.
                apiClient.SetLobbyPrivacy(lobbyId: _steamLobbyId, privacy: "public");

                _monitor.Log(
                    $"Steam lobby privacy set to Public (game requested: {privacy})",
                    LogLevel.Debug
                );
            }
            catch (Exception ex) when (IsLobbyLostError(ex))
            {
                _lastSteamLobbyPrivacy = null; // Reset cache: lobby lost, need to retry on next call
                _monitor.Log(
                    $"Steam lobby lost (NoMatch), attempting to recreate...",
                    LogLevel.Warn
                );

                if (RecreateSteamLobby(generation))
                {
                    // Retry with the new lobby ID
                    try
                    {
                        var apiClient = GetOrCreateApiClient();
                        apiClient?.SetLobbyPrivacy(lobbyId: _steamLobbyId, privacy: "public");
                        _lastSteamLobbyPrivacy = privacy;
                        _monitor.Log($"Steam lobby privacy set after recreation", LogLevel.Info);
                    }
                    catch (Exception retryEx)
                    {
                        _lastSteamLobbyPrivacy = null;
                        _monitor.Log(
                            $"Failed to set lobby privacy after recreation: {retryEx.Message}",
                            LogLevel.Warn
                        );
                        _monitor.Log(retryEx.ToString(), LogLevel.Debug);
                    }
                }
            }
            catch (Exception ex)
            {
                _lastSteamLobbyPrivacy = null; // Reset cache so next call retries
                _monitor.Log($"Failed to set Steam lobby privacy: {ex.Message}", LogLevel.Warn);
                _monitor.Log(ex.ToString(), LogLevel.Debug);
            }
        });
    }

    /// <summary>
    /// Sets lobby data on the Steam lobby via the steam-auth HTTP service.
    /// Called by SteamGameServerNetServer.setLobbyData().
    /// </summary>
    public static void SetSteamLobbyData(string key, string value)
    {
        if (_steamLobbyId == 0)
        {
            _monitor.Log($"Cannot set Steam lobby data '{key}': lobby not ready", LogLevel.Debug);
            return;
        }

        var generation = _steamSessionGeneration; // captured on the game thread; see field doc

        // Run off the game thread. HTTP calls with retries would block for 7+ seconds.
        Task.Run(() =>
        {
            try
            {
                var apiClient = GetOrCreateApiClient();
                if (apiClient == null)
                {
                    return;
                }

                apiClient.SetLobbyData(
                    lobbyId: _steamLobbyId,
                    metadata: new Dictionary<string, string> { [key] = value }
                );

                _monitor.Log($"Steam lobby data set: {key}={value}", LogLevel.Debug);
            }
            catch (Exception ex) when (IsLobbyLostError(ex))
            {
                _monitor.Log(
                    $"Steam lobby lost (NoMatch) while setting '{key}', attempting to recreate...",
                    LogLevel.Warn
                );

                if (RecreateSteamLobby(generation))
                {
                    try
                    {
                        var apiClient = GetOrCreateApiClient();
                        apiClient?.SetLobbyData(
                            lobbyId: _steamLobbyId,
                            metadata: new Dictionary<string, string> { [key] = value }
                        );
                        _monitor.Log(
                            $"Steam lobby data set after recreation: {key}={value}",
                            LogLevel.Info
                        );
                    }
                    catch (Exception retryEx)
                    {
                        _monitor.Log(
                            $"Failed to set lobby data after recreation: {retryEx.Message}",
                            LogLevel.Warn
                        );
                        _monitor.Log(retryEx.ToString(), LogLevel.Debug);
                    }
                }
            }
            catch (Exception ex)
            {
                _monitor.Log($"Failed to set Steam lobby data: {ex.Message}", LogLevel.Warn);
                _monitor.Log(ex.ToString(), LogLevel.Debug);
            }
        });
    }

    /// <summary>
    /// Replaces SteamHelper.Update to use GameServer.RunCallbacks instead of SteamAPI.RunCallbacks.
    /// </summary>
    private static bool SteamHelperUpdate_Prefix(SteamHelper __instance)
    {
        var active = _helper.Reflection.GetField<bool>(__instance, "active").GetValue();
        if (active)
        {
            // Use GameServer callbacks instead of SteamAPI callbacks
            try
            {
                Steamworks.GameServer.RunCallbacks();
            }
            catch (InvalidOperationException)
            {
                // Callback dispatcher not initialized. Steam SDK failed to load
                // (e.g., musl/Alpine where steamclient.so is a stub)
            }

            // Process Galaxy callbacks (if initialized)
            if (_galaxyInitComplete)
            {
                try
                {
                    GalaxyInstance.ProcessData();
                }
                catch (Exception ex)
                {
                    // Galaxy may have disconnected - only log at Trace level to avoid spam
                    _monitor.Log(
                        $"GalaxyInstance.ProcessData() failed: {ex.Message}",
                        LogLevel.Trace
                    );
                }

                // Process deferred Galaxy lobby update (set by background Task.Run)
                if (_pendingGalaxyLobbyUpdate)
                {
                    _pendingGalaxyLobbyUpdate = false;
                    UpdateGalaxyLobbyWithSteamLobbyId();
                }

                ConsumePendingGalaxyReSignIn();
                PumpGalaxyReLogonWait(__instance);

                // Degraded-only invite-code safety net + independent Galaxy recovery supervisor, and
                // the low-frequency sidecar auth-readiness poll. All wall-clock gated; nothing runs
                // per tick in the healthy steady state.
                PumpGalaxyRecovery();
                PumpAuthReadinessPoll();
            }
        }

        Game1.game1.IsMouseVisible = Game1.paused || Game1.options.hardwareCursor;
        return false; // Skip original
    }

    /// <summary>
    /// Performs deferred initialization of Galaxy after GameServer is ready.
    /// Called either immediately from SteamHelperInitialize_Prefix (if GameServer ready)
    /// or later from OnServerSteamIdReceived (when Steam ID arrives).
    /// </summary>
    private static void PerformDeferredInitialization(SteamHelper steamHelper)
    {
        if (_galaxyInitComplete)
        {
            _monitor.Log("Galaxy already initialized, skipping", LogLevel.Debug);
            return;
        }

        try
        {
            _monitor.Log(
                $"GameServer active with Steam ID: {SteamGameServerService.ServerSteamId.m_SteamID}",
                LogLevel.Info
            );

            // Check if steam-auth service is configured before initializing Galaxy.
            // Without STEAM_AUTH_URL there is no way to authenticate with Galaxy, so
            // skip the entire Galaxy/Steam networking init. The game will use Lidgren
            // only (LAN/IP connections). Skipping also prevents the game from logging
            // "Could not create a Galaxy server: not logged on" in SteamNetHelper.CreateServer.
            var steamAuthUrl = Environment.GetEnvironmentVariable("STEAM_AUTH_URL");
            if (string.IsNullOrEmpty(steamAuthUrl))
            {
                // Intentionally NOT calling SetSteamNetworking here. Leaving
                // SteamHelper.Networking null prevents GameServer from trying to
                // create Steam SDR or Galaxy servers (it checks Networking != null).
                // Only Lidgren (LAN/IP) transport will be available.
                // Compare: the auth-failure path below DOES set networking so Steam
                // SDR still works even when Galaxy auth fails.
                _monitor.Log(
                    "No STEAM_AUTH_URL; skipping Galaxy init (LAN/IP connections only)",
                    LogLevel.Info
                );
                SetSteamConnectionFinished(steamHelper, true);
                return;
            }

            // Initialize Galaxy SDK for lobby matchmaking
            _monitor.Log("Initializing Galaxy SDK for lobby support...", LogLevel.Debug);
            GalaxyInstance.Init(new InitParams(GalaxyClientId, GalaxyClientSecret, "."));

            // Create Galaxy auth listener
            authListener = _instance.CreateSteamHelperGalaxyAuthListener(steamHelper);
            stateChangeListener = _instance.CreateSteamHelperGalaxyStateChangeListener(steamHelper);

            // Sign into Galaxy using our Steam auth service
            IncrementSteamConnectionProgress(steamHelper);

            var isAuthenticated = _instance.UseExternalSteamAuth(steamAuthUrl);

            if (!isAuthenticated)
            {
                _monitor.Log(
                    "Steam-auth service not ready, Galaxy features unavailable",
                    LogLevel.Warn
                );
                SetSteamNetworking(steamHelper, CreateSteamNetHelper());
                SetSteamConnectionFinished(steamHelper, true);
                return;
            }

            _galaxyInitComplete = true;

            IncrementSteamConnectionProgress(steamHelper);
            _instance.SignIntoGalaxy();
            IncrementSteamConnectionProgress(steamHelper);

            // Create Steam lobby via steam-auth HTTP service
            CreateSteamLobbyViaHttpAsync();
        }
        catch (Exception ex)
        {
            _monitor.Log($"Deferred initialization failed: {ex.Message}", LogLevel.Error);
            _monitor.Log(ex.ToString(), LogLevel.Debug);
            SetSteamConnectionFinished(steamHelper, true);
        }
    }

    /// <summary>
    /// Replaces SteamHelper.Shutdown to use GameServer.Shutdown instead of SteamAPI.Shutdown.
    /// </summary>
    private static bool SteamHelperShutdown_Prefix()
    {
        _monitor.Log("Shutting down GameServer...", LogLevel.Debug);

        // Reset lobby state
        _steamLobbyId = 0;
        _lobbyCreationAttempted = false;
        _steamLobbyPublished = false;
        WithdrawInviteCode("shutdown");

        // Reset recovery/observability state so a later re-init starts clean.
        _galaxyRecovering = false;
        _galaxyLobbyState = GalaxyLobbyState.Down;

        // Reset Galaxy init state
        _galaxyInitComplete = false;
        _pendingSteamHelper = null;

        Steamworks.GameServer.Shutdown();
        return false; // Skip original
    }

    /// <summary>
    /// Skips SteamNetServer.initialize() in GameServer mode.
    /// SteamNetServer uses Steam Client API (SteamMatchmaking.CreateLobby) which isn't available.
    /// We use SteamKit2 for lobby creation instead via CreateSteamLobbyAsync().
    /// </summary>
    private static bool SteamNetServer_Initialize_Prefix()
    {
        _monitor.Log(
            "Skipping SteamNetServer.initialize() - using SteamKit2 for lobby creation",
            LogLevel.Debug
        );
        return false; // Skip original - don't try to use Steam Client API
    }

    /// <summary>
    /// Creates a SteamNetHelper instance via reflection (it's internal).
    /// </summary>
    private static SDKNetHelper CreateSteamNetHelper()
    {
        var type = AccessTools.TypeByName("StardewValley.SDKs.Steam.SteamNetHelper");
        return (SDKNetHelper)Activator.CreateInstance(type);
    }

    /// <summary>
    /// Creates a Galaxy auth listener for SteamHelper mode.
    /// </summary>
    private IAuthListener CreateSteamHelperGalaxyAuthListener(SteamHelper steamHelper)
    {
        var listenerType = AccessTools.TypeByName(
            "StardewValley.SDKs.GogGalaxy.Listeners.GalaxyAuthListener"
        );

        Action onSuccess = () =>
        {
            _monitor.Log("Galaxy auth success (GameServer mode)", LogLevel.Debug);
            Diagnostics.ModEventLog.Emit("auth_galaxy_success", new { mode = "gameServer" });
            IncrementSteamConnectionProgress(steamHelper);
        };

        Action<IAuthListener.FailureReason> onFailure = (reason) =>
        {
            _monitor.Log($"Galaxy auth failure: {reason}", LogLevel.Error);
            Diagnostics.ModEventLog.Emit(
                "auth_galaxy_failed",
                new { mode = "gameServer", reason = reason.ToString() }
            );
            // Still create networking even on Galaxy failure
            if (steamHelper.Networking == null)
            {
                SetSteamNetworking(steamHelper, CreateSteamNetHelper());
            }
            SetSteamConnectionFinished(steamHelper, true);
            SetSteamGalaxyConnected(steamHelper, false);
        };

        Action onLost = () =>
        {
            var count = ++_galaxyAuthLostCount;
            // Warn (not Error): a re-fire here is the signal we want, and Error trips test cancellation.
            _monitor.Log($"Galaxy auth lost (GameServer mode), invocation #{count}", LogLevel.Warn);
            Diagnostics.ModEventLog.Emit(
                "auth_galaxy_lost",
                new
                {
                    mode = "gameServer",
                    invocation = count,
                    networkingSet = steamHelper.Networking != null,
                }
            );
            if (steamHelper.Networking == null)
            {
                SetSteamNetworking(steamHelper, CreateSteamNetHelper());
            }
            SetSteamConnectionFinished(steamHelper, true);
            SetSteamGalaxyConnected(steamHelper, false);
        };

        return (IAuthListener)Activator.CreateInstance(listenerType, onSuccess, onFailure, onLost);
    }

    /// <summary>
    /// Creates a Galaxy state change listener for SteamHelper mode.
    /// </summary>
    private IOperationalStateChangeListener CreateSteamHelperGalaxyStateChangeListener(
        SteamHelper steamHelper
    )
    {
        var listenerType = AccessTools.TypeByName(
            "StardewValley.SDKs.GogGalaxy.Listeners.GalaxyOperationalStateChangeListener"
        );

        var onStateChange = new Action<uint>(
            (operationalState) =>
            {
                // Diagnostic: log BEFORE the early-return so a recovery state-change (which arrives
                // with Networking already set, and would otherwise be dropped silently) is still
                // observable. networkingSet distinguishes first-login from a post-reconnect re-fire.
                var count = ++_galaxyStateChangeCount;
                var networkingSet = steamHelper.Networking != null;
                _monitor.Log(
                    $"Galaxy state change (GameServer mode) #{count}: state=0x{operationalState:X}, networkingSet={networkingSet}",
                    LogLevel.Debug
                );
                Diagnostics.ModEventLog.Emit(
                    "auth_galaxy_state_change",
                    new
                    {
                        mode = "gameServer",
                        invocation = count,
                        operationalState,
                        signedIn = (operationalState & 1) != 0,
                        loggedOn = (operationalState & 2) != 0,
                        networkingSet,
                    }
                );

                if (steamHelper.Networking != null)
                {
                    return;
                }

                if ((operationalState & 1) != 0)
                {
                    _monitor.Log("Galaxy signed in (GameServer mode)", LogLevel.Debug);
                    IncrementSteamConnectionProgress(steamHelper);
                }

                if ((operationalState & 2) != 0)
                {
                    _monitor.Log("Galaxy logged on (GameServer mode)", LogLevel.Debug);
                    SetSteamNetworking(steamHelper, CreateSteamNetHelper());
                    IncrementSteamConnectionProgress(steamHelper);
                    SetSteamConnectionFinished(steamHelper, true);
                    SetSteamGalaxyConnected(steamHelper, true);

                    // Late-add Galaxy server if GameServer was created before Galaxy connected
                    TryLateAddGalaxyServer();
                }
            }
        );

        return (IOperationalStateChangeListener)
            Activator.CreateInstance(listenerType, onStateChange);
    }

    /// <summary>
    /// Provide Steam ID for `HostSteamId`, using the real GameServer Steam ID when available.
    /// </summary>
    private static bool SteamUser_GetSteamID_Prefix(ref CSteamID __result)
    {
        // Use real GameServer Steam ID if available, otherwise use fallback
        if (SteamGameServerService.IsInitialized && SteamGameServerService.ServerSteamId.IsValid())
        {
            __result = SteamGameServerService.ServerSteamId;
            _monitor.Log($"Using GameServer Steam ID: {__result.m_SteamID}", LogLevel.Trace);
        }
        else
        {
            if (_instance.ServerCSteamId == default)
            {
                _instance.ServerCSteamId = new CSteamID((ulong)FallbackSteamId);
            }
            __result = _instance.ServerCSteamId;
            _monitor.Log(
                $"Using fallback Steam ID: {FallbackSteamId} (GameServer not ready)",
                LogLevel.Trace
            );
        }

        return false;
    }

    /// <summary>
    /// Provide the server display name for `HostDisplayName/StardewDisplayName`, bypassing Steam Client SDK calls.<br/><br/>
    ///  - `StardewDisplayName` is only set in SteamHelper, but we replaced it with GalaxyHelper<br/>
    ///  - `HostDisplayName` is the fallback, but calls `SteamFriends.GetPersonaName()` which is not available without Steam<br/>
    /// </summary>
    private static bool SteamFriends_GetPersonaName_Prefix(ref string __result)
    {
        __result = ServerName;
        _monitor.Log($"GalaxySDK using name: {__result}", LogLevel.Trace);
        return false;
    }

    /// <summary>
    /// Replicate original code for `GalaxyHelper.Initialize`.
    /// </summary>
    private IAuthListener CreateGalaxyAuthListener(GalaxyHelper galaxyHelper)
    {
        var listenerType = AccessTools.TypeByName(
            "StardewValley.SDKs.GogGalaxy.Listeners.GalaxyAuthListener"
        );
        var onGalaxyAuthSuccessOriginal = _helper.Reflection.GetMethod(
            galaxyHelper,
            "onGalaxyAuthSuccess"
        );
        var onGalaxyAuthFailureOriginal = _helper.Reflection.GetMethod(
            galaxyHelper,
            "onGalaxyAuthFailure"
        );

        var onGalaxyAuthSuccess = new Action(() =>
        {
            _monitor.Log($"GalaxySDK auth success", LogLevel.Trace);
            Diagnostics.ModEventLog.Emit("auth_galaxy_success");
            onGalaxyAuthSuccessOriginal.Invoke();
        });

        var onGalaxyAuthFailure = new Action<IAuthListener.FailureReason>(
            (reason) =>
            {
                _monitor.Log($"GalaxySDK auth failed: {reason}", LogLevel.Error);
                Diagnostics.ModEventLog.Emit(
                    "auth_galaxy_failed",
                    new { reason = reason.ToString() }
                );
                onGalaxyAuthFailureOriginal.Invoke(reason);
            }
        );

        var onGalaxyAuthLost = new Action(() =>
        {
            _monitor.Log("GalaxySDK auth lost, signing in again...", LogLevel.Info);
            Diagnostics.ModEventLog.Emit("auth_galaxy_lost");

            try
            {
                _monitor.Log("GalaxySDK attempting sign out...", LogLevel.Info);
                GalaxyInstance.User().SignOut();
            }
            catch (Exception e)
            {
                _monitor.Log($"GalaxySDK sign out failed: {e.Message}", LogLevel.Error);
                _monitor.Log(e.ToString(), LogLevel.Debug);
            }

            _instance?.SignIntoGalaxy();
        });

        return (IAuthListener)
            Activator.CreateInstance(
                listenerType,
                onGalaxyAuthSuccess,
                onGalaxyAuthFailure,
                onGalaxyAuthLost
            );
    }

    /// <summary>
    /// Replicate original code for `GalaxyHelper.Initialize`, with modification for `StardewDisplayName`.
    /// </summary>
    private IOperationalStateChangeListener CreateGalaxyStateChangeListener(
        GalaxyHelper galaxyHelper
    )
    {
        var listenerType = AccessTools.TypeByName(
            "StardewValley.SDKs.GogGalaxy.Listeners.GalaxyOperationalStateChangeListener"
        );
        var onGalaxyStateChangeOriginal = _helper.Reflection.GetMethod(
            galaxyHelper,
            "onGalaxyStateChange"
        );

        var onGalaxyStateChange = new Action<uint>(
            (num) =>
            {
                _monitor.Log($"GalaxySDK auth state changed to '{num}'", LogLevel.Info);
                onGalaxyStateChangeOriginal.Invoke(num);

                // Fix for race condition: If "Galaxy logged on" (bit 2) fires after the server
                // already started, the GameServer constructor would have skipped adding a Galaxy
                // server because Networking was null at that time. Late-add it now.
                if ((num & 2u) != 0)
                {
                    TryLateAddGalaxyServer();
                }

                // TODO: Come back to this, should have low priority
                // By default, `StardewDisplayName` is set in `SteamHelper` but not in `GalaxyHelper`.
                // We do so here to ensure that clients skip `GalaxyInstance.Friends().GetFriendPersonaName`,
                // which would fail because the server is usually not a friend of the client.
                // try
                // {
                //     var key = "StardewDisplayName";
                //     var value = ServerName;
                //     _monitor.Log("Setting user data: 'StardewDisplayName'.", LogLevel.Error);
                //     _monitor.Log(_monitor.Dump(new { key, value }), LogLevel.Error);
                //     GalaxyInstance.User().SetUserData(key, value);
                // }
                // catch (Exception exception)
                // {
                //     _monitor.Log("Failed to set 'StardewDisplayName'.", LogLevel.Error);
                //     _monitor.Log(exception.ToString(), LogLevel.Error);
                // }
            }
        );

        return (IOperationalStateChangeListener)
            Activator.CreateInstance(listenerType, onGalaxyStateChange);
    }

    /// <summary>
    /// Get the encrypted app ticket from Steam without using a real Steam client.
    /// </summary>
    private byte[] GetEncryptedAppTicketSteam()
    {
        _monitor.Log("GalaxySDK retrieving steam app ticket...", LogLevel.Debug);

        if (_steamAppTicketFetcher == null)
        {
            throw new InvalidOperationException(
                "Steam authentication was not completed. Is STEAM_AUTH_URL set?"
            );
        }

        // Get the encrypted app ticket
        var steamAppTicketFetcherResult = _steamAppTicketFetcher.GetTicket();
        return Convert.FromBase64String(steamAppTicketFetcherResult.Ticket);
    }

    private bool SignIntoGalaxy()
    {
        _monitor.Log("GalaxySDK signing in...", LogLevel.Debug);

        var appTicket = GetEncryptedAppTicketSteam();
        var appTicketLength = Convert.ToUInt32(appTicket.Length);

        GalaxyInstance.User().SignInSteam(appTicket, appTicketLength, ServerName);

        return true;
    }

    /// <summary>
    /// Use external steam-auth service (two-container setup).
    /// Authentication is already done via 'docker compose run -it steam-auth setup'.
    /// </summary>
    private bool UseExternalSteamAuth(string steamAuthUrl)
    {
        // Create fetcher in "external" mode - no login flow, just fetch tickets
        _steamAppTicketFetcher = new SteamAppTicketFetcherHttp(
            monitor: _monitor,
            steamAuthUrl: steamAuthUrl,
            timeoutMs: 30000
        );

        // Verify the service is healthy and logged in
        try
        {
            _steamAppTicketFetcher.VerifyServiceReady();
            _monitor.Log("Steam-auth service is ready ✓", LogLevel.Info);
            Diagnostics.ModEventLog.Emit("auth_steam_sidecar_ready");
            return true;
        }
        catch (Exception ex)
        {
            _monitor.Log($"Steam-auth service not ready: {ex.Message}", LogLevel.Error);
            _monitor.Log(
                "Make sure you ran: docker compose run -it steam-auth setup",
                LogLevel.Error
            );
            Diagnostics.ModEventLog.Emit(
                "auth_steam_sidecar_unreachable",
                new { exceptionType = ex.GetType().Name, message = ex.Message }
            );
            return false;
        }
    }
}
