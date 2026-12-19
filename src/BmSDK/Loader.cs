global using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using BmSDK.Engine;
using BmSDK.Framework.Redirection;
using MoreLinq;

[assembly: SuppressMessage("Usage", "IDE1006:Naming rule violation")]
[assembly: SuppressMessage("Usage", "IDE0130:Namespace does not match folder structure")]

namespace BmSDK.Framework;

internal static class Loader
{
    private const string InitFuncName = "Engine.GameInfo:InitGame";
    private const string EnterMenuFuncName = "GFxUI.GFxMoviePlayer:Init";
    private const string EnterGameFuncName = "BmGame.RPlayerController:ClientReady";
    private const string CreateLocalPlayerFuncName = "Engine.GameViewportClient:CreatePlayer";
    private const string GetPlayerCharacterIndexFuncName = "BmGame.RGameInfo:GetPlayerCharacterIndex";
    private const string PreBeginPlayFuncName = "BmGame.RGameRI:PreBeginPlay";
    // This is the first stable, menu-side script call seen after the delayed
    // Origins host has loaded. Unlike Actor.Tick, it passes through the
    // verified UFunction interpreter hook before a story map creates its
    // player-character roster.
    // RGIFrontend inherits this script function from RGameInfo, so UE3 reports
    // the declaring RGameInfo path even when the receiver is the front-end.
    private const string BootstrapFuncName = GetPlayerCharacterIndexFuncName;
    // A game launched directly into an already-restored story world can miss
    // both the front-end character query and the script-visible Actor.Tick.
    // This sequencer update is a confirmed, stable post-load callback in that
    // situation, and is only used to begin the managed input/mod dispatcher.
    private const string FallbackBootstrapFuncName = "BmGame.RSeqAct_PlaySpeechCombined:Update";
    // RGameInfo inherits UE3's script-visible Actor.Tick implementation, so
    // Origins dispatches it under this base function path.
    private const string TickFuncName = "Engine.Actor:Tick";
    // Origins character selection uses two reflected UnrealScript functions.
    // The only active Origins redirects are the local, per-object redirects
    // registered by OriginsSplitScreenCharacter: RGameRI.PreBeginPlay and
    // RGameInfo.GetPlayerCharacterIndex.  Keeping this switch explicit makes
    // it clear that we are not enabling an unbounded collection of redirects.
    internal static readonly bool EnableOriginsRedirects = true;
    // The 160-call creation tracer was useful while proving the alternate
    // character route, but it performs synchronous disk logging in a very
    // timing-sensitive native CreatePlayer call. Keep it available for a
    // deliberate diagnostic build, never for normal co-op play.
    internal static readonly bool EnablePlayerCreationTrace = false;

    private static GameFunctions.EngineTickDelegate? _EngineTickDetourBase = null;
    private static GameFunctions.ProcessDeferredMessageDelegate? _ProcessDeferredMessageDetourBase = null;
    private static GameFunctions.AddObjectDelegate? _AddObjectDelegateDetourBase = null;
    private static GameFunctions.ConditionalPostLoadDelegate? _ConditionalPostLoadDetourBase = null;
    private static GameFunctions.ConditionalDestroyDelegate? _ConditionalDestroyDetourBase = null;
    private static string? s_startupLogPath;

    /// <summary>
    /// Main .NET entry point, called from BmSDK.Host.
    /// This is done when FEngineLoop::PreInit() is executed.
    /// </summary>
    /// <summary>
    /// Called by a BmSDK.Host that supports the native dispatch filter, before
    /// it installs the ProcessInternal hook. Older hosts never call it.
    /// </summary>
    [UnmanagedCallersOnly]
    public static void AttachNativeDispatchControl(IntPtr control) =>
        RunGuarded(() => NativeDispatchFilter.Attach(control));

    private static readonly HashSet<string> s_specialFunctionPaths =
    [
        CreateLocalPlayerFuncName,
        GetPlayerCharacterIndexFuncName,
        EnterMenuFuncName,
        EnterGameFuncName,
        TickFuncName,
        BootstrapFuncName,
        FallbackBootstrapFuncName,
    ];

