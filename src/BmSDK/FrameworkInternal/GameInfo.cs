namespace BmSDK.Framework;

internal static class GameInfo
{
    public static class GlobalOffsets
    {
        // Batman Arkham Origins 1.0 original BatmanOrigins.exe
        // SHA-256: 1C373ED6EDD3F5D42B097FCB2FC592811671B6F7D54B764B043B01E47871E5C2
        public const IntPtr GNames = 0x14B1A98;
        public const IntPtr GObjObjects = 0x14B1ACC;
        public const IntPtr GError = 0x117BF48;
    }

    public static class FuncOffsets
    {
        // app (global)
        // Verified in the Origins executable: these are the game's allocator
        // dispatchers.  The old City-derived 0x1EC10/0x1EC30 pair is an
        // unrelated cleanup routine in this build.
        public const IntPtr AppRealloc = 0x1EF50;
        public const IntPtr AppFree = 0x1EF80;
        public const IntPtr EngineTick = 0x7D8980;

        // UObject (static)
        // Origins uses a different static UObject block from City.  These
        // addresses are corroborated by the local Ghidra project: calls to
        // 0x00486950 use StaticFindObject's signature, and calls to
        // 0x0048EE80 use StaticConstructObject's nine-argument signature.
        public const IntPtr StaticFindObject = 0x86950;
        public const IntPtr StaticConstructObject = 0x8EE80;
        // Verified against the Origins 1.0 executable. 0x9FCA0 points into
        // ImportText; the actual three-argument package loader is 0x492210.
        public const IntPtr LoadPackage = 0x92210;
        public const IntPtr CollectGarbage = 0xAF0C0;

        // UObject (local)
        public const IntPtr ProcessEvent = 0x428A0;
        public const IntPtr ProcessInternal = 0x425F0;
        public const IntPtr CallFunction = 0x4F8A0;
        public const IntPtr AddObject = 0x8E0A0;
        public const IntPtr ConditionalDestroy = 0x8C6C0;
        public const IntPtr FindFunction = 0x8A980;
        public const IntPtr ConditionalPostLoad = 0x9A110;

        // UClass (local)
        public const IntPtr GetDefaultObject = 0x4C8E0;

        // UWorld (local)
        public const IntPtr SpawnActor = 0x321A20;

        // FWindowsViewport (local)
        public const IntPtr ProcessDeferredMessage = 0x7A41F0;

        // FName (local)
        public const IntPtr NameInit = 0x7E990;

        // FString (local)
        public const IntPtr StringCtor = 0x4650;
    }

    public static class MemberOffsets
    {
        public const IntPtr Object__ObjectInternalInteger = 4;
        public const IntPtr Object__Outer = 24;
        public const IntPtr Object__Name = 28;
        public const IntPtr Object__Class = 36;
        // In this build UField is 0x30 bytes; UStruct's SuperField begins
        // immediately after it. UClass derives from UStruct.
        // UE3's UStruct::SuperField is at +0x38 in this 32-bit Origins build.
        public const IntPtr Struct__SuperField = 0x30;
        public const IntPtr Class__ClassFlags = 180;
        public const IntPtr Class__DefaultObject = 0x134;
    }
}
