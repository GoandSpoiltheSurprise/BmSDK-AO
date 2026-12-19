using System.Globalization;
using System.Numerics;
using System.Reflection;
using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;
using Etkramer.SplitScreen.Rendering;

namespace Etkramer.SplitScreen.World;

// Read-only story diagnostics and opt-in gameplay test commands. The redirect
// delegates every other command to the original console implementation.
[Script]
public sealed class OriginsCoopDebugCommands : Script
{
    private const float DefaultKillRadius = 100f;
    private const float MaximumKillRadius = 100000f;
    private const float SpinDegreesPerSecond = 1440f;
    private const float SpinDurationSeconds = 1f;
    private const int ControllerPawnOffset = 456;
    private const int ControllerCaseFileCameraOffset = 2628;

    private static float s_spinSecondsRemaining;
    private static long s_nextStorySnapshot;

    public override void Main() => Debug.LogToHost(
        "Co-op test commands armed: coop_kill_nearby [radius], coop_spin_p2, coop_story_state. Keyboard: F9, F7, Numpad Decimal."
    );

    public override void OnKeyDown(Keys key)
    {
        if (key == Keys.F9)
        {
            KillNearbyAi(GetPrimaryController(), DefaultKillRadius, null);
        }
        else if (key == Keys.F7)
        {
            ArmPlayerTwoSpin(null);
        }
        else if (key == Keys.Decimal && Environment.TickCount64 >= s_nextStorySnapshot)
        {
            s_nextStorySnapshot = Environment.TickCount64 + 1000;
            LogStoryState(null);
        }
    }

    public override void OnTick()
    {
        if (s_spinSecondsRemaining <= 0f)
        {
            return;
        }

        var deltaSeconds = Math.Clamp(Game.GetDeltaTime(), 0f, 0.1f);
        s_spinSecondsRemaining -= deltaSeconds;

        var controller = GetLocalController(1);
        if (controller is null || !controller.IsValid)
        {
            s_spinSecondsRemaining = 0f;
            Debug.LogWarning("coop_spin_p2 stopped: P2 does not have a valid controller.");
            return;
        }

        // PlayerController.Rotation is the view-rotation input followed by
        // Origins' third-person PlayerCamera. Rotating the pawn here only
        // turned Deathstroke's body and never exercised the screen-space
        // camera artifact this command exists to reproduce.
        var rotation = controller.Rotation;
        rotation.Yaw += SpinDegreesPerSecond * deltaSeconds;
        controller.SetRotation(rotation);
    }

    [Redirect(typeof(_Console), nameof(_Console.ConsoleCommand))]
    private static void ConsoleCommandRedirect(_Console console, FString command)
    {
        var commandText = command.ToString()?.Trim() ?? string.Empty;
        var arguments = commandText.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
        );

        if (arguments.Length > 0 && arguments[0].Equals("coop_kill_nearby", StringComparison.OrdinalIgnoreCase))
        {
            var radius = DefaultKillRadius;
            if (
                arguments.Length > 1
                && (!float.TryParse(arguments[1], NumberStyles.Float, CultureInfo.InvariantCulture, out radius)
                    || !float.IsFinite(radius)
                    || radius <= 0f)
            )
            {
                WriteConsole(console, "Usage: coop_kill_nearby [positive radius in Unreal units]");
                return;
            }

            radius = Math.Min(radius, MaximumKillRadius);
            var controller = console.ConsoleTargetPlayer?.Actor ?? GetPrimaryController();
            KillNearbyAi(controller, radius, console);
            return;
        }

        if (arguments.Length > 0 && arguments[0].Equals("coop_spin_p2", StringComparison.OrdinalIgnoreCase))
        {
            ArmPlayerTwoSpin(console);
            return;
        }

        if (arguments.Length > 0 && arguments[0].Equals("coop_story_state", StringComparison.OrdinalIgnoreCase))
        {
            LogStoryState(console);
            return;
        }