    [UnmanagedCallersOnly]
    public static void GuardedDllMain() => Debug.RunWithSender("Loader", () => RunGuarded(DllMain));

    private static void DllMain()
    {
        // Environment.CurrentDirectory gets unreliable once we start
        // running code in detours, so let's store it early.
        FileUtils.Init();
        s_startupLogPath = Path.Combine(FileUtils.GetBinariesPath(), "BmSDK.Host.log");
        HostLogWriter.Start(s_startupLogPath);
        StartupLog("Managed Origins host started.");
        StartupLog($"Process scheduling: {ProcessScheduling.Apply()}.");

        // Build the Origins managed type map and compile scripts on the
        // delayed host worker. Any work that touches UE3 objects is queued and
        // then run from the verified ProcessInternal game-thread detour.
        StaticInit.StaticInitClasses();
        ScriptManager.Init();
        RedirectManager.Global.RegisterRedirectors(typeof(Loader).Assembly);

        // The native ASI installs the ProcessInternal hook. Keeping that
        // x86-only trampoline native avoids a Detours allocation failure in
        // the managed host while preserving all managed script behavior.
        StartupLog("Managed Origins host ready for the native ProcessInternal hook.");
    }

    private static IntPtr EngineTickDetour(IntPtr self)
    {
        if (EngineSynchronizationContext.Instance.HasPending)
        {
            EngineSynchronizationContext.Instance.ExecutePending();
        }
        return _EngineTickDetourBase!.Invoke(self);
    }

    private static bool s_hasGameStarted = false;
    private static bool s_hasGameInited = false;
    private static bool s_gameplayTicksEnabled = false;
    private static bool s_hasBoundGameThread = false;
    private static long s_lastScriptUpdateTimestamp = 0;
    private static int s_characterSelectionTraceCount = 0;
    private static int s_playerCreationTraceRemaining = 0;
    private static long s_playerCreationTraceId = 0;
    private static int s_playerCreationTraceSequence = 0;
    private sealed class DispatchFunctionInfo(Function function, string path, bool isSpecial)
    {
        public readonly Function Function = function;
        public readonly string Path = path;
        // True only for the handful of bootstrap/trace functions compared by
        // name below; every other call skips those string comparisons.
        public readonly bool IsSpecial = isSpecial;
        public int RedirectGeneration;
        public bool IsRedirectTarget;
    }

    private static readonly Dictionary<IntPtr, DispatchFunctionInfo> s_functionCache = [];

    private static bool IsSpecialFunction(string path) =>
        path == CreateLocalPlayerFuncName
        || path == GetPlayerCharacterIndexFuncName
        || path == EnterMenuFuncName
        || path == EnterGameFuncName
        || path == TickFuncName
        || path == BootstrapFuncName
        || path == FallbackBootstrapFuncName;

    // Same result as RedirectManager.MayRedirect(path), without hashing the
    // path string on every call: membership is re-evaluated only when the
    // redirect set changes (mod load or hot reload).
    private static bool MayRedirect(DispatchFunctionInfo info)
    {
        if (RedirectManager.HasActiveRedirectCall)
        {
            return true;
        }

        var generation = RedirectManager.Generation;
        if (info.RedirectGeneration != generation)
        {
            info.IsRedirectTarget = RedirectManager.IsRedirectTarget(info.Path);
            info.RedirectGeneration = generation;
        }

        return info.IsRedirectTarget;
    }
    private static readonly HashSet<IntPtr> s_nonFunctionCache = [];

    // Script reloads may configure redirects only after Origins has reached a
    // real game tick. Early ProcessInternal calls occur during startup while
    // many UFunction objects are not safe to alter yet.
    internal static bool IsReadyForScriptEngineWork => s_hasGameInited;

    private static bool ShouldRunScriptUpdate()
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        var last = s_lastScriptUpdateTimestamp;
        // With the native filter the host already paces routed tick calls at
        // 60 Hz; a slightly looser gate here stops timer jitter from
        // rejecting every other one.
        var minimumInterval = System.Diagnostics.Stopwatch.Frequency
            / (NativeDispatchFilter.IsAttached ? 72 : 60);
        if (now - last < minimumInterval)
        {
            return false;
        }

