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
using StardewValley.Network;
using StardewValley.SDKs;
using StardewValley.SDKs.GogGalaxy;

namespace JunimoServer.Services.Auth;

// Keeps the lobby and the invite code working. The Steam part is in AuthService.Steam.cs.
public partial class GalaxyAuthService : ModService
{
    /// <summary>
    /// Static reference for Harmony patches
    /// </summary>
    private static GalaxyAuthService _instance;
    private static IMonitor _monitor;
    private static IModHelper _helper;

    private static bool _galaxyInitComplete;

    // Use constants from SteamConstants for consistency
    private static string ServerName => SteamConstants.DefaultServerName;

    /// <summary>
    /// Steam app ticket fetcher instance (reused after authentication)
    /// </summary>
    private static SteamAppTicketFetcherHttp _steamAppTicketFetcher = null;

    #region Steam lobby fields (managed via steam-auth HTTP service)

    /// <summary>
    /// The Steam lobby ID created via steam-auth service
    /// </summary>
    private static ulong _steamLobbyId = 0;

    /// <summary>
    /// Bumped on every Steam-session invalidation. A Task.Run captures it at its
    /// game-thread spawn site and commits its lobby result only if the value still
    /// matches — so a task from a torn-down session can't overwrite fresh state.
    /// </summary>
    private static volatile int _steamSessionGeneration = 0;

    /// <summary>
    /// True once the CURRENT Galaxy lobby carries the SteamLobbyId stamp — the metadata a
    /// vanilla Steam client reads to complete an S-code join. This, not GameServer init, is
    /// what makes the S-prefixed invite code actually joinable, so /status gates the code's
    /// exposure on it. Cleared whenever the stamp goes stale: session loss, shutdown, or a
    /// freshly-created lobby id whose stamp is still queued for the next game tick.
    /// </summary>
    private static volatile bool _steamLobbyPublished;

    /// <summary>See <see cref="_steamLobbyPublished"/>.</summary>
    public static bool SteamLobbyPublished => _steamLobbyPublished;

    /// <summary>
    /// The live Galaxy lobby's invite code (S-prefixed — vanilla <c>GalaxySocket.GetInviteCode()</c>
    /// already returns <c>"S" + Base36(lobby id)</c>); null when no lobby exists. This is a MIRROR of
    /// <c>Game1.server?.getInviteCode()</c>, written only by <see cref="SetInviteCodeFromLiveLobby"/>
    /// and cleared only by <see cref="WithdrawInviteCode"/>. <see cref="InviteCodes"/> exposes it.
    /// </summary>
    private static volatile string _inviteCode;

    /// <summary>See <see cref="_inviteCode"/>.</summary>
    public static string InviteCode => _inviteCode;

    /// <summary>True while a background re-sign-in ticket fetch is in flight; see
    /// <see cref="BeginGalaxyReSignIn"/>. Task-written, game-thread read, so volatile.</summary>
    private static volatile bool _galaxyReSignInInFlight;

    /// <summary>Set by the fetch task with a fresh ticket; consumed next game tick to run the
    /// non-thread-safe <c>SignInSteam</c>.</summary>
    private static volatile bool _pendingGalaxyReSignIn;
    private static byte[] _pendingReSignInTicket;
    private static uint _pendingReSignInTicketLength;

    /// <summary>True while waiting for the async re-login to log on before re-creating the server;
    /// the consume site polls <c>IsLoggedOn()</c> each tick.</summary>
    private static bool _galaxyAwaitingReLogon;

    /// <summary>Safety ceiling: give up waiting for the re-login to log on after this long (wall-clock,
    /// so the wait is the same at any SERVER_TPS).</summary>
    private static readonly TimeSpan GalaxyReLogonTimeout = TimeSpan.FromSeconds(30);
    private static DateTime _galaxyReLogonDeadlineUtc;

    #region Invite-code mirror + recovery supervisor state (game thread)

    /// <summary>
    /// Galaxy lobby state surfaced on <c>/status</c> and <c>/health</c>. Writers:
    /// <see cref="PumpGalaxyRecovery"/> (connected; down at a reload teardown),
    /// <see cref="EnterRecovering"/> (recovering, from both the supervisor and the reconnect re-login),
    /// <see cref="SetInviteCodeFromLiveLobby"/> on a non-null code (connected), and
    /// <c>SteamHelperShutdown_Prefix</c> (down).
    /// <see cref="GalaxyLobby"/> returns null when no sign-in is configured.
    /// </summary>
    private static volatile GalaxyLobbyState _galaxyLobbyState = GalaxyLobbyState.Down;

    // True when STEAM_AUTH_URL is set.
    private static readonly bool SteamAuthConfigured = !string.IsNullOrEmpty(
        Environment.GetEnvironmentVariable("STEAM_AUTH_URL")
    );

    // Current lobby state, or null when no sign-in is configured.
    public static GalaxyLobbyState? GalaxyLobby =>
        SteamAuthConfigured || Env.IsGog ? _galaxyLobbyState : null;

    // GOG only: when to check the connection again.
    private static DateTime _nextGogSessionEvalUtc = DateTime.MinValue;

    // GOG only: when to try to sign in again.
    private static DateTime? _nextGogSignInUtc;

    private static readonly TimeSpan GogSignInRetryInterval = TimeSpan.FromSeconds(60);

