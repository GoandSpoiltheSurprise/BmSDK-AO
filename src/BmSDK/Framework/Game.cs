using System.Numerics;
using BmSDK.BmGame;
using BmSDK.Engine;

namespace BmSDK.Framework;

public static partial class Game
{
    private static WorldInfo? s_activeWorldInfo;
    private static GameEngine? s_activeGameEngine;
    private static Function? s_multiplayerXrayAuraFunction;
    private static Function? s_forensicsDeviceIsDetectiveModeFunction;
    private static Function? s_lastFullscreenMovie;
    private static Function? s_stopFullscreenMovie;
    private static Function? s_isFullscreenMoviePlaying;

    /// <summary>Checks whether the controller's full-screen movie player is active.</summary>
    public static unsafe bool IsFullscreenMoviePlaying(RPlayerController controller)
    {
        s_isFullscreenMoviePlaying ??= GameObject.StaticFindObjectChecked<Function>(
            Function.StaticClass(), null, "BmGame.RPlayerController.FSM_IsMoviePlaying", true);
        var playing = 0;
        GameFunctions.ProcessEvent(controller.Ptr, s_isFullscreenMoviePlaying.Ptr, (nint)(&playing), 0);
        return playing != 0;
    }

    /// <summary>Returns the name last reported by Origins' full-screen movie player.</summary>
    public static unsafe string? GetLastFullscreenMovieName()
    {
        s_lastFullscreenMovie ??= GameObject.StaticFindObjectChecked<Function>(
            Function.StaticClass(), null, "Engine.Engine.GetLastMovieName", true);
        var parameters = stackalloc byte[MarshalUtil.GetSizeUnmanaged<FString>()];
        new Span<byte>(parameters, MarshalUtil.GetSizeUnmanaged<FString>()).Clear();
        GameFunctions.ProcessEvent(GetEngine().Ptr, s_lastFullscreenMovie.Ptr, (nint)parameters, 0);
        using var movie = MarshalUtil.ToManaged<FString>((nint)parameters);
        return movie.ToString();
    }

    /// <summary>Requests that Origins' full-screen movie player stop its current movie.</summary>
    public static unsafe void StopFullscreenMovie()
    {
        s_stopFullscreenMovie ??= GameObject.StaticFindObjectChecked<Function>(
            Function.StaticClass(), null, "Engine.Engine.StopMovie", true);
        // The movie can prevent the normal game frame the delayed form waits for.
        var delayUntilRendered = 0;
        GameFunctions.ProcessEvent(GetEngine().Ptr, s_stopFullscreenMovie.Ptr, (nint)(&delayUntilRendered), 0);
    }

    /// <summary>
    /// Enables or disables Origins Online's built-in Detective Mode aura for a
    /// multiplayer pawn.  Unlike the old City overlay approach, this uses the
    /// pawn's own mesh, X-ray material, and life-cycle code.
    /// </summary>
    /// <remarks>
    /// Story pawns do not all implement the multiplayer aura method.  The
    /// ancestry check is deliberately part of this helper so callers cannot
    /// accidentally send the Online-only function to a normal story pawn.
    /// </remarks>
    public static unsafe bool TrySetMultiplayerXrayAura(GameObject? pawn, bool active)
    {
        const string auraOwnerClass = "BmGame.RBMPawnAIAnim";
        const string auraFunctionPath = "BmGame.RBMPawnAIAnim.SetMultiplayerAuraForXray";

        if (pawn is not { IsValid: true } || !IsA(pawn, auraOwnerClass))
        {
            return false;
        }

        try
        {
            s_multiplayerXrayAuraFunction ??= GameObject.StaticFindObjectChecked<Function>(
                Function.StaticClass(),
                null,
                auraFunctionPath,
                true
            );

            // This UFunction has one UE3 bool parameter (four bytes).
            // Initialize every byte instead of relying on an uninitialized
            // stack buffer; the latter can corrupt neighboring X-ray state.
            var parameters = stackalloc byte[sizeof(int)];
            *(int*)parameters = active ? 1 : 0;
            GameFunctions.ProcessEvent(pawn.Ptr, s_multiplayerXrayAuraFunction.Ptr, (nint)parameters, 0);
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning(
                $"Origins Online X-ray aura was unavailable for {pawn.GetPathName()}: {ex.GetType().Name}: {ex.Message}"
            );
            return false;
        }
    }

