using BmSDK.Framework.Redirection;

namespace BmSDK.Framework;

/// <summary>
/// Managed half of the native ProcessInternal filter.
///
/// Without it, BmSDK.Host calls Loader.NativeProcessInternal for every
/// UnrealScript call. With a host that passes a <see cref="DispatchControl"/>
/// block (Loader.AttachNativeDispatchControl), the native detour calls managed
/// only when:
///   - RouteAll != 0: bootstrap (until gameplay ticks are enabled and the
///     table is synced), while a managed redirect is executing, and after any
///     redirect-set change until it is re-synced;
///   - the UFunction pointer is registered here (bootstrap/trace functions and
///     every redirect target); or
///   - the host's own 60 Hz tick check fires.
/// All other calls go straight to the original dispatcher.
///
/// With an older host the block is never attached and nothing changes.
/// Layout must match `struct DispatchControl` in BmSDK.Host/runtime.cpp
/// (x86: 4-byte pointers).
/// </summary>
internal static unsafe class NativeDispatchFilter
{
    internal const int Magic = 0x42444346; // 'BDCF'
    internal const int TableSize = 1024; // power of two

    [StructLayout(LayoutKind.Sequential)]
    internal struct DispatchControl
    {
        public int Magic;
        public int RouteAll;
        public int Version;
        public int Count;
        // Bumped by managed on every world change: the host clears its
        // "already seen" set, so a UFunction recreated at a reused address
        // (travel, retry) is routed to managed once more and re-registered.
        public int KnownEpoch;
        public fixed uint Table[TableSize]; // UFunction*, 0 = empty
    }

    private static DispatchControl* s_control;
    private static int s_syncedGeneration = -1;
    private static bool s_gameplayReady;

    public static bool IsAttached => s_control != null;

    public static void Attach(IntPtr control)
    {
        var block = (DispatchControl*)control;
        if (block == null || block->Magic != Magic)
        {
            return;
        }

        s_control = block;
        s_control->RouteAll = 1;
    }

    /// Called from the mod tick once gameplay ticks are enabled. Registers the
    /// special functions and current redirect targets, then lets the host
    /// skip every other call. Re-runs after any redirect-set change.
    public static void SyncIfNeeded(IReadOnlySet<string> specialPaths)
    {
        if (s_control == null)
        {
            return;
        }

        s_gameplayReady = true;
        var generation = RedirectManager.Generation;
        if (s_syncedGeneration == generation)
        {
            return;
        }

        s_control->RouteAll = 1;
        var registered = 0;
        foreach (var (path, function) in RedirectManager.EnumerateLoadedFunctions())
        {
            if ((specialPaths.Contains(path) || RedirectManager.IsRedirectTarget(path)) && s_registered.Add(function))
            {
                Register(function);
                registered++;
            }
        }

        s_syncedGeneration = generation;
        Loader.TraceStartup(
            $"Native dispatch filter synced: {registered} routed UFunction(s), "
            + $"{s_control->Count} table entries; all other script calls bypass managed code."
        );
        UpdateRouteAll();
    }

    /// Called for every routed call. The host routes the first call of any
    /// UFunction it has not seen since the last world change, so functions
    /// that load after the initial sync (or are recreated on travel) are
    /// registered here the first time they run.
    public static void OnRoutedCall(IntPtr function, bool isSpecial, bool isRedirectTarget)
    {
        if (s_control != null && (isSpecial || isRedirectTarget) && s_registered.Add(function))
        {
            Register(function);
        }
    }

    /// World changed (new WorldInfo): ask the host to forget which functions
    /// it has already seen.
    public static void OnWorldChanged()
    {
        if (s_control != null)
        {
            s_control->KnownEpoch++;
        }
    }

    private static readonly HashSet<IntPtr> s_registered = [];

    /// A redirect is executing: its re-entry and super calls must reach managed.
    public static void OnRedirectStarted()
    {
        if (s_control != null)
        {
            s_control->RouteAll = 1;
        }
    }

    public static void OnRedirectStackEmpty() => UpdateRouteAll();

    private static void UpdateRouteAll()
    {
        if (s_control == null)
        {
            return;
        }

        var filtered = s_gameplayReady
            && s_syncedGeneration == RedirectManager.Generation
            && !RedirectManager.HasActiveRedirectCall;
        s_control->RouteAll = filtered ? 0 : 1;
    }

    /// Hash shared with runtime.cpp: (ptr >> 4) & (TableSize - 1), linear probe.
    private static void Register(IntPtr function)
    {
        if (function == IntPtr.Zero)
        {
            return;
        }

        var key = (uint)function.ToInt32();
        var slot = (int)((key >> 4) & (TableSize - 1));
        for (var i = 0; i < TableSize; i++)
        {
            var current = s_control->Table[slot];
            if (current == key)
            {
                return;
            }

            if (current == 0)
            {
                s_control->Table[slot] = key;
                s_control->Count++;
                s_control->Version++;
                return;
            }

            slot = (slot + 1) & (TableSize - 1);
        }

        // Table full: fail safe by routing everything, as before.
        s_control->RouteAll = 1;
        s_syncedGeneration = -1;
    }
}
