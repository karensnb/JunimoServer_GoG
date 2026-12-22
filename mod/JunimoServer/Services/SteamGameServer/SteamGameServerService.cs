using HarmonyLib;
using JunimoServer.Util;
using StardewModdingAPI;

namespace JunimoServer.Services.SteamGameServer;

// Steam connection. Does nothing in the GOG version.
public partial class SteamGameServerService : ModService
{
    private static IMonitor _monitor;

    private static bool _initialized = false;

    /// <summary>
    /// Whether Steam GameServer is initialized and connected to Steam.
    /// </summary>
    public static bool IsInitialized => _initialized;

    // Live Steam-session state (distinct from IsInitialized, which stays true across a session drop).
    // Surfaced on /status and /health as steamSessionState. Written on the Steam callback thread.
    private static volatile SteamSessionState _steamSession = SteamSessionState.Lost;

    /// <summary>The live Steam GameServer session state (up vs lost). Null on the GOG version.</summary>
    public static SteamSessionState? SteamSession => Env.IsGog ? null : _steamSession;

    // Steam ID of the server, or 0 when there is none.
    public static ulong ServerSteamId64 { get; private set; }

    public SteamGameServerService(Harmony harmony, IMonitor monitor, IModHelper helper)
    {
        _monitor = monitor;

        if (Env.IsGog)
        {
            _monitor.Log("GOG build: Steam GameServer disabled", LogLevel.Info);
            return;
        }

        _monitor.Log("Steam GameServer mode enabled - initializing SDR support", LogLevel.Info);
        StartSteamSession(helper);
    }

    // Steam only.
    partial void StartSteamSession(IModHelper helper);
}
