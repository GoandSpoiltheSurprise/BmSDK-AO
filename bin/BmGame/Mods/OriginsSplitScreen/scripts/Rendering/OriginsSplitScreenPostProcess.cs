using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.Rendering;

// Apply Arkham City's bmSDK post-process strategy to Origins: suppress the
// shared Bloom/DOF paths in split-screen while RockOn motion blur stays active.
[Script]
public sealed class OriginsSplitScreenPostProcess : Script
{
    private const float SplitScreenCameraRotationThreshold = 10f;
    private const int PlayerControllerPlayerCameraOffset = 880;
    private const int WorldInfoHighestPostProcessVolumeOffset = 920;
    private const int PostProcessVolumeNextLowerPriorityOffset = 920;
    private const int ThirdPersonCameraDofManagerOffset = 11268;
    private const int ThirdPersonCameraMotionBlurEffectOffset = 13692;
    private const int ThirdPersonCameraUberEffectOffset = 13696;
    private static bool s_refreshRequested = true;
    private static nint s_worldInfoPointer;
    private static bool s_logged;
    private static readonly HashSet<nint> s_loggedRockOnEffects = [];
    private static readonly HashSet<nint> s_loggedMotionBlurCorrections = [];
    private static readonly HashSet<nint> s_loggedRotationThresholdCorrections = [];

    public override void Main()
    {
        Debug.LogToHost(
            "RockOn remains enabled; City-style Bloom/DOF suppression will preserve motion blur."
        );
    }

    public static void RequestRefresh()
    {
        s_refreshRequested = true;
    }

