using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class OriginsCoopEnemyDetection : Script
{
    private static long s_traceUntil;
    private static long s_nextTrace;
    private static bool s_routeVisibleAlerts;

    public override void Main() => ReadOptions();

    public override void OnKeyDown(Keys key)
    {
        if (key != Keys.F11) return;

        ReadOptions();
        s_traceUntil = Environment.TickCount64 + 20000;
        s_nextTrace = 0;
        Debug.LogToHost("OriginsCoopDetection: tracing thug alert selection for 20 seconds.");
    }

    private void ReadOptions()
    {
        s_routeVisibleAlerts = Mod.Config.TryGetValue("options", out var options)
            && options is TomlTable table
            && table.TryGetValue("coop_visible_enemy_alerts", out var enabled)
            && enabled is true;
    }

    [Redirect(typeof(RBMAIController), nameof(RBMAIController.FindAlertForPlayer))]
    private static AlertInstance? FindAlertForPlayerRedirect(RBMAIController self)
    {
        var originalAlert = self.FindAlertForPlayer();
        var now = Environment.TickCount64;
        var trace = now < s_traceUntil && now >= s_nextTrace;
        if ((!s_routeVisibleAlerts && !trace) || self.PawnVillain is not RPawnVillainThug)
        {
            return originalAlert;
        }

        var players = Game.GetEngine().GamePlayers;
        if (players.Count < 2) return originalAlert;

        var best = originalAlert;
        var isOriginalVisible = IsVisualContact(originalAlert) && FindLocalSlot(players, originalAlert!) >= 0;
        if (!isOriginalVisible)
        {
            foreach (var alert in self.CurrentAlert)
            {
                if (!IsVisualContact(alert) || FindLocalSlot(players, alert) < 0) continue;
                if (best?.Ptr == originalAlert?.Ptr || best is null || alert.SightLevel > best.SightLevel)
                {
                    best = alert;
                }
            }
        }

        var selected = s_routeVisibleAlerts ? best : originalAlert;
        if (trace)
        {
            s_nextTrace = now + 500;
            Debug.LogToHost(
                $"OriginsCoopDetection: thug=0x{self.Ptr:X}; native={Describe(players, originalAlert)}; "
                    + $"visible={Describe(players, best)}; selected={Describe(players, selected)}."
            );
        }

        return selected;
    }

    private static bool IsVisualContact(AlertInstance? alert) =>
        alert is { IsValid: true, bVisible: true, Type: AlertInstance.InterruptType.IN_Visual }
        && alert.StoredVisibility >= AlertInstance.VisibilityCategory.VISCat_Suspect;

    private static string Describe(TArray<LocalPlayer> players, AlertInstance? alert)
    {
        if (alert is null || !alert.IsValid) return "none";
        var slot = FindLocalSlot(players, alert);
        return $"slot={slot + 1}, {alert.Type}, visible={alert.bVisible}, sight={alert.SightLevel:0.00}";
    }

    private static int FindLocalSlot(TArray<LocalPlayer> players, AlertInstance alert)
    {
        // Alternate pawn packages can be represented by a generic GameObject.
        // Compare object references without casting them to RPawnPlayer.
        const int alertInstigatorOffset = 44;
        const int controllerPawnOffset = 456;
        var instigator = MarshalUtil.ToManaged<nint>(alert.Ptr + alertInstigatorOffset);
        if (instigator == 0) return -1;
        foreach (var player in players)
        {
            if (player is null || SplitScreen.IsParked(player) || player.Actor is not { } controller)
            {
                continue;
            }

            if (MarshalUtil.ToManaged<nint>(controller.Ptr + controllerPawnOffset) == instigator)
            {
                return player.ControllerId;
            }
        }
        return -1;
    }
}