    /// <summary>True while the supervisor is driving recovery of a lobby known to be down.</summary>
    private static bool _galaxyRecovering;

    /// <summary>Shared wall-clock gate for the degraded safety net + supervisor (TPS-independent).</summary>
    private static DateTime _lastRecoveryEvalUtc = DateTime.MinValue;

    /// <summary>Earliest wall-clock time the supervisor may next escalate to a re-login.</summary>
    private static DateTime _nextReloginAttemptUtc = DateTime.MinValue;

    /// <summary>Current bounded backoff between supervisor re-login escalations.</summary>
    private static int _reloginBackoffSeconds = SupervisorInitialBackoffSeconds;

    private static readonly TimeSpan RecoveryEvalInterval = TimeSpan.FromSeconds(5);

    /// <summary>Grace after a lobby drops before escalating — longer than vanilla's 20s recreate timer.</summary>
    private static readonly TimeSpan SupervisorGraceWindow = TimeSpan.FromSeconds(30);
    private const int SupervisorInitialBackoffSeconds = 30;
    private const int SupervisorMaxBackoffSeconds = 120;

    /// <summary>
    /// Slow cadence once auth is classified permanently unavailable (dead/expired token): stop the
    /// tight relogin loop but keep checking so a re-<c>setup</c> is still picked up.
    /// </summary>
    private const int SupervisorAuthBlockedBackoffSeconds = 300;

    /// <summary>
    /// Sidecar token health surfaced on <c>/status</c> and <c>/health</c>. <see cref="AuthReadiness.Unknown"/>
    /// until the first poll has reached the sidecar; from then on the last successful classification.
    /// Written by the low-frequency auth poll (<c>PumpAuthReadinessPoll</c>).
    /// </summary>
    private static volatile AuthReadiness _authReadiness = AuthReadiness.Unknown;

    /// <summary>Live sidecar token health; null when Steam auth is not configured. See <see cref="_authReadiness"/>.</summary>
    public static AuthReadiness? AuthTokenHealth => SteamAuthConfigured ? _authReadiness : null;

    #endregion

    #endregion

    public GalaxyAuthService(
        IMonitor monitor,
        IModHelper helper,
        Harmony harmony,
        SteamGameServerService steamGameServerService
    ) // Dependency ensures correct init order
    {
        if (_instance != null)
        {
            throw new InvalidOperationException(
                "AuthService already initialized - only one instance allowed"
            );
        }

        // Set instance variables for use in static harmony patches
        _instance = this;
        _monitor = monitor;
        _helper = helper;

        if (Env.IsGog)
        {
            RegisterGogPatches(harmony);
        }
        else
        {
            RegisterSteamPatches(harmony);
        }
        RegisterSharedPatches(harmony);
    }

    // GOG only: the game signs in by itself, so we only add the recovery.
    private static void RegisterGogPatches(Harmony harmony)
    {
        _monitor.Log("GOG build: signing in through the local Galaxy service", LogLevel.Info);
        harmony.Patch(
            original: AccessTools.Method(typeof(GalaxyHelper), nameof(GalaxyHelper.Update)),
            postfix: new HarmonyMethod(
                typeof(GalaxyAuthService),
                nameof(GalaxyHelperUpdate_Postfix)
            )
        );
    }

    // Steam only.
    static partial void RegisterSteamPatches(Harmony harmony);

    // Steam only.
    static partial void MarkSteamHelperGalaxyConnected(SDKHelper steamHelper);

    private static void RegisterSharedPatches(Harmony harmony)
    {
        var galaxyAuthServiceType = typeof(GalaxyAuthService);

        // Downgrade Galaxy lobby creation failure from ERROR to WARN.
        // In Docker containers, Galaxy matchmaking is often unavailable, causing
        // GalaxySocket.onGalaxyLobbyCreated to log ERROR every 20s. The retry
        // mechanism (OnLobbyCreateFailed) still runs. If Galaxy eventually connects,
        // the lobby will be created.
        harmony.Patch(
            original: AccessTools.Method(typeof(GalaxySocket), "onGalaxyLobbyCreated"),
            prefix: new HarmonyMethod(
                galaxyAuthServiceType,
                nameof(GalaxySocket_OnLobbyCreated_Prefix)
            )
        );

        // Postfix on GetInviteCode to capture the raw Galaxy code the displayed forms derive from
        // (More reliable than patching the private onGalaxyLobbyEnter callback)
        harmony.Patch(
            original: AccessTools.Method(typeof(GalaxySocket), nameof(GalaxySocket.GetInviteCode)),
            postfix: new HarmonyMethod(
                galaxyAuthServiceType,
                nameof(GalaxySocket_GetInviteCode_Postfix)
            )
        );
    }

    /// <summary>
    /// Gets the current SDK via reflection (Program.sdk is internal).
    /// </summary>
    private static SDKHelper GetCurrentSdk()
    {
        var sdkProperty = AccessTools.PropertyGetter(typeof(Program), "sdk");
        return (SDKHelper)sdkProperty?.Invoke(null, null);
    }

