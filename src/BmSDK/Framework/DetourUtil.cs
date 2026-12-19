using Windows.Win32;
using PInvokeDetours = Microsoft.Detours.PInvoke;

namespace BmSDK.Framework;

public static class DetourUtil
{
    // Keep delegates in memory to avoid GC
    private static readonly List<Delegate> s_detourDelegateRefs = [];

    // Creates a detour and returns the original function
    public static unsafe T NewDetour<T>(IntPtr funcOffset, T detourFunc)
        where T : Delegate
    {
        void* origFuncPtr = MemUtil.GetPointer(funcOffset);

        // Get a pointer to the managed detour method
        s_detourDelegateRefs.Add(detourFunc);
        void* managedDetourFuncPtr = Marshal.GetFunctionPointerForDelegate(detourFunc).ToPointer();

        PInvokeDetours.DetourRestoreAfterWith();

        RequireDetoursSuccess("DetourTransactionBegin", PInvokeDetours.DetourTransactionBegin());
        RequireDetoursSuccess("DetourUpdateThread", PInvokeDetours.DetourUpdateThread(PInvoke.GetCurrentThread()));
        RequireDetoursSuccess("DetourAttach", PInvokeDetours.DetourAttach(&origFuncPtr, managedDetourFuncPtr));
        RequireDetoursSuccess("DetourTransactionCommit", PInvokeDetours.DetourTransactionCommit());

        return Marshal.GetDelegateForFunctionPointer<T>((IntPtr)origFuncPtr);
    }

    private static void RequireDetoursSuccess(string operation, int status)
    {
        if (status != 0)
            throw new InvalidOperationException($"{operation} failed with Detours status {status}.");
    }
}