        s_lastScriptUpdateTimestamp = now;
        return true;
    }

    // Called by the native x86 ProcessInternal trampoline. Return zero to
    // suppress the original UE3 implementation for a managed redirect.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    public static unsafe int NativeProcessInternal(
        IntPtr self,
        IntPtr Stack,
        IntPtr Result,
        IntPtr FunctionPtr
    )
    {
        var perfSample = (++s_perfCalls & PerfSampleMask) == 0;
        if (perfSample)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(s_perfHotFunctions, FunctionPtr, out _)++;
        }
        var perfStart = perfSample ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        try
        {
            var bootstrappedThisCallback = false;

            if (!s_hasBoundGameThread)
            {
                EngineSynchronizationContext.InitOnThread();
                s_hasBoundGameThread = true;
                StartupLog("Bound managed host to the Origins game thread.");
            }

            // Complete script loading and hot-reload callbacks on the game
            // thread before any script accesses an Origins object.
            if (EngineSynchronizationContext.Instance.HasPending)
            {
                EngineSynchronizationContext.Instance.ExecutePending();
            }

            FFrame* stackPtr = (FFrame*)Stack.ToPointer();
            if (s_nonFunctionCache.Contains(FunctionPtr))
            {
                return 1;
            }

            // Origins also reaches this nearby VM path with a UObject that is
            // not a UFunction (for example, a material-expression object).
            // Those calls are not script dispatches and must be left entirely
            // to the original engine implementation.  Treating them as a
            // Function used to throw before Actor.Tick reached the input loop.
            if (!s_functionCache.TryGetValue(FunctionPtr, out var functionInfo))
            {
                var functionObject = MarshalUtil.ToManaged<GameObject>(&FunctionPtr);
                if (functionObject is not Function resolvedFunction)
                {
                    s_nonFunctionCache.Add(FunctionPtr);
                    return 1;
                }

                var path = resolvedFunction.GetPathName();
                functionInfo = new DispatchFunctionInfo(resolvedFunction, path, IsSpecialFunction(path));
                s_functionCache.Add(FunctionPtr, functionInfo);
            }

            var funcObj = functionInfo.Function;
            var funcName = functionInfo.Path;
            var special = functionInfo.IsSpecial;
            GameObject? selfObj = null;

            // A short, passive trace is armed only when the user adds a
            // local player after scripts are ready. It observes the real
            // Origins creation route without redirecting or changing any
            // UFunction, controller, pawn, or character data.
            if (EnablePlayerCreationTrace && special && s_hasGameInited && funcName == CreateLocalPlayerFuncName)
            {
                var traceId = Interlocked.Increment(ref s_playerCreationTraceId);
                Interlocked.Exchange(ref s_playerCreationTraceSequence, 0);
                Interlocked.Exchange(ref s_playerCreationTraceRemaining, 160);
                StartupLog(
                    $"[P2 character trace {traceId}] Begin at CreatePlayer; "
                    + $"viewport=0x{self.ToInt32():X8}; stack=0x{Stack.ToInt32():X8}."
                );
            }

            if (EnablePlayerCreationTrace && Volatile.Read(ref s_playerCreationTraceRemaining) > 0)
            {
                var remaining = Interlocked.Decrement(ref s_playerCreationTraceRemaining);
                var traceId = Volatile.Read(ref s_playerCreationTraceId);
                var sequence = Interlocked.Increment(ref s_playerCreationTraceSequence);
                StartupLog(
                    $"[P2 character trace {traceId}] #{sequence}: {funcName}; "
                    + $"self=0x{self.ToInt32():X8}; stack=0x{Stack.ToInt32():X8}."
                );
                if (remaining == 0)
                {
                    StartupLog($"[P2 character trace {traceId}] End after {sequence} calls.");
                }
            }

            if (special && funcName == GetPlayerCharacterIndexFuncName)
            {
                IntPtr selfPtr = self;
                selfObj = MarshalUtil.ToManaged<GameObject>(&selfPtr);
                TraceCharacterSelection(stackPtr);
                var localRedirects = RedirectManager.Local
                    .GetRedirectors(selfObj!, funcName)
                    .Count();
                var globalRedirects = RedirectManager.Global
                    .GetRedirectors(selfObj!, funcName)
                    .Count();
                StartupLog(
                    $"Character selection redirect match: self=0x{selfObj!.Ptr:X8}; "
                        + $"managed-type={selfObj.GetType().FullName}; "
                        + $"local={localRedirects}; global={globalRedirects}."
                );
            }

            // Notify scripts of game start
            if (special && !s_hasGameStarted && funcName == EnterMenuFuncName)
            {
                ScriptManager.Scripts.ForEach(script =>
                    Debug.RunWithSender(script.Name, script.OnEnterMenu)
                );
                s_hasGameStarted = true;
            }

            // Notify scripts of game begin play
            if (special && funcName == EnterGameFuncName && !s_gameplayTicksEnabled)
            {
                ScriptManager.Scripts.ForEach(script =>
                    Debug.RunWithSender(script.Name, script.OnEnterGame)
                );
                s_gameplayTicksEnabled = true;
                StartupLog("Origins gameplay-ready callback received; enabling mod OnTick work.");
            }

            // The original hook observed Actor.Tick. The verified Origins
            // hook observes the UFunction interpreter instead, and Actor.Tick
            // is normally native on this route. Bootstrap from the confirmed
            // front-end callback so redirects are ready before a save loads.
            if (
                special
                && !s_hasGameInited
                && (
                    funcName == TickFuncName
                    || funcName == BootstrapFuncName
                    || funcName == FallbackBootstrapFuncName
                )
            )
            {
                if (EnableOriginsRedirects)
                {
                    RedirectManager.ConfigureAllRedirectedFunctions();

                    // Mods are compiled on the delayed host worker, before
                    // this first stable front-end callback. Attach the menu
                    // objects now; map functions are configured globally.
                    ScriptComponentManager.AutoAttachTypesToExistingObjs();
                    StartupLog("Attached registered Origins script components to existing game objects.");
                }

                ScriptManager.Scripts.ForEach(script =>
                    Debug.RunWithSender(script.Name, script.Main)
                );
                s_hasGameInited = true;
                bootstrappedThisCallback = true;
                StartupLog($"Started {ScriptManager.Scripts.Count()} Origins script(s) from the stable front-end callback.");
                StartupLog("Bootstrap complete; deferring the first input/mod tick until the next interpreter callback.");

                if (!s_hasGameStarted)
                {
                    ScriptManager.Scripts.ForEach(script =>
                        Debug.RunWithSender(script.Name, script.OnEnterMenu)
                    );
                    s_hasGameStarted = true;
                }

                // The delayed Origins host can attach after ClientReady has
                // already fired when a save restores directly into gameplay.
                // This fallback callback was selected specifically because it
                // is only observed after that restored world is stable. Treat
                // it as the missed gameplay-ready notification so OnTick work
                // (including player skeleton attachment) cannot remain
                // permanently disabled for the rest of the session.
                if (funcName == FallbackBootstrapFuncName && !s_gameplayTicksEnabled)
                {
                    ScriptManager.Scripts.ForEach(script =>
                        Debug.RunWithSender(script.Name, script.OnEnterGame)
                    );
                    s_gameplayTicksEnabled = true;
                    StartupLog(
                        "Origins already-loaded-world callback received; recovering missed ClientReady and enabling mod OnTick work."
                    );
                }

            }

            // The dispatcher sees many script calls per rendered frame. Run
            // input and mod ticks only once at a bounded cadence, independent
            // of whether the current function happens to be Actor.Tick.
            if (s_hasGameInited && !bootstrappedThisCallback && ShouldRunScriptUpdate())
            {
                perfSample = false;
                var workStart = System.Diagnostics.Stopwatch.GetTimestamp();
                InputManager.Poll();
                InputManager.Tick();
                workStart = AddPerfWork("input", workStart);

                // Do not probe the viewport/controller object graph here.
                // During checkpoint travel Origins can expose those pointers
                // before the referenced pawn is safe to dereference; the
                // resulting native access violation occurs before managed
                // exception handling can log it. ClientReady and the stable
                // already-loaded-world bootstrap callback are the only
                // gameplay gates while the skeleton path is validated.

                // Menu-time Engine/GamePlayers wrappers are not safe in this
                // build.  Keyboard input and redirects remain active from
                // bootstrap, while camera/HUD maintenance begins only once
                // Origins has reached its gameplay-ready callback.
                if (s_gameplayTicksEnabled)
                {
                    SamplePerfOnScriptUpdate(System.Diagnostics.Stopwatch.GetTimestamp());
                    NativeDispatchFilter.SyncIfNeeded(s_specialFunctionPaths);
                    workStart = System.Diagnostics.Stopwatch.GetTimestamp();

                    foreach (var script in ScriptManager.Scripts)
                    {
                        Debug.RunWithSender(script.Name, script.OnTick);
                        workStart = AddPerfWork(script.Name, workStart);
                    }

                    if (GameObject.AllScriptComponents.Count > 0)
                    {
                        foreach (var scriptComponent in GameObject.AllScriptComponents.ToArray())
                        {
                            var componentName = scriptComponent.GetType().Name;
                            Debug.RunWithSender(componentName, scriptComponent.OnTick);
                            workStart = AddPerfWork(componentName, workStart);
                        }
                    }
                }
            }

            // Startup invokes many engine callbacks before the game world is
            // safe for redirect lookup. Begin redirecting only after the
            // first confirmed RGameInfo tick configured the functions.
            if (
                EnableOriginsRedirects
                && s_hasGameInited
                && MayRedirect(functionInfo)
            )
            {
                if (selfObj is null)
                {
                    IntPtr selfPtr = self;
                    selfObj = MarshalUtil.ToManaged<GameObject>(&selfPtr);
                }

                perfSample = false;
                var redirectStart = System.Diagnostics.Stopwatch.GetTimestamp();
                var redirected = RedirectManager.ExecuteRedirector(
                    selfObj!, funcObj, funcName, stackPtr, Result
                );
                // Inclusive: a redirect that calls its original also counts
                // the game's own script time for that function.
                AddPerfWork(funcName, redirectStart, redirect: true);

                if (redirected)
                {
                    return 0;
                }
            }

            // The native trampoline calls the base implementation after this
            // returns. Redirected implementations are expected to reach it by
            // calling "themselves" a second time.
            return 1;
        }
        catch (Exception ex)
        {
            // Never let an exception cross the unmanaged UE3 boundary. Keep
            // the game running and fall back to its original implementation.
            StartupLog(ex.ToString());
            Debug.LogError(ex.ToString());
            return 1;
        }
        finally
        {
            // Only pure dispatch overhead is sampled: calls that ran mod ticks
            // or a redirect clear perfSample, since their time is game work.
            if (perfSample)
            {
                s_perfSampledTicks += System.Diagnostics.Stopwatch.GetTimestamp() - perfStart;
                s_perfSampledCalls++;
            }
        }
    }

    /// <summary>
    /// Records the real local-controller identity passed to Origins' native
    /// character selection function. This remains diagnostic-only: the
    /// original UnrealScript function is still allowed to execute.
    /// </summary>
    private static unsafe void TraceCharacterSelection(FFrame* stackPtr)
    {
        if (Interlocked.Increment(ref s_characterSelectionTraceCount) > 16)
        {
            return;
        }

        var controller = MarshalUtil.ToManaged<GameObject>(stackPtr->Locals);
        if (controller is not PlayerController playerController)
        {
            StartupLog($"Character selection received non-player controller 0x{controller.Ptr:X8}.");
            return;
        }

        if (playerController.Player is not LocalPlayer localPlayer)
        {
            StartupLog($"Character selection controller 0x{controller.Ptr:X8} has no LocalPlayer.");
            return;
        }

        StartupLog(
            $"Character selection observed: controller=0x{controller.Ptr:X8}; local-player=0x{localPlayer.Ptr:X8}; controller-id={localPlayer.ControllerId}."
        );
    }

    // Detour for FWindowsViewport::ProcessDeferredMessage()
    private static void ProcessDeferredMessageDetour(IntPtr self, ref FDeferredMessage message)
    {
        var key = (Keys)(uint)message.WParam;

        switch (message.Message)
        {
            // WM_KEYDOWN
            case 0x100:
            // WM_SYSKEYDOWN
            case 0x104:
                InputManager.OnKeyDown(key);
                break;
            // WM_KEYUP
            case 0x101:
            // WM_SYSKEYUP
            case 0x105:
                InputManager.OnKeyUp(key);
                break;
        }

        // Call base impl
        _ProcessDeferredMessageDetourBase!.Invoke(self, ref message);
    }

    // Detour for UObject::AddObject()
    private static void AddObjectDetour(IntPtr self, int InIndex)
    {
        // Call base impl to instantiate UObject
        _AddObjectDelegateDetourBase!.Invoke(self, InIndex);

        RunGuarded(() =>
        {
            var obj = MarshalUtil.GetOrCreateWrapper(self);

            // Auto-attach script components to non-serialized objs
            if (!obj.IsClassDefaultObject && ScriptComponentManager.HasAutoAttachTypes())
            {
                ScriptComponentManager.TryAutoAttachComponents(obj, objNotLoaded: true);
            }
        });
    }

    // Detour for UObject::ConditionalPostLoad()
    private static void ConditionalPostLoadDetour(IntPtr self)
    {
        // Call base impl to set default func flags first
        _ConditionalPostLoadDetourBase!.Invoke(self);

        // Configure redirected functions
        RunGuarded(() =>
        {
            var obj = MarshalUtil.GetOrCreateWrapper(self);
            if (obj is Function func)
            {
                RedirectManager.TryConfigureFunction(func);
            }

            // Auto-attach script components to serialized objs
            if (!obj.IsClassDefaultObject && ScriptComponentManager.HasAutoAttachTypes())
            {
                ScriptComponentManager.TryAutoAttachComponents(obj, objNotLoaded: true);
            }
        });
    }

    // Detour for UObject::ConditionalDestroy()
    private static void ConditionalDestroyDetour(IntPtr self)
    {
        // Destroy this object's managed instance
        RunGuarded(() => MarshalUtil.DestroyManagedWrapper(self));

        // Call base impl
        _ConditionalDestroyDetourBase!.Invoke(self);
    }

    private static void RunGuarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            StartupLog(ex.ToString());
            Debug.LogError(ex.ToString());
        }
    }

    private static void StartupLog(string message)
    {
        try
        {
            // Queued for the background writer; never blocks the game thread
            // on file I/O (see HostLogWriter).
            HostLogWriter.Enqueue(message);
        }
        catch
        {
            // Diagnostics must never prevent the game from continuing.
        }
    }

    // ---- Performance readout ----
    // Every 10 s while gameplay is running: FPS from WorldInfo.DeltaSeconds,
    // UnrealScript calls routed through NativeProcessInternal per frame, and
    // managed time per frame. Timing is sampled on 1 call in 64 and
    // extrapolated, so the readout itself stays negligible.
    private const int PerfSampleMask = 63;
    private static readonly long PerfReportInterval = System.Diagnostics.Stopwatch.Frequency * 10;
    private static long s_perfCalls;
    private static long s_perfSampledTicks;
    private static long s_perfSampledCalls;
    private static long s_perfWindowStart;
    private static double s_perfDeltaSum;
    private static int s_perfDeltaSamples;
    // Sampled call counts per UFunction (same 1-in-64 sample), reported when
    // a window runs below PerfHotReportFps to name the script work behind it.
    private static readonly Dictionary<IntPtr, int> s_perfHotFunctions = [];
    private const double PerfHotReportFps = 35;

    // Wall time of managed mod work per window: input polling, each script
    // and script-component OnTick, and each redirected UFunction (inclusive of
    // the original it calls). The dispatch figure above excludes all of these.
    private static readonly Dictionary<string, long> s_perfWorkTicks = [];
    private static readonly Dictionary<string, long> s_perfRedirectTicks = [];

    private static long AddPerfWork(string key, long start, bool redirect = false)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        CollectionsMarshal.GetValueRefOrAddDefault(redirect ? s_perfRedirectTicks : s_perfWorkTicks, key, out _)
            += now - start;
        return now;
    }

    private static string FormatPerfWork(Dictionary<string, long> work, double frames, int top, out double totalMs)
    {
        var toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency / frames;
        totalMs = work.Values.Sum() * toMs;
        return string.Join("; ", work
            .OrderByDescending(pair => pair.Value)
            .Take(top)
            .Select(pair => $"{pair.Key}={pair.Value * toMs:0.00}"));
    }

    private static void SamplePerfOnScriptUpdate(long now)
    {
        if (s_perfWindowStart == 0)
        {
            s_perfWindowStart = now;
        }

        var world = Game.TryGetLiveCachedWorldInfo();
        if (world is not null)
        {
            var delta = world.DeltaSeconds;
            if (delta > 0f && delta < 1f)
            {
                s_perfDeltaSum += delta;
                s_perfDeltaSamples++;
            }
        }

        var elapsed = now - s_perfWindowStart;
        if (elapsed < PerfReportInterval)
        {
            return;
        }

        var seconds = (double)elapsed / System.Diagnostics.Stopwatch.Frequency;
        var fps = s_perfDeltaSamples > 0 ? s_perfDeltaSamples / s_perfDeltaSum : 0;
        var frames = fps * seconds;
        var callsPerFrame = frames > 0 ? s_perfCalls / frames : 0;
        var avgCallUs = s_perfSampledCalls > 0
            ? (double)s_perfSampledTicks / s_perfSampledCalls * 1_000_000 / System.Diagnostics.Stopwatch.Frequency
            : 0;
        var managedMsPerFrame = callsPerFrame * avgCallUs / 1000;
        StartupLog(
            $"Perf: fps={fps:0.0} ({1000 / Math.Max(fps, 0.001):0.00} ms/frame); "
            + $"script calls/frame={callsPerFrame:0}; managed dispatch={avgCallUs:0.000} us/call "
            + $"=> ~{managedMsPerFrame:0.00} ms/frame; locals={Game.GetEngine().GamePlayers.Count}."
        );
        if (frames > 0)
        {
            var ticks = FormatPerfWork(s_perfWorkTicks, frames, 10, out var tickMs);
            var redirects = FormatPerfWork(s_perfRedirectTicks, frames, 10, out var redirectMs);
            StartupLog($"Perf mod ticks: {tickMs:0.00} ms/frame total; {ticks}.");
            StartupLog($"Perf redirects (inclusive): {redirectMs:0.00} ms/frame total; {redirects}.");
        }
        s_perfWorkTicks.Clear();
        s_perfRedirectTicks.Clear();

        s_perfWindowStart = now;
        s_perfCalls = 0;
        s_perfSampledTicks = 0;
        s_perfSampledCalls = 0;
        s_perfDeltaSum = 0;
        if (fps > 0 && fps < PerfHotReportFps && frames > 0 && s_perfHotFunctions.Count > 0)
        {
            var hot = s_perfHotFunctions
                .OrderByDescending(pair => pair.Value)
                .Take(8)
                .Select(pair =>
                {
                    var name = s_functionCache.TryGetValue(pair.Key, out var info) ? info.Path : $"0x{pair.Key:X8}";
                    return $"{name}={pair.Value * (PerfSampleMask + 1) / frames:0.#}/frame";
                });
            StartupLog($"Perf hot script functions (fps={fps:0.0}): {string.Join("; ", hot)}.");
        }

        s_perfHotFunctions.Clear();
        s_perfDeltaSamples = 0;
    }

    internal static void TraceStartup(string message) => StartupLog(message);
}