    /// <summary>
    /// The single resolution into the GameServer's internal <c>servers</c> list — returns the list and
    /// the <see cref="GalaxyNetServer"/> in it (either may be <c>null</c>). Centralizes the
    /// <c>"servers"</c> reflection string and type match so the four call sites can't drift.
    /// <c>servers</c> is null when no GameServer is active. Game-thread only.
    /// </summary>
    private static (List<Server> servers, GalaxyNetServer galaxyServer) GetGalaxyServer()
    {
        if (Game1.server is not StardewValley.Network.GameServer gameServer)
        {
            return (null, null);
        }
        var servers = _helper.Reflection.GetField<List<Server>>(gameServer, "servers").GetValue();
        return (servers, servers.OfType<GalaxyNetServer>().FirstOrDefault());
    }

    /// <summary>
    /// Fix for race condition: If the GameServer was created before Galaxy auth completed,
    /// it won't have a GalaxyNetServer. This method late-adds one if needed.
    /// </summary>
    private static void TryLateAddGalaxyServer()
    {
        try
        {
            var sdk = GetCurrentSdk();

            // Check if server exists and Networking is available
            if (Game1.server == null || sdk?.Networking == null)
            {
                _monitor.Log(
                    "Cannot late-add Galaxy server: server or networking not ready",
                    LogLevel.Debug
                );
                return;
            }

            var (servers, existing) = GetGalaxyServer();
            if (existing != null)
            {
                _monitor.Log("GalaxyNetServer already exists, skipping late-add", LogLevel.Debug);
                return;
            }

            // Late-add the Galaxy server
            _monitor.Log("Late-adding Galaxy server (race condition recovery)...", LogLevel.Info);
            var galaxyServer = sdk.Networking.CreateServer(Game1.server);
            if (galaxyServer != null)
            {
                servers.Add(galaxyServer);
                galaxyServer.initialize();
                _monitor.Log(
                    "Galaxy server added successfully, invite codes should now work.",
                    LogLevel.Info
                );

                // Now that Galaxy server exists, update it with Steam lobby ID if available
                if (_steamLobbyId != 0)
                {
                    _monitor.Log(
                        "Updating Galaxy lobby with Steam lobby ID after late-add...",
                        LogLevel.Debug
                    );
                    UpdateGalaxyLobbyWithSteamLobbyId();
                }

                // Reconcile the mirror to the freshly-added server's lobby (usually null until the
                // lobby-enter postfix fires; harmless no-op then). Live read is safe here — not
                // inside the GetInviteCode postfix, so it can't recurse.
                SetInviteCodeFromLiveLobby();
            }
            else
            {
                _monitor.Log(
                    "CreateServer returned null - Galaxy may not be fully connected yet",
                    LogLevel.Warn
                );
            }
        }
        catch (Exception ex)
        {
            _monitor.Log($"Failed to late-add Galaxy server: {ex.Message}", LogLevel.Error);
            _monitor.Log(ex.ToString(), LogLevel.Debug);
        }
    }

    /// <summary>
    /// Stops and removes the <c>GalaxyNetServer</c> before a recovery <c>SignOut()</c>, so its
    /// per-tick <c>receiveMessages()</c> stops hitting the SDK while signed out (those vanilla calls
    /// throw at ERROR, which poisons tests). <see cref="TryLateAddGalaxyServer"/> re-adds a fresh one
    /// after re-login. Game-thread only.
    /// </summary>
    private static void TryRemoveGalaxyServer()
    {
        try
        {
            var (servers, galaxyServer) = GetGalaxyServer();
            if (galaxyServer == null)
            {
                return;
            }
            try
            {
                galaxyServer.stopServer();
            }
            catch (Exception ex)
            {
                _monitor.Log($"GalaxyNetServer.stopServer() threw: {ex.Message}", LogLevel.Trace);
                DisposeGalaxyListeners(galaxyServer);
            }
            servers.Remove(galaxyServer);
            // The next lobby gets a new code; nothing may publish the dead one meanwhile.
            WithdrawInviteCode("no_lobby");
            _monitor.Log("Removed dead GalaxyNetServer for re-auth", LogLevel.Info);
        }
        catch (Exception ex)
        {
            // Warn (not Error) — recoverable; the re-login still proceeds.
            _monitor.Log($"Failed to remove GalaxyNetServer: {ex.Message}", LogLevel.Warn);
        }
    }

    // Removes the old listeners when stopServer() fails, so events are not handled twice.
    private static void DisposeGalaxyListeners(GalaxyNetServer galaxyServer)
    {
        var socket = AccessTools.Field(typeof(GalaxyNetServer), "server").GetValue(galaxyServer);
        DisposeField(galaxyServer, "galaxySpecificUserDataListener");
        if (socket == null)
        {
            return;
        }
        DisposeField(socket, "galaxyLobbyEnterCallback");
        DisposeField(socket, "galaxyLobbyCreatedCallback");
        DisposeField(socket, "galaxyLobbyMemberStateCallback");
        DisposeField(socket, "galaxyLobbyLeftCallback");
    }

