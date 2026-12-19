using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using Etkramer.SplitScreen.Characters;

namespace Etkramer.SplitScreen.World;

// Shared co-op respawn for Origins ("when one person dies, everyone respawns").
//
// 1. Shared restart. Origins' RGameInfo.PlayerDied only calls GameOver once
//    every RPlayerController is dead (see RGameInfo.bSuspendAllDeadGameOver), so
//    in co-op the first death never reached the checkpoint reload. City's
//    SplitScreenDeathGuard closes the same gap by routing an extra player's death
//    into a game over. Here the vanilla PlayerDied always runs first (solo and
//    last-player deaths are unchanged); only when it did not start a game over
//    while another local player is alive is GameOver(…, PlayerDied=true) issued.
//
// 2. Character restore. A G join writes RGameRI.PlayerCharacters[slot] and
//    attaches the GetPlayerCharacterIndex component to the live RGameInfo
//    before CreatePlayer. A checkpoint retry replaces both objects, so every
//    P2-P4 respawned through slot 0 (the story character). Characters are
//    cached while the game over starts (world still live), and the same
//    preparation is re-run from the new RGameInfo's PreBeginPlay, which runs
//    after its GameRI exists and before any player logs in.
//
//    Nothing here polls the world from OnTick: Game.GetGameInfo() dereferences
//    a cached WorldInfo, and during the retry teardown that read hit freed
//    memory (uncatchable AccessViolation, 2026-11-27 23:02:29). The new world
//    is reached only through the redirect's own `self`.
//
// 3. Camera settle guard, restored from the 2026-08-17 "Respawn_With_ApprovedHUD"
//    build: SplitScreen.OnTick asks ShouldDeferCameraRebind before writing view
//    targets for a replaced controller/pawn pair.
[Script]
public class OriginsSharedRespawn : Script
{
    private const string LogPrefix = "OriginsSharedRespawn:";
    private const int LocalPlayerActorOffset = 48;
    private const int ControllerPawnOffset = 456;

    // Fallback fade used until a vanilla death game over has been observed.
    private const float DefaultGameOverFadeSeconds = 2f;

    // A second death during the fade of a game over that is already running
    // (the game over itself takes down the remaining players) must not start
    // another one.
    private static readonly TimeSpan DuplicateGameOverWindow = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan RespawnPawnSettleDelay = TimeSpan.FromSeconds(1);

    private static float s_observedGameOverFade = DefaultGameOverFadeSeconds;
    private static bool s_fadeObserved;
    private static bool s_gameOverDuringPlayerDied;
    private static nint s_gameOverGameInfo;
    private static DateTime s_gameOverAt = DateTime.MinValue;

    // Secondary slots (controller IDs 1-3) whose configured character must be
    // re-prepared on the next story RGameInfo.
    private static readonly SortedSet<int> s_restoreSlots = [];

    private static readonly Dictionary<nint, nint> KnownControllerForLocalPlayer = [];
    private static readonly Dictionary<nint, (nint Controller, nint Pawn, DateTime Since)> RespawnCandidates = [];

    private bool SharedRespawnEnabled =>
        Mod.Config.TryGetValue("options", out var options)
        && options is TomlTable table
        && table.TryGetValue("shared_respawn", out var value)
            ? value is not false
            : true;

    private static OriginsSharedRespawn? s_instance;

    public OriginsSharedRespawn()
    {
        s_instance ??= this;
    }