    public override void OnTick()
    {
        if (!s_refreshRequested)
        {
            return;
        }

        s_refreshRequested = false;

        GameEngine engine;
        try
        {
            engine = Game.GetEngine();
        }
        catch (InvalidOperationException)
        {
            return;
        }

        if (engine.GamePlayers.Count < 2)
        {
            return;
        }

        // This is Arkham City's bmSDK strategy: suppress the shared Bloom and
        // DOF paths that bleed between local views, while leaving RockOn's
        // motion-blur settings and object visibility completely untouched.
        var worldInfo = Game.GetWorldInfo();
        if (worldInfo.Ptr != s_worldInfoPointer)
        {
            s_worldInfoPointer = worldInfo.Ptr;
        }

        var volumeObject = ReadObjectReference(
            worldInfo,
            WorldInfoHighestPostProcessVolumeOffset
        );
        while (volumeObject is not null)
        {
            var volume = Wrap<PostProcessVolume>(volumeObject);
            var nextVolumeObject = ReadObjectReference(
                volume,
                PostProcessVolumeNextLowerPriorityOffset
            );
            var settings = volume.Settings;
            if (RequiresBloomOrDofSuppression(settings))
            {
                DisableBloomAndDof(ref settings);
                volume.Settings = settings;
            }
            volumeObject = nextVolumeObject;
        }

        float? primaryMotionBlurAmount = null;
        foreach (var player in engine.GamePlayers)
        {
            PlayerController? controller;
            try
            {
                controller = player.Actor;
            }
            catch (InvalidCastException)
            {
                continue;
            }

            if (controller is null)
            {
                continue;
            }

            var cameraObject = MarshalUtil.ToManaged<GameObject>(
                controller.Ptr + PlayerControllerPlayerCameraOffset
            );
            if (cameraObject is null)
            {
                continue;
            }

            var camera = Wrap<R3rdPersonCamera>(cameraObject);
            var motionBlurEffect = ReadRockOnEffect(
                camera,
                ThirdPersonCameraMotionBlurEffectOffset
            );
            if (motionBlurEffect is not null)
            {
                LogRockOnSettings(motionBlurEffect, "MotionBlurEffect");
                ClampSplitScreenCameraRotationBlur(motionBlurEffect, "MotionBlurEffect");
                if (primaryMotionBlurAmount is null)
                {
                    primaryMotionBlurAmount = motionBlurEffect.MotionBlurAmount;
                }
                else if (MathF.Abs(
                    motionBlurEffect.MotionBlurAmount - primaryMotionBlurAmount.Value
                ) > 0.0001f)
                {
                    var originalAmount = motionBlurEffect.MotionBlurAmount;
                    motionBlurEffect.MotionBlurAmount = primaryMotionBlurAmount.Value;
                    if (s_loggedMotionBlurCorrections.Add(motionBlurEffect.Ptr))
                    {
                        Debug.LogToHost(
                            $"Synchronized split-screen RockOn MotionBlurAmount "
                            + $"for 0x{motionBlurEffect.Ptr:X}: "
                            + $"{originalAmount:R} -> {primaryMotionBlurAmount.Value:R}."
                        );
                    }
                }
            }

            var dofManagerObject = ReadObjectReference(
                camera,
                ThirdPersonCameraDofManagerOffset
            );
            if (dofManagerObject is not null)
            {
                var dofManager = Wrap<RDOFManager>(dofManagerObject);
                // Detective Mode and gameplay cameras can restore these
                // values after the first split-screen setup. Reapply only
                // when that happens. Calling ResetBlurs on this maintenance path caused
                // visible 150-250 ms stalls during fast camera motion.
                var dof = dofManager.Dof;
                var oldDof = dofManager.OldDof;
                if (dofManager.ChangedDof
                    || RequiresDofSuppression(dof)
                    || RequiresDofSuppression(oldDof))
                {
                    // ResetBlurs is a reflected UFunction and measured
                    // 150-250 ms on the game thread. The same suppression is
                    // achieved by writing the already-read structs directly.
                    dofManager.Dof = DisableDof(dof);
                    dofManager.OldDof = DisableDof(oldDof);
                    dofManager.ChangedDof = false;
                }
            }

            if (camera.ResonatorScreenScene_DOFNear != 0f)
                camera.ResonatorScreenScene_DOFNear = 0f;
            if (camera.ResonatorScreenScene_DOFFar != 0f)
                camera.ResonatorScreenScene_DOFFar = 0f;
            if (camera.ResonatorScreenScene_DOFFalloff != 0f)
                camera.ResonatorScreenScene_DOFFalloff = 0f;
            if (camera.ResonatorScreenScene_DOFRadius != 0f)
                camera.ResonatorScreenScene_DOFRadius = 0f;
            if (camera.ResonatorScreenScene_DOFDistance != 0f)
                camera.ResonatorScreenScene_DOFDistance = 0f;

            var uberEffect = ReadRockOnEffect(camera, ThirdPersonCameraUberEffectOffset);
            if (uberEffect is not null)
            {
                LogRockOnSettings(uberEffect, "UberEffect");
                ClampSplitScreenCameraRotationBlur(uberEffect, "UberEffect");
            }
        }

        if (!s_logged)
        {
            s_logged = true;
            Debug.LogToHost(
                "Applied City-style split-screen Bloom/DOF suppression; RockOn motion blur remains enabled."
            );
        }
    }

    [Redirect(typeof(RPlayerController), nameof(RPlayerController.ToggleForensicMode))]
    private static void ToggleForensicModeRedirect(RPlayerController self)
    {
        self.ToggleForensicMode();
        RequestRefresh();
    }

    private static void DisableBloomAndDof(
        ref PostProcessVolume.FPostProcessSettings settings
    )
    {
        settings.bOverride_EnableBloom = true;
        settings.bEnableBloom = false;
        settings.bOverride_Bloom_Scale = true;
        settings.Bloom_Scale = 0f;

        settings.bOverride_EnableDOF = true;
        settings.bEnableDOF = false;
        settings.bOverride_bEnableHighQualityDOF = true;
        settings.bEnableHighQualityDOF = false;
        settings.bOverride_DOF_MaxNearBlurAmount = true;
        settings.DOF_MaxNearBlurAmount = 0f;
        settings.bOverride_DOF_MaxFarBlurAmount = true;
        settings.DOF_MaxFarBlurAmount = 0f;
        settings.bOverride_DOF_MinBlurAmount = true;
        settings.DOF_MinBlurAmount = 0f;
        settings.bOverride_DOF_BlurKernelSize = true;
        settings.DOF_BlurKernelSize = 0f;
    }