        // Calling the redirected method from inside its redirect deliberately
        // re-enters BmSDK's chain and reaches the original UnrealScript body.
        console.ConsoleCommand(command);
    }

    private static void LogStoryState(_Console? console)
    {
        try
        {
            var gameInfo = Game.GetGameInfo();
            var players = Game.GetEngine().GamePlayers;
            var investigator = gameInfo.mCrimeSceneInvestigation;
            var caseOwner = investigator is { IsValid: true } ? investigator.mPlayerController : null;
            var batwingHandler = gameInfo.BatwingTransitionHandler;
            var transition = batwingHandler is { IsValid: true } ? batwingHandler.BatwingTransition : null;
            Debug.LogToHost(
                $"[coop_story_state] game={DescribeObject(gameInfo)}; localPlayers={players.Count}; "
                + $"batwing={DescribeObject(gameInfo.CurrentBatwing)}; transition={DescribeObject(transition)}; "
                + $"investigation={DescribeObject(investigator)}; caseOwner={DescribeObject(caseOwner)}."
            );

            foreach (var player in players)
            {
                if (player?.Actor is not RPlayerController { IsValid: true } controller)
                {
                    continue;
                }

                var device = SplitScreenHUD.GetForensicsDevice(controller);
                var scanner = device is { IsValid: true }
                    ? $"{DescribeObject(device)}; deviceOwner={DescribeObject(device.RPC)}; "
                        + $"filter={device.bIsInFilterMode}; scanMode={device.bInScanMode}; "
                        + $"scanRequested={device.bScanRequested}; scanTimer={device.ScanTimer:0.000}"
                    : "none";
                Debug.LogToHost(
                    $"[coop_story_state] ControllerId={player.ControllerId}; controller={DescribeObject(controller)}; "
                    + $"pawn={DescribeObject(ReadObjectReference(controller, ControllerPawnOffset))}; "
                    + $"interactable={DescribeObject(controller.InteractableItemActor)}; "
                    + $"lookingAtInteractable={controller.bIsLookingAtInteractableItem}; canUseBatwing={controller.bBatwingUsageEnabled}; "
                    + $"crimeScene={DescribeObject(SplitScreenHUD.GetCrimeSceneVolume(controller))}; "
                    + $"caseCamera={DescribeObject(ReadObjectReference(controller, ControllerCaseFileCameraOffset))}; "
                    + $"lockedForensics={controller.bLockForensics}; "
                    + $"investigateHud={DescribeObject(controller.HudMovieNew?.InvestigateMovie)}; "
                    + $"scanner={scanner}; dialogue={DescribeObject(controller.ActiveDialogueOptions)}."
                );
            }

            if (console is not null)
            {
                WriteConsole(console, "coop_story_state: snapshot written to BmSDK.Host.log.");
            }
        }
        catch (Exception exception)
        {
            Report(console, $"coop_story_state could not read the current world: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static string DescribeObject(GameObject? value) => value is { IsValid: true }
        ? $"{value.GetPathName()}@0x{value.Ptr:X}"
        : "none";

    private static void KillNearbyAi(PlayerController? controller, float radius, _Console? console)
    {
        try
        {
            var centerPawnObject = controller is null
                ? null
                : ReadObjectReference(controller, ControllerPawnOffset);
            if (centerPawnObject is null || !centerPawnObject.IsValid)
            {
                Report(console, "coop_kill_nearby: the executing local player has no valid pawn.");
                return;
            }

            var centerPawn = Wrap<Actor>(centerPawnObject);
            var localPawnPointers = Game.GetEngine().GamePlayers
                .Select(player => player?.Actor)
                .Where(localController => localController is not null)
                .Select(localController => ReadObjectReference(localController!, ControllerPawnOffset))
                .Where(pawn => pawn is { IsValid: true })
                .Select(pawn => pawn!.Ptr)
                .ToHashSet();

            var radiusSquared = radius * radius;
            var center = centerPawn.Location;
            var killed = 0;
            var candidates = Game.FindObjects<RBMPawnAI>().ToArray();
            foreach (var ai in candidates)
            {
                if (
                    !ai.IsValid
                    || ai.Health <= 0
                    || ai.bReallyDead
                    || localPawnPointers.Contains(ai.Ptr)
                    || Vector3.DistanceSquared(center, ai.Location) > radiusSquared
                )
                {
                    continue;
                }

                // Preserve Origins' normal death/evidence/encounter callbacks
                // by entering through TakeDamage instead of deleting actors.
                ai.Health = Math.Max(1, ai.Health);
                ai.TakeDamage(
                    Math.Max(1_000_000, ai.HealthMax + ai.Health + 1),
                    controller,
                    ai.Location,
                    Vector3.Zero,
                    DamageType.StaticClass(),
                    default,
                    centerPawn
                );

                if (ai.Health <= 0 || ai.bReallyDead)
                {
                    killed++;
                }
            }

            Report(
                console,
                $"coop_kill_nearby: killed {killed} AI pawn(s) within {radius:0.##} Unreal units."
            );
        }
        catch (Exception exception)
        {
            Report(
                console,
                $"coop_kill_nearby failed safely: {exception.GetType().Name}: {exception.Message}"
            );
        }
    }

    private static void ArmPlayerTwoSpin(_Console? console)
    {
        var controller = GetLocalController(1);
        if (controller is null || !controller.IsValid)
        {
            Report(console, "coop_spin_p2: spawn P2 first.");
            return;
        }

        s_spinSecondsRemaining = SpinDurationSeconds;
        Report(
            console,
            $"coop_spin_p2: rotating P2's camera at {SpinDegreesPerSecond:0} degrees/second for {SpinDurationSeconds:0.##} second."
        );
    }

    private static PlayerController? GetPrimaryController() => GetLocalController(0);

    private static GameObject? GetLocalPawnObject(int playerIndex)
    {
        var controller = GetLocalController(playerIndex);
        return controller is null
            ? null
            : ReadObjectReference(controller, ControllerPawnOffset);
    }

    private static PlayerController? GetLocalController(int playerIndex)
    {
        var players = Game.GetEngine().GamePlayers;
        return playerIndex >= 0 && playerIndex < players.Count
            ? players[playerIndex]?.Actor
            : null;
    }

    private static GameObject? ReadObjectReference(GameObject owner, int offset) =>
        MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);

    private static T Wrap<T>(GameObject source)
        where T : GameObject
    {
        return (T)Activator.CreateInstance(
            typeof(T),
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            args: [source.Ptr],
            culture: null
        )!;
    }

    private static void Report(_Console? console, string message)
    {
        Debug.LogToHost(message);
        if (console is not null)
        {
            WriteConsole(console, message);
        }
    }

    private static void WriteConsole(_Console console, string message)
    {
        using var line = new FString(message);
        console.OutputTextLine(line);
    }
}