    private static void DisposeField(object owner, string name)
    {
        try
        {
            (AccessTools.Field(owner.GetType(), name)?.GetValue(owner) as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            _monitor.Log($"Disposing {name} failed: {ex.Message}", LogLevel.Trace);
        }
    }

    /// <summary>
    /// The re-login gate's discriminator: <c>GalaxySocket.Connected</c> (<c>lobby != null</c>). On a
    /// total connectivity loss the Galaxy lobby-left callback nulls <c>lobby</c> → <c>false</c>; on a healthy
    /// server (idle, with peers, or mid-re-login) → <c>true</c>. The only Galaxy-side signal that
    /// tracks the outage — the <c>IUser</c> liveness members stay stale-<c>true</c>. Reads a plain
    /// managed field (no SDK call). <c>null</c> (no server/socket, or reflection failure) is treated
    /// as dead by the gate. Game-thread only.
    /// </summary>
    private static bool? IsGalaxyLobbyConnected()
    {
        try
        {
            var (_, galaxyServer) = GetGalaxyServer();
            if (galaxyServer == null)
            {
                return null;
            }
            // GalaxySocket is a protected field on GalaxyNetServer; read it reflectively.
            var socket = _helper
                .Reflection.GetField<GalaxySocket>(galaxyServer, "server")
                .GetValue();
            if (socket == null)
            {
                return null;
            }
            return socket.Connected;
        }
        catch (Exception ex)
        {
            _monitor.Log($"IsGalaxyLobbyConnected probe threw: {ex.Message}", LogLevel.Trace);
            return null;
        }
    }

    /// <summary>
    /// Gates the DISRUPTIVE re-login (<see cref="BeginGalaxyReSignIn"/> — SignOut + rebuild the lobby)
    /// on <see cref="IsGalaxyLobbyConnected"/>. This is only the rebuild half; the Steam-lobby re-stamp
    /// runs unconditionally on every reconnect (<c>CreateSteamLobbyViaHttpAsync</c> →
    /// <c>_pendingGalaxyLobbyUpdate</c> → <see cref="UpdateGalaxyLobbyWithSteamLobbyId"/>), so the
    /// pointer is always fixed regardless of this gate.
    /// <list type="bullet">
    /// <item><c>false</c> → lobby dead (Galaxy's own auto-recreate hasn't restored it): re-login.</item>
    /// <item><c>true</c> → SKIP: a Steam-CM flap or auto-recreate already rebuilt the lobby; a rebuild
    ///   would only sever connected clients (re-login drops live peers).</item>
    /// <item><c>null</c> → treated as dead; can't occur on a healthy flap (reads <c>true</c>).</item>
    /// </list>
    /// Shared by the reconnect path and the test endpoint so they can't diverge. Game thread only.
    /// </summary>
    private static void TryBeginGalaxyReSignInGated(string trigger)
    {
        var connected = IsGalaxyLobbyConnected();
        if (connected == true)
        {
            // Galaxy lobby is alive — almost certainly a Steam-CM-only flap. Re-login here would kick
            // connected players for no benefit, so skip it.
            _monitor.Log(
                $"Galaxy lobby still connected on {trigger}; skipping re-login (would sever connected clients)",
                LogLevel.Info
            );
            Diagnostics.ModEventLog.Emit(
                "auth_galaxy_relogin_skipped",
                new { trigger, reason = "galaxy_lobby_connected" }
            );
            return;
        }

        _monitor.Log(
            $"Galaxy lobby not connected on {trigger} (connected={connected?.ToString() ?? "unknown"}); re-establishing Galaxy auth",
            LogLevel.Info
        );
        Diagnostics.ModEventLog.Emit(
            "auth_galaxy_relogin_attempt",
            new { trigger, galaxyConnected = connected }
        );
        BeginGalaxyReSignIn();
    }

    #region Invite-code mirror (single writer) + recovery supervisor

    /// <summary>
    /// The SOLE writer of <see cref="_inviteCode"/> and the invite-code file. Mirrors the live
    /// Galaxy lobby's code (<c>Game1.server?.getInviteCode()</c> — a local native read, game thread
    /// only). When the code is null it withdraws; when it changed it updates the mirror + file, prints
    /// the banner once, and emits the transition event. Idempotent when unchanged, so callers may fire
    /// it freely at lobby-lifecycle transitions.
    /// </summary>
    /// <param name="liveCode">Pre-read live code. The <c>GalaxySocket.GetInviteCode</c> postfix MUST
    /// pass its <c>__result</c> here (with <paramref name="codeProvided"/> true) — re-reading
    /// <c>getInviteCode()</c> from inside that postfix would recurse. All other sites omit it.</param>
    /// <param name="codeProvided">True when <paramref name="liveCode"/> is authoritative.</param>
    private static void SetInviteCodeFromLiveLobby(
        string liveCode = null,
        bool codeProvided = false
    )
    {
        if (!_galaxyInitComplete)
        {
            return;
        }

        var code = codeProvided ? liveCode : Game1.server?.getInviteCode();
        if (string.IsNullOrEmpty(code))
        {
            WithdrawInviteCode("no_lobby");
            return;
        }

        if (code == _inviteCode)
        {
            return; // unchanged — no file/banner/event churn
        }

        _inviteCode = code;

        // A non-null code means the Galaxy lobby is up. Set the reported state here (not only from the
        // supervisor's next 5s eval) so /status never shows a code with a down lobby at boot. The
        // supervisor still owns the recovering/down transitions (code null → it decides).
        _galaxyLobbyState = GalaxyLobbyState.Connected;

        InviteCodeFile.Write(InviteCodes.Joinable, _monitor);

        // Idempotent: the banner prints the invite line at most once (see ServerBanner).
        ServerBanner.Print(_monitor, _helper);

        Diagnostics.ModEventLog.Emit(
            "invite_code_available",
            new { prefix = code.Substring(0, 1), length = code.Length }
        );
    }

    /// <summary>Withdraws the invite code (mirror + file). No-op if already withdrawn. Game thread only.</summary>
    private static void WithdrawInviteCode(string reason)
    {
        if (_inviteCode == null)
        {
            return;
        }
        _inviteCode = null;
        InviteCodeFile.Delete(_monitor);
        Diagnostics.ModEventLog.Emit("invite_code_withdrawn", new { reason });
    }

    /// <summary>
    /// Marks the lobby as recovering. Shared by both recovery triggers (the wall-clock supervisor and
    /// the Steam-reconnect re-login) so the state, flag, backoff reset and event are written once.
    /// Idempotent; returns true only on the transition into recovery so the caller can arm its timers.
    /// </summary>
    private static bool EnterRecovering()
    {
        _galaxyLobbyState = GalaxyLobbyState.Recovering;
        if (_galaxyRecovering)
        {
            return false;
        }
        _galaxyRecovering = true;
        _reloginBackoffSeconds = SupervisorInitialBackoffSeconds;
        Diagnostics.ModEventLog.Emit("galaxy_lobby_recovering");
        return true;
    }

    /// <summary>
    /// Independent Galaxy recovery supervisor + degraded-only invite-code safety net, evaluated on a
    /// shared ~5s wall-clock gate (TPS-independent) from the game-thread pump. Acts ONLY when the lobby
    /// is known to be down (<see cref="IsGalaxyLobbyConnected"/> == <c>false</c>: the GalaxyNetServer and
    /// its socket are present but <c>lobby == null</c>). A <c>null</c> reading (no server/socket: boot,
    /// reload teardown, or a re-login already in flight) is deliberately NOT actionable — that is the
    /// arming guard, and it is why this never fights vanilla recovery or a reload.
    /// </summary>
    private static void PumpGalaxyRecovery()
    {
        // Only supervise a hosted world. During a reload/new-game teardown Game1.server is gone but the
        // recovering flag persists (it resets only on process exit), so without this the
        // missing-server-while-recovering branch would re-login into the new world's server creation.
        // A lobby that enters during load is still mirrored by the GetInviteCode postfix. The teardown
        // itself (ExitToTitle stops the Galaxy server and nulls Game1.server) fires no GetInviteCode,
        // so withdraw the dead code here: nothing else would until the new lobby enters.
        if (!Context.IsWorldReady)
        {
            if (Game1.server == null && _inviteCode != null)
            {
                WithdrawInviteCode("no_lobby");
                _galaxyLobbyState = GalaxyLobbyState.Down;
            }
            return;
        }

        var now = DateTime.UtcNow;
        if (now - _lastRecoveryEvalUtc < RecoveryEvalInterval)
        {
            return;
        }
        _lastRecoveryEvalUtc = now;

        var connected = IsGalaxyLobbyConnected();

        if (connected == true)
        {
            if (_galaxyRecovering)
            {
                // recovering -> connected: vanilla recreate or a re-login restored the lobby.
                _galaxyRecovering = false;
                _reloginBackoffSeconds = SupervisorInitialBackoffSeconds;
                SetInviteCodeFromLiveLobby(); // reconcile any enter-event the recovery missed
                Diagnostics.ModEventLog.Emit("galaxy_lobby_recovered");
            }
            else if (_inviteCode == null)
            {
                // Lobby is up but nothing mirrored a code yet (a missed enter-event). Reconcile once;
                // self-limits — once the mirror is non-null this branch stops firing (no per-tick work).
                SetInviteCodeFromLiveLobby();
            }
            _galaxyLobbyState = GalaxyLobbyState.Connected;
            return;
        }

        // connected == null means no GalaxyNetServer/socket. If we are NOT already recovering, this is
        // a boot / reload teardown window — not actionable (this null-vs-recovering split is the arming
        // guard that keeps the supervisor from firing into a reload). If we ARE already recovering, the
        // server object went missing mid-recovery (a timed-out re-login removed it); keep escalating so
        // we never get stuck transport-less.
        if (connected == null && !_galaxyRecovering)
        {
            return;
        }

        // Lobby down: either the GalaxyNetServer is present with lobby == null (connected == false), or
        // it went missing mid-recovery (connected == null && already recovering).
        SetInviteCodeFromLiveLobby(); // degraded safety net: withdraws the now-dead code

        if (EnterRecovering())
        {
            // Let vanilla's own ~20s recreate timer try first before escalating to a re-login.
            _nextReloginAttemptUtc = now + SupervisorGraceWindow;
        }

        // Don't escalate (or grow backoff) while a re-login is already in flight: BeginGalaxyReSignIn
        // would no-op on its own in-flight guard, but bumping the backoff on every 5s eval during a
        // logon-wait would inflate it to the cap within a single attempt and over-delay the next real
        // one. Backoff must count attempts, not evals. (After a SignInSteam throw all three flags are
        // clear, so the supervisor still re-drives.)
        var reloginInProgress =
            _galaxyReSignInInFlight || _pendingGalaxyReSignIn || _galaxyAwaitingReLogon;

        if (now >= _nextReloginAttemptUtc && !reloginInProgress)
        {
            // Gated entry point — SKIPs if the lobby is actually connected, so it can never sever
            // live clients.
            TryBeginGalaxyReSignInGated("supervisor");

            // Back off harder once auth is known permanently dead: surface + slow, don't
            // tight-loop, but keep checking so an operator's re-setup is picked up.
            var cap =
                _authReadiness == AuthReadiness.Unavailable
                    ? SupervisorAuthBlockedBackoffSeconds
                    : SupervisorMaxBackoffSeconds;
            _nextReloginAttemptUtc = now + TimeSpan.FromSeconds(_reloginBackoffSeconds);
            _reloginBackoffSeconds = Math.Min(_reloginBackoffSeconds * 2, cap);
        }
    }

    #endregion

    #region Lobby session (both builds)

    /// <summary>
    /// Updates the Galaxy lobby with the Steam lobby ID so vanilla clients can find it.
    /// </summary>
    private static void UpdateGalaxyLobbyWithSteamLobbyId()
    {
        // Owns only the Steam-relay stamp / _steamLobbyPublished (steamRelayReady). The invite code is
        // mirrored by SetInviteCodeFromLiveLobby at lobby-lifecycle transitions and does not change when
        // the stamp lands (it derives from the lobby id, not lobby data), so no live getInviteCode()
        // read here: this runs inside the GetInviteCode postfix's call chain and would recurse.
        _steamLobbyPublished = false;
        if (_steamLobbyId == 0)
        {
            _monitor.Log("Cannot update Galaxy lobby: Steam lobby ID not set", LogLevel.Warn);
            return;
        }

        try
        {
            var (_, galaxyServer) = GetGalaxyServer();
            if (galaxyServer == null)
            {
                _monitor.Log("Could not find GalaxyNetServer to update lobby data", LogLevel.Warn);
                return;
            }
            // Set the SteamLobbyId in Galaxy lobby metadata — this is what vanilla SteamNetClient
            // reads to join the Steam lobby. setLobbyData surfaces no completion callback here,
            // so "published" is optimistic by one SDK propagation hop — the best local signal
            // available; a client racing that hop just retries the S-code join a moment later.
            galaxyServer.setLobbyData("SteamLobbyId", _steamLobbyId.ToString());
            _steamLobbyPublished = true;
            _monitor.Log($"Galaxy lobby updated with SteamLobbyId: {_steamLobbyId}", LogLevel.Info);
        }
        catch (Exception ex)
        {
            _monitor.Log($"Failed to update Galaxy lobby: {ex.Message}", LogLevel.Error);
            _monitor.Log(ex.ToString(), LogLevel.Debug);
        }
    }

    // GOG only: runs on every game update.
    private static void GalaxyHelperUpdate_Postfix(GalaxyHelper __instance)
    {
        if (!__instance.active)
        {
            return;
        }

        _galaxyInitComplete = true;
        PumpGogSession(__instance);
        ConsumePendingGalaxyReSignIn();
        PumpGalaxyReLogonWait(null);
        PumpGalaxyRecovery();
    }

    // The game only tries to sign in once. This tries again and opens the lobby if it is missing.
    private static void PumpGogSession(GalaxyHelper galaxyHelper)
    {
        var now = DateTime.UtcNow;
        if (now < _nextGogSessionEvalUtc)
        {
            return;
        }
        _nextGogSessionEvalUtc = now + RecoveryEvalInterval;

        if (_pendingGalaxyReSignIn || _galaxyAwaitingReLogon)
        {
            return;
        }

        if (galaxyHelper.Networking != null)
        {
            if (
                Context.IsWorldReady
                && Game1.server != null
                && GetGalaxyServer().galaxyServer == null
            )
            {
                TryLateAddGalaxyServer();
            }
            return;
        }

        _nextGogSignInUtc ??= now + GogSignInRetryInterval;
        if (now >= _nextGogSignInUtc)
        {
            _monitor.Log(
                "Not signed in to GOG Galaxy, retrying. Run gog-doctor in the server container to find out why.",
                LogLevel.Warn
            );
            _nextGogSignInUtc = now + GogSignInRetryInterval;
            BeginGalaxyReSignIn();
        }
    }

    /// <summary>
    /// Game-thread half of the reconnect recovery: runs a deferred Galaxy re-sign-in once the
    /// off-thread ticket fetch (<see cref="BeginGalaxyReSignIn"/>) has armed
    /// <see cref="_pendingGalaxyReSignIn"/>. <c>SignInSteam</c> is not thread-safe, so it must run
    /// here. Arms <see cref="_galaxyAwaitingReLogon"/> for <see cref="PumpGalaxyReLogonWait"/> to
    /// finish once the login logs on. Called per tick from <c>SteamHelperUpdate_Prefix</c>.
    /// </summary>
    private static void ConsumePendingGalaxyReSignIn()
    {
        if (!_pendingGalaxyReSignIn)
        {
            return;
        }
        _pendingGalaxyReSignIn = false;

        // Re-check the gate here, not only at attempt start: the ticket fetch takes seconds, and
        // vanilla's own recreate timer can bring a live lobby back meanwhile. Removing that server
        // below would sever the clients that just rejoined it.
        if (IsGalaxyLobbyConnected() == true)
        {
            _pendingReSignInTicket = null;
            _monitor.Log(
                "Galaxy lobby reconnected while the re-login ticket was fetched; dropping the re-login",
                LogLevel.Info
            );
            Diagnostics.ModEventLog.Emit(
                "auth_galaxy_relogin_skipped",
                new { trigger = "consume", reason = "galaxy_lobby_connected" }
            );
            return;
        }

        try
        {
            // Remove the dead server first: its per-tick receiveMessages() would keep
            // hitting the SDK while signed out and throw at ERROR (poisons tests).
            TryRemoveGalaxyServer();

            // Mark recovery in progress for BOTH triggers (reconnect path and supervisor). This (a)
            // makes /status report galaxyLobbyState="recovering" instead of a stale "connected" while the
            // code is withdrawn, and (b) — critically — arms the supervisor's null-branch, so if
            // SignInSteam below throws after the server was removed, the supervisor still re-drives the
            // re-login instead of treating the missing server as a not-actionable boot/reload window.
            EnterRecovering();

            // Hold off the supervisor's next escalation by at least the grace window while THIS re-login
            // settles. Without this, a reconnect-triggered re-login (which never set _nextReloginAttemptUtc)
            // would let a supervisor eval fire during the brief window after logon succeeds but before the
            // re-created lobby enters (IsGalaxyLobbyConnected == false there), tearing down the recovering
            // server and thrashing. Max, so a supervisor path's longer backoff is never shortened.
            var settleUntil = DateTime.UtcNow + SupervisorGraceWindow;
            if (settleUntil > _nextReloginAttemptUtc)
            {
                _nextReloginAttemptUtc = settleUntil;
            }

            // SignOut before SignInSteam: the SDK still reports SignedIn()==true after the
            // outage (never saw connectivity drop), so a bare SignInSteam throws "already signed
            // in". Own try so a SignOut throw doesn't skip the sign-in.
            try
            {
                GalaxyInstance.User().SignOut();
            }
            catch (Exception ex)
            {
                _monitor.Log($"Galaxy SignOut (recovery) failed: {ex.Message}", LogLevel.Trace);
            }

            if (Env.IsGog)
            {
                GalaxyInstance.User().SignInGalaxy(requireOnline: true);
            }
            else
            {
                GalaxyInstance
                    .User()
                    .SignInSteam(_pendingReSignInTicket, _pendingReSignInTicketLength, ServerName);
            }
            _monitor.Log("Galaxy re-sign-in submitted (reconnect recovery)", LogLevel.Info);
            // The sign-in is async — wait for logon (PumpGalaxyReLogonWait) before re-creating the
            // server (too early throws "not logged on").
            _galaxyAwaitingReLogon = true;
            _galaxyReLogonDeadlineUtc = DateTime.UtcNow + GalaxyReLogonTimeout;
        }
        catch (Exception ex)
        {
            // The next Steam reconnect (or a manual trigger) re-attempts. Trace, not Error
            // (test poison / recoverable).
            _monitor.Log($"Galaxy sign-in (recovery) failed: {ex.Message}", LogLevel.Trace);
        }
        finally
        {
            _pendingReSignInTicket = null;
        }
    }

    /// <summary>
    /// Game-thread half of the reconnect recovery: once the re-sign-in started by
    /// <see cref="ConsumePendingGalaxyReSignIn"/> logs on, re-creates the GalaxyNetServer and
    /// re-stamps the Steam lobby id. Polling <c>IsLoggedOn()</c> works because a FRESH login flips it
    /// true (it was only stale during the outage, with no fresh login) — the SDK gives no callback for
    /// this. Gives up after <see cref="GalaxyReLogonTimeout"/>. Called per tick from
    /// <c>SteamHelperUpdate_Prefix</c> or <see cref="GalaxyHelperUpdate_Postfix"/>.
    /// </summary>
    private static void PumpGalaxyReLogonWait(SDKHelper steamHelper)
    {
        if (!_galaxyAwaitingReLogon)
        {
            return;
        }

        bool loggedOn = false;
        try
        {
            loggedOn = GalaxyInstance.User().IsLoggedOn();
        }
        catch (Exception ex)
        {
            _monitor.Log(
                $"IsLoggedOn() probe threw during re-login wait: {ex.Message}",
                LogLevel.Trace
            );
        }

        if (loggedOn)
        {
            _galaxyAwaitingReLogon = false;
            _monitor.Log("Galaxy re-login logged on; re-stamping lobby", LogLevel.Info);
            // Must re-set GalaxyConnected before re-creating: vanilla CreateServer returns
            // null when it's false (onLost cleared it; the re-login's onStateChange that
            // would set it is blocked by its Networking!=null early-return).
            if (steamHelper != null)
            {
                MarkSteamHelperGalaxyConnected(steamHelper);
            }
            TryLateAddGalaxyServer();
            if (_steamLobbyId != 0)
            {
                UpdateGalaxyLobbyWithSteamLobbyId();
            }
            Diagnostics.ModEventLog.Emit("auth_galaxy_recovered");
        }
        else if (DateTime.UtcNow >= _galaxyReLogonDeadlineUtc)
        {
            // Gave up — re-login never logged on. ConsumePendingGalaxyReSignIn removed the
            // GalaxyNetServer, so best-effort re-add one now: a present-but-disconnected
            // server lets vanilla's own recreate timer run, and — even if the re-add fails because
            // Galaxy isn't connected — the supervisor keeps escalating (it treats a missing server
            // during an active recovery as still-down, not as a no-op). Warn (not Error) — test poison.
            _galaxyAwaitingReLogon = false;
            TryLateAddGalaxyServer();
            _monitor.Log(
                "Galaxy re-login did not log on within timeout; supervisor will retry on backoff",
                LogLevel.Warn
            );
        }
    }

    /// <summary>
    /// Fetches the app ticket off-thread (blocking sidecar HTTP, up to 30s), then sets
    /// <see cref="_pendingGalaxyReSignIn"/> so the game thread runs the non-thread-safe
    /// <c>SignInSteam</c>. Mirrors <c>CreateSteamLobbyViaHttpAsync</c>. No-op if a fetch is
    /// already in flight; a fetch failure (sidecar still down) is Trace — the next reconnect retries.
    /// </summary>
    private static void BeginGalaxyReSignIn()
    {
        // _galaxyAwaitingReLogon is in the guard too: a second Steam reconnect that lands while a
        // prior re-login is still waiting for IsLoggedOn() must not re-run SignOut+SignInSteam (a
        // real second outage routes through OnSteamServersLost first, which clears all three flags).
        if (_galaxyReSignInInFlight || _pendingGalaxyReSignIn || _galaxyAwaitingReLogon)
        {
            return;
        }
        if (Env.IsGog)
        {
            // Comet already has the login.
            _pendingGalaxyReSignIn = true;
            return;
        }
        var fetcher = _steamAppTicketFetcher;
        if (fetcher == null)
        {
            return;
        }

        _galaxyReSignInInFlight = true;
        var generation = _steamSessionGeneration;
        Task.Run(() =>
        {
            try
            {
                var ticket = Convert.FromBase64String(fetcher.GetTicket().Ticket);
                if (generation != _steamSessionGeneration)
                {
                    // Session was torn down while we fetched — drop this ticket.
                    return;
                }
                _pendingReSignInTicket = ticket;
                _pendingReSignInTicketLength = Convert.ToUInt32(ticket.Length);
                _pendingGalaxyReSignIn = true;
            }
            catch (Exception ex)
            {
                // Expected while the sidecar is unreachable (the outage). Next poll retries.
                _monitor.Log(
                    $"Galaxy re-sign-in ticket fetch failed: {ex.Message}",
                    LogLevel.Trace
                );
            }
            finally
            {
                _galaxyReSignInInFlight = false;
            }
        });
    }

    /// <summary>
    /// TEST-ONLY (/test/galaxy_relogin): runs the real gate <see cref="TryBeginGalaxyReSignInGated"/>
    /// on demand with no outage, so the E2E flap test sees the gate SKIP on a healthy lobby (and the
    /// connected client survive). Returns false if Galaxy isn't initialized.
    /// </summary>
    public static bool TriggerGalaxyReSignInForTest()
    {
        if (!_galaxyInitComplete)
        {
            return false;
        }
        TryBeginGalaxyReSignInGated("test");
        return true;
    }

    /// <summary>
    /// Postfix on GetInviteCode: keeps the raw Galaxy code that every displayed form derives from.
    /// Also updates the Galaxy lobby with Steam lobby ID if available.
    /// </summary>
    /// <summary>
    /// Downgrades Galaxy lobby creation failure from ERROR to WARN.
    /// The original logs Game1.log.Error which triggers test error detection
    /// and pollutes production logs when Galaxy matchmaking is unavailable.
    /// OnLobbyCreateFailed() still runs for retry logic.
    /// </summary>
    private static bool GalaxySocket_OnLobbyCreated_Prefix(
        GalaxySocket __instance,
        GalaxyID lobbyID,
        LobbyCreateResult result
    )
    {
        if (result == LobbyCreateResult.LOBBY_CREATE_RESULT_ERROR)
        {
            _monitor.Log("Failed to create Galaxy lobby (matchmaking unavailable).", LogLevel.Warn);
            AccessTools
                .Method(typeof(GalaxySocket), "OnLobbyCreateFailed")
                ?.Invoke(__instance, null);
            return false; // Skip original (which logs at ERROR)
        }

        return true; // Success path: let original handle it
    }

    private static void GalaxySocket_GetInviteCode_Postfix(string __result)
    {
        if (string.IsNullOrEmpty(__result))
        {
            return;
        }

        try
        {
            _monitor.Log($"Galaxy invite code generated: {__result}", LogLevel.Debug);

            // Route through the single writer. Pass __result (do NOT re-read getInviteCode from inside
            // this postfix — that would recurse). This is the primary event hook: vanilla calls
            // GetInviteCode on every lobby-enter.
            SetInviteCodeFromLiveLobby(__result, codeProvided: true);

            // If Steam lobby was already created, (re-)stamp the relay. This does not touch the code.
            if (_steamLobbyId != 0)
            {
                _monitor.Log(
                    "Steam lobby already exists, updating Galaxy lobby now...",
                    LogLevel.Debug
                );
                UpdateGalaxyLobbyWithSteamLobbyId();
            }
        }
        catch (Exception ex)
        {
            // Warn, not Error: a capture failure is recoverable (the safety net / next event reconciles)
            // and Error is server-side test poison.
            _monitor.Log($"Failed to capture invite code: {ex.Message}", LogLevel.Warn);
            _monitor.Log(ex.ToString(), LogLevel.Debug);
        }
    }

    #endregion
}
