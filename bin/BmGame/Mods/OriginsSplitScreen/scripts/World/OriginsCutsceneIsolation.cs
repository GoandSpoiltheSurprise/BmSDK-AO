using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using Etkramer.SplitScreen.Rendering;

namespace Etkramer.SplitScreen.World;

[Script]
public sealed class OriginsCutsceneIsolation : Script
{
    private readonly record struct HiddenPlayer(nint Controller, nint Pawn, bool WasHidden);

    private static readonly Dictionary<int, HiddenPlayer> s_hiddenPlayers = [];
    private static nint s_primary;
    private static nint s_world;
    private static long s_nextUpdate;
    private static long s_resumeAt;
    private static int s_blendOutMs;

    internal static bool IsActive => s_primary != 0;

    [Redirect(typeof(RSeqAct_CinematicMode), nameof(RSeqAct_CinematicMode.ApplyPlayableCharPropertiesToCinematicArchetype))]
    private static void ApplyCinematicCharacter(RSeqAct_CinematicMode self)
    {
        var players = Game.GetEngine().GamePlayers;
        var primary = players.FirstOrDefault(player => player.ControllerId == 0)?.Actor;
        if (players.Count < 2 || primary is not { IsValid: true })
        {
            self.ApplyPlayableCharPropertiesToCinematicArchetype();
            return;
        }

        // The original walks every controller linked to "Target" and copies
        // its playable character onto the cinematic archetype. Give that copy
        // operation a private link, including when Kismet uses All Players.
        var links = self.VariableLinks;
        var targetIndex = -1;
        for (var index = 0; index < links.Count; index++)
        {
            var link = links[index];
            if (link.LinkDesc.ToString() == "Target" && link.LinkedVariables.Count > 0)
            {
                targetIndex = index;
                break;
            }
        }

        if (targetIndex < 0)
        {
            self.ApplyPlayableCharPropertiesToCinematicArchetype();
            return;
        }

        using var primaryOnly = new TArray<SequenceVariable>(1);
        primaryOnly.Add(new SeqVar_Object(self) { ObjValue = primary });
        var originalLink = links[targetIndex];
        var cinematicLink = originalLink;
        cinematicLink.LinkedVariables = primaryOnly;
        links[targetIndex] = cinematicLink;
        try
        {
            self.ApplyPlayableCharPropertiesToCinematicArchetype();
            Debug.LogToHost("Origins cutscene: cinematic character copied from P1 only.");
        }
        finally
        {
            links[targetIndex] = originalLink;
        }
    }

    [Redirect(typeof(RPlayerControllerBase), nameof(RPlayerControllerBase.OnCinematicMode))]
    private static void OnCinematicMode(RPlayerControllerBase self, RSeqAct_CinematicMode action)
    {
        var local = self.Player as LocalPlayer;
        if (local is null || !IsStoryCutscene(action))
        {
            self.OnCinematicMode(action);
            return;
        }

        // Only the primary controller should enter the authored camera and
        // animation state. Secondaries keep their own possessions and cameras.
        if (local.ControllerId != 0)
        {
            return;
        }

        self.OnCinematicMode(action);
        if (self.bCinematicMode && self.ActiveCinematicMode?.Ptr == action.Ptr && self.WorldInfo is { } world)
        {
            if (IsActive && (s_primary != self.Ptr || s_world != world.Ptr))
            {
                ClearState();
            }
            var starting = !IsActive;
            s_primary = self.Ptr;
            s_world = world.Ptr;
            s_nextUpdate = 0;
            s_resumeAt = 0;
            s_blendOutMs = (int)(Math.Clamp(action.CameraBlendOutTime, 0f, 5f) * 1000f);
            HideSecondaries(Game.GetEngine().GamePlayers);
            if (starting)
            {
                SplitScreen.RefreshCutsceneLayout();
                Debug.LogToHost($"Origins cutscene: using P1's view, isolated {s_hiddenPlayers.Count} secondary player(s).");
            }
        }
    }