    public override void Main()
    {
        Debug.LogToHost(
            $"{LogPrefix} armed; any local-player death in co-op starts the shared checkpoint restart "
                + $"(enabled={s_instance?.SharedRespawnEnabled ?? true})."
        );
    }

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.PlayerDied))]
    private static void PlayerDiedRedirect(RGameInfo self, RPlayerController pc)
    {
        // Vanilla first, exactly once: it owns the death bookkeeping and the
        // all-players-dead game over that solo and last-player deaths rely on.
        s_gameOverDuringPlayerDied = false;
        self.PlayerDied(pc);

        try
        {
            var players = LocalPlayers();
            if (players.Count < 2 || s_instance is not { SharedRespawnEnabled: true })
            {
                return;
            }

            var index = ControllerIndex(players, pc?.Ptr ?? 0);
            var living = LivingOthers(players, pc?.Ptr ?? 0);
            Debug.LogToHost(
                $"{LogPrefix} P{index + 1} died; vanilla game over={(s_gameOverDuringPlayerDied ? "yes" : "no")}; "
                    + $"other living local players={living}; suspendAllDead={self.bSuspendAllDeadGameOver}."
            );

            if (s_gameOverDuringPlayerDied || IsGameOverPending(self))
            {
                return;
            }

            if (self.bSuspendAllDeadGameOver)
            {
                // A scripted sequence asked for no death game over (vanilla
                // honours this for the last player too). Leave it alone.
                Debug.LogToHost($"{LogPrefix} game over suspended by the level; not forcing a shared restart.");
                return;
            }

            var fade = s_observedGameOverFade;
            Debug.LogToHost(
                $"{LogPrefix} forcing shared game over for P{index + 1}'s death "
                    + $"(fade={fade:0.##}s{(s_fadeObserved ? ", observed" : ", default")})."
            );
            self.GameOver(fade, true);
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"{LogPrefix} shared restart skipped: {ex.GetType().Name}: {ex.Message}");
        }
    }

    [Redirect(typeof(RGameInfo), nameof(RGameInfo.GameOver))]
    private static void GameOverRedirect(RGameInfo self, float timeTillFade, bool playerDied)
    {
        var duplicate = false;
        var players = new List<LocalPlayer>();
        try
        {
            if (playerDied)
            {
                s_gameOverDuringPlayerDied = true;
                if (!s_fadeObserved && timeTillFade > 0f)
                {
                    s_observedGameOverFade = timeTillFade;
                    s_fadeObserved = true;
                }

                players = LocalPlayers();
                duplicate = players.Count >= 2 && IsGameOverPending(self);
            }

            Debug.LogToHost(
                $"{LogPrefix} GameInfo.GameOver(fade={timeTillFade:0.##}, playerDied={playerDied})"
                    + (duplicate ? " ignored: shared game over already fading." : ".")
            );
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"{LogPrefix} GameOver bookkeeping failed: {ex.GetType().Name}: {ex.Message}");
        }

        if (duplicate)
        {
            return;
        }

        if (playerDied)
        {
            s_gameOverGameInfo = self.Ptr;
            s_gameOverAt = DateTime.UtcNow;
            if (players.Count >= 2)
            {
                CacheConfiguredCharacters(players);
            }
        }

        self.GameOver(timeTillFade, playerDied);
    }

    // The new world's RGameInfo, after its GameRI has been spawned and before
    // any local player logs in and spawns a pawn.
    [Redirect(typeof(RGameInfo), nameof(RGameInfo.PreBeginPlay))]
    private static void PreBeginPlayRedirect(RGameInfo self)
    {
        self.PreBeginPlay();

        if (s_restoreSlots.Count == 0 || self is RGIFrontend)
        {
            return;
        }

        try
        {
            s_gameOverGameInfo = 0;
            s_gameOverAt = DateTime.MinValue;

            if (self.GameReplicationInfo is not RGameRI gameRI || !gameRI.IsValid)
            {
                Debug.LogToHost($"{LogPrefix} new GameInfo 0x{self.Ptr:X8} has no RGameRI yet; characters not restored.");
                return;
            }

            foreach (var slot in s_restoreSlots)
            {
                var prepared = OriginsSplitScreenCharacter.PrepareConfiguredSlot(slot, self, gameRI);
                Debug.LogToHost(
                    $"{LogPrefix} P{slot + 1} character {(prepared ? "re-prepared" : "NOT prepared")} "
                        + $"on GameInfo 0x{self.Ptr:X8} / GameRI 0x{gameRI.Ptr:X8}."
                );
            }
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"{LogPrefix} character restore failed: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            s_restoreSlots.Clear();
        }
    }

    // Runs inside GameOver, before the original: the world is still live, the
    // same state in which a G join loads character packages.
    private static void CacheConfiguredCharacters(List<LocalPlayer> players)
    {
        s_restoreSlots.Clear();
        try
        {
            foreach (var player in players)
            {
                var slot = player.ControllerId;
                if (slot < 1)
                {
                    continue;
                }

                var cached = DeathstrokePackagePreload.TryGet(slot, out var name, out var mesh, out _, out _)
                    || DeathstrokePackagePreload.TryEnsureAndGet(slot, out name, out mesh, out _, out _);
                if (cached)
                {
                    s_restoreSlots.Add(slot);
                }

                Debug.LogToHost(
                    cached
                        ? $"{LogPrefix} P{slot + 1} character '{name}' ({mesh}) cached for the checkpoint retry."
                        : $"{LogPrefix} P{slot + 1} has no configured character; it will respawn as the story character."
                );
            }
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"{LogPrefix} character cache failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Respawn settle guard for the split-screen camera binder. Returns true
    /// while a newly exposed controller/pawn pair for this local player has not
    /// stayed unchanged for <see cref="RespawnPawnSettleDelay"/>.
    /// </summary>
    public static bool ShouldDeferCameraRebind(
        nint localPlayer,
        int controllerId,
        nint controller,
        nint pawn,
        bool hadControllerBinding,
        nint boundControllerPawn,
        DateTime now
    )
    {
        var knewLocalController = KnownControllerForLocalPlayer.TryGetValue(localPlayer, out var knownController);
        var replacementDetected =
            (knewLocalController && knownController != controller)
            || (hadControllerBinding && boundControllerPawn != pawn);

        if (replacementDetected)
        {
            if (
                !RespawnCandidates.TryGetValue(localPlayer, out var candidate)
                || candidate.Controller != controller
                || candidate.Pawn != pawn
            )
            {
                RespawnCandidates[localPlayer] = (controller, pawn, now);
                Debug.LogToHost(
                    $"{LogPrefix} P{controllerId + 1} replacement pawn detected; waiting for its respawn lifecycle to settle."
                );
                return true;
            }

            if (now - candidate.Since < RespawnPawnSettleDelay)
            {
                return true;
            }

            RespawnCandidates.Remove(localPlayer);
            Debug.LogToHost($"{LogPrefix} P{controllerId + 1} replacement pawn is stable; rebinding its camera.");
        }
        else
        {
            RespawnCandidates.Remove(localPlayer);
        }

        KnownControllerForLocalPlayer[localPlayer] = controller;
        return false;
    }

    private static bool IsGameOverPending(RGameInfo gameInfo) =>
        s_gameOverGameInfo == gameInfo.Ptr && DateTime.UtcNow - s_gameOverAt < DuplicateGameOverWindow;

    private static List<LocalPlayer> LocalPlayers()
    {
        try
        {
            return Game.GetEngine().GamePlayers.ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }

    // Raw reads: Origins' runtime controller/pawn subclasses are not all in the
    // generated table, so typed Actor/Pawn accessors can throw InvalidCast.
    // Only called from death/game-over redirects, while the world is live.
    private static nint ReadPointer(nint owner, int offset) =>
        owner == 0 ? 0 : BmSDK.Framework.MarshalUtil.ToManaged<nint>(owner + offset);

    private static int ControllerIndex(List<LocalPlayer> players, nint controller)
    {
        for (var i = 0; i < players.Count; i++)
        {
            if (controller != 0 && ReadPointer(players[i].Ptr, LocalPlayerActorOffset) == controller)
            {
                return i;
            }
        }

        return -1;
    }

    private static int LivingOthers(List<LocalPlayer> players, nint deadController)
    {
        var living = 0;
        foreach (var player in players)
        {
            var controller = ReadPointer(player.Ptr, LocalPlayerActorOffset);
            if (controller == 0 || controller == deadController)
            {
                continue;
            }

            var pawnPtr = ReadPointer(controller, ControllerPawnOffset);
            if (pawnPtr == 0)
            {
                continue;
            }

            var pawn = BmSDK.Framework.MarshalUtil.ToManaged<GameObject>(pawnPtr);
            if (pawn is Pawn typed && typed.Health <= 0)
            {
                continue;
            }

            living++;
        }

        return living;
    }
}
