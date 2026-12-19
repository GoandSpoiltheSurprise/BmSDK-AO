using System.Collections.Concurrent;
using BmSDK.Framework;

namespace BmSDK;

public partial class GameObject
{
    /// <summary>
    /// Returns a reference to the global objects array. Should not be used directly - see <see cref="FindObjectsSlow"/> instead.
    /// </summary>
    private static readonly TArray<IntPtr> GObjects = new(
        MemUtil.GetIntPointer(GameInfo.GlobalOffsets.GObjObjects)
    );

    private static readonly ConcurrentDictionary<
        (IntPtr Class, string Name),
        (IntPtr Pointer, int ObjectIndex, string Path)
    > s_exactFunctionLookups = new();

    /// <summary>
    /// Reads an object's GObjects index (UObject::ObjectInternalInteger).
    /// Only call this while the object is known to be alive.
    /// </summary>
    internal static unsafe int ReadObjectIndex(IntPtr ptr) =>
        ptr == IntPtr.Zero ? -1 : *(int*)(ptr + GameInfo.MemberOffsets.Object__ObjectInternalInteger);

    /// <summary>
    /// True while <paramref name="ptr"/> still occupies GObjects[<paramref name="index"/>].
    /// Reads only the global object table, never the object itself, so it is
    /// safe for a pointer whose object may already have been destroyed and
    /// freed (UE3 clears the slot when it destroys the object).
    /// </summary>
    internal static bool IsInObjectTable(IntPtr ptr, int index) =>
        ptr != IntPtr.Zero && index >= 0 && index < GObjects.Count && GObjects[index] == ptr;

    /// <summary>
    /// Returns an enumerable containing all objects of the given type.
    /// </summary>
    [Obsolete("Use Game.FindObjects instead")]
    public static unsafe IEnumerable<T> FindObjectsSlow<T>()
        where T : GameObject =>
        GObjects
            .Where(ptr => ptr != 0)
            .Select(ptr => MarshalUtil.ToManaged<GameObject>(&ptr))
            .OfType<T>();

    /// <summary>
    /// Find or load an object by string name with optional outer and filename specifications.<br/>
    /// These are optional because the InName can contain all of the necessary information.
    /// </summary>
    /// <param name="Class">The to be found object's class</param>
    /// <param name="InOuter">The to be found object's outer</param>
    /// <param name="Name">The to be found object's class</param>
    /// <param name="ExactClass">Whether to require an exact match with the passed in class</param>
    /// <returns>Returns the found object or null if none could be found</returns>
    public static unsafe T StaticFindObjectChecked<T>(
        Class? Class,
        GameObject? InOuter,
        string Name,
        bool ExactClass
    )
        where T : GameObject
    {
        // Generated function wrappers call this on every invocation in Origins.
        // Cache successful exact UFunction lookups and validate them against the
        // object table before dereferencing them after travel or collection.
        var lookupKey = (Class: Class?.Ptr ?? IntPtr.Zero, Name);
        var cacheFunction = typeof(T) == typeof(Function)
            && lookupKey.Class != IntPtr.Zero
            && InOuter is null
            && ExactClass;
        if (cacheFunction && s_exactFunctionLookups.TryGetValue(lookupKey, out var cached)
            && IsInObjectTable(cached.Pointer, cached.ObjectIndex))
        {
            var pointer = cached.Pointer;
            if (MarshalUtil.ToManaged<GameObject>(&pointer) is T function
                && function.IsValid
                && function.Class?.Ptr == lookupKey.Class
                && function.GetPathName() == cached.Path)
            {
                return function;
            }
        }

        // UE3 Origins prints function paths as Package.Class:Function while
        // the generated City-style wrappers request Package.Class.Function.
        // Retain exact class/object matching and accept that one function
        // separator variant when scanning the verified object table.
        var lastDot = Name.LastIndexOf('.');
        var functionPathName = lastDot >= 0
            ? $"{Name[..lastDot]}:{Name[(lastDot + 1)..]}"
            : Name;

        foreach (var ptr in GObjects)
        {
            if (ptr == 0) continue;

            if (MarshalUtil.ToManaged<GameObject>(&ptr) is not T obj || !obj.IsValid) continue;
            if (InOuter is not null && obj.Outer?.Ptr != InOuter.Ptr) continue;
            if (Class is not null && ExactClass && obj.Class?.Ptr != Class.Ptr) continue;

            var pathName = obj.GetPathName();
            if (pathName != Name && pathName != functionPathName) continue;

            if (cacheFunction)
            {
                var objectIndex = ReadObjectIndex(ptr);
                if (IsInObjectTable(ptr, objectIndex))
                {
                    s_exactFunctionLookups[lookupKey] = (ptr, objectIndex, pathName);
                }
            }

            return obj;
        }

        throw new InvalidOperationException($"Failed to find object: {Name}");
    }

    /// <summary>
    /// Construct an object of a particular class.
    /// </summary>
    /// <param name="Class">The class of object to construct</param>
    /// <param name="Outer">The outer for the new object.  If not specified, object will be created in the transient package.</param>
    /// <param name="Name">The name for the new object.  If not specified, the object will be given a transient name via MakeUniqueObjectName</param>
    /// <param name="SetFlags">The object flags to apply to the new object</param>
    /// <param name="Template">The object to use for initializing the new object.  If not specified, the class's default object will be used</param>
    /// <returns>A reference to a new object of the specified class</returns>
    public static unsafe GameObject ConstructObject(
        Class Class,
        GameObject? Outer = null,
        string? Name = null,
        EObjectFlags SetFlags = 0,
        GameObject? Template = null
    )
    {
        var result = ConstructObjectInternal(Class, Outer, Name, SetFlags, Template);
        return MarshalUtil.ToManaged<GameObject>(&result);
    }

    /// <inheritdoc cref="ConstructObject"/>
    public static unsafe T ConstructObject<T>(
        GameObject? Outer = null,
        string? Name = null,
        EObjectFlags SetFlags = 0,
        GameObject? Template = null
    )
        where T : GameObject, IGameObject =>
        (T)ConstructObject(T.StaticClass(), Outer, Name, SetFlags, Template);

    internal static unsafe IntPtr ConstructObjectInternal(
        Class Class,
        GameObject? Outer,
        string? Name,
        EObjectFlags SetFlags,
        GameObject? Template
    )
    {
        // Default to transient package
        Outer ??= Package.GetTransientPackage();

        // Call native func
        var result = GameFunctions.StaticConstructObject(
            Class.Ptr,
            Outer.Ptr,
            Name is null ? FName.None : new FName(Name),
            SetFlags,
            Template?.Ptr ?? 0,
            MemUtil.GetIntPointer(GameInfo.GlobalOffsets.GError),
            0,
            0,
            0
        );

        Guard.Require(result != 0, "StaticConstructObject() returned null");
        return result;
    }

    /// <inheritdoc cref="ICloneable.Clone"/>
    public GameObject Clone()
    {
        return ConstructObject(Class, Outer, Template: this);
    }

}
