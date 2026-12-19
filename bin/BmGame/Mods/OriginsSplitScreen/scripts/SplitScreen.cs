using System.Numerics;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;
using Etkramer.SplitScreen.Characters;
using Etkramer.SplitScreen.Rendering;
using Etkramer.SplitScreen.World;
using EAspectRatioAxisConstraint = BmSDK.GameObject.EAspectRatioAxisConstraint;
using ESplitScreenType = BmSDK.Engine.GameViewportClient.ESplitScreenType;

namespace Etkramer.SplitScreen;

[Script]
public class SplitScreen : Script
{
    public static SplitScreen Instance { get; private set; } = null!;
    private static readonly TimeSpan RosterHotkeyCooldown = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan ViewTargetCheckInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StableViewTargetCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ViewTargetRepairInterval = TimeSpan.FromSeconds(5);
    private static readonly System.Collections.Generic.HashSet<nint> CameraSpawnRequestedFor = [];
    private static readonly System.Collections.Generic.HashSet<nint> CameraDiagnosticsLoggedFor = [];
    private static readonly System.Collections.Generic.HashSet<nint> LocalPlayerDiagnosticsLoggedFor = [];
    private static readonly System.Collections.Generic.HashSet<nint> PawnConfigurationDiagnosticsLoggedFor = [];
    // Optional spawn placement requests. When enabled in mod.toml, wait until
    // the pawn and controller both exist, then place P2+ beside P1. Disabling
    // the option leaves Origins' normal PlayerStart spawn untouched.
    private static readonly System.Collections.Generic.HashSet<int> PendingSafeSpawnControllerIds = [];
    // Origins crashes inside GameViewportClient.RemovePlayer during Story
    // Mode. Parked players stay in the native roster but are invisible,
    // frozen, and have no viewport; G reactivates the same fully initialized
    // pawn without entering the crashing removal path.
    private const string ParkedPlayersKey = "BmSDK-AO.ParkedLocalPlayers";
    private static readonly Dictionary<nint, (nint Controller, nint Pawn)> ParkedPlayers =
        GetParkedPlayers();
    private static readonly System.Collections.Generic.Dictionary<nint, nint> BoundPawnForController = [];
    private static readonly System.Collections.Generic.Dictionary<nint, nint> BoundPawnForCamera = [];
    private static bool ViewportVtableLogged;
    private static bool CharacterIndexFunctionLogged;
    private static bool PlayerCreationFunctionMetadataLogged;
    private static bool InitialPlayerCharacterRosterLogged;
    private static bool CharacterSelectionSourcesLogged;
    private static bool PlayerCreationInProgress;
    private static readonly System.Collections.Generic.HashSet<nint> NativeCharacterSelectionsLoggedFor = [];
    // Verified Origins member offsets from the generated Origins Engine wrappers.
    // Pawn is inherited from Controller; PlayerCamera and ViewTarget are
    // declared by PlayerController.
    private const int ControllerPawnOffset = 456;
    private const int PlayerActorOffset = 48;
    private const int LocalPlayerFlagsOffset = 104;
    private const int PlayerControllerPlayerCameraOffset = 880;
    private const int PlayerControllerViewTargetOffset = 916;
    private const int CameraViewTargetOffset = 1044;
    private const int CameraPendingViewTargetOffset = 1088;
    // Origins' generated RGameRI map: PlayerCharacters is an inline array of
    // eight FLoadedPlayerCharacter structs (36 bytes each) at this offset.
    private const int GameRIPlayerCharactersOffset = 1188;
    private const int LoadedPlayerCharacterStride = 36;
    private const int LoadedPlayerCharacterMeshOffset = 0;
    private const int LoadedPlayerCharacterMeshNameOffset = 4;
    private const int LoadedPlayerCharacterCharacterOffset = 16;
    private const int LoadedPlayerCharacterNameOffset = 20;
    private const int LoadedPlayerCharacterDamageLevelOffset = 28;
    private const int LoadedPlayerCharacterLoadingObjectOffset = 32;
    private static DateTime s_lastRosterHotkeyAt = DateTime.MinValue;
    private static DateTime s_lastViewTargetCheckAt = DateTime.MinValue;
    private static DateTime s_nextViewTargetRepairAt = DateTime.MinValue;
    private static DateTime s_fastViewTargetChecksUntil = DateTime.MinValue;

    public TomlTable Options => (TomlTable)Mod.Config["options"];
    public bool UseHorizontalLayout => Convert.ToBoolean(Options["layout_horizontal"]);
    public bool UseLetterboxing => Convert.ToBoolean(Options["letterboxing"]);
    public bool AutoPlaceSecondaryPlayers =>
        Options["auto_place_secondary_players"] is not false;
    // BmSDK-AO exposes every local slot supported by Origins' native layout
    // table. The option remains clamped so malformed configurations cannot
    // address controller IDs outside P1-P4.
    public int MaxLocalPlayers => Options.TryGetValue("max_local_players", out var value)
        ? Math.Clamp(Convert.ToInt32(value), 2, 4)
        : 4;

    public SplitScreen()
    {
        Instance ??= this;
    }

    private static Dictionary<nint, (nint Controller, nint Pawn)> GetParkedPlayers()
    {
        // The native LocalPlayers survive a BmSDK script reload.
        var domain = AppDomain.CurrentDomain;
        if (domain.GetData(ParkedPlayersKey) is Dictionary<nint, (nint Controller, nint Pawn)> parked)
        {
            return parked;
        }

        var players = new Dictionary<nint, (nint Controller, nint Pawn)>();
        domain.SetData(ParkedPlayersKey, players);
        return players;
    }

    internal static bool IsParked(LocalPlayer player) => ParkedPlayers.ContainsKey(player.Ptr);

    internal static Actor? GetLivePawnActor(PlayerController controller)
    {
        var pawn = ReadObjectReference(controller, ControllerPawnOffset);
        return pawn is { IsValid: true } && Wrap<Actor>(pawn) is { bDeleteMe: false, bPendingDelete: false } actor
            ? actor
            : null;
    }

