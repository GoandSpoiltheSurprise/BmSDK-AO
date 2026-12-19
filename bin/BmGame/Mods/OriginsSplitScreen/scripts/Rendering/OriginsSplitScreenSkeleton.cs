using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.Rendering;

/// <summary>
/// Adds an Origins bone-overlay mesh to each live local-player pawn. This is
/// intentionally a bounded player probe rather than an RPawnPlayer
/// ScriptComponent: package-local playable classes do not always enter the
/// generated RPawnPlayer PostBeginPlay redirect.
/// </summary>
[Script]
public sealed class OriginsSplitScreenSkeleton : Script
{
    private const int ControllerPawnOffset = 456;
    private const int PawnMeshOffset = 900;
    private const int PrimitiveVisibilityFlagsOffset = 400;
    private const int PrimitiveDepthPriorityGroupOffset = 433;
    private const string ForensicBoneMaterialPath = "VFX_Forensics.xray.xrayBone_MASTER";

    private static readonly TimeSpan ProbeRetryInterval = TimeSpan.FromSeconds(2);
    private const int MaximumProbeAttemptsPerPawn = 3;
    private static readonly Dictionary<nint, SkeletalMeshComponent> s_componentsByPawn = [];
    private static readonly Dictionary<nint, int> s_probeAttemptsByPawn = [];
    private static readonly HashSet<nint> s_loggedResolutionFailures = [];
    private static readonly HashSet<string> s_packageLoadAttempts = new(
        StringComparer.OrdinalIgnoreCase
    );
    private static readonly HashSet<string> s_objectLoadDiagnostics = new(
        StringComparer.OrdinalIgnoreCase
    );
    private static DateTime s_nextProbeAt = DateTime.MinValue;
    private static bool s_probeRequested = true;
    private static bool s_loggedFirstProbe;
    private static bool s_loggedViewportReady;

    private sealed record SkeletonAsset(
        string Role,
        string? CookedFilename,
        params string[] ObjectPaths
    );

    // These meshes use each player's native body rig, so ParentBoneMap can
    // bind one-to-one instead of guessing at a shared rig. Deathstroke's
    // overlay lives in a separate cooked package copy so importing it cannot
    // alter the materials on his canonical playable body package.
    private static readonly SkeletonAsset BatmanSkeleton = new(
        "Batman imported native-rig skeleton",
        "Playable_Batman_Std_SF.upk",
        "Skeletons.Mesh.Batman_Skeleton_Skin",
        "Playable_Batman_Std_SF.Skeletons.Mesh.Batman_Skeleton_Skin",
        "Playable_Batman_Std_SF.Batman_Skeleton_Origins",
        "Batman_Skeleton_Origins"
    );

    private static readonly SkeletonAsset DeathstrokeSkeleton = new(
        "Deathstroke imported native-rig skeleton",
        "Playable_DeathStroke_SkeletonOverlay_SF.upk",
        "DLC_Deathstroke_OZ.Mesh.Deathstroke_Skeleton_Skin",
        "Playable_DeathStroke_SkeletonOverlay_SF.DLC_Deathstroke_OZ.Mesh.Deathstroke_Skeleton_Skin",
        "DLC_Deathstroke_OZ.Mesh.Deathstroke_Skeleton_Origins",
        "Playable_DeathStroke_SkeletonOverlay_SF.DLC_Deathstroke_OZ.Mesh.Deathstroke_Skeleton_Origins",
        "Deathstroke_Skeleton_Origins"
    );

    private static readonly SkeletonAsset JokerSkeleton = new(
        "Joker",
        "Playable_Batman_WorstNight_SF.upk",
        "Playable_Batman_WorstNight_SF.Skeletons.Mesh.Joker_Skeleton",
        "Skeletons.Mesh.Joker_Skeleton"
    );

