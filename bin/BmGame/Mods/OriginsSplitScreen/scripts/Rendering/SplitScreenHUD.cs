using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.GFxUI;
using Etkramer.SplitScreen.World;

namespace Etkramer.SplitScreen.Rendering;

// Fixes a bug where P2 doesn't have any HUD
[Script]
public sealed class SplitScreenHUD : Script
{
    static bool s_hasEnteredGame = false;
    // These are the generated Origins offsets.  We intentionally access the
    // objects as GameObject because Origins' runtime subclasses are not all
    // represented in the generated managed type map.
    private const int RPlayerControllerHudMovieNewOffset = 1716;
    private const int RPlayerControllerForensicsDeviceOffset = 2448;
    private const int RPlayerControllerCrimeSceneVolumeOffset = 2492;
    private const int RGFxMovieSplitscreenIndexOffset = 528;
    private static readonly HashSet<nint> s_hudCreationRequested = [];
    private static readonly HashSet<(nint Controller, nint Movie)> s_hudInitialized = [];
    private static readonly Dictionary<nint, (int X, int Y, int Width, int Height)> s_hudViewports = [];
    private static readonly HashSet<nint> s_hiddenParkedHudMovies = [];
    private static DateTime s_nextHudMaintenanceAt = DateTime.MinValue;
    private static bool s_maintenanceRequested = true;
    private static bool s_retryPending;

    public override void OnEnterMenu()
    {
        s_hasEnteredGame = false;
        s_hudCreationRequested.Clear();
        s_hudInitialized.Clear();
        s_hudViewports.Clear();
        s_hiddenParkedHudMovies.Clear();
        s_nextHudMaintenanceAt = DateTime.MinValue;
        s_maintenanceRequested = true;
        s_retryPending = false;
    }

    public override void OnEnterGame()
    {
        s_hasEnteredGame = true;
        RequestMaintenance();
    }

    public static void RequestMaintenance(bool invalidateViewports = false)
    {
        if (invalidateViewports)
        {
            s_hudViewports.Clear();
        }

        s_maintenanceRequested = true;
        s_nextHudMaintenanceAt = DateTime.MinValue;
    }

    internal static void RestoreParkedHud(PlayerController controller)
    {
        var hud = ReadObjectReference(controller, RPlayerControllerHudMovieNewOffset);
        if (hud is { IsValid: true })
        {
            using var rootVisible = new FString("_root._visible");
            Wrap<RGFxMovieHudExtendable>(hud).SetVariableBool(rootVisible, true);
            s_hiddenParkedHudMovies.Remove(hud.Ptr);
            s_hudViewports.Remove(hud.Ptr);
        }
    }

