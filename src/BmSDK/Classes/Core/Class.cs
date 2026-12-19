using BmSDK.Framework;

namespace BmSDK;

public partial class Class
{
    [Flags]
    public enum EClassFlags
    {
        CLASS_Interface = 0x4000,
    }

    public bool IsInterface => ClassFlags.HasFlag(EClassFlags.CLASS_Interface);

    /// <summary>
    /// Property: FunctionFlags
    /// </summary>
    public unsafe EClassFlags ClassFlags
    {
        get => MarshalUtil.ToManaged<EClassFlags>(Ptr + 180);
        set => MarshalUtil.ToUnmanaged(value, (Ptr + 180).ToPointer());
    }

    /// <summary>
    /// Gets the default object for this class.
    /// </summary>
    public new unsafe GameObject DefaultObject
    {
        get
        {
            // Verified against Core.Object in the Origins runtime.  Reading the
            // UClass member avoids relying on City's GetDefaultObject address.
            var ptr = MarshalUtil.ToManaged<IntPtr>(
                (Ptr + GameInfo.MemberOffsets.Class__DefaultObject).ToPointer()
            );
            return MarshalUtil.ToManaged<GameObject>(&ptr);
        }
    }

    /// <summary>
    /// Returns the matching Type object for this class.
    /// </summary>
    public Type GetManagedType() => StaticInit.GetManagedTypeForClassPath(GetPathName());

    /// <summary>
    /// Returns the matching Class object for the given type.
    /// </summary>
    public static Class FindByManagedType(Type type)
    {
        return StaticFindObjectChecked<Class>(
            null,
            null,
            StaticInit.GetClassPathForManagedType(type),
            false
        );
    }
}
