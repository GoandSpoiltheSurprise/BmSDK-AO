using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.Characters;

/// <summary>
/// Origins adaptation of City's SplitScreenCharacter script.
///
/// A secondary local player must have both a complete PlayerCharacters entry
/// and a matching GetPlayerCharacterIndex result. Changing only the pawn class
/// creates the correct weapons but bypasses the game's normal body-mesh setup.
/// This route leaves the native pawn and mesh lifecycle intact.
/// </summary>
[Script]
public sealed class OriginsSplitScreenCharacter : Script
{
    // Engine.LocalPlayer.Actor — verified from Origins' generated wrapper.
    // Read it as a raw UObject because a save transition can briefly expose a
    // controller subclass not present in the generated managed type map.
    private const int LocalPlayerControllerOffset = 48;
    private static bool s_installationLogged;

    public override void Main() => LogInstallation();

    public static void LogInstallation()
    {
        if (s_installationLogged)
        {
            return;
        }

        s_installationLogged = true;
        Debug.LogToHost(
            "Installed the Origins character-slot route: each configured P2+ entry is written "
            + "to RGameRI.PlayerCharacters and selected by its multiplayer index."
        );
    }

    private static bool IsEnabled() =>
        SplitScreen.Instance.Options["experimental_alternate_character_loading"] is true;

    private static int FindLocalPlayerSlot(GameObject controller)
    {
        try
        {
            var localPlayers = Game.GetEngine().GamePlayers;
            for (var index = 0; index < localPlayers.Count; index++)
            {
                var localPlayer = localPlayers[index];
                var localController = MarshalUtil.ToManaged<GameObject>(
                    localPlayer.Ptr + LocalPlayerControllerOffset
                );

                if (localController?.Ptr == controller.Ptr)
                {
                    return localPlayer.ControllerId;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // During initial save travel, returning P1's known slot is safer
            // than issuing a nested UnrealScript query from this redirect.
        }
        catch (InvalidCastException)
        {
            // Origins may leave a stale LocalPlayer UObject in the array for
            // one frame while the save restores its player controller.
        }

        return 0;
    }

    /// <summary>
    /// Populates the exact native roster entry used by RPawnPlayer.GetPlayerConfig.
    /// This is intentionally called after P1's world is live and immediately
    /// before CreatePlayer, rather than during save-game startup.
    /// </summary>
    public static bool PrepareConfiguredSlotForLocalPlayer(int slot) =>
        PrepareConfiguredSlot(slot, null, null);

    /// <summary>
    /// Same preparation on explicit objects. A shared checkpoint retry calls
    /// this from the new RGameInfo's PreBeginPlay, where Game.GetGameInfo()
    /// may still resolve the torn-down world.
    /// </summary>
    public static bool PrepareConfiguredSlot(int slot, RGameInfo? targetGameInfo, RGameRI? targetGameRI)
    {
        if (!IsEnabled())
        {
            return false;
        }

        if (!DeathstrokePackagePreload.TryGet(
                slot,
                out var characterName,
                out var meshName,
                out var characterData,
                out var meshData
            ))
        {
            Debug.LogWarning($"P{slot + 1} has no loaded character package for the native slot route.");
            return false;
        }

        var gameRI = targetGameRI ?? Game.GetGameRI();
        if (gameRI is null || !gameRI.IsValid || slot is < 1 or >= 8)
        {
            Debug.LogWarning($"P{slot + 1} cannot receive a native character slot right now.");
            return false;
        }

        // Do this only after P1 has fully loaded and immediately before the
        // native CreatePlayer call.  Auto-attaching during the front end made
        // Origins intercept P1's own restore-time selection query and caused
        // the save-load crash we just bisected.
        if (!EnsureCharacterIndexRedirectForCurrentGame(targetGameInfo))
        {
            return false;
        }

        // This is the same data contract as the City co-op mod's
        // SplitScreenCharacter: character and mesh names identify the
        // selection, while Origins' generated struct also lets us retain the
        // already-resolved package objects. Keeping both means the native
        // player setup does not need to load an object during the spawn tick.
        gameRI.PlayerCharacters[slot] = new RGameRI.FLoadedPlayerCharacter
        {
            CharacterData = characterData,
            MeshData = meshData,
            CharacterName = characterName,
            MeshName = meshName,
            DamageLevel = 0,
            LoadingObject = null!,
        };

        Debug.LogToHost(
            $"P{slot + 1} native slot configured: character='{characterName}', mesh='{meshName}', "
            + $"character-data=0x{characterData.Ptr:X8}, mesh-data=0x{meshData.Ptr:X8}."
        );
        return true;
    }

    private static bool EnsureCharacterIndexRedirectForCurrentGame(RGameInfo? targetGameInfo)
    {
        try
        {
            var gameInfo = targetGameInfo ?? Game.GetGameInfo();
            if (!gameInfo.IsValid)
            {
                Debug.LogWarning("Cannot install the deferred character route: RGameInfo is not valid.");
                return false;
            }

            if (!gameInfo.HasScriptComponent<GameInfoComponent>())
            {
                gameInfo.AttachScriptComponent<GameInfoComponent>();
                Debug.LogToHost(
                    "Installed the deferred RGameInfo character-index route after P1 finished loading."
                );
            }

            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"Could not install the deferred character route: {ex.Message}");
            return false;
        }
    }

    // This component must never be auto-attached: Origins calls this native
    // function while P1 is still being restored from a save.  The component
    // is installed explicitly, immediately before a secondary player is
    // created, once the loaded RGameInfo instance is stable.
    [ScriptComponent]
    public sealed class GameInfoComponent : ScriptComponent<RGameInfo>
    {
        /// <summary>
        /// City's co-op mod relies on this redirect: Origins otherwise maps
        /// every late local player back to slot zero. Do not make an
        /// UnrealScript call from inside this redirect: during a save load,
        /// IsSplitscreenPlayer can re-enter the ProcessInternal dispatcher
        /// before P1 has been fully restored. The LocalPlayer records already
        /// hold the exact controller-to-slot mapping we need.
        /// The parameter is marshalled as a plain GameObject: after a shared
        /// checkpoint retry this component is re-attached before the native
        /// respawn, and a reload can briefly expose a controller subclass that
        /// the generated map cannot cast to Controller.
        /// </summary>
        [ComponentRedirect(nameof(RGameInfo.GetPlayerCharacterIndex))]
        public int GetPlayerCharacterIndex(GameObject controller)
        {
            var slot = controller is null ? 0 : FindLocalPlayerSlot(controller);
            if (slot > 0 && _loggedSlots.Add(slot))
            {
                Debug.LogToHost($"Character-index route on GameInfo 0x{Owner.Ptr:X8}: P{slot + 1} -> slot {slot}.");
            }

            return slot;
        }

        private readonly HashSet<int> _loggedSlots = [];
    }
}
