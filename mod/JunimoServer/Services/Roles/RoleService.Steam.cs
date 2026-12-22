using JunimoServer.Services.SteamGameServer;

namespace JunimoServer.Services.Roles;

public partial class RoleService
{
    partial void SubscribeSteamFarmhands()
    {
        SteamGameServerNetServer.FarmhandAccepted += OnSteamFarmhandAccepted;
    }

    /// <summary>
    /// Called when a farmhand is accepted via Steam SDR (SteamGameServerNetServer), carrying the
    /// Steam ID directly so no reflection lookup is needed. PeerConnected also fires for SDR, but
    /// TryAutoPromoteAdmin returns early for an existing admin, so both paths running is safe.
    /// </summary>
    private void OnSteamFarmhandAccepted(long playerId, string steamId)
    {
        TryAutoPromoteAdmin(playerId, steamId);
    }
}
