using BmSDK;
using BmSDK.BmGame;
using BmSDK.Engine;
using BmSDK.Framework;

namespace Etkramer.SplitScreen.Rendering;

// This file deliberately does not call an Online-only aura or alter the
// Forensics-device lifecycle. F10 is a read-only inventory of every native
// skeletal-mesh component owned by each local player pawn. It uses the live
// Unreal class metadata, so package-local BmScript classes still reveal their
// real ComponentProperty names and offsets even when the SDK has no generated
// managed wrapper for the concrete class.
[Script]
public sealed class OriginsOnlineMultiplayerXray : Script
{
    // These are verified Origins offsets from the generated wrappers.  We use
    // raw object references because some runtime character subclasses do not
    // have a matching managed wrapper type.
    private const int ControllerPawnOffset = 456;
    private const int ControllerForensicsDeviceOffset = 2448;
    private const int PawnMeshOffset = 900;
    private const int MeshAnimTreeTemplateOffset = 484;
    private const int MeshAnimationsOffset = 488;
    private const int PawnXrayMaskMaterialOffset = 2784;
    private const int PawnXrayMaskCapeMaterialOffset = 2788;
    private const int PawnXrayMaskBodyOffset = 2792;
    private const int PawnXrayMaskHeadOffset = 2796;
    private const int PawnXrayMaskCapeOffset = 2800;
    // Engine.PrimitiveComponent's generated Origins layout. These are read
    // only; they distinguish owner visibility from the X-ray render pass.
    private const int PrimitiveVisibilityFlagsOffset = 400;
    private const int PrimitiveDepthPriorityGroupOffset = 433;

    public override void Main() => Debug.LogToHost(
        "Origins skeletal-component probe armed: press F10 after P2 spawns to log every native skeletal mesh and its owner offset."
    );

