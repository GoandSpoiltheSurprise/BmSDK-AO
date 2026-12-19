using BmSDK;
using BmSDK.BmGame;
using BmSDK.Framework;

namespace Etkramer.SplitScreen;

/// <summary>
/// Loads the cooked character packages selected in mod.toml before a local
/// player is created. Each entry in [options].players maps P2, P3, and P4 in
/// order and contains [ character_package, skin_suffix ].
/// </summary>
[Script]
public sealed class DeathstrokePackagePreload : Script
{
    private sealed record LoadedCharacter(
        FName CharacterName,
        string MeshName,
        RAddContentPlayerCharacter CharacterData,
        RAddContentPlayerCharacterMesh MeshData,
        Class PlayerClass
    );

    private static readonly Dictionary<int, LoadedCharacter> s_characters = [];
    private static bool s_loadAttempted;
    private static TomlTable? s_options;

    public override void Main()
    {
        s_characters.Clear();
        s_loadAttempted = false;
        s_options = Mod.Config["options"] as TomlTable;
        Debug.LogToHost(
            "Alternate-character packages are deferred until an in-game P2 creation request. "
            + "No alternate package is loaded while a story save is loading."
        );
    }

    /// <summary>
    /// Loads the requested character data only after P1's world is live.  In
    /// particular, it must not run from Main: Origins can have a provisional
    /// GameInfo while a save is loading, and forcing a DLC package into that
    /// transition is unsafe.
    /// </summary>
    public static bool TryEnsureAndGet(
        int controllerId,
        out FName characterName,
        out string meshName,
        out RAddContentPlayerCharacter characterData,
        out RAddContentPlayerCharacterMesh meshData
    )
    {
        EnsureConfiguredCharactersLoaded();
        return TryGet(controllerId, out characterName, out meshName, out characterData, out meshData);
    }

    private static bool EnsureConfiguredCharactersLoaded()
    {
        if (s_characters.Count > 0)
        {
            return true;
        }

        if (s_loadAttempted)
        {
            return false;
        }

        s_loadAttempted = true;
        Debug.LogToHost("In-game P2 request received; beginning deferred alternate-character package load.");

        // A script hot reload does not re-run Main, which left s_options null
        // and reported every configured P2-P4 as "no configured character".
        var options = s_options ?? SplitScreen.Instance?.Mod?.Config["options"] as TomlTable;
        if (options is null)
        {
            Debug.LogWarning("No split-screen options table was provided.");
            return false;
        }

        // The Origins alternate-character selection call is not mapped yet.
        // Keep the package loader inert in ordinary co-op runs so it cannot
        // affect P2 creation while that call is being reverse-engineered.
        if (options["experimental_alternate_character_loading"] is not true)
        {
            Debug.LogToHost("Alternate-character preload is disabled pending a verified Origins selection hook.");
            return false;
        }

        if (options["players"] is not TomlArray playerConfigs)
        {
            Debug.LogWarning("No local-player character configuration was provided.");
            return false;
        }

        // Only load character packages that the current local-player limit
        // can use. BmSDK-AO defaults to all four native local slots.
        var configuredLocalPlayerCount = options.TryGetValue("max_local_players", out var maxValue)
            ? Math.Clamp(Convert.ToInt32(maxValue), 2, 4)
            : 4;
        var configuredSecondaryPlayerCount = configuredLocalPlayerCount - 1;
        Debug.LogToHost(
            $"Alternate-character preload is preparing {configuredSecondaryPlayerCount} configured secondary player slot(s)."
        );

        for (var configIndex = 0;
            configIndex < playerConfigs.Count && configIndex < configuredSecondaryPlayerCount;
            configIndex++)
        {
            if (playerConfigs[configIndex] is not TomlArray playerConfig || playerConfig.Count < 2)
            {
                Debug.LogWarning($"Invalid character configuration for P{configIndex + 2}.");
                continue;
            }

            var characterPackageName = Convert.ToString(playerConfig[0]);
            var skinName = Convert.ToString(playerConfig[1]);
            if (string.IsNullOrWhiteSpace(characterPackageName) || string.IsNullOrWhiteSpace(skinName))
            {
                Debug.LogWarning($"Incomplete character configuration for P{configIndex + 2}.");
                continue;
            }

            var meshPackageName = $"{characterPackageName}_{skinName}";
            // Origins can load these files while returning a non-Package
            // UObject (for example an AkBank) from the native loader.  The
            // authoritative success check is therefore the character data
            // object below, not the loader's wrapper type.
            Load(characterPackageName);
            Load(meshPackageName);

            var characterData = FindContent<RAddContentPlayerCharacter>(characterPackageName);
            var meshData = FindContent<RAddContentPlayerCharacterMesh>(meshPackageName);
            if (characterData is null || meshData is null)
            {
                Debug.LogWarning(
                    $"P{configIndex + 2} character '{characterPackageName}' is missing its loaded character or mesh data."
                );
                continue;
            }

            var playerClass = characterData.PlayerClass;
            if (playerClass is null)
            {
                Debug.LogWarning($"Configured P{configIndex + 2} character '{characterPackageName}' has no PlayerClass.");
                continue;
            }

            // The gadget selector movie only contains the panel layout.  Its
            // actual pictograms are imported from a second, character-code
            // based Scaleform package (for example, DKPanelIcons_SF.upk).
            // Story mode does not normally load that package for a secondary
            // player, so the movie falls back to question-mark placeholders.
            // Load and root it alongside the selected player package.
            LoadPanelIcons(characterData.CharacterAcronym.ToString());

            // Keep the actual data used by PlayerCharacters alive. This is
            // more relevant than retaining a package wrapper and also works
            // when Origins returned a non-package object from LoadPackage.
            characterData.AddToRoot();
            meshData.AddToRoot();
            playerClass.AddToRoot();

            Debug.LogToHost(
                $"Configured P{configIndex + 2} PlayerClass: "
                + $"{playerClass.GetPathName()}."
            );

            // Reuse the FName from the character data object, rather than the
            // package.  The package is suffixed "_SF" while the roster needs
            // the exact RAddContentPlayerCharacter object name
            // (Playable_DeathStroke). Origins' FName constructor has not been
            // mapped yet, so preserving this existing UE3 FName is essential.
            s_characters[configIndex + 1] = new LoadedCharacter(
                characterData.Name,
                meshPackageName,
                characterData,
                meshData,
                playerClass
            );
            Debug.LogToHost(
                $"Prepared P{configIndex + 2} character '{characterPackageName}' from configured packages."
            );
        }

        if (s_characters.Count == 0)
        {
            Debug.LogWarning("No alternate character configuration was loaded for this in-game request.");
            return false;
        }

        return true;
    }

