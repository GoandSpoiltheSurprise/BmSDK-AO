using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.Characters;

// Late-joined local characters are native player pawns, but Story Mode never
// puts them in RGameRI's X-ray actor registry. Register them through the
// engine's own lifecycle instead of constructing a City-era replacement mesh
// or invoking the Online-only multiplayer-aura path.
// Disabled: registration completes successfully but does not produce the
// playable-character skeleton overlay. Keep this isolated experiment out of
// the normal build while the actual pawn X-ray path is traced.
// [Script]
public sealed class PlayableCharacterXrayRegistration : Script
{
    private const int ControllerPawnOffset = 456;
    private static readonly HashSet<nint> s_registeredPawnPointers = [];
    private static DateTime s_nextRegistrationCheckAt = DateTime.MinValue;

    public override void Main() => Debug.LogToHost(
        "Playable-character X-ray registration armed: extra local pawns will use Origins' native X-ray actor lifecycle."
    );

    public override void OnEnterMenu()
    {
        s_registeredPawnPointers.Clear();
        s_nextRegistrationCheckAt = DateTime.MinValue;
    }

    public override void OnTick()
    {
        var now = DateTime.UtcNow;
        if (now < s_nextRegistrationCheckAt)
        {
            return;
        }

        // This is a temporary readiness check only. After a pawn is registered
        // it is never touched again unless it is recreated by travel/respawn.
        s_nextRegistrationCheckAt = now + TimeSpan.FromMilliseconds(500);

        try
        {
            foreach (var localPlayer in Game.GetEngine().GamePlayers)
            {
                if (localPlayer.ControllerId == 0)
                {
                    continue;
                }

                GameObject controller;
                try
                {
                    controller = localPlayer.Actor;
                }
                catch (InvalidCastException)
                {
                    continue;
                }

                var pawn = ReadObjectReference(controller, ControllerPawnOffset);
                if (pawn is null || !s_registeredPawnPointers.Add(pawn.Ptr))
                {
                    continue;
                }

                try
                {
                    Game.GetGameRI().AddXrayActor(Wrap<Actor>(pawn));
                    Debug.LogToHost(
                        $"Registered P{localPlayer.ControllerId + 1} pawn with the native X-ray actor registry: {pawn.GetPathName()}."
                    );
                }
                catch (Exception exception)
                {
                    // Do not mark a pawn complete when the level's GameRI is
                    // still being created; the next bounded readiness pass can
                    // safely try again.
                    s_registeredPawnPointers.Remove(pawn.Ptr);
                    Debug.LogWarning(
                        $"P{localPlayer.ControllerId + 1} X-ray registration deferred: {exception.GetType().Name}: {exception.Message}"
                    );
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Normal during teardown between level and menu transitions.
        }
    }

    private static GameObject? ReadObjectReference(GameObject owner, int offset) =>
        owner is null ? null : MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);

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
}