    public override void OnTick()
    {
        var now = DateTime.UtcNow;
        if (!s_maintenanceRequested && (!s_retryPending || now < s_nextHudMaintenanceAt))
        {
            return;
        }

        GameEngine engine;
        try
        {
            engine = Game.GetEngine();
        }
        catch (InvalidOperationException)
        {
            // Origins destroys its active GameEngine before scripts receive
            // their final menu/teardown callbacks. Treat that brief state as
            // normal instead of generating an exception (and a full log
            // stack) every script tick.
            return;
        }

        if (engine.GamePlayers.Count < 2)
        {
            // P1 has no split HUD to maintain. Leaving this request armed
            // made the cached engine/player lookup run every frame and cost
            // about 10.7 ms in the live profile.
            s_maintenanceRequested = false;
            s_retryPending = false;
            return;
        }

        // GetViewportSize crosses the UE3 ProcessEvent boundary and costs
        // roughly 19-36 ms in this build. Do not poll it. Roster/layout code
        // requests maintenance only when a viewport can actually change.
        s_maintenanceRequested = false;
        s_retryPending = false;
        var gameViewport = Game.GetGameViewportClient();
        gameViewport.GetViewportSize(out var viewportSize);

        foreach (var player in engine.GamePlayers)
        {
            var controller = player.Actor;
            if (controller == null)
            {
                // Player creation spans multiple engine ticks. Retry only
                // while a roster-change controller is still becoming ready.
                s_retryPending = true;
                continue;
            }

            // Origins' post-load join path creates P2's controller and camera
            // but does not call the normal HUD setup.  Create it explicitly,
            // at a throttled rate until the player is fully initialized.
            var hud = ReadObjectReference(controller, RPlayerControllerHudMovieNewOffset);
            if (SplitScreen.IsParked(player) || (OriginsCutsceneIsolation.IsActive && player.ControllerId != 0))
            {
                if (hud is { IsValid: true } && s_hiddenParkedHudMovies.Add(hud.Ptr))
                {
                    using var rootVisible = new FString("_root._visible");
                    Wrap<RGFxMovieHudExtendable>(hud).SetVariableBool(rootVisible, false);
                    s_hudViewports.Remove(hud.Ptr);
                }

                continue;
            }

            if (player.Size.X <= 0 || player.Size.Y <= 0)
            {
                s_retryPending = true;
                continue;
            }

            if (player.ControllerId != 0 && hud == null && s_hudCreationRequested.Add(controller.Ptr))
            {
                // Origins' native HUD path is asynchronous for a late local
                // player.  Request it once per controller, then wait for the
                // object reference to appear. Repeatedly constructing the
                // movie every second can saturate the game thread.
                var p2Controller = Wrap<RPlayerController>(controller);
                p2Controller.CreateBaseHud();
                hud = ReadObjectReference(controller, RPlayerControllerHudMovieNewOffset);
                if (hud == null)
                {
                    // Origins does not complete the normal movie creation for
                    // a local player joined after travel. This is the original
                    // SplitScreenMod construction path, invoked once only.
                    var movieInfo = Game.FindObject<SwfMovie>("ModularHudBase.HUD");
                    if (movieInfo != null)
                    {
                        var createdHud = new RGFxMovieHudExtendable(p2Controller)
                        {
                            MovieInfo = movieInfo,
                        };
                        createdHud.Start(false);
                        createdHud.Init(player);
                        createdHud.RPC = p2Controller;
                        createdHud.Advance(0f);
                        createdHud.SetFocus(false, false);
                        p2Controller.HudMovieNew = createdHud;
                        p2Controller.HudMovieSide = 0;
                        hud = createdHud;
                        Debug.LogToHost($"Created fallback HUD for local player {player.ControllerId}.");
                    }
                    else
                    {
                        Debug.LogWarning(
                            $"Origins could not find ModularHudBase.HUD for local player {player.ControllerId}."
                        );
                    }
                }
            }

            if (player.ControllerId != 0 && hud != null && s_hudInitialized.Add((controller.Ptr, hud.Ptr)))
            {
                var rpc = Wrap<RPlayerController>(controller);
                var movie = Wrap<RGFxMovieHudExtendable>(hud);
                // The fallback movie can inherit P1 as its controller from
                // native Init. This roster entry identifies the actual owner
                // even when a checkpoint or a script reload skips OnEnterGame.
                movie.RPC = rpc;
                var acronym = GetCharacterAcronym(rpc.GetGRI(), player.ControllerId);
                if (!string.IsNullOrWhiteSpace(acronym))
                {
                    InitializeSplitHud(rpc, movie, acronym);
                }
                else
                {
                    rpc.InitStandardHUD();
                }

                Debug.LogToHost($"Initialized HUD for local player {player.ControllerId}; common elements={movie.bCommonElementsInitialised}.");
            }

            var originPixels = player.Origin * viewportSize;
            var endPixels = (player.Origin + player.Size) * viewportSize;

            var x = (int)Math.Round(originPixels.X);
            var y = (int)Math.Round(originPixels.Y);
            var w = (int)Math.Round(endPixels.X) - x;
            var h = (int)Math.Round(endPixels.Y) - y;

            var viewport = (x, y, w, h);
            var applyViewport = hud != null
                && (!s_hudViewports.TryGetValue(hud.Ptr, out var appliedViewport)
                    || appliedViewport != viewport);
            if (applyViewport)
            {
                // The native splitscreen index is unreliable in Origins for a
                // late-joined local player.  Use a manual pixel viewport for
                // both HUD movies, as the original City mod does.
                // Constructing a wrapper around the verified object pointer
                // bypasses the incomplete automatic type map while retaining
                // the SDK's public, version-correct ProcessEvent calls.
                var movie = Wrap<RGFxMovieHudExtendable>(hud!);
                movie.iSplitscreenIndex = 0;
                movie.SetViewportSplitscreenIndex(0);
                movie.SetViewport(x, y, w, h);
                s_hudViewports[hud!.Ptr] = viewport;
                if (player.ControllerId == 0)
                {
                    Debug.LogToHost($"P1 HUD viewport applied: movie=0x{hud.Ptr:X8}; rect=({x},{y};{w},{h}); window=({viewportSize.X:0},{viewportSize.Y:0}).");
                }
            }

            var typedController = controller as RPlayerController;
            if (applyViewport && typedController?.MinigameMovie != null)
            {
                typedController.MinigameMovie.SetViewport(x, y, w, h);

                // Sequencer now renders flat over the player's viewport instead
                // of onto Batman's in-world hologram â€” keep that mesh hidden.
                var tuner = (controller.Pawn as RPawnPlayer)?.ResonatorTuner;
                tuner?.ScreenHologram?.SetHidden(true);
                tuner?.ScreenHologramMesh?.SetHidden(true);
            }
        }

        if (s_retryPending)
        {
            s_nextHudMaintenanceAt = now + TimeSpan.FromSeconds(1);
        }
    }