    /// <summary>
    /// Reads a local player's Detective Mode state without invoking the
    /// generated wrapper's object-table search every time the split-screen
    /// bridge polls it.
    /// </summary>
    public static unsafe bool TryGetDetectiveModeState(
        RForensicsDevice? forensicsDevice,
        out bool active
    )
    {
        active = false;
        if (forensicsDevice is not { IsValid: true })
        {
            return false;
        }

        try
        {
            s_forensicsDeviceIsDetectiveModeFunction ??=
                GameObject.StaticFindObjectChecked<Function>(
                    Function.StaticClass(),
                    null,
                    "BmGame.RForensicsDevice.IsDetectiveMode",
                    true
                );

            // The no-argument function returns one UE3 bool (four bytes).
            var parameters = stackalloc byte[sizeof(int)];
            *(int*)parameters = 0;
            GameFunctions.ProcessEvent(
                forensicsDevice.Ptr,
                s_forensicsDeviceIsDetectiveModeFunction.Ptr,
                (nint)parameters,
                0
            );
            active = *(int*)parameters != 0;
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogWarning(
                $"Could not read Origins Detective Mode state: {ex.GetType().Name}: {ex.Message}"
            );
            return false;
        }
    }

    private static unsafe bool IsA(GameObject target, string classPath)
    {
        Class? currentClass = target.Class;

        // A UE3 class hierarchy is shallow.  The bound prevents a damaged or
        // half-destroyed object from turning a diagnostic check into a loop.
        for (var depth = 0; currentClass is { IsValid: true } && depth < 64; depth++)
        {
            if (string.Equals(currentClass.GetPathName(), classPath, StringComparison.Ordinal))
            {
                return true;
            }

            var superFieldPointer = MarshalUtil.ToManaged<IntPtr>(
                (currentClass.Ptr + GameInfo.MemberOffsets.Struct__SuperField).ToPointer()
            );
            if (superFieldPointer == IntPtr.Zero)
            {
                break;
            }

            currentClass = MarshalUtil.ToManaged<Class>(&superFieldPointer);
        }

        return false;
    }

    /// <summary>
    /// Gets the world info object for the currently-loaded world.
    /// </summary>
    public static WorldInfo GetWorldInfo()
    {
        // IsValid only means "non-null pointer". After a checkpoint retry or
        // level change the cached WorldInfo/GameInfo are destroyed and freed,
        // and dereferencing them (IsClassDefaultObject, Game) raised an
        // uncatchable AccessViolation from any script calling GetGameInfo().
        // Validate the cache through the GObjects table first, which never
        // touches the cached objects' own memory.
        if (s_activeWorldInfo is { IsValid: true } cachedWorldInfo && IsCachedWorldAlive(cachedWorldInfo))
        {
            return cachedWorldInfo;
        }

        s_activeWorldInfo = null;

        // Origins does not expose the City static WorldInfo.GetWorldInfo
        // function in its loaded function table. Locate the active world
        // directly through the verified GObjects table instead.
        foreach (var worldInfo in GameObject.FindObjectsSlow<WorldInfo>())
        {
            if (!worldInfo.IsClassDefaultObject && worldInfo.Game is RGameInfo gameInfo)
            {
                s_activeWorldInfo = worldInfo;
                s_activeWorldInfoIndex = GameObject.ReadObjectIndex(worldInfo.Ptr);
                s_activeGameInfoPtr = gameInfo.Ptr;
                s_activeGameInfoIndex = GameObject.ReadObjectIndex(gameInfo.Ptr);
                return worldInfo;
            }
        }

        throw new InvalidOperationException("Could not locate an active Origins WorldInfo.");
    }

    /// <summary>
    /// Returns the cached WorldInfo only while it is still alive, without the
    /// GObjects rescan GetWorldInfo performs; null while a world is loading.
    /// </summary>
    internal static WorldInfo? TryGetLiveCachedWorldInfo() =>
        s_activeWorldInfo is { IsValid: true } cached && IsCachedWorldAlive(cached) ? cached : null;

