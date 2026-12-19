using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.Rendering;

[Script]
public sealed class OriginsStoryBackScreen : Script
{
    [ThreadStatic]
    private static nint s_storyMenuReplicationInfo;

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.OpenLevelUpOrMap))]
    private static void OpenLevelUpOrMap(RPlayerController controller)
    {
        if (controller.Player is not LocalPlayer player
            || controller.WorldInfo is not { NetMode: WorldInfo.ENetMode.NM_Standalone }
            || controller.GetRGI() is not { GameMode: RGameInfo.EGameModes.EGM_Story }
            || controller.GetGRI() is not { IsValid: true } replicationInfo)
        {
            controller.OpenLevelUpOrMap();
            return;
        }

        var players = Game.GetEngine().GamePlayers;
        if (players.Count < 2)
        {
            controller.OpenLevelUpOrMap();
            return;
        }

        if (SplitScreen.IsParked(player))
        {
            return;
        }

        // The story save and WayneTech points are shared. Use Batman's native
        // menu owner for every active local player's request.
        if (player.ControllerId != 0)
        {
            foreach (var localPlayer in players)
            {
                if (localPlayer.ControllerId == 0 && localPlayer.Actor is RPlayerController { IsValid: true } primary)
                {
                    primary.OpenLevelUpOrMap();
                    break;
                }
            }
            return;
        }

        // Origins also reports multiplayer for an offline roster with more
        // than one PRI. The native menu command takes the multiplayer
        // challenge branch in that case and returns before opening any story
        // tab. Keep its other checks and let it open the normal story movie.
        var previousReplicationInfo = s_storyMenuReplicationInfo;
        s_storyMenuReplicationInfo = replicationInfo.Ptr;
        try
        {
            controller.OpenLevelUpOrMap();
        }
        finally
        {
            s_storyMenuReplicationInfo = previousReplicationInfo;
        }
    }

    [Redirect(typeof(RGameRI), nameof(RGameRI.IsMultiplayer))]
    private static bool IsMultiplayer(RGameRI replicationInfo) =>
        replicationInfo.Ptr != s_storyMenuReplicationInfo && replicationInfo.IsMultiplayer();
}