    // The complete Origins cooked-package scan found no Batman_Skeleton_Skin
    // or Robin_Skeleton export. BmGame does contain this always-loaded
    // humanoid bone overlay, so it is the explicit compatibility fallback for
    // playable characters without a dedicated exported overlay.
    private static readonly SkeletonAsset SharedHumanoidSkeleton = new(
        "shared Origins humanoid fallback",
        null,
        "BmGame.Skeletons.Mesh.Joker_Thug_Skeleton_Skin",
        "Skeletons.Mesh.Joker_Thug_Skeleton_Skin"
    );

    public override void Main()
    {
        ResetProbeState();
        Debug.LogToHost(
            "Origins local-player skeleton renderer armed. It discovers live controller pawns directly and verifies the native component attachment."
        );
    }

    public override void OnEnterMenu() => ResetProbeState();

    public static void RequestProbe()
    {
        s_probeRequested = true;
        s_nextProbeAt = DateTime.MinValue;
    }

    public override void OnTick()
    {
        var now = DateTime.UtcNow;
        if (!s_probeRequested || now < s_nextProbeAt)
        {
            return;
        }

        s_probeRequested = false;
        var needsRetry = false;

        try
        {
            if (!s_loggedFirstProbe)
            {
                s_loggedFirstProbe = true;
                Debug.LogToHost("Origins skeleton first bounded player probe entered.");
            }

            if (!s_loggedViewportReady)
            {
                s_loggedViewportReady = true;
                Debug.LogToHost("Origins skeleton probe resolved the live local-player roster.");
            }

            // FindPlayerByControllerId is a reflected UE3 call that cost
            // about 20 ms per slot. Reading the already-mapped GamePlayers
            // array avoids four ProcessEvent calls on every probe.
            foreach (var localPlayer in Game.GetEngine().GamePlayers)
            {
                var controllerId = localPlayer.ControllerId;

                GameObject controller;
                try
                {
                    controller = localPlayer.Actor;
                }
                catch (InvalidCastException)
                {
                    needsRetry = true;
                    continue;
                }

                var pawnObject = ReadObjectReference(controller, ControllerPawnOffset);
                if (pawnObject is null || !pawnObject.IsValid)
                {
                    needsRetry = true;
                    continue;
                }

                if (s_componentsByPawn.TryGetValue(pawnObject.Ptr, out var existing))
                {
                    if (existing is { IsValid: true } && existing.bAttached)
                    {
                        continue;
                    }

                    s_componentsByPawn.Remove(pawnObject.Ptr);
                }

                var attempts = s_probeAttemptsByPawn.GetValueOrDefault(pawnObject.Ptr);
                if (attempts >= MaximumProbeAttemptsPerPawn)
                {
                    continue;
                }

                s_probeAttemptsByPawn[pawnObject.Ptr] = attempts + 1;
                TryAttach(controllerId, pawnObject);
                if (!s_componentsByPawn.ContainsKey(pawnObject.Ptr)
                    && attempts + 1 < MaximumProbeAttemptsPerPawn)
                {
                    needsRetry = true;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Expected while the viewport and world are changing.
            needsRetry = true;
        }
        catch (Exception exception)
        {
            Debug.LogWarning(
                $"Origins skeleton player probe failed safely: {exception.GetType().Name}: {exception.Message}"
            );
        }

        if (needsRetry)
        {
            s_probeRequested = true;
            s_nextProbeAt = now + ProbeRetryInterval;
        }
    }

    private static void TryAttach(int controllerId, GameObject pawnObject)
    {
        try
        {
            Debug.LogToHost(
                $"Origins skeleton attach attempt for P{controllerId + 1}: pawn={Describe(pawnObject)}; class={DescribeClass(pawnObject)}."
            );
            var pawn = Wrap<RPawnPlayer>(pawnObject);
            // Pawn.Mesh is a generated ComponentProperty at +0x384 in this
            // Origins build. Read the pointer without asking the SDK to infer
            // the package-local component subclass: hierarchy inference on a
            // runtime-only class was the native crash immediately following
            // the attach-attempt log.
            var parentPointer = ReadObjectPointer(pawnObject, PawnMeshOffset);
            if (parentPointer == nint.Zero)
            {
                LogResolutionFailureOnce(
                    pawnObject,
                    $"P{controllerId + 1} has no valid primary SkeletalMeshComponent at pawn+0x{PawnMeshOffset:X}."
                );
                return;
            }

            var parentMesh = Wrap<SkeletalMeshComponent>(parentPointer);
            Debug.LogToHost(
                $"Origins skeleton P{controllerId + 1} parent mesh resolved directly: 0x{parentMesh.Ptr:X8}."
            );
            var skeleton = ResolveSkeleton(controllerId, pawnObject, out var resolution);
            if (skeleton is null)
            {
                LogResolutionFailureOnce(
                    pawnObject,
                    $"P{controllerId + 1} could not resolve an exported detective skeleton for {Describe(pawnObject)}."
                );
                return;
            }
            Debug.LogToHost(
                $"Origins skeleton P{controllerId + 1} asset resolved: {skeleton.GetPathName()} ({resolution})."
            );

            // Match Arkham City's SplitScreenSkeleton process: construct a
            // clean player-owned component, assign the skeleton, configure
            // X-ray rendering, bind it to the player's animation, and attach.
            // Origins' StaticConstructObject has one extra trailing argument;
            // the SDK binding supplies it so this same constructor is safe.
            Debug.LogToHost(
                $"Origins skeleton P{controllerId + 1} constructing clean City-style SkeletalMeshComponent with pawn outer."
            );
            var meshComponent = new SkeletalMeshComponent(pawn);
            if (meshComponent is null || !meshComponent.IsValid)
            {
                throw new InvalidOperationException(
                    "City-style SkeletalMeshComponent construction returned no valid component."
                );
            }
            Debug.LogToHost(
                $"Origins skeleton P{controllerId + 1} clean component constructed: 0x{meshComponent.Ptr:X8}."
            );
            meshComponent.SetSkeletalMesh(skeleton);
            Debug.LogToHost(
                $"Origins skeleton P{controllerId + 1} mesh assigned; parentBoneMap={meshComponent.ParentBoneMap.Count}."
            );
            ApplyForensicBoneMaterial(controllerId, meshComponent, skeleton);
            meshComponent.SetDepthBias(CreateCityDepthBias());
            Debug.LogToHost($"Origins skeleton P{controllerId + 1} depth bias assigned.");
            meshComponent.SetDepthPriorityGroup(
                Scene.ESceneDepthPriorityGroup.SDPG_HighlightXray
            );
            Debug.LogToHost($"Origins skeleton P{controllerId + 1} X-ray depth group assigned.");
            meshComponent.SetParentAnimComponent(parentMesh);
            Debug.LogToHost(
                $"Origins skeleton P{controllerId + 1} parent animation assigned; parentBoneMap={meshComponent.ParentBoneMap.Count}."
            );
            meshComponent.SetOnlyXraySee(true);
            Debug.LogToHost($"Origins skeleton P{controllerId + 1} OnlyXraySee assigned.");
            meshComponent.SetOwnerNoSee(true);
            Debug.LogToHost($"Origins skeleton P{controllerId + 1} OwnerNoSee assigned.");
            Wrap<Actor>(pawnObject).AttachComponent(meshComponent);
            Debug.LogToHost($"Origins skeleton P{controllerId + 1} AttachComponent returned.");

            if (!meshComponent.bAttached)
            {
                throw new InvalidOperationException(
                    "Actor.AttachComponent returned without setting ActorComponent.bAttached."
                );
            }

            s_componentsByPawn[pawnObject.Ptr] = meshComponent;
            s_loggedResolutionFailures.Remove(pawnObject.Ptr);

            var flags = MarshalUtil.ToManaged<int>(
                meshComponent.Ptr + PrimitiveVisibilityFlagsOffset
            );
            var depthPriorityGroup = MarshalUtil.ToManaged<byte>(
                meshComponent.Ptr + PrimitiveDepthPriorityGroupOffset
            );
            Debug.LogToHost(
                $"Origins skeleton native attach confirmed for P{controllerId + 1}: "
                + $"pawn={Describe(pawnObject)}; pawnClass={DescribeClass(pawnObject)}; "
                + $"asset={skeleton.GetPathName()}; resolution={resolution}; "
                + $"component=0x{meshComponent.Ptr:X8}; parentAnim=0x{parentMesh.Ptr:X8}; "
                + $"attached={meshComponent.bAttached}; onlyXray={(flags & 2048) != 0}; "
                + $"xrayNoSee={(flags & 1024) != 0}; scanNoSee={(flags & 4096) != 0}; "
                + $"onlyScan={(flags & 8192) != 0}; thermalNoSee={(flags & 16384) != 0}; "
                + $"onlyThermal={(flags & 32768) != 0}; onlyOwner={(flags & 512) != 0}; "
                + $"ownerNoSee={(flags & 256) != 0}; ignoreOwnerHidden={(flags & 8388608) != 0}; "
                + $"hidden={(flags & 64) != 0}; rawFlags=0x{flags:X8}; dpg={depthPriorityGroup}."
            );
        }
        catch (Exception exception)
        {
            LogResolutionFailureOnce(
                pawnObject,
                $"P{controllerId + 1} skeleton attachment failed for {Describe(pawnObject)}: "
                    + $"{exception.GetType().Name}: {exception.Message}"
            );
        }
    }

    private static SkeletalMesh? ResolveSkeleton(
        int controllerId,
        GameObject pawn,
        out string resolution
    )
    {
        // RPawnPlayer is not an RCharacter in Origins, so it does not inherit
        // the AI-only XraySkeleton/SkeletonMesh property pair. Resolve the
        // actual cooked detective mesh export for the playable identity
        // instead of walking a property chain that the player class lacks.
        var identity = $"{pawn.GetPathName()} {pawn.Class.GetPathName()}";
        var hasConfiguredCharacter = DeathstrokePackagePreload.TryGetCharacterName(
            controllerId,
            out var characterName
        );
        if (hasConfiguredCharacter)
        {
            identity += $" {characterName}";
        }

        SkeletonAsset requested;
        if (identity.Contains("DeathStroke", StringComparison.OrdinalIgnoreCase))
        {
            requested = DeathstrokeSkeleton;
        }
        else if (identity.Contains("Joker", StringComparison.OrdinalIgnoreCase))
        {
            requested = JokerSkeleton;
        }
        else if (
            identity.Contains("Batman", StringComparison.OrdinalIgnoreCase)
            || !hasConfiguredCharacter
        )
        {
            requested = BatmanSkeleton;
        }
        else
        {
            requested = SharedHumanoidSkeleton;
        }

        var resolved = FindExportedSkeleton(requested);
        resolution = requested.Role;
        return resolved;
    }

    private static void ApplyForensicBoneMaterial(
        int controllerId,
        SkeletalMeshComponent component,
        SkeletalMesh skeleton
    )
    {
        var material = Game.FindObject<MaterialInterface>(ForensicBoneMaterialPath);
        material ??= WrapIfMaterial(
            GameObject.DynamicLoadObject(
                ForensicBoneMaterialPath,
                MaterialInterface.StaticClass(),
                true
            )
        );

        if (material is null || !material.IsValid)
        {
            Debug.LogWarning(
                $"Origins skeleton P{controllerId + 1} could not resolve forensic bone material '{ForensicBoneMaterialPath}'."
            );
            return;
        }

        material.AddToRoot();
        var materialSlotCount = Math.Max(1, skeleton.Materials.Count);
        try
        {
            materialSlotCount = Math.Max(materialSlotCount, component.GetNumElements());
        }
        catch
        {
            // Imported PSK metadata still provides the authoritative slot
            // count if this native query is unavailable during world travel.
        }

        for (var materialIndex = 0; materialIndex < materialSlotCount; materialIndex++)
        {
            component.SetMaterial(materialIndex, material);
        }

        Debug.LogToHost(
            $"Origins skeleton P{controllerId + 1} forensic material applied to {materialSlotCount} slot(s): "
            + $"{material.GetPathName()}; componentOverrides={component.Materials.Count}."
        );
    }

    private static MaterialInterface? WrapIfMaterial(GameObject? value) =>
        IsClassOrChildOf(value, "Engine.MaterialInterface")
            ? Wrap<MaterialInterface>(value!)
            : null;

    private static SkeletalMesh? FindExportedSkeleton(SkeletonAsset asset)
    {
        if (asset.CookedFilename is not null)
        {
            EnsureCookedPackageLoaded(asset.CookedFilename);
        }

        foreach (var objectPath in asset.ObjectPaths)
        {
            var exact = Game.FindObject<SkeletalMesh>(objectPath);
            if (exact is not null)
            {
                exact.AddToRoot();
                return exact;
            }

            // Imported skeleton exports are intentionally unreferenced by the
            // stock package, so loading the UPK does not instantiate them.
            // DynamicLoadObject asks UE3 to materialize that precise export
            // before the bounded GObjects fallback below.
            var dynamicallyLoaded = GameObject.DynamicLoadObject(
                objectPath,
                SkeletalMesh.StaticClass(),
                true
            );
            if (s_objectLoadDiagnostics.Add($"{asset.Role}|{objectPath}"))
            {
                Debug.LogToHost(
                    dynamicallyLoaded is null
                        ? $"Skeleton DynamicLoadObject '{objectPath}' returned null."
                        : $"Skeleton DynamicLoadObject '{objectPath}' returned 0x{dynamicallyLoaded.Ptr:X8}; class={dynamicallyLoaded.Class.GetPathName()}; path={dynamicallyLoaded.GetPathName()}."
                );
            }
            if (IsClassOrChildOf(dynamicallyLoaded, "Engine.SkeletalMesh"))
            {
                var loadedMesh = Wrap<SkeletalMesh>(dynamicallyLoaded!);
                loadedMesh.AddToRoot();
                return loadedMesh;
            }
        }

#pragma warning disable CS0618 // bounded fallback after one exact cooked-package load
        var objectName = asset.ObjectPaths[0].Split('.').Last();
        var suffix = $".{objectName}";
        var discovered = GameObject.FindObjectsSlow<SkeletalMesh>()
            .FirstOrDefault(candidate =>
                candidate.GetPathName().Equals(objectName, StringComparison.OrdinalIgnoreCase)
                || candidate.GetPathName().EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            );
#pragma warning restore CS0618
        discovered?.AddToRoot();
        return discovered;
    }

    private static void EnsureCookedPackageLoaded(string cookedFilename)
    {
        if (!s_packageLoadAttempts.Add(cookedFilename))
        {
            return;
        }

        var filename = Path.Combine(
            FileUtils.GetGamePath(),
            "CookedPCConsole",
            cookedFilename
        );
        if (!File.Exists(filename))
        {
            Debug.LogWarning($"Skeleton asset package was not found: '{filename}'.");
            return;
        }

        var package = Game.LoadPackage(filename);
        package?.AddToRoot();
        Debug.LogToHost(
            $"Skeleton asset package load '{cookedFilename}': object=0x{package?.Ptr ?? 0:X8}; path={package?.GetPathName() ?? "<null>"}."
        );
    }

    private static SkeletalMesh? FindNamedSkeletonProperty(GameObject owner, string propertyName)
    {
        if (owner is null || !owner.IsValid)
        {
            return null;
        }

        foreach (var nativeClass in owner.Class.EnumerateSupersAndSelf())
        {
            foreach (var property in nativeClass.EnumerateFields().OfType<ObjectProperty>())
            {
                if (property is ComponentProperty
                    || !property.Name.ToString().Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = ReadObjectReference(owner, property.Offset);
                if (IsClassOrChildOf(value, "Engine.SkeletalMesh"))
                {
                    return Wrap<SkeletalMesh>(value!);
                }
            }
        }

        return null;
    }

    private static SkeletalMesh? FindNamedSkeletonComponentAsset(
        GameObject owner,
        string propertyName
    )
    {
        if (owner is null || !owner.IsValid)
        {
            return null;
        }

        foreach (var nativeClass in owner.Class.EnumerateSupersAndSelf())
        {
            foreach (var property in nativeClass.EnumerateFields().OfType<ComponentProperty>())
            {
                if (!property.Name.ToString().Equals(propertyName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var value = ReadObjectReference(owner, property.Offset);
                if (IsClassOrChildOf(value, "Engine.SkeletalMeshComponent"))
                {
                    return Wrap<SkeletalMeshComponent>(value!).SkeletalMesh;
                }
            }
        }

        return null;
    }

    private static SkeletalMeshComponent.FDepthBiasData CreateCityDepthBias() => new()
    {
        DepthBias = -10,
        AlternateDepthBias = -10,
        DepthBiasCalculationType = SkeletalMeshComponent
            .EDepthBiasCalculationType
            .DEPTHBIASCALCULATIONTYPE_Constant,
        DepthBiasApplicationType = SkeletalMeshComponent
            .EDepthBiasApplicationType
            .DEPTHBIASAPPLICATIONTYPE_Screen,
        DepthBiasMinDistanceFromCameraPlaneOverride = 0,
        MinDepthBiasMultiplier = 1,
    };

    private static void ResetProbeState()
    {
        s_componentsByPawn.Clear();
        s_probeAttemptsByPawn.Clear();
        s_loggedResolutionFailures.Clear();
        s_packageLoadAttempts.Clear();
        s_nextProbeAt = DateTime.MinValue;
        s_probeRequested = true;
        s_loggedFirstProbe = false;
        s_loggedViewportReady = false;
    }

    private static void LogResolutionFailureOnce(GameObject pawn, string message)
    {
        if (pawn is not null && s_loggedResolutionFailures.Add(pawn.Ptr))
        {
            Debug.LogWarning(message);
        }
    }

    private static GameObject? ReadObjectReference(GameObject owner, int offset) =>
        owner is null ? null : MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);

    private static nint ReadObjectPointer(GameObject owner, int offset) =>
        owner is null ? nint.Zero : MarshalUtil.ToManaged<nint>(owner.Ptr + offset);

    private static bool IsClassOrChildOf(GameObject? value, string classPath) =>
        value is not null
        && value.Class is not null
        && value.Class.EnumerateSupersAndSelf().Any(
            nativeClass => nativeClass.GetPathName() == classPath
        );

    private static T Wrap<T>(GameObject source)
        where T : GameObject =>
        Wrap<T>(source.Ptr);

    private static T Wrap<T>(nint sourcePointer)
        where T : GameObject =>
        (T)Activator.CreateInstance(
            typeof(T),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [sourcePointer],
            culture: null
        )!;

    private static string Describe(GameObject? value)
    {
        if (value is null)
        {
            return "null";
        }

        try
        {
            return $"{value.GetPathName()}@0x{value.Ptr:X8}";
        }
        catch
        {
            return $"object@0x{value.Ptr:X8}";
        }
    }

    private static string DescribeClass(GameObject value)
    {
        try
        {
            return value.Class.GetPathName();
        }
        catch
        {
            return "unknown";
        }
    }
}