    private static GameObject? ReadObjectReference(GameObject owner, int offset) =>
        MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);

    internal static GameObject? GetCrimeSceneVolume(RPlayerController controller) =>
        ReadObjectReference(controller, RPlayerControllerCrimeSceneVolumeOffset);

    internal static RForensicsDevice? GetForensicsDevice(RPlayerController controller)
    {
        // The story scanner is a package-local BmScript subclass and can
        // arrive as GameObject even though its native base is RForensicsDevice.
        var device = ReadObjectReference(controller, RPlayerControllerForensicsDeviceOffset);
        if (device is RForensicsDevice { IsValid: true } typedDevice)
        {
            return typedDevice;
        }
        if (device is { IsValid: true } && device.Class?.EnumerateSupersAndSelf().Take(64)
            .Any(type => type.GetPathName() == "BmGame.RForensicsDevice") == true)
        {
            return Wrap<RForensicsDevice>(device);
        }
        return null;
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

    // Force the cryptographic sequencer to render as a flat overlay instead of
    // onto the in-world hologram texture â€” sidesteps splitscreen stage-size
    // issues that broke the password cracker for P2.
    [Redirect(typeof(RGFxMovieResonatorMinigame), nameof(RGFxMovieResonatorMinigame.Init))]
    private static void RGFxMovieResonatorMinigame_InitRedirect(
        RGFxMovieResonatorMinigame self,
        LocalPlayer locPlay
    )
    {
        self.bWorldRendered = false;
        self.RenderTexture = null!;
        self.Init(locPlay);
    }

    [Redirect(typeof(RGFxMovie), nameof(RGFxMovie.Init))]
    private static void RGFxMovie_InitRedirect(RGFxMovie self, LocalPlayer locPlay)
    {
        // Run original first.
        self.Init(locPlay);

        if (self is RGFxMovieHudExtendable && locPlay is { ControllerId: 0 })
        {
            RefreshPrimaryHudViewport(self);
        }

        if (!s_hasEnteredGame || !(self is RGFxMovieHudExtendable))
        {
            return;
        }

        var rpc = locPlay?.Actor as RPlayerController ?? self.RPC;
        if (rpc == null)
        {
            return;
        }

        self.RPC = rpc;

        if (rpc.IsSplitscreenPlayer(out var splitIndex))
        {
            self.iSplitscreenIndex = splitIndex;
            self.SetViewportSplitscreenIndex(0);
        }
        else
        {
            self.iSplitscreenIndex = 0;
            self.SetViewportSplitscreenIndex(0);
        }
    }

    [Redirect(typeof(RHudExtensionHealth), nameof(RHudExtensionHealth.Init))]
    private static bool RHudExtensionHealth_InitRedirect(
        RHudExtensionHealth self,
        RPlayerController rpc,
        FString extensionName,
        FString extensionPath
    )
    {
        self.PlayerSideIndex = rpc.HudMovieSide;
        return self.Init(rpc, extensionName, extensionPath);
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.CreateBaseHud))]
    private static void CreateBaseHudRedirect(RPlayerController self)
    {
        // Let vanilla handle P1 and non-split cases.
        self.CreateBaseHud();

        if (self.Player is LocalPlayer { ControllerId: 0 }
            && ReadObjectReference(self, RPlayerControllerHudMovieNewOffset) is { } primaryHud)
        {
            RefreshPrimaryHudViewport(primaryHud);
        }

        if (
            !TryGetSplitHudContext(
                self,
                out var splitIndex,
                out var multiplayerIndex,
                out var localPlayer,
                out var gri,
                out var ownAcronym
            )
            || self.HudMovieNew != null
        )
        {
            return;
        }

        var movieInfo = Game.FindObject<SwfMovie>("ModularHudBase.HUD");
        if (ownAcronym == null || movieInfo == null)
        {
            return;
        }

        var hud = new RGFxMovieHudExtendable(self) { MovieInfo = movieInfo };
        hud.Start(false);
        hud.Init(localPlayer);
        hud.Advance(0.0f);
        hud.SetFocus(false, false);
        hud.SetViewportSplitscreenIndex(multiplayerIndex);

        self.HudMovieNew = hud;
        self.HudMovieSide = 0;

        hud.CharacterAcronyms[0] = ownAcronym;
        if (gri!.IsMultiplayer())
        {
            var otherAcronym = GetCharacterAcronym(gri, multiplayerIndex == 0 ? 1 : 0);
            if (otherAcronym != null)
            {
                hud.CharacterAcronyms[1] = otherAcronym;
            }
        }
    }

    private static void RefreshPrimaryHudViewport(GameObject hud)
    {
        // Checkpoint travel can recreate or reinitialize P1's HUD after the
        // secondary camera has settled. Reapply the LocalPlayer rectangle
        // after the native HUD call and its pending movie assignment finish.
        s_hudViewports.Remove(hud.Ptr);
        RequestMaintenance();
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.InitStandardHUD))]
    private static void InitStandardHUDRedirect(RPlayerController self)
    {
        if (!TryGetSplitHudContext(self, out _, out _, out _, out _, out var ownAcronym))
        {
            self.InitStandardHUD();
            return;
        }

        var hud = self.HudMovieNew;
        if (hud == null)
        {
            self.InitStandardHUD();
            return;
        }

        InitializeSplitHud(self, hud, ownAcronym);
    }

    private static void InitializeSplitHud(RPlayerController self, RGFxMovieHudExtendable hud, string? ownAcronym)
    {
        if (hud.bCommonElementsInitialised)
        {
            return;
        }

        var acronym = hud.CharacterAcronyms[self.HudMovieSide].ToString();
        if (string.IsNullOrWhiteSpace(acronym))
        {
            acronym = ownAcronym;
            if (string.IsNullOrWhiteSpace(acronym))
            {
                return;
            }
            hud.CharacterAcronyms[self.HudMovieSide] = acronym;
        }

        hud.bCommonElementsInitialised = true;

        var general = new RHudExtensionGeneral(self);
        general.Init(self, "General", "StoryModeHUD.HUD");

        var health = new RHudExtensionHealth(self) { PlayerSideIndex = self.HudMovieSide };
        health.Init(self, "HealthBar", "ModuleHealthBar");

        if (!string.Equals(acronym, "BW", StringComparison.OrdinalIgnoreCase))
        {
            var gadgets = new RHudExtensionGadgets(self) { PlayerSideIndex = self.HudMovieSide };
            gadgets.Init(self, "GadgetSelect", $"ModuleGadgetSelect{acronym}");
        }

        var targets = new RHudExtensionTargets(self) { PlayerSideIndex = self.HudMovieSide };
        targets.Init(self, "Targets", $"ModuleTargets{acronym}");
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.StartInvestigateMovie))]
    private static void StartInvestigateMovieRedirect(RPlayerController self)
    {
        self.StartInvestigateMovie();

        // With two local players, IsSplitscreenPlayer is true even for index
        // zero, so Origins skips the standard investigation HUD. Restore
        // that branch for the primary controller in an active crime scene.
        if (self.Player is not LocalPlayer { ControllerId: 0 }
            || GetCrimeSceneVolume(self) is not { IsValid: true }
            || GetForensicsDevice(self) is not { bDisableForensicHUDMovie: false } device
            || device.RPC?.Ptr != self.Ptr
            || !self.IsSplitscreenPlayer(out var index) || index != 0
            || self.HudMovieNew is not { IsValid: true } hud
            || self.GetGRI() is not { IsValid: true, DetectiveModeJammed: 0 } gri
            || gri.PlayerCharacters_0.CharacterData?.SpecialForensicsHud != null)
        {
            return;
        }

        if (hud.InvestigateMovie is not { IsValid: true })
        {
            var investigate = new RHudExtensionInvestigate(self);
            hud.InvestigateMovie = investigate;
            using var extensionName = new FString(string.Empty);
            using var extensionPath = new FString(string.Empty);
            if (!investigate.Init(self, extensionName, extensionPath))
            {
                hud.InvestigateMovie = null!;
                Debug.LogWarning("Origins could not initialize the primary investigation HUD in split screen.");
                return;
            }
            Debug.LogToHost("Initialized the primary investigation HUD in Origins split screen.");
        }

        hud.SetInvestigateModeAuto();
        device.SetInvestigateMovieInfo();
        self.HudMovieChallenge?.SetFocus(false, false);
        self.PauseMenuMovie?.SetFocus(false, false);
        self.UpdateCrimeSceneInfo();
    }

    private static bool TryGetSplitHudContext(
        RPlayerController self,
        out int splitIndex,
        out int multiplayerIndex,
        out LocalPlayer? localPlayer,
        out RGameRI? gri,
        out string? characterAcronym
    )
    {
        splitIndex = 0;
        multiplayerIndex = 0;
        localPlayer = null;
        gri = null;
        characterAcronym = null;

        if (!s_hasEnteredGame || self == null || !self.IsLocalPlayerController())
        {
            return false;
        }

        localPlayer = self.Player as LocalPlayer;
        if (localPlayer == null || !self.IsSplitscreenPlayer(out splitIndex))
        {
            return false;
        }

        gri = self.GetGRI();
        if (gri == null)
        {
            return false;
        }

        multiplayerIndex = self.GetMultiplayerIndex();
        characterAcronym = GetCharacterAcronym(gri, multiplayerIndex);
        return characterAcronym != null;
    }

    private static string? GetCharacterAcronym(RGameRI? gri, int multiplayerIndex)
    {
        if (gri == null)
        {
            return null;
        }

        return multiplayerIndex switch
        {
            0 => (gri.PlayerCharacters_0.CharacterData?.CharacterAcronym)?.ToString(),
            1 => (gri.PlayerCharacters_1.CharacterData?.CharacterAcronym)?.ToString(),
            2 => (gri.PlayerCharacters_2.CharacterData?.CharacterAcronym)?.ToString(),
            3 => (gri.PlayerCharacters_3.CharacterData?.CharacterAcronym)?.ToString(),
            4 => (gri.PlayerCharacters_4.CharacterData?.CharacterAcronym)?.ToString(),
            5 => (gri.PlayerCharacters_5.CharacterData?.CharacterAcronym)?.ToString(),
            6 => (gri.PlayerCharacters_6.CharacterData?.CharacterAcronym)?.ToString(),
            7 => (gri.PlayerCharacters_7.CharacterData?.CharacterAcronym)?.ToString(),
            _ => null,
        };
    }
}