    private static bool RequiresBloomOrDofSuppression(
        PostProcessVolume.FPostProcessSettings settings
    ) =>
        !settings.bOverride_EnableBloom
        || settings.bEnableBloom
        || !settings.bOverride_Bloom_Scale
        || settings.Bloom_Scale != 0f
        || !settings.bOverride_EnableDOF
        || settings.bEnableDOF
        || !settings.bOverride_bEnableHighQualityDOF
        || settings.bEnableHighQualityDOF
        || !settings.bOverride_DOF_MaxNearBlurAmount
        || settings.DOF_MaxNearBlurAmount != 0f
        || !settings.bOverride_DOF_MaxFarBlurAmount
        || settings.DOF_MaxFarBlurAmount != 0f
        || !settings.bOverride_DOF_MinBlurAmount
        || settings.DOF_MinBlurAmount != 0f
        || !settings.bOverride_DOF_BlurKernelSize
        || settings.DOF_BlurKernelSize != 0f;

    private static bool RequiresDofSuppression(RDOFManager.FDofStruct dof) =>
        dof.bEnableDOF
        || dof.MaxNearBlurAmount != 0f
        || dof.MaxFarBlurAmount != 0f
        || dof.BlurKernelSize != 0f;

    private static RDOFManager.FDofStruct DisableDof(RDOFManager.FDofStruct dof)
    {
        dof.bEnableDOF = false;
        dof.MaxNearBlurAmount = 0f;
        dof.MaxFarBlurAmount = 0f;
        dof.BlurKernelSize = 0f;
        return dof;
    }

    private static RockOn? ReadRockOnEffect(R3rdPersonCamera camera, int effectOffset)
    {
        var effectObject = ReadObjectReference(camera, effectOffset);
        return effectObject is null ? null : Wrap<RockOn>(effectObject);
    }

    private static void LogRockOnSettings(RockOn effect, string effectName)
    {
        if (!s_loggedRockOnEffects.Add(effect.Ptr))
            return;

        Debug.LogToHost(
            $"RockOn {effectName} 0x{effect.Ptr:X}: "
            + $"MaxVelocity={effect.MaxVelocity:R}; "
            + $"MotionBlurAmount={effect.MotionBlurAmount:R}; "
            + $"FullMotionBlur={effect.FullMotionBlur}; "
            + $"CameraRotationThreshold={effect.CameraRotationThreshold:R}; "
            + $"CameraTranslationThreshold={effect.CameraTranslationThreshold:R}; "
            + $"SoftEdgeKernel={effect.MotionBlurSoftEdgeKernelSize:R}."
        );
    }

    private static void ClampSplitScreenCameraRotationBlur(
        RockOn effect,
        string effectName
    )
    {
        var restoredFullMotionBlur = !effect.FullMotionBlur;
        if (restoredFullMotionBlur)
            effect.FullMotionBlur = true;

        if (!restoredFullMotionBlur
            && effect.CameraRotationThreshold <= SplitScreenCameraRotationThreshold)
            return;

        var originalThreshold = effect.CameraRotationThreshold;
        // Preserve FullMotionBlur and RockOn's velocity/object blur. Only
        // reject camera rotations large enough to expose empty texels in the
        // shared split-screen scene target and leave dark screen remnants.
        effect.CameraRotationThreshold = SplitScreenCameraRotationThreshold;
        if (s_loggedRotationThresholdCorrections.Add(effect.Ptr))
        {
            Debug.LogToHost(
                $"Clamped split-screen RockOn camera-rotation blur threshold for "
                + $"{effectName} 0x{effect.Ptr:X}: {originalThreshold:R} -> "
                + $"{SplitScreenCameraRotationThreshold:R}; FullMotionBlur=True."
            );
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

    private static GameObject? ReadObjectReference(GameObject owner, int offset) =>
        MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);
}