    // WorldInfo.Game (Origins generated Engine.WorldInfo layout).
    private const int WorldInfoGameOffset = 1228;
    private static int s_activeWorldInfoIndex = -1;
    private static IntPtr s_activeGameInfoPtr;
    private static int s_activeGameInfoIndex = -1;

    private static unsafe bool IsCachedWorldAlive(WorldInfo cachedWorldInfo)
    {
        if (!GameObject.IsInObjectTable(cachedWorldInfo.Ptr, s_activeWorldInfoIndex))
        {
            return false;
        }

        // The WorldInfo is still live, so its Game field can be read; the
        // GameInfo it points at is checked through the table as well.
        var gameInfoPtr = *(IntPtr*)(cachedWorldInfo.Ptr + WorldInfoGameOffset);
        return gameInfoPtr == s_activeGameInfoPtr
            && GameObject.IsInObjectTable(gameInfoPtr, s_activeGameInfoIndex);
    }

    /// <summary>
    /// Gets the player controller belonging to the local player.
    /// </summary>
    public static RPlayerController GetPlayerController(int controllerId = 0)
    {
        var player = GetGameViewportClient().FindPlayerByControllerId(controllerId);
        return Guard.NotNull(player.Actor as RPlayerController);
    }

    /// <summary>
    /// Gets the pawn currently possessed by the local player controller (returned by <see cref="GetPlayerController"/>).
    /// May be null if the game is currently in the main menu for example.
    /// </summary>
    public static RPawnPlayer? GetPlayerPawn(int controllerId = 0)
    {
        var playerController = GetPlayerController(controllerId);
        return playerController.CombatPawn;
    }

    /// <summary>
    /// Gets (or creates if needed) the cheat manager owned by the local player controller (returned by <see cref="GetPlayerController"/>).
    /// </summary>
    public static RCheatManager GetCheatManager()
    {
        var playerController = GetPlayerController();
        playerController.CheatManager ??= new RCheatManager(playerController);

        return (RCheatManager)playerController.CheatManager;
    }

    /// <summary>
    /// Gets the game info object for the currently-loaded world.
    /// </summary>
    public static RGameInfo GetGameInfo()
    {
        var worldInfo = GetWorldInfo();
        return Guard.NotNull(worldInfo.Game as RGameInfo);
    }

    /// <summary>
    /// Gets the replication info object for the currently-loaded world.
    /// </summary>
    public static RGameRI GetGameRI()
    {
        var worldInfo = GetWorldInfo();
        return Guard.NotNull(worldInfo.GRI as RGameRI);
    }

    /// <summary>
    /// Gets the persistent data object for the currently-loaded world.
    /// </summary>
    public static RPersistentData GetPersistentData()
    {
        var gameInfo = GetGameInfo();
        return Guard.NotNull(gameInfo.PersistentData);
    }

    /// <summary>
    /// Gets the global engine object.
    /// </summary>
    public static GameEngine GetEngine()
    {
        if (
            s_activeGameEngine is { IsValid: true } cachedEngine
            && !cachedEngine.IsClassDefaultObject
        )
        {
            return cachedEngine;
        }

        // As with WorldInfo, avoid the City-only Engine.GetEngine static
        // function and locate the live engine instance directly.
        foreach (var engine in GameObject.FindObjectsSlow<GameEngine>())
        {
            if (!engine.IsClassDefaultObject && engine.GameViewport is RGFxGameViewportClient)
            {
                s_activeGameEngine = engine;
                return engine;
            }
        }

        throw new InvalidOperationException("Could not locate the active Origins GameEngine.");
    }

    /// <summary>
    /// Gets the global viewport client object.
    /// </summary>
    public static RGFxGameViewportClient GetGameViewportClient()
    {
        var engine = GetEngine();
        return Guard.NotNull(engine.GameViewport as RGFxGameViewportClient);
    }

    /// <summary>
    /// Gets the global console object.
    /// </summary>
    public static _Console GetConsole()
    {
        var gameViewport = GetGameViewportClient();
        return Guard.NotNull(gameViewport.ViewportConsole);
    }

    /// <summary>
    /// Gets the time in seconds since the last world tick.
    /// </summary>
    public static float GetDeltaTime()
    {
        var worldInfo = GetWorldInfo();
        return worldInfo.DeltaSeconds;
    }