    public override void Main()
    {
        // Keep startup to the two assignments used by the previously stable
        // co-op build.  Character inspection and raw viewport diagnostics can
        // query a provisional GameInfo while a story save is still finalising.
        Game.GetGameInfo().MaxPlayers = 4;
        RGameInfo.DefaultObject.MaxPlayers = 4;
        Debug.LogToHost("Origins split-screen baseline armed; alternate-character code remains dormant until G is pressed in-game.");
    }

    // This is deliberately diagnostic-only.  The original City mod redirects
    // this UFunction, but Origins' late-local-player path has not been
    // observed entering it.
    private static void LogCharacterIndexFunction()
    {
        if (CharacterIndexFunctionLogged)
        {
            return;
        }

        CharacterIndexFunctionLogged = true;
        try
        {
            var function = GameObject.StaticFindObjectChecked<Function>(
                Function.StaticClass(),
                null,
                "BmGame.RGameInfo.GetPlayerCharacterIndex",
                true
            );
            Debug.LogToHost(
                $"GetPlayerCharacterIndex metadata: path={function.GetPathName()}; pointer=0x{function.Ptr:X8}; flags=0x{(int)function.FunctionFlags:X}; iNative={function.iNative}."
            );
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"Could not inspect GetPlayerCharacterIndex: {ex.Message}");
        }
    }

    private static void LogPlayerCreationFunctionMetadata()
    {
        if (PlayerCreationFunctionMetadataLogged)
        {
            return;
        }

        PlayerCreationFunctionMetadataLogged = true;
        foreach (var path in new[]
        {
            "Engine.GameViewportClient.CreatePlayer",
            "BmGame.RGameInfo.SpawnDefaultPawnFor",
            "BmGame.RGameInfo.GetDefaultPlayerClass",
        })
        {
            try
            {
                var function = GameObject.StaticFindObjectChecked<Function>(
                    Function.StaticClass(),
                    null,
                    path,
                    true
                );
                Debug.LogToHost(
                    $"Player-creation metadata: path={function.GetPathName()}; flags=0x{(int)function.FunctionFlags:X}; iNative={function.iNative}."
                );
            }
            catch (Exception ex)
            {
                Debug.LogToHost($"Could not inspect {path}: {ex.Message}");
            }
        }
    }

    // Local split-screen controls.
    public override void OnKeyDown(Keys key)
    {
        if (key == Keys.G)
        {
            RequestLocalPlayerCreation();
        }
        else if (key == Keys.O)
        {
            RequestNewestSecondaryRemoval();
        }
        else if (key == Keys.T)
        {
            if (!TryBeginRosterChange()) return;

            if (TryMoveSecondaryPlayersToPrimary(out var moved))
            {
                Debug.LogToHost($"T recovery moved {moved} secondary local player(s) beside P1.");
            }
            else
            {
                Debug.LogWarning("T recovery could not find a ready P1/P2 pawn pair yet.");
            }
        }
        else if (key == Keys.Y)
        {
            if (!TryBeginRosterChange()) return;

            if (TryMovePrimaryToNewestSecondary(out var destinationControllerId))
            {
                Debug.LogToHost($"Y moved P1 beside P{destinationControllerId + 1}.");
            }
            else
            {
                Debug.LogWarning("Y could not find a ready P1/P2 pawn pair yet.");
            }
        }
        else if (key == Keys.V)
        {
            Debug.Log("Toggling ghost");

            // Do not construct a cheat manager through City's unmapped
            // object-construction function. Origins normally supplies an
            // RCheatManager on the active player controller.
            if (Game.GetPlayerController().CheatManager is RCheatManager cheatManager)
            {
                cheatManager.ToggleGhost();
            }
            else
            {
                Debug.LogWarning("Origins has no active RCheatManager for ghost mode.");
            }
        }
    }

    private static void RequestLocalPlayerCreation()
    {
        if (!TryBeginRosterChange())
        {
            return;
        }

        if (TryRestoreNewestParkedSecondary())
        {
            return;
        }

        TryCreateNextLocalPlayer();
    }

    private static void TryCreateNextLocalPlayer()
    {
        // CreatePlayer can pump the Windows message queue before its new
        // LocalPlayer appears in GamePlayers. Keep this interlock held across
        // that native call so a held G cannot create two players at once.
        if (PlayerCreationInProgress)
        {
            Debug.LogWarning("A local player is already being created; ignoring the repeated G press.");
            return;
        }

        PlayerCreationInProgress = true;
        try
        {
            var engine = Game.GetEngine();
            if (engine.GamePlayers.Count >= Instance.MaxLocalPlayers)
            {
                Debug.LogWarning(
                    $"The configured local-player limit ({Instance.MaxLocalPlayers}) is already in use."
                );
                return;
            }

            var gameViewport = Game.GetGameViewportClient();
            var controllerId = Enumerable
                .Range(1, 3)
                .FirstOrDefault(id => engine.GamePlayers.All(player => player.ControllerId != id));
            if (controllerId == 0)
            {
                Debug.LogWarning("No additional controller ID is available.");
                return;
            }

            var configuredCharacterPrepared = false;
            try
            {
                if (Instance.Options["experimental_alternate_character_loading"] is true
                    && DeathstrokePackagePreload.TryEnsureAndGet(controllerId, out var configuredName, out _, out _, out _))
                {
                    Debug.LogToHost(
                        $"P{controllerId + 1} native character-slot route: configuring '{configuredName}' before CreatePlayer."
                    );
                    configuredCharacterPrepared = OriginsSplitScreenCharacter.PrepareConfiguredSlotForLocalPlayer(controllerId);
                    if (!configuredCharacterPrepared)
                    {
                        Debug.LogWarning(
                            "Native alternate-character slot was not prepared; CreatePlayer will keep its normal Batman fallback."
                        );
                    }
                }
                else
                {
                    Debug.LogWarning("No configured native P2 character was available; CreatePlayer will use Batman.");
                }
            }
            catch (Exception ex)
            {
                // Preserve native co-op if a configured DLC package is
                // missing or temporarily invalid during gameplay.
                Debug.LogWarning(
                    $"Alternate-character preparation failed ({ex.GetType().Name}: {ex.Message}); "
                    + "creating the native Batman P2 instead."
                );
            }

            gameViewport.CreatePlayer(controllerId, out _, true);

            if (configuredCharacterPrepared && Instance.AutoPlaceSecondaryPlayers)
            {
                PendingSafeSpawnControllerIds.Add(controllerId);
                Debug.LogToHost(
                    $"P{controllerId + 1} alternate pawn is queued for safe P1-relative placement."
                );
            }
            else if (configuredCharacterPrepared)
            {
                Debug.LogToHost(
                    $"P{controllerId + 1} is keeping its native PlayerStart spawn (auto placement disabled)."
                );
            }

            // Adding after a level has loaded avoids a second local player's
            // fragile save-travel initialization. OnTick binds its camera to
            // its own pawn once Origins has constructed the controller.
            ApplySplitLayout(gameViewport);
            Debug.Log($"Local player count is now {engine.GamePlayers.Count}.");
        }
        finally
        {
            PlayerCreationInProgress = false;
        }
    }

    private static void RequestNewestSecondaryRemoval()
    {
        if (!TryBeginRosterChange())
        {
            return;
        }

        var engine = Game.GetEngine();
        var playerToRemove = engine.GamePlayers
            .Where(player => player.ControllerId != 0 && !IsParked(player))
            .OrderByDescending(player => player.ControllerId)
            .FirstOrDefault();
        if (playerToRemove is null)
        {
            Debug.LogWarning("There is no secondary local player to remove.");
            return;
        }

        var controllerId = playerToRemove.ControllerId;
        try
        {
            if (playerToRemove.Actor is not { IsValid: true } controller)
            {
                Debug.LogWarning($"P{controllerId + 1} is not ready to park yet.");
                return;
            }

            var pawn = ReadObjectReference(controller, ControllerPawnOffset);
            ApplyParkedPlayerState(playerToRemove, controller, pawn);
            PendingSafeSpawnControllerIds.Remove(controllerId);
            ApplySplitLayout(Game.GetGameViewportClient());
            Debug.LogToHost($"O parked P{controllerId + 1}; its view and input are disabled. Press G to rejoin it safely.");
        }
        catch (Exception exception)
        {
            Debug.LogWarning(
                $"Could not park P{controllerId + 1}: "
                + $"{exception.GetType().Name}: {exception.Message}"
            );
        }
    }

    private static void ApplyParkedPlayerState(LocalPlayer player, PlayerController controller, GameObject? pawn)
    {
        ParkedPlayers.TryGetValue(player.Ptr, out var previous);
        if (previous.Controller != controller.Ptr)
        {
            controller.IgnoreMoveInput(true);
            controller.IgnoreLookInput(true);
        }

        if (pawn is { IsValid: true } && (previous.Pawn != pawn.Ptr || previous.Controller != controller.Ptr))
        {
            var actor = Wrap<Actor>(pawn);
            actor.SetHidden(true);
            actor.SetCollision(false, false, true);
        }

        ParkedPlayers[player.Ptr] = (controller.Ptr, pawn?.Ptr ?? 0);
    }

    private static bool TryRestoreNewestParkedSecondary()
    {
        try
        {
            var engine = Game.GetEngine();
            var playerToRestore = engine.GamePlayers
                .Where(IsParked)
                .OrderBy(player => player.ControllerId)
                .FirstOrDefault();
            if (playerToRestore is null)
            {
                return false;
            }

            if (playerToRestore.Actor is not { IsValid: true } controller)
            {
                Debug.LogWarning($"P{playerToRestore.ControllerId + 1} is not ready to rejoin yet.");
                return true;
            }

            var pawn = ReadObjectReference(controller, ControllerPawnOffset);
            var parked = ParkedPlayers[playerToRestore.Ptr];
            if (pawn is { IsValid: true } && pawn.Ptr == parked.Pawn)
            {
                var actor = Wrap<Actor>(pawn);
                actor.SetHidden(false);
                actor.SetCollision(true, true, false);
            }

            if (controller.Ptr == parked.Controller)
            {
                controller.IgnoreMoveInput(false);
                controller.IgnoreLookInput(false);
            }

            ParkedPlayers.Remove(playerToRestore.Ptr);
            SplitScreenHUD.RestoreParkedHud(controller);
            ApplySplitLayout(Game.GetGameViewportClient());
            Debug.LogToHost($"G restored parked P{playerToRestore.ControllerId + 1} with its existing character and HUD.");
            return true;
        }
        catch (Exception exception)
        {
            Debug.LogWarning(
                $"Could not restore the parked secondary player: {exception.GetType().Name}: {exception.Message}"
            );
            return false;
        }
    }

    public override void OnTick()
    {
        var now = DateTime.UtcNow;
        var checkInterval = PendingSafeSpawnControllerIds.Count > 0
            || now < s_fastViewTargetChecksUntil
            ? ViewTargetCheckInterval
            : StableViewTargetCheckInterval;
        if (now - s_lastViewTargetCheckAt < checkInterval)
        {
            return;
        }

        s_lastViewTargetCheckAt = now;
        GameEngine engine;
        try
        {
            engine = Game.GetEngine();
        }
        catch (InvalidOperationException)
        {
            // The game tears down the active GameEngine during menu/travel;
            // do not let a final script tick turn that expected state into
            // repeated loader errors.
            return;
        }

        List<LocalPlayer> players;
        try
        {
            players = engine.GamePlayers.ToList();
        }
        catch (InvalidCastException)
        {
            return;
        }

        if (players.Count < 2)
        {
            return;
        }

        if (ApplyActiveViewports(players))
        {
            SplitScreenHUD.RequestMaintenance();
        }

        TryApplyPendingSafeSpawns(players);

        // Binding the targets is required when a secondary local player is
        // created, but rewriting them every probe can invalidate Origins'
        // camera/visibility caches.  Only repair an established binding on a
        // slow interval, and only when the game has actually changed it.
        var runRepairCheck = now >= s_nextViewTargetRepairAt;
        if (runRepairCheck)
        {
            s_nextViewTargetRepairAt = now + ViewTargetRepairInterval;
        }

        // Origins creates and accepts input for the secondary controller, but
        // it can leave its ViewTarget on the primary player after travel.
        // Rebind only non-primary local players to their own pawn; Player 1's
        // camera and keyboard ownership remain untouched.
        foreach (var player in players)
        {
            if (LocalPlayerDiagnosticsLoggedFor.Add(player.Ptr))
            {
                var playerController = ReadObjectReference(player, PlayerActorOffset);
                Debug.LogToHost(
                    $"Local P{player.ControllerId} render state: local=0x{player.Ptr:X8}; "
                    + $"controller=0x{playerController?.Ptr ?? 0:X8}; "
                    + $"viewState=0x{player.ViewState:X8}; flags=0x{ReadInt32(player, LocalPlayerFlagsOffset):X8}; "
                    + $"origin=({player.Origin.X:0.###},{player.Origin.Y:0.###}); "
                    + $"size=({player.Size.X:0.###},{player.Size.Y:0.###})."
                );
            }

            if (player.ControllerId == 0)
            {
                continue;
            }

            PlayerController? controller;
            try
            {
                controller = player.Actor;
            }
            catch (InvalidCastException)
            {
                // During save travel Origins can leave a transient UObject in
                // LocalPlayer.Actor before the RPlayerController is restored.
                // Treat that frame as not-ready instead of letting the
                // generated typed accessor throw on every tick.
                continue;
            }

            if (controller is null)
            {
                continue;
            }

            // Origins' runtime player-pawn subclasses are not all represented
            // in the generated table. Read/write these object references as
            // raw UObjects so camera binding does not depend on an invalid
            // managed Pawn cast.
            var pawn = ReadObjectReference(controller, ControllerPawnOffset);
            if (IsParked(player))
            {
                ApplyParkedPlayerState(player, controller, pawn);
                continue;
            }

            LogNativeCharacterSelectionWhenReady(player, controller);
            if (pawn is null)
            {
                continue;
            }

            if (PawnConfigurationDiagnosticsLoggedFor.Add(pawn.Ptr))
            {
                LogResolvedPawnConfiguration(player.ControllerId + 1, pawn);
                SplitScreenHUD.RequestMaintenance();
                OriginsSplitScreenSkeleton.RequestProbe();
                OriginsSplitScreenPostProcess.RequestRefresh();
            }

            // Set the controller target first: SpawnPlayerCamera initializes
            // from it, while Origins otherwise leaves a secondary camera with
            // no valid target after travel.  Do this once for a new
            // controller/pawn pair, not continuously.
            var hadControllerBinding = BoundPawnForController.TryGetValue(controller.Ptr, out var boundControllerPawn);

            // Death/checkpoint respawn replaces the pawn (and often the
            // controller) over several ticks; wait until the new pair is
            // stable before writing any view target (World/OriginsSharedRespawn.cs).
            if (World.OriginsSharedRespawn.ShouldDeferCameraRebind(
                    player.Ptr, player.ControllerId, controller.Ptr, pawn.Ptr,
                    hadControllerBinding, boundControllerPawn, now))
            {
                s_fastViewTargetChecksUntil = now + TimeSpan.FromSeconds(2);
                continue;
            }

            var controllerBindingChanged = !hadControllerBinding
                || boundControllerPawn != pawn.Ptr;
            if (controllerBindingChanged)
            {
                SplitScreenHUD.RequestMaintenance(invalidateViewports: true);
            }

            if (controllerBindingChanged || runRepairCheck)
            {
                var controllerTarget = ReadObjectReference(controller, PlayerControllerViewTargetOffset);
                if (controllerBindingChanged || controllerTarget?.Ptr != pawn.Ptr)
                {
                    WriteObjectReference(controller, PlayerControllerViewTargetOffset, pawn);
                }

                BoundPawnForController[controller.Ptr] = pawn.Ptr;
            }

            var playerCamera = ReadObjectReference(controller, PlayerControllerPlayerCameraOffset);
            if (playerCamera is null && CameraSpawnRequestedFor.Add(controller.Ptr))
            {
                controller.SpawnPlayerCamera();
                continue;
            }

            if (playerCamera is not null)
            {
                // Camera keeps separate current and pending view targets.
                // The scene renderer reads these rather than the controller
                // field directly, so bind all three to Player 2's pawn.
                // Rebinding on every probe resets the active view in Origins,
                // so write only for a new camera/pawn pair or a confirmed
                // later mismatch.
                var cameraBindingChanged = !BoundPawnForCamera.TryGetValue(playerCamera.Ptr, out var boundCameraPawn)
                    || boundCameraPawn != pawn.Ptr;
                if (cameraBindingChanged || runRepairCheck)
                {
                    var currentTarget = ReadObjectReference(playerCamera, CameraViewTargetOffset);
                    var pendingTarget = ReadObjectReference(playerCamera, CameraPendingViewTargetOffset);
                    if (cameraBindingChanged || currentTarget?.Ptr != pawn.Ptr)
                    {
                        WriteObjectReference(playerCamera, CameraViewTargetOffset, pawn);
                    }

                    if (cameraBindingChanged || pendingTarget?.Ptr != pawn.Ptr)
                    {
                        WriteObjectReference(playerCamera, CameraPendingViewTargetOffset, pawn);
                    }

                    BoundPawnForCamera[playerCamera.Ptr] = pawn.Ptr;
                }
            }

            if (CameraDiagnosticsLoggedFor.Add(controller.Ptr))
            {
                var cameraCurrentTarget = playerCamera is null
                    ? null
                    : ReadObjectReference(playerCamera, CameraViewTargetOffset);
                var cameraPendingTarget = playerCamera is null
                    ? null
                    : ReadObjectReference(playerCamera, CameraPendingViewTargetOffset);
                var cacheLocation = playerCamera is null
                    ? default(Vector3)
                    : MarshalUtil.ToManaged<Vector3>(playerCamera.Ptr + 984);
                var cacheFov = playerCamera is null
                    ? 0f
                    : MarshalUtil.ToManaged<float>(playerCamera.Ptr + 1008);
                Debug.LogToHost(
                    $"P{player.ControllerId + 1} viewport state: controller=0x{controller.Ptr:X8}; "
                    + $"pawn=0x{pawn.Ptr:X8}; camera=0x{playerCamera?.Ptr ?? 0:X8}; "
                    + $"current=0x{cameraCurrentTarget?.Ptr ?? 0:X8}; pending=0x{cameraPendingTarget?.Ptr ?? 0:X8}; "
                    + $"cache=({cacheLocation.X:0.##},{cacheLocation.Y:0.##},{cacheLocation.Z:0.##}; fov={cacheFov:0.##}); "
                    + $"primary={(controller is RPlayerController rPlayerController ? rPlayerController.IsPrimaryLocalPlayer() : false)}; "
                    + $"origin=({player.Origin.X:0.###},{player.Origin.Y:0.###}); "
                    + $"size=({player.Size.X:0.###},{player.Size.Y:0.###})."
                );
            }
        }
    }

    private static void LogCharacterSelectionSourcesOnce(GameEngine engine)
    {
        if (CharacterSelectionSourcesLogged || engine.GamePlayers.Count < 1)
        {
            return;
        }

        try
        {
            var persistent = Game.GetPersistentData();
            var p1 = Game.GetPlayerController(0);
            var p2Name = engine.GamePlayers.Count > 1
                ? Game.GetPlayerController(1).GetCharacterName().ToString()
                : "<no P2>";

            Debug.LogToHost(
                $"Origins character-selection sources: persistent='{persistent.PlayableCharacter}'; "
                + $"P1='{p1.GetCharacterName()}'; P2='{p2Name}'; "
                + $"persistent=0x{persistent.Ptr:X8}; gameRI=0x{Game.GetGameRI().Ptr:X8}."
            );
            CharacterSelectionSourcesLogged = true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"Could not inspect Origins character-selection sources yet: {ex.Message}");
        }
    }


    private static GameObject? ReadObjectReference(GameObject owner, int offset) =>
        MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);

    private static void TryApplyPendingSafeSpawns(IReadOnlyList<LocalPlayer> players)
    {
        if (PendingSafeSpawnControllerIds.Count == 0)
        {
            return;
        }

        foreach (var controllerId in PendingSafeSpawnControllerIds.ToArray())
        {
            if (!TryMoveLocalPlayerBesidePrimary(players, controllerId))
            {
                // Creation and possession occur over separate ticks. Keep
                // the request pending without noisy retry logs until the
                // secondary pawn has actually been assigned.
                continue;
            }

            PendingSafeSpawnControllerIds.Remove(controllerId);
            Debug.LogToHost(
                $"P{controllerId + 1} alternate pawn received its safe P1-relative spawn position."
            );
        }
    }

    private static bool TryMoveSecondaryPlayersToPrimary(out int moved)
    {
        moved = 0;
        try
        {
            var players = Game.GetEngine().GamePlayers.ToList();
            foreach (var player in players.Where(
                player => player.ControllerId != 0
                    && !IsParked(player)
            ))
            {
                if (TryMoveLocalPlayerBesidePrimary(players, player.ControllerId))
                {
                    PendingSafeSpawnControllerIds.Remove(player.ControllerId);
                    moved++;
                }
            }

            return moved > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }
    }

    private static bool TryMoveLocalPlayerBesidePrimary(
        IReadOnlyList<LocalPlayer> players,
        int secondaryControllerId
    )
    {
        var primary = players.FirstOrDefault(player => player.ControllerId == 0);
        var secondary = players.FirstOrDefault(player => player.ControllerId == secondaryControllerId);
        return primary is not null
            && secondary is not null
            && !IsParked(secondary)
            && TryMoveLocalPlayerBesideAnchor(secondary, primary, secondaryControllerId);
    }

    private static bool TryMovePrimaryToNewestSecondary(out int destinationControllerId)
    {
        destinationControllerId = -1;
        try
        {
            var players = Game.GetEngine().GamePlayers.ToList();
            var primary = players.FirstOrDefault(player => player.ControllerId == 0);
            var secondary = players
                .Where(player => player.ControllerId != 0
                    && !IsParked(player))
                .OrderByDescending(player => player.ControllerId)
                .FirstOrDefault();
            if (primary is null || secondary is null)
            {
                return false;
            }

            destinationControllerId = secondary.ControllerId;
            return TryMoveLocalPlayerBesideAnchor(primary, secondary, 0);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (InvalidCastException)
        {
            return false;
        }
    }

    private static bool TryMoveLocalPlayerBesideAnchor(
        LocalPlayer playerToMove,
        LocalPlayer anchorPlayer,
        int movedControllerId
    )
    {
        try
        {
            if (playerToMove.Actor is null || anchorPlayer.Actor is null)
            {
                return false;
            }

            var moverPawn = ReadObjectReference(playerToMove.Actor, ControllerPawnOffset);
            var anchorPawn = ReadObjectReference(anchorPlayer.Actor, ControllerPawnOffset);
            if (moverPawn is null || anchorPawn is null)
            {
                return false;
            }

            // Both package-local player classes inherit RPawn even when their
            // concrete managed wrapper is unavailable. Create an RPawn view
            // directly from the UObject pointer so collision-free recovery is
            // valid for Batman, Deathstroke, Robin, and other playable pawns.
            var anchorActor = Wrap<Actor>(anchorPawn);
            var pawnToMove = Wrap<RPawn>(moverPawn);
            var anchorRotation = anchorActor.Rotation;
            var yawRadians = anchorRotation.Yaw * (MathF.PI / 180f);
            var sideOffset = new Vector3(-MathF.Sin(yawRadians), MathF.Cos(yawRadians), 0f) * 90f;
            var destination = anchorActor.Location + sideOffset;

            pawnToMove.SetLocationIgnoringCollision(destination);
            pawnToMove.SetRotation(anchorRotation);
            pawnToMove.Velocity = Vector3.Zero;
            pawnToMove.Acceleration = Vector3.Zero;
            return true;
        }
        catch (Exception ex)
        {
            // A package-local pawn can be transient while it is being
            // possessed. The queued automatic path retries on the next tick;
            // T/Y let the player repeat the recovery after a travel event.
            Debug.LogToHost(
                $"P{movedControllerId + 1} safe placement is waiting for a stable pawn: {ex.GetType().Name}: {ex.Message}"
            );
            return false;
        }
    }

    private static T Wrap<T>(GameObject source)
        where T : GameObject
    {
        return (T)Activator.CreateInstance(
            typeof(T),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [source.Ptr],
            culture: null
        )!;
    }


    // P2's concrete pawn class is package-local and therefore is not always
    // present in the generated wrapper map. Reading its UObject class is
    // sufficient to verify the native spawn result. Do not call the current
    // generated GetPlayerConfig wrapper here: its Origins return layout has
    // not yet been validated.
    private static void LogResolvedPawnConfiguration(int controllerId, GameObject pawn)
    {
        var pawnClass = pawn.Class;
        var classPath = pawnClass is null ? "(no class)" : pawnClass.GetPathName();
        Debug.LogToHost(
            $"P{controllerId} resolved pawn: class={classPath}; managed={pawn.GetType().FullName}; "
            + $"is-RPawnPlayer={HasNativeClass(pawn, "BmGame.RPawnPlayer")}; "
            + $"is-RPawnCombat={HasNativeClass(pawn, "BmGame.RPawnCombat")}; "
            + $"is-RBMPawnAI={HasNativeClass(pawn, "BmGame.RBMPawnAI")}; "
            + $"is-RBMPawnAIAnim={HasNativeClass(pawn, "BmGame.RBMPawnAIAnim")}."
        );

        LogPawnXrayLifecycleFunctions(controllerId, pawnClass);
    }

    // This is intentionally an inspection pass only. The native class tells us
    // exactly which X-ray/forensics entry points the DLC pawn actually owns or
    // inherits, including their parameter count. That prevents us from calling
    // City or Online functions against a mismatched Origins player pawn.
    private static void LogPawnXrayLifecycleFunctions(int controllerId, BmSDK.Class? pawnClass)
    {
        if (pawnClass is null)
        {
            Debug.LogToHost($"P{controllerId} X-ray lifecycle: pawn has no native class.");
            return;
        }

        try
        {
            var matches = new List<string>();
            foreach (var nativeClass in pawnClass.EnumerateSupersAndSelf())
            {
                foreach (var function in nativeClass.EnumerateFields().OfType<Function>())
                {
                    var path = function.GetPathName();
                    if (path.IndexOf("Xray", StringComparison.OrdinalIgnoreCase) < 0
                        && path.IndexOf("Forensic", StringComparison.OrdinalIgnoreCase) < 0
                        && path.IndexOf("Detective", StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    var parameters = string.Join(
                        ", ",
                        function.EnumerateParams().Select(parameter => parameter.GetPathName())
                    );
                    matches.Add(
                        $"{path} [params={parameters}; flags={function.FunctionFlags}; native={function.iNative}]"
                    );
                }
            }

            Debug.LogToHost(
                matches.Count == 0
                    ? $"P{controllerId} X-ray lifecycle: no matching functions on its actual class chain."
                    : $"P{controllerId} X-ray lifecycle: {string.Join(" | ", matches)}"
            );
        }
        catch (Exception exception)
        {
            Debug.LogWarning(
                $"Could not inspect P{controllerId} X-ray lifecycle: "
                + $"{exception.GetType().Name}: {exception.Message}"
            );
        }
    }

    // The framework already uses this bounded UE3 class walk to protect its
    // Online-aura helper. Reflectively reuse it for diagnostics only: no
    // player state, material, or X-ray flag is changed here.
    private static bool HasNativeClass(GameObject pawn, string classPath)
    {
        try
        {
            var method = typeof(Game).GetMethod(
                "IsA",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic
            );
            return method?.Invoke(null, [pawn, classPath]) is true;
        }
        catch (Exception exception)
        {
            Debug.LogWarning(
                $"Could not inspect native class ancestry for {pawn.GetPathName()}: "
                + $"{exception.GetType().Name}: {exception.Message}"
            );
            return false;
        }
    }

    private static void WriteObjectReference(GameObject owner, int offset, GameObject? value) =>
        MarshalUtil.ToUnmanaged(value, owner.Ptr + offset);

    private static int ReadInt32(GameObject owner, int offset) =>
        MarshalUtil.ToManaged<int>(owner.Ptr + offset);

    private static void LogNativeCharacterSelectionWhenReady(LocalPlayer player, PlayerController controller)
    {
        if (player.ControllerId == 0 || !NativeCharacterSelectionsLoggedFor.Add(controller.Ptr))
        {
            return;
        }

        try
        {
            var isSplitscreenPlayer = controller.IsSplitscreenPlayer(out var splitscreenIndex);
            var multiplayerIndex = controller is RPlayerController rPlayerController
                ? rPlayerController.GetMultiplayerIndex()
                : -1;
            Debug.LogToHost(
                $"P{player.ControllerId + 1} native identity: "
                    + $"controller-id={player.ControllerId}; "
                    + $"is-splitscreen={isSplitscreenPlayer}; "
                    + $"split-index={splitscreenIndex}; "
                    + $"multiplayer-index={multiplayerIndex}."
            );

            var index = Game.GetGameInfo().GetPlayerCharacterIndex(controller);
            Debug.LogToHost(
                $"Origins native character selection for P{player.ControllerId + 1}: slot {index}."
            );
            LogRawPlayerCharacterSlot(Game.GetGameRI(), index, $"selected for P{player.ControllerId + 1}");
        }
        catch (Exception ex)
        {
            Debug.LogToHost(
                $"Could not read native character selection for P{player.ControllerId + 1}: "
                + $"{ex.GetType().Name}: {ex.Message}"
            );
        }
    }

    // Avoid dereferencing package-local character object wrappers while
    // mapping Origins' late loading path. Raw fields are sufficient to prove
    // that the native roster entry was populated and do not depend on a
    // generated class cast being available.
    private static void LogRawPlayerCharacterSlot(RGameRI gameRI, int index, string stage)
    {
        if (index < 0 || index >= 8)
        {
            Debug.LogToHost($"Skipping invalid Origins PlayerCharacters slot {index} ({stage}).");
            return;
        }

        var entry = gameRI.Ptr + GameRIPlayerCharactersOffset + index * LoadedPlayerCharacterStride;
        var meshData = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterMeshOffset);
        var meshText = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterMeshNameOffset);
        var meshTextCount = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterMeshNameOffset + 4);
        var meshTextMax = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterMeshNameOffset + 8);
        var characterData = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterCharacterOffset);
        var nameIndex = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterNameOffset);
        var nameNumber = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterNameOffset + 4);
        var damageLevel = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterDamageLevelOffset);
        var loadingObject = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterLoadingObjectOffset);

        Debug.LogToHost(
            $"Origins PlayerCharacters[{index}] ({stage}): character=0x{characterData:X8}; "
            + $"mesh=0x{meshData:X8}; meshText=0x{meshText:X8}/{meshTextCount}/{meshTextMax}; "
            + $"name={nameIndex}:{nameNumber}; damage={damageLevel}; loading=0x{loadingObject:X8}."
        );
    }

    // Origins chooses a default player class from RGameRI.PlayerCharacters.
    // Use the raw form for diagnostics because package-local object data can
    // be represented by a class that has no generated managed wrapper.
    private static void LogPlayerCharacterRoster(string stage)
    {
        try
        {
            if (stage == "startup" && InitialPlayerCharacterRosterLogged)
            {
                return;
            }

            if (stage == "startup")
            {
                InitialPlayerCharacterRosterLogged = true;
            }

            var gameRI = Game.GetGameRI();
            var entries = new List<string>(gameRI.PlayerCharacters.Count);
            for (var index = 0; index < gameRI.PlayerCharacters.Count; index++)
            {
                var entry = gameRI.Ptr + GameRIPlayerCharactersOffset + index * LoadedPlayerCharacterStride;
                var characterData = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterCharacterOffset);
                var meshData = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterMeshOffset);
                var nameIndex = MarshalUtil.ToManaged<int>(entry + LoadedPlayerCharacterNameOffset);
                entries.Add($"[{index}] character=0x{characterData:X8}; mesh=0x{meshData:X8}; name={nameIndex}.");
            }

            Debug.LogToHost($"Origins PlayerCharacters roster ({stage}): {string.Join(" ", entries)}");
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"Could not read Origins PlayerCharacters roster ({stage}): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void LogPlayerCharacterSelection(string stage)
    {
        try
        {
            var gameInfo = Game.GetGameInfo();
            var engine = Game.GetEngine();
            var selections = new List<string>(engine.GamePlayers.Count);
            foreach (var player in engine.GamePlayers)
            {
                var controller = player.Actor;
                if (controller is null)
                {
                    selections.Add($"P{player.ControllerId + 1}=no controller");
                    continue;
                }

                var characterIndex = gameInfo.GetPlayerCharacterIndex(controller);
                selections.Add($"P{player.ControllerId + 1}=slot {characterIndex}");
            }

            Debug.LogToHost($"Origins native player-character selection ({stage}): {string.Join(", ", selections)}.");
        }
        catch (Exception ex)
        {
            Debug.LogToHost($"Could not read Origins native player-character selection ({stage}): {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void LogViewportVtable()
    {
        if (ViewportVtableLogged)
        {
            return;
        }

        var gameViewport = Game.GetGameViewportClient();
        var objectVtable = MarshalUtil.ToManaged<nint>(gameViewport.Ptr);
        var objectSlots = string.Join(
            ",",
            Enumerable.Range(0, 96)
                .Select(index => $"0x{MarshalUtil.ToManaged<nint>(objectVtable + index * 4):X8}")
        );
        var viewportVtable = gameViewport.VfTable_FViewportClient;
        var viewportSlots = string.Join(
            ",",
            Enumerable.Range(0, 32)
                .Select(index => $"0x{MarshalUtil.ToManaged<nint>(viewportVtable + index * 4):X8}")
        );
        Debug.LogToHost(
            $"Viewport vtables: object=0x{gameViewport.Ptr:X8}; object-table=0x{objectVtable:X8}; "
            + $"object-slots={objectSlots}; fviewport-table=0x{viewportVtable:X8}; fviewport-slots={viewportSlots}."
        );
        ViewportVtableLogged = true;
    }

    private static bool TryBeginRosterChange()
    {
        if (OriginsCutsceneIsolation.IsActive)
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if (now - s_lastRosterHotkeyAt < RosterHotkeyCooldown)
        {
            Debug.LogWarning("Please wait briefly before changing the local-player roster again.");
            return false;
        }

        s_lastRosterHotkeyAt = now;
        s_fastViewTargetChecksUntil = now + TimeSpan.FromSeconds(5);
        return true;
    }

    private static void ApplySplitLayout(GameViewportClient gameViewport)
    {
        var players = Game.GetEngine().GamePlayers;
        // The native layout validates against GamePlayers.Count. Select that
        // preset first and apply the active players' rectangles afterwards.
        var splitType = players.Count switch
        {
            1 => ESplitScreenType.eSST_NONE,
            2 => Instance.UseHorizontalLayout
                ? ESplitScreenType.eSST_2P_HORIZONTAL
                : ESplitScreenType.eSST_2P_VERTICAL,
            3 => ESplitScreenType.eSST_3P_FAVOR_TOP,
            4 => ESplitScreenType.eSST_4P,
            _ => ESplitScreenType.eSST_NONE,
        };

        ConfigureSplitScreenInfo(gameViewport, splitType);
        gameViewport.DesiredSplitscreenType = splitType;
        gameViewport.ActiveSplitscreenType = splitType;
        gameViewport.LayoutPlayers();
        ApplyActiveViewports(players);

        var viewportSummary = string.Empty;
        foreach (var player in players)
        {
            var status = IsParked(player) ? " parked" : string.Empty;
            viewportSummary += $" P{player.ControllerId + 1}{status}=({player.Origin.X:0.###},{player.Origin.Y:0.###};{player.Size.X:0.###},{player.Size.Y:0.###})";
        }

        Debug.LogToHost(
            $"Origins viewport layout applied: players={players.Count}; type={splitType};{viewportSummary}"
        );

        SplitScreenHUD.RequestMaintenance();
        OriginsSplitScreenSkeleton.RequestProbe();
        OriginsSplitScreenPostProcess.RequestRefresh();

        if (players.Count == 2 && !Instance.UseLetterboxing)
        {
            foreach (var player in players)
            {
                player.AspectRatioAxisConstraint = EAspectRatioAxisConstraint.AspectRatio_MaintainYFOV;
            }
        }
    }

    internal static void RefreshCutsceneLayout()
    {
        if (Instance is not null)
        {
            ApplySplitLayout(Game.GetGameViewportClient());
            SplitScreenHUD.RequestMaintenance(invalidateViewports: true);
        }
    }

    [Redirect(typeof(GameViewportClient), nameof(GameViewportClient.LayoutPlayers))]
    private static void LayoutPlayersRedirect(GameViewportClient self)
    {
        self.LayoutPlayers();
        if (self.bDisableWorldRendering || Instance is null
            || (ParkedPlayers.Count == 0 && !OriginsCutsceneIsolation.IsActive))
        {
            return;
        }

        try
        {
            ApplyActiveViewports(Game.GetEngine().GamePlayers);
        }
        catch (InvalidOperationException)
        {
            // Front-end and travel callbacks can run before a game engine is ready.
        }
        catch (InvalidCastException)
        {
            // Native travel can temporarily leave an incomplete roster.
        }
    }

    private static bool ApplyActiveViewports(IList<LocalPlayer> players)
    {
        if (players.Count < 2 || (ParkedPlayers.Count == 0 && !OriginsCutsceneIsolation.IsActive))
        {
            return false;
        }

        if (OriginsCutsceneIsolation.IsActive)
        {
            var changedForCutscene = false;
            foreach (var player in players)
            {
                var size = player.ControllerId == 0 ? Vector2.One : Vector2.Zero;
                if (player.Origin != Vector2.Zero || player.Size != size)
                {
                    player.Origin = Vector2.Zero;
                    player.Size = size;
                    changedForCutscene = true;
                }
            }
            return changedForCutscene;
        }

        var activeCount = players.Count;
        foreach (var player in players)
        {
            if (IsParked(player))
            {
                activeCount--;
            }
        }

        if (activeCount == players.Count)
        {
            return false;
        }

        var letterbox = Instance.UseLetterboxing;
        var horizontal = Instance.UseHorizontalLayout;
        var index = 0;
        var changed = false;
        foreach (var player in players)
        {
            (float X, float Y, float Width, float Height) rect = IsParked(player) ? default : (activeCount, index++) switch
            {
                (1, _) => (0f, 0f, 1f, 1f),
                (2, var i) when horizontal => (letterbox ? .25f : 0f, .5f * i, letterbox ? .5f : 1f, .5f),
                (2, var i) => (.5f * i, letterbox ? .25f : 0f, .5f, letterbox ? .5f : 1f),
                // The 3P renderer requires the exact native top-wide geometry.
                (3, 0) => (0f, 0f, 1f, .5f),
                (3, var i) => (.5f * (i - 1), .5f, .5f, .5f),
                _ => (player.Origin.X, player.Origin.Y, player.Size.X, player.Size.Y),
            };

            var origin = new Vector2(rect.X, rect.Y);
            var size = new Vector2(rect.Width, rect.Height);
            if (player.Origin != origin || player.Size != size)
            {
                player.Origin = origin;
                player.Size = size;
                changed = true;
            }
        }

        return changed;
    }

    private static void ConfigureSplitScreenInfo(
        GameViewportClient gameViewport,
        ESplitScreenType splitType
    )
    {
        if (splitType is not (
            ESplitScreenType.eSST_2P_HORIZONTAL
            or ESplitScreenType.eSST_2P_VERTICAL
        ))
        {
            return;
        }

        var configurations = gameViewport.SplitscreenInfo;
        var configurationIndex = (int)splitType;
        if (configurationIndex < 0 || configurationIndex >= configurations.Count)
        {
            Debug.LogWarning("Origins did not expose the requested split-screen layout entry.");
            return;
        }

        var configuration = configurations[configurationIndex];
        var players = configuration.PlayerData;
        if (players.Count < 2)
        {
            Debug.LogWarning("Origins did not expose two player viewport records for the requested layout.");
            return;
        }

        var first = players[0];
        var second = players[1];
        if (splitType == ESplitScreenType.eSST_2P_HORIZONTAL)
        {
            first.OriginY = 0f;
            first.SizeY = 0.5f;
            second.OriginY = 0.5f;
            second.SizeY = 0.5f;

            if (Instance.UseLetterboxing)
            {
                first.OriginX = 0.25f;
                first.SizeX = 0.5f;
                second.OriginX = 0.25f;
                second.SizeX = 0.5f;
            }
            else
            {
                first.OriginX = 0f;
                first.SizeX = 1f;
                second.OriginX = 0f;
                second.SizeX = 1f;
            }
        }
        else
        {
            first.OriginX = 0f;
            first.SizeX = 0.5f;
            second.OriginX = 0.5f;
            second.SizeX = 0.5f;

            if (Instance.UseLetterboxing)
            {
                first.OriginY = 0.25f;
                first.SizeY = 0.5f;
                second.OriginY = 0.25f;
                second.SizeY = 0.5f;
            }
            else
            {
                first.OriginY = 0f;
                first.SizeY = 1f;
                second.OriginY = 0f;
                second.SizeY = 1f;
            }
        }

        players[0] = first;
        players[1] = second;
        configuration.PlayerData = players;
        configurations[configurationIndex] = configuration;

        Debug.LogToHost(
            $"Origins split-screen table updated: type={splitType}; "
            + $"p0=({first.OriginX:0.###},{first.OriginY:0.###};{first.SizeX:0.###},{first.SizeY:0.###}); "
            + $"p1=({second.OriginX:0.###},{second.OriginY:0.###};{second.SizeX:0.###},{second.SizeY:0.###})."
        );
    }

}