    public static bool TryGet(
        int controllerId,
        out FName characterName,
        out string meshName,
        out RAddContentPlayerCharacter characterData,
        out RAddContentPlayerCharacterMesh meshData
    )
    {
        if (s_characters.TryGetValue(controllerId, out var character))
        {
            characterName = character.CharacterName;
            meshName = character.MeshName;
            characterData = character.CharacterData;
            meshData = character.MeshData;
            return true;
        }

        characterName = FName.None;
        meshName = string.Empty;
        characterData = null!;
        meshData = null!;
        return false;
    }

    public static bool TryGetPlayerClass(int controllerId, out Class playerClass)
    {
        if (s_characters.TryGetValue(controllerId, out var character))
        {
            playerClass = character.PlayerClass;
            return true;
        }

        playerClass = null!;
        return false;
    }

    public static bool TryGetCharacterName(int controllerId, out FName characterName)
    {
        if (s_characters.TryGetValue(controllerId, out var character))
        {
            characterName = character.CharacterName;
            return true;
        }

        characterName = FName.None;
        return false;
    }

    private static T? FindContent<T>(string packageName)
        where T : GameObject, IGameObject
    {
        var packagePrefix = $"{packageName}.";
        // These Origins add-content packages name their exported record after
        // the package (for example
        // Playable_DeathStroke.Playable_DeathStroke).  Prefer that exact
        // native lookup.  A broad GObjects scan can miss a just-loaded
        // RAddContentPlayerCharacter while correctly seeing its mesh record,
        // which would silently downgrade P2 to Batman.
        var content = Game.FindObject<T>($"{packageName}.{packageName}");
#pragma warning disable CS0618 // a one-time scan after a just-loaded package
        content ??= GameObject.FindObjectsSlow<T>()
            .FirstOrDefault(candidate =>
                candidate.GetPathName().StartsWith(packagePrefix, StringComparison.OrdinalIgnoreCase)
            );
#pragma warning restore CS0618

        Debug.LogToHost(
            $"Configured content lookup '{packageName}' ({typeof(T).Name}): "
            + $"{(content is null ? "not found" : content.GetPathName())}."
        );
        return content;
    }

    private static void LoadPanelIcons(string? characterAcronym)
    {
        if (string.IsNullOrWhiteSpace(characterAcronym))
        {
            Debug.LogWarning("Configured character has no acronym; no gadget-icon package can be selected.");
            return;
        }

        // Origins' base/DLC packages use this exact convention.  This also
        // lets a community character participate without hard-coding its
        // name, as long as it supplies <Acronym>PanelIcons_SF.upk.
        var packageName = $"{characterAcronym}PanelIcons";
        Load(packageName, required: false);
        Debug.LogToHost(
            $"Gadget icon load requested for '{characterAcronym}': {packageName}_SF.upk."
        );
    }

    private static void Load(string packageName, bool required = true)
    {
        // Origins' native loader takes a cooked file name here. Its internal
        // resolver derives the package object name after opening that file.
        var filename = Path.Combine(
            FileUtils.GetGamePath(),
            "CookedPCConsole",
            $"{packageName}_SF.upk"
        );

        if (!File.Exists(filename))
        {
            if (required)
            {
                Debug.LogWarning($"Configured character package was not found: '{filename}'.");
            }
            return;
        }

        var package = Game.LoadPackage(filename);
        Debug.LogToHost(
            $"Character preload '{filename}': package=0x{package?.Ptr ?? 0:X8}."
        );
    }
}