    /// <summary>
    /// Finds and returns the object with the given path. Will be null if the object hasn't been loaded yet (see <see cref="LoadPackage"/> ).
    /// </summary>
    public static T? FindObject<T>(string pathName)
        where T : GameObject, IGameObject => GameObject.FindObject(pathName, T.StaticClass()) as T;

    /// <summary>
    /// Returns an enumerable containing all objects of the given type.
    /// </summary>
    /// <remarks>
    /// Can be slow, in cases where many objects of the given type exist.
    /// Be careful when using this with common types like <see cref="GameObject"/>  or <see cref="Actor"/>.
    /// </remarks>
    public static IEnumerable<T> FindObjects<T>()
        where T : GameObject => FindObjectsCache.FindObjects<T>();

    /// <summary>
    /// Spawns a new actor of the given type.
    /// </summary>
    public static unsafe Actor SpawnActor(
        Class Class,
        FName Name = default,
        Vector3 Location = default,
        Rotator Rotation = default,
        Actor? Template = null,
        GameObject? Owner = null,
        GameObject? Instigator = null,
        Level? Level = null
    )
    {
        var resPtr = SpawnActorInternal(Class, Name, Location, Rotation, Template, Owner, Instigator, Level);
        return MarshalUtil.ToManaged<Actor>(&resPtr);
    }

    /// <inheritdoc cref="SpawnActor"/>
    [Obsolete("Use `new Actor()` instead")]
    public static T? SpawnActor<T>(
        FName Name = default,
        Vector3 Location = default,
        Rotator Rotation = default,
        Actor? Template = null,
        GameObject? Owner = null,
        GameObject? Instigator = null,
        Level? Level = null
    )
        where T : Actor, IGameObject =>
        SpawnActor(T.StaticClass(), Name, Location, Rotation, Template, Owner, Instigator, Level) as T;

    /// <summary>
    /// Spawns a new actor of the given pawn and character types.
    /// </summary>
    [Obsolete("Use `RBMPawnAI.InitCharacter()` instead")]
    public static TPawn? SpawnCharacter<TPawn, TCharacter>(Vector3 Position, Rotator Rotation)
        where TPawn : RBMPawnAI, IGameObject
        where TCharacter : RCharacter, IGameObject
    {
        return (TPawn)
            RCharacter.StaticCreatePawn(
                Position,
                Rotation,
                null,
                TPawn.StaticClass(),
                TCharacter.StaticClass(),
                true,
                FName.None,
                FName.None
            );
    }

    internal static unsafe IntPtr SpawnActorInternal(
        Class Class,
        FName Name,
        Vector3 Location,
        Rotator Rotation,
        Actor? Template,
        GameObject? Owner,
        GameObject? Instigator,
        Level? Level
    )
    {
        var world = Level is null ? (World)GetWorldInfo().Outer.Outer : (World)Level.Outer;
        var resPtr = GameFunctions.SpawnActor(
            world.Ptr,
            Class.Ptr,
            Name,
            (IntPtr)(&Location),
            (IntPtr)(&Rotation),
            Template?.Ptr ?? 0,
            1,
            0,
            Owner?.Ptr ?? 0,
            Instigator?.Ptr ?? 0,
            1
        );

        Guard.Require(resPtr != 0, "SpawnActor() returned null");
        return resPtr;
    }

    /// <summary>
    /// Loads a package into memory given its .upk file name.
    /// </summary>
    public static unsafe Package? LoadPackage(string filename)
    {
        // Get TCHAR* from string
        fixed (char* filenamePtr = filename)
        {
            // Call native func
            var result = GameFunctions.LoadPackage(0, (IntPtr)filenamePtr, 0);

            // Origins may return a non-package UObject from this native entry
            // while a package is being resolved (notably an AkBank).  Do not
            // turn that unexpected return into an InvalidCastException inside
            // the input handler.  Callers can verify the content they need
            // after this load attempt instead.
            var loaded = MarshalUtil.ToManaged<GameObject>(&result);
            if (loaded is Package package)
            {
                return package;
            }

            if (loaded is { IsValid: true })
            {
                Debug.LogWarning(
                    $"LoadPackage('{filename}') returned {loaded.GetType().Name}, not Package; continuing without a package wrapper."
                );
            }

            return null;
        }
    }
}