    // Some sequences drive their camera through Matinee instead of this node.
    // A node that locks both movement and look can also gate that sequence.
    private static bool IsStoryCutscene(RSeqAct_CinematicMode? action) =>
        action is not null
        && (action.Camera is not null || action.bHidePlayer || (action.bDisableMoveInput && action.bDisableLookInput));

    public override void OnTick()
    {
        var now = Environment.TickCount64;
        if (!IsActive || now < s_nextUpdate)
        {
            return;
        }
        s_nextUpdate = now + 100;

        var players = Game.GetEngine().GamePlayers;
        var primary = players.FirstOrDefault(player => player.ControllerId == 0)?.Actor;
        if (!IsSameWorld(primary))
        {
            // Travel can invalidate the old pawns before a callback arrives.
            ClearState();
            SplitScreenHUD.RequestMaintenance(invalidateViewports: true);
            return;
        }

        if (primary is not RPlayerControllerBase storyController
            || !storyController.bCinematicMode
            || !IsStoryCutscene(storyController.ActiveCinematicMode))
        {
            // Keep the other pawns out of the shot as the camera blends back.
            if (s_resumeAt == 0)
            {
                s_resumeAt = now + s_blendOutMs;
            }
            if (now >= s_resumeAt)
            {
                Restore(players);
                return;
            }
        }

        HideSecondaries(players);
    }

    public override void OnEnterMenu() => ClearState();

    public override void OnUnload()
    {
        if (IsActive)
        {
            var players = Game.GetEngine().GamePlayers;
            if (IsSameWorld(players.FirstOrDefault(player => player.ControllerId == 0)?.Actor))
            {
                Restore(players);
            }
            else
            {
                ClearState();
            }
        }
    }

    private static bool IsSameWorld(PlayerController? primary) =>
        primary is { IsValid: true } && primary.Ptr == s_primary && primary.WorldInfo?.Ptr == s_world;

    private static void HideSecondaries(IList<LocalPlayer> players)
    {
        foreach (var player in players)
        {
            if (player.ControllerId == 0 || SplitScreen.IsParked(player)
                || player.Actor is not { IsValid: true } controller)
            {
                continue;
            }

            var pawn = SplitScreen.GetLivePawnActor(controller);
            s_hiddenPlayers.TryGetValue(player.ControllerId, out var saved);
            if (saved.Controller != controller.Ptr)
            {
                controller.IgnoreMoveInput(true);
                controller.IgnoreLookInput(true);
                saved = new(controller.Ptr, 0, false);
            }
            if (pawn is not null)
            {
                if (saved.Pawn != pawn.Ptr)
                {
                    saved = new(controller.Ptr, pawn.Ptr, pawn.bHidden);
                }
                if (!pawn.bHidden)
                {
                    pawn.SetHidden(true);
                    pawn.bHidden = true;
                }
            }
            s_hiddenPlayers[player.ControllerId] = saved;
        }
    }

    private static void Restore(IList<LocalPlayer> players)
    {
        foreach (var player in players)
        {
            if (!s_hiddenPlayers.TryGetValue(player.ControllerId, out var saved)
                || player.Actor is not { IsValid: true } controller || controller.Ptr != saved.Controller)
            {
                continue;
            }

            controller.IgnoreMoveInput(false);
            controller.IgnoreLookInput(false);
            if (SplitScreen.IsParked(player))
            {
                continue;
            }
            if (SplitScreen.GetLivePawnActor(controller) is { } pawn && pawn.Ptr == saved.Pawn)
            {
                pawn.SetHidden(saved.WasHidden);
                pawn.bHidden = saved.WasHidden;
            }
            SplitScreenHUD.RestoreParkedHud(controller);
        }
        ClearState();
        SplitScreen.RefreshCutsceneLayout();
        Debug.LogToHost("Origins cutscene: restored the co-op views and controls.");
    }

    private static void ClearState()
    {
        s_primary = 0;
        s_world = 0;
        s_resumeAt = 0;
        s_hiddenPlayers.Clear();
    }
}