    public override void OnKeyDown(Keys key)
    {
        if (key != Keys.F10)
        {
            return;
        }

        try
        {
            var viewport = Game.GetGameViewportClient();
            // Do not enumerate GameEngine.GamePlayers here. During menu
            // teardown Origins can leave that array pointing at reclaimed
            // memory, which is precisely the instability this diagnostic is
            // supposed to avoid. The viewport's native lookup is stable for
            // the four controller IDs supported by this mod.
            for (var controllerId = 0; controllerId < 4; controllerId++)
            {
                var localPlayer = viewport.FindPlayerByControllerId(controllerId);
                if (localPlayer is null)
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
                    Debug.LogToHost($"X-ray probe P{localPlayer.ControllerId + 1}: controller is not ready.");
                    continue;
                }

                var pawn = ReadObjectReference(controller, ControllerPawnOffset);
                var device = ReadObjectReference(controller, ControllerForensicsDeviceOffset);
                var mesh = ReadObjectReference(pawn, PawnMeshOffset);
                var animTreeTemplate = ReadObjectReference(mesh, MeshAnimTreeTemplateOffset);
                var animations = ReadObjectReference(mesh, MeshAnimationsOffset);

                Debug.LogToHost(
                    $"X-ray probe P{localPlayer.ControllerId + 1}: "
                    + $"controller={Describe(controller)}; pawn={Describe(pawn)}; "
                    + $"pawnClass={DescribeClass(pawn)}; "
                    + $"cameraXray={localPlayer.IsXrayEnabled}; "
                    + $"device={Describe(device)}; "
                    + $"mesh={Describe(mesh)}; meshClass={DescribeClass(mesh)}; "
                    + $"animTreeTemplate={Describe(animTreeTemplate)} [{DescribeClass(animTreeTemplate)}]; "
                    + $"animations={Describe(animations)} [{DescribeClass(animations)}]; "
                    + $"body={DescribeMask(ReadObjectReference(pawn, PawnXrayMaskBodyOffset))}; "
                    + $"head={DescribeMask(ReadObjectReference(pawn, PawnXrayMaskHeadOffset))}; "
                    + $"cape={DescribeMask(ReadObjectReference(pawn, PawnXrayMaskCapeOffset))}; "
                    + $"material={Describe(ReadObjectReference(pawn, PawnXrayMaskMaterialOffset))}; "
                    + $"capeMaterial={Describe(ReadObjectReference(pawn, PawnXrayMaskCapeMaterialOffset))}."
                );

                LogSkeletalMeshAssetProperties(localPlayer.ControllerId + 1, pawn);
                LogSkeletalComponentInventory(localPlayer.ControllerId + 1, pawn);
            }
        }
        catch (Exception exception)
        {
            Debug.LogToHost($"X-ray probe failed safely: {exception.GetType().Name}: {exception.Message}");
        }
    }

    private static GameObject ReadObjectReference(GameObject owner, int offset) =>
        owner is null ? null! : MarshalUtil.ToManaged<GameObject>(owner.Ptr + offset);

    private static string Describe(GameObject value)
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

    private static string DescribeMask(GameObject value)
    {
        if (value is null)
        {
            return "null";
        }

        var flags = MarshalUtil.ToManaged<int>(value.Ptr + PrimitiveVisibilityFlagsOffset);
        var depthPriorityGroup = MarshalUtil.ToManaged<byte>(
            value.Ptr + PrimitiveDepthPriorityGroupOffset
        );
        return $"{Describe(value)}[onlyXray={(flags & 2048) != 0}, ownerNoSee={(flags & 256) != 0}, "
            + $"hidden={(flags & 64) != 0}, dpg={depthPriorityGroup}]";
    }

    private static void LogSkeletalComponentInventory(int playerNumber, GameObject pawn)
    {
        var components = new Dictionary<nint, SkeletalComponentHit>();

        // ComponentProperty metadata gives us the exact owner-side offset,
        // including properties declared by package-local BmScript classes that
        // are represented by GameObject in managed code.
        foreach (var nativeClass in pawn.Class.EnumerateSupersAndSelf())
        {
            foreach (var property in nativeClass.EnumerateFields().OfType<ComponentProperty>())
            {
                for (var arrayIndex = 0; arrayIndex < Math.Max(property.ArrayDim, 1); arrayIndex++)
                {
                    var offset = property.Offset + arrayIndex * property.ElementSize;
                    var value = ReadObjectReference(pawn, offset);
                    if (!IsSkeletalMeshComponent(value))
                    {
                        continue;
                    }

                    AddComponentHit(
                        components,
                        value,
                        $"property={property.GetPathName()}+0x{offset:X}"
                    );
                }
            }
        }

        // Components and AllComponents are separate UE3 arrays. Hidden render
        // helpers can exist only in AllComponents, so inspect and label both.
        var actor = Wrap<Actor>(pawn);
        AddSkeletalComponents(components, actor.Components, "Components");
        AddSkeletalComponents(components, actor.AllComponents, "AllComponents");

        Debug.LogToHost(
            $"Skeletal inventory P{playerNumber}: pawn={Describe(pawn)}; "
            + $"classSize=0x{pawn.Class.PropertiesSize:X}; count={components.Count}."
        );

        var ordinal = 0;
        foreach (var hit in components.Values.OrderBy(hit => hit.Component.GetPathName()))
        {
            ordinal++;
            var component = Wrap<SkeletalMeshComponent>(hit.Component);
            var flags = MarshalUtil.ToManaged<int>(component.Ptr + PrimitiveVisibilityFlagsOffset);
            var depthPriorityGroup = MarshalUtil.ToManaged<byte>(
                component.Ptr + PrimitiveDepthPriorityGroupOffset
            );

            Debug.LogToHost(
                $"Skeletal inventory P{playerNumber} [{ordinal}/{components.Count}]: "
                + $"component={Describe(component)}; class={DescribeClass(component)}; "
                + $"sources={string.Join(",", hit.Sources.Order())}; "
                + $"mesh={Describe(component.SkeletalMesh)}; "
                + $"parentAnim={Describe(component.ParentAnimComponent)}; "
                + $"attachedTo={Describe(component.AttachedToSkelComponent)}; "
                + $"animTree={Describe(component.AnimTreeTemplate)}; "
                + $"animations={Describe(component.Animations)}; "
                + $"attached={component.bAttached}; hidden={(flags & 64) != 0}; "
                + $"ownerNoSee={(flags & 256) != 0}; onlyOwnerSee={(flags & 512) != 0}; "
                + $"onlyXray={(flags & 2048) != 0}; dpg={depthPriorityGroup}; "
                + $"materials={component.Materials.Count}; xrayMaterials={component.XRayMaterials.Count}; "
                + $"thermalMaterials={component.ThermalMaterials.Count}."
            );
        }
    }

    private static void LogSkeletalMeshAssetProperties(int playerNumber, GameObject pawn)
    {
        var assets = new List<string>();
        foreach (var nativeClass in pawn.Class.EnumerateSupersAndSelf())
        {
            foreach (
                var property in nativeClass
                    .EnumerateFields()
                    .OfType<ObjectProperty>()
                    .Where(property => property is not ComponentProperty)
            )
            {
                for (var arrayIndex = 0; arrayIndex < Math.Max(property.ArrayDim, 1); arrayIndex++)
                {
                    var offset = property.Offset + arrayIndex * property.ElementSize;
                    var value = ReadObjectReference(pawn, offset);
                    if (!IsClassOrChildOf(value, "Engine.SkeletalMesh"))
                    {
                        continue;
                    }

                    assets.Add(
                        $"{property.GetPathName()}@0x{offset:X}={Describe(value)}"
                    );
                }
            }
        }

        Debug.LogToHost(
            assets.Count == 0
                ? $"Skeletal assets P{playerNumber}: no direct SkeletalMesh object properties on the live pawn class chain."
                : $"Skeletal assets P{playerNumber}: {string.Join(" | ", assets)}"
        );
    }

    private static void AddSkeletalComponents(
        Dictionary<nint, SkeletalComponentHit> destination,
        TArray<ActorComponent> source,
        string sourceName
    )
    {
        for (var index = 0; index < source.Count; index++)
        {
            var component = source[index];
            if (!IsSkeletalMeshComponent(component))
            {
                continue;
            }

            AddComponentHit(destination, component, $"{sourceName}[{index}]");
        }
    }

    private static void AddComponentHit(
        Dictionary<nint, SkeletalComponentHit> destination,
        GameObject component,
        string source
    )
    {
        if (!destination.TryGetValue(component.Ptr, out var hit))
        {
            hit = new SkeletalComponentHit(component);
            destination.Add(component.Ptr, hit);
        }

        hit.Sources.Add(source);
    }

    private static bool IsSkeletalMeshComponent(GameObject value)
        => IsClassOrChildOf(value, "Engine.SkeletalMeshComponent");

    private static bool IsClassOrChildOf(GameObject value, string classPath)
    {
        if (value is null || value.Class is null)
        {
            return false;
        }

        return value.Class.EnumerateSupersAndSelf().Any(
            nativeClass => nativeClass.GetPathName() == classPath
        );
    }

    private static string DescribeClass(GameObject value)
    {
        if (value is null)
        {
            return "null";
        }

        try
        {
            return value.Class is { IsValid: true } runtimeClass
                ? runtimeClass.GetPathName()
                : "unknown";
        }
        catch (Exception exception)
        {
            return $"unavailable({exception.GetType().Name})";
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

    private sealed class SkeletalComponentHit(GameObject component)
    {
        public GameObject Component { get; } = component;
        public HashSet<string> Sources { get; } = [];
    }
}
