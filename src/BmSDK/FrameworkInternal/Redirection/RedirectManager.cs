using System.Reflection;
using MoreLinq;

namespace BmSDK.Framework.Redirection;

/// <summary>
/// A class managing the registered detours of all mods.
/// It stores the registered <see cref="GlobalRedirectManager"/> and <see cref="LocalRedirectManager"/>.
/// </summary>
internal static class RedirectManager
{
    public static readonly GlobalRedirectManager Global = new(GenericRedirSearchFlags);
    public static readonly LocalRedirectManager Local = new(GenericRedirSearchFlags);

    private const BindingFlags GenericRedirSearchFlags =
        BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic;

    /// <summary>
    /// A unique set of all function paths that have been redirected.
    /// This is used to set up UFunction objects for redirection.
    /// </summary>
    private static readonly HashSet<string> s_redirectFuncs = [];

    /// <summary>
    /// Stack storing the currently running redirect targets.
    /// Used to avoid infinite recursion and allow multiple redirects.
    /// </summary>
    private static readonly Stack<RedirectCall> s_redirectCalls = [];

    /// <summary>
    /// Queues a function path to be configured for redirections after
    /// the UFunction object is created. This should be run during mod initialization.
    /// </summary>
    public static void QueueConfigureFunction(string funcPath)
    {
        if (s_redirectFuncs.Add(funcPath))
        {
            Generation++;
            NativeDispatchFilter.OnRedirectStarted(); // route all until re-synced
        }
    }

    /// <summary>
    /// Returns whether the dispatcher can skip object marshaling and redirect
    /// lookup for this function. An active redirect call must still inspect
    /// re-entry because the engine may present an overridden super function.
    /// </summary>
    public static bool MayRedirect(string funcPath) =>
        s_redirectCalls.Count > 0 || s_redirectFuncs.Contains(funcPath);

    /// <summary>
    /// Bumped whenever the set of redirected function paths changes, so the
    /// dispatcher can cache per-function redirect membership instead of
    /// hashing the function path on every UnrealScript call.
    /// </summary>
    public static int Generation { get; private set; } = 1;

    public static bool IsRedirectTarget(string funcPath) => s_redirectFuncs.Contains(funcPath);

    public static bool HasActiveRedirectCall => s_redirectCalls.Count > 0;

    /// <summary>
    /// Configures the given UFunction object for redirects if it has been queued.
    /// This should be run after UFunction serialization.
    /// </summary>
    /// <returns>True, if the function had been registered for redirection;
    /// false, otherwise</returns>
    public static bool TryConfigureFunction(Function func)
    {
        if (s_redirectFuncs.Contains(func.GetPathName()))
        {
            ConfigureFunction(func);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Configures any given UFunction for redirects. Should only be run, when sure that
    /// the function is actually redirected and after the function has been serialized.
    /// </summary>
    public static void ConfigureFunction(Function func)
    {
        func.FunctionFlags |= Function.EFunctionFlags.FUNC_Defined;
    }

    /// <summary>
    /// Configures every registered UFunction object for redirection.
    /// This should be called after all redirects have been registered on mod reload.
    /// </summary>
    public static void ConfigureAllRedirectedFunctions()
    {
        // The City implementation resolves these paths through
        // Game.FindObject<Function>().  That is normally equivalent, but the
        // Origins port cannot create the temporary FString that lookup uses
        // until its allocator is mapped.  These are a handful of already
        // loaded UFunction objects at startup, so scan existing Function
        // objects once and preserve the same City path-matching semantics.
#pragma warning disable CS0618 // safe, bounded startup scan of UFunction objects
        var functionsByPath = GameObject
            .FindObjectsSlow<Function>()
            .GroupBy(function => function.GetPathName(), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
#pragma warning restore CS0618

        foreach (var path in s_redirectFuncs)
        {
            if (functionsByPath.TryGetValue(path, out var function))
            {
                ConfigureFunction(function);
            }
        }
    }

    /// <summary>
    /// Every loaded UFunction with its path (one GObjects scan). Used by the
    /// native dispatch filter to resolve special and redirect-target paths.
    /// </summary>
    internal static IEnumerable<(string Path, IntPtr Function)> EnumerateLoadedFunctions()
    {
#pragma warning disable CS0618 // bounded scan, only when the redirect set changes
        foreach (var function in GameObject.FindObjectsSlow<Function>())
        {
            yield return (function.GetPathName(), function.Ptr);
        }
#pragma warning restore CS0618
    }

    /// <summary>
    /// Executes the redirects from the UObject::ProcessInternal() context.
    /// This is done by queuing the local redirects first and then the global ones.
    /// After the initial setup, the next redirect is dequeued on re-entry.
    /// </summary>
    /// <returns>True, if any redirector was found and executed; false if not.
    /// As a consequence, the original should be called if false is returned.</returns>
    /// <see cref="Loader.ProcessInternalDetour(nint, nint, nint)"/>
    public static unsafe bool ExecuteRedirector(
        GameObject selfObj,
        Function funcObj,
        string funcPath,
        FFrame* stackPtr,
        IntPtr Result
    )
    {
        // Prevent infinite recursion: if top of stack is the function object, treat as reentry
        if (s_redirectCalls.TryPeek(out var lastCall))
        {
            // Atp we know this func is called by a redirect
            // Therefore, it's okay and necessary to check for function overrides
            if (lastCall.TargetObj == selfObj && funcObj.EnumerateSupersAndSelf().Contains(lastCall.TargetFunc))
            {
                // Call redirect if exists
                var redir = lastCall.NextRedirect();
                if (redir is not null)
                {
                    redir.Run(selfObj, funcObj, stackPtr, Result);
                    return true;
                }
                // Call base implementation only once after redirects
                else if (lastCall.TargetFunc != funcObj)
                {
                    lastCall.RunOriginal(stackPtr, Result);
                    return true;
                }

                // Let base implementation run from RunOriginal call
                return false;
            }
        }

        // Get redirects applicable to current function
        var redirs = AcquireRedirects(selfObj, funcPath);
        if (!redirs.Any())
        {
            return false;
        }

        // Push this func to mark it as being actively redirected during this invocation
        var newCall = new RedirectCall(selfObj, funcObj, redirs.ToArray());
        s_redirectCalls.Push(newCall);
        NativeDispatchFilter.OnRedirectStarted();

        try
        {
            newCall.NextRedirect()!.Run(selfObj, funcObj, stackPtr, Result);
        }
        finally
        {
            // Pop the function off the stack when the invocation is over
            s_redirectCalls.Pop();
            if (s_redirectCalls.Count == 0)
            {
                NativeDispatchFilter.OnRedirectStackEmpty();
            }
        }

        return true;
    }

    /// <summary>
    /// Creates a collection of all redirects that apply to a specific object and method.
    /// </summary>
    private static IEnumerable<IGenericRedirect> AcquireRedirects(
        GameObject selfObj,
        string funcPath
    ) =>
        Local
            .GetRedirectors(selfObj, funcPath)
            .Cast<IGenericRedirect>()
            .Concat(Global.GetRedirectors(selfObj, funcPath));

    /// <summary>
    /// Clears the backing redirector dictionaries, therefore, uninstalling all redirects.
    /// </summary>
    public static void UnregisterAll()
    {
        Global.UnregisterAll();
        Local.UnregisterAll();
        s_redirectFuncs.Clear();
        Generation++;
        NativeDispatchFilter.OnRedirectStarted(); // route all until re-synced
    }
}
